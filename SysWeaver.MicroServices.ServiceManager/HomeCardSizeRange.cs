using System;
using System.Numerics;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The sizes a card of the home page supports, in dashboard cells: every width from MinW to MaxW and every height from MinH to MaxH
    /// that is a power of two (1, 2, 4, 8 or 16), and the default size W x H.
    /// The dashboard has a power of two columns (as many as fit, two on a phone), so cards of these sizes tile without gaps.
    /// </summary>
    public sealed class HomeCardSizeRange
    {
        /// <summary>
        /// The default width in columns
        /// </summary>
        public int W = 2;

        /// <summary>
        /// The default height in rows
        /// </summary>
        public int H = 4;

        /// <summary>
        /// The smallest width in columns
        /// </summary>
        public int MinW = 1;

        /// <summary>
        /// The largest width in columns
        /// </summary>
        public int MaxW = 4;

        /// <summary>
        /// The smallest height in rows
        /// </summary>
        public int MinH = 2;

        /// <summary>
        /// The largest height in rows
        /// </summary>
        public int MaxH = 8;

        /// <summary>
        /// The most columns or rows of a card
        /// </summary>
        public const int MaxCells = 16;

        /// <summary>
        /// True if a number of cells is valid: a power of two from 1 to <see cref="MaxCells"/>
        /// </summary>
        /// <param name="n">The number of cells</param>
        /// <returns>True if valid</returns>
        public static bool IsValidCells(int n) => (n >= 1) && (n <= MaxCells) && BitOperations.IsPow2(n);

        /// <summary>
        /// True if every value is valid (<see cref="IsValidCells"/>), the minimums are not above the maximums and the default is in the range
        /// </summary>
        public bool IsValid
            => IsValidCells(W) && IsValidCells(H) && IsValidCells(MinW) && IsValidCells(MaxW) && IsValidCells(MinH) && IsValidCells(MaxH)
            && (MinW <= W) && (W <= MaxW) && (MinH <= H) && (H <= MaxH);

        /// <summary>
        /// A copy
        /// </summary>
        /// <returns>The copy</returns>
        public HomeCardSizeRange Clone() => new HomeCardSizeRange { W = W, H = H, MinW = MinW, MaxW = MaxW, MinH = MinH, MaxH = MaxH };

        /// <summary>
        /// Parse a card size "&lt;columns&gt;x&lt;rows&gt;" (each a power of two from 1 to <see cref="MaxCells"/>)
        /// </summary>
        /// <param name="size">The size, ex: "2x4"</param>
        /// <returns>The normalized size ("2x4"), null if it isn't valid</returns>
        public static String CleanSize(String size)
        {
            if (String.IsNullOrEmpty(size) || (size.Length > 5))
                return null;
            var x = size.IndexOfAny(['x', 'X']);
            if (x <= 0)
                return null;
            if (!(int.TryParse(size.AsSpan(0, x), out var w) && int.TryParse(size.AsSpan(x + 1), out var h)))
                return null;
            if (!(IsValidCells(w) && IsValidCells(h)))
                return null;
            return String.Concat(w.ToString(), "x", h.ToString());
        }
    }
}
