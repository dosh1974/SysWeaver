using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Format values as a rating: a row of stars (full, half full or empty) followed by the value, ex: "★★★⯪☆ 3.50".
    /// </summary>
    /// <remarks>
    /// The format is a <see cref="TableDataFormats.Number"/> format with a seventh option: the number of stars (the fifth, the copy on click
    /// flag, is off and the sixth, the currency, is empty), so renderers and exporters that don't know about ratings show (and export) a plain
    /// number. The web client (Sw.Cells "Number") draws the stars before the number: a value is rounded to the nearest half star.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataRatingAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Format values as a rating: a row of stars (full, half full or empty) followed by the value.
        /// </summary>
        /// <param name="maxCount">The number of stars, the highest rating (at least 1, at most 20)</param>
        /// <param name="decimals">
        /// The number of decimals of the value.
        /// If less than zero, integer number will have zero decimals and floating point values will have -decimals decimal values.
        /// </param>
        public TableDataRatingAttribute(int maxCount = 4, int decimals = 2)
            : base(TableDataFormats.Number, decimals, "{0}", "{0} / " + Math.Clamp(maxCount, 1, 20), "", "", Math.Clamp(maxCount, 1, 20))
        {
            MaxCount = Math.Clamp(maxCount, 1, 20);
        }

        /// <summary>
        /// The number of stars, the highest rating
        /// </summary>
        public readonly int MaxCount;
    }
}
