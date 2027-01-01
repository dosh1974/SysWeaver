using System;
using System.Collections.Generic;
using System.Threading;
using SysWeaver.MicroService.MediaStreamSource;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The parameters of a source of a stream. Inherit from this to be able to use a source of your own in <see cref="MediaStreamConfig.Source"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(MediaStreamSourceConverter))]
    public abstract class MediaStreamSourceParams
    {
        /// <summary>
        /// Create the source, called once per stream. It may not start before <see cref="IMediaStreamSource.Start"/> is called.
        /// </summary>
        /// <param name="stream">The stream to push data to</param>
        /// <param name="msg">For log messages, can be null</param>
        /// <returns>The source</returns>
        public abstract IMediaStreamSource CreateSource(MediaStream stream, IMessageHost msg);
    }

    /// <summary>
    /// What ffmpeg should open
    /// </summary>
    public sealed class MediaStreamInput
    {
        /// <summary>
        /// The address, file or device
        /// </summary>
        public String Url;

        /// <summary>
        /// The ffmpeg input format, null to detect it
        /// </summary>
        public String Format;

        /// <summary>
        /// Extra ffmpeg input options, can be null
        /// </summary>
        public IReadOnlyDictionary<String, String> Options;

        /// <summary>
        /// Read in the speed that the media is meant to play at: null = automatic (only for files)
        /// </summary>
        public bool? RealTime;

        /// <summary>
        /// A file starts over when it ends
        /// </summary>
        public bool Loop = true;

        /// <summary>
        /// Tried at once if this can't be opened, ex: a device that doesn't support the options. Can be null.
        /// </summary>
        public MediaStreamInput Fallback;
    }

    /// <summary>
    /// The common parameters of all sources that are read using ffmpeg: how the media is sent and what happens when it fails
    /// </summary>
    public abstract class MediaStreamFfmpegParams : MediaStreamSourceParams
    {
        /// <summary>
        /// How to send the video
        /// </summary>
        public MediaStreamCodecModes Video = MediaStreamCodecModes.Auto;

        /// <summary>
        /// How to send the audio
        /// </summary>
        public MediaStreamCodecModes Audio = MediaStreamCodecModes.Auto;

        /// <summary>
        /// The quality when the video is encoded (x264 constant rate factor, 0 - 51 where lower is better)
        /// </summary>
        public int EncodeQuality = 23;

        /// <summary>
        /// The maximum bit rate in kbit/s when the video is encoded
        /// </summary>
        public int EncodeMaxKbps = 6000;

        /// <summary>
        /// Seconds between key frames when the video is encoded (a new viewer starts at a key frame)
        /// </summary>
        public double EncodeKeySeconds = 1;

        /// <summary>
        /// The source is reconnected when no data was received for this many seconds
        /// </summary>
        public double TimeoutSeconds = 10;

        /// <summary>
        /// The longest wait between two attempts to connect to a source that fails (the first is after half a second, then doubled)
        /// </summary>
        public double MaxRetrySeconds = 15;

        /// <summary>
        /// Validate the parameters, called when the stream is added
        /// </summary>
        /// <exception cref="ArgumentException">Something is missing</exception>
        protected internal virtual void Validate()
        {
        }

        /// <summary>
        /// Get what to open, called before every attempt to connect (on the thread of the source, so it may block).
        /// The text of an exception is logged: it must not contain secrets.
        /// </summary>
        /// <param name="failed">True if the previous attempt failed (ex: the address may have changed)</param>
        /// <param name="cancel">Cancelled when the source is stopped</param>
        /// <returns>What to open</returns>
        protected internal abstract MediaStreamInput GetInput(bool failed, CancellationToken cancel);

        /// <inheritdoc/>
        public sealed override IMediaStreamSource CreateSource(MediaStream stream, IMessageHost msg) => new FfmpegStreamSource(stream, this, msg);
    }
}
