using FFmpeg.AutoGen.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;

namespace SysWeaver.Media
{
    /// <summary>
    /// Audio as 32 bit float samples, one array per channel (planar)
    /// </summary>
    public sealed class AudioPcm
    {
        public override string ToString() => String.Concat(Channels.Length, " channel(s), ", SampleRate, " Hz, ", Duration.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), " s");

        /// <summary>
        /// Create audio
        /// </summary>
        /// <param name="sampleRate">Samples a second</param>
        /// <param name="channels">The samples of every channel, all of the same length</param>
        public AudioPcm(int sampleRate, float[][] channels)
        {
            if ((channels == null) || (channels.Length == 0))
                throw new ArgumentException("At least one channel is needed", nameof(channels));
            foreach (var c in channels)
                if (c.Length != channels[0].Length)
                    throw new ArgumentException("The channels must have the same length", nameof(channels));
            SampleRate = sampleRate;
            Channels = channels;
        }

        /// <summary>
        /// Samples a second
        /// </summary>
        public readonly int SampleRate;

        /// <summary>
        /// The samples of every channel (left, right for stereo)
        /// </summary>
        public readonly float[][] Channels;

        /// <summary>
        /// Samples per channel
        /// </summary>
        public int Frames => Channels[0].Length;

        /// <summary>
        /// The duration in seconds
        /// </summary>
        public double Duration => (double)Frames / SampleRate;

        /// <summary>
        /// The largest absolute sample value
        /// </summary>
        public float Peak
        {
            get
            {
                float p = 0;
                foreach (var c in Channels)
                    foreach (var s in c)
                    {
                        var a = Math.Abs(s);
                        if (a > p)
                            p = a;
                    }
                return p;
            }
        }

        /// <summary>
        /// True if the channels are (all but) the same: stereo that is really mono (the difference is below -80 dB of the peak, or there is one channel)
        /// </summary>
        public bool IsMono()
        {
            var c = Channels;
            if (c.Length == 1)
                return true;
            var limit = Math.Max(Peak, 1e-6f) * 1e-4f;
            for (int ch = 1; ch < c.Length; ++ch)
            {
                var a = c[0];
                var b = c[ch];
                for (int i = 0; i < a.Length; ++i)
                    if (Math.Abs(a[i] - b[i]) > limit)
                        return false;
            }
            return true;
        }

        /// <summary>
        /// The channels averaged into one
        /// </summary>
        public AudioPcm ToMono()
        {
            if (Channels.Length == 1)
                return this;
            var n = Frames;
            var m = new float[n];
            var scale = 1.0f / Channels.Length;
            foreach (var c in Channels)
                for (int i = 0; i < n; ++i)
                    m[i] += c[i] * scale;
            return new AudioPcm(SampleRate, [m]);
        }
    }

    /// <summary>
    /// The audio codecs <see cref="AudioTools.Encode"/> writes
    /// </summary>
    public enum AudioCodecs
    {
        /// <summary>
        /// Opus (libopus) in an mp4 container (.mp4, audio/mp4; codecs="opus"), always 48 kHz
        /// </summary>
        Opus,
        /// <summary>
        /// AAC LC (FFmpeg's encoder) in an mp4 audio container (.m4a, audio/mp4; codecs="mp4a.40.2")
        /// </summary>
        Aac,
        /// <summary>
        /// MP3 (LAME, constant bitrate, joint stereo) with a Xing / LAME header (.mp3, audio/mpeg)
        /// </summary>
        Mp3,
    }

    /// <summary>
    /// Audio decoding and encoding through FFmpeg: any file FFmpeg reads (flac, wav, mp3, ogg, m4a...) to float samples, and float samples to
    /// Opus (mp4), AAC (m4a) or MP3. Calls are serialized by a global lock (like <see cref="VideoInfo"/>).
    /// </summary>
    public static unsafe class AudioTools
    {
        static readonly Object Lock = new();

        /// <summary>
        /// The demuxers that are allowed for local files (no playlists or network formats)
        /// </summary>
        const String LocalFormats = "wav,w64,flac,mp3,ogg,mov,mp4,m4a,3gp,matroska,webm,aac,ac3,eac3,caf,aiff,au,wv,ape,tta,asf,dts,truehd,mpc,mpc8";

        /// <summary>
        /// The file extension of a codec's files
        /// </summary>
        public static String Extension(AudioCodecs codec) => codec switch
        {
            AudioCodecs.Opus => ".mp4",
            AudioCodecs.Aac => ".m4a",
            _ => ".mp3",
        };

        /// <summary>
        /// The mime type of a codec's files (as the browser's canPlayType wants it)
        /// </summary>
        public static String MimeType(AudioCodecs codec) => codec switch
        {
            AudioCodecs.Opus => "audio/mp4; codecs=\"opus\"",
            AudioCodecs.Aac => "audio/mp4; codecs=\"mp4a.40.2\"",
            _ => "audio/mpeg",
        };

        /// <summary>
        /// Decode the first audio stream of a file. More than two channels are mixed down to stereo.
        /// </summary>
        /// <param name="file">The file (a local file only)</param>
        /// <returns>The samples at the file's sample rate</returns>
        public static AudioPcm Decode(String file)
        {
            if (!File.Exists(file))
                throw new FileNotFoundException("No audio file", file);
            _ = Ffmpeg.HwEncoders;
            lock (Lock)
                return DecodeLocked(file);
        }

        static AudioPcm DecodeLocked(String file)
        {
            AVFormatContext* format = null;
            AVCodecContext* codec = null;
            SwrContext* swr = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            AVChannelLayout outLayout = default;
            try
            {
                AVDictionary* options = null;
                ffmpeg.av_dict_set(&options, "protocol_whitelist", "file", 0);
                ffmpeg.av_dict_set(&options, "format_whitelist", LocalFormats, 0);
                var open = ffmpeg.avformat_open_input(&format, file, null, &options);
                ffmpeg.av_dict_free(&options);
                open.ThrowExceptionIfError();
                ffmpeg.avformat_find_stream_info(format, null).ThrowExceptionIfError();
                AVCodec* decoder = null;
                var streamIndex = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, &decoder, 0);
                if (streamIndex < 0)
                    throw new InvalidDataException("No audio stream in \"" + file + "\"");
                codec = ffmpeg.avcodec_alloc_context3(decoder);
                if (codec == null)
                    throw new OutOfMemoryException("Failed to allocate a codec context");
                ffmpeg.avcodec_parameters_to_context(codec, format->streams[streamIndex]->codecpar).ThrowExceptionIfError();
                ffmpeg.avcodec_open2(codec, decoder, null).ThrowExceptionIfError();
                var inChannels = codec->ch_layout.nb_channels;
                if (inChannels <= 0)
                    throw new InvalidDataException("The audio of \"" + file + "\" has no channels");
                var outChannels = Math.Min(inChannels, 2);
                var rate = codec->sample_rate;
                ffmpeg.av_channel_layout_default(&outLayout, outChannels);
                var output = new List<float>[outChannels];
                for (int c = 0; c < outChannels; ++c)
                    output[c] = new List<float>(rate * 60);
                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                if ((packet == null) || (frame == null))
                    throw new OutOfMemoryException("Failed to allocate a packet or frame");
                //  Converted frames: float planar, the decoder's rate, at most stereo
                float[][] scratch = null;
                for (; ; )
                {
                    var e = ffmpeg.av_read_frame(format, packet);
                    if (e == ffmpeg.AVERROR_EOF)
                        break;
                    e.ThrowExceptionIfError();
                    if (packet->stream_index == streamIndex)
                    {
                        var s = ffmpeg.avcodec_send_packet(codec, packet);
                        ffmpeg.av_packet_unref(packet);
                        //  A damaged packet is skipped
                        if ((s < 0) && (s != ffmpeg.AVERROR_INVALIDDATA))
                            s.ThrowExceptionIfError();
                        ReceiveFrames(codec, frame, &swr, &outLayout, rate, ref scratch, output);
                    }
                    else
                        ffmpeg.av_packet_unref(packet);
                }
                ffmpeg.avcodec_send_packet(codec, null);
                ReceiveFrames(codec, frame, &swr, &outLayout, rate, ref scratch, output);
                if (swr != null)
                    ConvertFrame(swr, null, ref scratch, output);
                if (output[0].Count == 0)
                    throw new InvalidDataException("The audio of \"" + file + "\" has no samples");
                var channels = new float[outChannels][];
                for (int c = 0; c < outChannels; ++c)
                    channels[c] = output[c].ToArray();
                return new AudioPcm(rate, channels);
            }
            finally
            {
                ffmpeg.av_channel_layout_uninit(&outLayout);
                if (frame != null)
                    ffmpeg.av_frame_free(&frame);
                if (packet != null)
                    ffmpeg.av_packet_free(&packet);
                if (swr != null)
                    ffmpeg.swr_free(&swr);
                if (codec != null)
                    ffmpeg.avcodec_free_context(&codec);
                if (format != null)
                    ffmpeg.avformat_close_input(&format);
            }
        }

        /// <summary>
        /// Receive the decoded frames and convert them (the converter is made for the first frame)
        /// </summary>
        static void ReceiveFrames(AVCodecContext* codec, AVFrame* frame, SwrContext** swr, AVChannelLayout* outLayout, int rate, ref float[][] scratch, List<float>[] output)
        {
            for (; ; )
            {
                var e = ffmpeg.avcodec_receive_frame(codec, frame);
                if ((e == ffmpeg.AVERROR(ffmpeg.EAGAIN)) || (e == ffmpeg.AVERROR_EOF))
                    return;
                e.ThrowExceptionIfError();
                if (*swr == null)
                {
                    ffmpeg.swr_alloc_set_opts2(swr, outLayout, AVSampleFormat.AV_SAMPLE_FMT_FLTP, rate, &frame->ch_layout, (AVSampleFormat)frame->format, frame->sample_rate, 0, null).ThrowExceptionIfError();
                    ffmpeg.swr_init(*swr).ThrowExceptionIfError();
                }
                ConvertFrame(*swr, frame, ref scratch, output);
                ffmpeg.av_frame_unref(frame);
            }
        }

        /// <summary>
        /// Convert a frame to float planar and add it to the output (null: flush the converter)
        /// </summary>
        static void ConvertFrame(SwrContext* swr, AVFrame* f, ref float[][] scratch, List<float>[] output)
        {
            var outChannels = output.Length;
            var room = (f == null ? 0 : f->nb_samples) + 4096;
            if ((scratch == null) || (scratch[0].Length < room))
            {
                scratch = new float[outChannels][];
                for (int c = 0; c < outChannels; ++c)
                    scratch[c] = new float[room];
            }
            var outPointers = stackalloc byte*[outChannels];
            var handles = new System.Runtime.InteropServices.GCHandle[outChannels];
            try
            {
                for (int c = 0; c < outChannels; ++c)
                {
                    handles[c] = System.Runtime.InteropServices.GCHandle.Alloc(scratch[c], System.Runtime.InteropServices.GCHandleType.Pinned);
                    outPointers[c] = (byte*)handles[c].AddrOfPinnedObject();
                }
                int got = f == null
                    ? ffmpeg.swr_convert(swr, outPointers, room, null, 0)
                    : ffmpeg.swr_convert(swr, outPointers, room, f->extended_data, f->nb_samples);
                got.ThrowExceptionIfError();
                for (int c = 0; c < outChannels; ++c)
                    output[c].AddRange(new ArraySegment<float>(scratch[c], 0, got));
            }
            finally
            {
                foreach (var h in handles)
                    if (h.IsAllocated)
                        h.Free();
            }
        }

        /// <summary>
        /// Write the encoded packets
        /// </summary>
        static void DrainPackets(AVCodecContext* context, AVPacket* packet, AVFormatContext* format, AVStream* stream)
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
        /// The sample rates the codecs take (others are resampled to 48 kHz; Opus is always 48 kHz)
        /// </summary>
        static readonly HashSet<int> StandardRates = [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000];

        /// <summary>
        /// The sample rate a codec encodes audio of a sample rate at
        /// </summary>
        public static int EncodedRate(AudioCodecs codec, int sampleRate) => codec == AudioCodecs.Opus ? 48000 : StandardRates.Contains(sampleRate) ? sampleRate : 48000;

        /// <summary>
        /// Resample (best quality: a long windowed sinc filter)
        /// </summary>
        /// <param name="pcm">The audio</param>
        /// <param name="sampleRate">The new sample rate</param>
        /// <returns>The audio at the rate (the same object if it has it already)</returns>
        public static AudioPcm Resample(AudioPcm pcm, int sampleRate)
        {
            if (pcm.SampleRate == sampleRate)
                return pcm;
            _ = Ffmpeg.HwEncoders;
            lock (Lock)
            {
                SwrContext* swr = null;
                AVChannelLayout layout = default;
                var n = pcm.Channels.Length;
                var handles = new System.Runtime.InteropServices.GCHandle[n * 2];
                try
                {
                    ffmpeg.av_channel_layout_default(&layout, n);
                    ffmpeg.swr_alloc_set_opts2(&swr, &layout, AVSampleFormat.AV_SAMPLE_FMT_FLTP, sampleRate, &layout, AVSampleFormat.AV_SAMPLE_FMT_FLTP, pcm.SampleRate, 0, null).ThrowExceptionIfError();
                    ffmpeg.av_opt_set_int(swr, "filter_size", 64, 0);
                    ffmpeg.av_opt_set_int(swr, "phase_shift", 12, 0);
                    ffmpeg.av_opt_set_double(swr, "cutoff", 0.97, 0);
                    ffmpeg.swr_init(swr).ThrowExceptionIfError();
                    var outFrames = (int)ffmpeg.av_rescale_rnd(pcm.Frames, sampleRate, pcm.SampleRate, AVRounding.AV_ROUND_UP) + 256;
                    var result = new float[n][];
                    var inPointers = stackalloc byte*[n];
                    var outPointers = stackalloc byte*[n];
                    for (int c = 0; c < n; ++c)
                    {
                        result[c] = new float[outFrames];
                        handles[c] = System.Runtime.InteropServices.GCHandle.Alloc(pcm.Channels[c], System.Runtime.InteropServices.GCHandleType.Pinned);
                        handles[n + c] = System.Runtime.InteropServices.GCHandle.Alloc(result[c], System.Runtime.InteropServices.GCHandleType.Pinned);
                        inPointers[c] = (byte*)handles[c].AddrOfPinnedObject();
                        outPointers[c] = (byte*)handles[n + c].AddrOfPinnedObject();
                    }
                    var got = ffmpeg.swr_convert(swr, outPointers, outFrames, inPointers, pcm.Frames).ThrowExceptionIfError();
                    //  The filter's delay
                    for (int c = 0; c < n; ++c)
                        outPointers[c] += got * sizeof(float);
                    got += ffmpeg.swr_convert(swr, outPointers, outFrames - got, null, 0).ThrowExceptionIfError();
                    //  The exact length: the input's duration at the new rate
                    var exact = (int)Math.Min(got, Math.Round((double)pcm.Frames * sampleRate / pcm.SampleRate));
                    for (int c = 0; c < n; ++c)
                        Array.Resize(ref result[c], exact);
                    return new AudioPcm(sampleRate, result);
                }
                finally
                {
                    foreach (var h in handles)
                        if (h.IsAllocated)
                            h.Free();
                    ffmpeg.av_channel_layout_uninit(&layout);
                    if (swr != null)
                        ffmpeg.swr_free(&swr);
                }
            }
        }

        /// <summary>
        /// Encode audio to a file
        /// </summary>
        /// <param name="pcm">The audio (one or two channels), resampled to <see cref="EncodedRate"/> if needed</param>
        /// <param name="codec">The codec (and container)</param>
        /// <param name="kbps">The bitrate in kilobits a second (of all channels)</param>
        /// <param name="file">The file to write (its extension should be <see cref="Extension"/>)</param>
        /// <param name="variable">Variable bitrate, kbps the average: bits go where the audio needs them (opus: unconstrained vbr, mp3: LAME's abr,
        /// aac: FFmpeg's encoder always varies the frames around kbps). False: opus constrained vbr (never over kbps), mp3 cbr</param>
        public static void Encode(AudioPcm pcm, AudioCodecs codec, int kbps, String file, bool variable = false)
        {
            if (pcm.Channels.Length > 2)
                throw new ArgumentException("At most two channels are encoded", nameof(pcm));
            pcm = Resample(pcm, EncodedRate(codec, pcm.SampleRate));
            _ = Ffmpeg.HwEncoders;
            lock (Lock)
                EncodeLocked(pcm, codec, kbps, file, variable);
        }

        static void EncodeLocked(AudioPcm pcm, AudioCodecs codec, int kbps, String file, bool variable)
        {
            var (encoderName, muxer, sampleFormat) = codec switch
            {
                AudioCodecs.Opus => ("libopus", "mp4", AVSampleFormat.AV_SAMPLE_FMT_FLT),
                AudioCodecs.Aac => ("aac", "ipod", AVSampleFormat.AV_SAMPLE_FMT_FLTP),
                _ => ("libmp3lame", "mp3", AVSampleFormat.AV_SAMPLE_FMT_FLTP),
            };
            var encoder = ffmpeg.avcodec_find_encoder_by_name(encoderName);
            if (encoder == null)
                throw new NotSupportedException("FFmpeg has no " + encoderName + " encoder");
            AVFormatContext* format = null;
            AVCodecContext* context = null;
            AVPacket* packet = null;
            AVFrame* frame = null;
            bool opened = false;
            try
            {
                ffmpeg.avformat_alloc_output_context2(&format, null, muxer, file).ThrowExceptionIfError();
                var stream = ffmpeg.avformat_new_stream(format, null);
                if (stream == null)
                    throw new OutOfMemoryException("Failed to add a stream");
                context = ffmpeg.avcodec_alloc_context3(encoder);
                if (context == null)
                    throw new OutOfMemoryException("Failed to allocate a codec context");
                var channels = pcm.Channels.Length;
                ffmpeg.av_channel_layout_default(&context->ch_layout, channels);
                context->sample_rate = pcm.SampleRate;
                context->sample_fmt = sampleFormat;
                context->bit_rate = kbps * 1000L;
                context->time_base = new AVRational { num = 1, den = pcm.SampleRate };
                context->strict_std_compliance = ffmpeg.FF_COMPLIANCE_EXPERIMENTAL;
                if ((format->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                    context->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
                AVDictionary* codecOptions = null;
                if (codec == AudioCodecs.Opus)
                {
                    //  Music and effects (not speech), the best (slowest) analysis. Variable: plain vbr (kbps the long term average, a few
                    //  percent over or under per file), else constrained (no frame over kbps)
                    ffmpeg.av_dict_set(&codecOptions, "application", "audio", 0);
                    ffmpeg.av_dict_set(&codecOptions, "vbr", variable ? "on" : "constrained", 0);
                    ffmpeg.av_dict_set(&codecOptions, "compression_level", "10", 0);
                }
                else if (codec == AudioCodecs.Mp3)
                {
                    //  The best (slowest) quality of LAME's algorithm; variable: average bitrate (frames vary around kbps)
                    ffmpeg.av_dict_set(&codecOptions, "compression_level", "0", 0);
                    if (variable)
                        ffmpeg.av_dict_set(&codecOptions, "abr", "1", 0);
                }
                var openCodec = ffmpeg.avcodec_open2(context, encoder, &codecOptions);
                ffmpeg.av_dict_free(&codecOptions);
                openCodec.ThrowExceptionIfError();
                ffmpeg.avcodec_parameters_from_context(stream->codecpar, context).ThrowExceptionIfError();
                stream->time_base = context->time_base;
                ffmpeg.avio_open(&format->pb, file, ffmpeg.AVIO_FLAG_WRITE).ThrowExceptionIfError();
                opened = true;
                AVDictionary* muxOptions = null;
                if (muxer != "mp3")
                    //  The index first: playback starts before the whole file is downloaded
                    ffmpeg.av_dict_set(&muxOptions, "movflags", "+faststart", 0);
                else
                    //  No ID3 tags (the Xing / LAME header is kept: it has the encoder delay and padding)
                    ffmpeg.av_dict_set(&muxOptions, "id3v2_version", "0", 0);
                var header = ffmpeg.avformat_write_header(format, &muxOptions);
                ffmpeg.av_dict_free(&muxOptions);
                header.ThrowExceptionIfError();
                packet = ffmpeg.av_packet_alloc();
                frame = ffmpeg.av_frame_alloc();
                if ((packet == null) || (frame == null))
                    throw new OutOfMemoryException("Failed to allocate a packet or frame");
                var frameSize = context->frame_size > 0 ? context->frame_size : 1024;
                var total = pcm.Frames;
                for (int start = 0; start < total; start += frameSize)
                {
                    var count = Math.Min(frameSize, total - start);
                    frame->nb_samples = count;
                    frame->format = (int)sampleFormat;
                    frame->sample_rate = pcm.SampleRate;
                    ffmpeg.av_channel_layout_copy(&frame->ch_layout, &context->ch_layout).ThrowExceptionIfError();
                    ffmpeg.av_frame_get_buffer(frame, 0).ThrowExceptionIfError();
                    if (sampleFormat == AVSampleFormat.AV_SAMPLE_FMT_FLT)
                    {
                        var d = (float*)frame->data[0];
                        for (int i = 0; i < count; ++i)
                            for (int c = 0; c < channels; ++c)
                                d[i * channels + c] = pcm.Channels[c][start + i];
                    }
                    else
                        for (int c = 0; c < channels; ++c)
                        {
                            var d = (float*)frame->extended_data[c];
                            var src = pcm.Channels[c];
                            for (int i = 0; i < count; ++i)
                                d[i] = src[start + i];
                        }
                    frame->pts = start;
                    ffmpeg.avcodec_send_frame(context, frame).ThrowExceptionIfError();
                    ffmpeg.av_frame_unref(frame);
                    DrainPackets(context, packet, format, stream);
                }
                ffmpeg.avcodec_send_frame(context, null).ThrowExceptionIfError();
                DrainPackets(context, packet, format, stream);
                ffmpeg.av_write_trailer(format).ThrowExceptionIfError();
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
                    if (opened)
                        ffmpeg.avio_closep(&format->pb);
                    ffmpeg.avformat_free_context(format);
                }
            }
        }
    }
}
