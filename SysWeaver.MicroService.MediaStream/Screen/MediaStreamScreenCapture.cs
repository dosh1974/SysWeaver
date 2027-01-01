using System;
using System.Collections.Generic;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The result of a <see cref="MediaStreamScreenCapture.Wait"/>
    /// </summary>
    public enum MediaStreamScreenChanges
    {
        /// <summary>
        /// Nothing (that is shown) has changed
        /// </summary>
        None = 0,
        /// <summary>
        /// There is a new picture
        /// </summary>
        Changed,
        /// <summary>
        /// The screen can't be captured any more (another size, a locked computer ..): the capture must be opened again
        /// </summary>
        Lost,
    }

    /// <summary>
    /// Captures a screen, implemented per operating system. When to capture, encoding and sending is common, see <see cref="IMediaStreamScreens"/>.
    /// Not thread safe, used by a single thread.
    /// </summary>
    public abstract unsafe class MediaStreamScreenCapture : IDisposable
    {
        /// <summary>
        /// A description, ex: "DISPLAY1 2560x1440"
        /// </summary>
        public abstract String Info { get; }

        /// <summary>
        /// The width of the pictures (even)
        /// </summary>
        public abstract int Width { get; }

        /// <summary>
        /// The height of the pictures (even)
        /// </summary>
        public abstract int Height { get; }

        /// <summary>
        /// The ffmpeg hardware frames (AVHWFramesContext) that the pictures are allocated from: NV12 (BT.709, limited range), or BGRA for <see cref="MediaStreamScreen.Chroma444"/>.
        /// Null when the pictures are in system memory: planar YUV 4:2:0 or 4:4:4 (BT.709, limited range).
        /// </summary>
        public abstract AVBufferRef* HwFrames { get; }

        /// <summary>
        /// The names of the ffmpeg encoders that can use the pictures, the best first
        /// </summary>
        public abstract IReadOnlyList<String> Encoders { get; }

        /// <summary>
        /// Wait until something changes
        /// </summary>
        /// <param name="timeoutMs">The longest time to wait</param>
        /// <returns>What happened. The first successful wait always gives <see cref="MediaStreamScreenChanges.Changed"/></returns>
        public abstract MediaStreamScreenChanges Wait(int timeoutMs);

        /// <summary>
        /// Get the current picture, called after a <see cref="Wait"/> that returned <see cref="MediaStreamScreenChanges.Changed"/>
        /// </summary>
        /// <param name="to">An allocated frame to write to</param>
        public abstract void Render(AVFrame* to);

        /// <summary>
        /// Sleep between two pictures, override it when the operating system has something more exact
        /// </summary>
        /// <param name="ms">Milliseconds</param>
        public virtual void Sleep(double ms) => Thread.Sleep((int)Math.Max(1, ms));

        /// <inheritdoc/>
        public abstract void Dispose();
    }
}
