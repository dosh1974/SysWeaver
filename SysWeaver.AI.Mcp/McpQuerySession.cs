using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// A query session answered by the external agent of <see cref="McpAiService"/>: each query is a one-off session of its own (a step of kind
    /// Query). The agent is the one of the chat whose tool makes the query (or, outside of a chat, the agent of the user of the
    /// <see cref="AiUsageScope"/>).
    /// </summary>
    public sealed class McpQuerySession : AiQuerySessionBase
    {
        internal McpQuerySession(McpAiService service, String model)
            : base(model, false, true, true, service, service.PerfMon, null)
        {
            Service = service;
        }

        readonly McpAiService Service;

        /// <inheritdoc />
        protected override async Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var _a = Monitor?.Track(nameof(Query));
            var box = Service.GetQueryMailbox(null);
            var c = new McpAiConversation(Service.NextSessionId('q'), McpAiSessionKinds.Query, Service.Params)
            {
                Title = "A question (one answer): answer it as the system prompt says",
            };
            McpAiService.SetOwner(c, box);
            c.Add(new McpAiMsg { Role = McpAiRoles.User, Text = McpAiRunner.WithTextParts(text, extraData), Files = McpAiRunner.Files(c, extraData) });
            var sb = new StringBuilder();
            try
            {
                var err = await McpAiRunner.Run(Service, box, c, Model, SystemPrompt, GetTools, calls => AiCalls(calls, null, debug, null, cancel), null, null, sb, debug, onUsage, cancel).ConfigureAwait(false);
                return err ?? sb.ToString();
            }
            finally
            {
                box.Unregister(c);
            }
        }
    }
}
