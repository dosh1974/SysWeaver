using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// JSON documents on PostgreSql (jsonb, _docs/09_Json.md): #>> / #> on quoted text array paths, strict jsonpath for typed numbers and
    /// element predicates, root containment (@>) for Contains (the column's GIN jsonb_path_ops index)
    /// </summary>
    public sealed partial class PostgreSqlDialect
    {
        internal override void Json(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Op)
            {
                case DbJsonOp.Value:
                    JsonScalar(ref w, n);
                    return;
                case DbJsonOp.Element:
                    if (!ElementRows)
                        throw new DbTranslationException("A JSON element outside its Any predicate", null);
                    JsonScalar(ref w, n.At(ElementRow, n.Path, DbJsonOp.Value));
                    return;
                case DbJsonOp.Query:
                    w.Append("NULLIF(");
                    Sub(ref w, n);
                    w.Append(", 'null'::jsonb)");
                    return;
                case DbJsonOp.Exists:
                    // strict: lax would unwrap arrays ($.a.x matches {"a":[{"x":1}]}); silent: a missing step is no error
                    w.Append("(jsonb_path_exists(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson("strict "));
                    w.Append(", '{}', true) IS TRUE)");
                    return;
                case DbJsonOp.Count:
                    w.Append("CASE WHEN jsonb_typeof(");
                    Sub(ref w, n);
                    w.Append(") = 'array' THEN jsonb_array_length(");
                    Sub(ref w, n);
                    w.Append(") END");
                    return;
                case DbJsonOp.Contains:
                    Contains(ref w, n);
                    return;
                case DbJsonOp.Set:
                    SetPath(ref w, n);
                    return;
                case DbJsonOp.Remove:
                    w.Append('(');
                    JsonDoc(ref w, n);
                    w.Append(" #- ");
                    JsonText(ref w, n.Path.PgArray());
                    w.Append(')');
                    return;
                case DbJsonOp.Any:
                    if (n.Arg == null)
                    {
                        w.Append("COALESCE(jsonb_typeof(");
                        Sub(ref w, n);
                        w.Append(") = 'array' AND jsonb_array_length(");
                        Sub(ref w, n);
                        w.Append(") > 0, false)");
                        return;
                    }
                    AnyElement(ref w, n);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(n), n.Op, "Unknown JSON operation");
        }

        /// <summary>
        /// doc #> '{"a","b"}' (the sub document, also JSON null)
        /// </summary>
        void Sub(ref DbSqlWriter w, DbJsonNode n)
        {
            w.Append('(');
            JsonDoc(ref w, n);
            w.Append(" #> ");
            JsonText(ref w, n.Path.PgArray());
            w.Append(')');
        }

        /// <summary>
        /// The canonical typed expression of a path (identical in queries and the expression index)
        /// </summary>
        void JsonScalar(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                    if (n.Length > 0)
                    {
                        // R1c: a value longer than n reads as NULL (and never fails an index write: btree rows are limited)
                        w.Append(n.Utc ? "(rtrim(CASE WHEN length(" : "(CASE WHEN length(");
                        Text(ref w, n);
                        w.Append(") <= ");
                        w.Append(n.Length);
                        w.Append(" THEN ");
                        Text(ref w, n);
                        // a DateTime text without the trailing Z: shortest fractions then sort in time order
                        w.Append(n.Utc ? " END, 'Z') COLLATE \"C\")" : " END COLLATE \"C\")");
                        return;
                    }
                    w.Append('(');
                    Text(ref w, n);
                    w.Append(" COLLATE \"C\")");
                    return;
                case DbJsonScalar.Instant:
                    // NULL for a text that is no date time (a cast would be an error)
                    w.Append("(CASE WHEN ");
                    Text(ref w, n);
                    w.Append(" ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}([.][0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})$' THEN ");
                    Text(ref w, n);
                    w.Append("::timestamptz END)");
                    return;
                case DbJsonScalar.Bool:
                    w.Append("CASE jsonb_typeof(");
                    Sub(ref w, n);
                    w.Append(") WHEN 'boolean' THEN ");
                    Sub(ref w, n);
                    w.Append(" = 'true'::jsonb END");
                    return;
            }
            // numbers: strict jsonpath with a type filter (a string "42" or a non integer is NULL, never a cast error)
            var filter = n.Scalar == DbJsonScalar.Integer
                ? " ? (@.type() == \"number\" && @ == @.floor() && @ >= -9223372036854775808 && @ <= 9223372036854775807)"
                : " ? (@.type() == \"number\")";
            w.Append("((jsonb_path_query_first(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson("strict ", filter));
            w.Append(", '{}', true))::");
            w.Append(n.Scalar switch
            {
                DbJsonScalar.Integer => "bigint",
                DbJsonScalar.Decimal => "numeric",
                _ => "float8",
            });
            w.Append(')');
        }

        /// <summary>
        /// Nested jsonb_set: missing / non object parents become {} (R5), then the value; jsonb_set is STRICT (a NULL value would null the whole
        /// document): a NULL value is the JSON null
        /// </summary>
        void SetPath(ref DbSqlWriter w, DbJsonNode n)
        {
            var steps = n.Path.Steps;
            var parents = new System.Collections.Generic.List<int>();
            for (var j = 1; j < steps.Count; ++j)
                if (!steps[j].IsIndex)
                    parents.Add(j);
            w.Append("jsonb_set(");
            for (var i = 0; i < parents.Count; ++i)
                w.Append("jsonb_set(");
            JsonDoc(ref w, n);
            foreach (var j in parents)
            {
                var parent = n.Path.Prefix(j).PgArray();
                w.Append(", ");
                JsonText(ref w, parent);
                w.Append(", CASE WHEN jsonb_typeof(");
                JsonDoc(ref w, n);
                w.Append(" #> ");
                JsonText(ref w, parent);
                w.Append(") = 'object' THEN ");
                JsonDoc(ref w, n);
                w.Append(" #> ");
                JsonText(ref w, parent);
                w.Append(" ELSE '{}'::jsonb END, true)");
            }
            w.Append(", ");
            JsonText(ref w, n.Path.PgArray());
            w.Append(", COALESCE(");
            if (n.Scalar == DbJsonScalar.Json)
            {
                JsonValue(ref w, n.Arg);
                w.Append("::jsonb");
            }
            else
            {
                w.Append("to_jsonb(");
                JsonValue(ref w, n.Arg);
                w.Append(n.Scalar switch
                {
                    DbJsonScalar.Integer => "::bigint",
                    DbJsonScalar.Decimal => "::numeric",
                    DbJsonScalar.Double => "::float8",
                    DbJsonScalar.Bool => "::boolean",
                    _ => "::text",
                });
                w.Append(')');
            }
            w.Append(", 'null'::jsonb), true)");
        }

        /// <summary>
        /// (doc #>> '{"a"}')
        /// </summary>
        void Text(ref DbSqlWriter w, DbJsonNode n)
        {
            w.Append('(');
            JsonDoc(ref w, n);
            w.Append(" #>> ");
            JsonText(ref w, n.Path.PgArray());
            w.Append(')');
        }

        /// <summary>
        /// Root containment doc @> {"a":{"b":[v]}} (uses the column's GIN index; false for a scalar / object / missing path); a path with an
        /// array index can't be a containment: strict jsonpath then
        /// </summary>
        void Contains(ref DbSqlWriter w, DbJsonNode n)
        {
            var steps = n.Path.Steps;
            var indexed = false;
            foreach (var s in steps)
                indexed |= s.IsIndex;
            if (indexed)
            {
                w.Append("(jsonb_path_exists(");
                JsonDoc(ref w, n);
                w.Append(", ");
                JsonText(ref w, n.Path.SqlJson("strict ", "[*] ? (@ == $v)"));
                w.Append(", jsonb_build_object('v', ");
                JsonValue(ref w, n.Arg);
                w.Append("), true) IS TRUE)");
                return;
            }
            if (!n.Positive)
                w.Append("COALESCE(");
            else
                w.Append('(');
            JsonDoc(ref w, n);
            w.Append(" @> ");
            foreach (var s in steps)
            {
                w.Append("jsonb_build_object(");
                JsonText(ref w, s.Name);
                w.Append(", ");
            }
            w.Append("jsonb_build_array(");
            JsonValue(ref w, n.Arg);
            w.Append(')');
            for (var i = 0; i < steps.Count; ++i)
                w.Append(')');
            w.Append(n.Positive ? ")" : ", false)");
        }

        /// <summary>
        /// jsonb_path_exists(doc, 'strict $.a[*] ? (pred)', jsonb_build_object('v0', $1, ...), true) IS TRUE: the element predicate as a
        /// jsonpath filter (typed: a string never equals a number; strings compare by code point)
        /// </summary>
        void AnyElement(ref DbSqlWriter w, DbJsonNode n)
        {
            foreach (var e in CollectJsonElements(n.Arg))
                if (e.Utc || e.Scalar == DbJsonScalar.Instant)
                {
                    AnyRow(ref w, n);
                    return;
                }
            var vars = new List<DbExprNode>();
            var sb = new StringBuilder();
            Filter(sb, n.Arg, vars);
            w.Append("(jsonb_path_exists(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson("strict ", String.Concat("[*] ? (", sb.ToString(), ")")));
            w.Append(", ");
            if (vars.Count == 0)
                w.Append("'{}'");
            else
            {
                w.Append("jsonb_build_object(");
                for (var i = 0; i < vars.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    w.Append("'v");
                    w.Append(i);
                    w.Append("', ");
                    JsonValue(ref w, vars[i]);
                }
                w.Append(')');
            }
            w.Append(", true) IS TRUE)");
        }

        /// <summary>
        /// The element of the rows of <see cref="AnyRow"/> as a document
        /// </summary>
        static readonly DbColumnNode ElementRow = new() { Column = new DbColumnDef { Name = "v", Quoted = "v" }, Alias = "sw_j", Type = new DbColumnType(DbTypeKind.Json) };

        [ThreadStatic]
        static bool ElementRows;

        /// <summary>
        /// EXISTS (SELECT 1 FROM jsonb_array_elements(array) AS sw_j(v) WHERE predicate): an element predicate with date times (jsonpath can't compare
        /// them in time order); false for a missing / non array path
        /// </summary>
        void AnyRow(ref DbSqlWriter w, DbJsonNode n)
        {
            w.Append("EXISTS (SELECT 1 FROM jsonb_array_elements(CASE WHEN jsonb_typeof(");
            Sub(ref w, n);
            w.Append(") = 'array' THEN ");
            Sub(ref w, n);
            w.Append(" ELSE '[]'::jsonb END) AS sw_j(v) WHERE ");
            var saved = ElementRows;
            ElementRows = true;
            try
            {
                JsonPredicate(ref w, n.Arg);
            }
            finally
            {
                ElementRows = saved;
            }
            w.Append(')');
        }

        static String Relative(DbJsonNode e) => "@" + e.Path.SqlJson().Substring(1);

        /// <summary>
        /// A predicate of element scalars as jsonpath (comparisons with values, AND / OR / NOT, IS [NOT] NULL)
        /// </summary>
        static void Filter(StringBuilder sb, DbExprNode p, List<DbExprNode> vars)
        {
            switch (p)
            {
                case DbBinaryNode { Op: DbBinaryOp.And or DbBinaryOp.Or } b:
                    sb.Append('(');
                    Filter(sb, b.Left, vars);
                    sb.Append(b.Op == DbBinaryOp.And ? " && " : " || ");
                    Filter(sb, b.Right, vars);
                    sb.Append(')');
                    return;
                case DbUnaryNode { Op: DbUnaryOp.Not } u:
                    sb.Append("!(");
                    Filter(sb, u.Operand, vars);
                    sb.Append(')');
                    return;
                case DbUnaryNode { Op: DbUnaryOp.IsNull or DbUnaryOp.IsNotNull, Operand: DbJsonNode { Op: DbJsonOp.Element } e } u:
                    // R1: missing and JSON null are both "null"
                    var r = Relative(e);
                    sb.Append(u.Op == DbUnaryOp.IsNull ? String.Concat("(!exists(", r, ") || ", r, " == null)") : String.Concat("(exists(", r, ") && ", r, " != null)"));
                    return;
                case DbJsonNode { Op: DbJsonOp.Element, Scalar: DbJsonScalar.Bool } e:
                    sb.Append(Relative(e)).Append(" == true");
                    return;
                case DbBinaryNode b when Compare(b.Op) is { } op:
                    {
                        if (b.Left is DbJsonNode { Op: DbJsonOp.Element } l)
                        {
                            sb.Append(Relative(l)).Append(op);
                            Operand(sb, b.Right, vars);
                            return;
                        }
                        if (b.Right is DbJsonNode { Op: DbJsonOp.Element } r2)
                        {
                            Operand(sb, b.Left, vars);
                            sb.Append(op).Append(Relative(r2));
                            return;
                        }
                        break;
                    }
            }
            throw new DbTranslationException(String.Concat("The JSON element predicate \"", p.ToString(), "\" can't be translated: compare element members with values, combine with && / || / !"), null);
        }

        static String Compare(DbBinaryOp op) => op switch
        {
            DbBinaryOp.Equal => " == ",
            DbBinaryOp.NotEqual => " != ",
            DbBinaryOp.Less => " < ",
            DbBinaryOp.LessOrEqual => " <= ",
            DbBinaryOp.Greater => " > ",
            DbBinaryOp.GreaterOrEqual => " >= ",
            _ => null,
        };

        /// <summary>
        /// A value operand: a parameter becomes a jsonpath variable ($v0 ...), literals are written as jsonpath literals
        /// </summary>
        static void Operand(StringBuilder sb, DbExprNode v, List<DbExprNode> vars)
        {
            if (v is DbCastNode c)
                v = c.Value;
            if (v is DbLiteralNode lit)
            {
                switch (lit.Value)
                {
                    case null:
                        sb.Append("null");
                        return;
                    case bool b:
                        sb.Append(b ? "true" : "false");
                        return;
                    case String s:
                        sb.Append('"');
                        foreach (var ch in s)
                        {
                            if (ch == '"' || ch == '\\')
                                sb.Append('\\');
                            sb.Append(ch);
                        }
                        sb.Append('"');
                        return;
                    case IFormattable f:
                        sb.Append(f.ToString(null, CultureInfo.InvariantCulture));
                        return;
                }
            }
            if (v is DbJsonNode)
                throw new DbTranslationException("A JSON element predicate can compare an element member with a value only", null);
            sb.Append("$v").Append(vars.Count.ToString(CultureInfo.InvariantCulture));
            vars.Add(v);
        }

        /// <summary>
        /// [DbJsonIndex]: an expression index on the canonical expression per scalar path; ONE GIN (jsonb_path_ops) per column with array
        /// paths (the root containment of Contains uses it)
        /// </summary>
        internal override List<(String Name, String Sql)> JsonIndexes(DbTableDef table)
        {
            var l = new List<(String, String)>();
            var gin = new HashSet<String>();
            foreach (var ix in table.JsonIndices)
            {
                if (ix.IsArray)
                {
                    if (!gin.Add(ix.Column.Name))
                        continue;
                    var g = JsonIndexName("jx_", table, ix.Column.Name + "|gin");
                    l.Add((g, String.Concat("CREATE INDEX ", Quote(g), " ON ", table.Ref.Quoted, " USING GIN (", Quote(ix.Column.Name), " jsonb_path_ops)")));
                    continue;
                }
                var name = String.Concat("jx_", ix.Hash);
                l.Add((name, String.Concat("CREATE INDEX ", Quote(name), " ON ", table.Ref.Quoted, " ((", ExpressionText(ix.Value), "))")));
            }
            return l;
        }
    }
}
