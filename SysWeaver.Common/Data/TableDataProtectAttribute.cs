using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Put on a String member to serve its values masked with <see cref="StringTools.Protect(String)"/> (e-mail addresses, IP addresses, host names,
    /// phone numbers, keys and free text get a mask that can be recognized but not guessed).
    /// Used by TableDataTools (Get, GetTyped, GetAll, GetStaticTableFn ...) and by DbTableData (typed tables).
    /// </summary>
    /// <remarks>
    /// The column can't be sorted, filtered or searched (that would reveal the hidden part one guess at a time): its sort and filter props are not set,
    /// sort orders and filters on it are ignored by TableDataTools and refused by DbTableData, the text search skips it.
    /// Typed tables (TableDataTools.GetTyped) serve copies of the row objects with the member masked (the member must then be writable).
    /// Use <see cref="TableDataIgnoreAttribute"/> for a value that may not be shown at all.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataProtectAttribute : Attribute
    {
    }


}
