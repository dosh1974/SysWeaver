using System;
using SysWeaver.AI;

namespace SysWeaver.Data
{
    /// <summary>
    /// Describes a new (computed) column to add to a table.
    /// </summary>
    /// <remarks>
    /// See <see cref="TableDataEdit.AddColumns(BaseTableData, NewTableDataColumn[])"/>.
    /// The inherited <see cref="TableDataBaseColumn.Name"/> must be unique and <see cref="TableDataBaseColumn.Type"/> must be a resolvable type name.
    /// If no <see cref="TableDataBaseColumn.Desc"/> is given the expression is used, if no <see cref="TableDataColumn.Title"/> is given it's derived from the name.
    /// </remarks>
    public sealed class NewTableDataColumn : TableDataColumn
    {
        /// <summary>
        /// The expression used to compute the value of this column for each row.
        /// Only supported for numeric column types (an expression on another column type, ex: String, is rejected with an <see cref="ArgumentException"/>),
        /// the result is converted to the column type.
        /// If null or empty, the default value of the column type will be inserted.
        /// The value of other columns (that can be converted to the column type) can be used as variables in the expression (by using the column Name), ex:
        /// "Min(Col1 + Col2, Col3 * Col4)".
        /// New columns defined earlier in the same operation may also be used.
        /// Only the referenced columns are used, a referenced column named like an evaluator constant (ex: "E", "PI") is rejected as ambiguous.
        /// A constant expression (ex: "1 + 2") gives that value on every row.
        /// </summary>
        [EditMin(1)]
        [AiDescription("The value of each row, for numeric column types: an expression of other columns by name (new ones defined before it too) or a constant, ex: \"Min(Col1 + Col2, Col3 * Col4)\". Empty: the type's default value.")]
        public String Expression;

        /// <summary>
        /// If set, the new column is inserted before the column with this name.
        /// </summary>
        [AiOptional]
        [EditAllowNull]
        public String InsertBefore;

        /// <summary>
        /// If <see cref="InsertBefore"/> is null and this is set, the new column is inserted after the column with this name.
        /// If neither is set the column is appended last.
        /// </summary>
        [AiOptional]
        [EditAllowNull]
        [AiDescription("Without InsertBefore: the new column is inserted after this one, last if neither is set.")]
        public String InsertAfter;
    }




}
