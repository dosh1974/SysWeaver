using System;
using System.Collections.Generic;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// JSON documents on SQLite (JSON TEXT columns, _docs/09_Json.md): json_type / json_extract for typed paths (strict: a string "42" is no
    /// number, the canonical expressions of the path indexes), json_each for array tests and element predicates, json_set / json_remove for
    /// updates. Dates in documents are ISO texts: a DateTimeOffset path reads as ticks (swdb_iso_ticks).
    /// </summary>
    public sealed partial class SqliteDialect
    {
        internal override void Json(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Op)
            {
                case DbJsonOp.Value:
                    Scalar(ref w, DocText(n), PathText(n.Path.SqlJson()), n);
                    return;
                case DbJsonOp.Element:
                    if (Elements == 0)
                        throw new DbTranslationException("A JSON element outside its Any predicate", null);
                    if (n.Path.Steps.Count == 0)
                    {
                        RootElement(ref w, n);
                        return;
                    }
                    w.Append("CASE WHEN sw_j.type IN ('object', 'array') THEN ");
                    Scalar(ref w, "sw_j.value", PathText(n.Path.SqlJson()), n);
                    w.Append(" END");
                    return;
                case DbJsonOp.Query:
                    // the JSON text of the value (strings quoted), NULL for a missing path or a JSON null
                    w.Append("NULLIF(");
                    JsonDoc(ref w, n);
                    w.Append(" -> ");
                    w.Append(PathText(n.Path.SqlJson()));
                    w.Append(", 'null')");
                    return;
                case DbJsonOp.Exists:
                    w.Append("(json_type(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    w.Append(PathText(n.Path.SqlJson()));
                    w.Append(") IS NOT NULL)");
                    return;
                case DbJsonOp.Count:
                    {
                        var d = DocText(n);
                        var p = PathText(n.Path.SqlJson());
                        w.Append(String.Concat("CASE WHEN json_type(", d, ", ", p, ") = 'array' THEN json_array_length(", d, ", ", p, ") END"));
                        return;
                    }
                case DbJsonOp.Contains:
                    {
                        // an ARRAY containing the value (a scalar / object / null / missing path never matches)
                        var d = DocText(n);
                        var p = PathText(n.Path.SqlJson());
                        w.Append(n.Positive ? "(" : "COALESCE(");
                        w.Append(String.Concat("json_type(", d, ", ", p, ") = 'array' AND EXISTS (SELECT 1 FROM json_each(", d, ", ", p, ") AS sw_c WHERE sw_c.type NOT IN ('object', 'array') AND sw_c.atom = "));
                        JsonValue(ref w, n.Arg);
                        w.Append(n.Positive ? "))" : "), 0)");
                        return;
                    }
                case DbJsonOp.Set:
                    SetPath(ref w, n);
                    return;
                case DbJsonOp.Remove:
                    w.Append("json_remove(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    w.Append(PathText(n.Path.SqlJson()));
                    w.Append(')');
                    return;
                case DbJsonOp.Any:
                    {
                        var d = DocText(n);
                        var p = PathText(n.Path.SqlJson());
                        if (n.Arg == null)
                        {
                            w.Append(String.Concat("COALESCE(json_type(", d, ", ", p, ") = 'array' AND json_array_length(", d, ", ", p, ") > 0, 0)"));
                            return;
                        }
                        w.Append(String.Concat("EXISTS (SELECT 1 FROM json_each(", d, ", ", p, ") AS sw_j WHERE json_type(", d, ", ", p, ") = 'array' AND ("));
                        ++Elements;
                        try
                        {
                            JsonPredicate(ref w, n.Arg);
                        }
                        finally
                        {
                            --Elements;
                        }
                        w.Append("))");
                        return;
                    }
            }
            throw new ArgumentOutOfRangeException(nameof(n), n.Op, "Unknown JSON operation");
        }

        /// <summary>
        /// The nesting of element predicates (sw_j is the element row of the innermost)
        /// </summary>
        [ThreadStatic]
        static int Elements;

        /// <summary>
        /// A JSON path as a string literal
        /// </summary>
        static String PathText(String path) => String.Concat("'", path.Replace("'", "''"), "'");

        /// <summary>
        /// The document of a node as text (a column, or a parameter: numbered placeholders can repeat)
        /// </summary>
        String DocText(DbJsonNode n)
        {
            var d = new DbSqlWriter(this, 64);
            try
            {
                JsonDoc(ref d, n);
                return d.ToText();
            }
            finally
            {
                d.Dispose();
            }
        }

        /// <summary>
        /// The typed value of a path (identical in queries and the expression index): NULL for another JSON type (strict), a missing path or
        /// a JSON null
        /// </summary>
        static void Scalar(ref DbSqlWriter w, String d, String p, DbJsonNode n)
        {
            var type = String.Concat("json_type(", d, ", ", p, ")");
            var value = String.Concat("json_extract(", d, ", ", p, ")");
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                    {
                        var guard = n.Length > 0 ? String.Concat(" AND length(", value, ") <= ", n.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)) : "";
                        // a DateTime text without the trailing Z: shortest fractions then sort in time order
                        w.Append(String.Concat("CASE WHEN ", type, " = 'text'", guard, " THEN ", n.Utc ? String.Concat("rtrim(", value, ", 'Z')") : value, " END"));
                        return;
                    }
                case DbJsonScalar.Instant:
                    w.Append(String.Concat("CASE WHEN ", type, " = 'text' THEN swdb_iso_ticks(", value, ") END"));
                    return;
                case DbJsonScalar.Bool:
                    w.Append(String.Concat("CASE ", type, " WHEN 'true' THEN 1 WHEN 'false' THEN 0 END"));
                    return;
                case DbJsonScalar.Integer:
                    // an integral real (5.0) is an integer too
                    w.Append(String.Concat("CASE ", type, " WHEN 'integer' THEN ", value, " WHEN 'real' THEN CASE WHEN ", value, " = CAST(", value, " AS INTEGER) THEN CAST(", value, " AS INTEGER) END END"));
                    return;
                default:
                    w.Append(String.Concat("CASE WHEN ", type, " IN ('integer', 'real') THEN ", value, " END"));
                    return;
            }
        }

        /// <summary>
        /// The element itself (a Contains like predicate on scalar elements): json_each's type and atom
        /// </summary>
        static void RootElement(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                    {
                        var guard = n.Length > 0 ? String.Concat(" AND length(sw_j.atom) <= ", n.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)) : "";
                        w.Append(String.Concat("CASE WHEN sw_j.type = 'text'", guard, " THEN ", n.Utc ? "rtrim(sw_j.atom, 'Z')" : "sw_j.atom", " END"));
                        return;
                    }
                case DbJsonScalar.Instant:
                    w.Append("CASE WHEN sw_j.type = 'text' THEN swdb_iso_ticks(sw_j.atom) END");
                    return;
                case DbJsonScalar.Bool:
                    w.Append("CASE sw_j.type WHEN 'true' THEN 1 WHEN 'false' THEN 0 END");
                    return;
                case DbJsonScalar.Integer:
                    w.Append("CASE sw_j.type WHEN 'integer' THEN sw_j.atom WHEN 'real' THEN CASE WHEN sw_j.atom = CAST(sw_j.atom AS INTEGER) THEN CAST(sw_j.atom AS INTEGER) END END");
                    return;
                default:
                    w.Append("CASE WHEN sw_j.type IN ('integer', 'real') THEN sw_j.atom END");
                    return;
            }
        }

        /// <summary>
        /// json_set(parents, path, value): every missing / non object parent becomes {} first, innermost last (CASE WHEN json_type(d, parent) =
        /// 'object' THEN d ELSE json_set(d, parent, json_object()) END: only results of JSON functions are inserted as JSON, so the CASE wraps the
        /// documents); a JSON value goes through json(?), a bool is the JSON literal, a NULL is the JSON null
        /// </summary>
        void SetPath(ref DbSqlWriter w, DbJsonNode n)
        {
            var steps = n.Path.Steps;
            var doc = DocText(n);
            for (var j = 1; j < steps.Count; ++j)
            {
                if (steps[j].IsIndex)
                    continue;
                var parent = PathText(n.Path.Prefix(j).SqlJson());
                doc = String.Concat("CASE WHEN json_type(", doc, ", ", parent, ") = 'object' THEN ", doc, " ELSE json_set(", doc, ", ", parent, ", json_object()) END");
            }
            w.Append("json_set(");
            w.Append(doc);
            w.Append(", ");
            w.Append(PathText(n.Path.SqlJson()));
            w.Append(", ");
            switch (n.Scalar)
            {
                case DbJsonScalar.Json:
                    w.Append("json(COALESCE(");
                    JsonValue(ref w, n.Arg);
                    w.Append(", 'null'))");
                    break;
                case DbJsonScalar.Bool:
                    w.Append("json(CASE ");
                    JsonValue(ref w, n.Arg);
                    w.Append(" WHEN 1 THEN 'true' WHEN 0 THEN 'false' ELSE 'null' END)");
                    break;
                default:
                    JsonValue(ref w, n.Arg);
                    break;
            }
            w.Append(')');
        }

        /// <summary>
        /// [DbJsonIndex]: an expression index on the canonical expression per scalar path; array paths have no index (SQLite indexes one value
        /// per row: Contains scans)
        /// </summary>
        internal override List<(String Name, String Sql)> JsonIndexes(DbTableDef table)
        {
            var l = new List<(String, String)>();
            foreach (var ix in table.JsonIndices)
            {
                if (ix.IsArray)
                    continue;
                var name = String.Concat("jx_", ix.Hash);
                var w = new DbSqlWriter(this, 256);
                try
                {
                    w.Append("CREATE INDEX IF NOT EXISTS ");
                    IndexName(ref w, table.Ref, PhysicalIndexName(table.Ref.Name, name));
                    w.Append(" ON ");
                    QuoteIdentifier(ref w, table.Ref.Name.AsSpan());
                    w.Append(" ((");
                    // unqualified: an index expression can't name its table's schema
                    w.Append(ExpressionText(ix.Value).Replace(String.Concat(table.Ref.Quoted, "."), ""));
                    w.Append("))");
                    l.Add((name, w.ToText()));
                }
                finally
                {
                    w.Dispose();
                }
            }
            return l;
        }
    }
}
