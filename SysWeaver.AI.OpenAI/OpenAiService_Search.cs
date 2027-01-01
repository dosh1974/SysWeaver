using OpenAI.Responses;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
#pragma warning disable OPENAI001, SCME0001

    public sealed partial class OpenAiService
    {
        /// <inheritdoc />
        //  (other servers with the same API have no search)
        protected override bool HasSearch => IsOpenAiServer;

        /// <inheritdoc />
        protected override bool HasImageSearch => true;

        /// <summary>
        /// The most pictures of a search
        /// </summary>
        const int MaxSearchImages = 6;

        /// <summary>
        /// Add the pictures that a search call found (the library has no properties for them)
        /// </summary>
        static void AddImages(List<AiSearchImage> images, WebSearchCallResponseItem call)
        {
            using var d = JsonDocument.Parse(ModelReaderWriter.Write(call));
            if (!d.RootElement.TryGetProperty("results", out var results) || (results.ValueKind != JsonValueKind.Array))
                return;
            foreach (var x in results.EnumerateArray())
            {
                String get(String name) => x.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.String) ? v.GetString() : null;
                if (get("type") == "image_result")
                    images.Add(new AiSearchImage { Url = get("image_url"), Page = get("source_website_url"), Caption = get("caption") });
            }
        }

        /// <summary>
        /// Search with the web search tool of the responses API (the model searches, opens pages and looks for text in them)
        /// </summary>
        protected override async Task<AiSearchResult> SearchCore(AiSearchRequest request)
        {
            var model = request.Model;
            var o = OpenAiModels.GetOptions(model);
            var prompt = GetSearchPrompt(request);
            var tool = ResponseTool.CreateWebSearchTool();
            if (request.AllowedDomains.Count > 0)
                tool.Filters = new WebSearchToolFilters { AllowedDomains = request.AllowedDomains.ToList() };
            else if (request.BlockedDomains.Count > 0)
            {
                //  (the library has no property for it)
                var f = new WebSearchToolFilters();
                f.Patch.Set("$.blocked_domains"u8, BinaryData.FromString(JsonSerializer.Serialize(request.BlockedDomains)));
                tool.Filters = f;
            }
            if (request.Images)
            {
                tool.Patch.Set("$.search_content_types"u8, BinaryData.FromString("[\"text\",\"image\"]"));
                tool.Patch.Set("$.image_settings"u8, BinaryData.FromString("{\"max_results\":" + MaxSearchImages + ",\"caption\":true}"));
            }
            var options = new CreateResponseOptions(model, [ResponseItem.CreateUserMessageItem(o.System ? request.Query : String.Concat(prompt, "\n\n", request.Query))])
            {
                StoredOutputEnabled = false,
                ServiceTier = o.HaveTiers ? OpenAiModels.ResponseTiers[(int)DefaultTier] : null,
                //  (opening a page and searching in it are calls too)
                MaxToolCallCount = request.MaxSearches.Value * 2,
            };
            if (o.System)
                options.Instructions = prompt;
            if (o.CanReason)
                options.ReasoningOptions = new ResponseReasoningOptions
                {
                    ReasoningEffortLevel = OpenAiModels.ResponseReasoningLevels[(int)o.GetReasoning(request.Reasoning.Value)],
                };
            options.Tools.Add(tool);
            if (request.Images)
                options.IncludedProperties.Add(new IncludedResponseProperty("web_search_call.results"));
            var client = CreateResponsesClient();
            ResponseResult r = null;
            await Backoff.Run(options.Model, ChatLock, async () => r = (await client.CreateResponseAsync(options, request.Cancel).ConfigureAwait(false)).Value, null, null, request.Cancel).ConfigureAwait(false);
            if (r.Status == ResponseStatus.Failed)
                throw new Exception(r.Error == null ? "The web search failed" : String.Concat("The web search failed: ", r.Error.Code.ToString(), " - ", r.Error.Message));
            var text = new StringBuilder();
            var sources = new List<AiSearchSource>();
            var images = new List<AiSearchImage>();
            int searches = 0;
            foreach (var x in r.OutputItems)
            {
                switch (x)
                {
                    case WebSearchCallResponseItem w:
                        if (w.Action is WebSearchSearchAction)
                            ++searches;
                        if (request.Images)
                            AddImages(images, w);
                        break;
                    case MessageResponseItem m:
                        foreach (var c in m.Content)
                        {
                            if (c.Kind == ResponseContentPartKind.Refusal)
                                throw new AiCompletionException("Model refused to search: " + c.Refusal, "refusal");
                            if (c.Kind != ResponseContentPartKind.OutputText)
                                continue;
                            text.Append(c.Text);
                            foreach (var a in c.OutputTextAnnotations.OfType<UriCitationMessageAnnotation>())
                                sources.Add(new AiSearchSource { Url = a.Uri?.OriginalString, Title = a.Title });
                        }
                        break;
                }
            }
            return new AiSearchResult
            {
                Text = text.ToString(),
                Sources = sources.ToArray(),
                Images = images.ToArray(),
                Searches = searches,
                InputTokens = r.Usage?.InputTokenCount ?? 0,
                CachedTokens = r.Usage?.InputTokenDetails?.CachedTokenCount ?? 0,
                OutputTokens = r.Usage?.OutputTokenCount ?? 0,
            };
        }
    }
}
