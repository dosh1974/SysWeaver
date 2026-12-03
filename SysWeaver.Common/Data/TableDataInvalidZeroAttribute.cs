using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Put on a number member where zero or less means "no value" (ex: a count that is not known, an id that is not set): the value is
    /// shown as a dimmed "-" instead of the number (sets <see cref="TableDataColumnProps.InvalidZero"/>). Works with every number format
    /// (plain, <see cref="TableDataNumberAttribute"/>, byte sizes ..); sorting, filtering and exports still use the value.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataInvalidZeroAttribute : Attribute
    {
        /// <summary>
        /// Show zero or less as a dimmed "-" (or not).
        /// </summary>
        /// <param name="invalidZero">True to show zero or less as a dimmed "-"</param>
        public TableDataInvalidZeroAttribute(bool invalidZero = true)
        {
            InvalidZero = invalidZero;
        }

        /// <summary>
        /// True if zero or less is shown as a dimmed "-"
        /// </summary>
        public readonly bool InvalidZero;
    }

}
