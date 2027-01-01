using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using FFmpeg.AutoGen.Abstractions;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Makes video pictures of textures: turns them upright, scales them, adds the pointer and converts the colors.
    /// With the graphics card the picture never leaves its memory: the video processor does it all, and writes to a texture that the encoder of the same card reads.
    /// Without it the picture is copied to system memory, where the same is done by the cpu.
    /// </summary>
    [SupportedOSPlatform("windows10.0.17763")]
    sealed unsafe class DxConverter : IDisposable
    {
        const uint VendorNvidia = 0x10DE;
        const uint VendorAmd = 0x1002;
        const uint VendorIntel = 0x8086;

        /// <exception cref="NotSupportedException">The graphics card can't do it</exception>
        public DxConverter(void* device, void* context, uint vendor, in Dx.DuplicationDesc source, MediaStreamScreen p, bool gpu)
        {
            Cursor = p.Cursor;
            Chroma444 = p.Chroma444;
            Vendor = vendor;
            MemoryEncoders = p.Encoder == MediaStreamScreenEncoders.Cpu ? ["libx264"] : ["h264_nvenc", "libx264"];
            Device = device;
            Context = context;
            Source = source;
            //  (the picture isn't rotated, the size is of the rotated screen)
            Rotation = Math.Clamp(source.Rotation - 1, 0, 3);
            SourceWidth = (int)source.Width;
            SourceHeight = (int)source.Height;
            TextureWidth = (Rotation & 1) != 0 ? SourceHeight : SourceWidth;
            TextureHeight = (Rotation & 1) != 0 ? SourceWidth : SourceHeight;
            (Width, Height) = GetSize(SourceWidth, SourceHeight, p.MaxWidth, p.MaxHeight);
            if (!gpu)
                return;
            if (Chroma444 && (vendor != VendorNvidia))
                throw new NotSupportedException("this graphics card can't encode 4:4:4");
            try
            {
                CreateGpu(Math.Clamp(p.FrameRate, 1, 240));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// The size of the video: within the limits, with the proportions of the screen, and even.
        /// H.264 hardware is limited to 4096 pixels.
        /// </summary>
        internal static (int Width, int Height) GetSize(int width, int height, int maxWidth, int maxHeight)
        {
            const int max = 4096;
            var s = Math.Min((double)(maxWidth > 0 ? Math.Min(maxWidth, max) : max) / width, (double)(maxHeight > 0 ? Math.Min(maxHeight, max) : max) / height);
            if (s > 1)
                s = 1;
            return (Math.Max(160, (int)Math.Round(width * s) & ~1), Math.Max(64, (int)Math.Round(height * s) & ~1));
        }

        readonly bool Cursor;
        readonly bool Chroma444;
        readonly uint Vendor;
        readonly Dx.DuplicationDesc Source;
        readonly int Rotation;
        readonly int SourceWidth;
        readonly int SourceHeight;
        readonly int TextureWidth;
        readonly int TextureHeight;

        //  Owned by the creator
        readonly void* Device;
        readonly void* Context;

        public readonly int Width;
        public readonly int Height;

        /// <summary>
        /// Null when the pictures are in system memory
        /// </summary>
        public AVBufferRef* HwFrames => Frames;

        /// <summary>
        /// The encoders that can use the pictures, the best first
        /// </summary>
        public IReadOnlyList<String> Encoders => Frames == null ? MemoryEncoders : Vendor switch
        {
            VendorNvidia => Chroma444 ? ["h264_nvenc"] : ["h264_nvenc", "h264_mf"],
            VendorAmd => ["h264_amf", "h264_mf"],
            VendorIntel => ["h264_qsv", "h264_mf"],
            _ => ["h264_mf"],
        };

        //  Another card than the one with the screen can also encode, that's a lot less work for the cpu
        readonly String[] MemoryEncoders;

        uint[] Pointer;
        int PointerWidth;
        int PointerHeight;
        int PointerX;
        int PointerY;
        bool PointerVisible;
        void* PointerTexture;
        void* PointerView;

        /// <summary>
        /// Set what the pointer looks like
        /// </summary>
        /// <param name="pixels">BGRA with straight alpha</param>
        /// <param name="width">The width</param>
        /// <param name="height">The height</param>
        public void SetPointerShape(uint[] pixels, int width, int height)
        {
            Dx.Release(ref PointerView);
            Dx.Release(ref PointerTexture);
            Pointer = pixels;
            PointerWidth = width;
            PointerHeight = height;
        }

        /// <summary>
        /// Set where the pointer is on the screen
        /// </summary>
        public void SetPointer(bool visible, int x, int y)
        {
            PointerVisible = visible;
            PointerX = x;
            PointerY = y;
        }

        /// <summary>
        /// Make a video picture
        /// </summary>
        /// <param name="texture">The screen</param>
        /// <param name="to">The picture</param>
        public void Render(void* texture, AVFrame* to)
        {
            if (Frames != null)
                RenderGpu(texture, to);
            else
                RenderCpu(texture, to);
        }

        #region Graphics card

        AVBufferRef* Frames;
        void* VideoDevice;
        void* VideoContext;
        void* Enumerator;
        void* Processor;
        void* InputTexture;
        void* InputView;
        void* CopyTexture;
        readonly Dictionary<(IntPtr, int), IntPtr> OutputViews = new();
        bool DrawPointer;

        void CreateGpu(int fps)
        {
            static void Need(int hr, String what)
            {
                if (hr < 0)
                    throw new NotSupportedException(what + " (0x" + ((uint)hr).ToString("X8") + ")");
            }
            VideoDevice = Dx.Query(Device, Dx.IVideoDevice);
            VideoContext = Dx.Query(Context, Dx.IVideoContext);
            if ((VideoDevice == null) || (VideoContext == null))
                throw new NotSupportedException("no video support");
            Need(Dx.CreateEnumerator(VideoDevice, new Dx.ProcessorDesc
            {
                InNum = (uint)fps, InDen = 1, InWidth = (uint)TextureWidth, InHeight = (uint)TextureHeight,
                OutNum = (uint)fps, OutDen = 1, OutWidth = (uint)Width, OutHeight = (uint)Height,
            }, out Enumerator), "no video processor");
            var caps = Dx.GetCaps(Enumerator);
            if ((Rotation != 0) && ((caps.Feature & 0x40) == 0))
                throw new NotSupportedException("the video processor can't rotate");
            DrawPointer = Cursor && (caps.MaxInputStreams > 1);
            if (Cursor && !DrawPointer)
                throw new NotSupportedException("the video processor can't add the pointer");
            Need(Dx.CreateProcessor(VideoDevice, Enumerator, out Processor), "no video processor");
            Dx.SetOutputColor(VideoContext, Processor, Chroma444 ? Dx.ColorRgbFull : Dx.ColorBt709Limited);
            for (uint i = 0; i < (DrawPointer ? 2u : 1u); ++i)
            {
                Dx.SetStreamProgressive(VideoContext, Processor, i);
                Dx.SetStreamColor(VideoContext, Processor, i, Dx.ColorRgbFull);
                Dx.DisableAutoProcessing(VideoContext, Processor, i);
            }
            Dx.SetStreamRects(VideoContext, Processor, 0, new Dx.Rect { Right = TextureWidth, Bottom = TextureHeight }, new Dx.Rect { Right = Width, Bottom = Height });
            if (Rotation != 0)
                Dx.SetStreamRotation(VideoContext, Processor, 0, Rotation);
            if (DrawPointer)
                Dx.SetStreamAlpha(VideoContext, Processor, 1);

            //  Let ffmpeg use the same device, and allocate the pictures on it
            var dev = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
            if (dev == null)
                throw new NotSupportedException("no Direct3D support in ffmpeg");
            try
            {
                Dx.AddRef(Device);
                ((AVD3D11VADeviceContext*)((AVHWDeviceContext*)dev->data)->hwctx)->device = (ID3D11Device*)Device;
                Need(ffmpeg.av_hwdevice_ctx_init(dev), "ffmpeg can't use the graphics card");
                Frames = ffmpeg.av_hwframe_ctx_alloc(dev);
            }
            finally
            {
                ffmpeg.av_buffer_unref(&dev);
            }
            var f = (AVHWFramesContext*)Frames->data;
            f->format = AVPixelFormat.AV_PIX_FMT_D3D11;
            f->sw_format = Chroma444 ? AVPixelFormat.AV_PIX_FMT_BGRA : AVPixelFormat.AV_PIX_FMT_NV12;
            f->width = Width;
            f->height = Height;
            //  (no pool: not all cards can render to an array of textures)
            f->initial_pool_size = 0;
            ((AVD3D11VAFramesContext*)f->hwctx)->BindFlags = Dx.BindRenderTarget;
            Need(ffmpeg.av_hwframe_ctx_init(Frames), "no video textures");
        }

        void RenderGpu(void* texture, AVFrame* to)
        {
            //  Windows normally uses the same texture all the time
            if ((InputView == null) || (InputTexture != texture))
            {
                Dx.Release(ref InputView);
                InputTexture = null;
                if ((CopyTexture == null) && (Dx.CreateInputView(VideoDevice, texture, Enumerator, out InputView) < 0))
                    CopyTexture = Dx.CreateTexture(Device, new Dx.TextureDesc
                    {
                        Width = (uint)TextureWidth, Height = (uint)TextureHeight, MipLevels = 1, ArraySize = 1, Format = Source.Format, SampleCount = 1,
                        BindFlags = Dx.BindRenderTarget | Dx.BindShaderResource,
                    });
                if (CopyTexture != null)
                    Dx.Check(Dx.CreateInputView(VideoDevice, CopyTexture, Enumerator, out InputView), "Can't read the screen");
                InputTexture = texture;
            }
            if (CopyTexture != null)
                Dx.Copy(Context, CopyTexture, texture);
            var key = ((IntPtr)to->data[0], (int)to->data[1]);
            if (!OutputViews.TryGetValue(key, out var view))
            {
                Dx.Check(Dx.CreateOutputView(VideoDevice, to->data[0], (uint)key.Item2, Enumerator, out var v), "Can't write the video picture");
                OutputViews[key] = view = (IntPtr)v;
            }
            var streams = stackalloc Dx.ProcessorStream[2];
            streams[0] = new Dx.ProcessorStream { Enable = 1, Input = InputView };
            uint count = 1;
            if (DrawPointer && PointerVisible && (Pointer != null) && PlacePointer())
            {
                streams[1] = new Dx.ProcessorStream { Enable = 1, Input = PointerView };
                count = 2;
            }
            Dx.Check(Dx.Blt(VideoContext, Processor, (void*)view, streams, count), "Can't convert the screen");
        }

        /// <summary>
        /// Prepare the pointer
        /// </summary>
        /// <returns>False if nothing of it is on the screen</returns>
        bool PlacePointer()
        {
            //  The visible part
            int x = PointerX, y = PointerY;
            var s = new Dx.Rect { Left = Math.Max(0, -x), Top = Math.Max(0, -y), Right = Math.Min(PointerWidth, SourceWidth - x), Bottom = Math.Min(PointerHeight, SourceHeight - y) };
            if ((s.Left >= s.Right) || (s.Top >= s.Bottom))
                return false;
            double sx = (double)Width / SourceWidth, sy = (double)Height / SourceHeight;
            var d = new Dx.Rect { Left = (int)Math.Round((x + s.Left) * sx), Top = (int)Math.Round((y + s.Top) * sy), Right = (int)Math.Round((x + s.Right) * sx), Bottom = (int)Math.Round((y + s.Bottom) * sy) };
            if ((d.Left >= d.Right) || (d.Top >= d.Bottom))
                return false;
            if (PointerView == null)
            {
                fixed (uint* p = Pointer)
                {
                    var data = new Dx.SubresourceData { Data = p, Pitch = (uint)PointerWidth * 4 };
                    PointerTexture = Dx.CreateTexture(Device, new Dx.TextureDesc
                    {
                        Width = (uint)PointerWidth, Height = (uint)PointerHeight, MipLevels = 1, ArraySize = 1, Format = Dx.FormatBgra, SampleCount = 1,
                        BindFlags = Dx.BindRenderTarget | Dx.BindShaderResource,
                    }, &data);
                }
                Dx.Check(Dx.CreateInputView(VideoDevice, PointerTexture, Enumerator, out PointerView), "Can't show the pointer");
            }
            Dx.SetStreamRects(VideoContext, Processor, 1, s, d);
            return true;
        }

        #endregion//Graphics card

        #region Cpu

        void* Staging;
        SwsContext* Sws;
        Byte[] Work;

        void RenderCpu(void* texture, AVFrame* to)
        {
            if (Staging == null)
                Staging = Dx.CreateTexture(Device, new Dx.TextureDesc
                {
                    Width = (uint)TextureWidth, Height = (uint)TextureHeight, MipLevels = 1, ArraySize = 1, Format = Source.Format, SampleCount = 1,
                    Usage = Dx.UsageStaging, CpuFlags = Dx.CpuRead,
                });
            if (Source.Format != Dx.FormatBgra)
                throw new MediaStreamSourceException("The pixel format of the screen isn't supported (" + Source.Format + ")");
            Dx.Copy(Context, Staging, texture);
            var pitch = SourceWidth * 4;
            Work ??= new Byte[pitch * SourceHeight];
            fixed (Byte* work = Work)
            {
                var m = Dx.Map(Context, Staging);
                try
                {
                    CopyRotated((uint*)m.Data, (int)(m.Pitch / 4), (uint*)work, SourceWidth, SourceHeight, Rotation);
                }
                finally
                {
                    Dx.Unmap(Context, Staging);
                }
                if (PointerVisible && (Pointer != null))
                    PointerShape.Draw(work, SourceWidth, SourceHeight, pitch, Pointer, PointerWidth, PointerHeight, PointerX, PointerY);
                if (Sws == null)
                {
                    var flags = (Width == SourceWidth) && (Height == SourceHeight) ? SwsFlags.SWS_BILINEAR : SwsFlags.SWS_AREA;
                    Sws = ffmpeg.sws_getContext(SourceWidth, SourceHeight, AVPixelFormat.AV_PIX_FMT_BGR0, Width, Height, (AVPixelFormat)to->format, (int)flags, null, null, null);
                    if (Sws == null)
                        throw new MediaStreamSourceException("Can't convert the picture");
                    var bt709 = *(int4*)ffmpeg.sws_getCoefficients(1);
                    ffmpeg.sws_setColorspaceDetails(Sws, bt709, 1, bt709, 0, 0, 1 << 16, 1 << 16);
                }
                byte*[] data = [work, null, null, null];
                int[] lines = [pitch, 0, 0, 0];
                ffmpeg.sws_scale(Sws, data, lines, 0, SourceHeight, to->data, to->linesize);
            }
        }

        /// <summary>
        /// Copy a picture and turn it upright
        /// </summary>
        /// <param name="from">The pixels</param>
        /// <param name="fromPitch">Pixels per row</param>
        /// <param name="to">Where to write it</param>
        /// <param name="width">The width of the result</param>
        /// <param name="height">The height of the result</param>
        /// <param name="rotation">Quarters clockwise, 0 - 3</param>
        internal static void CopyRotated(uint* from, int fromPitch, uint* to, int width, int height, int rotation)
        {
            for (int y = 0; y < height; ++y)
            {
                var row = to + (long)y * width;
                switch (rotation)
                {
                    case 0:
                        new ReadOnlySpan<uint>(from + (long)y * fromPitch, width).CopyTo(new Span<uint>(row, width));
                        break;
                    case 1:
                        for (int x = 0; x < width; ++x)
                            row[x] = from[(long)(width - 1 - x) * fromPitch + y];
                        break;
                    case 2:
                        for (int x = 0; x < width; ++x)
                            row[x] = from[(long)(height - 1 - y) * fromPitch + width - 1 - x];
                        break;
                    default:
                        for (int x = 0; x < width; ++x)
                            row[x] = from[(long)x * fromPitch + height - 1 - y];
                        break;
                }
            }
        }

        #endregion//Cpu

        public void Dispose()
        {
            foreach (var x in OutputViews.Values)
            {
                var v = (void*)x;
                Dx.Release(ref v);
            }
            OutputViews.Clear();
            Dx.Release(ref InputView);
            Dx.Release(ref PointerView);
            Dx.Release(ref PointerTexture);
            Dx.Release(ref CopyTexture);
            Dx.Release(ref Staging);
            Dx.Release(ref Processor);
            Dx.Release(ref Enumerator);
            Dx.Release(ref VideoContext);
            Dx.Release(ref VideoDevice);
            fixed (AVBufferRef** f = &Frames)
                ffmpeg.av_buffer_unref(f);
            if (Sws != null)
                ffmpeg.sws_freeContext(Sws);
            Sws = null;
        }
    }
}
