using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Media
{
    /// <summary>
    /// Converts svg images to png or jpeg images with Svg.Skia (<see cref="SvgBitmapRenderer"/>).
    /// Add it to a service manifest ("SysWeaver.Media.SvgFormatConverter, SysWeaver.Media.Svg") to make svg rendering available through the
    /// service manager. The options are an <see cref="ImageConvertOptions"/> (or the same as json).
    /// </summary>
    public sealed class SvgFormatConverter : IFormatConverter
    {
        /// <inheritdoc />
        public String Name => "Svg (Skia)";

        /// <inheritdoc />
        public IReadOnlyList<String> From { get; } = ["svg"];

        /// <inheritdoc />
        public IReadOnlyList<String> To { get; } = ["png", "jpg", "jpeg"];

        /// <inheritdoc />
        public ValueTask<ReadOnlyMemory<Byte>> Convert(ReadOnlyMemory<Byte> data, String from, String to, Object options, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var o = FormatConvertOptions.Of<ImageConvertOptions>(options);
            var format = FormatConvertOptions.Extension(to) == "png" ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
            var image = SvgBitmapRenderer.CreateImage(FormatConvertOptions.Text(data), o, format);
            return ValueTask.FromResult<ReadOnlyMemory<Byte>>(image);
        }
    }
}
