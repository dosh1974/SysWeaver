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
        public readonly McpAiStep Step;
        public readonly Func<String, Task> OnProgress;
        public readonly DateTime Queued;
        public readonly TaskCompletionSource<McpAiReply> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// When it was given to the agent the last time, null if never (guarded by the mailbox lock)
        /// </summary>
        public DateTime? Taken;

        /// <summary>
        /// The number of times it was given to the agent (guarded by the mailbox lock)
        /// </summary>
        public int Deliveries;
    }

    /// <summary>
    /// The steps of the sessions of an http session (its chats, their agents and the queries that their tools make) that wait for the external
    /// agent, and the agent's calls that wait for steps (ChatNext, ChatRespond). One per http session: the MCP server of a user is bound to the
    /// http session that started it, its tools run as that session.
    /// The steps of all sessions are given in the order they came (agents work in parallel, the agent serves them one at a time, or several
    /// calls at a time), a session never has more than one step waiting.
    /// </summary>
    sealed class McpAiMailbox : IDisposable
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
                LastActivity = DateTime.UtcNow;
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
                    Conversations.Remove(c.Id);
        }

        public McpAiConversation GetConversation(String id)
        {
            if (String.IsNullOrWhiteSpace(id))
                return null;
            lock (Lock)
                return Conversations.TryGetValue(id.Trim(), out var c) ? c : null;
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

        /// <summary>
        /// Wait for a step
        /// </summary>
        /// <param name="sessions">Only steps of these sessions, null for all</param>
        /// <param name="waitSeconds">The most seconds to wait (the server's limit applies)</param>
        /// <param name="note">A note to add to the result</param>
        /// <returns>The step, or idle</returns>
        public async Task<McpAiNext> Next(IReadOnlySet<String> sessions, int waitSeconds, String note)
        {
            var max = Math.Max(1, Service.Params.WaitSeconds);
            var wait = TimeSpan.FromSeconds(waitSeconds <= 0 ? max : Math.Min(waitSeconds, max));
            var end = DateTime.UtcNow + wait;
            var redeliver = TimeSpan.FromSeconds(Math.Max(10, Service.Params.RedeliverSeconds));
            lock (Lock)
            {
                ++Waiting;
                LastActivity = DateTime.UtcNow;
            }
            try
            {
                for (; ; )
                {
                    Task signal;
                    lock (Lock)
                    {
                        if (Disposed)
                            return new McpAiNext { Status = "Idle", Note = Join(note, "The session of the chat ended: the MCP server stops.") };
                        var now = DateTime.UtcNow;
                        McpAiPendingStep found = null;
                        foreach (var x in Queue)
                        {
                            if (x.Done.Task.IsCompleted)
                                continue;
                            if ((sessions != null) && !sessions.Contains(x.Step.Session))
                                continue;
                            if (x.Taken.HasValue && (now - x.Taken.Value < redeliver))
                                continue;
                            found = x;
                            break;
                        }
                        if (found != null)
                        {
                            found.Taken = now;
                            ++found.Deliveries;
                            LastActivity = now;
                            var waiting = Queue.Count(x => (x != found) && !x.Done.Task.IsCompleted && !x.Taken.HasValue);
                            return new McpAiNext
                            {
                                Status = "Step",
                                Step = found.Deliveries > 1 ? Again(found.Step) : found.Step,
                                Waiting = waiting,
                                Note = Join(note, "Answer with ChatRespond (StepId " + found.Step.StepId + ")."),
                            };
                        }
                        signal = Signal.Task;
                    }
                    var left = end - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero)
                        return new McpAiNext { Status = "Idle", Note = Join(note, "Nothing to do yet: call ChatNext again (the user may type at any time).") };
                    await Task.WhenAny(signal, Task.Delay(left)).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (Lock)
                {
                    --Waiting;
                    LastActivity = DateTime.UtcNow;
                }
            }
        }

        static McpAiStep Again(McpAiStep s) => new McpAiStep
        {
            StepId = s.StepId,
            Session = s.Session,
            Kind = s.Kind,
            Title = s.Title,
            Parent = s.Parent,
            Reset = s.Reset,
            Again = true,
            SystemPrompt = s.SystemPrompt,
            Tools = s.Tools,
            New = s.New,
            Note = s.Note,
        };

        static String Join(String a, String b) => String.IsNullOrEmpty(a) ? b : String.Concat(a, " ", b);

        /// <summary>
        /// The answer of the agent to a step
        /// </summary>
        /// <returns>A note for the agent</returns>
        public String Respond(String stepId, McpAiReply reply)
        {
            McpAiPendingStep p;
            lock (Lock)
            {
                LastActivity = DateTime.UtcNow;
                p = Queue.FirstOrDefault(x => String.Equals(x.Step.StepId, stepId?.Trim(), StringComparison.Ordinal));
                if (p != null)
                    Queue.Remove(p);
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
                LastActivity = DateTime.UtcNow;
                p = Queue.FirstOrDefault(x => String.Equals(x.Step.StepId, stepId?.Trim(), StringComparison.Ordinal));
            }
            if (p == null)
                return "The step " + (stepId ?? "").ToQuoted() + " doesn't wait for an answer.";
            if (p.OnProgress == null)
                return "Not shown: the step's answer isn't shown while it is made (ex: an agent's or a query's).";
            await p.OnProgress(text ?? "").ConfigureAwait(false);
            return "Shown.";
        }

        #endregion//The agent side
    }
}
