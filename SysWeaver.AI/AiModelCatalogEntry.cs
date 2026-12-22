using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// A row of the model catalog page of <see cref="AiModelsService"/>: an <see cref="AiModelInfo"/> of the <see cref="AiModelCatalog"/> and whether
    /// the AI services of its provider allow it.
    /// All costs are in USD per million (1M) tokens, null if unknown (or not applicable).
    /// </summary>
    [SysWeaver.Data.TableDataCard("+info@ai/cards/models")]
    [SysWeaver.Data.TableDataPrimaryKey(nameof(Id))]
    [SysWeaver.Data.TableDataDefaultOrder("-" + nameof(Released), nameof(Provider), nameof(Id))]
    public sealed class AiModelCatalogEntry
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
        /// True if an AI service of the model's provider doesn't allow it (<see cref="AiServiceParams.AllowedModels"/>, <see cref="AiServiceParams.BlockedModels"/>)
        /// </summary>
        [SysWeaver.Data.TableDataBoolean("Blocked", "Allowed", "error", "-", "An AI service of the provider doesn't allow this model (see Blocked by)", null, "If an AI service allows the model")]
        public bool Blocked;

        /// <summary>
        /// The names of the AI services that don't allow the model, comma separated, null if none
        /// </summary>
        public String BlockedBy;

        /// <summary>
        /// A human readable name of the model (if known), ex: "GPT-6.2 Sol"
        /// </summary>
        public String Name;

        /// <summary>
        /// The day the model was released (if known), or the day it was first seen
        /// </summary>
        [SysWeaver.Data.TableDataSortDesc]
        public DateOnly? Released;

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
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>: 1,000,000 input, 10,000,000 cached input and 100,000 output tokens), if known
        /// </summary>
        [TableDataReferenceCost]
        public double? ReferenceCost;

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
        /// Create a row
        /// </summary>
        /// <param name="m">The catalog information</param>
        /// <param name="blockedBy">The names of the AI services that don't allow the model, comma separated, null if none</param>
        /// <returns>The row</returns>
        internal static AiModelCatalogEntry From(AiModelInfo m, String blockedBy)
            => new AiModelCatalogEntry
            {
                Id = m.Id,
                Provider = m.Provider,
                Name = m.Name,
                Released = AiModelCatalog.GetReleased(m.Id),
                Features = m.Features,
                ReasoningEfforts = m.ReasoningEfforts,
                InputTokenLimit = m.InputTokenLimit,
                OutputTokenLimit = m.OutputTokenLimit,
                InputCost = m.InputCost,
                OutputCost = m.OutputCost,
                CachedInputCost = m.CachedInputCost,
                ReferenceCost = m.ReferenceCost,
                CacheWriteCost = m.CacheWriteCost,
                CacheWriteLongCost = m.CacheWriteLongCost,
                AudioInputCost = m.AudioInputCost,
                AudioOutputCost = m.AudioOutputCost,
                ImageInputCost = m.ImageInputCost,
                ImageOutputCost = m.ImageOutputCost,
                LongContextAbove = m.LongContextAbove,
                LongInputCost = m.LongInputCost,
                LongOutputCost = m.LongOutputCost,
                LongCachedInputCost = m.LongCachedInputCost,
                Blocked = !String.IsNullOrEmpty(blockedBy),
                BlockedBy = blockedBy,
            };
    }
}
