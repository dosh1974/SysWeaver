using System;
using System.Collections.Generic;
using System.Text;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// Full text search on SQLite (FTS5, _docs/06_Providers.md 9.4): a [DbFullText] index is the FTS5 table "{table}_ft_{index}" over the
    /// table's rows (external content: the text stays in the table, the FTS table keeps the index), kept up to date by three triggers
    /// (insert, delete, update of the indexed columns). Tokens: unicode61 (case insensitive, accent sensitive), no stemming, no stop words.
    /// Sql.Match is "rowid IN (SELECT rowid FROM ft WHERE ft MATCH ?)", Sql.MatchRank -bm25 of the row (0 when it doesn't match); the portable
    /// query grammar is rewritten to an FTS5 query where every term is a quoted string (a user's text is never FTS5 syntax).
    /// </summary>
    public sealed partial class SqliteDialect
    {
        /// <summary>
        /// The FTS5 table of a full text index
        /// </summary>
        internal static String FullTextTable(String table, String index) => String.Concat(table, "_ft_", index);

        /// <summary>
        /// The tokenizer of every full text index
        /// </summary>
        internal const String FullTextTokenizer = "unicode61 remove_diacritics 0";

        static String FtsString(String text) => String.Concat("\"", text.Replace("\"", "\"\""), "\"");

        /// <summary>
        /// The portable grammar as an FTS5 query: required terms joined with AND, exclusions with NOT, a prefix as "w"*, a phrase as "a b".
        /// Nothing required: "" (matches nothing).
        /// </summary>
        internal static String FtsQuery(String query)
        {
            var terms = DbFullTextQuery.Parse(query);
            if (terms.Count == 0)
                return "\"\"";
            var sb = new StringBuilder();
            foreach (var t in terms)
            {
                if (t.Exclude)
                    continue;
                if (sb.Length > 0)
                    sb.Append(" AND ");
                sb.Append(FtsString(t.Text));
                if (t.Prefix)
                    sb.Append('*');
            }
            foreach (var t in terms)
            {
                if (!t.Exclude)
                    continue;
                sb.Append(" NOT ").Append(FtsString(t.Text));
                if (t.Prefix)
                    sb.Append('*');
            }
            return sb.ToString();
        }

        static readonly Func<String, String> FtsRewrite = FtsQuery;

        internal override Func<String, String> FullTextRewrite(DbIndexDef index) => FtsRewrite;

        /// <summary>
        /// Every word required, as a prefix: "w1"* AND "w2"*
        /// </summary>
        internal override String PrefixSearchQuery(IReadOnlyList<String> words)
        {
            if (words.Count == 0)
                return "\"\"";
            var parts = new String[words.Count];
            for (var i = 0; i < parts.Length; ++i)
                parts[i] = FtsString(words[i]) + "*";
            return String.Join(" AND ", parts);
        }

        /// <summary>
        /// CREATE VIRTUAL TABLE IF NOT EXISTS "s"."t_ft_ix" USING fts5("a", "b", content='t', content_rowid='rowid', tokenize='unicode61
        /// remove_diacritics 0'); the insert / delete / update triggers; populate: INSERT INTO ft(ft) VALUES ('rebuild') (an existing table's rows)
        /// </summary>
        void FullTextDdl(ref DbSqlWriter w, DbTableRef t, DbIndexDef index, bool populate)
        {
            var ft = FullTextTable(t.Name, index.Name);
            var cols = new List<String>();
            foreach (var c in index.Columns)
                cols.Add(Quote(c.Column));
            var list = String.Join(", ", cols);
            var newList = String.Join(", ", cols.ConvertAll(c => "new." + c));
            var oldList = String.Join(", ", cols.ConvertAll(c => "old." + c));
            var qft = Quote(ft);
            var qt = Quote(t.Name);
            w.Append("CREATE VIRTUAL TABLE IF NOT EXISTS ");
            IndexName(ref w, t, ft);
            w.Append(String.Concat(" USING fts5(", list, ", content=", TextLiteral(t.Name), ", content_rowid='rowid', tokenize='", FullTextTokenizer, "')"));
            w.StatementEnd();
            w.Append("CREATE TRIGGER IF NOT EXISTS ");
            IndexName(ref w, t, ft + "_ai");
            w.Append(String.Concat(" AFTER INSERT ON ", qt, " BEGIN INSERT INTO ", qft, " (rowid, ", list, ") VALUES (new.rowid, ", newList, "); END"));
            w.StatementEnd();
            w.Append("CREATE TRIGGER IF NOT EXISTS ");
            IndexName(ref w, t, ft + "_ad");
            w.Append(String.Concat(" AFTER DELETE ON ", qt, " BEGIN INSERT INTO ", qft, " (", qft, ", rowid, ", list, ") VALUES ('delete', old.rowid, ", oldList, "); END"));
            w.StatementEnd();
            w.Append("CREATE TRIGGER IF NOT EXISTS ");
            IndexName(ref w, t, ft + "_au");
            w.Append(String.Concat(" AFTER UPDATE OF ", list, " ON ", qt, " BEGIN INSERT INTO ", qft, " (", qft, ", rowid, ", list, ") VALUES ('delete', old.rowid, ", oldList,
                "); INSERT INTO ", qft, " (rowid, ", list, ") VALUES (new.rowid, ", newList, "); END"));
            if (!populate)
                return;
            w.StatementEnd();
            w.Append("INSERT INTO ");
            IndexName(ref w, t, ft);
            w.Append(String.Concat(" (", qft, ") VALUES ('rebuild')"));
        }

        /// <summary>
        /// DROP TABLE IF EXISTS "s"."t_ft_ix" (and its triggers): nothing when the index isn't a full text index
        /// </summary>
        void DropFullText(ref DbSqlWriter w, DbTableRef t, String index)
        {
            var ft = FullTextTable(t.Name, index);
            foreach (var suffix in new[] { "_ai", "_ad", "_au" })
            {
                w.StatementEnd();
                w.Append("DROP TRIGGER IF EXISTS ");
                IndexName(ref w, t, ft + suffix);
            }
            w.StatementEnd();
            w.Append("DROP TABLE IF EXISTS ");
            IndexName(ref w, t, ft);
        }

        /// <summary>
        /// The searched FTS table and the row's rowid of Sql.Match / MatchRank (args[1..]: the index columns of one table; raw columns of
        /// TableData carry their table and index, DbRawNode.FullTextTable / FullTextIndex)
        /// </summary>
        void FullTextTarget(ReadOnlySpan<DbExprArg> args, out String ftQualified, out String ft, out String rowid)
        {
            if (args.Length > 1 && args[1].Node is DbRawNode { FullTextTable: { } rt, FullTextIndex: { } rix })
            {
                ft = Quote(FullTextTable(rt.Name, rix));
                ftQualified = rt.Schema == null ? ft : String.Concat(Quote(rt.Schema), ".", ft);
                rowid = String.Concat(rt.Quoted, ".rowid");
                return;
            }
            DbTableDef table = null;
            String alias = null;
            var names = new String[args.Length - 1];
            for (var i = 1; i < args.Length; ++i)
            {
                if (args[i].Node is not DbColumnNode c || c.Table == null)
                    throw new DbTranslationException("Sql.Match on SQLite needs the columns of a [DbFullText] index of the table", null);
                table = c.Table;
                alias = c.Alias;
                names[i - 1] = c.Column.Name;
            }
            var index = DbFullTextQuery.FindIndex(table, names)
                ?? throw new DbTranslationException(String.Concat(table.Ref.Quoted, " has no [DbFullText] index of exactly these columns (", String.Join(", ", names), ")"), null);
            ft = Quote(FullTextTable(table.Ref.Name, index.Name));
            ftQualified = table.Ref.Schema == null ? ft : String.Concat(Quote(table.Ref.Schema), ".", ft);
            rowid = alias == null ? String.Concat(table.Ref.Quoted, ".rowid") : String.Concat(Quote(alias), ".rowid");
        }

        bool FullTextFunction(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            FullTextTarget(args, out var qualified, out var ft, out var rowid);
            if (function == DbSqlFunction.MatchRank)
            {
                // bm25 is negative, better matches lower: negated, 0 for a row that doesn't match
                w.Append(String.Concat("COALESCE((SELECT -bm25(", ft, ") FROM ", qualified, " WHERE ", ft, " MATCH "));
                writeArg(ref w, args[0]);
                w.Append(String.Concat(" AND rowid = ", rowid, "), 0)"));
                return true;
            }
            w.Append(String.Concat(rowid, " IN (SELECT rowid FROM ", qualified, " WHERE ", ft, " MATCH "));
            writeArg(ref w, args[0]);
            w.Append(')');
            return true;
        }
    }
}
