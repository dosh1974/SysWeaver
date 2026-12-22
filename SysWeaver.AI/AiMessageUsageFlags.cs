using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// What the messages of a conversation contain (<see cref="IAiChatSession.GetMessageUsageFlags"/>): a model that continues the conversation must
    /// understand all of it
    /// </summary>
    [Flags]
    public enum AiMessageUsageFlags
    {
        /// <summary>
        /// The conversation is empty: the model hasn't got any message (messages that only are shown in the chat, ex: a welcome message, don't count)
        /// </summary>
        None = 0,

        /// <summary>
        /// Text (tool calls and their results included)
        /// </summary>
        Text = 1,

        /// <summary>
        /// Files that aren't images, audio or video, ex: a pdf document
        /// </summary>
        Data = 2,

        /// <summary>
        /// Images
        /// </summary>
        Image = 4,

        /// <summary>
        /// Audio
        /// </summary>
        Audio = 8,

        /// <summary>
        /// Video
        /// </summary>
        Video = 16,
    }

    /// <summary>
    /// Functions for <see cref="AiMessageUsageFlags"/>
    /// </summary>
    public static class AiMessageUsage
    {
        /// <summary>
        /// Get the flag of a file (image, audio, video, else data)
        /// </summary>
        /// <param name="mime">The mime type, ex: "image/png", null or empty if unknown</param>
        /// <returns>The flag</returns>
        public static AiMessageUsageFlags FromMime(String mime)
        {
            mime ??= "";
            if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                return AiMessageUsageFlags.Image;
            if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                return AiMessageUsageFlags.Audio;
            if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
                return AiMessageUsageFlags.Video;
            return AiMessageUsageFlags.Data;
        }

        /// <summary>
        /// Get the features that a model needs to continue a conversation but doesn't have
        /// </summary>
        /// <param name="usage">What the messages contain</param>
        /// <param name="features">The features of the model (see <see cref="AiModelFeatures"/>)</param>
        /// <returns>The missing features, comma separated, null if the model can continue the conversation</returns>
        public static String GetMissingFeatures(AiMessageUsageFlags usage, String features)
        {
            String missing = null;
            void Need(AiMessageUsageFlags flag, String feature)
            {
                if (((usage & flag) != 0) && !AiModelFeatures.Has(features, feature))
                    missing = missing == null ? feature : String.Concat(missing, ",", feature);
            }
            Need(AiMessageUsageFlags.Text, AiModelFeatures.Text);
            Need(AiMessageUsageFlags.Image, AiModelFeatures.Image);
            Need(AiMessageUsageFlags.Audio, AiModelFeatures.Audio);
            Need(AiMessageUsageFlags.Video, AiModelFeatures.Video);
            Need(AiMessageUsageFlags.Data, AiModelFeatures.Pdf);
            return missing;
        }
    }
}
