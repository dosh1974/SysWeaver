using Anthropic.Models.Messages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public sealed partial class AnthropicAiService
    {
        /// <inheritdoc />
        protected override bool HasSearch => true;

        /// <summary>
        /// Search with the web search server tool (the version that every model supports)
        /// </summary>
        protected override async Task<AiSearchResult> SearchCore(AiSearchRequest request)
        {
            var model = request.Model;
            var s = AnthropicModels.GetSettings(AnthropicModels.GetOptions(model), request.Reasoning.Value, DefaultMaxTokens);
            var tool = new WebSearchTool20250305 { MaxUses = request.MaxSearches.Value };
            if (request.AllowedDomains.Count > 0)
                tool = tool with { AllowedDomains = request.AllowedDomains.ToArray() };
            else if (request.BlockedDomains.Count > 0)
                tool = tool with { BlockedDomains = request.BlockedDomains.ToArray() };
            var p = AnthropicModels.BuildParams(model, s, GetSearchPrompt(request), null, AiCompletionToolChoices.Auto, null,
                [new UserMessageParam { Content = request.Query }], false) with { Tools = [tool] };
            Anthropic.Models.Messages.Message r = null;
            await Backoff.Run(model, ChatLock, async () => r = await AnthropicModels.Send(Client, p, null, request.Cancel).ConfigureAwait(false), null, null, request.Cancel).ConfigureAwait(false);
            var err = AnthropicModels.GetStopError(r);
            if ((err != null) && err.StartsWith(AnthropicModels.ContentFilterError, StringComparison.Ordinal))
                throw new AiCompletionException(err.Substring(7), "content_filter");
            var text = new StringBuilder();
            var sources = new List<AiSearchSource>();
            int searches = 0;
            foreach (var b in r.Content)
            {
                if (b.TryPickWebSearchToolResult(out var w))
                {
                    //  (a failed search isn't paid)
                    if (w.Content.TryPickWebSearchResultBlocks(out var _))
                        ++searches;
                    //  (what it wrote before a search is about the search, not a part of the answer)
                    text.Clear();
                    sources.Clear();
                    continue;
                }
                if (!b.TryPickText(out var t))
                    continue;
                text.Append(t.Text);
                //  The claims have their sources beside the text: added as links, like the other providers do
                var added = new HashSet<String>(StringComparer.Ordinal);
                foreach (var c in t.Citations ?? [])
                {
                    if (!c.TryPickCitationsWebSearchResultLocation(out var l) || !Uri.TryCreate(l.Url, UriKind.Absolute, out var u) || !added.Add(l.Url))
                        continue;
                    sources.Add(new AiSearchSource { Url = l.Url, Title = l.Title });
                    text.Append(" ([").Append(u.Host).Append("](").Append(l.Url.Replace("(", "%28").Replace(")", "%29")).Append("))");
                }
            }
            var (tin, tcached, tout) = AnthropicModels.GetUsage(r);
            return new AiSearchResult
            {
                Text = text.ToString(),
                Sources = sources.ToArray(),
                Searches = searches,
                InputTokens = tin,
                CachedTokens = tcached,
                OutputTokens = tout,
            };
        }
    }
}
