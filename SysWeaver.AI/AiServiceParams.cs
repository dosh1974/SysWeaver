using System;

namespace SysWeaver.AI
{

    /// <summary>
    /// The reasoning (thinking) effort for models that support reasoning
    /// </summary>
    public enum AiReasoning
    {
        /// <summary>
        /// No reasoning (if the model supports disabling it)
        /// </summary>
        None,
        /// <summary>
        /// The least reasoning the model supports
        /// </summary>
        Minimal,
        /// <summary>
        /// Low reasoning effort
        /// </summary>
        Low,
        /// <summary>
        /// Medium reasoning effort
        /// </summary>
        Medium,
        /// <summary>
        /// High reasoning effort
        /// </summary>
        High,
        /// <summary>
        /// Extra high reasoning effort
        /// </summary>
        ExtraHigh,
        /// <summary>
        /// The most reasoning the model supports
        /// </summary>
        Max,
    }


    /// <summary>
    /// Common (API agnostic) parameters for an AI service
    /// </summary>
    public abstract class AiServiceParams : ApiKeyParams
    {
        #region API setup

        /// <summary>
        /// The service endpoint that the client will send requests to. If not set, the default endpoint will be used.
        /// </summary>
        [EditType(EditTypes.Url)]
        public String EndPoint;

        /// <summary>
        /// The network time out in seconds
        /// </summary>
        public int NetworkTimeoutSeconds = 5 * 60;

        #endregion// API setup


        #region Chat

        /// <summary>
        /// The default model to use for chat.
        /// Null or empty to select it: the latest model that costs between <see cref="DefaultModelMinCost"/> and <see cref="DefaultModelMaxCost"/> and isn't older than
        /// <see cref="DefaultModelMaxMonths"/>. If there is none, the cost range is widened by $1 in both directions and the age by a month until there is one.
        /// </summary>
        public String DefaultChatModel;

        /// <summary>
        /// The lowest reference cost in USD (<see cref="AiModelInfo.ReferenceCost"/>) of a selected default model, see <see cref="DefaultChatModel"/>
        /// </summary>
        public double DefaultModelMinCost = 2;

        /// <summary>
        /// The highest reference cost in USD (<see cref="AiModelInfo.ReferenceCost"/>) of a selected default model, see <see cref="DefaultChatModel"/>
        /// </summary>
        public double DefaultModelMaxCost = 4;

        /// <summary>
        /// The highest age in months of a selected default model, see <see cref="DefaultChatModel"/>
        /// </summary>
        public int DefaultModelMaxMonths = 6;

        /// <summary>
        /// The name of chat's using this chat provider
        /// </summary>
        public String ChatName = "Ai";

        /// <summary>
        /// The reasoning effort for models that support reasoning
        /// </summary>
        public AiReasoning DefaultReasoning = AiReasoning.Low;

        /// <summary>
        /// If true, the text of the users' chat messages is minimized before it is sent to the model (fewer tokens, the chat shows what the user wrote).
        /// A chat session can be created with another value.
        /// </summary>
        public bool OptimizePrompt = true;

        /// <summary>
        /// Maximum number of concurrent chat requests at the same time
        /// </summary>
        public int MaxConcurrentChats = 32;

        /// <summary>
        /// How long (in seconds) a request waits and is sent again when the provider refuses it for now (a usage limit, an overloaded service), 0 or less
        /// to fail at once. A chat can have another patience (<see cref="AiChatSessionBase.LimitPatience"/>), see <see cref="AiBackoff"/>.
        /// </summary>
        public double LimitPatienceSeconds = 120;

        /// <summary>
        /// The language models (chat, query and completion) that may be used, model id patterns ('*' matches any text, '?' one character, case is ignored),
        /// ex: ["gpt-5*", "o3"]. Null or empty: every model that isn't in <see cref="BlockedModels"/>.
        /// The other models aren't listed and can't be used (only the model pages of the AI models menu show them, marked as blocked).
        /// </summary>
        public String[] AllowedModels;

        /// <summary>
        /// The language models that may not be used, model id patterns ('*' matches any text, '?' one character, case is ignored),
        /// ex: ["*-preview", "gpt-4*"]. Ignored when <see cref="AllowedModels"/> has any pattern.
        /// </summary>
        public String[] BlockedModels;

        /// <summary>
        /// The highest reference cost in USD (<see cref="AiModelInfo.ReferenceCost"/>, from the AI model catalog) of a language model that may be used,
        /// 0 or less for no limit. Checked before <see cref="AllowedModels"/> and <see cref="BlockedModels"/>: a more expensive model can't be used even if it's allowed there.
        /// </summary>
        public double MaxReferenceCost = 8;

        /// <summary>
        /// True to allow language models whose cost isn't known (not in the AI model catalog), false to refuse them.
        /// Checked before <see cref="AllowedModels"/> and <see cref="BlockedModels"/>.
        /// </summary>
        public bool AllowUnknownCost = false;

        #endregion//Chat


        #region Image

        /// <summary>
        /// The default model to use for image generation (text to image).
        /// If null or empty the service default is used.
        /// If the model isn't available from the API (anymore), the most suitable available model is used instead.
        /// </summary>
        public String DefaultImageModel;

        /// <summary>
        /// The default model to use for image editing (image to image).
        /// If null or empty the service default is used.
        /// If the model isn't available from the API (anymore), the most suitable available model is used instead.
        /// </summary>
        public String DefaultImageEditModel;

        /// <summary>
        /// The default width in pixels of a generated image (used when no width is specified).
        /// </summary>
        public int DefaultImageWidth = 1280;

        /// <summary>
        /// The default height in pixels of a generated image (used when no height is specified).
        /// </summary>
        public int DefaultImageHeight = 720;

        /// <summary>
        /// Maximum number of concurrent images being generated at the same time
        /// </summary>
        public int MaxConcurrentImages = 4;

        /// <summary>
        /// The image models (generation and editing) that may be used, by the services that make images: model id patterns ('*' matches any text,
        /// '?' one character, case is ignored), ex: ["gpt-image-*"]. Null or empty: every image model that isn't in <see cref="BlockedImageModels"/>.
        /// The other models aren't listed and can't be used (only the model pages of the AI models menu show them, marked as blocked).
        /// </summary>
        public String[] AllowedImageModels;

        /// <summary>
        /// The image models that may not be used, model id patterns ('*' matches any text, '?' one character, case is ignored), ex: ["dall-e-*"].
        /// Ignored when <see cref="AllowedImageModels"/> has any pattern.
        /// </summary>
        public String[] BlockedImageModels;

        #endregion//Image


        #region Model catalog

        /// <summary>
        /// How often (in hours) the service updates the AI model catalog (features and costs of the models) from the provider API,
        /// the official documentation pages and models.dev. 0 or less to never update it (the embedded list is used as is).
        /// A warning is reported when the embedded list is found to be out of date.
        /// </summary>
        public double ModelCatalogUpdateHours = 24;

        #endregion//Model catalog


        #region Web search

        /// <summary>
        /// True to give the chats of the service the WebSearch tool and the web search agent ("websearch", <see cref="WebSearchAgent"/>), if there is an
        /// AI service that can search. What is searched for is sent to the provider and its search engine, and every search is paid.
        /// </summary>
        public bool WebSearch = true;

        /// <summary>
        /// The roles that get the WebSearch tool and the web search agent (comma separated, any of them): the AI isn't offered them in the messages of
        /// other users, also in a shared chat. Empty for any logged in user, null for everyone.
        /// </summary>
        public String WebSearchAuth = Roles.Admin;

        /// <summary>
        /// The AI service that searches for the chats of this service: the name of an AI service (<see cref="ChatName"/>) or a provider ("openai",
        /// "anthropic", "google"). Null for this service if it can search, else another one that can, OpenAI first (never Google: its terms only let the
        /// results be shown unmodified to the user that asked, together with Google's search suggestions).
        /// </summary>
        public String SearchProvider;

        /// <summary>
        /// The model that searches when this service does it, null for the default chat model
        /// </summary>
        public String SearchModel;

        /// <summary>
        /// The most searches that one question may use when this service searches (the model decides how many it needs)
        /// </summary>
        public int MaxSearches = 5;

        /// <summary>
        /// The most times that the AI may use the WebSearch tool for one answer (each agent counts its own), 0 or less for no limit: then it has to answer
        /// with what it found
        /// </summary>
        public int MaxSearchCallsPerAnswer = 6;

        /// <summary>
        /// The most searches that a chat of this service (its agents included) may make in an hour, 0 or less for no limit
        /// </summary>
        public int MaxSearchesPerHour = 60;

        #endregion//Web search

        #region Agents

        /// <summary>
        /// The most agents that a chat may have open at a time (the CreateAgent tool refuses more), 0 or less for no agents
        /// </summary>
        public int MaxAgentsPerChat = 20;

        /// <summary>
        /// How deep agents may create agents: 1 lets a chat create agents, 2 also lets those agents create agents, and so on; 0 or less for no agents
        /// </summary>
        public int MaxAgentDepth = 3;

        /// <summary>
        /// True to give every chat and agent of the service the generic agent ("generic", <see cref="GenericAgent"/>): an agent without a field
        /// of its own for any self-contained task (it can create generic agents too). A chat or an agent opts out with
        /// <see cref="IAiChatSession.RemoveAgentTemplate(String)"/> or <see cref="AiAgentTemplate.RemovedAgents"/>.
        /// </summary>
        public bool GenericAgent = true;

        #endregion//Agents


        #region File store

        /// <summary>
        /// The memory (in MB) that the temporary files of a chat (and its agents) may use: documents and small files.
        /// A chat session can override it (<see cref="AiSessionParams.FileStoreMemoryMB"/>).
        /// </summary>
        public double FileStoreMemoryMB = 10;

        /// <summary>
        /// The disc space (in MB) that the temporary files of a chat (and its agents) may use.
        /// A chat session can override it (<see cref="AiSessionParams.FileStoreDiscMB"/>).
        /// </summary>
        public double FileStoreDiscMB = 100;

        /// <summary>
        /// A temporary file (that isn't an editable document) larger than this (in KB) is kept on disc, smaller ones in memory.
        /// A chat session can override it (<see cref="AiSessionParams.FileStoreDiscThresholdKB"/>).
        /// </summary>
        public double FileStoreDiscThresholdKB = 100;

        /// <summary>
        /// The number of earlier versions kept of each document of a chat (CreateDocument, UpdateDocument), to look at or go back to
        /// </summary>
        public int DocumentVersions = 10;

        #endregion//File store

    }

    /// <summary>
    /// Common (API agnostic) parameters for an AI session
    /// </summary>
    public class AiSessionParams
    {
        /// <summary>
        /// The model to use for this session.
        /// If null or empty, the service default will be used.
        /// </summary>
        public String Model;

        /// <summary>
        /// The reasoning effort for models that support reasoning.
        /// Null to use default.
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// The memory (in MB) that the temporary files of this chat (and its agents) may use, null for <see cref="AiServiceParams.FileStoreMemoryMB"/>
        /// </summary>
        public double? FileStoreMemoryMB;

        /// <summary>
        /// The disc space (in MB) that the temporary files of this chat (and its agents) may use, null for <see cref="AiServiceParams.FileStoreDiscMB"/>
        /// </summary>
        public double? FileStoreDiscMB;

        /// <summary>
        /// A temporary file (that isn't an editable document) larger than this (in KB) is kept on disc, null for <see cref="AiServiceParams.FileStoreDiscThresholdKB"/>
        /// </summary>
        public double? FileStoreDiscThresholdKB;
    }

}
