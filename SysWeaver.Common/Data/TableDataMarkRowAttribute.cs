using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Put on a member whose true value (true, 1, "1", "true") marks its row, so it stands out in the table (sets
    /// <see cref="TableDataColumnProps.MarkRow"/>), ex: the caller's own account in a list of accounts. Combine it with
    /// <see cref="TableDataHideAttribute"/> when the value itself means nothing to the reader; a card template can also show it (ex: a
    /// tag with data-sw-match).
    /// </summary>
    /// <remarks>
    /// The explore table gives a marked row an accent tint and an accent edge at its start, and its card an accent outline.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataMarkRowAttribute : Attribute
    {
    }


}
