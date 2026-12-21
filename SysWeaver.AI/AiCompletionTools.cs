using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Runs the tool calls of a stateless completion (<see cref="IAiService.Complete"/>): for a short task that needs a few tools but no chat
    /// session, ex: a reviewer that may zoom into the image it reviews
    /// </summary>
    public static class AiCompletionTools
    {
        /// <summary>
        /// Complete a request and run the tool calls the model makes, round after round, until it answers. The last round allows no tools, so
        /// the model always answers with text. The tools run with the given http request (the tools that need a chat find it there).
        /// </summary>
        /// <param name="ai">The service to complete with</param>
        /// <param name="request">The request; its <see cref="AiCompletionRequest.Tools"/> and <see cref="AiCompletionRequest.ToolChoice"/> are set here,
        /// its messages get the tool calls and their results</param>
        /// <param name="tools">The tools the model may call (each with an invoker: <see cref="AiTool.FromMethod"/>)</param>
        /// <param name="httpRequest">The http request the tools run with</param>
        /// <param name="maxToolRounds">The most rounds of tool calls, after that the model must answer</param>
        /// <param name="attach">Optional: the attachments of a tool result (ex: the images a tool made, so the model sees them), null for none</param>
        /// <returns>The final result, with the tokens of every round added up</returns>
        public static async Task<AiCompletionResult> CompleteWithTools(this IAiService ai, AiCompletionRequest request, IReadOnlyList<AiTool> tools,
            HttpServerRequest httpRequest, int maxToolRounds = 3, Func<String, Task<List<AiContentPart>>> attach = null)
        {
            ArgumentNullException.ThrowIfNull(ai);
            ArgumentNullException.ThrowIfNull(request);
            var byName = (tools ?? []).Where(x => x?.Invoke != null).ToDictionary(x => x.Name, StringComparer.Ordinal);
            request.Tools = byName.Count > 0 ? byName.Values.Select(x => x.Tool).ToList() : null;
            long input = 0, cached = 0, output = 0;
            for (int round = 0; ; ++round)
            {
                var last = round >= maxToolRounds || byName.Count == 0;
                request.ToolChoice = last ? AiCompletionToolChoices.None : AiCompletionToolChoices.Auto;
                var res = await ai.Complete(request).ConfigureAwait(false);
                input += res.InputTokens;
                cached += res.CachedTokens;
                output += res.OutputTokens;
                var calls = res.ToolCalls;
                if (last || calls == null || calls.Count == 0)
                {
                    res.InputTokens = input;
                    res.CachedTokens = cached;
                    res.OutputTokens = output;
                    return res;
                }
                request.Messages.Add(new AiCompletionMessage
                {
                    Role = AiCompletionRoles.Assistant,
                    Text = res.Text,
                    ToolCalls = calls,
                });
                var results = await Task.WhenAll(calls.Select(c => Run(byName, c, httpRequest, attach))).ConfigureAwait(false);
                for (int i = 0; i < calls.Count; ++i)
                    request.Messages.Add(new AiCompletionMessage
                    {
                        Role = AiCompletionRoles.Tool,
                        Name = calls[i].Name,
                        ToolCallId = calls[i].Id,
                        Text = results[i].Text,
                        Parts = results[i].Parts,
                    });
            }
        }

        static async Task<(String Text, List<AiContentPart> Parts)> Run(Dictionary<String, AiTool> tools, AiCompletionToolCall call, HttpServerRequest httpRequest,
            Func<String, Task<List<AiContentPart>>> attach)
        {
            if (!tools.TryGetValue(call.Name ?? "", out var tool))
                return ("Error: there is no tool " + call.Name.ToQuoted(), null);
            String text;
            try
            {
                text = await tool.Invoke(BinaryData.FromString(String.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments), httpRequest).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ("Error: " + ex.SafeMessage(), null);
            }
            List<AiContentPart> parts = null;
            if (attach != null)
            {
                try
                {
                    parts = await attach(text).ConfigureAwait(false);
                }
                catch
                {
                }
            }
            return (text, parts is { Count: > 0 } ? parts : null);
        }
    }
}
