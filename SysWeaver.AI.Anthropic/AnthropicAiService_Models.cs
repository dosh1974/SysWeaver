using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public sealed partial class AnthropicAiService
    {
        /// <inheritdoc />
        protected override async Task<AiModels> FetchModels()
        {
            List<AiLlmModel> llms = new();
            List<AiModelInfo> infos = new();
            var page = await Client.Models.List().ConfigureAwait(false);
            for (; ; )
            {
                foreach (var m in page.Items)
                {
                    var id = m.ID;
                    if (String.IsNullOrEmpty(id))
                        continue;
                    llms.Add(new AiLlmModel
                    {
                        Id = id,
                        Name = m.DisplayName,
                        Owner = "anthropic",
                        Created = m.CreatedAt.UtcDateTime,
                        InputTokenLimit = ToInt(m.MaxInputTokens),
                        OutputTokenLimit = ToInt(m.MaxTokens),
                        CanReason = AnthropicModels.GetOptions(id).Thinking != AnthropicModels.ThinkingTypes.None,
                    });
                    infos.Add(GetModelInfo(m));
                }
                if (!page.HasNext())
                    break;
                page = await page.Next().ConfigureAwait(false);
            }
            llms.Sort((a, b) => String.CompareOrdinal(a.Id, b.Id));
            //  The API have no image generation models
            return new AiModels(llms.ToArray(), null, infos);
        }

        /// <summary>
        /// Get what the Models API tells about a model (the capabilities) for the model catalog
        /// </summary>
        /// <param name="m">The model</param>
        /// <returns>The model information</returns>
        static AiModelInfo GetModelInfo(Anthropic.Models.Models.ModelInfo m)
        {
            var tags = new List<String>
            {
                AiModelFeatures.Text,
                AiModelFeatures.TextOut,
                AiModelFeatures.Tools,
            };
            var c = m.Capabilities;
            if (c != null)
            {
                AiModelFeatures.Assert(tags, AiModelFeatures.Image, c.ImageInput?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.Pdf, c.PdfInput?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.Reasoning, c.Thinking?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.Structured, c.StructuredOutputs?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.Batch, c.Batch?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.WebSearch, c.ServerTools?.WebSearch?.Supported);
                AiModelFeatures.Assert(tags, AiModelFeatures.CodeExecution, c.ServerTools?.CodeExecution?.Supported);
            }
            String efforts = null;
            var e = c?.Effort;
            if ((e != null) && (e.Supported == true))
            {
                var l = new List<String>();
                if (e.Low?.Supported == true)
                    l.Add("low");
                if (e.Medium?.Supported == true)
                    l.Add("medium");
                if (e.High?.Supported == true)
                    l.Add("high");
                if (e.Xhigh?.Supported == true)
                    l.Add("xhigh");
                if (e.Max?.Supported == true)
                    l.Add("max");
                efforts = AiModelDocParser.JoinReasoningEfforts(l);
            }
            //  The Claude API doesn't take audio or video
            tags.Add("-" + AiModelFeatures.Audio);
            tags.Add("-" + AiModelFeatures.Video);
            AiModelFeatures.Assert(tags, AiModelFeatures.Deprecated, m.DeprecatedAt != null);
            return new AiModelInfo
            {
                Id = m.ID,
                Provider = AiModelProviders.Anthropic,
                Name = m.DisplayName,
                Features = AiModelFeatures.Join(tags),
                ReasoningEfforts = efforts,
                InputTokenLimit = m.MaxInputTokens,
                OutputTokenLimit = m.MaxTokens,
            };
        }

        static int? ToInt(long? v)
            => v.HasValue ? (int)Math.Min(v.Value, int.MaxValue) : null;
    }
}
