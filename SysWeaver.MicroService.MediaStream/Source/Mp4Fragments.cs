using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// Writes fragmented mp4 (CMAF chunks) with a single frame in every fragment, so a frame can be sent as soon as it's received,
    /// and reads what's needed from an initialization segment.
    /// </summary>
    static class Mp4Fragments
    {
        static void Box(Span<Byte> d, ref int pos, String type, int size)
        {
            BinaryPrimitives.WriteInt32BigEndian(d.Slice(pos), size);
            for (int i = 0; i < 4; ++i)
                d[pos + 4 + i] = (Byte)type[i];
            pos += 8;
        }

        static void U32(Span<Byte> d, ref int pos, uint v)
        {
            BinaryPrimitives.WriteUInt32BigEndian(d.Slice(pos), v);
            pos += 4;
        }

        const int MoofSize = 8 + 16 + 8 + 16 + 20 + 32 + 4;

        /// <summary>
        /// Size of everything before the frame data
        /// </summary>
        public const int HeadSize = MoofSize + 8;

        /// <summary>
        /// Write the start of a fragment (moof and the mdat header) for a single frame
        /// </summary>
        /// <param name="d">Where to write, <see cref="HeadSize"/> bytes. The frame data (size bytes) must follow directly</param>
        /// <param name="sequence">The fragment number</param>
        /// <param name="trackId">The track</param>
        /// <param name="dts">The decode time in the time scale of the track</param>
        /// <param name="ptsOffset">Presentation time - decode time</param>
        /// <param name="duration">The duration in the time scale of the track</param>
        /// <param name="size">The size of the frame data</param>
        /// <param name="isKey">True for a key frame (always for audio)</param>
        public static void WriteHead(Span<Byte> d, uint sequence, uint trackId, long dts, int ptsOffset, uint duration, int size, bool isKey)
        {
            int p = 0;
            Box(d, ref p, "moof", MoofSize);
            Box(d, ref p, "mfhd", 16);
            U32(d, ref p, 0);
            U32(d, ref p, sequence);
            Box(d, ref p, "traf", MoofSize - 24);
            //  default-base-is-moof
            Box(d, ref p, "tfhd", 16);
            U32(d, ref p, 0x020000);
            U32(d, ref p, trackId);
            Box(d, ref p, "tfdt", 20);
            U32(d, ref p, 0x01000000);
            BinaryPrimitives.WriteInt64BigEndian(d.Slice(p), Math.Max(0, dts));
            p += 8;
            //  version 1 (signed composition offsets): data offset, sample duration, size, flags and composition offset
            Box(d, ref p, "trun", 36);
            U32(d, ref p, 0x01000000 | 0x000001 | 0x000100 | 0x000200 | 0x000400 | 0x000800);
            U32(d, ref p, 1);
            U32(d, ref p, HeadSize);
            U32(d, ref p, duration);
            U32(d, ref p, (uint)size);
            //  Key: depends on no other frame, else depends on others and isn't a sync sample
            U32(d, ref p, isKey ? 0x02000000u : 0x01010000u);
            U32(d, ref p, unchecked((uint)ptsOffset));
            Box(d, ref p, "mdat", 8 + size);
        }

        /// <summary>
        /// Find a box
        /// </summary>
        /// <param name="d">The content to search in</param>
        /// <param name="path">The path separated with '/', ex: "moov/trak/mdia"</param>
        /// <param name="index">Which box of the first name in the path to use (when there is more than one)</param>
        /// <returns>The content of the box, empty if not found</returns>
        public static ReadOnlySpan<Byte> Find(ReadOnlySpan<Byte> d, String path, int index = 0)
        {
            foreach (var name in path.Split('/'))
            {
                bool found = false;
                while (d.Length >= 8)
                {
                    var size = BinaryPrimitives.ReadInt32BigEndian(d);
                    if ((size < 8) || (size > d.Length))
                        return default;
                    if (IsType(d, name) && (index-- <= 0))
                    {
                        d = d.Slice(8, size - 8);
                        found = true;
                        break;
                    }
                    d = d.Slice(size);
                }
                if (!found)
                    return default;
                index = 0;
            }
            return d;
        }

        static bool IsType(ReadOnlySpan<Byte> d, String name) => (d[4] == name[0]) && (d[5] == name[1]) && (d[6] == name[2]) && (d[7] == name[3]);

        /// <summary>
        /// Get the time scale of a track
        /// </summary>
        /// <param name="init">The initialization segment</param>
        /// <param name="track">The track index (0 = first)</param>
        public static int GetTimeScale(ReadOnlySpan<Byte> init, int track)
        {
            var mdhd = Find(Find(Find(init, "moov"), "trak", track), "mdia/mdhd");
            if (mdhd.Length < 24)
                throw new InvalidOperationException("The initialization segment has no media header for track " + track);
            return BinaryPrimitives.ReadInt32BigEndian(mdhd.Slice(mdhd[0] == 0 ? 12 : 20));
        }

        /// <summary>
        /// Get the codec (RFC 6381) of a track, as browsers want it in a mime type, ex: "avc1.64001F"
        /// </summary>
        /// <param name="init">The initialization segment</param>
        /// <param name="track">The track index (0 = first)</param>
        /// <returns>The codec, null if it's not one that browsers can play</returns>
        public static String GetCodec(ReadOnlySpan<Byte> init, int track)
        {
            var stsd = Find(Find(Find(init, "moov"), "trak", track), "mdia/minf/stbl/stsd");
            if (stsd.Length < 16)
                return null;
            var entry = stsd.Slice(8);
            var name = Encoding.ASCII.GetString(entry.Slice(4, 4));
            var body = entry.Slice(8);
            //  The size of the fixed part of a visual / audio sample entry
            ReadOnlySpan<Byte> Config(ReadOnlySpan<Byte> b, int skip, String box) => b.Length <= skip ? default : Find(b.Slice(skip), box);
            switch (name)
            {
                case "avc1":
                case "avc3":
                    {
                        var c = Config(body, 78, "avcC");
                        return c.Length < 4 ? null : String.Concat(name, ".", c[1].ToString("X2"), c[2].ToString("X2"), c[3].ToString("X2"));
                    }
                case "hvc1":
                case "hev1":
                    {
                        var c = Config(body, 78, "hvcC");
                        if (c.Length < 13)
                            return null;
                        var space = c[1] >> 6;
                        var compat = BinaryPrimitives.ReadUInt32BigEndian(c.Slice(2));
                        uint rev = 0;
                        for (int i = 0; i < 32; ++i)
                            rev |= ((compat >> i) & 1) << (31 - i);
                        var s = new StringBuilder(name).Append('.');
                        if (space > 0)
                            s.Append((char)('A' + space - 1));
                        s.Append(c[1] & 31).Append('.').Append(rev.ToString("X")).Append('.').Append((c[1] & 32) != 0 ? 'H' : 'L').Append(c[12]);
                        int last = 5;
                        while ((last >= 0) && (c[6 + last] == 0))
                            --last;
                        for (int i = 0; i <= last; ++i)
                            s.Append('.').Append(c[6 + i].ToString("X"));
                        return s.ToString();
                    }
                case "av01":
                    {
                        var c = Config(body, 78, "av1C");
                        if (c.Length < 3)
                            return null;
                        var profile = c[1] >> 5;
                        var high = (c[2] & 0x40) != 0;
                        var bits = high ? ((profile == 2) && ((c[2] & 0x20) != 0) ? 12 : 10) : 8;
                        return String.Create(CultureInfo.InvariantCulture, $"av01.{profile}.{c[1] & 31:00}{((c[2] & 0x80) != 0 ? 'H' : 'M')}.{bits:00}");
                    }
                case "vp09":
                    {
                        var c = Config(body, 78, "vpcC");
                        if (c.Length < 7)
                            return null;
                        return String.Create(CultureInfo.InvariantCulture, $"vp09.{c[4]:00}.{c[5]:00}.{c[6] >> 4:00}");
                    }
                case "mp4a":
                    return GetAacCodec(Config(body, 28, "esds"));
                case "Opus":
                    return "opus";
            }
            return null;
        }

        static String GetAacCodec(ReadOnlySpan<Byte> esds)
        {
            //  ES descriptor (3) > decoder config (4) > decoder specific info (5): the first 5 bits is the audio object type
            const String def = "mp4a.40.2";
            var d = esds.Length > 4 ? esds.Slice(4) : default;
            while (d.Length > 2)
            {
                var tag = d[0];
                int i = 1;
                int size = 0;
                while (i < d.Length)
                {
                    var b = d[i++];
                    size = (size << 7) | (b & 127);
                    if ((b & 128) == 0)
                        break;
                }
                d = d.Slice(i);
                switch (tag)
                {
                    case 3:
                        if (d.Length < 3)
                            return def;
                        d = d.Slice(3);
                        break;
                    case 4:
                        if (d.Length < 13)
                            return def;
                        d = d.Slice(13);
                        break;
                    case 5:
                        if ((size < 1) || (d.Length < 1))
                            return def;
                        var t = d[0] >> 3;
                        return (t <= 0) || (t >= 31) ? def : "mp4a.40." + t;
                    default:
                        return def;
                }
            }
            return def;
        }

        /// <summary>
        /// True if H.264 / HEVC data uses start codes (Annex B, what cameras send), false if it has size prefixed NAL units (as mp4 needs it)
        /// </summary>
        public static bool IsAnnexB(ReadOnlySpan<Byte> d)
            => (d.Length > 3) && (d[0] == 0) && (d[1] == 0) && ((d[2] == 1) || ((d[2] == 0) && (d[3] == 1)));

        /// <summary>
        /// Convert Annex B data (start codes) to NAL units with a 4 byte size
        /// </summary>
        /// <param name="d">The data</param>
        /// <param name="to">Where to write, null to only get the size</param>
        /// <returns>The size</returns>
        public static int ConvertAnnexB(ReadOnlySpan<Byte> d, Span<Byte> to)
        {
            int total = 0;
            var start = NextStart(d, 0, out var code);
            while (start < d.Length)
            {
                var begin = start + code;
                var end = NextStart(d, begin, out code);
                var l = end - begin;
                //  (trailing zero bytes aren't part of the NAL unit)
                while ((l > 0) && (d[begin + l - 1] == 0))
                    --l;
                if (l > 0)
                {
                    if (!to.IsEmpty)
                    {
                        BinaryPrimitives.WriteInt32BigEndian(to.Slice(total), l);
                        d.Slice(begin, l).CopyTo(to.Slice(total + 4));
                    }
                    total += 4 + l;
                }
                start = end;
            }
            return total;
        }

        static int NextStart(ReadOnlySpan<Byte> d, int from, out int codeSize)
        {
            codeSize = 3;
            var i = d.Slice(from).IndexOf([(Byte)0, (Byte)0, (Byte)1]);
            return i < 0 ? d.Length : from + i;
        }
    }
}
