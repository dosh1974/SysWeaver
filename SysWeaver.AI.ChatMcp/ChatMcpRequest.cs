using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// A request to complete a single prompt using one of the models listed by <see cref="ChatMcpService.GetLlmModels"/>
    /// </summary>
    public sealed class ChatMcpRequest
    {
        /// <summary>
        /// The type name of the AI service to use (<see cref="ChatMcpLlmModel.Provider"/>), ex: "OpenAiService".
        /// Null or empty to use any AI service that has the model.
        /// </summary>
        public String Provider;

        /// <summary>
        /// The instance name of the AI service to use (<see cref="ChatMcpLlmModel.Instance"/>).
        /// Null or empty to use any instance that has the model.
        /// </summary>
        public String Instance;

        /// <summary>
        /// The id of the model to use (<see cref="AiLlmModel.Id"/>), ex: "gpt-4.1".
        /// Null or empty to use the default chat model of the AI service selected by Provider and / or Instance.
        /// </summary>
        public String Model;

        /// <summary>
        /// The system prompt (instructions), can be null
        /// </summary>
        public String SystemPrompt;

        /// <summary>
        /// The prompt (user message)
        /// </summary>
        public String Prompt;

        /// <summary>
        /// The temperature, null for the service default
        /// </summary>
        public float? Temperature;

        /// <summary>
        /// The maximum number of output tokens, null for the service default
        /// </summary>
        public int? MaxTokens;

        /// <summary>
        /// The reasoning effort, null for the service default
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// Files attached to the prompt (images, documents etc), can be null.
        /// A file without data and mime type is a link (the name is the url, a data uri is also accepted).
        /// Text files (text/*) are added to the prompt as text.
        /// </summary>
        public MemoryFile[] Files;
    }
}
