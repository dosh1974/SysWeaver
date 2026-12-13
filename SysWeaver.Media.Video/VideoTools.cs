using FFmpeg.AutoGen.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SysWeaver.Media
{
    /// <summary>
    /// The video codecs of <see cref="VideoTools"/>, each in its most common container for browsers
    /// </summary>
    public enum VideoCodecs
    {
        /// <summary>
        /// AV1 (SVT-AV1) in mp4 (.mp4, video/mp4; codecs="av01..."): Safari plays AV1 in mp4 only
        /// </summary>
        Av1,
        /// <summary>
        /// HEVC (x265) in mp4, tagged hvc1 (.mp4, video/mp4; codecs="hvc1..."): Safari needs the hvc1 tag
        /// </summary>
        Hevc,
        /// <summary>
        /// VP9 (libvpx) in webm (.webm, video/webm; codecs="vp09...")
        /// </summary>
        Vp9,
        /// <summary>
        /// H.264 (x264, high profile) in mp4 (.mp4, video/mp4; codecs="avc1...")
        /// </summary>
        H264,
    }

    /// <summary>
    /// How hard the encoder works (slower is smaller at the same quality)
    /// </summary>
    public enum VideoEfforts
    {
        /// <summary>
        /// Fast presets, one pass (previews)
        /// </summary>
        Fast,
        /// <summary>
        /// Normal presets: x264 slow, x265 medium, SVT-AV1 6, VP9 2-pass cpu-used 2
        /// </summary>
        Normal,
        /// <summary>
        /// The slowest useful presets: x264 veryslow, x265 veryslow, SVT-AV1 2, VP9 2-pass cpu-used 0
        /// </summary>
        Max,
    }

    /// <summary>
    /// Frames to encode: 4:2:0 planes of 10 bit codes (0 - 1023), bt709 limited range (luma 64 - 940, chroma 64 - 960)
    /// </summary>
    public interface IVideoFrames
    {
        /// <summary>
        /// The width in pixels (even)
        /// </summary>
        int Width { get; }

        /// <summary>
        /// The height in pixels (even)
        /// </summary>
        int Height { get; }

        /// <summary>
        /// The number of frames
        /// </summary>
        int Count { get; }

        /// <summary>
        /// Get a frame (called in order, twice for a 2-pass encoding)
        /// </summary>
        /// <param name="index">The frame</param>
        /// <param name="yuv">Fill: the luma plane (Width x Height), then the two chroma planes (Width / 2 x Height / 2 each)</param>
        void Get(int index, Span<ushort> yuv);
    }

    /// <summary>
    /// The result of an encoding
    /// </summary>
    public sealed class VideoEncoded
    {
        /// <summary>
        /// The size of the file in bytes
        /// </summary>
        public long Bytes;

        /// <summary>
        /// The RFC 6381 codecs string (for canPlayType / MediaCapabilities), ex: "av01.0.08M.10"
        /// </summary>
        public String Codecs;

        /// <summary>
        /// The mime type of the file, ex: "video/mp4"
        /// </summary>
        public String Mime;

        /// <summary>
        /// The bits per sample encoded (8 or 10)
        /// </summary>
        public int Bits;
    }

    /// <summary>
    /// Video encoding and decoding with FFmpeg's libraries (raw 4:2:0 frames in, files out; no audio)
    /// </summary>
    public static unsafe class VideoTools
    {
        /// <summary>
        /// The file extension of a codec, with the '.'
        /// </summary>
        public static String Extension(VideoCodecs codec) => codec == VideoCodecs.Vp9 ? ".webm" : ".mp4";

        /// <summary>
        /// The mime type of a codec's files
        /// </summary>
        public static String Mime(VideoCodecs codec) => codec == VideoCodecs.Vp9 ? "video/webm" : "video/mp4";

        /// <summary>
        /// True if a codec is encoded with 10 bits when asked: AV1 only (its main profile has 10 bits, every hardware decoder has them).
        /// HEVC main 10 was measured no smaller than main (8 bit) at the same PSNR (-0.5% to +3.7%, 8 bit sources) and some low end decoders lack it;
        /// VP9 profile 2 and H.264 high 10 are rare in hardware
        /// </summary>
        public static bool Supports10Bit(VideoCodecs codec) => codec == VideoCodecs.Av1;

        /// <summary>
        /// The crf range of a codec's encoder (lower is better)
        /// </summary>
        public static (int Min, int Max) CrfRange(VideoCodecs codec) => codec switch
        {
            VideoCodecs.Av1 => (1, 63),
            VideoCodecs.Vp9 => (0, 63),
            _ => (0, 51),
        };

        /// <summary>
        /// The finest crf step of a codec's encoder: x264 and x265 take fractional crf (0.25 is about 1 - 2% of the size), SVT-AV1 and libvpx whole numbers
        /// </summary>
        public static double CrfStep(VideoCodecs codec) => (codec == VideoCodecs.H264) || (codec == VideoCodecs.Hevc) ? 0.25 : 1;

        /// <summary>
        /// A crf as the encoder takes it: rounded to <see cref="CrfStep"/>, invariant culture
        /// </summary>
        public static String CrfText(VideoCodecs codec, double crf)
        {
            var step = CrfStep(codec);
            return (Math.Round(crf / step) * step).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }

        static void SetLog()
        {
            _ = Ffmpeg.HwEncoders;
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);
        }

        /// <summary>
        /// Encode frames to a file
        /// </summary>
        /// <param name="frames">The frames</param>
        /// <param name="fps">Frames a second</param>
        /// <param name="codec">The codec (and container)</param>
        /// <param name="crf">The constant quality (the encoder's crf, lower is better: <see cref="CrfRange"/>), rounded to <see cref="CrfStep"/></param>
        /// <param name="effort">How hard the encoder works</param>
        /// <param name="bits">8 or 10 (10 only where <see cref="Supports10Bit"/>, else 8)</param>
        /// <param name="file">The file to write (its extension should be <see cref="Extension"/>)</param>
        /// <param name="keyInterval">Frames between key frames (0: the encoder's default)</param>
        /// <param name="threads">Encoder threads (0: the encoder's default)</param>
        /// <returns>The size, codecs string and mime type</returns>
        public static VideoEncoded Encode(IVideoFrames frames, int fps, VideoCodecs codec, double crf, VideoEfforts effort, int bits, String file, int keyInterval = 0, int threads = 0)
        {
            if (((frames.Width | frames.Height) & 1) != 0)
                throw new ArgumentException("The width and height must be even", nameof(frames));
            if (frames.Count <= 0)
                throw new ArgumentException("No frames", nameof(frames));
            bits = (bits >= 10) && Supports10Bit(codec) ? 10 : 8;
            SetLog();
            //  Two passes: libvpx (its alternate reference frames need the first pass statistics); the crf encoders gain nothing from them
            bool twoPass = (codec == VideoCodecs.Vp9) && (effort != VideoEfforts.Fast);
            String stats = null;
            String codecs = null;
            if (twoPass)
                EncodePass(frames, fps, codec, crf, effort, bits, file, keyInterval, threads, 1, null, out stats, out _);
            EncodePass(frames, fps, codec, crf, effort, bits, file, keyInterval, threads, twoPass ? 2 : 0, stats, out _, out codecs);
            return new VideoEncoded
            {
                Bytes = new FileInfo(file).Length,
                Codecs = codecs,
                Mime = Mime(codec),
                Bits = bits,
            };
        }

        static (String Encoder, String Muxer, List<(String, String)> Options) Settings(VideoCodecs codec, double crf, VideoEfforts effort, int threads, int width, int height, int fps)
        {
            var o = new List<(String, String)> { ("crf", CrfText(codec, crf)) };
            switch (codec)
            {
                case VideoCodecs.Av1:
                    o.Add(("preset", effort switch { VideoEfforts.Fast => "10", VideoEfforts.Normal => "6", _ => "2" }));
                    o.Add(("svtav1-params", threads > 0 ? "lp=" + threads : "lp=0"));
                    return ("libsvtav1", "mp4", o);
                case VideoCodecs.Hevc:
                    o.Add(("preset", effort switch { VideoEfforts.Fast => "fast", VideoEfforts.Normal => "medium", _ => "veryslow" }));
                    o.Add(("x265-params", threads > 0 ? "log-level=error:pools=" + threads : "log-level=error"));
                    return ("libx265", "mp4", o);
                case VideoCodecs.Vp9:
                    //  Constant quality (b 0), good quality deadline, row multithreading, the alternate reference frames and their look ahead
                    o.Add(("b", "0"));
                    o.Add(("deadline", "good"));
                    o.Add(("cpu-used", effort switch { VideoEfforts.Fast => "5", VideoEfforts.Normal => "2", _ => "0" }));
                    o.Add(("row-mt", "1"));
                    o.Add(("auto-alt-ref", "1"));
                    o.Add(("lag-in-frames", "25"));
                    if (threads > 0)
                        o.Add(("threads", threads.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    return ("libvpx-vp9", "webm", o);
                default:
                    o.Add(("preset", effort switch { VideoEfforts.Fast => "veryfast", VideoEfforts.Normal => "slow", _ => "veryslow" }));
                    o.Add(("profile", "high"));
                    //  The smallest level of the size and rate: x264 limits its reference frames to fit (veryslow's 16 need level 5.1, which
                    //  low end phones don't decode: many stop at 4.1)
                    o.Add(("level", H264Level(width, height, fps)));
                    if (threads > 0)
                        o.Add(("threads", threads.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    return ("libx264", "mp4", o);
            }
        }

        static void EncodePass(IVideoFrames frames, int fps, VideoCodecs codec, double crf, VideoEfforts effort, int bits, String file, int keyInterval, int threads, int pass, String statsIn, out String statsOut, out String codecs)
        {
            var (encoderName, muxer, options) = Settings(codec, crf, effort, threads, frames.Width, frames.Height, fps);
            var encoder = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (encoder == null)
                throw new NotSupportedException("FFmpeg has no " + encoderName + " encoder");
            int w = frames.Width, h = frames.Height;
            bool first = pass == 1;
            //  The first pass writes no file of use
            var target = first ? file + ".pass1" + Extension(codec) : file;
            AVFormatContext* format = null;
            AVCodecContext* context = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            var stats = new StringBuilder();
            codecs = null;
            try
            {
                ffmpeg.avformat_alloc_output_context2(&format, null, muxer, target).ThrowExceptionIfError();
                var stream = ffmpeg.avformat_new_stream(format, null);
                if (stream == null)
                    throw new OutOfMemoryException("Failed to add a stream");
                context = ffmpeg.avcodec_alloc_context3(encoder);
                if (context == null)
                    throw new OutOfMemoryException("Failed to allocate a codec context");
                context->width = w;
                context->height = h;
                context->time_base = new AVRational { num = 1, den = fps };
                context->framerate = new AVRational { num = fps, den = 1 };
                context->sample_aspect_ratio = new AVRational { num = 1, den = 1 };
                context->pix_fmt = bits == 10 ? AVPixelFormat.AV_PIX_FMT_YUV420P10LE : AVPixelFormat.AV_PIX_FMT_YUV420P;
                //  Tagged, so browsers convert with the same matrix the frames were made with
                context->color_range = AVColorRange.AVCOL_RANGE_MPEG;
                context->colorspace = AVColorSpace.AVCOL_SPC_BT709;
                context->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
                context->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
                if (keyInterval > 0)
                    context->gop_size = keyInterval;
                if ((format->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                    context->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                if (pass == 1)
                    context->flags |= ffmpeg.AV_CODEC_FLAG_PASS1;
                else if (pass == 2)
                {
                    context->flags |= ffmpeg.AV_CODEC_FLAG_PASS2;
                    context->stats_in = (byte*)ffmpeg.av_strdup(statsIn ?? "");
                }
                AVDictionary* dict = null;
                foreach (var (k, v) in options)
                    ffmpeg.av_dict_set(&dict, k, v, 0);
                var opened = ffmpeg.avcodec_open2(context, encoder, &dict);
                ffmpeg.av_dict_free(&dict);
                opened.ThrowExceptionIfError();
                ffmpeg.avcodec_parameters_from_context(stream->codecpar, context).ThrowExceptionIfError();
                if (codec == VideoCodecs.Hevc)
                    stream->codecpar->codec_tag = 'h' | ('v' << 8) | ('c' << 16) | ((uint)'1' << 24);
                stream->time_base = context->time_base;
                ffmpeg.avio_open(&format->pb, target, ffmpeg.AVIO_FLAG_WRITE).ThrowExceptionIfError();
                AVDictionary* mux = null;
                if (muxer == "mp4")
                    //  The index first: playback starts before the whole file is downloaded
                    ffmpeg.av_dict_set(&mux, "movflags", "+faststart", 0);
                var header = ffmpeg.avformat_write_header(format, &mux);
                ffmpeg.av_dict_free(&mux);
                header.ThrowExceptionIfError();
                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                if ((packet == null) || (frame == null))
                    throw new OutOfMemoryException("Failed to allocate a packet or frame");
                var yuv = new ushort[w * h * 3 / 2];
                for (int i = 0; i < frames.Count; ++i)
                {
                    frames.Get(i, yuv);
                    frame->format = (int)context->pix_fmt;
                    frame->width = w;
                    frame->height = h;
                    ffmpeg.av_frame_get_buffer(frame, 0).ThrowExceptionIfError();
                    int offset = 0;
                    for (uint p = 0; p < 3; ++p)
                    {
                        int pw = p == 0 ? w : w / 2, ph = p == 0 ? h : h / 2;
                        for (int y = 0; y < ph; ++y, offset += pw)
                        {
                            var row = frame->data[p] + y * frame->linesize[p];
                            if (bits == 10)
                            {
                                var r16 = (ushort*)row;
                                for (int x = 0; x < pw; ++x)
                                    r16[x] = yuv[offset + x];
                            }
                            else
                                for (int x = 0; x < pw; ++x)
                                    row[x] = (byte)Math.Min(255, (yuv[offset + x] + 2) >> 2);
                        }
                    }
                    frame->pts = i;
                    frame->color_range = context->color_range;
                    frame->colorspace = context->colorspace;
                    frame->color_primaries = context->color_primaries;
                    frame->color_trc = context->color_trc;
                    ffmpeg.avcodec_send_frame(context, frame).ThrowExceptionIfError();
                    ffmpeg.av_frame_unref(frame);
                    Drain(context, packet, format, stream, first ? stats : null);
                }
                ffmpeg.avcodec_send_frame(context, null).ThrowExceptionIfError();
                Drain(context, packet, format, stream, first ? stats : null);
                if (first && (context->stats_out != null))
                    stats.Append(new String((sbyte*)context->stats_out));
                ffmpeg.av_write_trailer(format).ThrowExceptionIfError();
                codecs = CodecsString(codec, context, stream->codecpar, bits, fps);
            }
            finally
            {
                if (frame != null)
                    ffmpeg.av_frame_free(&frame);
                if (packet != null)
                    ffmpeg.av_packet_free(&packet);
                if (context != null)
                    ffmpeg.avcodec_free_context(&context);
                if (format != null)
                {
                    if (format->pb != null)
                        ffmpeg.avio_closep(&format->pb);
                    ffmpeg.avformat_free_context(format);
                }
                if (first)
                    PathExt.TryDeleteFile(target);
            }
            statsOut = stats.ToString();
        }

        static void Drain(AVCodecContext* context, AVPacket* packet, AVFormatContext* format, AVStream* stream, StringBuilder stats)
        //  The first pass statistics: libvpx keeps all of them in stats_out (read once at the end)
        {
            for (; ; )
            {
                var e = ffmpeg.avcodec_receive_packet(context, packet);
                if ((e == ffmpeg.AVERROR(ffmpeg.EAGAIN)) || (e == ffmpeg.AVERROR_EOF))
                    return;
                e.ThrowExceptionIfError();
                ffmpeg.av_packet_rescale_ts(packet, context->time_base, stream->time_base);
                packet->stream_index = stream->index;
                ffmpeg.av_interleaved_write_frame(format, packet).ThrowExceptionIfError();
            }
        }

        /// <summary>
        /// The smallest H.264 level (Annex A: frame size and macroblocks a second) of a frame size and rate, as x264 takes it ("4.0")
        /// </summary>
        static String H264Level(int width, int height, int fps)
        {
            long mbs = (long)((width + 15) / 16) * ((height + 15) / 16), rate = mbs * Math.Max(1, fps);
            (String Level, long Frame, long Rate)[] levels =
            [
                ("1.0", 99, 1485), ("1.1", 396, 3000), ("1.2", 396, 6000), ("1.3", 396, 11880), ("2.0", 396, 11880), ("2.1", 792, 19800),
                ("2.2", 1620, 20250), ("3.0", 1620, 40500), ("3.1", 3600, 108000), ("3.2", 5120, 216000), ("4.0", 8192, 245760),
                ("4.2", 8704, 522240), ("5.0", 22080, 589824), ("5.1", 36864, 983040), ("5.2", 36864, 2073600),
            ];
            foreach (var l in levels)
                if ((mbs <= l.Frame) && (rate <= l.Rate))
                    return l.Level;
            return "5.2";
        }

        /// <summary>
        /// The level of a frame size and rate (AV1, HEVC and H.264 tables; picture size and luma samples a second)
        /// </summary>
        static int LevelIndex(long[] maxPicture, long[] maxRate, int w, int h, int fps)
        {
            long pic = (long)w * h, rate = pic * fps;
            for (int i = 0; i < maxPicture.Length; ++i)
                if ((pic <= maxPicture[i]) && (rate <= maxRate[i]))
                    return i;
            return maxPicture.Length - 1;
        }

        static String CodecsString(VideoCodecs codec, AVCodecContext* context, AVCodecParameters* par, int bits, int fps)
        {
            int w = context->width, h = context->height;
            switch (codec)
            {
                case VideoCodecs.Av1:
                {
                    //  av01.<profile>.<level><tier>.<bitdepth>: main profile, levels 2.0 - 6.3 (seq_level_idx)
                    long[] pics = [147456, 278784, 665856, 1065024, 2359296, 2359296, 8912896, 8912896, 8912896, 35651584, 35651584, 35651584];
                    long[] rates = [4423680, 8363520, 19975680, 31950720, 66846720, 133693440, 267386880, 534773760, 1069547520, 1069547520, 2139095040, 4278190080];
                    int[] idx = [0, 1, 4, 5, 8, 9, 12, 13, 14, 16, 17, 18];
                    var level = idx[LevelIndex(pics, rates, w, h, fps)];
                    return String.Concat("av01.0.", level.ToString("00"), "M.", bits.ToString("00"));
                }
                case VideoCodecs.Hevc:
                {
                    //  hvc1.<profile>.<compat>.L<level*30>.B0: main (1, compatibility 6) or main 10 (2, compatibility 4)
                    long[] pics = [36864, 122880, 245760, 552960, 983040, 2228224, 2228224, 8912896, 8912896, 8912896, 35651584, 35651584, 35651584];
                    long[] rates = [552960, 3686400, 7372800, 16588800, 33177600, 66846720, 133693440, 267386880, 534773760, 1069547520, 1069547520, 2139095040, 4278190080];
                    int[] levels = [30, 60, 63, 90, 93, 120, 123, 150, 153, 156, 180, 183, 186];
                    var level = levels[LevelIndex(pics, rates, w, h, fps)];
                    return bits == 10 ? String.Concat("hvc1.2.4.L", level, ".B0") : String.Concat("hvc1.1.6.L", level, ".B0");
                }
                case VideoCodecs.Vp9:
                {
                    //  vp09.<profile>.<level>.<bitdepth>
                    long[] pics = [36864, 73728, 122880, 245760, 552960, 983040, 2228224, 2228224, 8912896, 8912896, 8912896, 35651584, 35651584, 35651584];
                    long[] rates = [829440, 2764800, 4608000, 9216000, 20736000, 36864000, 83558400, 160432128, 311951360, 588251136, 1176502272, 1176502272, 2353004544, 4706009088];
                    int[] levels = [10, 11, 20, 21, 30, 31, 40, 41, 50, 51, 52, 60, 61, 62];
                    var level = levels[LevelIndex(pics, rates, w, h, fps)];
                    return String.Concat("vp09.00.", level, ".08");
                }
                default:
                {
                    //  avc1.<profile><constraints><level>: high profile (0x64), the level the encoder was given (libx264 doesn't report it back)
                    var level = context->level > 0 ? context->level : (int)Math.Round(double.Parse(H264Level(w, h, fps), System.Globalization.CultureInfo.InvariantCulture) * 10);
                    return String.Concat("avc1.6400", level.ToString("x2"));
                }
            }
        }

        /// <summary>
        /// Decode a video file to 4:2:0 frames of 10 bit codes (as <see cref="IVideoFrames"/>; 8 bit files are scaled by 4)
        /// </summary>
        /// <param name="file">The file</param>
        /// <param name="frame">Called with every frame: its index, width, height and the planes (luma, then the two chroma planes)</param>
        /// <returns>The number of frames</returns>
        public static int Decode(String file, Action<int, int, int, ReadOnlyMemory<ushort>> frame)
        {
            SetLog();
            AVFormatContext* format = null;
            AVCodecContext* context = null;
            AVPacket* packet = null;
            AVFrame* decoded = null;
            AVFrame* converted = null;
            SwsContext* sws = null;
            int count = 0;
            ushort[] planes = null;
            try
            {
                ffmpeg.avformat_open_input(&format, file, null, null).ThrowExceptionIfError();
                ffmpeg.avformat_find_stream_info(format, null).ThrowExceptionIfError();
                AVCodec* decoder = null;
                var index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &decoder, 0).ThrowExceptionIfError();
                context = ffmpeg.avcodec_alloc_context3(decoder);
                ffmpeg.avcodec_parameters_to_context(context, format->streams[index]->codecpar).ThrowExceptionIfError();
                context->thread_count = 0;
                ffmpeg.avcodec_open2(context, decoder, null).ThrowExceptionIfError();
                packet = ffmpeg.av_packet_alloc();
                decoded = ffmpeg.av_frame_alloc();
                converted = ffmpeg.av_frame_alloc();
                void Receive()
                {
                    while (ffmpeg.avcodec_receive_frame(context, decoded) >= 0)
                    {
                        int w = decoded->width, h = decoded->height;
                        AVFrame* src = decoded;
                        if ((AVPixelFormat)decoded->format != AVPixelFormat.AV_PIX_FMT_YUV420P10LE)
                        {
                            sws = ffmpeg.sws_getCachedContext(sws, w, h, (AVPixelFormat)decoded->format, w, h, AVPixelFormat.AV_PIX_FMT_YUV420P10LE, 0, null, null, null);
                            ffmpeg.av_frame_unref(converted);
                            converted->format = (int)AVPixelFormat.AV_PIX_FMT_YUV420P10LE;
                            converted->width = w;
                            converted->height = h;
                            ffmpeg.av_frame_get_buffer(converted, 0).ThrowExceptionIfError();
                            ffmpeg.sws_scale(sws, decoded->data, decoded->linesize, 0, h, converted->data, converted->linesize);
                            src = converted;
                        }
                        var size = w * h * 3 / 2;
                        if ((planes == null) || (planes.Length != size))
                            planes = new ushort[size];
                        int offset = 0;
                        for (uint p = 0; p < 3; ++p)
                        {
                            int pw = p == 0 ? w : w / 2, ph = p == 0 ? h : h / 2;
                            for (int y = 0; y < ph; ++y, offset += pw)
                                new ReadOnlySpan<ushort>(src->data[p] + y * src->linesize[p], pw).CopyTo(planes.AsSpan(offset, pw));
                        }
                        frame(count++, w, h, planes);
                        ffmpeg.av_frame_unref(decoded);
                    }
                }
                while (ffmpeg.av_read_frame(format, packet) >= 0)
                {
                    if (packet->stream_index == index)
                    {
                        ffmpeg.avcodec_send_packet(context, packet).ThrowExceptionIfError();
                        Receive();
                    }
                    ffmpeg.av_packet_unref(packet);
                }
                ffmpeg.avcodec_send_packet(context, null);
                Receive();
            }
            finally
            {
                if (sws != null)
                    ffmpeg.sws_freeContext(sws);
                //  (copies: the locals are used by Receive)
                var freeConverted = converted;
                if (freeConverted != null)
                    ffmpeg.av_frame_free(&freeConverted);
                var freeDecoded = decoded;
                if (freeDecoded != null)
                    ffmpeg.av_frame_free(&freeDecoded);
                if (packet != null)
                    ffmpeg.av_packet_free(&packet);
                var freeContext = context;
                if (freeContext != null)
                    ffmpeg.avcodec_free_context(&freeContext);
                if (format != null)
                    ffmpeg.avformat_close_input(&format);
            }
            return count;
        }
    }
}
