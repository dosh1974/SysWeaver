using System;
using System.Collections.Generic;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A screen that can be captured
    /// </summary>
    public sealed class MediaStreamScreenInfo
    {
        /// <summary>
        /// The number, 1 is the first
        /// </summary>
        public int Number;

        /// <summary>
        /// The name, ex: "DISPLAY1"
        /// </summary>
        public String Name;

        /// <summary>
        /// The graphics card (null if unknown)
        /// </summary>
        public String Adapter;

        /// <summary>
        /// The width in pixels
        /// </summary>
        public int Width;

        /// <summary>
        /// The height in pixels
        /// </summary>
        public int Height;

        /// <summary>
        /// True for the primary screen
        /// </summary>
        public bool IsPrimary;

        /// <inheritdoc/>
        public override string ToString() => String.Concat(Number, ": ", Name, " ", Width, "x", Height, IsPrimary ? " (primary)" : "");
    }

    /// <summary>
    /// The screens of an operating system. Implemented by "SysWeaver.MicroService.MediaStreamSource.[OS]Screens" (ex: "WindowsScreens")
    /// in the assembly "SysWeaver.MicroService.MediaStream.Video", found by name.
    /// </summary>
    public interface IMediaStreamScreens
    {
        /// <summary>
        /// Get the screens
        /// </summary>
        /// <returns>The screens in the order of their numbers</returns>
        IReadOnlyList<MediaStreamScreenInfo> GetScreens();

        /// <summary>
        /// Start to capture a screen. Used and disposed by the calling thread only.
        /// </summary>
        /// <param name="p">What to capture</param>
        /// <param name="gpu">True to keep the pictures in graphics memory (<see cref="MediaStreamScreenCapture.HwFrames"/> is set), false for pictures in system memory</param>
        /// <returns>The capture</returns>
        /// <exception cref="MediaStreamSource.MediaStreamSourceException">It can't be captured (now)</exception>
        MediaStreamScreenCapture Open(MediaStreamScreen p, bool gpu);
    }
}
