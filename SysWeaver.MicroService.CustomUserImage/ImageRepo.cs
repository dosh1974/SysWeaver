using ImageMagick;
using System;
using System.IO;
using System.Threading.Tasks;
using SysWeaver.Media;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// A file repository for images: an uploaded image is saved in each of the configured sizes
    /// (next to the original, which is stored by <see cref="StaticFileRepo"/>).
    /// The repository always accepts the same image extensions as <see cref="CustomUserImageService"/> (png, tif, tiff, jpg, jpeg, webp, avif):
    /// the configured <see cref="StaticFileRepo.Extensions"/>, <see cref="StaticFileRepo.SavePreCompressed"/> (false) and <see cref="StaticFileRepo.Compression"/> ("") are overwritten.
    /// </summary>
    public sealed class ImageRepo : StaticFileRepo
    {
                





        /// <summary>
        /// The sizes to save the file as
        /// </summary>
        public ImageSize[] Sizes;

        /// <summary>
        /// Force the supported image extensions and the compression settings before the base class handles the request
        /// </summary>
        protected override Task<Tuple<FileUploadStatus, object>> OnRequest(HttpServerRequest r, bool isUpload)
        {
            Extensions = ImageRepoService.SupportedSourceExts;
            SavePreCompressed = false;
            Compression = "";
            return base.OnRequest(r, isUpload);
        }

        /// <summary>
        /// Decode the uploaded image and save it in each of the <see cref="Sizes"/> (in the folder of the uploaded file)
        /// </summary>
        /// <returns><see cref="FileUploadStatus.InvalidFile"/> if the data isn't an image in a supported format, <see cref="FileUploadStatus.RefuseSize"/> if the
        /// image is larger than <see cref="ImageRepoService.MaxSourcePixels"/> (the uploaded file is removed in both cases), else <see cref="FileUploadStatus.None"/></returns>
        protected override async Task<FileUploadStatus> OnUploaded(FileInfo file, long replacedSize, FileUploadInfo info, HttpServerRequest r, object context)
        {
            MagickImage decoded;
            var refused = FileUploadStatus.None;
            using (var data = await FileReadOnlyMemory.ReadAsync(file.FullName).ConfigureAwait(false))
            {
                try
                {
                    decoded = ImageRepoService.ReadSupportedSource(data.Memory);
                    if (decoded == null)
                        refused = FileUploadStatus.InvalidFile;
                }
                catch (ArgumentException)
                {
                    //  More pixels than allowed (checked from the header, before decoding)
                    decoded = null;
                    refused = FileUploadStatus.RefuseSize;
                }
            }
            if (refused != FileUploadStatus.None)
            {
                //  (the data is released first: it may be a mapped file) A refused upload isn't kept
                await PathExt.TryDeleteFileAsync(file.FullName).ConfigureAwait(false);
                return refused;
            }
            using var img = decoded;
            var fn = Path.GetFileNameWithoutExtension(file.Name);
            var sizes = Sizes;
            var ss = sizes.Length;
            ReadOnlyMemory<Byte>[] imgs = new ReadOnlyMemory<byte>[ss];
            String[] names = new string[ss];

            for (int i = 0; i < ss; ++i)
            {
                var size = sizes[i];
                using var resized = img.Clone() as MagickImage;

                var bgCol = new MagickColor(size.Background ?? "#000");
                if ((!size.AllowTransparent) && (img.HasAlpha))
                {
                    resized.BackgroundColor = bgCol;
                    resized.Alpha(AlphaAction.Remove);
                }

                int w = (int)resized.Width;
                int h = (int)resized.Height;
                int tw = size.Width;
                int th = size.Height;
                if (tw > 0)
                {
                    if (th <= 0)
                        th = (h * tw + (w >> 1)) / w;
                }else
                {
                    if (th > 0)
                    {
                        tw = (w * th + (h >> 1)) / h;
                    }else
                    {
                        tw = w;
                        th = h;
                    }
                }
                if ((tw != w) || (th != h))
                {
                    var es = size.ExactSize;
                    if (size.Fit)
                        ImageTools.FitInto(resized, tw, th, es, es ? bgCol : null);
                    else
                        ImageTools.FillInto(resized, tw, th, es);
                }
                ImageRepoService.SaveFormats.TryGetValue(size.Ext, out var save);
                resized.Format = save.SaveFormat;
                resized.Quality = (uint)Math.Max(10, Math.Min(100, size.Quality));
                imgs[i] = ImageTools.ToData(resized);
                names[i] = String.Format(size.Name, fn) + save.SaveExt;
            }
            var folder = file.DirectoryName;
            for (int i = 0; i < ss; ++i)
                await FileExt.WriteMemoryAsync(Path.Combine(folder, names[i]), imgs[i]).ConfigureAwait(false);
            return FileUploadStatus.None;
        }

    }
}
