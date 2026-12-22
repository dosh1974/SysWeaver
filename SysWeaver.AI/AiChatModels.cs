using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// How the users of a chat may change its model (<see cref="IAiChatSession.ModelOptions"/>)
    /// </summary>
    public sealed class AiChatModelOptions
    {
        /// <summary>
        /// True to have "Model" in the chat menu: a dialog with the models that the user may use
        /// </summary>
        public bool ModelMenu = true;

        /// <summary>
        /// True to have "Reasoning level" in the chat menu: the reasoning efforts of the current model
        /// </summary>
        public bool ReasoningMenu = true;

        /// <summary>
        /// True to show the model, the reasoning effort and the cost of the conversation in the text box of the chat (small and dimmed, in the lower right corner),
        /// to everyone that can join the chat
        /// </summary>
        public bool StatusLine = true;

        /// <summary>
        /// The highest reference cost (USD, see <see cref="AiReferenceCost"/>) of a model that users without an admin role (<see cref="Roles.Admin"/>) may
        /// select, 0 for no limit. It applies in addition to the limits of the AI services (ex: <see cref="AiServiceParams.MaxReferenceCost"/>), a model with an
        /// unknown cost can be selected if its AI service allows that (<see cref="AiServiceParams.AllowUnknownCost"/>).
        /// </summary>
        public double MaxReferenceCost;

        /// <summary>
        /// True to let the users select models of the other AI services of the service manager while the conversation is empty. The chat session is then
        /// replaced by a new one of the same id with the same settings and tools (the old one is disposed): set it to false if a reference to the session is kept.
        /// </summary>
        public bool OtherProviders = true;
    }

    /// <summary>
    /// What the status line of a chat shows (<see cref="AiChatModelOptions.StatusLine"/>)
    /// </summary>
    public sealed class AiChatStatus
    {
        /// <summary>
        /// The id of the model that answers
        /// </summary>
        public String ModelId;

        /// <summary>
        /// The name of the model
        /// </summary>
        public String ModelName;

        /// <summary>
        /// The reasoning effort, null if the model has none to select
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// The estimated cost of the conversation in USD so far: the answers, the agents and the AI requests of the tools (generated images are not included)
        /// </summary>
        public double Cost;

        /// <summary>
        /// True if the cost is higher than <see cref="Cost"/>: some of the used models have an unknown cost
        /// </summary>
        public bool CostIncomplete;
    }

    /// <summary>
    /// Why a model can't be selected in a chat now
    /// </summary>
    public enum AiChatModelBlocks
    {
        /// <summary>
        /// The model can be selected
        /// </summary>
        None,

        /// <summary>
        /// The model is of another provider: a conversation can't be moved to another provider, only an empty chat can change it
        /// </summary>
        Provider,

        /// <summary>
        /// The conversation has content that the model doesn't understand (<see cref="AiChatModel.MissingFeatures"/>)
        /// </summary>
        Features,
    }

    /// <summary>
    /// A model that a user can select in a chat
    /// </summary>
    public sealed class AiChatModel
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Service, ": ", Id);

        /// <summary>
        /// The model id, ex: "gpt-6-luna"
        /// </summary>
        public String Id;

        /// <summary>
        /// The name of the model, the id if it has none
        /// </summary>
        public String Name;

        /// <summary>
        /// A description of the model, null if none
        /// </summary>
        public String Description;

        /// <summary>
        /// The name of the AI service that has the model (identifies the model together with the id)
        /// </summary>
        public String Service;

        /// <summary>
        /// The provider as shown to the user, ex: "OpenAI"
        /// </summary>
        public String Provider;

        /// <summary>
        /// The url of the provider's icon, null if it has none
        /// </summary>
        public String Icon;

        /// <summary>
        /// Comma separated feature tags (see <see cref="AiModelFeatures"/>), ex: "text,image,pdf,reasoning,tools"
        /// </summary>
        public String Features;

        /// <summary>
        /// The day the model was released (if known), or the day it was first seen (<see cref="AiModelCatalog.GetReleased"/>)
        /// </summary>
        public DateOnly? Released;

        /// <summary>
        /// The reasoning efforts that can be selected, from the least to the most, empty if it can't be selected
        /// </summary>
        public AiReasoning[] ReasoningLevels;

        /// <summary>
        /// The maximum number of input tokens, null if unknown
        /// </summary>
        public int? InputTokenLimit;

        /// <summary>
        /// The maximum number of output tokens, null if unknown
        /// </summary>
        public int? OutputTokenLimit;

        /// <summary>
        /// The cost of input tokens in USD per million tokens, null if unknown
        /// </summary>
        public double? InputCost;

        /// <summary>
        /// The cost of cached input tokens in USD per million tokens, null if unknown
        /// </summary>
        public double? CachedInputCost;

        /// <summary>
        /// The cost of output tokens in USD per million tokens, null if unknown
        /// </summary>
        public double? OutputCost;

        /// <summary>
        /// The cost of a reference request in USD (<see cref="AiReferenceCost"/>), null if unknown
        /// </summary>
        public double? ReferenceCost;

        /// <summary>
        /// True for the model that the chat uses
        /// </summary>
        public bool Current;

        /// <summary>
        /// Why the model can't be selected now
        /// </summary>
        public AiChatModelBlocks Blocked;

        /// <summary>
        /// The features that the conversation needs and the model doesn't have (comma separated), null if none
        /// </summary>
        public String MissingFeatures;
    }

    /// <summary>
    /// The models that a user can select in a chat (<see cref="AiModelsService.GetAiChatModels"/>)
    /// </summary>
    public sealed class AiChatModels
    {
        /// <summary>
        /// The models: the latest first, those that can't be selected now (<see cref="AiChatModel.Blocked"/>) last. The model that the chat uses is always included.
        /// </summary>
        public AiChatModel[] Models;

        /// <summary>
        /// The reasoning effort that the chat uses, null if its model has none to select
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// The new input tokens of the request that <see cref="AiChatModel.ReferenceCost"/> is the cost of
        /// </summary>
        public long ReferenceInputTokens = AiReferenceCost.InputTokens;

        /// <summary>
        /// The cached input tokens of the request that <see cref="AiChatModel.ReferenceCost"/> is the cost of
        /// </summary>
        public long ReferenceCachedTokens = AiReferenceCost.CachedTokens;

        /// <summary>
        /// The output tokens of the request that <see cref="AiChatModel.ReferenceCost"/> is the cost of
        /// </summary>
        public long ReferenceOutputTokens = AiReferenceCost.OutputTokens;
    }

    /// <summary>
    /// Changes the model of a chat (<see cref="AiModelsService.SetAiChatModel"/>)
    /// </summary>
    public sealed class AiChatModelRequest
    {
        /// <summary>
        /// The chat id, ex: "Ai.AiChat"
        /// </summary>
        public String ChatId;

        /// <summary>
        /// The id of the model to use, null to keep the current model
        /// </summary>
        public String ModelId;

        /// <summary>
        /// The name of the AI service that has the model (<see cref="AiChatModel.Service"/>), null for the current one
        /// </summary>
        public String Service;

        /// <summary>
        /// The reasoning effort (one of <see cref="AiChatModel.ReasoningLevels"/>), null to keep the current one (or the closest that the model has)
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// True when a client selects what the user selected before in this chat: only done in a private chat (in a shared chat it would change the model for everyone),
        /// the closest reasoning effort is used, and what isn't possible is ignored instead of failing
        /// </summary>
        public bool Restore;
    }
}
