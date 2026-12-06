using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Parameters for the <see cref="ThumbnailService"/>
    /// </summary>
    public sealed class ThumbnailParams
    {
        /// <summary>
        /// The prefix to use before the width and height (default is "Thumb"), ex: "?Thumb32x32"
        /// </summary>
        public String Prefix = "Thumb";


        /// <summary>
        /// Number of seconds to cache media information (speed up queries, but info might be stale for this duration), default is 120 (minimum 1)
        /// </summary>
        public int CacheSeconds = 120;

        /// <summary>
        /// Number of seconds before a failed media information build (ex: the remote thumbnail service was down) is tried again.
        /// The failure time is stored with the cached info, so a failure is never retried more often than this (sets MediaInfo.RetryFailedSeconds), default is 300 (minimum 1).
        /// </summary>
        public int RetryFailedSeconds = 300;

        /// <summary>
        /// The resolutions to support (and cache) for, as "WIDTHxHEIGHT" strings (default is "32x32").
        /// </summary>
        public String[] Resolutions = new[]
        {
            "32x32",
        };

        /// <summary>
        /// Enable performance monitoring (default is true)
        /// </summary>
        public bool PerMon = true;

        /// <summary>
        /// If false (the default) "thumbnail/[name].png?[source url]" only reads urls whose host is a public internet address: never the server itself, the LAN
        /// or a cloud metadata service (anyone can ask for a thumbnail, so the server must not be made to fetch internal addresses for them).
        /// Set it to true on a LAN site that makes thumbnails of LAN resources.
        /// </summary>
        public bool AllowPrivateUrls;

        /// <summary>
        /// The kind of icon that audio files get: "Art" (the default) is an image of the sound, its style and colors from an analysis of the sound,
        /// "Waveform" is the classic waveform. Cached icons of the other kind are made again.
        /// </summary>
        public SysWeaver.Media.AudioIcons AudioIcons = SysWeaver.Media.AudioIcons.Art;

    }
}
