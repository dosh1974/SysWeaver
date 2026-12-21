using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    /// <summary>
    /// The quantized end points of all path segments (per quantization), for copying runs of points (shared borders)
    /// </summary>
    sealed class PointHistory
    {
        public readonly List<(long X, long Y)> Points = new();
        public readonly Dictionary<(long X, long Y), List<int>> Index = new();

        public void Add(long x, long y)
        {
            var p = (x, y);
            if (!Index.TryGetValue(p, out var l))
                Index[p] = l = new List<int>(1);
            l.Add(Points.Count);
            Points.Add(p);
        }

        /// <summary>
        /// The most earlier occurrences of a point that a copy can refer to
        /// </summary>
        public const int MaxRank = 32;

        /// <summary>
        /// The most points the decoder copies into a history
        /// </summary>
        public const int MaxPoints = 1 << 26;

        /// <summary>
        /// The earlier occurrences of a point, most recent first, but not the last point of the history
        /// </summary>
        public IEnumerable<int> Occurrences(long x, long y)
        {
            if (!Index.TryGetValue((x, y), out var l))
                yield break;
            int rank = 0;
            var last = Points.Count - 1;
            for (int i = l.Count - 1; (i >= 0) && (rank < MaxRank); --i)
            {
                if (l[i] == last)
                    continue;
                yield return l[i];
                ++rank;
            }
        }

        /// <summary>
        /// The earlier occurrence of a point with a rank (0 for the most recent)
        /// </summary>
        public int Occurrence(long x, long y, int rank)
        {
            foreach (var i in Occurrences(x, y))
            {
                if (rank == 0)
                    return i;
                --rank;
            }
            throw new InvalidDataException("Bad point copy");
        }
    }

    /// <summary>
    /// The points connected by lines in all paths (per quantization): junctions are points with other than two neighbours,
    /// subpath starts, run ends and curve end points. The lines between junctions are simplified the same way in every path.
    /// </summary>
    sealed class LineGraph
    {
        sealed class Node
        {
            public (long, long) A, B;
            public int Count;
            public bool Junction;
        }

        readonly Dictionary<(long, long), Node> Nodes = new();

        Node Get((long, long) p)
        {
            if (!Nodes.TryGetValue(p, out var n))
                Nodes[p] = n = new Node();
            return n;
        }

        public void Mark((long, long) p) => Get(p).Junction = true;

        public void Edge((long, long) a, (long, long) b)
        {
            if (a == b)
                return;
            Add(a, b);
            Add(b, a);
        }

        void Add((long, long) p, (long, long) q)
        {
            var n = Get(p);
            if (n.Junction)
                return;
            if ((n.Count > 0) && (n.A == q))
                return;
            if ((n.Count > 1) && (n.B == q))
                return;
            if (n.Count == 0)
                n.A = q;
            else if (n.Count == 1)
                n.B = q;
            else
                n.Junction = true;
            ++n.Count;
        }

        public bool IsJunction((long, long) p) => !Nodes.TryGetValue(p, out var n) || n.Junction || (n.Count != 2);
    }

    /// <summary>
    /// The point histories and line graphs of all files (per quantization)
    /// </summary>
    sealed class PathState
    {
        readonly Dictionary<(bool, int), PointHistory> Histories = new();
        readonly Dictionary<(bool, int), LineGraph> Graphs = new();

        static (bool, int) Key(Quant q) => (q.Binary, q.E * 16 + q.K);

        public LineGraph Graph(Quant q) => Graphs.TryGetValue(Key(q), out var g) ? g : null;

        public LineGraph GetGraph(Quant q)
        {
            var k = Key(q);
            if (!Graphs.TryGetValue(k, out var g))
                Graphs[k] = g = new LineGraph();
            return g;
        }

        public PointHistory Get(Quant q)
        {
            var k = Key(q);
            if (!Histories.TryGetValue(k, out var h))
                Histories[k] = h = new PointHistory();
            return h;
        }
    }

    /// <summary>
    /// Path data: command letters in one stream, coordinates as deltas of the quantized absolute positions
    /// (the current point and every control point is quantized as an absolute position, so errors don't add up).
    /// Runs of lines that repeat earlier points (shared borders) are copies.
    /// </summary>
    static class PathCodec
    {
        /// <summary>
        /// Command byte of a copy of earlier points in order (a run of lines)
        /// </summary>
        const int CopyForward = 0x80;
        /// <summary>
        /// Command byte of a copy of earlier points in reverse order
        /// </summary>
        const int CopyReverse = 0x81;
        /// <summary>
        /// Command bytes of a copy that continues from an earlier occurrence of the current point (in order or in reverse), stored as the rank of that occurrence
        /// </summary>
        const int CopyNextForward = 0x82;
        const int CopyNextReverse = 0x83;

        /// <summary>
        /// The smallest number of points of a copy
        /// </summary>
        public const int MinCopy = 3;

        /// <summary>
        /// The smallest number of points of a copy that continues from the current point
        /// </summary>
        public const int MinNextCopy = 2;

        static bool IsLine(Char c) => ((c | 0x20) == 'l') || ((c | 0x20) == 'h') || ((c | 0x20) == 'v');

        static bool IsCurve(Char c) => "cCsSqQtTaA".IndexOf(c) >= 0;

        internal struct Seg
        {
            public Char Cmd;
            public int Arg;
            public int Count;
        }

        /// <summary>
        /// Parse path data to segments (implicit repeats made explicit) and numbers
        /// </summary>
        static bool TryParse(String d, List<Seg> segs, List<(long M, int D)> nums)
        {
            int i = 0;
            var l = d.Length;
            Char cmd = (Char)0;
            for (; ; )
            {
                while ((i < l) && (Char.IsWhiteSpace(d[i]) || (d[i] == ',')))
                    ++i;
                if (i >= l)
                    break;
                var c = d[i];
                int argc;
                if (Char.IsLetter(c) && (c != 'e') && (c != 'E'))
                {
                    argc = Tables.ArgCount(c);
                    if (argc < 0)
                        return false;
                    cmd = c;
                    ++i;
                    if (argc == 0)
                    {
                        segs.Add(new Seg { Cmd = c, Arg = nums.Count, Count = 0 });
                        continue;
                    }
                }
                else
                {
                    //  Implicit repeat
                    if (cmd == 0)
                        return false;
                    argc = Tables.ArgCount(cmd);
                    if (argc == 0)
                        return false;
                    if (cmd == 'M')
                        cmd = 'L';
                    else if (cmd == 'm')
                        cmd = 'l';
                }
                var start = nums.Count;
                for (int a = 0; a < argc; ++a)
                {
                    while ((i < l) && (Char.IsWhiteSpace(d[i]) || (d[i] == ',')))
                        ++i;
                    if (i >= l)
                        return false;
                    if (((cmd | 0x20) == 'a') && ((a == 3) || (a == 4)))
                    {
                        //  Flags are single chars
                        var f = d[i];
                        if ((f != '0') && (f != '1'))
                            return false;
                        nums.Add((f - '0', 0));
                        ++i;
                        continue;
                    }
                    if (!Numbers.TryParse(d, ref i, out var m, out var dd))
                        return false;
                    nums.Add((m, dd));
                }
                segs.Add(new Seg { Cmd = cmd, Arg = start, Count = argc });
                //  After an explicit M the repeats are L
                if (cmd == 'M')
                    cmd = 'L';
                else if (cmd == 'm')
                    cmd = 'l';
            }
            return segs.Count > 0;
        }

        /// <summary>
        /// The center and the (scaled up if too small) radii of an svg arc (endpoint to center conversion)
        /// </summary>
        static (bool Valid, double Cx, double Cy, double Rx, double Ry) ArcCenter(double x1, double y1, double x2, double y2, double rx, double ry, double rotDeg, int fA, int fS)
        {
            if ((rx == 0) || (ry == 0) || ((x1 == x2) && (y1 == y2)))
                return (false, 0, 0, 0, 0);
            var phi = rotDeg * Math.PI / 180;
            var cos = Math.Cos(phi);
            var sin = Math.Sin(phi);
            var dx2 = (x1 - x2) / 2;
            var dy2 = (y1 - y2) / 2;
            var x1p = cos * dx2 + sin * dy2;
            var y1p = -sin * dx2 + cos * dy2;
            var lambda = x1p * x1p / (rx * rx) + y1p * y1p / (ry * ry);
            if (lambda > 1)
            {
                var s = Math.Sqrt(lambda);
                rx *= s;
                ry *= s;
            }
            var rx2 = rx * rx;
            var ry2 = ry * ry;
            var num = rx2 * ry2 - rx2 * y1p * y1p - ry2 * x1p * x1p;
            var den = rx2 * y1p * y1p + ry2 * x1p * x1p;
            var coef = Math.Sqrt(Math.Max(0, num / den)) * (fA == fS ? -1 : 1);
            var cxp = coef * rx * y1p / ry;
            var cyp = -coef * ry * x1p / rx;
            return (true, cos * cxp - sin * cyp + (x1 + x2) / 2, sin * cxp + cos * cyp + (y1 + y2) / 2, rx, ry);
        }

        /// <summary>
        /// A parsed path with exact (es decimals) and quantized segment end points
        /// </summary>
        internal sealed class Prepared
        {
            internal List<Seg> Segs;
            public List<(long M, int D)> Nums;
            public long[] V;
            public int Es;
            public Quant Quant;
            /// <summary>
            /// Exact end points
            /// </summary>
            public long[] Ax, Ay;
            /// <summary>
            /// Quantized end points
            /// </summary>
            public long[] Ex, Ey;
            /// <summary>
            /// The index of the move segment of the subpath of every segment (-1 if none)
            /// </summary>
            public int[] SubStart;
        }

        /// <summary>
        /// Parse and quantize a path, null if it can't be encoded (then it's stored as text)
        /// </summary>
        /// <param name="d">The path data</param>
        /// <param name="spec">The quantization of the file</param>
        /// <param name="flattenTol">The tolerance of curves that become lines (0 for none)</param>
        internal static Prepared Prepare(String d, QuantSpec spec, double flattenTol)
        {
            var segs = new List<Seg>();
            var nums = new List<(long M, int D)>();
            if (!TryParse(d, segs, nums))
                return null;
            int es = 0;
            foreach (var (_, dd) in nums)
                es = Math.Max(es, dd);
            if (es > 12)
                return null;
            var v = new long[nums.Count];
            for (int i = 0; i < v.Length; ++i)
            {
                if (!Numbers.TryScale(nums[i].M, nums[i].D, es, out v[i]))
                    return null;
            }
            var quant = Quant.Choose(es, spec);
            var n = segs.Count;
            var p = new Prepared { Segs = segs, Nums = nums, V = v, Es = es, Quant = quant, Ax = new long[n], Ay = new long[n], Ex = new long[n], Ey = new long[n], SubStart = new int[n] };
            long tx = 0, ty = 0, tsx = 0, tsy = 0;
            int sub = -1;
            for (int i = 0; i < n; ++i)
            {
                var s = segs[i];
                var c = s.Cmd;
                bool rel = Char.IsLower(c);
                long bx = rel ? tx : 0;
                long by = rel ? ty : 0;
                switch (c | 0x20)
                {
                    case 'z': tx = tsx; ty = tsy; break;
                    case 'h': tx = bx + v[s.Arg]; break;
                    case 'v': ty = by + v[s.Arg]; break;
                    default:
                        tx = bx + v[s.Arg + s.Count - 2];
                        ty = by + v[s.Arg + s.Count - 1];
                        if ((c | 0x20) == 'm')
                        {
                            tsx = tx;
                            tsy = ty;
                            sub = i;
                        }
                        break;
                }
                p.SubStart[i] = sub;
                p.Ax[i] = tx;
                p.Ay[i] = ty;
                p.Ex[i] = quant.Q(tx);
                p.Ey[i] = quant.Q(ty);
            }
            if (flattenTol > 0)
                Flatten(p, flattenTol);
            return p;
        }

        /// <summary>
        /// Replace the curves that are within the tolerance of their chord by lines (not before a smooth curve, that reflects the control point)
        /// </summary>
        static void Flatten(Prepared p, double flattenTol)
        {
            var segs = p.Segs;
            var v = p.V;
            var quant = p.Quant;
            for (int i = 1; i < segs.Count; ++i)
            {
                var s = segs[i];
                var lc = s.Cmd | 0x20;
                if ((lc != 'c') && (lc != 'q'))
                    continue;
                if (i + 1 < segs.Count)
                {
                    var nc = segs[i + 1].Cmd | 0x20;
                    if ((nc == 's') || (nc == 't'))
                        continue;
                }
                bool rel = Char.IsLower(s.Cmd);
                long bx = rel ? p.Ax[i - 1] : 0;
                long by = rel ? p.Ay[i - 1] : 0;
                double x0 = p.Ex[i - 1], y0 = p.Ey[i - 1];
                double x3 = p.Ex[i], y3 = p.Ey[i];
                var dx = x3 - x0;
                var dy = y3 - y0;
                var l = Math.Sqrt(dx * dx + dy * dy);
                if (l == 0)
                    continue;
                //  The largest distance of a control point from the chord, the control points must project inside the chord
                double maxD = 0;
                bool inside = true;
                for (int k = 0; k < s.Count - 2; k += 2)
                {
                    double cx = quant.Q(bx + v[s.Arg + k]) - x0;
                    double cy = quant.Q(by + v[s.Arg + k + 1]) - y0;
                    var t = (cx * dx + cy * dy) / (l * l);
                    if ((t < 0) || (t > 1))
                        inside = false;
                    maxD = Math.Max(maxD, Math.Abs(cx * dy - cy * dx) / l);
                }
                //  A cubic curve is at most 3/4 of the distance of its control points from the chord, a quadratic curve 1/2
                var dev = maxD * (lc == 'c' ? 0.75 : 0.5);
                if (!inside || (dev > flattenTol * quant.TolScale))
                    continue;
                segs[i] = new Seg { Cmd = rel ? 'l' : 'L', Arg = s.Arg + s.Count - 2, Count = 2 };
            }
        }

        /// <summary>
        /// The runs of line segments: segments I0 to I1 are lines (I0 &gt; 0), Closed if a close path follows
        /// </summary>
        static List<(int I0, int I1, bool Closed)> Runs(Prepared p)
        {
            var r = new List<(int, int, bool)>();
            var segs = p.Segs;
            var n = segs.Count;
            int i = 0;
            while (i < n)
            {
                if (!IsLine(segs[i].Cmd) || (i == 0))
                {
                    ++i;
                    continue;
                }
                var i0 = i;
                while ((i < n) && IsLine(segs[i].Cmd))
                    ++i;
                var closed = (i < n) && ((segs[i].Cmd | 0x20) == 'z') && (p.SubStart[i0] >= 0);
                r.Add((i0, i - 1, closed));
            }
            return r;
        }

        /// <summary>
        /// The points of a run: the start point, the end points of the segments, and the subpath start if closed
        /// </summary>
        static List<(long X, long Y)> RunPoints(Prepared p, (int I0, int I1, bool Closed) run)
        {
            var l = new List<(long, long)>(run.I1 - run.I0 + 3);
            for (int k = run.I0 - 1; k <= run.I1; ++k)
                l.Add((p.Ex[k], p.Ey[k]));
            if (run.Closed)
            {
                var s = p.SubStart[run.I0];
                l.Add((p.Ex[s], p.Ey[s]));
            }
            return l;
        }

        /// <summary>
        /// Add the lines of a path to the graph (the first pass of simplification)
        /// </summary>
        internal static void Collect(Prepared p, LineGraph g)
        {
            var segs = p.Segs;
            for (int i = 0; i < segs.Count; ++i)
            {
                var c = segs[i].Cmd | 0x20;
                if (c == 'm')
                {
                    g.Mark((p.Ex[i], p.Ey[i]));
                }
                else if ((c != 'z') && !IsLine(segs[i].Cmd))
                {
                    g.Mark((p.Ex[i], p.Ey[i]));
                    if (i > 0)
                        g.Mark((p.Ex[i - 1], p.Ey[i - 1]));
                }
            }
            foreach (var run in Runs(p))
            {
                var pts = RunPoints(p, run);
                for (int k = 1; k < pts.Count; ++k)
                    g.Edge(pts[k - 1], pts[k]);
                g.Mark(pts[0]);
                g.Mark(pts[pts.Count - 1]);
            }
        }

        /// <summary>
        /// The longest jump of the optimal simplification
        /// </summary>
        const int OptimalWindow = 4096;

        static int Compare((long X, long Y) p, (long X, long Y) q) => p.X != q.X ? p.X.CompareTo(q.X) : p.Y.CompareTo(q.Y);

        /// <summary>
        /// The fewest points between two kept points such that every removed point is within the tolerance of the line through the kept points around it.
        /// Computed in a canonical orientation, so a shared border gives the same points in both directions.
        /// </summary>
        static void SimplifyOptimal(List<(long X, long Y)> pts, int a, int b, bool[] keep, double tol)
        {
            var n = b - a + 1;
            if (n <= 2)
                return;
            //  Canonical orientation: the smaller end point first (then the smaller next point)
            bool rev = false;
            {
                int i = a, j = b;
                while (i < j)
                {
                    var c = Compare(pts[i], pts[j]);
                    if (c != 0)
                    {
                        rev = c > 0;
                        break;
                    }
                    ++i;
                    --j;
                }
            }
            (long X, long Y) P(int k) => rev ? pts[b - k] : pts[a + k];
            //  Shortest path over the jumps that keep all points in between within the tolerance (the angle sector method)
            var dist = new int[n];
            var from = new int[n];
            Array.Fill(dist, int.MaxValue);
            dist[0] = 0;
            for (int i = 0; i < n - 1; ++i)
            {
                if (dist[i] == int.MaxValue)
                    continue;
                var (ix, iy) = P(i);
                //  The allowed directions relative to the reference direction
                double refA = 0, lo = double.NegativeInfinity, hi = double.PositiveInfinity;
                bool haveRef = false;
                var end = Math.Min(n - 1, i + OptimalWindow);
                for (int j = i + 1; j <= end; ++j)
                {
                    var (jx, jy) = P(j);
                    double dx = jx - ix;
                    double dy = jy - iy;
                    var r = Math.Sqrt(dx * dx + dy * dy);
                    double ang = 0;
                    if (r > 0)
                    {
                        ang = Math.Atan2(dy, dx);
                        if (!haveRef)
                        {
                            refA = ang;
                            haveRef = true;
                        }
                        ang -= refA;
                        if (ang > Math.PI)
                            ang -= 2 * Math.PI;
                        else if (ang < -Math.PI)
                            ang += 2 * Math.PI;
                    }
                    //  The jump i to j is possible if its direction is allowed by all points in between
                    bool ok = (r > 0) && (ang >= lo) && (ang <= hi);
                    if (ok && (dist[i] + 1 < dist[j]))
                    {
                        dist[j] = dist[i] + 1;
                        from[j] = i;
                    }
                    //  Point j restricts the directions of longer jumps
                    if (r > tol)
                    {
                        var w = Math.Asin(tol / r);
                        lo = Math.Max(lo, ang - w);
                        hi = Math.Min(hi, ang + w);
                        if (lo > hi)
                            break;
                        //  A point behind the start is not allowed
                        if (Math.Abs(ang) > Math.PI / 2)
                            break;
                    }
                }
            }
            if (dist[n - 1] == int.MaxValue)
            {
                //  No valid jumps to the end: keep every point
                for (int k = a + 1; k < b; ++k)
                    keep[k] = true;
                return;
            }
            for (int k = from[n - 1]; k > 0; k = from[k])
                keep[rev ? b - k : a + k] = true;
            KeepArea(pts, a, b, keep);
        }

        /// <summary>
        /// A closed chain (the same point at both ends) keeps at least two points in between, so a small ring doesn't collapse to a line:
        /// the point farthest from the end, then the point farthest from the line through both (ties to the smaller coordinates, so the choice doesn't depend on the direction)
        /// </summary>
        static void KeepArea(List<(long X, long Y)> pts, int a, int b, bool[] keep)
        {
            if ((pts[a] != pts[b]) || (b - a < 4))
                return;
            int count = 0;
            for (int k = a + 1; k < b; ++k)
                count += keep[k] ? 1 : 0;
            if (count >= 2)
                return;
            var (sx, sy) = pts[a];
            int Best(Func<(long X, long Y), Int128> score, int skip)
            {
                int bi = -1;
                Int128 bs = -1;
                for (int k = a + 1; k < b; ++k)
                {
                    if (k == skip)
                        continue;
                    var s = score(pts[k]);
                    if ((bi < 0) || (s > bs) || ((s == bs) && (Compare(pts[k], pts[bi]) < 0)))
                    {
                        bi = k;
                        bs = s;
                    }
                }
                return bi;
            }
            var f1 = Best(p => (Int128)(p.X - sx) * (p.X - sx) + (Int128)(p.Y - sy) * (p.Y - sy), -1);
            var (fx, fy) = pts[f1];
            var f2 = Best(p =>
            {
                var c = (Int128)(fx - sx) * (p.Y - sy) - (Int128)(fy - sy) * (p.X - sx);
                return c * c;
            }, f1);
            keep[f1] = true;
            if (f2 >= 0)
                keep[f2] = true;
        }

        /// <summary>
        /// Encode a path, false if it can't be encoded (nothing is written, it's stored as text)
        /// </summary>
        /// <param name="d">The path data</param>
        /// <param name="spec">The quantization of the file</param>
        /// <param name="prm">The lossy settings</param>
        /// <param name="st">The streams</param>
        /// <param name="state">The point histories of the copies</param>
        /// <param name="graphs">The line graphs of the simplification, null to keep all points (and curves)</param>
        public static bool TryEncode(String d, QuantSpec spec, PathParams prm, OutStream[] st, PathState state, PathState graphs)
        {
            var p = Prepare(d, spec, graphs != null ? prm.FlattenTol : 0);
            if (p == null)
                return false;
            var segs = p.Segs;
            var nums = p.Nums;
            var v = p.V;
            var es = p.Es;
            var quant = p.Quant;
            long Q(long x) => quant.Q(x);
            //  Control points on a coarser grid (binary fixed point only)
            var cs = quant.Targeted ? prm.CtrlShift : 0;
            //  The quantized current point
            long qx = 0, qy = 0;
            quant.Write(st[(int)S.PathHdr]);
            var hist = state.Get(quant);
            var cmdS = st[(int)S.Cmd];
            var xs = st[(int)S.X];
            var ys = st[(int)S.Y];
            //  The x and y of control points in one stream, and the x and y of curve end points in another
            var cxs = st[(int)S.CX];
            var cys = cxs;
            var cex = st[(int)S.EX];
            var cey = cex;
            OutStream EndX(Char cc) => IsCurve(cc) ? cex : xs;
            OutStream EndY(Char cc) => IsCurve(cc) ? cey : ys;
            var os = st[(int)S.Other];
            var fs = st[(int)S.Flags];
            var segCount = segs.Count;
            var ex = p.Ex;
            var ey = p.Ey;
            var axs = p.Ax;
            var ays = p.Ay;
            //  The effective commands (h and v become lines if the previous point was removed) and the kept segments
            var cmdE = new Char[segCount];
            for (int i = 0; i < segCount; ++i)
                cmdE[i] = segs[i].Cmd;
            var kept = new bool[segCount];
            Array.Fill(kept, true);
            var graph = graphs?.Graph(quant);
            if ((prm.SimplifyTol > 0) && (graph != null))
            {
                var tol = prm.SimplifyTol * quant.TolScale;
                foreach (var run in Runs(p))
                {
                    var pts = RunPoints(p, run);
                    var keep = new bool[pts.Count];
                    keep[0] = true;
                    keep[pts.Count - 1] = true;
                    int last = 0;
                    bool removed = false;
                    for (int k = 1; k < pts.Count; ++k)
                    {
                        if ((k == pts.Count - 1) || graph.IsJunction(pts[k]))
                        {
                            keep[k] = true;
                            SimplifyOptimal(pts, last, k, keep, tol);
                            last = k;
                        }
                    }
                    for (int k = run.I0; k <= run.I1; ++k)
                    {
                        kept[k] = keep[k - run.I0 + 1];
                        removed |= !kept[k];
                    }
                    if (removed)
                    {
                        for (int k = run.I0; k <= run.I1; ++k)
                        {
                            var c = cmdE[k];
                            if ((c | 0x20) != 'l')
                                cmdE[k] = Char.IsLower(c) ? 'l' : 'L';
                        }
                    }
                }
            }
            var K = new List<int>(segCount);
            for (int i = 0; i < segCount; ++i)
            {
                if (kept[i])
                    K.Add(i);
            }
            var kc = K.Count;
            var copyS = st[(int)S.Copy];
            var hp = hist.Points;
            //  Exact current point and subpath start (es decimals)
            long cx = 0, cy = 0, sx = 0, sy = 0;
            //  The quantized second control point of the previous segment if it was a cubic curve
            long pc2x = 0, pc2y = 0;
            bool pValid = false, cubic = false;
            //  The reconstructed control points of the current segment
            var rec = new long[8];
            for (int pi = 0; pi < kc; ++pi)
            {
                var si = K[pi];
                var s = segs[si];
                var c = cmdE[si];
                //  A run of lines that continues from an earlier occurrence of the current point (forward or reverse)
                if (IsLine(c))
                {
                    int nLen = 0, nRank = 0, rank = 0;
                    bool nRev = false;
                    foreach (var j0 in hist.Occurrences(qx, qy))
                    {
                        int k = 0;
                        while ((pi + k < kc) && IsLine(cmdE[K[pi + k]]) && (j0 + 1 + k < hp.Count) && (hp[j0 + 1 + k] == (ex[K[pi + k]], ey[K[pi + k]])))
                            ++k;
                        if (k > nLen)
                        {
                            nLen = k;
                            nRank = rank;
                            nRev = false;
                        }
                        k = 0;
                        while ((pi + k < kc) && IsLine(cmdE[K[pi + k]]) && (j0 - 1 - k >= 0) && (hp[j0 - 1 - k] == (ex[K[pi + k]], ey[K[pi + k]])))
                            ++k;
                        if (k > nLen)
                        {
                            nLen = k;
                            nRank = rank;
                            nRev = true;
                        }
                        ++rank;
                    }
                    if (nLen >= MinNextCopy)
                    {
                        cmdS.Byte(nRev ? CopyNextReverse : CopyNextForward);
                        copyS.VarU((ulong)nRank);
                        copyS.VarU((ulong)(nLen - MinNextCopy));
                        for (int k = 0; k < nLen; ++k)
                            hist.Add(ex[K[pi + k]], ey[K[pi + k]]);
                        pi += nLen - 1;
                        cx = axs[K[pi]];
                        cy = ays[K[pi]];
                        qx = ex[K[pi]];
                        qy = ey[K[pi]];
                        pValid = false;
                        continue;
                    }
                }
                //  A run of lines that copies earlier points (forward or reverse)
                if (IsLine(c) && hist.Index.TryGetValue((ex[si], ey[si]), out var cands))
                {
                    int bestLen = 0, bestJ = 0;
                    bool bestRev = false;
                    for (int ci = cands.Count - 1; ci >= Math.Max(0, cands.Count - PointHistory.MaxRank); --ci)
                    {
                        var j = cands[ci];
                        int k = 1;
                        while ((pi + k < kc) && IsLine(cmdE[K[pi + k]]) && (j + k < hp.Count) && (hp[j + k] == (ex[K[pi + k]], ey[K[pi + k]])))
                            ++k;
                        if (k > bestLen)
                        {
                            bestLen = k;
                            bestJ = j;
                            bestRev = false;
                        }
                        k = 1;
                        while ((pi + k < kc) && IsLine(cmdE[K[pi + k]]) && (j - k >= 0) && (hp[j - k] == (ex[K[pi + k]], ey[K[pi + k]])))
                            ++k;
                        if (k > bestLen)
                        {
                            bestLen = k;
                            bestJ = j;
                            bestRev = true;
                        }
                    }
                    if (bestLen >= MinCopy)
                    {
                        cmdS.Byte(bestRev ? CopyReverse : CopyForward);
                        copyS.VarU((ulong)(hp.Count - bestJ));
                        copyS.VarU((ulong)(bestLen - MinCopy));
                        for (int k = 0; k < bestLen; ++k)
                            hist.Add(ex[K[pi + k]], ey[K[pi + k]]);
                        pi += bestLen - 1;
                        cx = axs[K[pi]];
                        cy = ays[K[pi]];
                        qx = ex[K[pi]];
                        qy = ey[K[pi]];
                        pValid = false;
                        continue;
                    }
                }
                //  A cubic curve whose first control point lands on the reflection of the previous one is a smooth curve (s) without that control point
                if (pValid && ((c | 0x20) == 'c'))
                {
                    long sbx = Char.IsLower(c) ? cx : 0;
                    long sby = Char.IsLower(c) ? cy : 0;
                    if ((Numbers.RoundDiv(Q(sbx + v[s.Arg]) - (2 * qx - pc2x), 1L << cs) == 0) && (Numbers.RoundDiv(Q(sby + v[s.Arg + 1]) - (2 * qy - pc2y), 1L << cs) == 0))
                    {
                        c = Char.IsLower(c) ? 's' : 'S';
                        s = new Seg { Cmd = c, Arg = s.Arg + 2, Count = 4 };
                    }
                }
                //  The values are deltas of absolute positions, the case only selects how the restored text is written: always relative
                cmdS.Byte(c | 0x20);
                bool rel = Char.IsLower(c);
                long bx = rel ? cx : 0;
                long by = rel ? cy : 0;
                var qcx = qx;
                var qcy = qy;
                var a = s.Arg;
                switch (c | 0x20)
                {
                    case 'z':
                        cx = sx;
                        cy = sy;
                        break;
                    case 'h':
                        cx = axs[si];
                        cy = ays[si];
                        xs.VarS(ex[si] - qcx);
                        break;
                    case 'v':
                        cx = axs[si];
                        cy = ays[si];
                        ys.VarS(ey[si] - qcy);
                        break;
                    case 'l':
                        cx = axs[si];
                        cy = ays[si];
                        xs.VarS(ex[si] - qcx);
                        ys.VarS(ey[si] - qcy);
                        break;
                    case 'a':
                        {
                            var fA = (int)(v[a + 3] / Numbers.Pow10[es]);
                            var fS = (int)(v[a + 4] / Numbers.Pow10[es]);
                            var px0 = cx;
                            var py0 = cy;
                            cx = bx + v[a + 5];
                            cy = by + v[a + 6];
                            //  Arcs near a half ellipse are sensitive to small changes: choose the quantized radii that keep the center and the radii closest
                            var sc = Math.Pow(10, -es);
                            var rot = nums[a + 2].M * Math.Pow(10, -nums[a + 2].D);
                            var org = ArcCenter(px0 * sc, py0 * sc, cx * sc, cy * sc, Math.Abs(v[a] * sc), Math.Abs(v[a + 1] * sc), rot, fA, fS);
                            var qx1 = quant.ToDouble(qcx);
                            var qy1 = quant.ToDouble(qcy);
                            var qx2 = quant.ToDouble(Q(cx));
                            var qy2 = quant.ToDouble(Q(cy));
                            var rx0 = Q(v[a]);
                            var ry0 = Q(v[a + 1]);
                            long brx = rx0, bry = ry0;
                            if (org.Valid)
                            {
                                double bestErr = double.MaxValue;
                                bool same = v[a] == v[a + 1];
                                for (int i = -3; i <= 3; ++i)
                                {
                                    for (int j = -3; j <= 3; ++j)
                                    {
                                        if (same && (j != i))
                                            continue;
                                        var crx = rx0 + i;
                                        var cry = ry0 + j;
                                        var c2 = ArcCenter(qx1, qy1, qx2, qy2, Math.Abs(quant.ToDouble(crx)), Math.Abs(quant.ToDouble(cry)), rot, fA, fS);
                                        if (!c2.Valid)
                                            continue;
                                        var err = Math.Abs(c2.Cx - org.Cx) + Math.Abs(c2.Cy - org.Cy) + Math.Abs(c2.Rx - org.Rx) + Math.Abs(c2.Ry - org.Ry) + 1e-9 * (Math.Abs(i) + Math.Abs(j));
                                        if (err < bestErr)
                                        {
                                            bestErr = err;
                                            brx = crx;
                                            bry = cry;
                                        }
                                    }
                                }
                            }
                            //  Equal radii are a flag
                            var sameR = brx == bry;
                            os.VarS(brx);
                            if (!sameR)
                                os.VarS(bry);
                            //  The rotation (degrees) exactly, zero is a flag
                            var zeroRot = nums[a + 2].M == 0;
                            if (!zeroRot)
                                TemplateCodec.WriteNum(st, S.Num, nums[a + 2].M, nums[a + 2].D);
                            fs.Byte(fA | (fS << 1) | (zeroRot ? 4 : 0) | (sameR ? 8 : 0));
                            EndX(c).VarS(Q(cx) - qcx);
                            EndY(c).VarS(Q(cy) - qcy);
                        }
                        break;
                    default:
                        {
                            //  Control points then the end point (the control point of the end of a cubic curve relative to the end point)
                            var n = s.Count;
                            var endRel = ((c | 0x20) == 'c') || ((c | 0x20) == 's') ? n - 4 : -1;
                            for (int k = 0; k < n - 2; k += 2)
                            {
                                if (k == endRel)
                                    continue;
                                //  The first control point of a cubic curve after a cubic curve: relative to the reflection of the previous control point
                                long rx = qcx, ry = qcy;
                                if ((k == 0) && pValid && ((c | 0x20) == 'c'))
                                {
                                    rx = 2 * qcx - pc2x;
                                    ry = 2 * qcy - pc2y;
                                }
                                var ddx = Numbers.RoundDiv(Q(bx + v[a + k]) - rx, 1L << cs);
                                var ddy = Numbers.RoundDiv(Q(by + v[a + k + 1]) - ry, 1L << cs);
                                cxs.VarS(ddx);
                                cys.VarS(ddy);
                                rec[k] = rx + (ddx << cs);
                                rec[k + 1] = ry + (ddy << cs);
                            }
                            cx = bx + v[a + n - 2];
                            cy = by + v[a + n - 1];
                            EndX(c).VarS(Q(cx) - qcx);
                            EndY(c).VarS(Q(cy) - qcy);
                            if (endRel >= 0)
                            {
                                var ddx = Numbers.RoundDiv(Q(bx + v[a + endRel]) - Q(cx), 1L << cs);
                                var ddy = Numbers.RoundDiv(Q(by + v[a + endRel + 1]) - Q(cy), 1L << cs);
                                cxs.VarS(ddx);
                                cys.VarS(ddy);
                                rec[endRel] = Q(cx) + (ddx << cs);
                                rec[endRel + 1] = Q(cy) + (ddy << cs);
                            }
                            if (((c | 0x20) == 'c') || ((c | 0x20) == 's'))
                            {
                                //  The control point as the decoder has it
                                pc2x = rec[n - 4];
                                pc2y = rec[n - 3];
                                cubic = true;
                            }
                            if ((c | 0x20) == 'm')
                            {
                                sx = cx;
                                sy = cy;
                            }
                        }
                        break;
                }
                qx = ex[si];
                qy = ey[si];
                if ((c | 0x20) != 'z')
                    hist.Add(qx, qy);
                pValid = cubic;
                cubic = false;
            }
            cmdS.Byte(0);
            return true;
        }

        /// <summary>
        /// Decode a path, null if it was stored as text
        /// </summary>
        /// <param name="st">The streams</param>
        /// <param name="state">The point histories of the copies</param>
        /// <param name="ctrlShift">Control points are stored with a step of 2^ctrlShift quantization steps</param>
        public static String Decode(InStream[] st, PathState state, int ctrlShift)
        {
            var hdr = st[(int)S.PathHdr];
            var kind = hdr.Int();
            if (kind == 0)
                return null;
            var quant = Quant.Read(kind, hdr);
            var hist = state.Get(quant);
            var copyS = st[(int)S.Copy];
            var cs = quant.Targeted ? ctrlShift : 0;
            long pc2x = 0, pc2y = 0;
            bool pValid = false, cubic = false;
            var cmdS = st[(int)S.Cmd];
            var xs = st[(int)S.X];
            var ys = st[(int)S.Y];
            var cxs = st[(int)S.CX];
            var cys = cxs;
            var cex = st[(int)S.EX];
            var cey = cex;
            InStream EndX(Char cc) => IsCurve(cc) ? cex : xs;
            InStream EndY(Char cc) => IsCurve(cc) ? cey : ys;
            var os = st[(int)S.Other];
            var fs = st[(int)S.Flags];
            var sb = new StringBuilder(256);
            long cx = 0, cy = 0, sx = 0, sy = 0;
            Char prev = (Char)0;
            Span<long> tmp = stackalloc long[8];
            for (; ; )
            {
                var cb = cmdS.Byte();
                if (cb == 0)
                    break;
                if ((cb >= CopyForward) && (cb <= CopyNextReverse))
                {
                    int j, len, step;
                    if (cb <= CopyReverse)
                    {
                        j = hist.Points.Count - copyS.Int();
                        len = copyS.Int() + MinCopy;
                        step = cb == CopyForward ? 1 : -1;
                    }
                    else
                    {
                        var rank = copyS.Int();
                        len = copyS.Int() + MinNextCopy;
                        step = cb == CopyNextForward ? 1 : -1;
                        j = hist.Occurrence(cx, cy, rank) + step;
                    }
                    var count = hist.Points.Count;
                    var jEnd = j + (long)(len - 1) * step;
                    if ((len < 0) || (j < 0) || (j >= count) || (jEnd < 0) || (jEnd >= count))
                        throw new InvalidDataException("Bad point copy");
                    //  Every copy may double the history: a limit for damaged data
                    if (count + (long)len > PointHistory.MaxPoints)
                        throw new InvalidDataException("Too many path points");
                    if (prev != 'L')
                        sb.Append('L');
                    else
                        sb.Append(' ');
                    prev = 'L';
                    for (int k = 0; k < len; ++k)
                    {
                        var p = hist.Points[j + k * step];
                        if ((k > 0) && (p.X >= 0))
                            sb.Append(' ');
                        quant.Format(sb, p.X);
                        if (p.Y >= 0)
                            sb.Append(' ');
                        quant.Format(sb, p.Y);
                        hist.Add(p.X, p.Y);
                        cx = p.X;
                        cy = p.Y;
                    }
                    pValid = false;
                    continue;
                }
                var c = (Char)cb;
                var n = Tables.ArgCount(c);
                if (n < 0)
                    throw new InvalidDataException("Bad path command " + cb);
                bool rel = Char.IsLower(c);
                if ((c != prev) || (c == 'M') || (c == 'm'))
                    sb.Append(c);
                else
                    sb.Append(' ');
                prev = c;
                //  Values are written relative to the current point for relative commands
                long bx = rel ? cx : 0;
                long by = rel ? cy : 0;
                bool first = true;
                void Num(StringBuilder b, long val, ref bool f)
                {
                    if ((!f) && (val >= 0))
                        b.Append(' ');
                    f = false;
                    quant.Format(b, val);
                }
                switch (c | 0x20)
                {
                    case 'z':
                        cx = sx;
                        cy = sy;
                        break;
                    case 'h':
                        cx += xs.VarS();
                        Num(sb, cx - bx, ref first);
                        break;
                    case 'v':
                        cy += ys.VarS();
                        Num(sb, cy - by, ref first);
                        break;
                    case 'a':
                        {
                            var f = fs.Byte();
                            var arx = os.VarS();
                            Num(sb, arx, ref first);
                            Num(sb, (f & 8) != 0 ? arx : os.VarS(), ref first);
                            long rm = 0;
                            int rd = 0;
                            if ((f & 4) == 0)
                                (rm, rd) = TemplateCodec.ReadNum(st, S.Num);
                            sb.Append(' ');
                            TemplateCodec.FormatExact(sb, rm, rd);
                            sb.Append(' ').Append((Char)('0' + (f & 1))).Append(' ').Append((Char)('0' + ((f >> 1) & 1)));
                            cx += EndX(c).VarS();
                            cy += EndY(c).VarS();
                            first = true;
                            sb.Append(' ');
                            Num(sb, cx - bx, ref first);
                            Num(sb, cy - by, ref first);
                        }
                        break;
                    default:
                        {
                            var qcx = cx;
                            var qcy = cy;
                            var endRel = ((c | 0x20) == 'c') || ((c | 0x20) == 's') ? n - 4 : -1;
                            for (int k = 0; k < n - 2; k += 2)
                            {
                                if (k == endRel)
                                    continue;
                                long rx = qcx, ry = qcy;
                                if ((k == 0) && pValid && ((c | 0x20) == 'c'))
                                {
                                    rx = 2 * qcx - pc2x;
                                    ry = 2 * qcy - pc2y;
                                }
                                tmp[k] = rx + (cxs.VarS() << cs);
                                tmp[k + 1] = ry + (cys.VarS() << cs);
                            }
                            cx += EndX(c).VarS();
                            cy += EndY(c).VarS();
                            if (endRel >= 0)
                            {
                                tmp[endRel] = cx + (cxs.VarS() << cs);
                                tmp[endRel + 1] = cy + (cys.VarS() << cs);
                            }
                            for (int k = 0; k < n - 2; k += 2)
                            {
                                Num(sb, tmp[k] - bx, ref first);
                                Num(sb, tmp[k + 1] - by, ref first);
                            }
                            if (((c | 0x20) == 'c') || ((c | 0x20) == 's'))
                            {
                                pc2x = tmp[n - 4];
                                pc2y = tmp[n - 3];
                                cubic = true;
                            }
                            Num(sb, cx - bx, ref first);
                            Num(sb, cy - by, ref first);
                            if ((c | 0x20) == 'm')
                            {
                                sx = cx;
                                sy = cy;
                            }
                        }
                        break;
                }
                if ((c | 0x20) != 'z')
                    hist.Add(cx, cy);
                pValid = cubic;
                cubic = false;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Encode the points of a polygon or polyline, false if they can't be encoded (nothing is written, they are stored as text)
        /// </summary>
        public static bool TryEncodePoints(String d, QuantSpec spec, OutStream[] st)
        {
            var nums = new List<(long M, int D)>();
            int i = 0;
            var l = d.Length;
            for (; ; )
            {
                while ((i < l) && (Char.IsWhiteSpace(d[i]) || (d[i] == ',')))
                    ++i;
                if (i >= l)
                    break;
                if (!Numbers.TryParse(d, ref i, out var m, out var dd))
                    return false;
                nums.Add((m, dd));
            }
            if ((nums.Count & 1) != 0)
                return false;
            int es = 0;
            foreach (var (_, dd) in nums)
                es = Math.Max(es, dd);
            if (es > 12)
                return false;
            var vals = new long[nums.Count];
            for (int k = 0; k < vals.Length; ++k)
            {
                if (!Numbers.TryScale(nums[k].M, nums[k].D, es, out vals[k]))
                    return false;
            }
            var quant = Quant.Choose(es, spec);
            var hdr = st[(int)S.PathHdr];
            quant.Write(hdr);
            hdr.VarU((ulong)(nums.Count >> 1));
            long px = 0, py = 0;
            for (int k = 0; k < vals.Length; k += 2)
            {
                var x = quant.Q(vals[k]);
                var y = quant.Q(vals[k + 1]);
                st[(int)S.X].VarS(x - px);
                st[(int)S.Y].VarS(y - py);
                px = x;
                py = y;
            }
            return true;
        }

        /// <summary>
        /// Decode the points of a polygon or polyline, null if they were stored as text
        /// </summary>
        public static String DecodePoints(InStream[] st)
        {
            var hdr = st[(int)S.PathHdr];
            var kind = hdr.Int();
            if (kind == 0)
                return null;
            var quant = Quant.Read(kind, hdr);
            var count = hdr.Int();
            var sb = new StringBuilder(Math.Min(count, 1 << 16) * 10);
            long x = 0, y = 0;
            for (int k = 0; k < count; ++k)
            {
                x += st[(int)S.X].VarS();
                y += st[(int)S.Y].VarS();
                if (k > 0)
                    sb.Append(' ');
                quant.Format(sb, x);
                sb.Append(',');
                quant.Format(sb, y);
            }
            return sb.ToString();
        }
    }
}
