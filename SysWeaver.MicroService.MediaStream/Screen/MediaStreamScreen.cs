using System;
using System.Collections.Generic;
using SysWeaver.MicroService.MediaStreamSource;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// What encodes the pictures of a screen
    /// </summary>
    public enum MediaStreamScreenEncoders
    {
        /// <summary>
        /// The graphics card that the screen is connected to if possible, else the pictures are copied to another card or encoded by the cpu
        /// </summary>
        Auto = 0,
        /// <summary>
        /// Only the graphics card: it's an error if it can't
        /// </summary>
        Gpu,
        /// <summary>
        /// Only the cpu
        /// </summary>
        Cpu,
    }

    /// <summary>
    /// A screen of the computer that the server runs on (without sound).
    /// The capture is specific to the operating system: it's in the assembly "SysWeaver.MicroService.MediaStream.Video", that must be referenced by the application. See <see cref="IMediaStreamScreens"/>.
    /// Pictures are only captured and encoded when something changes on the screen.
    /// </summary>
    public sealed class MediaStreamScreen : MediaStreamSourceParams
    {
        /// <summary>
        /// The screen: null or empty for the primary, a number (1 is the first) or a part of the name, see <see cref="GetScreens"/>
        /// </summary>
        public String Screen;

        /// <summary>
        /// The largest width in pixels, larger screens are scaled down (the proportions are kept). 0 = the size of the screen
        /// </summary>
        public int MaxWidth;

        /// <summary>
        /// The largest height in pixels, larger screens are scaled down (the proportions are kept). 0 = the size of the screen
        /// </summary>
        public int MaxHeight;

        /// <summary>
        /// The maximum number of pictures per second
        /// </summary>
        public int FrameRate = 30;

        /// <summary>
        /// Show the mouse pointer
        /// </summary>
        public bool Cursor = true;

        /// <summary>
        /// Send the color of every pixel (4:4:4), else the color has half the resolution (4:2:0) and bleeds between pixels, seen on small colored text and thin lines.
        /// Not all browsers can play it (Chrome and Edge can), and only some graphics cards can encode it (NVIDIA), else the cpu has to do it.
        /// </summary>
        public bool Chroma444;

        /// <summary>
        /// What encodes the video
        /// </summary>
        public MediaStreamScreenEncoders Encoder = MediaStreamScreenEncoders.Auto;

        /// <summary>
        /// The quality (0 - 51 where lower is better)
        /// </summary>
        public int Quality = 23;

        /// <summary>
        /// The maximum bit rate in kbit/s
        /// </summary>
        public int MaxKbps = 12000;

        /// <summary>
        /// Seconds between key frames while the screen changes all the time (a new viewer starts at a key frame). Longer when less happens.
        /// </summary>
        public double KeySeconds = 2;

        /// <summary>
        /// The longest wait between two attempts when the screen can't be captured, ex: while the computer is locked
        /// </summary>
        public double MaxRetrySeconds = 3;

        /// <summary>
        /// Get the screens of this computer
        /// </summary>
        /// <returns>The screens</returns>
        /// <exception cref="MediaStreamSourceException">Not supported on this computer</exception>
        public static IReadOnlyList<MediaStreamScreenInfo> GetScreens() => GetPlatform().GetScreens();

        /// <summary>
        /// Get the implementation for the current operating system
        /// </summary>
        internal static IMediaStreamScreens GetPlatform()
        {
            const String asm = "SysWeaver.MicroService.MediaStream.Video";
            var os = EnvInfo.OsPlatform.MakeFirstUppercase();
            Type type;
            try
            {
                type = TypeFinder.Get(String.Concat("SysWeaver.MicroService.MediaStreamSource.", os, "Screens, ", asm));
            }
            catch (Exception ex)
            {
                throw new MediaStreamSourceException("Can't load " + asm + ": " + ex.Message);
            }
            if (type == null)
                throw new MediaStreamSourceException("Screens can't be captured on " + os + ", or the application has no reference to " + asm);
            return (IMediaStreamScreens)Activator.CreateInstance(type);
        }

        /// <inheritdoc/>
        public override IMediaStreamSource CreateSource(MediaStream stream, IMessageHost msg) => new MediaStreamScreenSource(stream, this, msg);
    }
}
