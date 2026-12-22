using System;
using SysWeaver.AI;

namespace SysWeaver.Data
{

    /// <summary>
    /// A filter condition (without the column), see <see cref="TableDataFilter"/>.
    /// </summary>
    public class TableDataFilterBase
    {
#if DEBUG
        /// <summary>
        /// Debug builds only: the filter operation and value, as text.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => String.Concat( Invert ? "Not " : "", Op, ' ', Value, CaseSensitive ? " (case sensitive)" : "");
#endif//DEBUG
        /// <summary>
        /// True to invert the filter result (i.e keep entries that would otherwise be rejected)
        /// </summary>
        [AiOptional]
        [AiDescription("True to keep the rows that don't match")]
        public bool Invert;
        /// <summary>
        /// Use case sensitive operations if applicable
        /// </summary>
        [AiOptional]
        [AiDescription("True for a case sensitive match")]
        public bool CaseSensitive;
        /// <summary>
        /// The filter operation to use
        /// </summary>
        [AiDescription("AnyOf, NoneOf: Value is a comma separated list. InRange, OutsideRange: Value is \"min,max\" (max excluded)")]
        public TableDataFilterOps Op;
        /// <summary>
        /// The value to use for this operation, some ops require more than one, use comma separation in that case
        /// </summary>
        [AiDescription("The value to compare with")]
        public String Value;


        /// <summary>
        /// Copy all filter values from another instance.
        /// </summary>
        /// <param name="src">The instance to copy from</param>
        public void CopyFrom(TableDataFilterBase src)
        {
            Invert = src.Invert;
            CaseSensitive = src.CaseSensitive;
            Op = src.Op;
            Value = src.Value;
        }

    }


    /// <summary>
    /// A filter that is applied to a column when requesting table data, see <see cref="TableDataSortAndFilterRequest.Filters"/>.
    /// </summary>
    public sealed class TableDataFilter : TableDataFilterBase
    {
#if DEBUG
        /// <summary>
        /// Debug builds only: the column name followed by the filter operation and value, as text.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => String.Concat( '"', ColName, "\" ", base.ToString());
#endif//DEBUG
        /// <summary>
        /// Name of the column to apply this filter to
        /// </summary>
        [AiDescription("The column")]
        public String ColName;


        /// <summary>
        /// Copy all values (including the column name) from another instance.
        /// </summary>
        /// <param name="src">The instance to copy from</param>
        public void CopyFrom(TableDataFilter src)
        {
            ColName = src.ColName;
            base.CopyFrom(src);
        }


    }

}
