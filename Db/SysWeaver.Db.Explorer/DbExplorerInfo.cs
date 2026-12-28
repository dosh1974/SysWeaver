using System;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// A part of an info or statistics page: facts (name and value) or a table.
    /// </summary>
    public sealed class DbExplorerSection
    {
        /// <summary>
        /// The title.
        /// </summary>
        public String Title;

        /// <summary>
        /// An explaining text (optional).
        /// </summary>
        public String Text;

        /// <summary>
        /// The facts, null if the section is a table.
        /// </summary>
        public DbExplorerFact[] Facts;

        /// <summary>
        /// The columns of the table, null if the section has facts.
        /// </summary>
        public DbExplorerColumn[] Cols;

        /// <summary>
        /// The rows of the table (one value per column).
        /// </summary>
        public Object[][] Rows;

        /// <summary>
        /// The name of the column with the name of a table (or a schema, if <see cref="ViewSchema"/>) that the page can go to, null for none.
        /// </summary>
        public String View;

        /// <summary>
        /// True if <see cref="View"/> has the name of a schema.
        /// </summary>
        public bool ViewSchema;
    }

    /// <summary>
    /// A named value.
    /// </summary>
    public sealed class DbExplorerFact
    {
        /// <summary>
        /// The name.
        /// </summary>
        public String Name;

        /// <summary>
        /// The value.
        /// </summary>
        public Object Value;

        /// <summary>
        /// The C# type of the value, ex: "System.Int64".
        /// </summary>
        public String Type;

        /// <summary>
        /// The format of the value (as in TableData columns), null for the default of the type.
        /// </summary>
        public String Format;
    }

    /// <summary>
    /// A column of a table section.
    /// </summary>
    public sealed class DbExplorerColumn
    {
        /// <summary>
        /// The name.
        /// </summary>
        public String Name;

        /// <summary>
        /// The title.
        /// </summary>
        public String Title;

        /// <summary>
        /// The C# type of the values, ex: "System.Int64".
        /// </summary>
        public String Type;

        /// <summary>
        /// The format of the values (as in TableData columns), null for the default of the type.
        /// </summary>
        public String Format;
    }

    /// <summary>
    /// The code that creates a table.
    /// </summary>
    public sealed class DbExplorerCreate
    {
        /// <summary>
        /// The SQL.
        /// </summary>
        public String Sql;

        /// <summary>
        /// True if the SQL was made from the catalog, false if it's the server's own text. A made one can lack details.
        /// </summary>
        public bool Generated;
    }
}
