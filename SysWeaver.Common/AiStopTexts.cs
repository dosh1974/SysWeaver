using System;

namespace SysWeaver
{
    /// <summary>
    /// The texts that the AI chat and query sessions of every provider return when a model stopped without an answer.
    /// In SysWeaver.Common so that services that only see the text (ex: a translation cache that retries on them) don't need the AI projects.
    /// </summary>
    public static class AiStopTexts
    {
        /// <summary>
        /// The model stopped because the output reached the token limit (the MaxTokens parameter or the model's limit): the answer is incomplete
        /// </summary>
        public const String MaxTokens = "Error: Incomplete model output due to MaxTokens parameter or token limit exceeded.";

        /// <summary>
        /// The model answered without any text
        /// </summary>
        public const String NoText = "No text response!";
    }
}
