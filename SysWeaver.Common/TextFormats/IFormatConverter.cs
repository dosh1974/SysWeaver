using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Converts files of some formats to other formats (ex: svg to png, md to html).
    /// Register converters with the service manager: register the converter itself (ex: a "Type" in a *_Services.json manifest), or a service
    /// that implements <see cref="IHaveFormatConverters"/>. The first one registered for a pair of formats is used.
    /// </summary>
    /// <remarks>Implementations are called concurrently and must be thread safe.</remarks>
    public interface IFormatConverter
    {
        /// <summary>
        /// The name of the converter (ex: "Svg (Skia)")
        /// </summary>
        String Name { get; }

        /// <summary>
        /// The file extensions that this converter reads: lower case, without the dot (ex: "svg")
        /// </summary>
        IReadOnlyList<String> From { get; }

        /// <summary>
        /// The file extensions that this converter writes: lower case, without the dot (ex: "png", "jpg")
        /// </summary>
        IReadOnlyList<String> To { get; }

        /// <summary>
        /// Convert a file
        /// </summary>
        /// <param name="data">The file's data (a text file in UTF-8)</param>
        /// <param name="from">The file extension of the data (lower case, without the dot), one of <see cref="From"/></param>
        /// <param name="to">The file extension to write (lower case, without the dot), one of <see cref="To"/></param>
        /// <param name="options">The options of the conversion, null for the defaults: an object of the type the converter takes (ex: <see cref="ImageConvertOptions"/>),
        /// or the same as json (a json text or a <see cref="JsonElement"/>; <see cref="FormatConvertOptions.Of{T}(object)"/> reads any of them)</param>
        /// <param name="cancel">Stop when cancelled (the time limit of the caller)</param>
        /// <returns>The converted file's data</returns>
        /// <exception cref="Exception">The data can't be converted (ex: it isn't valid)</exception>
        ValueTask<ReadOnlyMemory<Byte>> Convert(ReadOnlyMemory<Byte> data, String from, String to, Object options, CancellationToken cancel);
    }

    /// <summary>
    /// A service with format converters: the service manager adds them when the service is registered and removes them when it's unregistered
    /// </summary>
    public interface IHaveFormatConverters
    {
        /// <summary>
        /// The converters (read once, when the service is registered)
        /// </summary>
        IEnumerable<IFormatConverter> FormatConverters { get; }
    }

    /// <summary>
    /// Helpers for the options of a <see cref="IFormatConverter"/>
    /// </summary>
    public static class FormatConvertOptions
    {
        static readonly JsonSerializerOptions Json = new()
        {
            PropertyNameCaseInsensitive = true,
            IncludeFields = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        /// <summary>
        /// The options of a conversion as a type: the object itself if it is one, read from json (a json text, a <see cref="JsonElement"/> or a
        /// <see cref="JsonDocument"/>), else the defaults
        /// </summary>
        /// <typeparam name="T">The type of the converter's options</typeparam>
        /// <param name="options">The options given to <see cref="IFormatConverter.Convert"/></param>
        /// <returns>The options (never null)</returns>
        /// <exception cref="ArgumentException">The options are of another type</exception>
        public static T Of<T>(Object options) where T : class, new() => options switch
        {
            null => new T(),
            T t => t,
            String s => String.IsNullOrWhiteSpace(s) ? new T() : JsonSerializer.Deserialize<T>(s, Json) ?? new T(),
            JsonElement e => e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? new T() : e.Deserialize<T>(Json) ?? new T(),
            JsonDocument d => d.RootElement.Deserialize<T>(Json) ?? new T(),
            _ => throw new ArgumentException("The options are a " + options.GetType().Name + ", expected a " + typeof(T).Name + " (or the same as json)", nameof(options)),
        };

        /// <summary>
        /// A file extension as the converters take it: lower case, without the dot (ex: ".SVG" → "svg")
        /// </summary>
        public static String Extension(String extension)
            => (extension ?? "").Trim().TrimStart('.').ToLowerInvariant();

        /// <summary>
        /// The text of a text file's data (UTF-8, a byte order mark is skipped)
        /// </summary>
        public static String Text(ReadOnlyMemory<Byte> data)
        {
            var s = data.Span;
            if (s.Length >= 3 && s[0] == 0xef && s[1] == 0xbb && s[2] == 0xbf)
                s = s.Slice(3);
            return Encoding.UTF8.GetString(s);
        }
    }

    /// <summary>
    /// The options of a conversion to an image (ex: svg to png)
    /// </summary>
    public sealed class ImageConvertOptions
    {
        /// <summary>
        /// The width of the image in pixels; 0 or less for the source's (or from the height, keeping the aspect ratio)
        /// </summary>
        public int Width;

        /// <summary>
        /// The height of the image in pixels; 0 or less for the source's (or from the width, keeping the aspect ratio)
        /// </summary>
        public int Height;

        /// <summary>
        /// Draw it on a gray checker (16 pixel squares): transparency shows (ex: to a person or a model looking at it), the image is opaque
        /// </summary>
        public bool Checker;

        /// <summary>
        /// The jpeg quality [1, 100]
        /// </summary>
        public int Quality = 90;

        /// <summary>
        /// The size of the image: the given one, else the source's, else the source's aspect ratio applied to the given width or height
        /// </summary>
        /// <param name="sourceWidth">The width of the source (ex: the svg's own size)</param>
        /// <param name="sourceHeight">The height of the source</param>
        /// <returns>The size in pixels (at least 1 × 1)</returns>
        public (int Width, int Height) SizeOf(double sourceWidth, double sourceHeight)
        {
            int w = Width, h = Height;
            if (w <= 0 && h <= 0)
                (w, h) = ((int)Math.Ceiling(sourceWidth), (int)Math.Ceiling(sourceHeight));
            else if (w <= 0)
                w = sourceHeight > 0 ? (int)Math.Round(h * sourceWidth / sourceHeight) : h;
            else if (h <= 0)
                h = sourceWidth > 0 ? (int)Math.Round(w * sourceHeight / sourceWidth) : w;
            return (Math.Max(1, w), Math.Max(1, h));
        }

        /// <summary>
        /// The gray of the checker square that a pixel is in (0-255)
        /// </summary>
        public static Byte CheckerGray(int x, int y) => ((x >> 4) + (y >> 4)) % 2 == 0 ? (Byte)96 : (Byte)64;

        /// <summary>
        /// Draw rgba pixels (not premultiplied) on the checker, in place: every pixel becomes opaque
        /// </summary>
        /// <param name="rgba">The pixels, rows top to bottom with no padding</param>
        /// <param name="width">The width in pixels</param>
        /// <param name="height">The height in pixels</param>
        public static void OnChecker(Span<Byte> rgba, int width, int height) => OnBackground(rgba, width, height, true);

        /// <summary>
        /// Draw rgba pixels (not premultiplied) on white, in place: every pixel becomes opaque (ex: for a jpeg)
        /// </summary>
        /// <param name="rgba">The pixels, rows top to bottom with no padding</param>
        /// <param name="width">The width in pixels</param>
        /// <param name="height">The height in pixels</param>
        public static void OnWhite(Span<Byte> rgba, int width, int height) => OnBackground(rgba, width, height, false);

        static void OnBackground(Span<Byte> rgba, int width, int height, bool checker)
        {
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                {
                    int i = (y * width + x) * 4;
                    int a = rgba[i + 3];
                    if (a == 255)
                        continue;
                    int bg = (checker ? CheckerGray(x, y) : 255) * (255 - a);
                    rgba[i] = (Byte)((rgba[i] * a + bg + 127) / 255);
                    rgba[i + 1] = (Byte)((rgba[i + 1] * a + bg + 127) / 255);
                    rgba[i + 2] = (Byte)((rgba[i + 2] * a + bg + 127) / 255);
                    rgba[i + 3] = 255;
                }
        }
    }
}
