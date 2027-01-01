using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// What a stream is doing
    /// </summary>
    public enum MediaStreamStates
    {
        /// <summary>
        /// The source isn't running (no viewers, or nothing pushed yet)
        /// </summary>
        Idle = 0,
        /// <summary>
        /// Connecting to the source
        /// </summary>
        Connecting,
        /// <summary>
        /// Receiving media
        /// </summary>
        Live,
        /// <summary>
        /// The source failed (new attempts are made)
        /// </summary>
        Offline,
        /// <summary>
        /// The stream ended (a file that isn't looped) or was removed
        /// </summary>
        Ended,
    }

    /// <summary>
    /// The description of the media (what a decoder needs before any media data), immutable
    /// </summary>
    public sealed class MediaStreamInit
    {
        /// <summary>
        /// A number that is increased for every new init of a stream
        /// </summary>
        public int Index { get; internal init; }

        /// <summary>
        /// The mime type with codecs, ex: "video/mp4; codecs=\"avc1.64001F,mp4a.40.2\""
        /// </summary>
        public String Mime { get; internal init; }

        /// <summary>
        /// The initialization segment (fragmented mp4: ftyp + moov)
        /// </summary>
        public ReadOnlyMemory<Byte> Data { get; internal init; }
    }

    /// <summary>
    /// A piece of media data, immutable
    /// </summary>
    public sealed class MediaStreamChunk
    {
        /// <summary>
        /// The id, increased by one for every chunk of a stream (the first is 1)
        /// </summary>
        public long Id { get; internal init; }

        /// <summary>
        /// The media segment (one or more mp4 fragments: moof + mdat)
        /// </summary>
        public ReadOnlyMemory<Byte> Data { get; internal init; }

        /// <summary>
        /// The description this data needs
        /// </summary>
        public MediaStreamInit Init { get; internal init; }

        /// <summary>
        /// True if a decoder can start here (the video begins with a key frame)
        /// </summary>
        public bool IsKey { get; internal init; }

        /// <summary>
        /// The time of the first frame on the time line of the stream, in seconds
        /// </summary>
        public double MediaTime { get; internal init; }

        /// <summary>
        /// The duration in seconds
        /// </summary>
        public double Duration { get; internal init; }

        /// <summary>
        /// True if the last picture is shown until the next chunk begins: the duration is only the longest time until that (a source that sends pictures when something changes, ex: a screen)
        /// </summary>
        public bool IsHeld { get; internal init; }

        /// <summary>
        /// When it was pushed (milliseconds since 1970-01-01 UTC, same clock as <see cref="MediaStream.Now"/>)
        /// </summary>
        public double PushTime { get; internal init; }
    }

    /// <summary>
    /// The result of a <see cref="MediaStream.Download"/>
    /// </summary>
    public readonly struct MediaStreamDownload
    {
        internal MediaStreamDownload(MediaStreamChunk[] chunks, long lastId, bool isJump)
        {
            Chunks = chunks;
            LastId = lastId;
            IsJump = isJump;
        }

        /// <summary>
        /// The chunks in order (empty if there is nothing new)
        /// </summary>
        public readonly MediaStreamChunk[] Chunks;

        /// <summary>
        /// The id to use for the next download
        /// </summary>
        public readonly long LastId;

        /// <summary>
        /// True if the first chunk doesn't follow the requested id: the start, or some data was skipped (it was too old). The first chunk is then a key frame.
        /// </summary>
        public readonly bool IsJump;
    }
}
