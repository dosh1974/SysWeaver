using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using SysWeaver.MicroService;

namespace SysWeaver.AI
{

    /// <summary>
    /// A single tool call made by the AI (for debug information)
    /// </summary>
    public sealed class AiCallInstance
    {
        /// <summary>
        /// The tool that was called, null if the tool was unknown
        /// </summary>
        public readonly AiTool Tool;

        /// <summary>
        /// The arguments (json) the AI supplied
        /// </summary>
        public readonly BinaryData Args;

        /// <summary>
        /// When the call started (UTC)
        /// </summary>
        public readonly DateTime Start;

        /// <summary>
        /// When the call ended (UTC)
        /// </summary>
        public readonly DateTime End;

        /// <summary>
        /// The value returned by the tool
        /// </summary>
        public readonly String Ret;

        /// <summary>
        /// The exception thrown by the call, null if it succeeded
        /// </summary>
        public readonly Exception Ex;

        /// <summary>
        /// The name the AI used, if the tool was unknown
        /// </summary>
        public readonly String UnknownName;

        /// <summary>
        /// The agent query that the call started (QueryAgent), null for other calls
        /// </summary>
        public AiDebugAgentQuery AgentQuery { get; internal set; }

        /// <summary>
        /// Create info about a successful call
        /// </summary>
        /// <param name="tool">The tool that was called</param>
        /// <param name="args">The arguments the AI supplied</param>
        /// <param name="start">When the call started (UTC)</param>
        /// <param name="end">When the call ended (UTC)</param>
        /// <param name="ret">The value returned by the tool</param>
        public AiCallInstance(AiTool tool, BinaryData args, DateTime start, DateTime end, string ret = null)
        {
            Tool = tool;
            Args = args;
            Start = start;
            End = end;
            Ret = ret;
        }

        /// <summary>
        /// Create info about a failed call
        /// </summary>
        /// <param name="tool">The tool that was called, null if unknown</param>
        /// <param name="args">The arguments the AI supplied</param>
        /// <param name="start">When the call started (UTC)</param>
        /// <param name="end">When the call ended (UTC)</param>
        /// <param name="ex">The exception thrown by the call</param>
        /// <param name="unknownName">The name the AI used, if the tool was unknown</param>
        public AiCallInstance(AiTool tool, BinaryData args, DateTime start, DateTime end, Exception ex, String unknownName = null)
        {
            Tool = tool;
            Args = args;
            Start = start;
            End = end;
            Ex = ex;
            UnknownName = unknownName;
        }

        /// <summary>
        /// What a tool call that is running records (see <see cref="BeginRecording"/>)
        /// </summary>
        sealed class Recorder
        {
            public AiDebugAgentQuery AgentQuery;
        }

        static readonly AsyncLocal<Recorder> Current = new AsyncLocal<Recorder>();

        /// <summary>
        /// Start recording what the tool call that runs in this async flow does (call it in the async method that runs the tool, before running it)
        /// </summary>
        /// <returns>The recorder, pass it to <see cref="EndRecording"/></returns>
        internal static Object BeginRecording()
        {
            var r = new Recorder();
            Current.Value = r;
            return r;
        }

        /// <summary>
        /// Add what the tool call recorded to its call info
        /// </summary>
        /// <param name="recorder">The recorder from <see cref="BeginRecording"/></param>
        /// <param name="call">The call info</param>
        /// <returns>The call info</returns>
        internal static AiCallInstance EndRecording(Object recorder, AiCallInstance call)
        {
            call.AgentQuery = (recorder as Recorder)?.AgentQuery;
            return call;
        }

        /// <summary>
        /// Record that the tool call that runs started an agent query (its calls are shown under the call)
        /// </summary>
        /// <param name="query">The agent query</param>
        internal static void RecordAgentQuery(AiDebugAgentQuery query)
        {
            var r = Current.Value;
            if (r != null)
                r.AgentQuery = query;
        }

    }

    /// <summary>
    /// An agent query that a tool call (QueryAgent) started (for debug information)
    /// </summary>
    public sealed class AiDebugAgentQuery
    {
        /// <summary>
        /// The agent's type, ex: "HtmlAgent"
        /// </summary>
        public readonly String Type;

        /// <summary>
        /// The agent's id, ex: "html-1"
        /// </summary>
        public readonly String Id;

        /// <summary>
        /// The debug information of the agent's answer to the query (it fills while the agent works)
        /// </summary>
        public readonly AiDebugMessage Debug;

        /// <summary>
        /// Create the info of an agent query
        /// </summary>
        /// <param name="type">The agent's type, ex: "HtmlAgent"</param>
        /// <param name="id">The agent's id, ex: "html-1"</param>
        /// <param name="debug">The debug information of the agent's answer to the query</param>
        public AiDebugAgentQuery(String type, String id, AiDebugMessage debug)
        {
            Type = type;
            Id = id;
            Debug = debug;
        }
    }

    /// <summary>
    /// A batch of tool calls made by the AI in a single response (for debug information)
    /// </summary>
    public sealed class AiDebugBatch
    {
        /// <summary>
        /// When the batch started (UTC)
        /// </summary>
        public readonly DateTime Start;

        /// <summary>
        /// When the batch ended (UTC)
        /// </summary>
        public DateTime End { get; internal set; }

        internal readonly List<AiCallInstance> Calls = new List<AiCallInstance>();

        /// <summary>
        /// Create a batch
        /// </summary>
        /// <param name="start">When the batch started (UTC)</param>
        public AiDebugBatch(DateTime start)
        {
            Start = start;
        }
    }

    /// <summary>
    /// Collects debug information (tool calls, timing and token usage) of an AI answer.
    /// Shown as markdown: the stats, then a tree of folded sections, one per tool call (its request and response), with the calls of an agent
    /// under the call that queried it.
    /// The calls are added while the answer runs and an agent's calls while the agent works (thread safe).
    /// </summary>
    public sealed class AiDebugMessage
    {

        internal void StartBatch()
        {
            lock (Batches)
            {
                var b = new AiDebugBatch(DateTime.UtcNow);
                Batch = b;
                Batches.Add(b);
            }
        }

        internal void EndBatch()
        {
            lock (Batches)
            {
                Batch.End = DateTime.UtcNow;
                Batch = null;
            }
        }


        internal void AddCall(AiCallInstance call)
        {
            lock (Batches)
                Batch.Calls.Add(call);
        }

        AiDebugBatch Batch;
        readonly List<AiDebugBatch> Batches = new List<AiDebugBatch>();


        /// <summary>
        /// The total time the answer took, zero while it runs
        /// </summary>
        public TimeSpan Took;

        /// <summary>
        /// The number of input tokens used
        /// </summary>
        public long InputTokenCount;

        /// <summary>
        /// The number of output tokens used
        /// </summary>
        public long OutputTokenCount;

        /// <summary>
        /// The most characters of a request or response that are shown
        /// </summary>
        const int MaxShown = 32768;

        /// <summary>
        /// The deepest agent level shown
        /// </summary>
        const int MaxDepth = 16;

        static readonly CultureInfo P = CultureInfo.InvariantCulture;

        static String Speed(long count, double duration)
        {
            if (duration <= 0)
                return "";
            double d = count;
            d /= duration;
            return String.Concat(" [", d.ToString("0.0", P), " tokens/second]");
        }

        /// <summary>
        /// The batches and their calls at this time (agents add calls while it is read)
        /// </summary>
        (AiDebugBatch Batch, AiCallInstance[] Calls)[] Snapshot()
        {
            lock (Batches)
            {
                var l = Batches.Count;
                var res = new (AiDebugBatch, AiCallInstance[])[l];
                for (int i = 0; i < l; ++i)
                {
                    var b = Batches[i];
                    res[i] = (b, b.Calls.ToArray());
                }
                return res;
            }
        }

        /// <summary>
        /// Get the debug information as markdown text: the stats, then one folded section per tool call (a one line summary, opened it shows the
        /// request, the response and the calls of the agent that the call queried)
        /// </summary>
        /// <returns>The markdown text</returns>
        public String Get()
        {
            var sb = new StringBuilder();
            sb.AppendLine("### Stats");
            var batches = Snapshot();
            AppendStats(sb, batches);
            var count = 0;
            foreach (var b in batches)
                count += b.Calls.Length;
            sb.AppendLine();
            sb.Append("### Function calls (").Append(count).Append(count == 1 ? " call in " : " calls in ").Append(batches.Length).AppendLine(batches.Length == 1 ? " batch)" : " batches)");
            sb.AppendLine();
            AppendCalls(sb, batches, 0);
            return sb.ToString();
        }

        /// <summary>
        /// Append the time and token stats of an answer
        /// </summary>
        void AppendStats(StringBuilder sb, (AiDebugBatch Batch, AiCallInstance[] Calls)[] batches)
        {
            var took = Took;
            if (took <= TimeSpan.Zero)
            {
                sb.AppendLine("Working...  ");
                sb.Append("Input tokens: ").Append(InputTokenCount).AppendLine(".  ");
                sb.Append("Output tokens: ").Append(OutputTokenCount).AppendLine(".  ");
                return;
            }
            var callTime = TimeSpan.Zero;
            foreach (var b in batches)
            {
                var e = b.Batch.End;
                if (e > b.Batch.Start)
                    callTime += e - b.Batch.Start;
            }
            var aiWork = took;
            if (batches.Length > 0)
            {
                sb.Append("Worked for ").Append(took.ElapsedTime()).AppendLine(".  ");
                sb.Append("Function processing took ").Append(callTime.ElapsedTime()).AppendLine(".  ");
                aiWork -= callTime;
            }
            sb.Append("AI worked for ").Append(aiWork.ElapsedTime()).AppendLine(".  ");
            var durSecs = aiWork.TotalSeconds;
            sb.Append("Input tokens: ").Append(InputTokenCount).Append(Speed(InputTokenCount, durSecs)).AppendLine(".  ");
            sb.Append("Output tokens: ").Append(OutputTokenCount).Append(Speed(OutputTokenCount, durSecs)).AppendLine(".  ");
        }

        /// <summary>
        /// Append one folded section per call
        /// </summary>
        static void AppendCalls(StringBuilder sb, (AiDebugBatch Batch, AiCallInstance[] Calls)[] batches, int depth)
        {
            int callIndex = 0;
            int batchIndex = 0;
            foreach (var (_, calls) in batches)
            {
                ++batchIndex;
                var parallel = calls.Length > 1 ? batchIndex : 0;
                foreach (var c in calls)
                    AppendCall(sb, c, ++callIndex, parallel, depth);
            }
        }

        /// <summary>
        /// Append the folded section of a tool call: a one line summary, opened it shows the request (open), the response and the calls of the
        /// agent that it queried
        /// </summary>
        /// <param name="sb">The text</param>
        /// <param name="c">The call</param>
        /// <param name="callIndex">The number of the call</param>
        /// <param name="parallelBatch">The number of the batch when the call ran in parallel with others, else 0</param>
        /// <param name="depth">The agent level, 0 for the chat's own calls</param>
        static void AppendCall(StringBuilder sb, AiCallInstance c, int callIndex, int parallelBatch, int depth)
        {
            var ex = c.Ex;
            var tool = c.Tool;
            var title = new StringBuilder();
            title.Append("**").Append(callIndex).Append(".** ").Append(AiTools.MdEscape(tool?.Name ?? c.UnknownName ?? "?"));
            var icon = tool?.Icon;
            if (!String.IsNullOrEmpty(icon))
                title.Append(' ').Append(AiTools.MdEscape(icon));
            title.Append(ex == null ? " · ok · " : " · **failed** · ").Append((c.End - c.Start).TotalMilliseconds.ToString("0.###", P)).Append(" ms");
            if (parallelBatch > 0)
                title.Append(" · parallel (batch ").Append(parallelBatch).Append(")");
            Open(sb, false, title.ToString());
            var args = c.Args?.ToString();
            if (!String.IsNullOrEmpty(args))
                AppendSection(sb, "📤 Request", AiTools.BeautifyJson(args), "json", false);
            if (ex != null)
                AppendSection(sb, "❌ Error", ex.SafeText(), null, false);
            else if (!String.IsNullOrEmpty(c.Ret))
                AppendSection(sb, "📥 Response", AiTools.BeautifyJson(c.Ret), IsJson(c.Ret) ? "json" : null, false);
            var q = c.AgentQuery;
            if (q != null)
            {
                var agentBatches = q.Debug.Snapshot();
                var count = 0;
                foreach (var b in agentBatches)
                    count += b.Calls.Length;
                Open(sb, false, String.Concat("🤖 Agent ", AiTools.MdEscape(q.Type), " ", AiTools.MdEscape(q.Id), " (", count.ToString(P), ")"));
                q.Debug.AppendStats(sb, agentBatches);
                sb.AppendLine();
                if (depth < MaxDepth)
                    AppendCalls(sb, agentBatches, depth + 1);
                else
                    sb.AppendLine("*Deeper agents aren't shown.*").AppendLine();
                Close(sb);
            }
            Close(sb);
        }

        /// <summary>
        /// Append a folded section with a text as a code block
        /// </summary>
        /// <param name="sb">The text</param>
        /// <param name="title">The title, the size in bytes is added</param>
        /// <param name="text">The text</param>
        /// <param name="lang">The language of the code block, null for none</param>
        /// <param name="open">True if it starts open</param>
        static void AppendSection(StringBuilder sb, String title, String text, String lang, bool open)
        {
            var bytes = Encoding.UTF8.GetByteCount(text);
            Open(sb, open, String.Concat(title, " (", bytes.ToString("#,0", P), bytes == 1 ? " byte)" : " bytes)"));
            var shown = text.Length > MaxShown ? text.Substring(0, MaxShown) : text;
            var fence = new String('`', Math.Max(3, LongestRun(shown, '`') + 1));
            sb.Append(fence).AppendLine(lang).AppendLine(shown).AppendLine(fence).AppendLine();
            if (shown.Length < text.Length)
                sb.Append("*The first ").Append(MaxShown.ToString("#,0", P)).Append(" of ").Append(text.Length.ToString("#,0", P)).AppendLine(" characters are shown.*").AppendLine();
            Close(sb);
        }

        /// <summary>
        /// Start a folded section with its one line summary. The markdown renderer keeps raw html blocks of a single tag only: each tag is on its
        /// own line between blank lines, and the summary is a markdown paragraph between the summary tags
        /// </summary>
        /// <param name="sb">The text</param>
        /// <param name="open">True if it starts open</param>
        /// <param name="summary">The summary (markdown, escaped)</param>
        static void Open(StringBuilder sb, bool open, String summary)
            => sb.AppendLine(open ? "<details open>" : "<details>").AppendLine().AppendLine("<summary>").AppendLine().AppendLine(summary).AppendLine().AppendLine("</summary>").AppendLine();

        /// <summary>
        /// End a folded section
        /// </summary>
        static void Close(StringBuilder sb)
            => sb.AppendLine("</details>").AppendLine();

        static bool IsJson(String s)
        {
            var t = s.AsSpan().TrimStart();
            return (t.Length > 0) && ((t[0] == '{') || (t[0] == '[') || (t[0] == '"'));
        }

        static int LongestRun(String s, char c)
        {
            int max = 0, run = 0;
            foreach (var x in s)
            {
                if (x == c)
                {
                    if (++run > max)
                        max = run;
                }
                else
                    run = 0;
            }
            return max;
        }

    }


}
