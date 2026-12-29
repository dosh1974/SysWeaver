using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// The request loop of the chat and query sessions (what a provider does with its API): give the agent a step, wait for its answer, run the
    /// tool calls of the answer, add their results, repeat until an answer has no tool calls
    /// </summary>
    static class McpAiRunner
    {
        /// <summary>
        /// The characters per token of the estimated usage (the agent's tokens aren't known)
        /// </summary>
        const int CharsPerToken = 4;

        /// <summary>
        /// Run a turn
        /// </summary>
        /// <param name="service">The service</param>
        /// <param name="box">The mailbox of the agent</param>
        /// <param name="c">The session's conversation (the user message is added)</param>
        /// <param name="model">The model id (for the usage)</param>
        /// <param name="systemPrompt">The system prompt of the turn</param>
        /// <param name="tools">The tools that the user of the turn may use</param>
        /// <param name="exec">Runs tool calls</param>
        /// <param name="onText">Called with the answer so far, null if it isn't shown while it's made</param>
        /// <param name="afterTools">Called after the results of each batch of tool calls were added, null for none</param>
        /// <param name="text">The answer's text (all steps) is appended here</param>
        /// <param name="debug">Optional debug information</param>
        /// <param name="onUsage">Optional usage callback (an estimate)</param>
        /// <param name="cancel">Stops the turn</param>
        /// <returns>null if done, else an error</returns>
        public static async Task<String> Run(McpAiService service, McpAiMailbox box, McpAiConversation c, String model, String systemPrompt, Func<AiTool[]> tools,
            Func<IReadOnlyList<AiFunctionCall>, Task<String[]>> exec, Func<String, Task> onText, Func<Task> afterTools, StringBuilder text,
            AiDebugMessage debug, Func<String, long, long, Task> onUsage, CancellationToken cancel)
        {
            box.Register(c);
            c.BeginTurn();
            try
            {
                for (; ; )
                {
                    cancel.ThrowIfCancellationRequested();
                    var step = c.BuildStep(systemPrompt, tools().Select(x => x.Tool).Where(x => x != null).ToArray());
                    var before = text.ToString();
                    Func<String, Task> progress = onText == null ? null : t => onText(Concat(before, t));
                    Func<String, Task> waiting = onText == null ? null : t => onText(Concat(before, t));
                    var reply = await box.Ask(c, step, progress, waiting, cancel).ConfigureAwait(false);
                    var calls = Normalize(reply.Calls);
                    var answer = reply.Text?.Trim() ?? "";
                    var (tin, tout) = EstimateTokens(step, answer, calls);
                    if (debug != null)
                    {
                        debug.InputTokenCount += tin;
                        debug.OutputTokenCount += tout;
                    }
                    if (onUsage != null)
                        await onUsage(model, tin, tout).ConfigureAwait(false);
                    c.Add(new McpAiMsg
                    {
                        Role = McpAiRoles.Assistant,
                        Text = answer,
                        Calls = calls.Length > 0 ? calls : null,
                    });
                    text.Clear().Append(Concat(before, answer));
                    if (onText != null)
                        await onText(text.ToString()).ConfigureAwait(false);
                    if (calls.Length <= 0)
                        return null;
                    var res = await exec(calls.Select(x => new AiFunctionCall(x.Name, BinaryData.FromString(x.Arguments))).ToList()).ConfigureAwait(false);
                    for (int i = 0; i < calls.Length; ++i)
                        c.Add(new McpAiMsg
                        {
                            Role = McpAiRoles.Tool,
                            CallId = calls[i].Id,
                            Tool = calls[i].Name,
                            Text = (i < res.Length ? res[i] : null) ?? "",
                        });
                    if (afterTools != null)
                        await afterTools().ConfigureAwait(false);
                }
            }
            finally
            {
                c.EndTurn();
                box.TurnEnded();
            }
        }

        /// <summary>
        /// The estimated tokens of a step and its answer (the agent's own tokens aren't known)
        /// </summary>
        public static (long In, long Out) EstimateTokens(McpAiStep step, String answer, McpAiToolCall[] calls)
            => (Math.Max(1, JsonSerializer.Serialize(step, SizeOptions).Length / CharsPerToken),
                Math.Max(1, (answer.Length + calls.Sum(x => x.Name.Length + (x.Arguments?.Length ?? 0))) / CharsPerToken));

        static readonly JsonSerializerOptions SizeOptions = new() { IncludeFields = true };

        static String Concat(String a, String b)
        {
            if (String.IsNullOrEmpty(a))
                return b ?? "";
            if (String.IsNullOrEmpty(b))
                return a;
            return String.Concat(a, "\n\n", b);
        }

        static long CallCounter;

        /// <summary>
        /// The calls of an answer: an id for each, the arguments as a json object (an invalid one is kept: the tool reports the error)
        /// </summary>
        public static McpAiToolCall[] Normalize(McpAiToolCall[] calls)
        {
            if ((calls?.Length ?? 0) <= 0)
                return [];
            var res = new List<McpAiToolCall>(calls.Length);
            foreach (var x in calls)
            {
                var name = x?.Name?.Trim();
                if (String.IsNullOrEmpty(name))
                    continue;
                var args = x.Arguments?.Trim();
                if (String.IsNullOrEmpty(args))
                    args = "{}";
                res.Add(new McpAiToolCall
                {
                    Id = String.IsNullOrWhiteSpace(x.Id) ? "call" + Interlocked.Increment(ref CallCounter) : x.Id.Trim(),
                    Name = name,
                    Arguments = args,
                });
            }
            return res.ToArray();
        }

        /// <summary>
        /// The files of a message (the attachments of a user message): their urls, a file without an url is kept by the session ("file:{id}")
        /// </summary>
        public static McpAiFile[] Files(McpAiConversation c, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData)
        {
            if ((extraData?.Count ?? 0) <= 0)
                return null;
            var res = new List<McpAiFile>();
            foreach (var (part, url) in extraData)
            {
                if (part == null)
                    continue;
                if (part.Kind == AiContentPartKinds.Text)
                    continue;
                var mime = part.MimeType;
                var u = url;
                if (String.IsNullOrWhiteSpace(u))
                    u = part.Uri?.ToString();
                if (String.IsNullOrWhiteSpace(u) && (part.Data != null))
                    u = c.AddAttachment(mime, part.Data.ToMemory(), part.Filename);
                if (String.IsNullOrWhiteSpace(u))
                    continue;
                res.Add(new McpAiFile { Url = u, Mime = mime });
            }
            return res.Count > 0 ? res.ToArray() : null;
        }

        /// <summary>
        /// The text parts of attachments, added to the message text
        /// </summary>
        public static String WithTextParts(String text, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData)
        {
            var parts = extraData?.Where(x => (x.Item1?.Kind == AiContentPartKinds.Text) && !String.IsNullOrEmpty(x.Item1.Text)).Select(x => x.Item1.Text).ToArray();
            if ((parts?.Length ?? 0) <= 0)
                return text;
            return String.Concat(text, "\n\n", String.Join("\n\n", parts));
        }
    }
}
