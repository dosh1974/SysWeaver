using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Something that inserts data in a <see cref="MediaStream"/> while it's running, started and stopped by the <see cref="MediaStreamService"/> (depending on the viewers).
    /// The stream is supplied when the source is created. Dispose stops it for good.
    /// </summary>
    public interface IMediaStreamSource : IDisposable
    {
        /// <summary>
        /// True if it's started (also while it's trying to connect), false when stopped or if it ended
        /// </summary>
        bool IsRunning { get; }

        /// <summary>
        /// Start, does nothing if it's running. Must not block.
        /// </summary>
        void Start();

        /// <summary>
        /// Stop, does nothing if it isn't running. Must not block for long.
        /// </summary>
        void Stop();

        /// <summary>
        /// A short description of the media, ex: "h264 1920x1080, aac" (null if unknown)
        /// </summary>
        String Info { get; }

        /// <summary>
        /// The number of times that the source was connected
        /// </summary>
        long Connects { get; }

        /// <summary>
        /// The last error for the operator (null for none), must not contain secrets
        /// </summary>
        String LastError { get; }
    }
}
