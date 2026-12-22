using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Information about a large language model (chat / text generation) available from an AI service
    /// </summary>
    [SysWeaver.Data.TableDataCard("llm@ai/cards/models")]
    public class AiLlmModel
    {
        /// <inheritdoc />
        public override string ToString() => String.IsNullOrEmpty(Name) ? Id : String.Concat(Id, " (", Name, ')');

        /// <summary>
        /// The model id, this is the value to use as the model in a session, ex: "gpt-4.1"
        /// </summary>
        public String Id;

        /// <summary>
        /// A human readable name of the model (if available)
        /// </summary>
        public String Name;

        /// <summary>
        /// A description of the model (if available)
        /// </summary>
        public String Description;

        /// <summary>
        /// The organization that owns the model (if available)
        /// </summary>
        public String Owner;

        /// <summary>
        /// When the model was created (if available)
        /// </summary>
        public DateTime? Created;

        /// <summary>
        /// The day the model was released (if known), or the day it was first seen (<see cref="AiModelCatalog.GetReleased"/>)
        /// </summary>
        public DateOnly? Released;

        /// <summary>
        /// The maximum number of input tokens (if available)
        /// </summary>
        public int? InputTokenLimit;

        /// <summary>
        /// The maximum number of output tokens (if available)
        /// </summary>
        public int? OutputTokenLimit;

        /// <summary>
        /// True if the model supports thinking (reasoning), null if unknown
        /// </summary>
        public bool? CanReason;

        /// <summary>
        /// Comma separated feature tags from the <see cref="AiModelCatalog"/> (see <see cref="AiModelFeatures"/>), ex: "text,image,pdf,reasoning,tools", null if unknown
        /// </summary>
        [SysWeaver.Data.TableDataTags]
        public String Features;

        /// <summary>
        /// Comma separated reasoning efforts that the model accepts (from the <see cref="AiModelCatalog"/>), ex: "low,medium,high", null if unknown or none
        /// </summary>
        [SysWeaver.Data.TableDataTags]
        public String ReasoningEfforts;

        /// <summary>
        /// The cost of input tokens in USD per 1M tokens (from the <see cref="AiModelCatalog"/>), null if unknown
        /// </summary>
        [TableDataTokenCost]
        public double? InputCost;

        /// <summary>
        /// The cost of output tokens in USD per 1M tokens (from the <see cref="AiModelCatalog"/>), null if unknown
        /// </summary>
        [TableDataTokenCost]
        public double? OutputCost;

        /// <summary>
        /// The cost of cached input tokens in USD per 1M tokens (from the <see cref="AiModelCatalog"/>), null if unknown
        /// </summary>
        [TableDataTokenCost]
        public double? CachedInputCost;

        /// <summary>
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>: InputCost * 1,000,000 + CachedInputCost * 10,000,000 + OutputCost * 100,000 tokens),
        /// a single number to compare the prices of models by, null if the input or output cost is unknown
        /// </summary>
        [TableDataReferenceCost]
        public double? ReferenceCost;
    }

}
