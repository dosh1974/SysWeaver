using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// The streams of a blob (the order is part of the format)
    /// </summary>
    enum S
    {
        Struct,
        Names,
        Tags,
        Attrs,
        StrClass,
        StrColor,
        StrOther,
        Text,
        PathHdr,
        Cmd,
        X,
        Y,
        CX,
        /// <summary>
        /// Not written by this encoder (the y of control points are in <see cref="CX"/>)
        /// </summary>
        CY,
        Other,
        Flags,
        Template,
        Num,
        NumDec,
        Files,
        Copy,
        ColorRef,
        EX,
        /// <summary>
        /// Not written by this encoder (the y of curve end points are in <see cref="EX"/>)
        /// </summary>
        EY,
        /// <summary>
        /// Not written by this encoder
        /// </summary>
        Oct,
        /// <summary>
        /// Not written by this encoder
        /// </summary>
        Bits,
        NumPos,
        NumSize,
        NumTransform,
        Count,
    }

    /// <summary>
    /// Shared tables of the encoder and the decoder
    /// </summary>
    static class Tables
    {
        public static readonly HashSet<String> ClassAttrs = new() { "class", "id", "href", "xlink:href", "clip-path", "mask", "filter", "marker-start", "marker-mid", "marker-end" };
        public static readonly HashSet<String> ColorAttrs = new() { "fill", "stroke", "stop-color", "color", "flood-color", "lighting-color" };
        public static readonly HashSet<String> NumericAttrs = new()
        {
            "x", "y", "width", "height", "cx", "cy", "r", "rx", "ry", "x1", "y1", "x2", "y2", "viewBox", "transform", "gradientTransform", "patternTransform",
            "stroke-width", "offset", "opacity", "fill-opacity", "stroke-opacity", "stop-opacity", "stroke-miterlimit", "font-size", "stroke-dasharray",
            "stroke-dashoffset", "fx", "fy", "dx", "dy", "letter-spacing", "word-spacing", "stdDeviation", "k1", "k2", "k3", "k4", "scale", "rotate",
            "refX", "refY", "markerWidth", "markerHeight", "startOffset", "textLength", "baseFrequency", "numOctaves", "seed", "radius", "values",
        };

        /// <summary>
        /// The number of arguments of a path command, -1 if it isn't a command
        /// </summary>
        public static int ArgCount(Char c) => (c | 0x20) switch
        {
            'm' or 'l' or 't' => 2,
            'h' or 'v' => 1,
            'c' => 6,
            's' or 'q' => 4,
            'a' => 7,
            'z' => 0,
            _ => -1,
        };
    }

    /// <summary>
    /// The settings of an encoder
    /// </summary>
    sealed class EncoderSettings
    {
        /// <summary>
        /// The most decimals of path and points coordinates (-1 for binary fixed point or lossless)
        /// </summary>
        public int MaxDecimals = -1;

        /// <summary>
        /// If above zero: coordinates are binary fixed point with a step of at most the file's size (largest viewBox side, divided by the
        /// largest transform scale) divided by 2^Precision, else lossless
        /// </summary>
        public int Precision = 14;

        /// <summary>
        /// How much (log2) the step may exceed the size divided by 2^Precision
        /// </summary>
        public double PrecisionSlack = 0.07;

        public PathParams Paths = new();
    }

    /// <summary>
    /// The encoder of a blob: <see cref="Collect(string)"/> all files (if simplified), then <see cref="AddFile(string, string)"/> every file, then <see cref="BlobFormat.Write(Encoder)"/>
    /// </summary>
    sealed class Encoder
    {
        public Encoder(EncoderSettings settings)
        {
            Settings = settings;
            for (int i = 0; i < St.Length; ++i)
                St[i] = new OutStream();
        }

        public readonly EncoderSettings Settings;
        public readonly OutStream[] St = new OutStream[(int)S.Count];
        readonly Dictionary<String, int> TagIds = new();
        readonly Dictionary<String, int> AttrIds = new();

        OutStream this[S s] => St[(int)s];

        QuantSpec Spec;
        /// <summary>
        /// The point histories of all files
        /// </summary>
        readonly PathState Paths = new();
        readonly MoveToFront Colors = new();
        /// <summary>
        /// The line graphs of all files (for simplification)
        /// </summary>
        readonly PathState Graphs = new();

        /// <summary>
        /// The first pass: add the lines of all paths of a file to the graphs
        /// </summary>
        public void Collect(String svg)
        {
            if (HasMarkers(svg))
                return;
            var nodes = SvgTree.Parse(svg);
            var spec = GetSpec(nodes);
            CollectPaths(nodes, spec);
        }

        void CollectPaths(List<Node> nodes, QuantSpec spec)
        {
            foreach (var n in nodes)
            {
                if (n.Kind != NodeKind.Element)
                    continue;
                foreach (var (an, av) in n.Attributes)
                {
                    if (an != "d")
                        continue;
                    var p = PathCodec.Prepare(av, spec, Settings.Paths.FlattenTol);
                    if (p != null)
                        PathCodec.Collect(p, Graphs.GetGraph(p.Quant));
                }
                CollectPaths(n.Children, spec);
            }
        }

        /// <summary>
        /// The unique files written so far (the index of each)
        /// </summary>
        readonly Dictionary<String, int> Unique = new();

        /// <summary>
        /// True if the vertices of the paths of the current file must all be kept
        /// </summary>
        bool NoSimplify;

        /// <summary>
        /// Markers are drawn at the vertices of paths, so no vertex can be removed
        /// </summary>
        static bool HasMarkers(String svg) => svg.Contains("marker", StringComparison.OrdinalIgnoreCase);

        String PrevName = "";

        /// <summary>
        /// The length of the prefix shared with the previous file name, then the rest
        /// </summary>
        void WriteFileName(String name)
        {
            int p = 0;
            var m = Math.Min(name.Length, PrevName.Length);
            while ((p < m) && (name[p] == PrevName[p]))
                ++p;
            this[S.Files].VarU((ulong)p);
            this[S.Files].Str(name.Substring(p));
            PrevName = name;
        }

        public void AddFile(String name, String svg)
        {
            WriteFileName(name);
            //  A file identical to an earlier one is a reference to it (1 based, 0 for a new file)
            if (Unique.TryGetValue(svg, out var u))
            {
                this[S.Files].VarU((ulong)(Unique.Count - u));
                return;
            }
            this[S.Files].VarU(0);
            Unique[svg] = Unique.Count;
            NoSimplify = HasMarkers(svg);
            var nodes = SvgTree.Parse(svg);
            Spec = GetSpec(nodes);
            WriteNodes(nodes);
        }

        QuantSpec GetSpec(List<Node> nodes)
        {
            var opt = Settings;
            if (opt.MaxDecimals >= 0)
                return new QuantSpec { Mode = QuantMode.Decimals, Value = opt.MaxDecimals };
            if (opt.Precision <= 0)
                return new QuantSpec { Mode = QuantMode.Lossless };
            double size = 0;
            var root = Find(nodes, "svg");
            if (root != null)
            {
                var vb = Get(root, "viewBox");
                if (vb != null)
                {
                    var p = vb.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                    if ((p.Length == 4) && Double.TryParse(p[2], CultureInfo.InvariantCulture, out var w) && Double.TryParse(p[3], CultureInfo.InvariantCulture, out var h))
                        size = Math.Max(Math.Abs(w), Math.Abs(h));
                }
                if (!(size > 0))
                {
                    Double.TryParse(Get(root, "width")?.TrimEnd('p', 'x'), CultureInfo.InvariantCulture, out var w);
                    Double.TryParse(Get(root, "height")?.TrimEnd('p', 'x'), CultureInfo.InvariantCulture, out var h);
                    size = Math.Max(w, h);
                }
            }
            if (!(size > 0) || Double.IsInfinity(size))
                size = 1000;
            double maxScale = 1;
            MaxScale(nodes, 1, ref maxScale);
            var eff = size / maxScale;
            var f = (int)Math.Ceiling(Math.Log2(Math.Pow(2, opt.Precision) / eff) - opt.PrecisionSlack);
            //  A step that the fixed point values (and their text) can represent
            f = Math.Clamp(f, -40, 40);
            return new QuantSpec { Mode = QuantMode.Binary, Value = f };
        }

        static Node Find(List<Node> nodes, String name)
        {
            foreach (var n in nodes)
            {
                if (n.Kind != NodeKind.Element)
                    continue;
                if (n.Name == name)
                    return n;
                var r = Find(n.Children, name);
                if (r != null)
                    return r;
            }
            return null;
        }

        static String Get(Node n, String name)
        {
            foreach (var (an, av) in n.Attributes)
            {
                if (an == name)
                    return av;
            }
            return null;
        }

        /// <summary>
        /// The largest product of the transform scales from the root to an element
        /// </summary>
        static void MaxScale(List<Node> nodes, double scale, ref double max)
        {
            foreach (var n in nodes)
            {
                if (n.Kind != NodeKind.Element)
                    continue;
                var s = scale;
                foreach (var (an, av) in n.Attributes)
                {
                    if ((an == "transform") || (an == "gradientTransform") || (an == "patternTransform"))
                        s *= TransformScale(av);
                }
                if (s > max)
                    max = s;
                MaxScale(n.Children, s, ref max);
            }
        }

        /// <summary>
        /// The largest scale of a transform list
        /// </summary>
        static double TransformScale(String t)
        {
            double s = 1;
            int i = 0;
            while (i < t.Length)
            {
                var p = t.IndexOf('(', i);
                if (p < 0)
                    break;
                var e = t.IndexOf(')', p);
                if (e < 0)
                    break;
                var fn = t.Substring(i, p - i).Trim(' ', ',');
                var args = new List<double>();
                var a = t.Substring(p + 1, e - p - 1);
                int k = 0;
                while (k < a.Length)
                {
                    if (Numbers.IsNumberStart(a, k) && Numbers.TryParse(a, ref k, out var m, out var d))
                        args.Add(m * Math.Pow(10, -d));
                    else
                        ++k;
                }
                if ((fn == "matrix") && (args.Count >= 4))
                    s *= Math.Max(Math.Sqrt(args[0] * args[0] + args[1] * args[1]), Math.Sqrt(args[2] * args[2] + args[3] * args[3]));
                else if ((fn == "scale") && (args.Count >= 1))
                    s *= Math.Max(Math.Abs(args[0]), Math.Abs(args.Count > 1 ? args[1] : args[0]));
                i = e + 1;
            }
            return s;
        }

        void WriteName(Dictionary<String, int> ids, S stream, String name)
        {
            if (ids.TryGetValue(name, out var id))
            {
                this[stream].VarU((ulong)id + 1);
                return;
            }
            ids[name] = ids.Count;
            this[stream].VarU(0);
            this[S.Names].Str(name);
        }

        void WriteNodes(List<Node> nodes)
        {
            foreach (var n in nodes)
            {
                this[S.Struct].Byte((int)n.Kind);
                switch (n.Kind)
                {
                    case NodeKind.Text:
                    case NodeKind.Raw:
                        this[S.Text].Str(n.Name);
                        break;
                    case NodeKind.Element:
                        WriteName(TagIds, S.Tags, n.Name);
                        this[S.Struct].VarU((ulong)n.Attributes.Count);
                        foreach (var (an, av) in n.Attributes)
                        {
                            WriteName(AttrIds, S.Attrs, an);
                            WriteValue(an, av);
                        }
                        WriteNodes(n.Children);
                        break;
                }
            }
            this[S.Struct].Byte((int)NodeKind.End);
        }

        void WriteValue(String name, String value)
        {
            if (name == "d")
            {
                if (!PathCodec.TryEncode(value, Spec, Settings.Paths, St, Paths, NoSimplify ? null : Graphs))
                {
                    this[S.PathHdr].VarU(0);
                    this[S.StrOther].Str(value);
                }
                return;
            }
            if (name == "points")
            {
                if (!PathCodec.TryEncodePoints(value, Spec, St))
                {
                    this[S.PathHdr].VarU(0);
                    this[S.StrOther].Str(value);
                }
                return;
            }
            if (Tables.NumericAttrs.Contains(name))
            {
                TemplateCodec.Encode(value, St, TemplateCodec.StreamOf(name));
                return;
            }
            if (Tables.ClassAttrs.Contains(name))
                this[S.StrClass].Str(value);
            else if (Tables.ColorAttrs.Contains(name))
                Colors.Write(value, this[S.ColorRef], this[S.StrColor]);
            else
                this[S.StrOther].Str(value);
        }
    }

    /// <summary>
    /// Values as an index in a move to front list (1 based), or 0 and the value
    /// </summary>
    sealed class MoveToFront
    {
        readonly List<String> List = new();

        public void Write(String v, OutStream refs, OutStream lits)
        {
            var i = List.IndexOf(v);
            refs.VarU((ulong)(i + 1));
            if (i < 0)
                lits.Str(v);
            else
                List.RemoveAt(i);
            List.Insert(0, v);
        }

        public String Read(InStream refs, InStream lits)
        {
            var i = refs.Int() - 1;
            String v;
            if (i < 0)
            {
                v = lits.Str();
            }
            else
            {
                if (i >= List.Count)
                    throw new InvalidDataException("Bad color reference");
                v = List[i];
                List.RemoveAt(i);
            }
            List.Insert(0, v);
            return v;
        }
    }

    /// <summary>
    /// The decoder of a blob
    /// </summary>
    sealed class Decoder
    {
        public Decoder(InStream[] st, int ctrlShift)
        {
            St = st;
            CtrlShift = ctrlShift;
        }

        readonly InStream[] St;
        readonly int CtrlShift;
        readonly List<String> Tags = new();
        readonly List<String> Attrs = new();
        readonly List<String> Unique = new();
        readonly MoveToFront Colors = new();
        readonly PathState Paths = new();
        String PrevName = "";
        int Depth;

        /// <summary>
        /// The deepest nesting of elements
        /// </summary>
        const int MaxDepth = SvgTree.MaxDepth;

        InStream this[S s] => St[(int)s];

        public bool TryReadFile(out String name, out String svg)
        {
            var fs = this[S.Files];
            if (fs.AtEnd)
            {
                name = null;
                svg = null;
                return false;
            }
            var p = fs.Int();
            if (p > PrevName.Length)
                throw new InvalidDataException("Bad file name");
            name = String.Concat(PrevName.AsSpan(0, p), fs.Str());
            PrevName = name;
            var r = fs.Int();
            if (r > 0)
            {
                if (r > Unique.Count)
                    throw new InvalidDataException("Bad file reference");
                svg = Unique[Unique.Count - r];
                return true;
            }
            var nodes = ReadNodes();
            var sb = new StringBuilder();
            SvgTree.Write(sb, nodes);
            svg = sb.ToString();
            Unique.Add(svg);
            return true;
        }

        String ReadName(List<String> names, S stream)
        {
            var id = this[stream].Int();
            if (id > 0)
            {
                if (id > names.Count)
                    throw new InvalidDataException("Bad name reference");
                return names[id - 1];
            }
            var n = this[S.Names].Str();
            names.Add(n);
            return n;
        }

        List<Node> ReadNodes()
        {
            if (++Depth > MaxDepth)
                throw new InvalidDataException("Elements nested too deep");
            var l = new List<Node>();
            for (; ; )
            {
                var k = (NodeKind)this[S.Struct].Byte();
                switch (k)
                {
                    case NodeKind.End:
                        --Depth;
                        return l;
                    case NodeKind.Text:
                    case NodeKind.Raw:
                        l.Add(new Node { Kind = k, Name = this[S.Text].Str() });
                        break;
                    case NodeKind.Element:
                        var n = new Node { Kind = k, Name = ReadName(Tags, S.Tags), Attributes = new() };
                        var c = this[S.Struct].Int();
                        for (int i = 0; i < c; ++i)
                        {
                            var an = ReadName(Attrs, S.Attrs);
                            n.Attributes.Add((an, ReadValue(an)));
                        }
                        n.Children = ReadNodes();
                        l.Add(n);
                        break;
                    default:
                        throw new InvalidDataException("Bad node kind " + k);
                }
            }
        }

        String ReadValue(String name)
        {
            if (name == "d")
                return PathCodec.Decode(St, Paths, CtrlShift) ?? this[S.StrOther].Str();
            if (name == "points")
                return PathCodec.DecodePoints(St) ?? this[S.StrOther].Str();
            if (Tables.NumericAttrs.Contains(name))
                return TemplateCodec.Decode(St, TemplateCodec.StreamOf(name));
            if (Tables.ClassAttrs.Contains(name))
                return this[S.StrClass].Str();
            if (Tables.ColorAttrs.Contains(name))
                return Colors.Read(this[S.ColorRef], this[S.StrColor]);
            return this[S.StrOther].Str();
        }
    }

    /// <summary>
    /// Numbers in a text template ("translate(# #)"), numbers stored exactly
    /// </summary>
    static class TemplateCodec
    {
        /// <summary>
        /// The place of a number in a template
        /// </summary>
        const Char Slot = '\u0001';

        /// <summary>
        /// The template of a single number quantized like path coordinates (written by other encoders of the format)
        /// </summary>
        const String Quantized = "\u0002";

        /// <summary>
        /// The number stream of an attribute: positions, sizes and transforms have their own streams
        /// </summary>
        public static S StreamOf(String name)
        {
            switch (name)
            {
                case "x": case "y": case "cx": case "cy": case "x1": case "y1": case "x2": case "y2": case "fx": case "fy": case "dx": case "dy":
                    return S.NumPos;
                case "width": case "height": case "r": case "rx": case "ry": case "viewBox":
                    return S.NumSize;
                case "transform": case "gradientTransform": case "patternTransform":
                    return S.NumTransform;
            }
            return S.Num;
        }

        public static void Encode(String value, OutStream[] st, S stream)
        {
            var t = new StringBuilder(value.Length);
            int i = 0;
            var l = value.Length;
            var nums = new List<(long, int)>();
            while (i < l)
            {
                if (Numbers.IsNumberStart(value, i))
                {
                    var p = i;
                    if (Numbers.TryParse(value, ref p, out var m, out var d))
                    {
                        nums.Add((m, d));
                        t.Append(Slot);
                        i = p;
                        continue;
                    }
                }
                t.Append(value[i]);
                ++i;
            }
            st[(int)S.Template].Str(t.ToString());
            foreach (var (m, d) in nums)
                WriteNum(st, stream, m, d);
        }

        /// <summary>
        /// A number as one value: the zig zag mantissa times 16 plus the decimals (15: the decimals follow in <see cref="S.NumDec"/>)
        /// </summary>
        public static void WriteNum(OutStream[] st, S stream, long m, int d)
        {
            var z = (ulong)((m << 1) ^ (m >> 63));
            if ((d >= 0) && (d < 15))
            {
                st[(int)stream].VarU((z << 4) | (uint)d);
                return;
            }
            st[(int)stream].VarU((z << 4) | 15);
            st[(int)S.NumDec].VarS(d);
        }

        public static (long, int) ReadNum(InStream[] st, S stream)
        {
            var u = st[(int)stream].VarU();
            var z = u >> 4;
            var m = (long)(z >> 1) ^ -(long)(z & 1);
            var d = (int)(u & 15);
            if (d == 15)
                d = (int)st[(int)S.NumDec].VarS();
            return (m, d);
        }

        public static String Decode(InStream[] st, S stream)
        {
            var t = st[(int)S.Template].Str();
            if (t == Quantized)
            {
                var hdr = st[(int)S.NumDec];
                var q = Quant.Read(hdr.Int(), hdr);
                var sb0 = new StringBuilder();
                q.Format(sb0, st[(int)S.Num].VarS());
                return sb0.ToString();
            }
            var sb = new StringBuilder(t.Length + 16);
            bool prevNum = false;
            foreach (var c in t)
            {
                if (c != Slot)
                {
                    sb.Append(c);
                    prevNum = false;
                    continue;
                }
                var (m, d) = ReadNum(st, stream);
                if (prevNum && (m >= 0))
                    sb.Append(' ');
                FormatExact(sb, m, d);
                prevNum = true;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Write m * 10^-d
        /// </summary>
        public static void FormatExact(StringBuilder sb, long m, int d)
        {
            if ((d >= 0) && (d <= 18))
            {
                Numbers.Format(sb, m, d);
                return;
            }
            sb.Append(m.ToString(CultureInfo.InvariantCulture)).Append('e').Append((-d).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// The blob: the format version, the encoding options, the stream count, the stream order, the layout of every stream, the stream lengths and the stream data
    /// </summary>
    static class BlobFormat
    {
        /// <summary>
        /// The format version
        /// </summary>
        public const int Version = 1;

        /// <summary>
        /// The encoding options of this encoder (bit flags of the format): shared point history (0), the second control point relative to the end (1),
        /// the x and y of control points in one stream (3), curve end points apart (4) with x and y in one stream (5), smooth control point prediction (7),
        /// front coded file names (12), move to front colors (13), zero arc rotation as a flag (14), numbers as one value (15), equal arc radii as a flag (17),
        /// numbers of positions, sizes and transforms in their own streams (18)
        /// </summary>
        const ulong Options = (1UL << 0) | (1UL << 1) | (1UL << 3) | (1UL << 4) | (1UL << 5) | (1UL << 7) | (1UL << 12) | (1UL << 13) | (1UL << 14) | (1UL << 15) | (1UL << 17) | (1UL << 18);

        /// <summary>
        /// The streams of values that are stored as byte planes
        /// </summary>
        static readonly HashSet<S> PlanarStreams = new() { S.X, S.Y, S.CX, S.CY, S.EX, S.EY, S.Copy };

        /// <summary>
        /// The prediction of control points from the chord, not used: always written as 1 / 3
        /// </summary>
        const int ChordNum = 1, ChordDen = 3;

        public static Byte[] Write(Encoder enc)
        {
            var count = enc.St.Length;
            var data = new Byte[count][];
            for (int i = 0; i < count; ++i)
                data[i] = PlanarStreams.Contains((S)i) ? Planes.ToPlanes(enc.St[i].Span) : enc.St[i].Span.ToArray();
            var o = new OutStream();
            o.Byte(Version);
            o.VarU(Options);
            o.VarU((ulong)enc.Settings.Paths.CtrlShift);
            o.VarU(PathCodec.MinCopy);
            o.VarU(PathCodec.MinNextCopy);
            //  All coordinates in one stream: no
            o.VarU(0);
            o.VarU(ChordNum);
            o.VarU(ChordDen);
            o.VarU((ulong)count);
            for (int i = 0; i < count; ++i)
                o.Byte(i);
            for (int i = 0; i < count; ++i)
                o.Byte(PlanarStreams.Contains((S)i) ? Planes.TokenMode : 0);
            for (int i = 0; i < count; ++i)
                o.VarU((ulong)data[i].Length);
            for (int i = 0; i < count; ++i)
                o.Bytes(data[i]);
            return o.Span.ToArray();
        }

        /// <summary>
        /// The files of a blob (name and svg text, in the order they were added)
        /// </summary>
        public static List<KeyValuePair<String, String>> Read(Byte[] blob)
        {
            var hdr = new InStream(blob, 0, blob.Length);
            var v = hdr.Byte();
            if (v != Version)
                throw new InvalidDataException("Unknown SvgPack format version " + v);
            if (hdr.VarU() != Options)
                throw new NotSupportedException("SvgPack data with unsupported encoding options");
            var ctrlShift = hdr.Int();
            if (ctrlShift > 30)
                throw new InvalidDataException("Bad control point shift");
            if ((hdr.VarU() != PathCodec.MinCopy) || (hdr.VarU() != PathCodec.MinNextCopy) || (hdr.VarU() != 0))
                throw new NotSupportedException("SvgPack data with unsupported encoding options");
            hdr.VarU();
            hdr.VarU();
            var n = hdr.Int();
            if (n != (int)S.Count)
                throw new InvalidDataException("Bad stream count " + n);
            var order = new int[n];
            var seen = new bool[n];
            for (int i = 0; i < n; ++i)
            {
                var s = hdr.Byte();
                if ((s >= n) || seen[s])
                    throw new InvalidDataException("Bad stream order");
                seen[s] = true;
                order[i] = s;
            }
            var planar = new int[n];
            for (int i = 0; i < n; ++i)
            {
                planar[i] = hdr.Byte();
                if ((planar[i] != 0) && (planar[i] != Planes.TokenMode))
                    throw new NotSupportedException("SvgPack data with an unsupported stream layout");
            }
            var lens = new int[n];
            long total = 0;
            foreach (var i in order)
            {
                lens[i] = hdr.Int();
                total += lens[i];
            }
            if (total > blob.Length)
                throw new InvalidDataException("Bad stream lengths");
            var pos = (int)(blob.Length - total);
            var st = new InStream[n];
            foreach (var i in order)
            {
                if (planar[i] != 0)
                {
                    var vals = Planes.FromPlanes(blob, pos, lens[i]);
                    st[i] = new InStream(vals, 0, vals.Length);
                }
                else
                {
                    st[i] = new InStream(blob, pos, lens[i]);
                }
                pos += lens[i];
            }
            var dec = new Decoder(st, ctrlShift);
            var files = new List<KeyValuePair<String, String>>();
            while (dec.TryReadFile(out var name, out var svg))
                files.Add(new KeyValuePair<String, String>(name, svg));
            return files;
        }
    }
}
