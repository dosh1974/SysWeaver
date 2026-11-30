using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    public abstract partial class DbDialect
    {
        /// <summary>
        /// Render a JSON path node (_docs/09_Json.md). Each provider renders the canonical expressions of the design; the
        /// default refuses (a provider without JSON queries).
        /// </summary>
        internal virtual void Json(ref DbSqlWriter w, DbJsonNode n)
            => throw new DbUsageException(String.Concat("JSON queries are not supported by ", GetType().Name), DbUsageRule.NotSupportedByProvider, null);

        /// <summary>
        /// The text of a (sub) document as the server's JSON type keeps it (SQL Server: no exponents)
        /// </summary>
        internal virtual String JsonDocumentText(String json) => json;

        /// <summary>
        /// The physical indexes of the [DbJsonIndex] paths of a table (_docs/09_Json.md): (index name, one executable DDL text). Created with
        /// the table, and by Ensure when an index of that name is missing (AddIndices). Empty for a provider without JSON indexes.
        /// </summary>
        internal virtual List<(String Name, String Sql)> JsonIndexes(DbTableDef table) => new();

        /// <summary>
        /// Columns the JSON indexes need on the table (SQL Server computed columns): not reported as extra columns
        /// </summary>
        internal virtual bool IsJsonIndexColumn(String column) => false;

        /// <summary>
        /// The text of an expression (index DDL renders the canonical path expressions with the same code as queries)
        /// </summary>
        internal String ExpressionText(DbExprNode n)
        {
            var w = new DbSqlWriter(this, 256);
            try
            {
                WriteExpression(ref w, n);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// A stable physical name for a JSON index object: prefix + 16 hex digits of (table, parts)
        /// </summary>
        internal static String JsonIndexName(String prefix, DbTableDef table, String part)
            => String.Concat(prefix, DbHash.Text(String.Concat(table.Ref.Schema, ".", table.Ref.Name, "|", part)).ToString("x16", System.Globalization.CultureInfo.InvariantCulture));

        /// <summary>
        /// The document of a JSON node in a value position (a column, a sub document)
        /// </summary>
        internal void JsonDoc(ref DbSqlWriter w, DbJsonNode n) => Child(ref w, n.Doc, PrecPrimary, false);

        /// <summary>
        /// A value operand (a parameter, a literal, an expression) in a value position with primary precedence
        /// </summary>
        internal void JsonValue(ref DbSqlWriter w, DbExprNode n) => Child(ref w, n, PrecPrimary, false);

        /// <summary>
        /// A predicate operand (an element predicate of Any) in a predicate position
        /// </summary>
        internal void JsonPredicate(ref DbSqlWriter w, DbExprNode n) => Child(ref w, n, PrecAnd, true);

        /// <summary>
        /// A string literal of the server (escaping per <see cref="Literal{T}"/>)
        /// </summary>
        internal void JsonText(ref DbSqlWriter w, String text) => Literal(ref w, text);

        /// <summary>
        /// The element scalars of the Any predicate being rendered on this thread (rendering is synchronous; dialects are shared), in column
        /// order: an Element node renders as the column of its (path, scalar)
        /// </summary>
        [ThreadStatic]
        internal static List<DbJsonNode> JsonElements;

        /// <summary>
        /// The distinct element scalars (path + kind) of an Any predicate, in first use order
        /// </summary>
        internal static List<DbJsonNode> CollectJsonElements(DbExprNode predicate)
        {
            var l = new List<DbJsonNode>();
            void Walk(DbExprNode n)
            {
                switch (n)
                {
                    case null:
                        return;
                    case DbJsonNode j when j.Op == DbJsonOp.Element:
                        if (JsonElementIndex(l, j) < 0)
                            l.Add(j);
                        return;
                    case DbBinaryNode b:
                        Walk(b.Left);
                        Walk(b.Right);
                        return;
                    case DbUnaryNode u:
                        Walk(u.Operand);
                        return;
                    case DbCastNode c:
                        Walk(c.Value);
                        return;
                    case DbFunctionNode f:
                        foreach (var a in f.Args)
                            Walk(a);
                        return;
                    case DbCaseNode c:
                        foreach (var (wh, th) in c.Cases)
                        {
                            Walk(wh);
                            Walk(th);
                        }
                        Walk(c.Else);
                        return;
                    case DbConcatNode c:
                        foreach (var p in c.Parts)
                            Walk(p);
                        return;
                    case DbInListNode i:
                        Walk(i.Value);
                        return;
                }
            }
            Walk(predicate);
            return l;
        }

        /// <summary>
        /// The index of an element scalar (same path and kind) in a list, -1 when absent
        /// </summary>
        internal static int JsonElementIndex(List<DbJsonNode> l, DbJsonNode e)
        {
            if (l == null)
                return -1;
            var p = e.Path.SqlJson();
            for (var i = 0; i < l.Count; ++i)
                if (l[i].Scalar == e.Scalar && l[i].Length == e.Length && l[i].Path.SqlJson() == p)
                    return i;
            return -1;
        }
    }
}
