using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// A query session using a local LLM (LLamaSharp)
    /// </summary>
    public class LlamaSharpQuerySession : AiQuerySessionBase
    {
        /// <summary>
        /// Create a query session
        /// </summary>
        /// <param name="model">The loaded model to use</param>
        /// <param name="toolCache">Optional cache for tool results</param>
        /// <param name="monitor">Optional performance monitor</param>
        /// <param name="memory">Optional AI memory</param>
        public LlamaSharpQuerySession(LlamaSharpModel model, IAiToolCache toolCache = null, PerfMonitor monitor = null, IAiMemory memory = null)
            : base(model.Name, true, model.Llm.SupportSystemRole, model.Llm.SupportTools ? true : null, toolCache, monitor, memory)
        {
            LlmModel = model;
        }

        /// <summary>
        /// The loaded model used by this session
        /// </summary>
        protected readonly LlamaSharpModel LlmModel;

        /// <inheritdoc />
        public override String SystemPrompt { get; set; }

        /// <summary>
        /// Perform a query
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements (only text is supported)</param>
        /// <param name="cancel">Stops the query</param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var history = new List<LlamaSharpMessage> { LlamaSharpModel.CreateUserMessage(text, extraData, null) };
            var sb = new StringBuilder();
            var sp = SystemPrompt;
            var err = await LlmModel.Run(() => Task.FromResult(sp), history, GetTools, Temperature,
                calls => AiCalls(calls, null, debug, null, cancel),
                null, Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }
    }
}
