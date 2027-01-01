using System;
using System.Collections.Generic;
using FFmpeg.AutoGen.Abstractions;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Encodes the pictures of a <see cref="MediaStreamScreenCapture"/> to H.264 with as little delay as possible and pushes them to a stream.
    /// </summary>
    sealed unsafe class MediaStreamScreenEncoder : IDisposable
    {
        /// <summary>
        /// How long a picture can be shown (seconds). A new one must be sent before that, also when nothing changes.
        /// </summary>
        public const double HoldSeconds = 2.5;

        static readonly int EAgain = ffmpeg.AVERROR(ffmpeg.EAGAIN);

        /// <summary>
        /// Create an encoder: the first that works
        /// </summary>
        /// <param name="capture">The capture</param>
        /// <param name="p">The options</param>
        /// <param name="writer">Where to write the encoded pictures</param>
        /// <param name="problems">Gets the encoders that failed and why</param>
        /// <returns>The encoder, null if none works</returns>
        public static MediaStreamScreenEncoder Open(MediaStreamScreenCapture capture, MediaStreamScreen p, Mp4Writer writer, List<String> problems)
        {
            foreach (var name in capture.Encoders)
            {
                var codec = ffmpeg.avcodec_find_encoder_by_name(name);
                if (codec == null)
                {
                    problems.Add(name + ": not available");
                    continue;
                }
                var e = new MediaStreamScreenEncoder(name, writer);
                var r = e.Start(codec, capture, p);
                if (r >= 0)
                    return e;
                e.Dispose();
                problems.Add(name + ": " + Mp4Writer.ErrorText(r));
            }
            return null;
        }

        MediaStreamScreenEncoder(String name, Mp4Writer writer)
        {
            Name = name;
            Writer = writer;
        }

        /// <summary>
        /// The name of the encoder
        /// </summary>
        public readonly String Name;

        readonly Mp4Writer Writer;
        readonly Mp4Writer.Track Track = new Mp4Writer.Track { IsVideo = true, Id = 1 };
        AVCodecContext* Encoder;
        AVPacket* Packet;
        AVFrame* Current;
        //  (owned by the capture)
        AVBufferRef* HwFrames;
        //  The same frames as Quick Sync sees them
        AVBufferRef* QsvFrames;
        AVFrame* Mapped;
        long LastPts = long.MinValue;
        long LastNew = long.MinValue;
        long LastOut = long.MinValue;

        int Start(AVCodec* codec, MediaStreamScreenCapture capture, MediaStreamScreen p)
        {
            var e = ffmpeg.avcodec_alloc_context3(codec);
            Encoder = e;
            var fps = Math.Clamp(p.FrameRate, 1, 240);
            e->width = capture.Width;
            e->height = capture.Height;
            HwFrames = capture.HwFrames;
            if (HwFrames != null)
            {
                e->pix_fmt = ((AVHWFramesContext*)HwFrames->data)->format;
                e->sw_pix_fmt = ((AVHWFramesContext*)HwFrames->data)->sw_format;
                if (Name.EndsWith("_qsv", StringComparison.Ordinal) && (e->pix_fmt != AVPixelFormat.AV_PIX_FMT_QSV))
                {
                    //  Quick Sync reads the textures of the capture, but only as frames of its own kind
                    AVBufferRef* device = null;
                    AVBufferRef* frames = null;
                    var m = ffmpeg.av_hwdevice_ctx_create_derived(&device, AVHWDeviceType.AV_HWDEVICE_TYPE_QSV, ((AVHWFramesContext*)HwFrames->data)->device_ref, 0);
                    if (m >= 0)
                        m = ffmpeg.av_hwframe_ctx_create_derived(&frames, AVPixelFormat.AV_PIX_FMT_QSV, device, HwFrames, 1);
                    ffmpeg.av_buffer_unref(&device);
                    QsvFrames = frames;
                    if (m < 0)
                        return m;
                    Mapped = ffmpeg.av_frame_alloc();
                    e->pix_fmt = AVPixelFormat.AV_PIX_FMT_QSV;
                }
                e->hw_frames_ctx = ffmpeg.av_buffer_ref(QsvFrames != null ? QsvFrames : HwFrames);
            }
            else
                e->pix_fmt = p.Chroma444 ? AVPixelFormat.AV_PIX_FMT_YUV444P : AVPixelFormat.AV_PIX_FMT_YUV420P;
            e->color_range = AVColorRange.AVCOL_RANGE_MPEG;
            e->colorspace = AVColorSpace.AVCOL_SPC_BT709;
            e->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
            e->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            e->time_base = new AVRational { num = 1, den = 90000 };
            e->framerate = new AVRational { num = fps, den = 1 };
            e->gop_size = Math.Max(1, (int)Math.Round(fps * Math.Max(0.1, p.KeySeconds)));
            e->max_b_frames = 0;
            var max = Math.Max(100, p.MaxKbps) * 1000L;
            e->rc_max_rate = max;
            e->rc_buffer_size = (int)Math.Min(int.MaxValue, max);
            e->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER | ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            var quality = Math.Clamp(p.Quality, 0, 51).ToString();
            AVDictionary* o = null;
            static void SetOption(AVDictionary** to, String key, String value) => ffmpeg.av_dict_set(to, key, value, 0);
            switch (Name)
            {
                case "h264_nvenc":
                    SetOption(&o, "preset", "p3");
                    SetOption(&o, "tune", "ull");
                    SetOption(&o, "rc", "vbr");
                    SetOption(&o, "cq", quality);
                    SetOption(&o, "delay", "0");
                    SetOption(&o, "zerolatency", "1");
                    SetOption(&o, "forced-idr", "1");
                    if (p.Chroma444)
                    {
                        SetOption(&o, "profile", "high444p");
                        SetOption(&o, "rgb_mode", "yuv444");
                    }
                    break;
                case "h264_amf":
                    SetOption(&o, "usage", "ultralowlatency");
                    SetOption(&o, "quality", "speed");
                    SetOption(&o, "rc", "vbr_latency");
                    e->bit_rate = max / 2;
                    SetOption(&o, "forced_idr", "1");
                    break;
                case "h264_qsv":
                    SetOption(&o, "preset", "veryfast");
                    SetOption(&o, "async_depth", "1");
                    SetOption(&o, "look_ahead", "0");
                    SetOption(&o, "forced_idr", "1");
                    e->global_quality = Math.Clamp(p.Quality, 1, 51);
                    e->bit_rate = max / 2;
                    break;
                case "h264_mf":
                    SetOption(&o, "hw_encoding", "1");
                    SetOption(&o, "scenario", "display_remoting");
                    SetOption(&o, "rate_control", "ld_vbr");
                    e->bit_rate = max / 2;
                    break;
                case "libx264":
                    SetOption(&o, "preset", "veryfast");
                    SetOption(&o, "tune", "zerolatency");
                    SetOption(&o, "crf", quality);
                    SetOption(&o, "forced-idr", "1");
                    //  Leave most of the computer to its user
                    e->thread_count = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
                    break;
            }
            var r = ffmpeg.avcodec_open2(e, codec, &o);
            ffmpeg.av_dict_free(&o);
            if (r < 0)
                return r;
            Packet = ffmpeg.av_packet_alloc();
            return 0;
        }

        static void Check(int e, String what)
        {
            if (e < 0)
                throw new MediaStreamSourceException(what + ": " + Mp4Writer.ErrorText(e));
        }

        /// <summary>
        /// True if the encoder hasn't returned the latest new picture yet (it may need some time, or keep it until it gets another)
        /// </summary>
        public bool IsBehind => LastOut < LastNew;

        /// <summary>
        /// Push what the encoder has completed since the last call
        /// </summary>
        /// <returns>True if something was pushed to the stream</returns>
        public bool Poll() => Receive();

        /// <summary>
        /// Get an unused frame for a new picture
        /// </summary>
        public AVFrame* NewFrame()
        {
            fixed (AVFrame** c = &Current)
                ffmpeg.av_frame_free(c);
            var f = ffmpeg.av_frame_alloc();
            Current = f;
            if (HwFrames != null)
                Check(ffmpeg.av_hwframe_get_buffer(HwFrames, f, 0), "No free picture");
            else
            {
                f->format = (int)Encoder->pix_fmt;
                f->width = Encoder->width;
                f->height = Encoder->height;
                Check(ffmpeg.av_frame_get_buffer(f, 0), "Can't allocate a picture");
            }
            f->color_range = Encoder->color_range;
            f->colorspace = Encoder->colorspace;
            f->color_primaries = Encoder->color_primaries;
            f->color_trc = Encoder->color_trc;
            return f;
        }

        bool HaveInit;

        /// <summary>
        /// Encode the current picture (again if there is no new one)
        /// </summary>
        /// <param name="time">The time in seconds on the time line of the stream</param>
        /// <param name="isNew">True if the picture hasn't been encoded before</param>
        /// <returns>True if something was pushed to the stream</returns>
        public bool Encode(double time, bool isNew)
        {
            var f = Current;
            var pts = Math.Max((long)Math.Round(time * 90000), LastPts + 1);
            LastPts = pts;
            if (isNew)
                LastNew = pts;
            f->pts = pts;
            f->pict_type = AVPictureType.AV_PICTURE_TYPE_NONE;
            var e = Encoder;
            if (QsvFrames != null)
            {
                var m = Mapped;
                ffmpeg.av_frame_unref(m);
                m->format = (int)AVPixelFormat.AV_PIX_FMT_QSV;
                m->hw_frames_ctx = ffmpeg.av_buffer_ref(QsvFrames);
                Check(ffmpeg.av_hwframe_map(m, f, 1), "Can't encode the screen");
                Check(ffmpeg.av_frame_copy_props(m, f), "Can't encode the screen");
                f = m;
            }
            var r = ffmpeg.avcodec_send_frame(e, f);
            bool any = false;
            if (r == EAgain)
            {
                any = Receive();
                r = ffmpeg.avcodec_send_frame(e, f);
            }
            Check(r, "Can't encode the screen");
            return Receive() || any;
        }

        bool Receive()
        {
            var p = Packet;
            bool any = false;
            for (; ; )
            {
                var r = ffmpeg.avcodec_receive_packet(Encoder, p);
                if ((r == EAgain) || (r == ffmpeg.AVERROR_EOF))
                    return any;
                Check(r, "Can't encode the screen");
                try
                {
                    LastOut = Math.Max(LastOut, p->pts);
                    var isKey = (p->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
                    if (!HaveInit)
                    {
                        if (!isKey)
                            continue;
                        SetInit(p);
                    }
                    //  (no B-frames: decoded in the order they are shown)
                    var t = p->pts / 90000.0;
                    any |= Writer.Send(Track, new ReadOnlySpan<Byte>(p->data, p->size), t, t, HoldSeconds, isKey, true, true);
                }
                finally
                {
                    ffmpeg.av_packet_unref(p);
                }
            }
        }

        void SetInit(AVPacket* key)
        {
            var e = Encoder;
            if (e->extradata_size <= 0)
            {
                //  Some encoders only have the parameters in the key frames
                ulong size = 0;
                var x = ffmpeg.av_packet_get_side_data(key, AVPacketSideDataType.AV_PKT_DATA_NEW_EXTRADATA, &size);
                var n = x != null ? (int)size : key->size;
                var from = x != null ? x : key->data;
                var d = (Byte*)ffmpeg.av_mallocz((ulong)(n + ffmpeg.AV_INPUT_BUFFER_PADDING_SIZE));
                Buffer.MemoryCopy(from, d, n, n);
                e->extradata = d;
                e->extradata_size = n;
            }
            Track.Encoder = e;
            Track.TimeBase = e->time_base;
            Writer.SetInit(Track);
            HaveInit = true;
        }

        public void Dispose()
        {
            fixed (AVCodecContext** e = &Encoder)
                ffmpeg.avcodec_free_context(e);
            fixed (AVFrame** f = &Mapped)
                ffmpeg.av_frame_free(f);
            fixed (AVFrame** f = &Current)
                ffmpeg.av_frame_free(f);
            fixed (AVBufferRef** f = &QsvFrames)
                ffmpeg.av_buffer_unref(f);
            fixed (AVPacket** p = &Packet)
                ffmpeg.av_packet_free(p);
        }
    }
}
