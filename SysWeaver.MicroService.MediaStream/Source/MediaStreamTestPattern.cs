using System;
using System.Globalization;
using System.Threading;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A generated moving picture (with a clock and optionally beeps): needs no camera and no files
    /// </summary>
    public sealed class MediaStreamTestPattern : MediaStreamFfmpegParams
    {
        /// <summary>
        /// Width in pixels
        /// </summary>
        public int Width = 1280;

        /// <summary>
        /// Height in pixels
        /// </summary>
        public int Height = 720;

        /// <summary>
        /// Pictures per second
        /// </summary>
        public int FrameRate = 30;

        /// <summary>
        /// Add a beep every second
        /// </summary>
        public bool Sound;

        /// <inheritdoc/>
        protected internal override MediaStreamInput GetInput(bool failed, CancellationToken cancel) => new MediaStreamInput
        {
            Format = "lavfi",
            Url = String.Create(CultureInfo.InvariantCulture, $"testsrc2=size={Math.Clamp(Width, 16, 7680) & ~1}x{Math.Clamp(Height, 16, 4320) & ~1}:rate={Math.Clamp(FrameRate, 1, 240)}[out0]")
                + (Sound ? ";sine=frequency=110:beep_factor=8:sample_rate=48000[out1]" : ""),
            RealTime = true,
        };
    }
}
