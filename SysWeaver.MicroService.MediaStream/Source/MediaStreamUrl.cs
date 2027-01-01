using System;
using System.Collections.Generic;
using System.Threading;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A source with a known address: anything that ffmpeg can open (rtsp, http, rtmp, srt ...) or a file
    /// </summary>
    public sealed class MediaStreamUrl : MediaStreamFfmpegParams
    {
        /// <summary>
        /// The address, ex: "rtsp://user:password@192.168.1.20/stream1" or "C:\\Videos\\test.mp4".
        /// Never shown to viewers (it may contain a password).
        /// </summary>
        public String Url;

        /// <summary>
        /// The ffmpeg input format, null to detect it
        /// </summary>
        public String Format;

        /// <summary>
        /// Extra ffmpeg input options.
        /// Some options are set by default for a low latency (rtsp over tcp, no input buffering), an option here wins.
        /// </summary>
        public Dictionary<String, String> Options;

        /// <summary>
        /// Read in real time (the speed the media is meant to play at): null = automatic (only for files).
        /// </summary>
        public bool? RealTime;

        /// <summary>
        /// A file starts over when it ends
        /// </summary>
        public bool Loop = true;

        /// <inheritdoc/>
        protected internal override void Validate()
        {
            if (String.IsNullOrWhiteSpace(Url))
                throw new ArgumentException("The source has no " + nameof(Url));
        }

        /// <inheritdoc/>
        protected internal override MediaStreamInput GetInput(bool failed, CancellationToken cancel) => new MediaStreamInput
        {
            Url = Url,
            Format = Format,
            Options = Options,
            RealTime = RealTime,
            Loop = Loop,
        };
    }
}
