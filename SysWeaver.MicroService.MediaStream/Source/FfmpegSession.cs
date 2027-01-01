using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen.Abstractions;
using SysWeaver.Media;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// A connection to a source: reads it using ffmpeg and pushes every frame to a stream as soon as it's received.
    /// Video and audio that browsers can play are sent as is, else encoded to H.264 / AAC.
    /// Not thread safe, used by a single thread.
    /// </summary>
    sealed unsafe class FfmpegSession : IDisposable
    {
        public FfmpegSession(MediaStreamFfmpegParams p, MediaStreamInput from, MediaStream target, Mp4Writer.TimeLine time, CancellationToken cancel)
        {
            RuntimeHelpers.RunClassConstructor(typeof(Ffmpeg).TypeHandle);
            P = p;
            From = from;
            Time = time;
            Writer = new Mp4Writer(target, time);
            Cancel = cancel;
            TimeoutMs = Math.Max(1, p.TimeoutSeconds) * 1000;
            Interrupt = _ => (Cancel.IsCancellationRequested || (MediaStream.Now > Deadline)) ? 1 : 0;
        }

        readonly MediaStreamFfmpegParams P;
        MediaStreamInput From;
        readonly Mp4Writer.TimeLine Time;
        readonly Mp4Writer Writer;

        readonly CancellationToken Cancel;
        readonly double TimeoutMs;
        //  Kept in a field: called by native code as long as the input is open
        readonly AVIOInterruptCB_callback Interrupt;
        double Deadline = double.MaxValue;

        //  Cameras can have a long time between the key frames, but most send one at once
        const double KeyTimeoutMs = 60000;
        double KeyDeadline = double.MaxValue;

        AVFormatContext* Input;
        AVPacket* Packet;
        Track Video;
        Track Audio;
        bool IsFile;

        /// <summary>
        /// A description, ex: "h264 1920x1080, pcm_alaw > aac"
        /// </summary>
        public String Info { get; private set; }

        #region Helpers

        static readonly int EAgain = ffmpeg.AVERROR(ffmpeg.EAGAIN);

        int Check(int e, String what)
        {
            if (e >= 0)
                return e;
            Cancel.ThrowIfCancellationRequested();
            if (MediaStream.Now > Deadline)
                throw new MediaStreamSourceException(what + ": no answer in " + (int)(TimeoutMs / 1000) + " s");
            //  (the texts of ffmpeg are generic, they never contain the address)
            throw new MediaStreamSourceException(what + ": " + Mp4Writer.ErrorText(e));
        }

        void StartTimeout() => Deadline = MediaStream.Now + TimeoutMs;

        #endregion//Helpers

        /// <summary>
        /// A video or audio track
        /// </summary>
        sealed class Track
        {
            public bool IsVideo;
            public int Index;
            public AVRational TimeBase;
            public Mp4Writer.Track Out;
            //  Convert start codes to sizes (mp4 needs it)
            public bool AnnexB;
            //  Encode
            public AVCodecContext* Decoder;
            public AVCodecContext* Encoder;
            public AVFrame* Frame;
            public AVFrame* OutFrame;
            public AVPacket* OutPacket;
            public SwsContext* Sws;
            public AVPixelFormat SwsFormat;
            public int SwsW;
            public int SwsH;
            public SwrContext* Swr;
            public int SwrRate;
            public int SwrFormat;
            public int SwrChannels;
            public AVAudioFifo* Fifo;
            //  The time (seconds) of the first sample in the fifo
            public double FifoTime;
            public double LastVideoTime = double.MinValue;
            //  Time stamps, in the time scale of the source packets (seconds)
            public double LastDts = double.NaN;
            public double FrameTime;
            //  A key frame is needed: the time line was broken
            public bool ForceKey;
            //  Every frame can be decoded by itself (not all inputs say so)
            public bool IntraOnly;

            public bool IsEncoded => Encoder != null;

            public void Free()
            {
                fixed (AVCodecContext** c = &Decoder)
                    ffmpeg.avcodec_free_context(c);
                fixed (AVCodecContext** c = &Encoder)
                    ffmpeg.avcodec_free_context(c);
                fixed (AVFrame** f = &Frame)
                    ffmpeg.av_frame_free(f);
                fixed (AVFrame** f = &OutFrame)
                    ffmpeg.av_frame_free(f);
                fixed (AVPacket** f = &OutPacket)
                    ffmpeg.av_packet_free(f);
                if (Sws != null)
                    ffmpeg.sws_freeContext(Sws);
                Sws = null;
                fixed (SwrContext** f = &Swr)
                    ffmpeg.swr_free(f);
                if (Fifo != null)
                    ffmpeg.av_audio_fifo_free(Fifo);
                Fifo = null;
            }
        }

        #region Open

        /// <summary>
        /// Connect and prepare the tracks, the stream gets the description of the media (SetInit)
        /// </summary>
        public void Open()
        {
            while (!OpenInput())
                From = From.Fallback;
            OpenTracks();
        }

        /// <summary>
        /// Connect
        /// </summary>
        /// <returns>False if it failed and there is a fallback to try</returns>
        bool OpenInput()
        {
            var url = From.Url.Trim();
            var format = From.Format?.Trim();
            var haveFormat = !String.IsNullOrEmpty(format);
            IsFile = !haveFormat && (File.Exists(url) || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase));
            AVInputFormat* inputFormat = null;
            if (haveFormat)
            {
                ffmpeg.avdevice_register_all();
                inputFormat = ffmpeg.av_find_input_format(format);
                if (inputFormat == null)
                    throw new MediaStreamSourceException("Unknown input format " + format.ToQuoted());
            }
            var input = ffmpeg.avformat_alloc_context();
            if (input == null)
                throw new OutOfMemoryException();
            input->interrupt_callback.callback = Interrupt;
            AVDictionary* options = null;
            static void Set(AVDictionary** to, String key, String value) => ffmpeg.av_dict_set(to, key, value, 0);
            if (IsFile)
                //  mp4: the audio and video in time order, not in the order of the file
                Set(&options, "interleaved_read", "0");
            else
            {
                //  Start fast. Not with AVFMT_FLAG_NOBUFFER: it drops what is read during the analysis, with that the first key frame
                //  (and cameras can have 10 seconds or more to the next)
                Set(&options, "fpsprobesize", "1");
                //  (ends as soon as everything is known, some cameras only describe the video with the next key frame)
                Set(&options, "analyzeduration", "3000000");
                Set(&options, "probesize", "1000000");
                if (url.StartsWith("rtsp", StringComparison.OrdinalIgnoreCase))
                {
                    Set(&options, "rtsp_transport", "tcp");
                    Set(&options, "max_delay", "0");
                }
            }
            if (From.Options != null)
                foreach (var x in From.Options)
                    Set(&options, x.Key, x.Value);
            StartTimeout();
            //  (frees the context when it fails)
            var e = ffmpeg.avformat_open_input(&input, url, inputFormat, &options);
            ffmpeg.av_dict_free(&options);
            Input = input;
            if ((e < 0) && (From.Fallback != null) && !Cancel.IsCancellationRequested)
                return false;
            Check(e, "Can't connect");
            return true;
        }

        void OpenTracks()
        {
            var input = Input;
            StartTimeout();
            Check(ffmpeg.avformat_find_stream_info(input, null), "Can't read the media information");
            Packet = ffmpeg.av_packet_alloc();
            AVCodec* codec = null;
            var vi = ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (vi < 0)
                throw new MediaStreamSourceException("The source has no video");
            var ai = P.Audio == MediaStreamCodecModes.None ? -1 : ffmpeg.av_find_best_stream(input, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, vi, null, 0);
            for (uint i = 0; i < input->nb_streams; ++i)
                if ((i != vi) && (i != ai))
                    input->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
            Video = OpenVideo(input->streams[vi], out var vInfo);
            String aInfo = null;
            if (ai >= 0)
                Audio = OpenAudio(input->streams[ai], out aInfo);
            Info = aInfo == null ? vInfo : String.Concat(vInfo, ", ", aInfo);
            CreateInit();
        }

        static bool CanCopyVideo(AVCodecParameters* c)
        {
            switch (c->codec_id)
            {
                case AVCodecID.AV_CODEC_ID_H264:
                    //  Browsers only decode 8 bit 4:2:0
                    switch ((AVPixelFormat)c->format)
                    {
                        case AVPixelFormat.AV_PIX_FMT_NONE:
                        case AVPixelFormat.AV_PIX_FMT_YUV420P:
                        case AVPixelFormat.AV_PIX_FMT_YUVJ420P:
                            return true;
                    }
                    return false;
                case AVCodecID.AV_CODEC_ID_HEVC:
                case AVCodecID.AV_CODEC_ID_AV1:
                case AVCodecID.AV_CODEC_ID_VP9:
                    return true;
            }
            return false;
        }

        Track OpenVideo(AVStream* s, out String info)
        {
            var c = s->codecpar;
            var name = ffmpeg.avcodec_get_name(c->codec_id);
            if ((c->width <= 0) || (c->height <= 0))
                throw new MediaStreamSourceException("The size of the video is unknown");
            var rate = s->avg_frame_rate.num > 0 && s->avg_frame_rate.den > 0 ? s->avg_frame_rate : s->r_frame_rate;
            var fps = rate.den > 0 ? (double)rate.num / rate.den : 0;
            if (!(fps >= 1) || (fps > 240))
                fps = 25;
            var t = new Track { IsVideo = true, Index = s->index, TimeBase = s->time_base, FrameTime = 1.0 / fps, Out = new Mp4Writer.Track { IsVideo = true, Id = 1 } };
            var copy = CanCopyVideo(c);
            var mode = P.Video;
            if ((mode == MediaStreamCodecModes.Copy) && !copy)
                throw new MediaStreamSourceException("Browsers can't play " + name + " video and encoding is disabled");
            info = String.Concat(name, " ", c->width, "x", c->height);
            if (copy && (mode != MediaStreamCodecModes.Encode))
            {
                if ((c->extradata_size <= 0) && (c->codec_id != AVCodecID.AV_CODEC_ID_VP9))
                    throw new MediaStreamSourceException("The source didn't send the video parameters");
                t.AnnexB = (c->codec_id == AVCodecID.AV_CODEC_ID_H264 || c->codec_id == AVCodecID.AV_CODEC_ID_HEVC) && Mp4Fragments.IsAnnexB(new ReadOnlySpan<Byte>(c->extradata, c->extradata_size));
                return t;
            }
            Video = t;     //  (freed if something below fails)
            t.IntraOnly = (c->codec_id == AVCodecID.AV_CODEC_ID_WRAPPED_AVFRAME) || (c->codec_id == AVCodecID.AV_CODEC_ID_RAWVIDEO) || (c->codec_id == AVCodecID.AV_CODEC_ID_MJPEG);
            OpenDecoder(t, s);
            var codec = ffmpeg.avcodec_find_encoder_by_name("libx264");
            if (codec == null)
                codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_H264);
            if (codec == null)
                throw new MediaStreamSourceException("No H.264 encoder found");
            var e = ffmpeg.avcodec_alloc_context3(codec);
            t.Encoder = e;
            e->width = c->width & ~1;
            e->height = c->height & ~1;
            e->pix_fmt = AVPixelFormat.AV_PIX_FMT_YUV420P;
            e->time_base = new AVRational { num = 1, den = 90000 };
            e->framerate = rate.den > 0 ? rate : new AVRational { num = 25, den = 1 };
            e->gop_size = Math.Max(1, (int)Math.Round(fps * Math.Max(0.1, P.EncodeKeySeconds)));
            e->max_b_frames = 0;
            e->rc_max_rate = Math.Max(100, P.EncodeMaxKbps) * 1000L;
            e->rc_buffer_size = (int)Math.Min(int.MaxValue, e->rc_max_rate);
            e->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            AVDictionary* o = null;
            ffmpeg.av_dict_set(&o, "preset", "veryfast", 0);
            ffmpeg.av_dict_set(&o, "tune", "zerolatency", 0);
            ffmpeg.av_dict_set(&o, "forced-idr", "1", 0);
            ffmpeg.av_dict_set(&o, "crf", Math.Clamp(P.EncodeQuality, 0, 51).ToString(), 0);
            var r = ffmpeg.avcodec_open2(e, codec, &o);
            ffmpeg.av_dict_free(&o);
            Check(r, "Can't start the video encoder");
            t.OutFrame = ffmpeg.av_frame_alloc();
            t.OutFrame->format = (int)e->pix_fmt;
            t.OutFrame->width = e->width;
            t.OutFrame->height = e->height;
            Check(ffmpeg.av_frame_get_buffer(t.OutFrame, 0), "Can't allocate a frame");
            t.OutPacket = ffmpeg.av_packet_alloc();
            info += " > h264";
            return t;
        }

        void OpenDecoder(Track t, AVStream* s)
        {
            var dec = ffmpeg.avcodec_find_decoder(s->codecpar->codec_id);
            if (dec == null)
                throw new MediaStreamSourceException("No decoder for " + ffmpeg.avcodec_get_name(s->codecpar->codec_id));
            var d = ffmpeg.avcodec_alloc_context3(dec);
            t.Decoder = d;
            Check(ffmpeg.avcodec_parameters_to_context(d, s->codecpar), "Can't use the media parameters");
            d->pkt_timebase = s->time_base;
            if (!IsFile)
                d->flags |= ffmpeg.AV_CODEC_FLAG_LOW_DELAY;
            //  Frame threads add a frame of latency per thread
            d->thread_type = ffmpeg.FF_THREAD_SLICE;
            Check(ffmpeg.avcodec_open2(d, dec, null), "Can't start the decoder");
            t.Frame = ffmpeg.av_frame_alloc();
        }

        Track OpenAudio(AVStream* s, out String info)
        {
            info = null;
            var c = s->codecpar;
            var name = ffmpeg.avcodec_get_name(c->codec_id);
            if ((c->sample_rate <= 0) || (c->ch_layout.nb_channels <= 0))
                return null;
            var t = new Track { Index = s->index, TimeBase = s->time_base, Out = new Mp4Writer.Track { Id = 2 }, FrameTime = 1024.0 / c->sample_rate };
            //  (aac without extra data has a header in every packet that mp4 can't have)
            var copy = (c->codec_id == AVCodecID.AV_CODEC_ID_AAC) && (c->extradata_size > 0);
            if (copy && (P.Audio != MediaStreamCodecModes.Encode))
            {
                info = name;
                return t;
            }
            if (P.Audio == MediaStreamCodecModes.Copy)
                return null;
            try
            {
                OpenDecoder(t, s);
                var codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
                if (codec == null)
                    throw new MediaStreamSourceException("No AAC encoder found");
                var e = ffmpeg.avcodec_alloc_context3(codec);
                t.Encoder = e;
                var channels = Math.Min(2, c->ch_layout.nb_channels);
                e->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
                //  Cameras often have 8 kHz sound, a low rate gives long aac frames (128 ms): use at least 32 kHz (32 ms)
                e->sample_rate = c->sample_rate == 44100 ? 44100 : c->sample_rate >= 48000 ? 48000 : c->sample_rate >= 32000 ? 32000 : 48000;
                ffmpeg.av_channel_layout_default(&e->ch_layout, channels);
                e->bit_rate = channels * 64000;
                e->time_base = new AVRational { num = 1, den = e->sample_rate };
                e->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                Check(ffmpeg.avcodec_open2(e, codec, null), "Can't start the audio encoder");
                t.Fifo = ffmpeg.av_audio_fifo_alloc(e->sample_fmt, channels, 4096);
                var f = ffmpeg.av_frame_alloc();
                t.OutFrame = f;
                f->format = (int)e->sample_fmt;
                f->nb_samples = e->frame_size;
                f->sample_rate = e->sample_rate;
                ffmpeg.av_channel_layout_copy(&f->ch_layout, &e->ch_layout);
                Check(ffmpeg.av_frame_get_buffer(f, 0), "Can't allocate an audio frame");
                t.OutPacket = ffmpeg.av_packet_alloc();
                t.FrameTime = (double)e->frame_size / e->sample_rate;
                info = name + " > aac";
                return t;
            }
            catch (MediaStreamSourceException)
            {
                //  A video without sound is better than nothing
                t.Free();
                info = name + " (not usable)";
                return null;
            }
        }

        void CreateInit()
        {
            foreach (var t in new[] { Video, Audio })
            {
                if (t == null)
                    continue;
                var o = t.Out;
                if (t.IsEncoded)
                {
                    o.Encoder = t.Encoder;
                    o.TimeBase = t.Encoder->time_base;
                }
                else
                {
                    var c = Input->streams[t.Index]->codecpar;
                    o.Codec = c;
                    o.TimeBase = new AVRational { num = 1, den = t.IsVideo ? 90000 : c->sample_rate };
                }
            }
            if (Audio == null)
                Writer.SetInit(Video.Out);
            else
                Writer.SetInit(Video.Out, Audio.Out);
        }

        #endregion//Open

        #region Time

        //  Source time (seconds) + TimeOffset = the time line of the stream
        double TimeOffset = double.NaN;

        //  Real time reading: source time of the first packet and when it was read
        double PaceTime = double.NaN;
        double PaceStart;

        /// <summary>
        /// A larger step than this between two packets of a track is a new time line (a camera that changed its clock, a file that started over)
        /// </summary>
        const double MaxStep = 5;

        void NewTimeLine()
        {
            TimeOffset = double.NaN;
            PaceTime = double.NaN;
            if (Video != null)
            {
                Video.LastDts = double.NaN;
                Video.ForceKey = true;
            }
            if (Audio != null)
            {
                Audio.LastDts = double.NaN;
                if (Audio.Fifo != null)
                    ffmpeg.av_audio_fifo_reset(Audio.Fifo);
            }
        }

        /// <summary>
        /// Wait until it's time for a packet (when a file is read in real time)
        /// </summary>
        void Pace(double dts)
        {
            if (Double.IsNaN(PaceTime))
            {
                PaceTime = dts;
                PaceStart = MediaStream.Now;
                return;
            }
            var wait = PaceStart + (dts - PaceTime) * 1000 - MediaStream.Now;
            if (wait > 0.5)
            {
                if (Cancel.WaitHandle.WaitOne((int)Math.Ceiling(Math.Min(wait, MaxStep * 1000))))
                    Cancel.ThrowIfCancellationRequested();
            }
            else
            {
                //  Fell behind (a slow disc, a suspended computer): don't rush to catch up
                if (wait < -1000)
                    PaceStart -= wait;
            }
        }

        #endregion//Time

        /// <summary>
        /// Read and push until the source ends or fails
        /// </summary>
        /// <param name="onLive">Called when the first frame is available</param>
        /// <returns>True if the media ended (a file that isn't looped), false if a live source ended</returns>
        public bool Run(Action onLive)
        {
            var realTime = From.RealTime ?? IsFile;
            KeyDeadline = MediaStream.Now + KeyTimeoutMs;
            var packet = Packet;
            var input = Input;
            bool live = false;
            int errors = 0;
            long read = 0;
            for (; ; )
            {
                StartTimeout();
                var e = ffmpeg.av_read_frame(input, packet);
                if (e < 0)
                {
                    Cancel.ThrowIfCancellationRequested();
                    if (e == EAgain)
                    {
                        Cancel.WaitHandle.WaitOne(2);
                        continue;
                    }
                    if ((e == ffmpeg.AVERROR_EOF) && IsFile && (MediaStream.Now <= Deadline))
                    {
                        if (!From.Loop)
                            return true;
                        if (read <= 0)
                            throw new MediaStreamSourceException("The file has no media data");
                        read = 0;
                        //  The decoder still has some pictures
                        if ((Video.Decoder != null) && !Double.IsNaN(TimeOffset))
                            Encode(Video, null);
                        Check(ffmpeg.avformat_seek_file(input, -1, long.MinValue, 0, long.MaxValue, 0), "Can't start over");
                        foreach (var t in new[] { Video, Audio })
                            if ((t != null) && (t.Decoder != null))
                                ffmpeg.avcodec_flush_buffers(t.Decoder);
                        NewTimeLine();
                        continue;
                    }
                    if (e == ffmpeg.AVERROR_EOF)
                        return false;
                    Check(e, "The connection was lost");
                }
                try
                {
                    var t = packet->stream_index == Video.Index ? Video : ((Audio != null) && (packet->stream_index == Audio.Index)) ? Audio : null;
                    if ((t == null) || (packet->size <= 0) || ((packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0))
                        continue;
                    ++read;
                    if (HandlePacket(t, packet, realTime) && !live)
                    {
                        live = true;
                        onLive();
                    }
                    errors = 0;
                }
                catch (MediaStreamSourceException)
                {
                    //  Some damaged frames are normal (a bad network)
                    if (++errors > 50)
                        throw;
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }
        }

        //  Where audio is expected to begin or go on
        double AudioStart;

        /// <summary>
        /// Browsers wait for the audio of a stream that says that it has audio: without any for a while it's removed
        /// (ex: a camera with the microphone disabled)
        /// </summary>
        void CheckAudio(double time)
        {
            var a = Audio;
            if ((a == null) || ((time - Math.Max(AudioStart, Time.Last[1])) < 2))
                return;
            Audio = null;
            a.Free();
            Info += " (no audio received)";
            CreateInit();
        }

        bool HandlePacket(Track t, AVPacket* p, bool realTime)
        {
            var tb = (double)t.TimeBase.num / t.TimeBase.den;
            const long none = long.MinValue;
            double dts = p->dts != none ? p->dts * tb : p->pts != none ? p->pts * tb : Double.IsNaN(t.LastDts) ? 0 : t.LastDts + t.FrameTime;
            double pts = p->pts != none ? p->pts * tb : dts;
            var last = t.LastDts;
            if (!Double.IsNaN(last) && (Math.Abs(dts - last) > MaxStep))
                NewTimeLine();
            t.LastDts = dts;
            var isKey = t.IsVideo && (t.IntraOnly || ((p->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0));
            if (Double.IsNaN(TimeOffset))
            {
                //  Everything before the first key frame is useless
                if (!isKey)
                {
                    if (MediaStream.Now > KeyDeadline)
                        throw new MediaStreamSourceException("The source sends no key frames");
                    return false;
                }
                //  The first picture follows directly after the last
                TimeOffset = Time.VideoEnd - pts;
                if (Audio != null)
                    AudioStart = Time.VideoEnd;
            }
            if (realTime)
                Pace(dts);
            if (t.IsVideo)
                CheckAudio(dts + TimeOffset);
            if (t.IsEncoded)
                return Encode(t, p);
            var data = new ReadOnlySpan<Byte>(p->data, p->size);
            var duration = p->duration > 0 ? p->duration * tb : t.FrameTime;
            //  (a step that is reasonable is a better guess than a bad frame rate)
            if (t.IsVideo && (p->duration <= 0) && !Double.IsNaN(last) && (dts > last) && ((dts - last) < 1))
                duration = dts - last;
            return Send(t, data, dts + TimeOffset, pts + TimeOffset, duration, isKey, t.AnnexB || (t.IsVideo && IsAnnexBPacket(t, data)));
        }

        /// <summary>
        /// Some sources describe H.264 with an avcC but send start codes
        /// </summary>
        bool IsAnnexBPacket(Track t, ReadOnlySpan<Byte> data)
        {
            var id = Input->streams[t.Index]->codecpar->codec_id;
            if ((id != AVCodecID.AV_CODEC_ID_H264) && (id != AVCodecID.AV_CODEC_ID_HEVC))
                return false;
            //  00 00 00 01 is also a (never used) size of one byte, 00 00 01 is a size of 256 - 511 bytes: only valid as a size if it fits
            return (data.Length > 4) && (data[0] == 0) && (data[1] == 0) && (data[2] == 0) && (data[3] == 1);
        }

        bool Send(Track t, ReadOnlySpan<Byte> data, double dts, double pts, double duration, bool isKey, bool annexB)
            => Writer.Send(t.Out, data, dts, pts, duration, isKey, annexB);

        #region Encode

        bool Encode(Track t, AVPacket* p)
        {
            var r = ffmpeg.avcodec_send_packet(t.Decoder, p);
            if ((r < 0) && (r != EAgain))
                Check(r, "Can't decode");
            bool any = false;
            for (; ; )
            {
                r = ffmpeg.avcodec_receive_frame(t.Decoder, t.Frame);
                if ((r == EAgain) || (r == ffmpeg.AVERROR_EOF))
                    return any;
                Check(r, "Can't decode");
                try
                {
                    var f = t.Frame;
                    var ts = f->best_effort_timestamp;
                    if (ts == long.MinValue)
                        ts = f->pts;
                    var time = ts == long.MinValue ? t.LastDts : ts * (double)t.TimeBase.num / t.TimeBase.den;
                    any |= t.IsVideo ? EncodeVideo(t, f, time + TimeOffset) : EncodeAudio(t, f, time + TimeOffset);
                }
                finally
                {
                    ffmpeg.av_frame_unref(t.Frame);
                }
            }
        }

        bool EncodeVideo(Track t, AVFrame* f, double time)
        {
            var e = t.Encoder;
            var o = t.OutFrame;
            if ((t.Sws == null) || (t.SwsFormat != (AVPixelFormat)f->format) || (t.SwsW != f->width) || (t.SwsH != f->height))
            {
                if (t.Sws != null)
                    ffmpeg.sws_freeContext(t.Sws);
                t.SwsFormat = (AVPixelFormat)f->format;
                t.SwsW = f->width;
                t.SwsH = f->height;
                t.Sws = ffmpeg.sws_getContext(f->width, f->height, t.SwsFormat, o->width, o->height, (AVPixelFormat)o->format, (int)SwsFlags.SWS_BILINEAR, null, null, null);
                if (t.Sws == null)
                    throw new MediaStreamSourceException("Can't convert the video format");
            }
            //  The encoder may still use the previous picture
            Check(ffmpeg.av_frame_make_writable(o), "Can't allocate a frame");
            ffmpeg.sws_scale(t.Sws, f->data, f->linesize, 0, f->height, o->data, o->linesize);
            //  Times must increase
            var pts = (long)Math.Round(time * 90000);
            var last = t.LastVideoTime;
            if (pts <= last)
                pts = (long)last + 1;
            t.LastVideoTime = pts;
            o->pts = pts;
            o->pict_type = t.ForceKey ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
            t.ForceKey = false;
            Check(ffmpeg.avcodec_send_frame(e, o), "Can't encode the video");
            return ReceivePackets(t);
        }

        bool EncodeAudio(Track t, AVFrame* f, double time)
        {
            var e = t.Encoder;
            if ((t.Swr == null) || (t.SwrRate != f->sample_rate) || (t.SwrFormat != f->format) || (t.SwrChannels != f->ch_layout.nb_channels))
            {
                t.SwrRate = f->sample_rate;
                t.SwrFormat = f->format;
                t.SwrChannels = f->ch_layout.nb_channels;
                fixed (SwrContext** s = &t.Swr)
                {
                    ffmpeg.swr_free(s);
                    AVChannelLayout layout;
                    //  (some formats don't name the channels)
                    if (f->ch_layout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
                        ffmpeg.av_channel_layout_default(&layout, f->ch_layout.nb_channels);
                    else
                        layout = f->ch_layout;
                    Check(ffmpeg.swr_alloc_set_opts2(s, &e->ch_layout, e->sample_fmt, e->sample_rate, &layout, (AVSampleFormat)f->format, f->sample_rate, 0, null), "Can't convert the audio format");
                    Check(ffmpeg.swr_init(*s), "Can't convert the audio format");
                }
            }
            var fifo = t.Fifo;
            double rate = e->sample_rate;
            var have = ffmpeg.av_audio_fifo_size(fifo);
            //  Follow the time of the source (lost packets), but not its jitter
            if ((have <= 0) || (Math.Abs(t.FifoTime + have / rate - time) > 0.2))
            {
                ffmpeg.av_audio_fifo_reset(fifo);
                t.FifoTime = time;
            }
            var max = ffmpeg.swr_get_out_samples(t.Swr, f->nb_samples);
            if (max <= 0)
                return false;
            Byte** planes = stackalloc Byte*[8];
            int line;
            Check(ffmpeg.av_samples_alloc(planes, &line, e->ch_layout.nb_channels, max, e->sample_fmt, 0), "Can't allocate audio");
            try
            {
                var got = Check(ffmpeg.swr_convert(t.Swr, planes, max, f->extended_data, f->nb_samples), "Can't convert the audio");
                if (got > 0)
                    Check(ffmpeg.av_audio_fifo_write(fifo, (void**)planes, got), "Can't buffer the audio");
            }
            finally
            {
                ffmpeg.av_free(planes[0]);
            }
            bool any = false;
            var o = t.OutFrame;
            var size = e->frame_size;
            while (ffmpeg.av_audio_fifo_size(fifo) >= size)
            {
                Check(ffmpeg.av_frame_make_writable(o), "Can't allocate an audio frame");
                ffmpeg.av_audio_fifo_read(fifo, (void**)o->extended_data, size);
                o->pts = (long)Math.Round(t.FifoTime * rate);
                t.FifoTime += size / rate;
                Check(ffmpeg.avcodec_send_frame(e, o), "Can't encode the audio");
                any |= ReceivePackets(t);
            }
            return any;
        }

        bool ReceivePackets(Track t)
        {
            var e = t.Encoder;
            var p = t.OutPacket;
            bool any = false;
            var tb = (double)e->time_base.num / e->time_base.den;
            for (; ; )
            {
                var r = ffmpeg.avcodec_receive_packet(e, p);
                if ((r == EAgain) || (r == ffmpeg.AVERROR_EOF))
                    return any;
                Check(r, "Can't encode");
                try
                {
                    //  (sent with an existing time line: no offset)
                    any |= Send(t, new ReadOnlySpan<Byte>(p->data, p->size), p->dts * tb, p->pts * tb, p->duration > 0 && !t.IsVideo ? p->duration * tb : t.FrameTime,
                        t.IsVideo && ((p->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0), t.IsVideo);
                }
                finally
                {
                    ffmpeg.av_packet_unref(p);
                }
            }
        }

        #endregion//Encode

        public void Dispose()
        {
            Video?.Free();
            Video = null;
            Audio?.Free();
            Audio = null;
            fixed (AVPacket** p = &Packet)
                ffmpeg.av_packet_free(p);
            //  (closing may talk to the camera)
            StartTimeout();
            fixed (AVFormatContext** i = &Input)
                if (*i != null)
                    ffmpeg.avformat_close_input(i);
            GC.KeepAlive(Interrupt);
        }
    }
}
