using System;

namespace SysWeaver.Minifier
{
    /// <summary>
    /// The options of <see cref="SvgPackBundle"/>: how much the coordinates of paths may change.
    /// Tolerances are in steps of the file's grid (its largest side divided by 2^<see cref="Precision"/>).
    /// </summary>
    public class SvgPackParams
    {
        /// <summary>
        /// The coordinates of paths and polygons are rounded to a binary grid with a step of the file's size (the largest view box side, divided by the largest
        /// transform scale) divided by 2^Precision. 14 is a step of 1/16 pixel when the image is drawn 1024 pixels wide.
        /// Coordinates with fewer decimals than that step are kept exactly. 0 keeps all coordinates exactly.
        /// </summary>
        public int Precision = 14;

        /// <summary>
        /// Points of runs of lines that are this close to the simplified lines are removed (in grid steps, 0 to keep all points).
        /// The same border shared by several shapes is simplified the same way in all of them, so no gaps open.
        /// </summary>
        public double SimplifyTolerance = 4;

        /// <summary>
        /// Curves whose control points are this close to a straight line become lines (in grid steps, scaled by how much the curve can bend, 0 to keep all curves)
        /// </summary>
        public double FlattenTolerance = 4;

        /// <summary>
        /// Control points of curves are stored on a grid that is 2^ControlPointShift times coarser (0 for the same grid as the end points)
        /// </summary>
        public int ControlPointShift = 1;

        /// <summary>
        /// If 0 or more, coordinates are rounded to this many decimals instead of the binary grid of <see cref="Precision"/>
        /// </summary>
        public int MaxDecimals = -1;

        /// <summary>
        /// True to keep every coordinate exactly (overrides <see cref="Precision"/>, <see cref="SimplifyTolerance"/>, <see cref="FlattenTolerance"/> and <see cref="MaxDecimals"/>).
        /// The restored svg text is still not the same text: numbers and path data are written in their shortest form.
        /// </summary>
        public bool Lossless;

        /// <summary>
        /// True to optimize the svg text with <see cref="SvgMinifier"/> before it's packed (recommended: the format stores the minified structure best)
        /// </summary>
        public bool Minify = true;

        /// <summary>
        /// Throws an <see cref="ArgumentException"/> if a value is out of range
        /// </summary>
        public void Validate()
        {
            if ((Precision < 0) || (Precision > 30))
                throw new ArgumentException("Precision must be 0 to 30", nameof(Precision));
            if (!(SimplifyTolerance >= 0) || Double.IsInfinity(SimplifyTolerance))
                throw new ArgumentException("SimplifyTolerance must be 0 or more", nameof(SimplifyTolerance));
            if (!(FlattenTolerance >= 0) || Double.IsInfinity(FlattenTolerance))
                throw new ArgumentException("FlattenTolerance must be 0 or more", nameof(FlattenTolerance));
            if ((ControlPointShift < 0) || (ControlPointShift > 8))
                throw new ArgumentException("ControlPointShift must be 0 to 8", nameof(ControlPointShift));
            if (MaxDecimals > 12)
                throw new ArgumentException("MaxDecimals must be 12 or less", nameof(MaxDecimals));
        }
    }
}
