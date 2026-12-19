using Google.GenAI;
using Google.GenAI.Types;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// A query session using the Google (Gemini) generate content API
    /// </summary>
    public class GoogleQuerySession : AiQuerySessionBase
    {
        /// <summary>
        /// Create a query session
        /// </summary>
        /// <param name="c">The Google GenAI client to use</param>
        /// <param name="p">Session parameters (model, reasoning, service tier)</param>
        /// <param name="toolCache">Optional cache for tool results</param>
        /// <param name="monitor">Optional performance monitor</param>
        /// <param name="memory">Optional AI memory</param>
        public GoogleQuerySession(Client c, GoogleSessionParams p, IAiToolCache toolCache = null, PerfMonitor monitor = null, IAiMemory memory = null)
            : this(c, p, GoogleModels.GetOptions(p.Model), toolCache, monitor, memory)
        {
        }

        GoogleQuerySession(Client c, GoogleSessionParams p, GoogleModels.Opt o, IAiToolCache toolCache, PerfMonitor monitor, IAiMemory memory)
            : base(p.Model, o.Temp, o.System, o.PTools, toolCache, monitor, memory)
        {
            Thinking = GoogleModels.GetThinking(o.Thinking, p.Reasoning ?? AiReasoning.Low);
            Tier = GoogleModels.GetTier(p.Tier ?? GoogleServiceTier.Default);
            Client = c;
        }

        /// <summary>
        /// The Google GenAI client used by this session
        /// </summary>
        protected readonly Client Client;
        readonly ThinkingConfig Thinking;
        readonly ServiceTier? Tier;

        /// <inheritdoc />
        public override String SystemPrompt { get; set; }

        /// <summary>
        /// Create the generate content config for a request (tools, temperature, thinking, service tier and system prompt)
        /// </summary>
        /// <returns>The config</returns>
        protected GenerateContentConfig CreateConfig()
            => GoogleModels.BuildConfig(GetTools(), HaveTemperature, Temperature, Thinking, Tier, SupportSystemRole ? SystemPrompt : null);

        /// <summary>
        /// Perform a query
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements</param>
        /// <param name="cancel">Stops the query</param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        /// <exception cref="Exception"></exception>
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var sp = SystemPrompt;
            var prefix = ((!SupportSystemRole) && (!String.IsNullOrEmpty(sp))) ? GoogleModels.CreateTextContent(GoogleModels.RoleUser, sp) : null;
            var history = new List<Content> { GoogleModels.CreateUserContent(text, extraData, null) };
            var sb = new StringBuilder();
            var config = CreateConfig();
            var err = await GoogleModels.Run(Client, Model, () => Task.FromResult(config), prefix, history,
                calls => AiCalls(calls, null, debug, null, cancel),
                null, Monitor, debug, onUsage, null, null, sb, cancel).ConfigureAwait(false);
            return err ?? sb.ToString();
        }
    }
}
