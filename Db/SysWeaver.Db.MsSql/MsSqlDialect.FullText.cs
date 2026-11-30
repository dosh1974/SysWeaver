using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Full text search on SQL Server (the Full-Text Search feature, DbCapabilities.FullText is probed).
    /// One hidden computed column per [DbFullText] index, sw_ft_{hash of the column set}, holds the joined text of its columns: CONTAINS over
    /// several columns wants every word of an AND in the SAME column, the portable rule (MySql MATCH, PostgreSql to_tsvector(a || ' ' || b)) is
    /// "anywhere in the indexed columns". Computed, not persisted: the text isn't stored twice. SQL Server has ONE full text index per table
    /// (its columns are the hidden columns), so several [DbFullText] of a table work too.
    /// The name and the columns of the index are the extended property sw_fulltext of the hidden column: ["FullText","Title","Body"].
    /// Neutral word breaker and no stop words (like the PostgreSql 'simple' config), accent sensitive.
    /// The key of the full text index is an integer / Guid single column primary key, else a hidden sw_ftkey column (uniqueidentifier, default
    /// NEWSEQUENTIALID()) with a unique index. The schema reader hides these columns and that index.
    /// Population is asynchronous (DbDeviations.FullTextEventuallyConsistent), full text DDL can't run in a user transaction (ensure uses none).
    /// </summary>
    public sealed partial class MsSqlDialect
    {
        internal const String FullTextPrefix = "sw_ft_";
        internal const String FullTextKey = "sw_ftkey";
        internal const String FullTextProperty = "sw_fulltext";
        const String FullTextCatalog = "sw_fulltext";

        /// <summary>
        /// A hidden column of the full text indexes (never reported by the schema reader)
        /// </summary>
        internal static bool IsFullTextColumn(String column)
            => column != null && (column.StartsWith(FullTextPrefix, StringComparison.Ordinal) || column == FullTextKey);

        /// <summary>
        /// The hidden column of a column set (any order): sw_ft_{hash}
        /// </summary>
        internal static String FullTextColumn(IEnumerable<String> columns)
        {
            var l = new List<String>();
            foreach (var c in columns)
                l.Add(c.ToLowerInvariant());
            l.Sort(StringComparer.Ordinal);
            return String.Concat(FullTextPrefix, DbHash.Text(String.Join("\n", l)).ToString("x16", CultureInfo.InvariantCulture));
        }

        static String FullTextColumn(DbIndexDef index)
        {
            var names = new String[index.Columns.Count];
            for (var i = 0; i < names.Length; ++i)
                names[i] = index.Columns[i].Column;
            return FullTextColumn(names);
        }

        /// <summary>
        /// The primary key column when it can be the key of the full text index (one integer / Guid column), null = the hidden key column
        /// </summary>
        static String FullTextKeyColumn(DbTableDef table)
        {
            if (table.PrimaryKey.Count != 1)
                return null;
            var c = table.PrimaryKey[0];
            return IsInteger(c.Type.Kind) || c.Type.Kind == DbTypeKind.Guid ? c.Name : null;
        }

        /// <summary>
        /// The word breaker of a [DbFullText(Config = ..)]: a language name as PostgreSql spells it or an LCID; null, "simple" and unknown names
        /// are neutral (0)
        /// </summary>
        static int FullTextLanguage(String config)
        {
            if (String.IsNullOrEmpty(config))
                return 0;
            if (int.TryParse(config, NumberStyles.None, CultureInfo.InvariantCulture, out var lcid))
                return lcid;
            return config.ToLowerInvariant() switch
            {
                "english" => 1033,
                "swedish" => 1053,
                "german" => 1031,
                "french" => 1036,
                "spanish" => 3082,
                "italian" => 1040,
                "dutch" => 1043,
                "portuguese" => 2070,
                "russian" => 1049,
                "danish" => 1030,
                "norwegian" => 1044,
                _ => 0,
            };
        }

        #region DDL

        static void Exec(ref DbSqlWriter w, String text)
        {
            w.Append("EXEC(");
            NString(ref w, text);
            w.Append(')');
        }

        /// <summary>
        /// The catalog, the hidden key (when the primary key can't be used), the hidden text column with its property and the full text index
        /// (created, or the column added to the table's index). Every step checks the catalog first: a partly created index is completed.
        /// </summary>
        void CreateFullText(ref DbSqlWriter w, DbTableDef table, DbIndexDef index)
        {
            if (!Caps.FullText)
                throw new DbDefinitionException(String.Concat("Full text index ", index.Name, " of ", table.Ref.Quoted, ": the server has no full text search (the Full-Text Search feature of SQL Server isn't installed, DbCapabilities.FullText)"), table.RowType);
            if (table.Partitioning != null)
                throw new DbDefinitionException(String.Concat("Full text index ", index.Name, " of ", table.Ref.Quoted, ": SQL Server needs a unique single column key index, on a partitioned table it isn't aligned (partitions couldn't be dropped)"), table.RowType);
            var t = table.Ref.Quoted;
            var tn = NStringText(t);
            var col = FullTextColumn(index);
            var missing = String.Concat("IF NOT EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = ", NStringText(FullTextCatalog), ") ");
            // a concurrent instance may create the catalog between the check and the CREATE
            w.Append(String.Concat("BEGIN TRY ", missing, "CREATE FULLTEXT CATALOG ", Quote(FullTextCatalog), " WITH ACCENT_SENSITIVITY = ON; END TRY BEGIN CATCH ", missing, "THROW; END CATCH"));
            w.StatementEnd();
            String keyIndex;
            if (FullTextKeyColumn(table) == null)
            {
                var ux = String.Concat("UX_", table.Ref.Name, "_", FullTextKey);
                w.Append(String.Concat("IF COL_LENGTH(", tn, ", ", NStringText(FullTextKey), ") IS NULL ALTER TABLE ", t, " ADD ", Quote(FullTextKey), " uniqueidentifier NOT NULL CONSTRAINT "));
                w.Append(String.Concat(Quote(String.Concat("DF_", table.Ref.Name, "_", FullTextKey)), " DEFAULT (NEWSEQUENTIALID())"));
                w.StatementEnd();
                w.Append(String.Concat("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(", tn, ") AND name = ", NStringText(ux), ") "));
                Exec(ref w, String.Concat("CREATE UNIQUE INDEX ", Quote(ux), " ON ", t, " (", Quote(FullTextKey), ")"));
                w.StatementEnd();
                keyIndex = NStringText(ux);
            }
            else
                keyIndex = String.Concat("(SELECT name FROM sys.indexes WHERE object_id = OBJECT_ID(", tn, ") AND is_primary_key = 1)");
            w.Append(String.Concat("IF COL_LENGTH(", tn, ", ", NStringText(col), ") IS NULL ALTER TABLE ", t, " ADD ", Quote(col), " AS (CONCAT("));
            for (var i = 0; i < index.Columns.Count; ++i)
            {
                // one collation for all parts (different column collations can't be joined), nvarchar(max): CONCAT truncates to 4000 without it
                w.Append(i == 0 ? "CAST(" : ", N' ', CAST(");
                QuoteIdentifier(ref w, index.Columns[i].Column.AsSpan());
                w.Append(" AS nvarchar(max)) COLLATE Latin1_General_100_CI_AS_SC");
            }
            if (index.Columns.Count == 1)
                w.Append(", N''");
            w.Append("))");
            w.StatementEnd();
            var def = new StringBuilder("[").Append(System.Text.Json.JsonSerializer.Serialize(index.Name));
            foreach (var c in index.Columns)
                def.Append(',').Append(System.Text.Json.JsonSerializer.Serialize(c.Column));
            def.Append(']');
            w.Append(String.Concat("IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND name = ", NStringText(FullTextProperty), " AND major_id = OBJECT_ID(", tn, ") AND minor_id = COLUMNPROPERTY(OBJECT_ID(", tn, "), "));
            w.Append(String.Concat(NStringText(col), ", 'ColumnId')) EXEC sys.sp_addextendedproperty @name = ", NStringText(FullTextProperty), ", @value = "));
            NString(ref w, def.ToString());
            Levels(ref w, table.Ref.Schema ?? "dbo", table.Ref.Name, col);
            w.StatementEnd();
            var column = String.Concat(Quote(col), " LANGUAGE ", FullTextLanguage(index.Config).ToString(CultureInfo.InvariantCulture));
            // in its own scope: the variable, and the statements are compiled after the column exists
            Exec(ref w, String.Concat(
                "IF NOT EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = OBJECT_ID(", tn, ")) BEGIN DECLARE @q nvarchar(max) = ",
                NStringText(String.Concat("CREATE FULLTEXT INDEX ON ", t, " (", column, ") KEY INDEX ")), " + QUOTENAME(", keyIndex, ") + ",
                NStringText(String.Concat(" ON ", Quote(FullTextCatalog), " WITH (CHANGE_TRACKING = AUTO, STOPLIST = OFF)")), "; EXEC(@q) END ELSE IF NOT EXISTS (",
                InFullTextIndex(tn, NStringText(col)), ") EXEC(", NStringText(String.Concat("ALTER FULLTEXT INDEX ON ", t, " ADD (", column, ")")), ")"));
        }

        static String InFullTextIndex(String tableName, String columnName)
            => String.Concat("SELECT 1 FROM sys.fulltext_index_columns f JOIN sys.columns c ON c.object_id = f.object_id AND c.column_id = f.column_id WHERE f.object_id = OBJECT_ID(", tableName, ") AND c.name = ", columnName);

        /// <summary>
        /// The hidden column (find = a T-SQL expression of its name, NULL when it doesn't exist) leaves the full text index (dropped with its last
        /// column) and the table; orElse = the statement when it doesn't exist
        /// </summary>
        static String DropFullTextText(DbTableRef table, String find, String orElse)
        {
            var t = table.Quoted;
            var tn = NStringText(t);
            return String.Concat(
                "DECLARE @c sysname = ", find, ", @q nvarchar(max); IF @c IS NULL ", orElse ?? "RETURN", "; ELSE BEGIN IF EXISTS (",
                InFullTextIndex(tn, "@c"), ") BEGIN IF (SELECT COUNT(*) FROM sys.fulltext_index_columns WHERE object_id = OBJECT_ID(", tn, ")) = 1 DROP FULLTEXT INDEX ON ", t,
                " ELSE BEGIN SET @q = ", NStringText(String.Concat("ALTER FULLTEXT INDEX ON ", t, " DROP (")), " + QUOTENAME(@c) + N')'; EXEC(@q) END END; SET @q = ",
                NStringText(String.Concat("ALTER TABLE ", t, " DROP COLUMN ")), " + QUOTENAME(@c); EXEC(@q) END");
        }

        /// <summary>
        /// Drop an index that can be a full text index by name (declared as one, or undeclared on a server with full text search: the statement
        /// looks it up and runs dropIndex when it is a plain index). False = nothing written.
        /// </summary>
        bool DropFullText(ref DbSqlWriter w, DbTableDef table, String index, String dropIndex)
        {
            if (!Caps.FullText)
                return false;
            foreach (var ix in table.Indices)
                if (!ix.FullText && String.Equals(ix.Name, index, StringComparison.OrdinalIgnoreCase))
                    return false;
            var find = String.Concat("(SELECT TOP (1) c.name FROM sys.columns c JOIN sys.extended_properties p ON p.class = 1 AND p.major_id = c.object_id AND p.minor_id = c.column_id AND p.name = ", NStringText(FullTextProperty),
                " WHERE c.object_id = OBJECT_ID(", NStringText(table.Ref.Quoted), ") AND JSON_VALUE(CAST(p.value AS nvarchar(4000)), '$[0]') = ", NStringText(index), ")");
            Exec(ref w, DropFullTextText(table.Ref, find, dropIndex));
            return true;
        }

        void DropFullText(ref DbSqlWriter w, DbTableDef table, DbIndexDef index)
            => Exec(ref w, DropFullTextText(table.Ref, String.Concat("(SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(", NStringText(table.Ref.Quoted), ") AND name = ", NStringText(FullTextColumn(index)), ")"), null));

        /// <summary>
        /// The declared full text indexes of a column (ALTER COLUMN needs them dropped, they are created again after it), null = none
        /// </summary>
        List<DbIndexDef> FullTextOf(DbTableDef table, DbColumnDef column)
        {
            List<DbIndexDef> l = null;
            if (Caps.FullText)
                foreach (var ix in table.Indices)
                    if (ix.FullText)
                        foreach (var c in ix.Columns)
                            if (String.Equals(c.Column, column.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                (l ??= new()).Add(ix);
                                break;
                            }
            return l;
        }

        #endregion//DDL

        #region Queries

        static readonly Func<String, String> RewriteContains = ContainsQuery;

        /// <summary>
        /// CONTAINS has its own grammar
        /// </summary>
        internal override Func<String, String> FullTextRewrite(DbIndexDef index) => RewriteContains;

        /// <summary>
        /// The portable grammar as a CONTAINS condition: quick "brown fox" -dog jum* -> "quick" AND "brown fox" AND "jum*" AND NOT "dog".
        /// User text never becomes CONTAINS syntax: it is always quoted. "" matches nothing (an empty condition would be an error).
        /// </summary>
        internal static String ContainsQuery(String query)
        {
            StringBuilder must = null, not = null;
            foreach (var t in DbFullTextQuery.Parse(query))
            {
                var term = Term(t.Text, t.Prefix);
                if (t.Exclude)
                    (not ??= new()).Append(" AND NOT ").Append(term);
                else if (must == null)
                    must = new StringBuilder(term);
                else
                    must.Append(" AND ").Append(term);
            }
            return must == null ? "\"\"" : not == null ? must.ToString() : must.Append(not).ToString();
        }

        static String Term(String clean, bool prefix) => String.Concat("\"", clean, prefix ? "*\"" : "\"");

        /// <summary>
        /// "w1*" AND "w2*"
        /// </summary>
        internal override String PrefixSearchQuery(IReadOnlyList<String> words)
        {
            var sb = new StringBuilder();
            foreach (var word in words)
            {
                var t = DbFullTextQuery.Clean(word);
                if (t != null)
                    sb.Append(sb.Length > 0 ? " AND " : "").Append(Term(t, true));
            }
            return sb.Length == 0 ? "\"\"" : sb.ToString();
        }

        /// <summary>
        /// The hidden column of the searched columns, and the table definition when the columns are typed (null: raw column names, TableData)
        /// </summary>
        static String SearchedColumn(ReadOnlySpan<DbExprArg> args, out DbTableDef table, out String alias)
        {
            table = null;
            alias = null;
            var names = new String[args.Length - 1];
            for (var i = 0; i < names.Length; ++i)
                switch (args[i + 1].Node)
                {
                    case DbColumnNode c:
                        names[i] = c.Column.Name;
                        table = c.Table;
                        alias = c.Alias;
                        break;
                    case DbRawNode r when r.Sql.Length > 2 && r.Sql[0] == '[' && r.Sql[^1] == ']':
                        names[i] = r.Sql.Substring(1, r.Sql.Length - 2).Replace("]]", "]");
                        break;
                    default:
                        return null;
                }
            var col = FullTextColumn(names);
            if (table == null)
                return col;
            foreach (var ix in table.Indices)
                if (ix.FullText && FullTextColumn(ix) == col)
                    return col;
            throw new DbTranslationException(String.Concat("Sql.Match / Sql.MatchRank (", String.Join(", ", names), "): ", table.Ref.Quoted, " has no [DbFullText] index of exactly these columns"), null);
        }

        /// <summary>
        /// CONTAINS(t.[sw_ft_..], @p0); CAST(COALESCE((SELECT sw_r.[RANK] FROM CONTAINSTABLE([s].[t], [sw_ft_..], @p0) sw_r WHERE sw_r.[KEY] = t.[Id]), 0) AS float)
        /// </summary>
        bool FullText(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            if (!Caps.FullText || args.Length < 2)
                return false;
            var col = SearchedColumn(args, out var table, out var alias);
            if (col == null)
                return false;
            if (function != DbSqlFunction.MatchRank)
            {
                w.Append("CONTAINS(");
                if (alias != null)
                {
                    w.Append(alias);
                    w.Append('.');
                }
                QuoteIdentifier(ref w, col.AsSpan());
                w.Append(", ");
                writeArg(ref w, args[0]);
                w.Append(')');
                return true;
            }
            if (table == null)
                return false;
            w.Append("CAST(COALESCE((SELECT sw_r.[RANK] FROM CONTAINSTABLE(");
            w.Table(table.Ref);
            w.Append(", ");
            QuoteIdentifier(ref w, col.AsSpan());
            w.Append(", ");
            writeArg(ref w, args[0]);
            w.Append(") sw_r WHERE sw_r.[KEY] = ");
            // an unqualified name would bind to the columns of CONTAINSTABLE (KEY, RANK) first
            w.Append(alias ?? table.Ref.Quoted);
            w.Append('.');
            QuoteIdentifier(ref w, (FullTextKeyColumn(table) ?? FullTextKey).AsSpan());
            w.Append("), 0) AS float)");
            return true;
        }

        #endregion//Queries
    }
}
