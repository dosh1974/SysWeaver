using Google.GenAI.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public sealed partial class GoogleAiService
    {
        /// <inheritdoc />
        protected override bool HasSearch => true;

        /// <inheritdoc />
        //  (the terms of the search: the results may only be shown unmodified to the user that asked, with Google's search suggestions)
        protected override bool SearchOnlyWhenChosen => true;

        /// <inheritdoc />
        protected override double SearchCost => 0.014;

        /// <summary>
        /// Search with "Grounding with Google Search". The API has no domain filter or search limit: they are given as instructions.
        /// </summary>
        protected override async Task<AiSearchResult> SearchCore(AiSearchRequest request)
        {
            var model = request.Model;
            var o = GoogleModels.GetOptions(model);
            var prompt = GetSearchPrompt(request, true);
            var config = GoogleModels.BuildConfig(null, false, 1, GoogleModels.GetThinking(o.Thinking, request.Reasoning.Value), GoogleModels.GetTier(DefaultTier), o.System ? prompt : null);
            config.Tools = [new Tool { GoogleSearch = new GoogleSearch() }];
            var contents = new List<Content>
            {
                new Content { Role = "user", Parts = [new Part { Text = o.System ? request.Query : String.Concat(prompt, "\n\n", request.Query) }] },
            };
            GenerateContentResponse r = null;
            await Backoff.Run(model, ChatLock, async () => r = await Client.Models.GenerateContentAsync(model, contents, config, request.Cancel).ConfigureAwait(false), null, null, request.Cancel).ConfigureAwait(false);
            var blocked = r.PromptFeedback?.BlockReason;
            if (blocked != null)
                throw new AiCompletionException("Model refused to search: " + blocked.Value, "content_filter");
            var c = r.Candidates?.FirstOrDefault();
            var text = new StringBuilder();
            foreach (var p in c?.Content?.Parts ?? [])
                if (IsText(p))
                    text.Append(p.Text);
            var g = c?.GroundingMetadata;
            var usage = r.UsageMetadata;
            return new AiSearchResult
            {
                Text = text.ToString(),
                Sources = g?.GroundingChunks?.Where(x => x.Web != null).Select(x => new AiSearchSource { Url = x.Web.Uri, Title = x.Web.Title }).ToArray(),
                Searches = g?.WebSearchQueries?.Count ?? 0,
                InputTokens = (usage?.PromptTokenCount ?? 0) + (usage?.ToolUsePromptTokenCount ?? 0),
                CachedTokens = usage?.CachedContentTokenCount ?? 0,
                OutputTokens = (usage?.CandidatesTokenCount ?? 0) + (usage?.ThoughtsTokenCount ?? 0),
            };
        }
    }
}
