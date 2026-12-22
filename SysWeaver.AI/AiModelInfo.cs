using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// What a model can do and what it costs, as kept in the <see cref="AiModelCatalog"/>.
    /// The provider API's rarely report this, so it's compiled from the provider API's, the official documentation pages and other sources.
    /// All costs are in USD per million (1M) tokens, null if unknown (or not applicable).
    /// </summary>
    [SysWeaver.Data.TableDataCard("+info@ai/cards/models")]
    public sealed class AiModelInfo
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Id, " [", Features, ']');

        /// <summary>
        /// The model id (the key), ex: "gpt-6.2-sol", "claude-opus-5-5", "gemini-4-carbon"
        /// </summary>
        public String Id;

        /// <summary>
        /// The provider of the model, one of the AiModelProviders constants, ex: "openai", "anthropic" or "google"
        /// </summary>
        public String Provider;

        /// <summary>
        /// A human readable name of the model (if known), ex: "GPT-6.2 Sol"
        /// </summary>
        public String Name;

        /// <summary>
        /// Comma separated feature tags, see <see cref="AiModelFeatures"/>, ex: "text,image,pdf,reasoning,tools".
        /// When pushed to the catalog a tag can be prefixed with a '-' to state that the model doesn't have that feature (ex: "-audio").
        /// </summary>
        [SysWeaver.Data.TableDataTags]
        public String Features;

        /// <summary>
        /// Comma separated reasoning (thinking) effort levels that the model accepts, in the provider's own names, from the least to the most effort, null if unknown.
        /// Ex: "none,low,medium,high,xhigh,max" (OpenAI), "low,medium,high,xhigh,max" (Anthropic), "low,medium,high" (Google).
        /// See <see cref="AiModelDocParser.ParseReasoningEfforts"/> for the known names.
        /// </summary>
        [SysWeaver.Data.TableDataTags]
        public String ReasoningEfforts;

        /// <summary>
        /// The maximum number of input tokens (if known)
        /// </summary>
        public long? InputTokenLimit;

        /// <summary>
        /// The maximum number of output tokens (if known)
        /// </summary>
        public long? OutputTokenLimit;

        /// <summary>
        /// The day the model was released (if known)
        /// </summary>
        public DateOnly? Released;

        /// <summary>
        /// The day the model was first seen, only set for a model whose release day wasn't known when it was added to the catalog
        /// </summary>
        public DateOnly? FirstSeen;

        #region Costs (USD per 1M tokens)

        /// <summary>
        /// The cost of (text) input tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? InputCost;

        /// <summary>
        /// The cost of (text) output tokens (including reasoning tokens), USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? OutputCost;

        /// <summary>
        /// The cost of cached input tokens (a cache hit), USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? CachedInputCost;

        /// <summary>
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>), from InputCost, CachedInputCost and OutputCost, null if the input
        /// or output cost is unknown
        /// </summary>
        public double? ReferenceCost => AiReferenceCost.Of(InputCost, CachedInputCost, OutputCost);

        /// <summary>
        /// The cost of writing input tokens to the (shortest lived) prompt cache, USD per 1M tokens.
        /// Anthropic: a 5 minute cache write, OpenAI: a 30 minute cache write.
        /// </summary>
        [TableDataTokenCost]
        public double? CacheWriteCost;

        /// <summary>
        /// The cost of writing input tokens to the longer lived prompt cache, USD per 1M tokens.
        /// Anthropic: a 1 hour cache write, OpenAI: a 12 hour cache write.
        /// </summary>
        [TableDataTokenCost]
        public double? CacheWriteLongCost;

        /// <summary>
        /// The cost of audio input tokens, USD per 1M tokens (if different from the text input cost)
        /// </summary>
        [TableDataTokenCost]
        public double? AudioInputCost;

        /// <summary>
        /// The cost of audio output tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? AudioOutputCost;

        /// <summary>
        /// The cost of image input tokens, USD per 1M tokens (if different from the text input cost)
        /// </summary>
        [TableDataTokenCost]
        public double? ImageInputCost;

        /// <summary>
        /// The cost of image output tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? ImageOutputCost;

        /// <summary>
        /// The number of input tokens above which the long context costs (LongInputCost, LongOutputCost, LongCachedInputCost) apply to the whole request
        /// </summary>
        public long? LongContextAbove;

        /// <summary>
        /// The cost of input tokens in a request with more than LongContextAbove input tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? LongInputCost;

        /// <summary>
        /// The cost of output tokens in a request with more than LongContextAbove input tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? LongOutputCost;

        /// <summary>
        /// The cost of cached input tokens in a request with more than LongContextAbove input tokens, USD per 1M tokens
        /// </summary>
        [TableDataTokenCost]
        public double? LongCachedInputCost;

        #endregion//Costs

        /// <summary>
        /// Create a copy
        /// </summary>
        /// <returns>A new instance with the same values</returns>
        public AiModelInfo Clone() => (AiModelInfo)MemberwiseClone();

        /// <summary>
        /// Check if the model has a feature
        /// </summary>
        /// <param name="feature">The feature tag, see <see cref="AiModelFeatures"/>, ex: "image"</param>
        /// <returns>True if the model have the feature</returns>
        public bool Has(String feature) => AiModelFeatures.Has(Features, feature);

        /// <summary>
        /// Estimate the cost of a request (the text token costs, long context costs are used when the input is larger than LongContextAbove)
        /// </summary>
        /// <param name="inputTokens">The number of (uncached) input tokens</param>
        /// <param name="outputTokens">The number of output tokens (including reasoning tokens)</param>
        /// <param name="cachedInputTokens">The number of cached input tokens (cache hits)</param>
        /// <returns>The estimated cost in USD, null if the input or output cost isn't known</returns>
        public double? EstimateCost(long inputTokens, long outputTokens, long cachedInputTokens = 0)
        {
            var i = InputCost;
            var o = OutputCost;
            var c = CachedInputCost;
            var a = LongContextAbove;
            if (a.HasValue && ((inputTokens + cachedInputTokens) > a.Value))
            {
                i = LongInputCost ?? i;
                o = LongOutputCost ?? o;
                c = LongCachedInputCost ?? c;
            }
            if (!(i.HasValue && o.HasValue))
                return null;
            return (inputTokens * i.Value + outputTokens * o.Value + cachedInputTokens * (c ?? i.Value)) * 1e-6;
        }
    }


    /// <summary>
    /// The provider names used in <see cref="AiModelInfo.Provider"/>
    /// </summary>
    public static class AiModelProviders
    {
        /// <summary>
        /// OpenAI (GPT)
        /// </summary>
        public const String OpenAi = "openai";

        /// <summary>
        /// Anthropic (Claude)
        /// </summary>
        public const String Anthropic = "anthropic";

        /// <summary>
        /// Google (Gemini, Gemma)
        /// </summary>
        public const String Google = "google";
    }

}
