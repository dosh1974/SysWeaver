namespace SysWeaver.MicroService.Media
{
    /// <summary>
    /// Limits shared by the media data types
    /// </summary>
    public static class MediaLimits
    {
        /// <summary>
        /// Maximum number of seconds an image can be shown before switching to a new 
        /// </summary>
        public const int MaxImageDuration = 5 * 60;

        /// <summary>
        /// Maximum number of seconds a sound or video can be set to play in a play list (MediaAudio.Duration)
        /// </summary>
        public const int MaxPlayDuration = 60 * 60;

    }
}
