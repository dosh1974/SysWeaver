using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using SysWeaver.Media;
using SysWeaver.MicroService.MediaStreamSource;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A camera that is connected to the computer that runs the server (USB or built in), on Windows and Linux.
    /// Most cameras can only be used by one program at a time.
    /// </summary>
    public sealed class MediaStreamWebCamera : MediaStreamFfmpegParams
    {
        /// <summary>
        /// The name of the camera, or a part of it (see <see cref="GetDevices"/>). Null = the first camera.
        /// On Linux it can also be the device, ex: "/dev/video0".
        /// </summary>
        public String Device;

        /// <summary>
        /// Width in pixels, 0 = 1280x720 if the camera has it. The camera must support the size.
        /// </summary>
        public int Width;

        /// <summary>
        /// Height in pixels, see <see cref="Width"/>
        /// </summary>
        public int Height;

        /// <summary>
        /// Pictures per second, 0 = 30 if the camera has it at the size. Fewer pictures give a longer delay.
        /// </summary>
        public int FrameRate;

        /// <summary>
        /// Extra ffmpeg input options of the device (dshow on Windows, v4l2 on Linux), ex: { "vcodec": "mjpeg" }
        /// </summary>
        public Dictionary<String, String> Options;

        static String DeviceFormat => OperatingSystem.IsWindows() ? "dshow" : OperatingSystem.IsLinux() ? "v4l2" : throw new PlatformNotSupportedException("Web cameras are supported on Windows and Linux");

        /// <summary>
        /// Get the cameras that are connected to this computer (doesn't turn them on)
        /// </summary>
        /// <returns>The unique id of every camera, and its name</returns>
        public static (String Id, String Name)[] GetDevices()
            //  (the list of ffmpeg fails on Windows when there is no microphone)
            => OperatingSystem.IsWindows() ? DirectShowDevices.GetCameras() : GetFfmpegDevices();

        static unsafe (String Id, String Name)[] GetFfmpegDevices()
        {
            RuntimeHelpers.RunClassConstructor(typeof(Ffmpeg).TypeHandle);
            var name = DeviceFormat;
            ffmpeg.avdevice_register_all();
            var format = ffmpeg.av_find_input_format(name);
            if (format == null)
                return [];
            AVDeviceInfoList* list = null;
            if (ffmpeg.avdevice_list_input_sources(format, null, null, &list) < 0)
                return [];
            try
            {
                var res = new List<(String, String)>();
                for (int i = 0; i < list->nb_devices; ++i)
                {
                    var d = list->devices[i];
                    //  (a device without media types is one that doesn't tell)
                    var video = d->nb_media_types <= 0;
                    for (int j = 0; j < d->nb_media_types; ++j)
                        video |= d->media_types[j] == AVMediaType.AVMEDIA_TYPE_VIDEO;
                    if (video)
                        res.Add((Marshal.PtrToStringUTF8((IntPtr)d->device_name), Marshal.PtrToStringUTF8((IntPtr)d->device_description)));
                }
                return res.ToArray();
            }
            finally
            {
                ffmpeg.avdevice_free_list_devices(&list);
            }
        }

        /// <inheritdoc/>
        protected internal override MediaStreamInput GetInput(bool failed, CancellationToken cancel)
        {
            var format = DeviceFormat;
            var id = Device?.Trim();
            if (!(OperatingSystem.IsLinux() && (id?.StartsWith("/dev/", StringComparison.Ordinal) ?? false)))
            {
                var all = GetDevices();
                var found = String.IsNullOrEmpty(id) ? all : all.Where(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase) || (x.Name?.Contains(id, StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
                if (found.Length <= 0)
                    throw new MediaStreamSourceException(all.Length <= 0 ? "No camera is connected" : "No camera is named " + id.ToQuoted() + ", there is " + String.Join(", ", all.Select(x => x.Name.ToQuoted())));
                id = found[0].Id;
            }
            var url = OperatingSystem.IsWindows() ? "video=" + id : id;
            //  The best first. Without a request many cameras send uncompressed pictures, over USB 2 that's only 5 - 10 per second in a large size:
            //  a long delay. With jpeg they can send 30.
            MediaStreamInput first = null;
            MediaStreamInput last = null;
            void Try(int width, int height, int rate, bool jpeg)
            {
                var o = new Dictionary<String, String>(StringComparer.Ordinal);
                if (OperatingSystem.IsWindows())
                    //  (the default is less than one large uncompressed picture)
                {
                    o["rtbufsize"] = "33554432";
                    //  The times of many cameras are uneven, when the picture was received is better
                    o["use_video_device_timestamps"] = "0";
                }
                if (jpeg)
                    o[OperatingSystem.IsWindows() ? "vcodec" : "input_format"] = "mjpeg";
                if (width > 0)
                    o["video_size"] = String.Create(CultureInfo.InvariantCulture, $"{width}x{height}");
                if (rate > 0)
                    o["framerate"] = rate.ToString(CultureInfo.InvariantCulture);
                if (Options != null)
                    foreach (var x in Options)
                        o[x.Key] = x.Value;
                var n = new MediaStreamInput
                {
                    Format = format,
                    Url = url,
                    Options = o,
                };
                if (last == null)
                    first = n;
                else
                    last.Fallback = n;
                last = n;
            }
            var haveSize = (Width > 0) && (Height > 0);
            var w = haveSize ? Width : 1280;
            var h = haveSize ? Height : 720;
            var wanted = FrameRate > 0 ? FrameRate : 30;
            //  (a format in the options isn't combined with jpeg)
            if ((Options == null) || !(Options.ContainsKey("vcodec") || Options.ContainsKey("pixel_format") || Options.ContainsKey("input_format")))
            {
                Try(w, h, wanted, true);
                if (FrameRate <= 0)
                    Try(w, h, 0, true);
            }
            Try(w, h, wanted, false);
            if (!haveSize)
                Try(640, 480, wanted, false);
            //  Something is better than nothing, but not another size or rate than what was asked for
            if (FrameRate <= 0)
                Try(haveSize ? w : 0, h, 0, false);
            return first;
        }
    }
}
