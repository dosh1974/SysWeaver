using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using WaterTrans.GlyphLoader;

namespace SysWeaver.Media
{

    /// <summary>
    /// The shape of a corner, used by <see cref="SvgPath.GetFancyRect(double, double, SvgCornerShape, SvgCornerShape, SvgCornerShape, SvgCornerShape, int, double, double)"/>
    /// </summary>
    public class SvgCornerShape
    {
        /// <summary>
        /// Create a corner shape with the same horizontal and vertical radius
        /// </summary>
        /// <param name="rad">The radius</param>
        /// <param name="exp">The shape: 1 = Rounded, 0 = Line (bevel), -1 = Scooped (values in between blends the quadratic control point)</param>
        public SvgCornerShape(double rad, double exp = 1)
        {
            RadX = rad;
            RadY = rad;
            Exp = exp;
        }

        /// <summary>
        /// Create a corner shape
        /// </summary>
        /// <param name="radX">The horizontal radius</param>
        /// <param name="radY">The vertical radius</param>
        /// <param name="exp">The shape: 1 = Rounded, 0 = Line (bevel), -1 = Scooped (values in between blends the quadratic control point)</param>
        public SvgCornerShape(double radX, double radY, double exp)
        {
            RadX = radX;
            RadY = radY;
            Exp = exp;
        }

        /// <summary>
        /// The horizontal radius (negative values are treated as zero)
        /// </summary>
        public double RadX;
        /// <summary>
        /// The vertical radius (negative values are treated as zero)
        /// </summary>
        public double RadY;
        /// <summary>
        /// The shape: 1 = Rounded, 0 = Line (bevel), -1 = Scooped
        /// </summary>
        public double Exp; // 0 = Line, 1 = Rounded, -1 = Scooped
    }

    /// <summary>
    /// SVG path helpers: parsing (<see cref="Process"/>), bounds, transforms, text to paths, shape generators (n-gons, rounded / fancy rectangles) and extrusion.
    /// The parser supports the commands M, L, H, V, C, S, Q, T, A and Z (absolute and relative) with implicit repeats; numbers are parsed with the invariant culture
    /// and may have an exponent ("1e-3"), they may be separated by any white space, commas or a sign, compact numbers such as "-.5.5" and arc flags without separators ("a1 1 0 015 5") are supported.
    /// The generated paths are formatted with the invariant culture (see <see cref="SvgTools.GetFormat(int)"/>).
    /// </summary>
    public static class SvgPath
    {
        /// <summary>
        /// Update a min/max state with all points of a path (including control points of curves and the arc end points, so the bounds may be larger than the tight bounds)
        /// </summary>
        /// <param name="state">The state to update</param>
        /// <param name="svgPath">The path data</param>
        /// <exception cref="FormatException">The path contains an unsupported command or an invalid number</exception>
        public static void UpdateMinMax(SvgMinMaxState state, String svgPath)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(svgPath);
#endif//DEBUG
            //  The same null check as before (the update action was read first)
            var sink = new SvgMinMaxPoints { State = state.Update != null ? state : null };
            var tracker = new SvgPathTracker();
            var r = new SvgPathReader(PathSpan(svgPath));
            try
            {
                while (r.Read(out var c))
                    tracker.Apply(ref sink, c, r.Nums);
            }
            finally
            {
                r.Dispose();
            }
        }

        /// <summary>
        /// Add all points of a path to some bounds
        /// </summary>
        internal static void UpdateMinMax(SvgMinMaxState state, ReadOnlySpan<Char> svgPath)
        {
            var sink = new SvgMinMaxPoints { State = state };
            var tracker = new SvgPathTracker();
            var r = new SvgPathReader(svgPath);
            try
            {
                while (r.Read(out var c))
                    tracker.Apply(ref sink, c, r.Nums);
            }
            finally
            {
                r.Dispose();
            }
        }

        /// <summary>
        /// The chars of a path (a null path fails as a null string does)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ReadOnlySpan<Char> PathSpan(String path) => path.AsSpan(0, path.Length);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ThrowTooFew()
            => throw new ArgumentOutOfRangeException("index", "Index was out of range. Must be non-negative and less than the size of the collection.");

        /// <summary>
        /// A number of a command, fails like a list does if the command has too few numbers
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ref double At(Span<double> nums, int i)
        {
            if ((uint)i >= (uint)nums.Length)
                ThrowTooFew();
            return ref nums[i];
        }

        /// <summary>
        /// True if the text of a formatted number starts with a '-'
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool StartsWithMinus(double v) => double.IsNegative(v) && !double.IsNaN(v);


        /// <summary>
        /// Create the side faces of an extrusion of a path in the direction (dx, dy), one closed face per line / curve segment.
        /// Supports the absolute commands M (with implicit line to's), L, H, V, Q and Z.
        /// A Z extrudes the closing segment (from the current point back to the start of the sub path).
        /// Segments shorter than 0.000001 are skipped (ex: the closing segment of a path that ends with an explicit line to its start point).
        /// </summary>
        /// <param name="path">The path data (absolute commands only)</param>
        /// <param name="dx">The x extrusion delta</param>
        /// <param name="dy">The y extrusion delta</param>
        /// <param name="numDecimals">The maximum number of decimals in the output</param>
        /// <param name="doSort">If true the faces are sorted on the lighting value (ascending)</param>
        /// <returns>A tuple for each face with: The face path, the max projection of the segment end points on (dx, dy) and the lighting value
        /// [0, 1] (the absolute sine of the angle between the segment and the extrusion direction, 1 = perpendicular)</returns>
        /// <exception cref="ArgumentException">Both <paramref name="dx"/> and <paramref name="dy"/> are zero</exception>
        /// <exception cref="NotSupportedException">The path contains a command that is not supported</exception>
        public static Tuple<String, double, double>[] Extrude(String path, double dx, double dy, int numDecimals = 3, bool doSort = true)
        {
            //  Validates the number of decimals
            DecimalFormat.GetFormatString(numDecimals);
            var dlen = Math.Sqrt(dx * dx + dy * dy);
            if (dlen <= 0)
                throw new ArgumentException("Invalid dx or dy, the extrusion length must be greater than zero", nameof(dx));

            //  The faces: the path, the max projection and the lighting value
            var shapes = new List<Tuple<String, double, double>>();
            //  Start of the current sub path
            double sx = 0;
            double sy = 0;
            var tracker = new SvgPathTracker();
            var noPoints = new SvgNoPoints();
            var dec = numDecimals;
            var svg = new SvgTextBuilder(256);
            var r = new SvgPathReader(PathSpan(path));
            try
            {
                while (r.Read(out var cmd))
                {
                    var nums = r.Nums;
                    var nl = nums.Length;
                    var x = tracker.X;
                    var y = tracker.Y;
                    int i;
                    switch (cmd)
                    {
                        case 'L':
                            for (i = 0; i < nl; i += 2)
                            {
                                var nx = nums[i];
                                var ny = At(nums, i + 1);
                                ExtrudeLine(ref svg, shapes, x, y, nx, ny, dx, dy, dlen, dec);
                                x = nx;
                                y = ny;
                            }
                            break;
                        case 'M':
                            x = At(nums, 0);
                            y = At(nums, 1);
                            sx = x;
                            sy = y;
                            for (i = 2; i < nl; i += 2)
                            {
                                var nx = nums[i];
                                var ny = At(nums, i + 1);
                                ExtrudeLine(ref svg, shapes, x, y, nx, ny, dx, dy, dlen, dec);
                                x = nx;
                                y = ny;
                            }
                            break;
                        case 'H':
                            for (i = 0; i < nl; ++i)
                            {
                                var nx = nums[i];
                                ExtrudeLine(ref svg, shapes, x, y, nx, y, dx, dy, dlen, dec);
                                x = nx;
                            }
                            break;
                        case 'V':
                            for (i = 0; i < nl; ++i)
                            {
                                var ny = nums[i];
                                ExtrudeLine(ref svg, shapes, x, y, x, ny, dx, dy, dlen, dec);
                                y = ny;
                            }
                            break;
                        case 'Q':
                            for (i = 0; i < nl; i += 4)
                            {
                                var cx = nums[i];
                                var cy = At(nums, i + 1);
                                var nx = At(nums, i + 2);
                                var ny = At(nums, i + 3);
                                svg.Append('M');
                                svg.Append(x, dec);
                                svg.Append(' ');
                                svg.Append(y, dec);

                                svg.Append('Q');
                                svg.Append(cx, dec);
                                svg.Append(' ');
                                svg.Append(cy, dec);
                                svg.Append(' ');
                                svg.Append(nx, dec);
                                svg.Append(' ');
                                svg.Append(ny, dec);

                                svg.Append('L');
                                svg.Append(nx + dx, dec);
                                svg.Append(' ');
                                svg.Append(ny + dy, dec);

                                svg.Append('Q');
                                svg.Append(cx + dx, dec);
                                svg.Append(' ');
                                svg.Append(cy + dy, dec);
                                svg.Append(' ');
                                svg.Append(x + dx, dec);
                                svg.Append(' ');
                                svg.Append(y + dy, dec);

                                svg.Append('L');
                                svg.Append(x, dec);
                                svg.Append(' ');
                                svg.Append(y, dec);
                                svg.Append('z');
                                ExtrudeAdd(ref svg, shapes, x, y, nx, ny, dx, dy, dlen);
                                x = nx;
                                y = ny;
                            }
                            break;
                        case 'z':
                        case 'Z':
                            //  The closing segment (skipped if the current point is the start point)
                            ExtrudeLine(ref svg, shapes, x, y, sx, sy, dx, dy, dlen, dec);
                            break;
                        default:
                            throw new NotSupportedException("Unsupported command '" + cmd + "'");
                    }
                    tracker.Apply(ref noPoints, cmd, nums);
                }
            }
            finally
            {
                r.Dispose();
                svg.Dispose();
            }
            if (doSort)
                shapes.Sort(ExtrudeCompare);
            return shapes.ToArray();
        }

        /// <summary>
        /// Order the faces of an extrusion on the lighting value
        /// </summary>
        static readonly Comparison<Tuple<String, double, double>> ExtrudeCompare = static (a, b) => a.Item3.CompareTo(b.Item3);

        /// <summary>
        /// Add the face in the builder (if the segment isn't too short) and clear the builder
        /// </summary>
        static void ExtrudeAdd(ref SvgTextBuilder svg, List<Tuple<String, double, double>> shapes, double x0, double y0, double x1, double y1, double dx, double dy, double dlen)
        {
            double pMax = Double.MinValue;
            double p = x0 * dx + y0 * dy;
            if (p > pMax)
                pMax = p;
            p = x1 * dx + y1 * dy;
            if (p > pMax)
                pMax = p;

            double vx = x1 - x0;
            double vy = y1 - y0;
            double len = Math.Sqrt(vx * vx + vy * vy);
            if (len >= 0.000001)
            {
                var nx = -vy;
                var ny = vx;
                var d = nx * dx + ny * dy;
                if (len > 0)
                {
                    d /= (len * dlen);
                    if (d < 0)
                        d = -d;
                }
                shapes.Add(Tuple.Create(svg.ToString(), pMax, d));
            }
            svg.Clear();
        }

        /// <summary>
        /// The face of a line segment
        /// </summary>
        static void ExtrudeLine(ref SvgTextBuilder svg, List<Tuple<String, double, double>> shapes, double x, double y, double nx, double ny, double dx, double dy, double dlen, int dec)
        {
            svg.Append('M');
            svg.Append(x, dec);
            svg.Append(' ');
            svg.Append(y, dec);
            svg.Append('L');
            svg.Append(nx, dec);
            svg.Append(' ');
            svg.Append(ny, dec);
            svg.Append(' ');
            svg.Append(nx + dx, dec);
            svg.Append(' ');
            svg.Append(ny + dy, dec);
            svg.Append(' ');
            svg.Append(x + dx, dec);
            svg.Append(' ');
            svg.Append(y + dy, dec);
            svg.Append(' ');
            svg.Append(x, dec);
            svg.Append(' ');
            svg.Append(y, dec);
            svg.Append('z');
            ExtrudeAdd(ref svg, shapes, x, y, nx, ny, dx, dy, dlen);
        }

        /// <summary>
        /// Parse a path and perform some actions on all points and / or commands.
        /// For every command letter, <paramref name="onCommand"/> is called once (with all numbers, implicit repeats included), then <paramref name="onPoint"/> is called for each point of the command.
        /// A close path (Z / z) moves the current point back to the start of the sub path.
        /// Numbers before the first command are ignored.
        /// Numbers follow the svg path grammar: an optional sign, digits, an optional '.' with digits and an optional exponent ("1e-3");
        /// they are separated by any white space, ',' or the start of the next number ("1-2+3.5.5" is 1, -2, 3.5 and .5).
        /// The large-arc-flag and sweep-flag of arcs may be written as single chars without a separator ("a5 5 0 0110 10").
        /// </summary>
        /// <param name="path">The path data</param>
        /// <param name="onPoint">Called with the absolute coordinates of every end point and of the explicit control points of C, S and Q (not for arc radii), may be null</param>
        /// <param name="onCommand">Called with the current (absolute) point before the command, the command char and the numbers of the command.
        /// The numbers may be modified in place by the callback, the current point tracking (and <paramref name="onPoint"/>) then uses the modified values. May be null</param>
        /// <exception cref="FormatException">The path contains an unsupported command or an invalid number</exception>
        /// <exception cref="ArgumentOutOfRangeException">A command has too few numbers</exception>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null (DEBUG builds only)</exception>
        public static void Process(String path, Action<double, double> onPoint, Action<double, double, Char, IList<double>> onCommand = null)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(path);
#endif//DEBUG
            var tracker = new SvgPathTracker();
            var r = new SvgPathReader(PathSpan(path));
            try
            {
                if (onCommand == null)
                {
                    if (onPoint == null)
                    {
                        //  Only validates the path
                        var none = new SvgNoPoints();
                        while (r.Read(out var c))
                            tracker.Apply(ref none, c, r.Nums);
                        return;
                    }
                    var points = new SvgDelegatePoints { OnPoint = onPoint };
                    while (r.Read(out var c))
                        tracker.Apply(ref points, c, r.Nums);
                    return;
                }
                //  The callback gets the numbers as a list (it may modify them, the current point then follows the modified values)
                var nums = new List<double>();
                var sink = new SvgDelegatePoints { OnPoint = onPoint ?? NoPoint };
                while (r.Read(out var c))
                {
                    var src = r.Nums;
                    CollectionsMarshal.SetCount(nums, src.Length);
                    src.CopyTo(CollectionsMarshal.AsSpan(nums));
                    onCommand(tracker.X, tracker.Y, c, nums);
                    tracker.Apply(ref sink, c, CollectionsMarshal.AsSpan(nums));
                }
            }
            finally
            {
                r.Dispose();
            }
        }

        static readonly Action<double, double> NoPoint = static (x, y) => { };


        /// <summary>
        /// Get min/max for some paths (all points of all paths, see <see cref="UpdateMinMax(SvgMinMaxState, string)"/>)
        /// </summary>
        /// <param name="paths">The paths</param>
        /// <returns>A new min/max state (<see cref="SvgMinMaxState.IsEmpty"/> is true if there are no points)</returns>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static SvgMinMaxState GetMinMaxForPaths(IList<String> paths)
        {
            var mm = new SvgMinMaxState();
            var gl = paths.Count;
            if (gl <= 0)
                return mm;
            var sink = new SvgMinMaxPoints { State = mm };
            var r = new SvgPathReader(default);
            try
            {
                for (int i = 0; i < gl; ++i)
                {
                    var tracker = new SvgPathTracker();
                    r.Reset(PathSpan(paths[i]));
                    while (r.Read(out var c))
                        tracker.Apply(ref sink, c, r.Nums);
                }
            }
            finally
            {
                r.Dispose();
            }
            return mm;
        }

        /// <summary>
        /// Scale and then translate paths in place: x' = x * scaleX + offsetX, y' = y * scaleY + offsetY.
        /// Relative coordinates (lower case commands) are only scaled, except the first pair of a relative 'm' that starts a path (it's absolute, as in the svg spec).
        /// Arcs are transformed exactly: the radii and the x-axis-rotation describe the transformed ellipse (for a non-uniform scale of a rotated ellipse the radii and the rotation change)
        /// and the sweep flag is flipped if the transform mirrors (scaleX * scaleY &lt; 0).
        /// The paths are reformatted (numbers separated by a single space, implicit repeats are kept).
        /// </summary>
        /// <param name="paths">The paths to transform (replaced in the list)</param>
        /// <param name="scaleX">The x scale</param>
        /// <param name="scaleY">The y scale</param>
        /// <param name="offsetX">The x offset (added after scaling)</param>
        /// <param name="offsetY">The y offset (added after scaling)</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void TransformPaths(IList<String> paths, double scaleX, double scaleY, double offsetX, double offsetY, int maxDecimals = 4)
        {
            var gl = paths.Count;
            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            var noPoints = new SvgNoPoints();
            var b = new SvgTextBuilder(1024);
            var r = new SvgPathReader(default);
            try
            {
                for (int pi = 0; pi < gl; ++pi)
                {
                    b.Clear();
                    bool isFirst = true;
                    var tracker = new SvgPathTracker();
                    r.Reset(PathSpan(paths[pi]));
                    while (r.Read(out var code))
                    {
                        var nums = r.Nums;
                        var c = nums.Length;
                        var isRel = Char.IsLower(code);
                        //  The first pair of a relative move to that starts a path is absolute
                        var absFirst = isFirst && (code == 'm');
                        isFirst = false;
                        switch (code)
                        {
                            case 'h':
                                for (int i = 0; i < c; ++i)
                                    nums[i] *= scaleX;
                                break;
                            case 'H':
                                for (int i = 0; i < c; ++i)
                                    nums[i] = nums[i] * scaleX + offsetX;
                                break;
                            case 'v':
                                for (int i = 0; i < c; ++i)
                                    nums[i] *= scaleY;
                                break;
                            case 'V':
                                for (int i = 0; i < c; ++i)
                                    nums[i] = nums[i] * scaleY + offsetY;
                                break;
                            case 'a':
                                for (int i = 0; i < c; i += 7)
                                {
                                    TransformArc(nums, i, scaleX, scaleY);
                                    nums[i + 5] *= scaleX;
                                    nums[i + 6] *= scaleY;
                                }
                                break;
                            case 'A':
                                for (int i = 0; i < c; i += 7)
                                {
                                    TransformArc(nums, i, scaleX, scaleY);
                                    nums[i + 5] = nums[i + 5] * scaleX + offsetX;
                                    nums[i + 6] = nums[i + 6] * scaleY + offsetY;
                                }
                                break;
                            case 'm':
                            case 'l':
                            case 'c':
                            case 'q':
                            case 's':
                            case 't':
                                {
                                    int i = 0;
                                    if (absFirst && (c > 0))
                                    {
                                        nums[0] = nums[0] * scaleX + offsetX;
                                        ref var y0 = ref At(nums, 1);
                                        y0 = y0 * scaleY + offsetY;
                                        i = 2;
                                    }
                                    for (; i < c; i += 2)
                                    {
                                        nums[i] *= scaleX;
                                        At(nums, i + 1) *= scaleY;
                                    }
                                }
                                break;
                            case 'M':
                            case 'L':
                            case 'C':
                            case 'Q':
                            case 'S':
                            case 'T':
                                for (int i = 0; i < c; i += 2)
                                {
                                    nums[i] = nums[i] * scaleX + offsetX;
                                    ref var y = ref At(nums, i + 1);
                                    y = y * scaleY + offsetY;
                                }
                                break;
                            default:
                                break;
                        }
                        b.Append(code);
                        for (int i = 0; i < c; ++i)
                        {
                            if (i != 0)
                                b.Append(' ');
                            b.Append(nums[i], maxDecimals);
                        }
                        tracker.Apply(ref noPoints, code, nums);
                    }
                    paths[pi] = b.ToString();
                }
            }
            finally
            {
                r.Dispose();
                b.Dispose();
            }
        }

        /// <summary>
        /// Transform the radii, x-axis-rotation and sweep flag of an arc (at offset o in nums) by a scale
        /// </summary>
        static void TransformArc(Span<double> nums, int o, double scaleX, double scaleY)
        {
            //  An arc has 7 numbers
            if ((nums.Length - o) < 7)
                ThrowTooFew();
            var rx = Math.Abs(nums[o]);
            var ry = Math.Abs(nums[o + 1]);
            var phiDeg = nums[o + 2];
            var mirror = (scaleX * scaleY) < 0;
            //  A mirror reverses the direction of the arc
            if (mirror)
                nums[o + 4] = nums[o + 4] != 0 ? 0 : 1;
            var ax = Math.Abs(scaleX);
            if (ax == Math.Abs(scaleY))
            {
                //  Uniform: the radii are scaled, a mirror negates the rotation
                nums[o] = rx * ax;
                nums[o + 1] = ry * ax;
                if (mirror && (phiDeg != 0))
                    nums[o + 2] = -phiDeg;
                return;
            }
            //  The ellipse is the unit circle transformed by M = Scale * Rotate(phi) * Scale(rx, ry) = [a b; c d],
            //  the axes of the transformed ellipse are the eigen vectors of M * transpose(M) = [p q; q r] (the radii are the square roots of the eigen values)
            var phi = phiDeg * (Math.PI / 180.0);
            var cos = Math.Cos(phi);
            var sin = Math.Sin(phi);
            var a = scaleX * cos * rx;
            var b = -scaleX * sin * ry;
            var c = scaleY * sin * rx;
            var d = scaleY * cos * ry;
            var p = a * a + b * b;
            var q = a * c + b * d;
            var r = c * c + d * d;
            var h = 0.5 * (p + r);
            var k = Math.Sqrt(0.25 * (p - r) * (p - r) + q * q);
            var l1 = h + k;
            var l2 = Math.Max(0, h - k);
            //  The direction of the axis with the eigen value l1
            var theta = 0.5 * Math.Atan2(2.0 * q, p - r);
            //  Keep rx on the axis closest to the transformed x-axis of the original ellipse
            var alpha = Math.Atan2(scaleY * sin, scaleX * cos);
            double newPhi, newRx, newRy;
            if (Math.Abs(Math.IEEERemainder(theta - alpha, Math.PI)) <= (Math.PI * 0.25))
            {
                newPhi = theta;
                newRx = Math.Sqrt(l1);
                newRy = Math.Sqrt(l2);
            }
            else
            {
                newPhi = theta + Math.PI * 0.5;
                newRx = Math.Sqrt(l2);
                newRy = Math.Sqrt(l1);
            }
            //  An ellipse is the same when rotated by 180 degrees, use the angle closest to the original
            newPhi = newPhi * (180.0 / Math.PI);
            newPhi = phiDeg + Math.IEEERemainder(newPhi - phiDeg, 180.0);
            //  Avoid "-0" (and rounding noise) in the output
            if (Math.Abs(newPhi) < 1e-9)
                newPhi = 0;
            nums[o] = newRx;
            nums[o + 1] = newRy;
            nums[o + 2] = newPhi;
        }

        /// <summary>
        /// Convert an svg arc (endpoint parameterization) to cubic bezier segments (at most 90 degrees each), see https://www.w3.org/TR/SVG/implnote.html#ArcImplementationNotes.
        /// Six numbers (control point 1, control point 2 and end point) are added per segment.
        /// Nothing is added if the end points are equal, a straight line (as one cubic) is added if a radius is zero.
        /// </summary>
        static void ArcToCubics(List<double> output, double x1, double y1, double rx, double ry, double phiDeg, bool largeArc, bool sweep, double x2, double y2)
        {
            if ((x1 == x2) && (y1 == y2))
                return;
            rx = Math.Abs(rx);
            ry = Math.Abs(ry);
            if ((rx == 0) || (ry == 0))
            {
                var tdx = (x2 - x1) * (1.0 / 3.0);
                var tdy = (y2 - y1) * (1.0 / 3.0);
                output.Add(x1 + tdx);
                output.Add(y1 + tdy);
                output.Add(x2 - tdx);
                output.Add(y2 - tdy);
                output.Add(x2);
                output.Add(y2);
                return;
            }
            var phi = phiDeg * (Math.PI / 180.0);
            var cos = Math.Cos(phi);
            var sin = Math.Sin(phi);
            //  Step 1: the start point in the ellipse coordinate system (centered between the end points)
            var hx = 0.5 * (x1 - x2);
            var hy = 0.5 * (y1 - y2);
            var x1p = cos * hx + sin * hy;
            var y1p = -sin * hx + cos * hy;
            //  Too small radii are scaled up
            var lambda = (x1p * x1p) / (rx * rx) + (y1p * y1p) / (ry * ry);
            if (lambda > 1)
            {
                var ls = Math.Sqrt(lambda);
                rx *= ls;
                ry *= ls;
            }
            //  Step 2: the center in the ellipse coordinate system
            var rx2 = rx * rx;
            var ry2 = ry * ry;
            var den = rx2 * y1p * y1p + ry2 * x1p * x1p;
            var num = rx2 * ry2 - den;
            var coef = den > 0 ? Math.Sqrt(Math.Max(0, num / den)) : 0;
            if (largeArc == sweep)
                coef = -coef;
            var cxp = coef * rx * y1p / ry;
            var cyp = -coef * ry * x1p / rx;
            //  Step 3: the center
            var cx = cos * cxp - sin * cyp + 0.5 * (x1 + x2);
            var cy = sin * cxp + cos * cyp + 0.5 * (y1 + y2);
            //  Step 4: the start angle and the sweep angle
            var t1 = Math.Atan2((y1p - cyp) / ry, (x1p - cxp) / rx);
            var t2 = Math.Atan2((-y1p - cyp) / ry, (-x1p - cxp) / rx);
            var dt = t2 - t1;
            if (sweep && (dt < 0))
                dt += 2.0 * Math.PI;
            else if ((!sweep) && (dt > 0))
                dt -= 2.0 * Math.PI;
            //  The segments
            var n = Math.Max(1, (int)Math.Ceiling(Math.Abs(dt) / (Math.PI * 0.5) - 1e-9));
            var st = dt / n;
            var kk = (4.0 / 3.0) * Math.Tan(st * 0.25);
            var t = t1;
            var ct = Math.Cos(t);
            var stt = Math.Sin(t);
            var px = x1;
            var py = y1;
            for (int i = 1; i <= n; ++i)
            {
                //  The derivative at the start of the segment
                var dx0 = -rx * cos * stt - ry * sin * ct;
                var dy0 = -rx * sin * stt + ry * cos * ct;
                t = t1 + st * i;
                ct = Math.Cos(t);
                stt = Math.Sin(t);
                double ex, ey;
                if (i == n)
                {
                    ex = x2;
                    ey = y2;
                }
                else
                {
                    ex = cx + rx * cos * ct - ry * sin * stt;
                    ey = cy + rx * sin * ct + ry * cos * stt;
                }
                //  The derivative at the end of the segment
                var dx1 = -rx * cos * stt - ry * sin * ct;
                var dy1 = -rx * sin * stt + ry * cos * ct;
                output.Add(px + kk * dx0);
                output.Add(py + kk * dy0);
                output.Add(ex - kk * dx1);
                output.Add(ey - kk * dy1);
                output.Add(ex);
                output.Add(ey);
                px = ex;
                py = ey;
            }
        }



        /// <summary>
        /// A mutable point, used by <see cref="ModifyAbsolutePaths"/>
        /// </summary>
        public sealed class Point
        {
            /// <summary>
            /// The x coordinate
            /// </summary>
            public double X;
            /// <summary>
            /// The y coordinate
            /// </summary>
            public double Y;
        }

        /// <summary>
        /// Apply a custom function on all points of absolute paths (in place), the paths are reformatted (numbers separated by a single space).
        /// The function is called (in path order) with the original coordinates of every end point and every control point of C, S, Q and T.
        /// H / V segments are kept if the modified end point is still axis aligned with the modified start point, else the command is written as an L.
        /// Arcs are converted to cubic beziers (at most 90 degrees per segment), the function is called for their control points and end points
        /// (so a bend or any other non-linear function bends arcs too, a degenerate arc with a zero radius becomes a straight cubic, an arc to the current point is removed).
        /// The same <see cref="Point"/> instance is reused for all calls.
        /// </summary>
        /// <param name="paths">The paths to modify (replaced in the list), may only contain absolute commands (and 'z')</param>
        /// <param name="onPoint">Called for each point, change the point to change the path</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="ArgumentException">A path contains a relative command</exception>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void ModifyAbsolutePaths(IList<String> paths, Action<Point> onPoint, int maxDecimals = 4)
        {
            var gl = paths.Count;
            Point point = new Point();
            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            //  The modified points
            List<double> temp = new List<double>();
            List<double> arcs = null;
            var noPoints = new SvgNoPoints();

            static void Modify(Point point, Action<Point> onPoint, List<double> temp, double x, double y)
            {
                point.X = x;
                point.Y = y;
                onPoint(point);
                temp.Add(point.X);
                temp.Add(point.Y);
            }

            static void Append(ref SvgTextBuilder b, List<double> temp, Char code, int start, int step, int maxDecimals)
            {
                b.Append(code);
                var t = CollectionsMarshal.AsSpan(temp);
                var c = t.Length;
                for (int i = start; i < c; i += step)
                {
                    if (i != start)
                        b.Append(' ');
                    b.Append(t[i], maxDecimals);
                }
            }

            var b = new SvgTextBuilder(1024);
            var r = new SvgPathReader(default);
            try
            {
                for (int pi = 0; pi < gl; ++pi)
                {
                    b.Clear();
                    //  The modified current point and start of the sub path
                    double ox = 0;
                    double oy = 0;
                    double osx = 0;
                    double osy = 0;
                    var tracker = new SvgPathTracker();
                    r.Reset(PathSpan(paths[pi]));
                    while (r.Read(out var code))
                    {
                        //  The nums are not modified, so px, py is the original current point
                        var nums = r.Nums;
                        var px = tracker.X;
                        var py = tracker.Y;
                        if (Char.IsLower(code) && (code != 'z'))
                            throw new ArgumentException("May only use absolute paths!", nameof(paths));
                        var c = nums.Length;
                        temp.Clear();
                        bool track = true;
                        switch (code)
                        {
                            case 'H':
                            case 'V':
                                {
                                    var isH = code == 'H';
                                    //  Still axis aligned if the other coordinate is unchanged
                                    bool aligned = true;
                                    var prev = isH ? oy : ox;
                                    for (int i = 0; i < c; ++i)
                                    {
                                        if (isH)
                                            Modify(point, onPoint, temp, nums[i], py);
                                        else
                                            Modify(point, onPoint, temp, px, nums[i]);
                                        var other = isH ? point.Y : point.X;
                                        aligned &= other == prev;
                                        prev = other;
                                    }
                                    if (aligned)
                                        Append(ref b, temp, code, isH ? 0 : 1, 2, maxDecimals);
                                    else
                                        Append(ref b, temp, 'L', 0, 1, maxDecimals);
                                }
                                break;
                            case 'A':
                                {
                                    var x = px;
                                    var y = py;
                                    arcs ??= new List<double>();
                                    arcs.Clear();
                                    for (int i = 0; i < c; i += 7)
                                    {
                                        var ex = At(nums, i + 5);
                                        var ey = At(nums, i + 6);
                                        ArcToCubics(arcs, x, y, nums[i], nums[i + 1], nums[i + 2], nums[i + 3] != 0, nums[i + 4] != 0, ex, ey);
                                        x = ex;
                                        y = ey;
                                    }
                                    var ac = arcs.Count;
                                    for (int i = 0; i < ac; i += 2)
                                        Modify(point, onPoint, temp, arcs[i], arcs[i + 1]);
                                    if (ac > 0)
                                        Append(ref b, temp, 'C', 0, 1, maxDecimals);
                                }
                                break;
                            case 'M':
                            case 'L':
                            case 'C':
                            case 'Q':
                            case 'S':
                            case 'T':
                                for (int i = 0; i < c; i += 2)
                                    Modify(point, onPoint, temp, nums[i], At(nums, i + 1));
                                Append(ref b, temp, code, 0, 1, maxDecimals);
                                if ((code == 'M') && (c >= 2))
                                {
                                    osx = temp[0];
                                    osy = temp[1];
                                }
                                break;
                            case 'z':
                            case 'Z':
                                b.Append(code);
                                ox = osx;
                                oy = osy;
                                track = false;
                                break;
                            default:
                                for (int i = 0; i < c; ++i)
                                    temp.Add(nums[i]);
                                Append(ref b, temp, code, 0, 1, maxDecimals);
                                track = false;
                                break;
                        }
                        if (track)
                        {
                            var tc = temp.Count;
                            if (tc >= 2)
                            {
                                ox = temp[tc - 2];
                                oy = temp[tc - 1];
                            }
                        }
                        tracker.Apply(ref noPoints, code, nums);
                    }
                    paths[pi] = b.ToString();
                }
            }
            finally
            {
                r.Dispose();
                b.Dispose();
            }
        }


        /// <summary>
        /// Reformat paths in place: numbers are rounded to <paramref name="maxDecimals"/> decimals and separated by a space (no space before a '-').
        /// The commands are kept as is (no conversion between relative and absolute).
        /// </summary>
        /// <param name="paths">The paths to optimize (replaced in the list)</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void OptimizePaths(IList<String> paths, int maxDecimals = 4)
        {
            var gl = paths.Count;
            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            var noPoints = new SvgNoPoints();
            var b = new SvgTextBuilder(1024);
            var r = new SvgPathReader(default);
            try
            {
                for (int pi = 0; pi < gl; ++pi)
                {
                    b.Clear();
                    var tracker = new SvgPathTracker();
                    r.Reset(PathSpan(paths[pi]));
                    while (r.Read(out var code))
                    {
                        var nums = r.Nums;
                        int c = nums.Length;
                        b.Append(code);
                        for (int i = 0; i < c; ++i)
                        {
                            var v = nums[i];
                            if ((i != 0) && !StartsWithMinus(v))
                                b.Append(' ');
                            b.Append(v, maxDecimals);
                        }
                        tracker.Apply(ref noPoints, code, nums);
                    }
                    paths[pi] = b.ToString();
                }
            }
            finally
            {
                r.Dispose();
                b.Dispose();
            }
        }

        static readonly Char[] SplitZ = "zZ".ToCharArray();

        /// <summary>
        /// Compute the approximate area of a path and the centroid of its largest region.
        /// The path is split into regions at every Z, each region is treated as a polygon of all its points (curve control points included),
        /// so a region after a Z should start with an absolute move to.
        /// </summary>
        /// <param name="x">The x coordinate of the centroid of the region with the largest area (0 if there are no regions with an area)</param>
        /// <param name="y">The y coordinate of the centroid of the region with the largest area (0 if there are no regions with an area)</param>
        /// <param name="path">The path data</param>
        /// <returns>The sum of the (absolute) areas of all regions</returns>
        /// <exception cref="FormatException">The path contains an unsupported command or an invalid number</exception>
        public static double ComputeApproxCentroid(out double x, out double y, String path)
        {
            var span = PathSpan(path);
            double maxArea = 0;
            double maxX = 0;
            double maxY = 0;
            double totArea = 0;
            var r = new SvgPathReader(default);
            try
            {
                //  Every region (the text between two Z)
                while (!span.IsEmpty)
                {
                    var e = span.IndexOfAny('z', 'Z');
                    var region = e < 0 ? span : span.Slice(0, e);
                    span = e < 0 ? default : span.Slice(e + 1);
                    if (region.IsEmpty)
                        continue;
                    var sink = new CentroidPoints();
                    var tracker = new SvgPathTracker();
                    r.Reset(region);
                    while (r.Read(out var c))
                        tracker.Apply(ref sink, c, r.Nums);
                    var area = sink.Area;
                    bool isNeg = area < 0;
                    double absArea = isNeg ? -area : area;
                    totArea += absArea;
                    if (absArea > maxArea)
                    {
                        maxArea = absArea;
                        maxX = sink.CCX / area;
                        maxY = sink.CCY / area;
                    }
                }
            }
            finally
            {
                r.Dispose();
            }
            x = maxX / 3;
            y = maxY / 3;
            return totArea * 0.5;
        }

        /// <summary>
        /// Sums the area and the centroid of a region (as a triangle fan from the first point)
        /// </summary>
        struct CentroidPoints : ISvgPointSink
        {
            int J;
            double OX, OY, PX, PY;
            public double CCX, CCY, Area;

            public void Point(double x, double y)
            {
                switch (J)
                {
                    case 0:
                        OX = x;
                        OY = y;
                        J = 1;
                        break;
                    case 1:
                        PX = x;
                        PY = y;
                        J = 2;
                        break;
                    default:
                        var ox = OX;
                        var oy = OY;
                        var px = PX;
                        var py = PY;
                        var dx0 = px - ox;
                        var dy0 = py - oy;
                        var dx1 = x - ox;
                        var dy1 = y - oy;
                        var cx = ox + px + x;
                        var cy = oy + py + y;
                        var a = dx0 * dy1 - dx1 * dy0;
                        Area += a;
                        cx *= a;
                        cy *= a;
                        CCX += cx;
                        CCY += cy;
                        PX = x;
                        PY = y;
                        break;
                }
            }
        }

        /// <summary>
        /// Collects the points of a region (x divided by the x priority, repeated points removed) and the bounds of all regions
        /// </summary>
        struct InnerPoints : ISvgPointSink
        {
            public List<double> Buf;
            public double XPrio;
            public double MinX, MinY, MaxX, MaxY;

            public void Point(double tx, double ty)
            {
                tx /= XPrio;

                if (tx < MinX)
                    MinX = tx;
                if (ty < MinY)
                    MinY = ty;

                if (tx > MaxX)
                    MaxX = tx;
                if (ty > MaxY)
                    MaxY = ty;
                var buf = Buf;
                var prev = buf.Count - 2;
                if (prev >= 0)
                {
                    var s = CollectionsMarshal.AsSpan(buf);
                    if ((tx == s[prev]) && (ty == s[prev + 1]))
                        return;
                }
                buf.Add(tx);
                buf.Add(ty);
            }
        }


        const double C = 0.70710678118;

        static readonly double[] Dirs = [
            -C, -C,     0, -1,          C, -C,
            -1, 0,                      1, 0,
            -C, C,      0, 1,           C, C,
        ];

        /// <summary>
        /// Find an approximate "pole of inaccessibility": a point inside the path that is as far as possible from the edges of the region (polygon) that contains it.
        /// The path is split into regions at every Z (each treated as a polygon of all its points), a 49x49 grid search over the bounds is refined iteratively.
        /// Useful for placing a label inside a shape.
        /// </summary>
        /// <param name="x">The x coordinate of the found point (0 if no grid point is inside the path)</param>
        /// <param name="y">The y coordinate of the found point (0 if no grid point is inside the path)</param>
        /// <param name="path">The path data</param>
        /// <param name="xPrio">The x coordinates are divided by this value during the search, a value greater than 1 makes horizontal distances count less (prefers wide areas)</param>
        /// <exception cref="FormatException">The path contains an unsupported command or an invalid number</exception>
        public static void FindInnerMostPoint(out double x, out double y, String path, double xPrio = 1)
        {
            var span = PathSpan(path);
            //  The number of regions (the non empty texts between two Z)
            int c = 0;
            for (var t = span; !t.IsEmpty;)
            {
                var e = t.IndexOfAny('z', 'Z');
                if (e != 0)
                    ++c;
                t = e < 0 ? default : t.Slice(e + 1);
            }

            //  Find bounds
            //  The edges of each region (see InnerEdge) and its y range (min, max)
            double[][] edges = new double[c][];
            double[] yRanges = new double[c * 2];
            var sink = new InnerPoints
            {
                Buf = new List<double>(),
                XPrio = xPrio,
                MinX = double.MaxValue,
                MaxX = double.MinValue,
                MinY = double.MaxValue,
                MaxY = double.MinValue,
            };
            var buf = sink.Buf;
            var r = new SvgPathReader(default);
            try
            {
                for (int i = 0; i < c;)
                {
                    var e = span.IndexOfAny('z', 'Z');
                    var region = e < 0 ? span : span.Slice(0, e);
                    span = e < 0 ? default : span.Slice(e + 1);
                    if (region.IsEmpty)
                        continue;
                    buf.Clear();
                    var tracker = new SvgPathTracker();
                    r.Reset(region);
                    while (r.Read(out var code))
                        tracker.Apply(ref sink, code, r.Nums);
                    var pl = buf.Count - 2;
                    if (pl > 0)
                    {
                        if ((buf[pl] == buf[0]) && (buf[pl + 1] == buf[1]))
                            buf.RemoveRange(pl, 2);
                    }
                    var a = CollectionsMarshal.AsSpan(buf);
                    //  A point with a y outside of [min, max) can't be inside (no edge crosses it), NaN never skips
                    double lo = double.PositiveInfinity;
                    double hi = double.NegativeInfinity;
                    for (int k = 1; k < a.Length; k += 2)
                    {
                        var v = a[k];
                        if (double.IsNaN(v))
                        {
                            lo = double.NegativeInfinity;
                            hi = double.PositiveInfinity;
                            break;
                        }
                        if (v < lo)
                            lo = v;
                        if (v > hi)
                            hi = v;
                    }
                    yRanges[i * 2] = lo;
                    yRanges[i * 2 + 1] = hi;
                    //  The edges, from the previous point (the last point for the first edge) to each point.
                    //  One block per value (see InnerEdge), each padded with NaN (an edge that nothing crosses and that is never the closest) to whole vectors
                    var pc = a.Length;
                    var w = Vector<double>.Count;
                    var en = ((pc >> 1) + w - 1) & ~(w - 1);
                    var ed = new double[en * InnerEdge];
                    ed.AsSpan().Fill(double.NaN);
                    if (pc >= 2)
                    {
                        var prevx = a[pc - 2];
                        var prevy = a[pc - 1];
                        for (int k = 0, o = 0; k < pc; k += 2, ++o)
                        {
                            var tx = a[k];
                            var ty = a[k + 1];
                            var lx = tx - prevx;
                            var ly = ty - prevy;
                            ed[o] = tx;
                            ed[o + en] = ty;
                            ed[o + en * 2] = prevx;
                            ed[o + en * 3] = prevy;
                            ed[o + en * 4] = lx;
                            ed[o + en * 5] = ly;
                            ed[o + en * 6] = lx * lx + ly * ly;
                            //  Used by the inside test
                            ed[o + en * 7] = prevx - tx;
                            ed[o + en * 8] = prevy - ty;
                            prevx = tx;
                            prevy = ty;
                        }
                    }
                    edges[i] = ed;
                    ++i;
                }
            }
            finally
            {
                r.Dispose();
            }
            double minX = sink.MinX;
            double maxX = sink.MaxX;
            double minY = sink.MinY;
            double maxY = sink.MaxY;

            //  The squared distance to the closest edge of the regions that the point is inside, -1 if it's not inside any region
            //  Some edges at a time (vectors): the same operations in the same order per edge as one edge at a time, so the result is exactly the same
            static double MinDist(double px, double py, double[][] edges, double[] yRanges)
            {
                bool isInside = false;
                var w = Vector<double>.Count;
                var vpx = new Vector<double>(px);
                var vpy = new Vector<double>(py);
                var vm = new Vector<double>(double.MaxValue);
                for (int j = 0; j < edges.Length; ++j)
                {
                    if ((py < yRanges[j * 2]) || (py >= yRanges[j * 2 + 1]))
                        continue;
                    var pp = edges[j];
                    var n = pp.Length / InnerEdge;
                    if (n <= 0)
                        continue;
                    ref double e = ref MemoryMarshal.GetArrayDataReference(pp);
                    //  Inside if a ray crosses an odd number of edges
                    var crossings = Vector<long>.Zero;
                    for (int i = 0; i < n; i += w)
                    {
                        var ty = Vector.LoadUnsafe(ref e, (nuint)(i + n));
                        var straddle = Vector.GreaterThan(ty, vpy) ^ Vector.GreaterThan(Vector.LoadUnsafe(ref e, (nuint)(i + n * 3)), vpy);
                        if (straddle == Vector<long>.Zero)
                            continue;
                        var cross = Vector.LoadUnsafe(ref e, (nuint)(i + n * 7)) * (vpy - ty) / Vector.LoadUnsafe(ref e, (nuint)(i + n * 8)) + Vector.LoadUnsafe(ref e, (nuint)i);
                        crossings ^= straddle & Vector.LessThan(vpx, cross);
                    }
                    //  Each crossing is -1
                    if ((Vector.Sum(crossings) & 1) == 0)
                        continue;
                    isInside = true;
                    var zero = Vector<double>.Zero;
                    var one = Vector<double>.One;
                    for (int i = 0; i < n; i += w)
                    {
                        var lx = Vector.LoadUnsafe(ref e, (nuint)(i + n * 4));
                        var ly = Vector.LoadUnsafe(ref e, (nuint)(i + n * 5));
                        var dx = vpx - Vector.LoadUnsafe(ref e, (nuint)(i + n * 2));
                        var dy = vpy - Vector.LoadUnsafe(ref e, (nuint)(i + n * 3));

                        var t = (lx * dx + ly * dy) / Vector.LoadUnsafe(ref e, (nuint)(i + n * 6));
                        t = Vector.ConditionalSelect(Vector.LessThan(t, zero), zero, t);
                        t = Vector.ConditionalSelect(Vector.GreaterThan(t, one), one, t);

                        lx *= t;
                        ly *= t;
                        lx -= dx;
                        ly -= dy;
                        var dd = lx * lx + ly * ly;

                        vm = Vector.ConditionalSelect(Vector.LessThan(dd, vm), dd, vm);
                    }
                }
                if (!isInside)
                    return -1;
                double m = vm[0];
                for (int i = 1; i < w; ++i)
                {
                    var v = vm[i];
                    if (v < m)
                        m = v;
                }
                return m;
            }

        //  Try grid to find a starting point
            maxX -= minX;
            maxY -= minY;
            double best = 0;
            x = 0;
            y = 0;
            for (int xx = 1; xx < 50; ++ xx)
            {
                var tx = minX + (maxX * xx) / 50.0;
                for (int yy = 1; yy < 50; ++yy)
                {
                    var ty = minY + (maxY * yy) / 50.0;
                    var t = MinDist(tx, ty, edges, yRanges);
                    if (t > best)
                    {
                        best = t;
                        x = tx;
                        y = ty;
                    }
                }
            }
        //  Iterative refinement

            var step = Math.Max(maxX, maxY) / 70.0;
            var d = Dirs;
            for (int i = 0; i < 200; ++ i, step *= 0.97)
            {
                var ox = x;
                var oy = y;
                for (int j = 0; j < 16; j += 2)
                {
                    var tx = ox + step * d[j];
                    var ty = oy + step * d[j + 1];
                    double t = MinDist(tx, ty, edges, yRanges);
                    if (t > best)
                    {
                        best = t;
                        x = tx;
                        y = ty;
                    }
                }
            }


            x *= xPrio;

        }

        /// <summary>
        /// The number of values per edge of a region in <see cref="FindInnerMostPoint"/>: the point, the previous point, the delta, the squared length and the negated delta
        /// (one block per value: all x, all y, ..)
        /// </summary>
        const int InnerEdge = 9;


        /// <summary>
        /// Convert the relative commands m, l, t, h, v and z of paths to absolute commands (in place), the numbers are reformatted.
        /// </summary>
        /// <param name="paths">The paths to convert (replaced in the list)</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="NotSupportedException">A path contains a relative c, s, q or a command</exception>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void MakeAbsolute(IList<String> paths, int maxDecimals = 4)
        {
            var gl = paths.Count;
            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            var noPoints = new SvgNoPoints();

            //  A space is only needed between two numbers if the second doesn't start with a '-'
            static void WriteNum(ref SvgTextBuilder b, double val, int maxDecimals)
            {
                if (Char.IsNumber(b.Last) && !StartsWithMinus(val))
                    b.Append(' ');
                b.Append(val, maxDecimals);
            }

            var b = new SvgTextBuilder(1024);
            var r = new SvgPathReader(default);
            try
            {
                for (int pi = 0; pi < gl; ++pi)
                {
                    b.Clear();
                    var tracker = new SvgPathTracker();
                    r.Reset(PathSpan(paths[pi]));
                    while (r.Read(out var code))
                    {
                        var nums = r.Nums;
                        int c = nums.Length;
                        var x = tracker.X;
                        var y = tracker.Y;
                        if (Char.IsLower(code))
                        {
                            b.Append(code.FastToUpper());
                            switch (code)
                            {
                                case 'm':
                                case 'l':
                                case 't':
                                case 'z':
                                    for (int i = 0; i < c; i += 2)
                                    {
                                        x += nums[i];
                                        y += At(nums, i + 1);
                                        WriteNum(ref b, x, maxDecimals);
                                        WriteNum(ref b, y, maxDecimals);
                                    }
                                    break;
                                case 'h':
                                    for (int i = 0; i < c; ++i)
                                    {
                                        x += nums[i];
                                        WriteNum(ref b, x, maxDecimals);
                                    }
                                    break;
                                case 'v':
                                    for (int i = 0; i < c; ++i)
                                    {
                                        y += nums[i];
                                        WriteNum(ref b, y, maxDecimals);
                                    }
                                    break;
                                default:
                                    throw new NotSupportedException("Converting the relative command '" + code + "' to absolute is not implemented!");
                            }
                        }
                        else
                        {
                            b.Append(code);
                            for (int i = 0; i < c; ++i)
                            {
                                var v = nums[i];
                                if ((i != 0) && !StartsWithMinus(v))
                                    b.Append(' ');
                                b.Append(v, maxDecimals);
                            }
                        }
                        tracker.Apply(ref noPoints, code, nums);
                    }
                    paths[pi] = b.ToString();
                }
            }
            finally
            {
                r.Dispose();
                b.Dispose();
            }
        }


        /// <summary>
        /// Fit some path(s) within an area (in place): uniformly scaled so that the bounds (see <see cref="GetMinMaxForPaths"/>) fit, and centered in the area
        /// </summary>
        /// <param name="paths">The paths to fit (replaced in the list)</param>
        /// <param name="maxWidth">The width of the area</param>
        /// <param name="maxHeigth">The height of the area</param>
        /// <param name="offsetX">The left position of the area</param>
        /// <param name="offsetY">The top position of the area</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void FitPaths(IList<String> paths, double maxWidth, double maxHeigth, double offsetX = 0, double offsetY = 0, int maxDecimals = 4)
            =>
            FitPaths(paths, GetMinMaxForPaths(paths), maxWidth, maxHeigth, offsetX, offsetY, maxDecimals);

        /// <summary>
        /// Fit some path(s) within an area (in place): uniformly scaled so that the supplied bounds fit, and centered in the area
        /// </summary>
        /// <param name="paths">The paths to fit (replaced in the list)</param>
        /// <param name="mm">The bounds of the paths (or any other bounds to fit)</param>
        /// <param name="width">The width of the area</param>
        /// <param name="height">The height of the area</param>
        /// <param name="offsetX">The left position of the area</param>
        /// <param name="offsetY">The top position of the area</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static void FitPaths(IList<String> paths, SvgMinMaxState mm, double width, double height, double offsetX = 0, double offsetY = 0, int maxDecimals = 4)
        {
            var w = mm.Width;
            var h = mm.Height;
            var sx = width / w;
            var sy = height / h;
            var scale = Math.Min(sx, sy);
            var preX = -mm.MinX;
            var preY = -mm.MinY;
            w *= scale;
            h *= scale;
            var postX = (width - w) * 0.5 + offsetX + preX * scale;
            var postY = (height - h) * 0.5 + offsetY + preY * scale;
            TransformPaths(paths, scale, scale, postX, postY, maxDecimals);
        }

        /// <summary>
        /// Uniformly scale paths (in place) to fit within maxWidth x maxHeight and place them inside the margins.
        /// The content size gets the max size in the limiting dimension and the scaled size (rounded up) in the other, the paths are centered in it.
        /// </summary>
        /// <param name="paths">The paths to normalize (replaced in the list)</param>
        /// <param name="maxWidth">The max content width</param>
        /// <param name="maxHeigth">The max content height</param>
        /// <param name="marginTop">The top margin</param>
        /// <param name="marginRight">The right margin</param>
        /// <param name="marginBottom">The bottom margin</param>
        /// <param name="marginLeft">The left margin</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <returns>The total size (content size + margins) as (width, height)</returns>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static Tuple<double, double> NormalizeInto(IList<String> paths, double maxWidth, double maxHeigth, double marginTop = 4, double marginRight = 4, double marginBottom = 4, double marginLeft = 4, int maxDecimals = 4)
            =>
            NormalizeInto(paths, GetMinMaxForPaths(paths), maxWidth, maxHeigth, marginTop, marginRight, marginBottom, marginLeft, maxDecimals);


        /// <summary>
        /// Uniformly scale paths (in place) so that the supplied bounds fit within maxWidth x maxHeight and place them inside the margins.
        /// The content size gets the max size in the limiting dimension and the scaled size in the other, the paths are centered in it.
        /// The applied transform is x' = x * scale + postX, y' = y * scale + postY.
        /// </summary>
        /// <param name="scale">The applied scale</param>
        /// <param name="postX">The applied x offset (after scaling)</param>
        /// <param name="postY">The applied y offset (after scaling)</param>
        /// <param name="paths">The paths to normalize (replaced in the list)</param>
        /// <param name="mm">The bounds of the paths</param>
        /// <param name="maxWidth">The max content width</param>
        /// <param name="maxHeigth">The max content height</param>
        /// <param name="marginTop">The top margin</param>
        /// <param name="marginRight">The right margin</param>
        /// <param name="marginBottom">The bottom margin</param>
        /// <param name="marginLeft">The left margin</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="round">If true, the content size is rounded up to whole units</param>
        /// <returns>The total size (content size + margins) as (width, height)</returns>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static Tuple<double, double> NormalizeInto(out double scale, out double postX, out double postY, IList<String> paths, SvgMinMaxState mm, double maxWidth, double maxHeigth, double marginTop = 4, double marginRight = 4, double marginBottom = 4, double marginLeft = 4, int maxDecimals = 4, bool round = true)
        {
            var w = mm.Width;
            var h = mm.Height;
            var sx = maxWidth / w;
            var sy = maxHeigth / h;
            bool useX = sx < sy;
            scale = useX ? sx : sy;
            var width = useX ? maxWidth : (w * scale);
            var height = useX ? (h * scale) : maxHeigth;
            if (round)
            {
                width = Math.Ceiling(width);
                height = Math.Ceiling(height);
            }
            var preX = -mm.MinX;
            var preY = -mm.MinY;
            w *= scale;
            h *= scale;
            postX = (width - w) * 0.5 + marginLeft + preX * scale;
            postY = (height - h) * 0.5 + marginTop + preY * scale;
            TransformPaths(paths, scale, scale, postX, postY, maxDecimals);
            return Tuple.Create(width + marginLeft + marginRight, height + marginTop + marginBottom);
        }

        /// <summary>
        /// Uniformly scale paths (in place) so that the supplied bounds fit within maxWidth x maxHeight and place them inside the margins,
        /// see <see cref="NormalizeInto(out double, out double, out double, IList{string}, SvgMinMaxState, double, double, double, double, double, double, int, bool)"/>
        /// </summary>
        /// <param name="paths">The paths to normalize (replaced in the list)</param>
        /// <param name="mm">The bounds of the paths</param>
        /// <param name="maxWidth">The max content width</param>
        /// <param name="maxHeigth">The max content height</param>
        /// <param name="marginTop">The top margin</param>
        /// <param name="marginRight">The right margin</param>
        /// <param name="marginBottom">The bottom margin</param>
        /// <param name="marginLeft">The left margin</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="round">If true, the content size is rounded up to whole units</param>
        /// <returns>The total size (content size + margins) as (width, height)</returns>
        /// <exception cref="FormatException">A path contains an unsupported command or an invalid number</exception>
        public static Tuple<double, double> NormalizeInto(IList<String> paths, SvgMinMaxState mm, double maxWidth, double maxHeigth, double marginTop = 4, double marginRight = 4, double marginBottom = 4, double marginLeft = 4, int maxDecimals = 4, bool round = true)
            => NormalizeInto(out var s, out var x, out var y, paths, mm, maxWidth, maxHeigth, marginTop, marginRight, marginBottom, marginLeft, maxDecimals, round);


        /// <summary>
        /// Generate svg paths from text (one path per glyph that has an outline, laid out on a single line starting at x = 0).
        /// Characters that are missing in the font are skipped (they don't advance the position), there is no kerning or line breaking.
        /// </summary>
        /// <param name="text">The text to convert</param>
        /// <param name="font">The font to use</param>
        /// <param name="size">The font size (em size in output units)</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output coordinates</param>
        /// <returns>The glyph paths (absolute coordinates, y grows downwards), may be empty</returns>
        /// <exception cref="ArgumentNullException"><paramref name="font"/> is null, or <paramref name="text"/> is null (DEBUG builds only)</exception>
        public static List<String> GetSvgTextPaths(String text, SvgFont font, double size = 12, int maxDecimals = 3)
        {
            Typeface tf = font?.TF;
            if (tf == null)
                throw new ArgumentNullException(nameof(font), "No font supplied!");
#if DEBUG
            ArgumentNullException.ThrowIfNull(text);
#endif//DEBUG
            double x = 0, y = 0;
            List<String> paths = new List<String>(text.Length);
            var dec = maxDecimals;
            var map = tf.CharacterToGlyphMap;
            double baseline = 0;
            bool haveBaseline = false;
            var b = new SvgTextBuilder(1024);
            try
            {
                foreach (char c in text)
                {
                    // Get glyph index
                    if (!map.TryGetValue((int)c, out var glyphIndex))
                        continue;

                    // Get glyph outline (cached) and advanced width
                    var outline = font.GetOutline(glyphIndex, size);

                    // Get baseline
                    if (!haveBaseline)
                    {
                        baseline = tf.Baseline * size;
                        haveBaseline = true;
                    }

                    // Convert to path mini-language
                    if (outline.Fallback != null)
                    {
                        string miniLanguage = outline.Fallback.Figures.ToString(x, y + baseline, dec);
                        if (!String.IsNullOrEmpty(miniLanguage))
                            paths.Add(miniLanguage);
                    }
                    else if (outline.Cmds.Length > 0)
                    {
                        b.Clear();
                        AppendGlyph(ref b, outline, x, y + baseline, dec);
                        paths.Add(b.ToString());
                    }
                    x += outline.Advance;
                }
            }
            finally
            {
                b.Dispose();
            }
            return paths;
        }

        /// <summary>
        /// Append the path of a glyph outline, the same text as the font reader makes: every coordinate is offset, rounded with <see cref="Math.Round(double, int)"/>
        /// and formatted using the invariant culture, "x,y" pairs are separated by a space and every figure ends with "z ".
        /// </summary>
        /// <param name="b">The text to append to</param>
        /// <param name="outline">The outline</param>
        /// <param name="x">The x offset</param>
        /// <param name="y">The y offset</param>
        /// <param name="dec">The number of decimals to round to (more than 15 decimals keeps the value as is)</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="dec"/> is negative</exception>
        static void AppendGlyph(ref SvgTextBuilder b, SvgGlyphOutline outline, double x, double y, int dec)
        {
            var pts = outline.Pts;
            int pi = 0;
            foreach (var cmd in outline.Cmds)
            {
                switch (cmd)
                {
                    case (Byte)'z':
                        b.Append('z');
                        b.Append(' ');
                        continue;
                    case (Byte)'Q':
                        b.Append('Q');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi] + x, dec), dec);
                        b.Append(',');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi + 1] + y, dec), dec);
                        b.Append(' ');
                        pi += 2;
                        break;
                    case (Byte)'C':
                        b.Append('C');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi] + x, dec), dec);
                        b.Append(',');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi + 1] + y, dec), dec);
                        b.Append(' ');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi + 2] + x, dec), dec);
                        b.Append(',');
                        AppendRounded(ref b, DecimalFormat.Round(pts[pi + 3] + y, dec), dec);
                        b.Append(' ');
                        pi += 4;
                        break;
                    default:
                        b.Append((Char)cmd);
                        break;
                }
                AppendRounded(ref b, DecimalFormat.Round(pts[pi] + x, dec), dec);
                b.Append(',');
                AppendRounded(ref b, DecimalFormat.Round(pts[pi + 1] + y, dec), dec);
                pi += 2;
            }
        }

        /// <summary>
        /// Append a value that is rounded to some decimals, the same text as value.ToString(CultureInfo.InvariantCulture) (the shortest text that gives the same value when parsed).
        /// </summary>
        /// <param name="b">The text to append to</param>
        /// <param name="r">The value, rounded to <paramref name="dec"/> decimals</param>
        /// <param name="dec">The number of decimals that the value is rounded to</param>
        internal static void AppendRounded(ref SvgTextBuilder b, double r, int dec)
        {
            //  A value with at most 15 significant digits that isn't written with an exponent: the shortest text is the decimal number without trailing zeros
            var a = Math.Abs(r);
            var max = RoundedFastMax;
            if (((uint)dec < (uint)max.Length) && (a < max[dec]) && ((a >= 1e-4) || (a == 0)))
            {
                b.Append(r, dec);
                return;
            }
            Span<Char> t = stackalloc Char[40];
            if (r.TryFormat(t, out var w, default, CultureInfo.InvariantCulture))
                b.Append(t.Slice(0, w));
            else
                b.Append(r.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Values (rounded to index decimals) below this have at most 15 significant digits
        /// </summary>
        static readonly double[] RoundedFastMax = [1e15, 1e14, 1e13, 1e12, 1e11, 1e10, 1e9, 1e8, 1e7, 1e6, 1e5, 1e4, 1e3, 1e2, 1e1, 1e0];


        /// <summary>
        /// Create svg paths from some text (one path per glyph).
        /// If both <see cref="SvgTextPathParams.FitWidth"/> and <see cref="SvgTextPathParams.FitHeight"/> are greater than zero the text is fitted (and centered)
        /// in that area at (<see cref="SvgTextPathParams.MarginX"/>, <see cref="SvgTextPathParams.MarginY"/>), else <see cref="SvgTextPathParams.Size"/> is used as the font size (margins are ignored).
        /// </summary>
        /// <param name="text">The text to convert</param>
        /// <param name="p">The parameters</param>
        /// <returns>The glyph paths</returns>
        /// <exception cref="ArgumentNullException">The font is null</exception>
        public static List<String> GetSvgTextPaths(String text, SvgTextPathParams p)
        {
            var fitWidth = p.FitWidth;
            var fitHeight = p.FitHeight;
            var fit = fitWidth > 0 && fitHeight > 0;
            var marginX = p.MarginX;
            var marginY = p.MarginY;
            double unit = fit ? Math.Max(fitWidth, fitHeight) * 0.5 : p.Size;
            var paths = GetSvgTextPaths(text, p.Font, unit, Math.Min(15, p.MaxDecimals));
            if (fit)
                FitPaths(paths, fitWidth, fitHeight, marginX, marginY, p.MaxDecimals);
            return paths;
        }

        /// <summary>
        /// Create a svg path in the shape of a regular N-gon, centered in a size x size square.
        /// Odd n have a vertex at the top, even n have a flat top edge (before applying <paramref name="angleAdjust"/>).
        /// The shape is centered on the square center and scaled so that the vertex farthest from the center (horizontally or vertically) touches the square,
        /// so odd n only touch the top (and the sides if wider than high).
        /// </summary>
        /// <param name="n">The number of vertices, must be at least 3</param>
        /// <param name="size">The size (width and height) to fit the shape inside</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="angleAdjust">Rotation in degrees (clockwise, y down)</param>
        /// <param name="offsetX">The left position of the square</param>
        /// <param name="offsetY">The top position of the square</param>
        /// <returns>A closed path: "M" + the last vertex, "L" + all vertices and "z"</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="n"/> is less than 3</exception>
        public static String GetNGonPath(int n, double size = 224, int maxDecimals = 3, double angleAdjust = 0, double offsetX = 0, double offsetY = 0)
        {
            if (n <= 2)
                throw new ArgumentOutOfRangeException(nameof(n));
            Span<double> x = n <= 128 ? stackalloc double[n] : new double[n];
            Span<double> y = n <= 128 ? stackalloc double[n] : new double[n];
            double mx = 0;
            double my = 0;
            double scale = Math.PI * 2 / n;
            double rad = 0.5 * size;
            double offset = 0;
            if ((n & 1) == 0)
                offset = Math.PI / n;
            offset += (angleAdjust * Math.PI / 180.0);
            for (int i = 0; i < n; i++)
            {
                var a = scale * i + offset;
                var xp = Math.Sin(a);
                var yp = -Math.Cos(a);
                x[i] = xp;
                y[i] = yp;
                if (xp < 0)
                    xp = -xp;
                if (yp < 0)
                    yp = -yp;
                if (xp > mx)
                    mx = xp;
                if (yp > my)
                    my = yp;
            }
            size = rad / Math.Max(mx, my);
            offsetX += rad;
            offsetY += rad;
            //  The format of SvgTools.GetFormat (same exception for a negative maxDecimals), each coordinate is formatted once into the text
            DecimalFormat.GetFormatString(maxDecimals);
            //  The last vertex is written first and last
            var lastX = x[n - 1] * size + offsetX;
            var lastY = y[n - 1] * size + offsetY;
            var b = new SvgTextBuilder(256);
            b.Append('M');
            b.Append(lastX, maxDecimals);
            b.Append(' ');
            b.Append(lastY, maxDecimals);
            b.Append('L');
            var nl = n - 1;
            for (int i = 0; i < nl; i++)
            {
                if (i > 0)
                    b.Append(' ');
                b.Append(x[i] * size + offsetX, maxDecimals);
                b.Append(' ');
                b.Append(y[i] * size + offsetY, maxDecimals);
            }
            b.Append(' ');
            b.Append(lastX, maxDecimals);
            b.Append(' ');
            b.Append(lastY, maxDecimals);
            b.Append('z');
            return b.ToStringAndDispose();
        }



        /// <summary>
        /// Create a svg path in the shape of a rounded rectangle (the corners are quadratic curves with the control point in the corner)
        /// </summary>
        /// <param name="width">The width</param>
        /// <param name="height">The height</param>
        /// <param name="radius">The corner radius, clamped to half of the smallest side</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>A closed path (ends with "z")</returns>
        public static String GetRoundedRect(double width, double height, double radius, int maxDecimals = 3, double offsetX = 0, double offsetY = 0)
        {
            var maxRad = Math.Min(width, height) * 0.5;
            if (radius > maxRad)
                radius = maxRad;
            bool haveX = width > (radius * 2);
            bool haveY = height > (radius * 2);

            var x1 = offsetX + width;
            var y1 = offsetY + height;

            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            var b = new SvgTextBuilder(256);
            b.Append('M');
            b.Append(offsetX + radius, maxDecimals);
            b.Append(' ');
            b.Append(offsetY, maxDecimals);
            if (haveX)
            {
                b.Append('H');
                b.Append(x1 - radius, maxDecimals);
            }
            b.Append('Q');
            b.Append(x1, maxDecimals);
            b.Append(' ');
            b.Append(offsetY, maxDecimals);
            b.Append(' ');
            b.Append(x1, maxDecimals);
            b.Append(' ');
            b.Append(offsetY + radius, maxDecimals);
            if (haveY)
            {
                b.Append('V');
                b.Append(y1 - radius, maxDecimals);
            }
            b.Append('Q');
            b.Append(x1, maxDecimals);
            b.Append(' ');
            b.Append(y1, maxDecimals);
            b.Append(' ');
            b.Append(x1 - radius, maxDecimals);
            b.Append(' ');
            b.Append(y1, maxDecimals);
            if (haveX)
            {
                b.Append('H');
                b.Append(offsetX + radius, maxDecimals);
            }
            b.Append('Q');
            b.Append(offsetX, maxDecimals);
            b.Append(' ');
            b.Append(y1, maxDecimals);
            b.Append(' ');
            b.Append(offsetX, maxDecimals);
            b.Append(' ');
            b.Append(y1 - radius, maxDecimals);
            if (haveY)
            {
                b.Append('V');
                b.Append(offsetY + radius, maxDecimals);
            }
            b.Append('Q');
            b.Append(offsetX, maxDecimals);
            b.Append(' ');
            b.Append(offsetY, maxDecimals);
            b.Append(' ');
            b.Append(offsetX + radius, maxDecimals);
            b.Append(' ');
            b.Append(offsetY, maxDecimals);

            b.Append('z');
            return b.ToStringAndDispose();
        }




        /// <summary>
        /// Create a svg path in the shape of a rectangle with the same shape for all corners
        /// </summary>
        /// <param name="width">The width</param>
        /// <param name="height">The height</param>
        /// <param name="shape">Shape of the corners</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>A closed path (ends with "z")</returns>
        /// <exception cref="ArgumentNullException"><paramref name="shape"/> is null (DEBUG builds only)</exception>
        public static String GetFancyRect(double width, double height, SvgCornerShape shape, int maxDecimals = 3, double offsetX = 0, double offsetY = 0)
            => GetFancyRect(width, height, shape, shape, shape, shape, maxDecimals, offsetX, offsetY);


        /// <summary>
        /// Create a svg path in the shape of a rectangle with specific corner shapes.
        /// Negative radii are treated as zero (a sharp corner), if the radii of two corners on the same side are larger than that side they are scaled down to fit.
        /// </summary>
        /// <param name="width">The width</param>
        /// <param name="height">The height</param>
        /// <param name="topLeft">Shape of top left corner</param>
        /// <param name="topRight">Shape of top right corner</param>
        /// <param name="bottomRight">Shape of bottom right corner</param>
        /// <param name="bottomLeft">Shape of bottom left corner</param>
        /// <param name="maxDecimals">The maximum number of decimals in the output</param>
        /// <param name="offsetX">The left position</param>
        /// <param name="offsetY">The top position</param>
        /// <returns>A closed path (ends with "z")</returns>
        /// <exception cref="ArgumentNullException">A corner shape is null (DEBUG builds only)</exception>
        public static String GetFancyRect(double width, double height, SvgCornerShape topLeft, SvgCornerShape topRight, SvgCornerShape bottomRight, SvgCornerShape bottomLeft, int maxDecimals = 3, double offsetX = 0, double offsetY = 0)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(topLeft);
            ArgumentNullException.ThrowIfNull(topRight);
            ArgumentNullException.ThrowIfNull(bottomRight);
            ArgumentNullException.ThrowIfNull(bottomLeft);
#endif//DEBUG
            var radTopLeftX = Math.Max(0, topLeft.RadX);
            var radTopLeftY = Math.Max(0, topLeft.RadY);

            var radTopRightX = Math.Max(0, topRight.RadX);
            var radTopRightY = Math.Max(0, topRight.RadY);

            var radBottomRightX = Math.Max(0, bottomRight.RadX);
            var radBottomRightY = Math.Max(0, bottomRight.RadY);

            var radBottomLeftX = Math.Max(0, bottomLeft.RadX);
            var radBottomLeftY = Math.Max(0, bottomLeft.RadY);

            //  Validate radie and determine what edges are available

            var sum = radTopLeftX + radTopRightX;
            var haveTop = sum < width;
            if (sum > width)
            {
                radTopLeftX *= (width / sum);
                radTopRightX = width - radTopLeftX;
            }

            sum = radBottomLeftX + radBottomRightX;
            var haveBottom = sum < width;
            if (sum > width)
            {
                radBottomLeftX *= (width / sum);
                radBottomRightX = width - radBottomLeftX;
            }

            sum = radTopLeftY + radBottomLeftY;
            var haveLeft = sum < height;
            if (sum > height)
            {
                radTopLeftY *= (height / sum);
                radBottomLeftY = height - radTopLeftY;
            }

            sum = radTopRightY + radBottomRightY;
            var haveRight = sum < height;
            if (sum > height)
            {
                radTopRightY *= (height / sum);
                radBottomRightY = height - radTopRightY;
            }

            var x1 = offsetX + width;
            var y1 = offsetY + height;

            //  Validates the number of decimals
            DecimalFormat.GetFormatString(maxDecimals);
            var b = new SvgTextBuilder(256);
        //  Top
            b.Append('M');
            b.Append(offsetX + radTopLeftX, maxDecimals);
            b.Append(' ');
            b.Append(offsetY, maxDecimals);
            if (haveTop)
            {
                b.Append('H');
                b.Append(x1 - radTopRightX, maxDecimals);
            }
            //  Top right
            if ((radTopRightX > 0) || (radTopRightY > 0))
            {
                var exp = topRight.Exp;
                if (exp != 0)
                {
                    var scale = exp * 0.5 + 0.5;
                    b.Append('Q');
                    b.Append(x1 - radTopRightX + scale * radTopRightX, maxDecimals);
                    b.Append(' ');
                    b.Append(offsetY + radTopRightY - scale * radTopRightY, maxDecimals);
                    b.Append(' ');
                }else
                {
                    b.Append('L');
                }
                b.Append(x1, maxDecimals);
                b.Append(' ');
                b.Append(offsetY + radTopRightY, maxDecimals);
            }
            //  Right
            if (haveRight)
            {
                b.Append('V');
                b.Append(y1 - radBottomRightY, maxDecimals);
            }
            //  Bottom right
            if ((radBottomRightX > 0) || (radBottomRightY > 0))
            {
                var exp = bottomRight.Exp;
                if (exp != 0)
                {
                    var scale = exp * 0.5 + 0.5;
                    b.Append('Q');
                    b.Append(x1 - radBottomRightX + scale * radBottomRightX, maxDecimals);
                    b.Append(' ');
                    b.Append(y1 - radBottomRightY + scale * radBottomRightY, maxDecimals);
                    b.Append(' ');
                }
                else
                {
                    b.Append('L');
                }
                b.Append(x1 - radBottomRightX, maxDecimals);
                b.Append(' ');
                b.Append(y1, maxDecimals);
            }
            //  Bottom
            if (haveBottom)
            {
                b.Append('H');
                b.Append(offsetX + radBottomLeftX, maxDecimals);
            }
            //  Bottom left
            if ((radBottomLeftX > 0) || (radBottomLeftY > 0))
            {
                var exp = bottomLeft.Exp;
                if (exp != 0)
                {
                    var scale = exp * 0.5 + 0.5;
                    b.Append('Q');
                    b.Append(offsetX + radBottomLeftX - scale * radBottomLeftX, maxDecimals);
                    b.Append(' ');
                    b.Append(y1 - radBottomLeftY + scale * radBottomLeftY, maxDecimals);
                    b.Append(' ');
                }
                else
                {
                    b.Append('L');
                }
                b.Append(offsetX, maxDecimals);
                b.Append(' ');
                b.Append(y1 - radBottomLeftY, maxDecimals);
            }
            //  Left
            if (haveLeft)
            {
                b.Append('V');
                b.Append(offsetY + radTopLeftY, maxDecimals);
            }
            //  Top left
            if ((radTopLeftX > 0) || (radTopLeftY > 0))
            {
                var exp = topLeft.Exp;
                if (exp != 0)
                {
                    var scale = exp * 0.5 + 0.5;
                    scale = topLeft.Exp * 0.5 + 0.5;
                    b.Append('Q');
                    b.Append(offsetX + radTopLeftX - scale * radTopLeftX, maxDecimals);
                    b.Append(' ');
                    b.Append(offsetY + radTopLeftY - scale * radTopLeftY, maxDecimals);
                    b.Append(' ');
                }
                else
                {
                    b.Append('L');
                }
                b.Append(offsetX + radTopLeftX, maxDecimals);
                b.Append(' ');
                b.Append(offsetY, maxDecimals);
            }
            b.Append('z');
            return b.ToStringAndDispose();
        }




        /// <summary>
        /// Join multiple paths into one, a "z" is inserted between two paths if the first one isn't closed (doesn't end with 'z' or 'Z').
        /// The last path is not closed.
        /// </summary>
        /// <param name="paths">The paths to join, null and empty paths are skipped</param>
        /// <returns>The joined path (empty if there are no non-empty paths)</returns>
        public static String JoinPaths(IEnumerable<String> paths)
        {
            var j = new PathJoiner();
            try
            {
                if (paths is List<String> list)
                {
                    //  No enumerator allocation
                    foreach (var p in list)
                        j.Add(p);
                }
                else
                {
                    foreach (var p in paths)
                        j.Add(p);
                }
                return j.ToString();
            }
            finally
            {
                j.Dispose();
            }
        }

        /// <summary>
        /// Joins paths, see <see cref="JoinPaths(IEnumerable{string})"/>
        /// </summary>
        ref struct PathJoiner
        {
            SvgTextBuilder B;
            bool HaveB;
            bool NeedZ;
            /// <summary>
            /// The first path (the result if there is only one)
            /// </summary>
            String First;

            public void Add(String p)
            {
                if (String.IsNullOrEmpty(p))
                    return;
                var first = First;
                if ((first == null) && !HaveB)
                {
                    First = p;
                }
                else
                {
                    if (!HaveB)
                    {
                        B = new SvgTextBuilder(Math.Max(1024, (first.Length + p.Length) * 2));
                        HaveB = true;
                        B.Append(first);
                        First = null;
                    }
                    if (NeedZ)
                        B.Append('z');
                    B.Append(p);
                }
                var last = p[p.Length - 1];
                NeedZ = !((last == 'z') || (last == 'Z'));
            }

            public override String ToString()
            {
                if (HaveB)
                    return B.ToString();
                return First ?? String.Empty;
            }

            public void Dispose()
            {
                if (HaveB)
                    B.Dispose();
            }
        }



        /// <summary>
        /// Bend paths vertically (in place) along a sine wave: y' = y + sin(2π * periods * (x / width + offset)) * amplitude.
        /// The paths are first made absolute (see <see cref="MakeAbsolute"/>), then the points are modified (see <see cref="ModifyAbsolutePaths"/>:
        /// only end points and control points are moved, so straight lines stay straight; bent H / V segments become L segments, arcs become cubic beziers).
        /// </summary>
        /// <param name="paths">The paths to bend (replaced in the list)</param>
        /// <param name="width">The width that corresponds to one unit of the wave phase</param>
        /// <param name="amplitude">The amplitude of the bend</param>
        /// <param name="periods">The number of periods over <paramref name="width"/></param>
        /// <param name="offset">The phase offset (as a fraction of <paramref name="width"/>)</param>
        /// <exception cref="NotSupportedException">A path contains a relative c, s, q or a command</exception>
        public static void VerticalBend(IList<String> paths, double width, double amplitude, double periods = 0.5, double offset = 0)
        {
            MakeAbsolute(paths);

            double toA(double x)
            {
                double rx = x / width + offset;
                return rx * periods * Math.PI * 2;
            }
            ModifyAbsolutePaths(paths, point =>
            {
                var a = toA(point.X);
                point.Y += Math.Sin(a) * amplitude;
            }, 4);
        }


    }


}