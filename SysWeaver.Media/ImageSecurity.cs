using ImageMagick;
using ImageMagick.Configuration;
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace SysWeaver.Media
{
    /// <summary>
    /// Hardening of ImageMagick (Magick.NET) for decoding untrusted images (thumbnails of user files and of web images that anyone can ask for).
    /// Sets global resource limits and a restrictive security policy once, before the first image is read (see <see cref="Init"/>).
    /// </summary>
    public static class ImageSecurity
    {
        /// <summary>
        /// The most pixels (width * height) of an untrusted image that is decoded (100 megapixels: above any phone or camera photo, a 32 bit image of that size is 400 MB decoded)
        /// </summary>
        public const ulong MaxPixels = 100_000_000;

        /// <summary>
        /// The max width and height in pixels of any image that ImageMagick handles
        /// </summary>
        public const ulong MaxSide = 32768;

        /// <summary>
        /// The most pixels that ImageMagick keeps in memory, larger images are cached on disk (256 megapixels)
        /// </summary>
        public const ulong MaxAreaInMemory = 256_000_000;

        /// <summary>
        /// The pixel cache memory limit in bytes (1 GB, more is cached on disk)
        /// </summary>
        public const ulong MaxMemory = 1UL << 30;

        /// <summary>
        /// The pixel cache disk limit in bytes (2 GB, more fails)
        /// </summary>
        public const ulong MaxDisk = 2UL << 30;

        /// <summary>
        /// The most frames of an image (animation)
        /// </summary>
        public const ulong MaxFrames = 1000;

        /// <summary>
        /// The most bytes that are buffered when a web image is downloaded (a header check needs to read it twice)
        /// </summary>
        public const long MaxDownloadBytes = 128L * 1024 * 1024;

        /// <summary>
        /// The ImageMagick security policy: no coders that read other files, urls or render text / scripts.
        /// Ghostscript formats (PDF, PS, EPS, XPS, AI) are denied too. A blanket delegate deny is not used: svg tries its (optional) external renderer first and fails instead of falling back. Svg is kept (it can't fetch anything as the URL, HTTP, HTTPS and FTP coders are denied, and the path "@*" (indirect reads) is denied).
        /// </summary>
        public const String Policy =
@"<?xml version=""1.0"" encoding=""UTF-8""?>
<policymap>
  <policy domain=""coder"" rights=""none"" pattern=""{URL,HTTP,HTTPS,FTP,MVG,MSL,TEXT,TXT,LABEL,CAPTION,PANGO,EPHEMERAL,SCRIPT,VID,SHOW,PDF,PS,PS2,PS3,EPS,EPSF,EPSI,EPT,EPDF,XPS,AI}"" />
  <policy domain=""path"" rights=""none"" pattern=""@*"" />
</policymap>";

        static readonly Object Lock = new Object();
        static bool Done;

        /// <summary>
        /// Apply the limits and the security policy (once, thread safe, called before the first image is read by this assembly)
        /// </summary>
        public static void Init()
        {
            if (Done)
                return;
            lock (Lock)
            {
                if (Done)
                    return;
                try
                {
                    var files = ConfigurationFiles.Default;
                    files.Policy.Data = Policy;
                    MagickNET.Initialize(files);
                }
                catch
                {
                    //  The limits below still apply
                }
                ResourceLimits.Width = MaxSide;
                ResourceLimits.Height = MaxSide;
                ResourceLimits.Area = MaxAreaInMemory;
                ResourceLimits.Memory = MaxMemory;
                ResourceLimits.Disk = MaxDisk;
                ResourceLimits.ListLength = MaxFrames;
                Done = true;
            }
        }

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255", Justification = "Deliberate: the limits and the policy must apply before any image is read through Magick.NET, also on a code path that doesn't call Init")]
        internal static void ModuleInit() => Init();

        static ArgumentException TooLarge(uint w, uint h)
            => new ArgumentException(String.Concat("The image is too large (", w.ToString(System.Globalization.CultureInfo.InvariantCulture), " x ",
                h.ToString(System.Globalization.CultureInfo.InvariantCulture), " pixels, at most ", (MaxPixels / 1000000).ToString(System.Globalization.CultureInfo.InvariantCulture), " megapixels)"));

        /// <summary>
        /// Throw if the size is above <see cref="MaxPixels"/>
        /// </summary>
        public static void CheckSize(uint width, uint height)
        {
            if ((ulong)width * height > MaxPixels)
                throw TooLarge(width, height);
        }

        /// <summary>
        /// Read the header of a file (not the pixels) and throw if it declares more than <see cref="MaxPixels"/> pixels
        /// </summary>
        public static void CheckFile(String filename)
        {
            Init();
            var i = new MagickImageInfo(filename);
            CheckSize(i.Width, i.Height);
        }

        /// <summary>
        /// Read the header of an encoded image and throw if it declares more than <see cref="MaxPixels"/> pixels
        /// </summary>
        public static void CheckData(ReadOnlySpan<Byte> data)
        {
            Init();
            var i = new MagickImageInfo(data);
            CheckSize(i.Width, i.Height);
        }
    }
}
