using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The answer of the agent to a step
    /// </summary>
    sealed class McpAiReply
    {
        public String Text;
        public McpAiToolCall[] Calls;
    }

    /// <summary>
    /// A step that waits for the agent's answer
    /// </summary>
    sealed class McpAiPendingStep
    {
        public McpAiPendingStep(McpAiConversation conversation, McpAiStep step, Func<String, Task> onProgress)
        {
            Conversation = conversation;
            Step = step;
            OnProgress = onProgress;
            Queued = DateTime.UtcNow;
        }

        public readonly McpAiConversation Conversation;

        /// <summary>
        /// The step as it is given (guarded by the mailbox lock: it becomes the whole session when someone else than before gets it, the StepId stays)
        /// </summary>
        public McpAiStep Step;

        public readonly Func<String, Task> OnProgress;
        public readonly DateTime Queued;
        public readonly TaskCompletionSource<McpAiReply> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// When it was given to the agent the last time, null if never (guarded by the mailbox lock)
        /// </summary>
        public DateTime? Taken;

        /// <summary>
        /// Who it was given to the last time (the mailbox for the agent's main loop, else the <see cref="McpAiHelper"/>), null if never (guarded by the mailbox lock)
        /// </summary>
        public Object TakenBy;

        /// <summary>
        /// The session whose helper answers it: a query that a tool of a session makes is answered by the one that answers the session
        /// </summary>
        public McpAiConversation Owner => Conversation.Owner ?? Conversation;
    }

    /// <summary>
    /// The steps of the sessions of an http session (its chats, their agents and the queries that their tools make) that wait for the external
    /// agent, and the agent's calls that wait for steps (ChatNext, ChatRespond). One per http session: the MCP server of a user is bound to the
    /// http session that started it, its tools run as that session.
    /// The steps are given in the order they came, a session never has more than one step waiting. The agents of the chats work in parallel: the
    /// external agent's main loop is told to start a helper (a subagent of its own) for each agent's session, a helper gets the steps of its
    /// session only (see McpAiMailbox.Helpers.cs). Without helpers the main loop gets all steps, one at a time.
    /// </summary>
    sealed partial class McpAiMailbox : IDisposable
    {
        public McpAiMailbox(McpAiService service, HttpSession session)
        {
            Service = service;
            Session = session;
            LastActivity = DateTime.MinValue;
        }

        public readonly McpAiService Service;
        public readonly HttpSession Session;

        readonly Lock Lock = new();
        readonly List<McpAiPendingStep> Queue = new();
        readonly Dictionary<String, McpAiConversation> Conversations = new(StringComparer.Ordinal);
        TaskCompletionSource Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Disposed;

        /// <summary>
        /// The calls of the agent that wait for a step now
        /// </summary>
        int Waiting;

        /// <summary>
        /// The last time the agent called a tool (guarded by the lock)
        /// </summary>
        DateTime LastActivity;

        public void Dispose()
        {
            List<McpAiPendingStep> steps;
            lock (Lock)
            {
                if (Disposed)
                    return;
                Disposed = true;
                steps = Queue.ToList();
                Queue.Clear();
                Conversations.Clear();
                Helpers.Clear();
                Pulse();
            }
            foreach (var x in steps)
                x.Done.TrySetException(new Exception("The session of the chat ended"));
        }

        void Pulse()
        {
            var s = Signal;
            Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            s.TrySetResult();
        }

        /// <summary>
        /// The agent called a tool
        /// </summary>
        public void Touch()
        {
            lock (Lock)
            {
                var now = DateTime.UtcNow;
                //  (nobody called for long: it may be another agent now, one that can start helpers)
                if ((now - LastActivity).TotalSeconds > Math.Max(10, Service.Params.NoAgentTimeoutSeconds))
                    HelpersRefused = false;
                LastActivity = now;
            }
        }

        /// <summary>
        /// True if an agent waits for work now, or called a tool lately
        /// </summary>
        public bool AgentConnected
        {
            get
            {
                lock (Lock)
                    return (Waiting > 0) || ((DateTime.UtcNow - LastActivity).TotalSeconds < Service.Params.WaitSeconds + 30);
            }
        }

        /// <summary>
        /// The last time the agent called a tool, null if never
        /// </summary>
        public DateTime? LastAgentActivity
        {
            get
            {
                lock (Lock)
                    return LastActivity == DateTime.MinValue ? null : LastActivity;
            }
        }

        #region Sessions

        public void Register(McpAiConversation c)
        {
            lock (Lock)
                if (!Disposed)
                    Conversations[c.Id] = c;
        }

        public void Unregister(McpAiConversation c)
        {
            lock (Lock)
                if (Conversations.TryGetValue(c.Id, out var x) && ReferenceEquals(x, c))
                {
                    Conversations.Remove(c.Id);
                    if (Helpers.TryGetValue(c, out var h))
                        Drop(h);
                }
        }

        /// <summary>
        /// A turn of a session ended (its helper has nothing more to do, unless a new turn comes soon)
        /// </summary>
        public void TurnEnded()
        {
            lock (Lock)
                Pulse();
        }

        public McpAiConversation GetConversation(String id)
        {
            if (String.IsNullOrWhiteSpace(id))
                return null;
            lock (Lock)
            {
                if (!Conversations.TryGetValue(id.Trim(), out var c))
                    return null;
                //  (its helper reads about it: it is at work)
                if (Helpers.TryGetValue(c.Owner ?? c, out var h) && h.Seen.HasValue)
                    h.Seen = DateTime.UtcNow;
                return c;
            }
        }

        public McpAiConversation[] GetConversations()
        {
            lock (Lock)
                return Conversations.Values.ToArray();
        }

        #endregion//Sessions

        #region The session side

        /// <summary>
        /// Wait for the agent's answer to a step
        /// </summary>
        /// <param name="c">The session</param>
        /// <param name="step">The step</param>
        /// <param name="onProgress">Called with the text that the agent shows while it works on the step, null if not shown</param>
        /// <param name="onWaiting">Called while no agent has taken the step (once when the wait starts, with a text to show), null if not shown</param>
        /// <param name="cancel">Stops the wait (the step is removed, an <see cref="OperationCanceledException"/> is thrown)</param>
        /// <returns>The answer</returns>
        /// <exception cref="Exception">No agent took the step in time (<see cref="McpAiParams.NoAgentTimeoutSeconds"/>)</exception>
        public async Task<McpAiReply> Ask(McpAiConversation c, McpAiStep step, Func<String, Task> onProgress, Func<String, Task> onWaiting, CancellationToken cancel)
        {
            var p = new McpAiPendingStep(c, step, onProgress);
            lock (Lock)
            {
                ObjectDisposedException.ThrowIf(Disposed, this);
                Queue.Add(p);
                lock (c.Lock)
                    c.Pending = p;
                Conversations[c.Id] = c;
                Pulse();
            }
            var timeout = TimeSpan.FromSeconds(Math.Max(10, Service.Params.NoAgentTimeoutSeconds));
            var told = false;
            try
            {
                for (; ; )
                {
                    var t = await Task.WhenAny(p.Done.Task, Task.Delay(1000, cancel)).ConfigureAwait(false);
                    if (t == p.Done.Task)
                        return await p.Done.Task.ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    bool taken, active;
                    DateTime since;
                    lock (Lock)
                    {
                        taken = p.Taken.HasValue;
                        active = Waiting > 0;
                        since = LastActivity > p.Queued ? LastActivity : p.Queued;
                    }
                    if (taken || active)
                        continue;
                    if (!told && (onWaiting != null) && ((DateTime.UtcNow - p.Queued).TotalSeconds >= 2))
                    {
                        told = true;
                        await onWaiting(Service.NoAgentText(Session)).ConfigureAwait(false);
                    }
                    if (DateTime.UtcNow - since > timeout)
                        throw new Exception("No MCP agent answered: start the MCP server of the chat (the chat menu > MCP agent) and connect an AI agent to it (" + Math.Round(timeout.TotalMinutes, 1) + " minutes without an agent)");
                }
            }
            finally
            {
                lock (Lock)
                {
                    Queue.Remove(p);
                    lock (c.Lock)
                        if (ReferenceEquals(c.Pending, p))
                            c.Pending = null;
                }
                p.Done.TrySetCanceled();
            }
        }

        #endregion//The session side

        #region The agent side

        static String Join(String a, String b) => String.IsNullOrEmpty(a) ? b : String.Concat(a, " ", b);

        /// <summary>
        /// The answer of the agent to a step
        /// </summary>
        /// <param name="stepId">The step</param>
        /// <param name="reply">The answer</param>
        /// <param name="helper">The helper that answers, null for the main loop; set to the helper of the step's session if the caller left it out</param>
        /// <returns>A note for the agent</returns>
        public String Respond(String stepId, McpAiReply reply, ref String helper)
        {
            McpAiPendingStep p;
            stepId = stepId?.Trim();
            lock (Lock)
            {
                LastActivity = DateTime.UtcNow;
                p = Queue.FirstOrDefault(x => String.Equals(x.Step.StepId, stepId, StringComparison.Ordinal));
                if (p != null)
                    Queue.Remove(p);
                if (String.IsNullOrWhiteSpace(helper))
                {
                    //  (a helper that forgot to say so must not get the steps of the main loop)
                    var owner = p?.Owner;
                    if ((owner == null) && ((stepId?.LastIndexOf('.') ?? -1) is var dot and > 0) && Conversations.TryGetValue(stepId.Substring(0, dot), out var c))
                        owner = c.Owner ?? c;
                    if ((owner != null) && Helpers.TryGetValue(owner, out var h) && h.Seen.HasValue)
                        helper = h.Id;
                }
            }
            if (p == null)
                return "The step " + (stepId ?? "").ToQuoted() + " doesn't wait for an answer (it was answered already, stopped by the user, or is unknown): the answer was ignored.";
            if (!p.Done.TrySetResult(reply))
                return "The step " + stepId.ToQuoted() + " was stopped by the user: the answer was ignored.";
            var calls = reply.Calls?.Length ?? 0;
            return calls > 0
                ? "Accepted: " + calls + (calls == 1 ? " tool call runs" : " tool calls run") + ", the results come in the next step of the session " + p.Step.Session + "."
                : "Accepted: the answer is shown.";
        }

        /// <summary>
        /// Text that the agent shows while it works on a step
        /// </summary>
        public async Task<String> Progress(String stepId, String text)
        {
            McpAiPendingStep p;
            lock (Lock)
            {
                var now = DateTime.UtcNow;
                LastActivity = now;
                p = Queue.FirstOrDefault(x => String.Equals(x.Step.StepId, stepId?.Trim(), StringComparison.Ordinal));
                if (p != null)
                {
                    //  (it is at work: the step isn't given again, its helper isn't lost)
                    if (p.Taken.HasValue)
                        p.Taken = now;
                    if (Helpers.TryGetValue(p.Owner, out var h) && h.Seen.HasValue)
                        h.Seen = now;
                }
            }
            if (p == null)
                return "The step " + (stepId ?? "").ToQuoted() + " doesn't wait for an answer.";
            if (p.OnProgress == null)
                return "Noted that you work on it (not shown: the answers of agents and queries aren't shown while they are made).";
            await p.OnProgress(text ?? "").ConfigureAwait(false);
            return "Shown.";
        }

        #endregion//The agent side
    }
}
