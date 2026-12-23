using System;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// A large language model of an AI service with its usage, a row of the "LLM models" table (<see cref="AiModelsService.GetLlmModelTable"/>)
    /// </summary>
    [TableDataCard("llm@ai/cards/models")]
    [TableDataPrimaryKey(nameof(Service), nameof(Id))]
    [TableDataDefaultOrder("-" + nameof(Released), nameof(Blocked), nameof(Service), nameof(Id))]
    public sealed class AiLlmModelEntry
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Service, ": ", Id);

        /// <summary>
        /// True if the model has been used since the service started (the row is marked)
        /// </summary>
        [TableDataHide]
        [TableDataMarkRow]
        public bool Used;

        /// <summary>
        /// The icon of the provider (see <see cref="AiServiceBase.IconUrl"/>), null if it has none
        /// </summary>
        [TableDataNoTitle]
        [TableDataImg("{0}", "", "{1}", 24, 24)]
        public String Icon;

        /// <summary>
        /// The name of the AI service that has the model
        /// </summary>
        public String Service;

        /// <summary>
        /// The model id, this is the value to use as the model in a session, ex: "gpt-4.1"
        /// </summary>
        public String Id;

        /// <summary>
        /// True if the service doesn't allow the model (AiServiceParams.AllowedModels, AiServiceParams.BlockedModels): it isn't listed anywhere else and can't be used
        /// </summary>
        [TableDataBoolean("Blocked", "Allowed", "error", "-", "The AI service doesn't allow this model: it isn't listed anywhere else and can't be used", null, "If an AI service allows the model")]
        public bool Blocked;

        /// <summary>
        /// A human readable name of the model (if available)
        /// </summary>
        public String Name;

        /// <summary>
        /// The day the model was released (if known), or the day it was first seen
        /// </summary>
        [TableDataSortDesc]
        public DateOnly? Released;

        /// <summary>
        /// Comma separated feature tags (see <see cref="AiModelFeatures"/>), ex: "text,image,pdf,reasoning,tools", empty if unknown
        /// </summary>
        [TableDataTags]
        public String Features;

        /// <summary>
        /// Comma separated reasoning efforts that the model accepts, ex: "low,medium,high", empty if unknown or none
        /// </summary>
        [TableDataTags]
        public String ReasoningEfforts;

        /// <summary>
        /// The maximum number of input tokens (if known)
        /// </summary>
        [TableDataNumber]
        public int? InputTokenLimit;

        /// <summary>
        /// The maximum number of output tokens (if known)
        /// </summary>
        [TableDataNumber]
        public int? OutputTokenLimit;

        /// <summary>
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>: 1,000,000 input, 10,000,000 cached input and 100,000 output tokens), if known
        /// </summary>
        [TableDataReferenceCost]
        public double? ReferenceCost;

        /// <summary>
        /// The cost of input tokens in USD per million tokens (if known)
        /// </summary>
        [TableDataTokenCost]
        public double? InputCost;

        /// <summary>
        /// The cost of output tokens in USD per million tokens (if known)
        /// </summary>
        [TableDataTokenCost]
        public double? OutputCost;

        /// <summary>
        /// The cost of cached input tokens in USD per million tokens (if known)
        /// </summary>
        [TableDataTokenCost]
        public double? CachedInputCost;

        /// <summary>
        /// The number of requests since the service started (a request with tool calls can make several calls to the model)
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long Requests;

        /// <summary>
        /// The number of input tokens used since the service started, the cached ones included
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long InputTokens;

        /// <summary>
        /// The number of input tokens that were read from the provider's prompt cache since the service started
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long CachedTokens;

        /// <summary>
        /// The number of output tokens (reasoning included) used since the service started
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long OutputTokens;

        /// <summary>
        /// The number of web searches made since the service started
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long Searches;

        /// <summary>
        /// The estimated spend in USD since the service started (from the token costs at the time of use), empty if the costs are unknown
        /// </summary>
        [TableDataSpend]
        [TableDataSortDesc]
        public double? Spend;

        /// <summary>
        /// When the model was last used
        /// </summary>
        [TableDataSortDesc]
        public DateTime? LastUsed;

        /// <summary>
        /// The name of the user that last used the model, empty if unknown (ex: a background task)
        /// </summary>
        public String LastUser;

        /// <summary>
        /// The organization that owns the model (if available)
        /// </summary>
        [TableDataHide]
        public String Owner;

        /// <summary>
        /// True if the model supports thinking (reasoning), empty if unknown
        /// </summary>
        [TableDataHide]
        public bool? CanReason;

        /// <summary>
        /// When the model was created (if available)
        /// </summary>
        [TableDataHide]
        public DateTime? Created;

        /// <summary>
        /// A description of the model (if available)
        /// </summary>
        [TableDataHide]
        public String Description;

        /// <summary>
        /// Create a row
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="icon">The url of the provider's icon, null if none</param>
        /// <param name="m">The model</param>
        /// <param name="blocked">True if the service doesn't allow the model</param>
        /// <param name="usage">The usage of the model, null if it hasn't been used</param>
        /// <returns>The row</returns>
        internal static AiLlmModelEntry From(String service, String icon, AiLlmModel m, bool blocked, AiModelUsage.Stats usage)
        {
            var e = new AiLlmModelEntry
            {
                Icon = icon,
                Service = service,
                Id = m.Id,
                Blocked = blocked,
                Name = m.Name,
                Features = m.Features,
                ReasoningEfforts = m.ReasoningEfforts,
                InputTokenLimit = m.InputTokenLimit,
                OutputTokenLimit = m.OutputTokenLimit,
                InputCost = m.InputCost,
                OutputCost = m.OutputCost,
                CachedInputCost = m.CachedInputCost,
                ReferenceCost = m.ReferenceCost ?? AiReferenceCost.Of(m.InputCost, m.CachedInputCost, m.OutputCost),
                Owner = m.Owner,
                CanReason = m.CanReason,
                Created = m.Created,
                Released = AiModelCatalog.GetReleased(m.Id, m.Created),
                Description = m.Description,
            };
            if ((usage != null) && ((usage.InputTokens + usage.OutputTokens) > 0))
            {
                e.Used = true;
                e.Requests = usage.Requests;
                e.InputTokens = usage.InputTokens;
                e.CachedTokens = usage.CachedTokens;
                e.OutputTokens = usage.OutputTokens;
                e.Searches = usage.Searches;
                e.Spend = usage.Spend;
                e.LastUsed = usage.LastUsed;
                e.LastUser = usage.LastUser;
            }
            return e;
        }
    }

    /// <summary>
    /// An image model of an AI service with its usage, a row of the "Image models" table (<see cref="AiModelsService.GetImageModelTable"/>)
    /// </summary>
    [TableDataCard("+image@ai/cards/models")]
    [TableDataPrimaryKey(nameof(Service), nameof(Id))]
    [TableDataDefaultOrder("-" + nameof(Released), nameof(Blocked), nameof(Service), nameof(Id))]
    public sealed class AiImageModelEntry
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Service, ": ", Id);

        /// <summary>
        /// True if the model has been used since the service started (the row is marked)
        /// </summary>
        [TableDataHide]
        [TableDataMarkRow]
        public bool Used;

        /// <summary>
        /// The icon of the provider (see <see cref="AiServiceBase.IconUrl"/>), null if it has none
        /// </summary>
        [TableDataNoTitle]
        [TableDataImg("{0}", "", "{1}", 24, 24)]
        public String Icon;

        /// <summary>
        /// The name of the AI service that has the model
        /// </summary>
        public String Service;

        /// <summary>
        /// The model id, this is the value to use as the image model, ex: "gpt-image-2"
        /// </summary>
        public String Id;

        /// <summary>
        /// True if the service doesn't allow the model (AiServiceParams.AllowedImageModels, AiServiceParams.BlockedImageModels): it isn't listed anywhere else and can't be used
        /// </summary>
        [TableDataBoolean("Blocked", "Allowed", "error", "-", "The AI service doesn't allow this model: it isn't listed anywhere else and can't be used", null, "If an AI service allows the model")]
        public bool Blocked;

        /// <summary>
        /// A human readable name of the model (if available)
        /// </summary>
        public String Name;

        /// <summary>
        /// The day the model was released (if known), or the day it was first seen
        /// </summary>
        [TableDataSortDesc]
        public DateOnly? Released;

        /// <summary>
        /// True if the model can edit images (image to image)
        /// </summary>
        public bool CanEdit;

        /// <summary>
        /// The number of generated or edited images since the service started
        /// </summary>
        [TableDataNumber]
        [TableDataSortDesc]
        public long Images;

        /// <summary>
        /// When the model was last used
        /// </summary>
        [TableDataSortDesc]
        public DateTime? LastUsed;

        /// <summary>
        /// The name of the user that last used the model, empty if unknown (ex: a background task)
        /// </summary>
        public String LastUser;

        /// <summary>
        /// The organization that owns the model (if available)
        /// </summary>
        public String Owner;

        /// <summary>
        /// When the model was created (if available)
        /// </summary>
        [TableDataHide]
        public DateTime? Created;

        /// <summary>
        /// A description of the model (if available)
        /// </summary>
        [TableDataHide]
        public String Description;

        /// <summary>
        /// Create a row
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="icon">The url of the provider's icon, null if none</param>
        /// <param name="m">The model</param>
        /// <param name="canEdit">True if the model can edit images</param>
        /// <param name="blocked">True if the service doesn't allow the model</param>
        /// <param name="usage">The usage of the model, null if it hasn't been used</param>
        /// <returns>The row</returns>
        internal static AiImageModelEntry From(String service, String icon, AiImageModel m, bool canEdit, bool blocked, AiModelUsage.Stats usage)
        {
            var e = new AiImageModelEntry
            {
                Icon = icon,
                Service = service,
                Id = m.Id,
                Blocked = blocked,
                Name = m.Name,
                CanEdit = canEdit,
                Owner = m.Owner,
                Created = m.Created,
                Released = AiModelCatalog.GetReleased(m.Id, m.Created),
                Description = m.Description,
            };
            if ((usage != null) && (usage.Images > 0))
            {
                e.Used = true;
                e.Images = usage.Images;
                e.LastUsed = usage.LastUsed;
                e.LastUser = usage.LastUser;
            }
            return e;
        }
    }
}
