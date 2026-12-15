using System;
using SysWeaver.AI;

namespace SysWeaver.Data
{

    /// <summary>
    /// Represents a column of data
    /// </summary>
    public class TableDataBaseColumn
    {
#if DEBUG
        /// <summary>
        /// Debug builds only: the name of the column.
        /// </summary>
        /// <returns>The column name.</returns>
        public override string ToString() => Name;
#endif//DEBUG
        /// <summary>
        /// The unique name/id of this column
        /// </summary>
        public String Name;
        
        /// <summary>
        /// The .NET type name of the data represented
        /// </summary>
        public String Type;
        
        /// <summary>
        /// Description of the data (shown as a tool tip)
        /// </summary>
        [AiOptional]
        [EditAllowNull]
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the tool tip description of a column in a table.")]
        [AutoTranslateContext("The name (id) of the column is \"{0}\"", nameof(Name))]
        public String Desc;

        /// <summary>
        /// Copy all values from another column.
        /// </summary>
        /// <param name="from">The column to copy from</param>
        public void CopyFrom(TableDataBaseColumn from)
        {
            Name = from.Name;
            Type = from.Type;
            Desc = from.Desc;
        }

        /// <summary>
        /// Create a shallow copy of this column.
        /// </summary>
        /// <returns>A new instance with the same values</returns>
        public TableDataBaseColumn Clone()
        {
            var r = new TableDataBaseColumn();
            r.CopyFrom(this);
            return r;
        }

    }



    /// <summary>
    /// Represents a column of data
    /// </summary>
    public class TableDataColumn : TableDataBaseColumn
    {
        /// <summary>
        /// Formatting hint (used when displaying the table), depends on Type etc.
        /// Typically set using an attribute derived from <see cref="TableDataRawFormatAttribute"/>.
        /// </summary>
        [AiOptional]
        [EditAllowNull]
        public String Format;
        
        /// <summary>
        /// The column title (used when displaying the table, default is a cleaned up version of the Name).
        /// </summary>
        [AiOptional]
        [EditAllowNull]
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the title text (header) of a column in a table. Keep the casing of the source: sentence case, only the first word (and names) start with a capital letter, never capitalize every word")]
        [AutoTranslateContext("The tool tip description for the title is: \"{0}\"", nameof(Desc))]
        public String Title;
        
        /// <summary>
        /// Column properties (flags)
        /// </summary>
        [AiIgnore]
        public TableDataColumnProps Props;

        /// <summary>
        /// The translatable texts of the <see cref="Format"/> (null: none): the web client replaces every format part equal to a
        /// <see cref="TableDataColumnText.Source"/> with its (translated) <see cref="TableDataColumnText.Text"/>.
        /// Set from <see cref="TableDataRawFormatAttribute.Texts"/>.
        /// </summary>
        [AiIgnore]
        [EditAllowNull]
        public TableDataColumnText[] Texts;

        /// <summary>
        /// Copy all values from another column.
        /// </summary>
        /// <param name="from">The column to copy from</param>
        public void CopyFrom(TableDataColumn from)
        {
            base.CopyFrom(from);
            Format = from.Format;
            Title = from.Title;
            Props = from.Props;
            Texts = from.Texts;
        }

        /// <summary>
        /// Create a shallow copy of this column.
        /// </summary>
        /// <returns>A new instance with the same values</returns>
        public new TableDataColumn Clone()
        {
            var t = new TableDataColumn();
            t.CopyFrom(this);
            return t;
        }
    }




}
