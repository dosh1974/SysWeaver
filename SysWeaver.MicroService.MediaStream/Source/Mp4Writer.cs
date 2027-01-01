using System;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Pushes encoded frames to a stream as mp4 fragments, on a time line without holes
    /// </summary>
    sealed unsafe class Mp4Writer
    {
        public Mp4Writer(MediaStream target, TimeLine time)
        {
            Target = target;
            Time = time;
        }

        readonly MediaStream Target;
        readonly TimeLine Time;
        uint Sequence;

        /// <summary>
        /// The time line of a stream: goes on when the source is connected again (in seconds)
        /// </summary>
        public sealed class TimeLine
        {
            /// <summary>
            /// When the last picture ends. Doesn't begin at 0: pictures may have to be decoded some time before they are shown, and decode times can't be negative.
            /// </summary>
            public double VideoEnd = 1;
            /// <summary>
            /// The latest decode time and where the next frame is expected, of the video and the audio
            /// </summary>
            public readonly double[] Last = [-1, -1];
            public readonly double[] Next = [double.NaN, double.NaN];
        }

        /// <summary>
        /// A video or audio track
        /// </summary>
        public sealed class Track
        {
            public bool IsVideo;
            public uint Id;
            /// <summary>
            /// Describes the media: one of <see cref="Encoder"/> and <see cref="Codec"/>, only used by <see cref="SetInit"/>
            /// </summary>
            public AVCodecContext* Encoder;
            public AVCodecParameters* Codec;
            public AVRational TimeBase;
            /// <summary>
            /// The time scale of the mp4 track, set by <see cref="SetInit"/>
            /// </summary>
            public int Scale;
        }

        public static String ErrorText(int e)
        {
            const int size = 256;
            var b = stackalloc Byte[size];
            ffmpeg.av_strerror(e, b, size);
            return Marshal.PtrToStringUTF8((IntPtr)b);
        }

        static void Check(int e, String what)
        {
            if (e < 0)
                throw new MediaStreamSourceException(what + ": " + ErrorText(e));
        }

        /// <summary>
        /// Create the initialization segment: ffmpeg writes the header (it knows how to describe every codec), the fragments are written by <see cref="Mp4Fragments"/>
        /// </summary>
        /// <param name="tracks">The tracks</param>
        public void SetInit(params Track[] tracks)
        {
            AVFormatContext* o = null;
            Byte* data = null;
            try
            {
                Check(ffmpeg.avformat_alloc_output_context2(&o, null, "mp4", null), "Can't create the stream format");
                foreach (var t in tracks)
                {
                    var s = ffmpeg.avformat_new_stream(o, null);
                    if (t.Encoder != null)
                        Check(ffmpeg.avcodec_parameters_from_context(s->codecpar, t.Encoder), "Can't use the encoder");
                    else
                        Check(ffmpeg.avcodec_parameters_copy(s->codecpar, t.Codec), "Can't use the media parameters");
                    s->time_base = t.TimeBase;
                    //  (the tag of the source format isn't valid in mp4; Safari needs hvc1)
                    s->codecpar->codec_tag = s->codecpar->codec_id == AVCodecID.AV_CODEC_ID_HEVC ? 0x31637668u : 0;
                }
                Check(ffmpeg.avio_open_dyn_buf(&o->pb), "Can't create a buffer");
                AVDictionary* options = null;
                ffmpeg.av_dict_set(&options, "movflags", "empty_moov+default_base_moof+frag_custom+skip_trailer", 0);
                var e = ffmpeg.avformat_write_header(o, &options);
                ffmpeg.av_dict_free(&options);
                Check(e, "Can't describe the media");
                var size = ffmpeg.avio_close_dyn_buf(o->pb, &data);
                o->pb = null;
                var init = new ReadOnlySpan<Byte>(data, size).ToArray();
                String codecs = null;
                for (int i = 0; i < tracks.Length; ++i)
                {
                    var codec = Mp4Fragments.GetCodec(init, i) ?? throw new MediaStreamSourceException("Browsers can't play the format of the source");
                    tracks[i].Scale = Mp4Fragments.GetTimeScale(init, i);
                    codecs = codecs == null ? codec : String.Concat(codecs, ",", codec);
                }
                Target.SetInit("video/mp4; codecs=\"" + codecs + "\"", init);
            }
            finally
            {
                if (o != null)
                {
                    if (o->pb != null)
                    {
                        Byte* d = null;
                        ffmpeg.avio_close_dyn_buf(o->pb, &d);
                        ffmpeg.av_free(d);
                        o->pb = null;
                    }
                    ffmpeg.avformat_free_context(o);
                }
                ffmpeg.av_free(data);
            }
        }

        /// <summary>
        /// Push a frame
        /// </summary>
        /// <param name="t">The track</param>
        /// <param name="data">The data</param>
        /// <param name="dts">The decode time in seconds</param>
        /// <param name="pts">The presentation time in seconds</param>
        /// <param name="duration">The duration in seconds</param>
        /// <param name="isKey">True for a key frame</param>
        /// <param name="annexB">True if the data has start codes</param>
        /// <param name="isHeld">True if the duration is the longest possible, see <see cref="MediaStreamChunk.IsHeld"/></param>
        /// <returns>False if it was ignored</returns>
        public bool Send(Track t, ReadOnlySpan<Byte> data, double dts, double pts, double duration, bool isKey, bool annexB, bool isHeld = false)
        {
            var time = Time;
            var ti = t.IsVideo ? 0 : 1;
            var last = time.Last[ti];
            var next = time.Next[ti];
            if (!t.IsVideo && ((dts < 0) || (dts < (last + duration * 0.5))))
                //  Audio from before the first picture, or that overlaps what has been sent (a file where the audio is longer than the video)
                return false;
            //  A frame that comes later than expected (lost data, a variable frame rate): browsers drop everything until the next key frame when there is a
            //  hole, so it's shown directly after the previous and lasts longer
            if ((next >= 0) && ((dts - next) > (isHeld ? 0 : 0.5 * duration)))
            {
                duration += dts - next;
                pts -= dts - next;
                dts = next;
            }
            if (dts < 0)
                dts = 0;
            var size = annexB ? Mp4Fragments.ConvertAnnexB(data, default) : data.Length;
            if (size <= 0)
                return false;
            double scale = t.Scale;
            var d = (long)Math.Round(dts * scale);
            //  Decode times must increase
            var ld = (long)Math.Round(last * scale);
            if (d <= ld)
                d = ld + 1;
            time.Last[ti] = d / scale;
            var offset = (int)Math.Clamp((long)Math.Round(pts * scale) - d, -10L * t.Scale, 10L * t.Scale);
            var dur = (uint)Math.Max(1, Math.Round(duration * scale));
            const int head = Mp4Fragments.HeadSize;
            var b = GC.AllocateUninitializedArray<Byte>(head + size);
            Mp4Fragments.WriteHead(b, ++Sequence, t.Id, d, offset, dur, size, isKey || !t.IsVideo);
            if (annexB)
                Mp4Fragments.ConvertAnnexB(data, b.AsSpan(head));
            else
                data.CopyTo(b.AsSpan(head));
            time.Next[ti] = (d + dur) / scale;
            var start = (d + offset) / scale;
            if (t.IsVideo && ((start + dur / scale) > time.VideoEnd))
                time.VideoEnd = start + dur / scale;
            Target.Push(b, isKey, start, dur / scale, isHeld);
            return true;
        }
    }
}
