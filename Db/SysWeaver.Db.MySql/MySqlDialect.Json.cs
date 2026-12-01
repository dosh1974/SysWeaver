using System;
using System.Globalization;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// JSON documents on MySql 8.0.21+ (_docs/09_Json.md): JSON_VALUE ... RETURNING for typed paths (the canonical expressions of the path
    /// indexes), MEMBER OF / JSON_TYPE for array tests, JSON_TABLE for element predicates.
    /// MariaDB 10.6+ (JSON is LONGTEXT): CAST(JSON_VALUE(doc, path) AS type) for typed paths, JSON_CONTAINS for array tests, JSON_EXTRACT(v, '$')
    /// where MySql casts to JSON, nested JSON_SET for missing parents, no path indexes (no functional indexes).
    /// </summary>
    public sealed partial class MySqlDialect
    {
        internal override void Json(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Op)
            {
                case DbJsonOp.Value:
                    JsonScalar(ref w, n);
                    return;
                case DbJsonOp.Element:
                    {
                        var i = JsonElementIndex(JsonElements, n);
                        if (i < 0)
                            throw new InvalidOperationException("A JSON element outside its Any predicate");
                        var col = String.Concat("sw_j.c", i.ToString(CultureInfo.InvariantCulture));
                        if (n.Scalar == DbJsonScalar.Bool)
                        {
                            w.Append(String.Concat("CASE JSON_TYPE(", col, ") WHEN 'BOOLEAN' THEN ", col, MariaDb ? " = 'true' END" : " = CAST('true' AS JSON) END"));
                            return;
                        }
                        Time(ref w, n, col);
                        return;
                    }
                case DbJsonOp.Query:
                    w.Append("NULLIF(");
                    Extract(ref w, n, n.Path);
                    w.Append(MariaDb ? ", 'null')" : ", CAST('null' AS JSON))");
                    return;
                case DbJsonOp.Exists:
                    if (!n.Positive)
                        w.Append("COALESCE(");
                    w.Append("JSON_CONTAINS_PATH(");
                    JsonDoc(ref w, n);
                    w.Append(", 'one', ");
                    PathText(ref w, n.Path.SqlJson());
                    w.Append(')');
                    if (!n.Positive)
                        w.Append(", 0)");
                    return;
                case DbJsonOp.Count:
                    w.Append("CASE WHEN JSON_TYPE(");
                    Extract(ref w, n, n.Path);
                    w.Append(") = 'ARRAY' THEN JSON_LENGTH(");
                    Extract(ref w, n, n.Path);
                    w.Append(") END");
                    return;
                case DbJsonOp.Contains:
                    // positive: the multi valued index (MEMBER OF on the same extraction). The [*] wildcard gives the elements of an ARRAY and
                    // NULL for anything else: a scalar / null / missing path never matches (R4) and is no error for the index
                    if (!n.Positive)
                        w.Append("COALESCE(");
                    else
                        w.Append('(');
                    if (MariaDb || Json57)
                    {
                        // no MEMBER OF: an ARRAY containing the value (a scalar / null / missing path never matches)
                        w.Append("JSON_TYPE(");
                        Extract(ref w, n, n.Path);
                        w.Append(") = 'ARRAY' AND JSON_CONTAINS(");
                        Extract(ref w, n, n.Path);
                        w.Append(", JSON_ARRAY(");
                        JsonValue(ref w, n.Arg);
                        w.Append("))");
                        w.Append(n.Positive ? ")" : ", 0)");
                        return;
                    }
                    JsonValue(ref w, n.Arg);
                    w.Append(" MEMBER OF (JSON_EXTRACT(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    PathText(ref w, n.Path.SqlJson(null, "[*]"));
                    w.Append("))");
                    w.Append(n.Positive ? ")" : ", 0)");
                    return;
                case DbJsonOp.Set when MariaDb:
                    MariaSet(ref w, n);
                    return;
                case DbJsonOp.Set:
                    {
                        // JSON_SET evaluates its pairs left to right: missing / non object parents become {} first (R5), then the value
                        var steps = n.Path.Steps;
                        w.Append("JSON_SET(");
                        JsonDoc(ref w, n);
                        for (var j = 1; j < steps.Count; ++j)
                        {
                            if (steps[j].IsIndex)
                                continue;
                            var parent = n.Path.Prefix(j);
                            w.Append(", ");
                            PathText(ref w, parent.SqlJson());
                            w.Append(", IF(JSON_TYPE(");
                            Extract(ref w, n, parent);
                            w.Append(") = 'OBJECT', ");
                            Extract(ref w, n, parent);
                            w.Append(", JSON_OBJECT())");
                        }
                        w.Append(", ");
                        PathText(ref w, n.Path.SqlJson());
                        w.Append(", ");
                        switch (n.Scalar)
                        {
                            case DbJsonScalar.Json:
                                w.Append("CAST(");
                                JsonValue(ref w, n.Arg);
                                w.Append(" AS JSON)");
                                break;
                            case DbJsonScalar.Bool:
                                // a bool parameter is the number 1 / 0: the JSON literal
                                w.Append("CAST(CASE ");
                                JsonValue(ref w, n.Arg);
                                w.Append(" WHEN 1 THEN 'true' WHEN 0 THEN 'false' ELSE 'null' END AS JSON)");
                                break;
                            default:
                                JsonValue(ref w, n.Arg);
                                break;
                        }
                        w.Append(')');
                        return;
                    }
                case DbJsonOp.Remove:
                    w.Append("JSON_REMOVE(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    PathText(ref w, n.Path.SqlJson());
                    w.Append(')');
                    return;
                case DbJsonOp.Any:
                    if (n.Arg == null)
                    {
                        if (!n.Positive)
                            w.Append("COALESCE(");
                        else
                            w.Append('(');
                        w.Append("JSON_TYPE(");
                        Extract(ref w, n, n.Path);
                        w.Append(") = 'ARRAY' AND JSON_LENGTH(");
                        Extract(ref w, n, n.Path);
                        w.Append(") > 0");
                        w.Append(n.Positive ? ")" : ", 0)");
                        return;
                    }
                    AnyElement(ref w, n);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(n), n.Op, "Unknown JSON operation");
        }

        /// <summary>
        /// MariaDB: JSON_SET(parents, path, value) where parents turns every missing / non object parent into {} first, innermost last:
        /// CASE WHEN JSON_TYPE(JSON_EXTRACT(d, parent)) = 'OBJECT' THEN d ELSE JSON_SET(d, parent, JSON_OBJECT()) END (a value of JSON_SET must be
        /// the result of a JSON function to be inserted as JSON, an IF / CASE result is a string: the CASE wraps the documents only)
        /// </summary>
        void MariaSet(ref DbSqlWriter w, DbJsonNode n)
        {
            var steps = n.Path.Steps;
            var d = new DbSqlWriter(this, 256);
            String doc;
            try
            {
                JsonDoc(ref d, n);
                doc = d.ToText();
            }
            finally
            {
                d.Dispose();
            }
            for (var j = 1; j < steps.Count; ++j)
            {
                if (steps[j].IsIndex)
                    continue;
                var p = new DbSqlWriter(this, 128);
                try
                {
                    PathText(ref p, n.Path.Prefix(j).SqlJson());
                    var parent = p.ToText();
                    doc = String.Concat("CASE WHEN JSON_TYPE(JSON_EXTRACT(", doc, ", ", parent, ")) = 'OBJECT' THEN ", doc, " ELSE JSON_SET(", doc, ", ", parent, ", JSON_OBJECT()) END");
                }
                finally
                {
                    p.Dispose();
                }
            }
            w.Append("JSON_SET(");
            w.Append(doc);
            w.Append(", ");
            PathText(ref w, n.Path.SqlJson());
            w.Append(", ");
            switch (n.Scalar)
            {
                case DbJsonScalar.Json:
                    w.Append("JSON_EXTRACT(");
                    JsonValue(ref w, n.Arg);
                    w.Append(", '$')");
                    break;
                case DbJsonScalar.Bool:
                    w.Append("JSON_EXTRACT(CASE ");
                    JsonValue(ref w, n.Arg);
                    w.Append(" WHEN 1 THEN 'true' WHEN 0 THEN 'false' ELSE 'null' END, '$')");
                    break;
                default:
                    JsonValue(ref w, n.Arg);
                    break;
            }
            w.Append(')');
        }

        /// <summary>
        /// A JSON path as a plain string literal (MySql needs a literal there, no introducer / hex): ' and  escaped
        /// </summary>
        static void PathText(ref DbSqlWriter w, String path)
        {
            w.Append('\'');
            foreach (var ch in path)
            {
                if (ch == '\'')
                    w.Append('\'');
                else if (ch == '\\')
                    w.Append('\\');
                w.Append(ch);
            }
            w.Append('\'');
        }

        /// <summary>
        /// JSON_EXTRACT(doc, 'path') (the root: the document itself)
        /// </summary>
        void Extract(ref DbSqlWriter w, DbJsonNode n, DbJsonPath path)
        {
            w.Append("JSON_EXTRACT(");
            JsonDoc(ref w, n);
            w.Append(", ");
            PathText(ref w, path.SqlJson());
            w.Append(')');
        }

        /// <summary>
        /// The canonical typed expression of a path (identical in queries and the functional index)
        /// </summary>
        void JsonScalar(ref DbSqlWriter w, DbJsonNode n)
        {
            if (n.Scalar == DbJsonScalar.Bool)
            {
                w.Append("CASE JSON_TYPE(");
                Extract(ref w, n, n.Path);
                w.Append(") WHEN 'BOOLEAN' THEN ");
                Extract(ref w, n, n.Path);
                w.Append(MariaDb ? " = 'true' END" : " = CAST('true' AS JSON) END");
                return;
            }
            var v = new DbSqlWriter(this, 128);
            try
            {
                if (MariaDb)
                {
                    // no RETURNING: the unquoted text cast to the type (strings: utf8mb4 with the code point collation); CAST truncates a longer
                    // text where RETURNING CHAR(n) is NULL: a declared length makes a longer text NULL
                    var limited = n.Length > 0 && n.Scalar is DbJsonScalar.String or DbJsonScalar.Instant;
                    if (limited)
                    {
                        v.Append("CASE WHEN CHAR_LENGTH(JSON_VALUE(");
                        JsonDoc(ref v, n);
                        v.Append(", ");
                        PathText(ref v, n.Path.SqlJson());
                        v.Append(")) <= ");
                        v.Append(n.Length);
                        v.Append(" THEN ");
                    }
                    v.Append("CAST(JSON_VALUE(");
                    JsonDoc(ref v, n);
                    v.Append(", ");
                    PathText(ref v, n.Path.SqlJson());
                    v.Append(") AS ");
                    v.Append(ScalarType(n, false));
                    v.Append(')');
                    if (n.Scalar is DbJsonScalar.String or DbJsonScalar.Instant)
                        v.Append(BinCollate);
                    if (limited)
                        v.Append(" END");
                }
                else if (Json57)
                {
                    var x = new DbSqlWriter(this, 128);
                    try
                    {
                        Extract(ref x, n, n.Path);
                        v.Append(Value57(n, x.ToText()));
                    }
                    finally
                    {
                        x.Dispose();
                    }
                }
                else
                {
                    v.Append("JSON_VALUE(");
                    JsonDoc(ref v, n);
                    v.Append(", ");
                    PathText(ref v, n.Path.SqlJson());
                    v.Append(" RETURNING ");
                    v.Append(ScalarType(n, false));
                    v.Append(')');
                }
                Time(ref w, n, v.ToText());
            }
            finally
            {
                v.Dispose();
            }
        }

        /// <summary>
        /// MySql before 8.0 (5.7.8+ has JSON): no JSON_VALUE / RETURNING (8.0.21), no MEMBER OF (8.0.17), no JSON_TABLE (8.0.4)
        /// </summary>
        bool Json57 => !MariaDb && Old57;

        /// <summary>
        /// MySql 5.7: the value JSON_VALUE(doc, path RETURNING type) gives on 8.0, from x = JSON_EXTRACT(doc, path) (verified against 9.7):
        /// a text is any non null value as text (strings unquoted, a longer one than the declared length is NULL); a number reads numbers
        /// (integers rounded half to even, NULL out of range), booleans as 1 / 0 and number texts; NULL for anything else (JSON null, a
        /// missing path, objects, arrays, other texts)
        /// </summary>
        String Value57(DbJsonNode n, String x)
        {
            var u = String.Concat("JSON_UNQUOTE(", x, ")");
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                case DbJsonScalar.Instant:
                    return n.Length > 0
                        ? String.Concat("(CASE WHEN JSON_TYPE(", x, ") <> 'NULL' AND CHAR_LENGTH(", u, ") <= ", n.Length.ToString(CultureInfo.InvariantCulture), " THEN ", u, " END)", BinCollate)
                        : String.Concat("(CASE WHEN JSON_TYPE(", x, ") <> 'NULL' THEN ", u, " END)", BinCollate);
                case DbJsonScalar.Integer:
                    // 5.7 types large positive integers 'UNSIGNED INTEGER': NULL above the BIGINT range
                    return String.Concat("CASE JSON_TYPE(", x, ") WHEN 'INTEGER' THEN CAST(", u, " AS SIGNED) WHEN 'UNSIGNED INTEGER' THEN CASE WHEN CAST(", u,
                        " AS UNSIGNED) <= 9223372036854775807 THEN CAST(", u, " AS SIGNED) END WHEN 'DOUBLE' THEN CASE WHEN ABS(", u,
                        ") < 9.2E18 THEN CAST(ROUND(", u, " + 0E0) AS SIGNED) END WHEN 'DECIMAL' THEN CASE WHEN ABS(", u, ") < 9.2E18 THEN CAST(ROUND(", u,
                        " + 0E0) AS SIGNED) END WHEN 'BOOLEAN' THEN CASE WHEN ", x, " = CAST('true' AS JSON) THEN 1 ELSE 0 END WHEN 'STRING' THEN CASE WHEN ", u,
                        " REGEXP '^ *-?[0-9]{1,18}$' THEN CAST(", u, " AS SIGNED) END END");
                case DbJsonScalar.Decimal:
                    {
                        var type = String.Concat("DECIMAL(", n.Precision.ToString(CultureInfo.InvariantCulture), ",", n.Scale.ToString(CultureInfo.InvariantCulture), ")");
                        var limit = String.Concat("1E", (n.Precision - n.Scale).ToString(CultureInfo.InvariantCulture));
                        var cast = String.Concat("CASE WHEN ABS(", u, " + 0E0) < ", limit, " THEN CAST(", u, " AS ", type, ") END");
                        return String.Concat("CASE JSON_TYPE(", x, ") WHEN 'INTEGER' THEN ", cast, " WHEN 'UNSIGNED INTEGER' THEN ", cast, " WHEN 'DOUBLE' THEN ", cast, " WHEN 'DECIMAL' THEN ", cast,
                            " WHEN 'BOOLEAN' THEN CAST(CASE WHEN ", x, " = CAST('true' AS JSON) THEN 1 ELSE 0 END AS ", type, ") WHEN 'STRING' THEN CASE WHEN ", u,
                            " REGEXP '", NumberText, "' THEN ", cast, " END END");
                    }
                case DbJsonScalar.Double:
                    return String.Concat("CASE JSON_TYPE(", x, ") WHEN 'INTEGER' THEN ", u, " + 0E0 WHEN 'UNSIGNED INTEGER' THEN ", u, " + 0E0 WHEN 'DOUBLE' THEN ", u,
                        " + 0E0 WHEN 'DECIMAL' THEN ", u, " + 0E0 WHEN 'BOOLEAN' THEN CASE WHEN ", x, " = CAST('true' AS JSON) THEN 1E0 ELSE 0E0 END WHEN 'STRING' THEN CASE WHEN ", u,
                        " REGEXP '", NumberText, "' THEN ", u, " + 0E0 END END");
            }
            throw new ArgumentOutOfRangeException(nameof(n));
        }

        /// <summary>
        /// A number text (optional spaces, sign, digits with an optional fraction, an optional exponent): no backslashes (escape mode independent)
        /// </summary>
        const String NumberText = "^ *-?([0-9]+[.]?[0-9]*|[.][0-9]+)([eE][-+]?[0-9]+)? *$";

        /// <summary>
        /// An extracted scalar: a DateTime text without the trailing Z (shortest fractions then sort in time order), a DateTimeOffset text as the UTC
        /// DATETIME (NULL for another text: a cast would fail writes in strict mode), the value itself for the rest
        /// </summary>
        void Time(ref DbSqlWriter w, DbJsonNode n, String value)
        {
            if (n.Utc)
                w.Append(String.Concat("TRIM(TRAILING 'Z' FROM ", value, ")"));
            else if (n.Scalar == DbJsonScalar.Instant)
            {
                // MySql applies the offset of a datetime literal (8.0.19+); MariaDB's CAST ignores it: the text without its offset as DATETIME,
                // converted from the offset (none / Z = UTC) to UTC
                if (Json57)
                    // MySql 5.7: no offsets in datetime literals (8.0.19), no REGEXP_REPLACE: the offset cut off and applied by CONVERT_TZ
                    w.Append(String.Concat("CASE WHEN ", value, " REGEXP '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}' THEN CASE WHEN ", value,
                        " REGEXP '[+-][0-9]{2}:[0-9]{2}$' THEN CONVERT_TZ(CAST(LEFT(", value, ", CHAR_LENGTH(", value, ") - 6) AS DATETIME(6)), RIGHT(", value,
                        ", 6), '+00:00') ELSE CAST(TRIM(TRAILING 'Z' FROM ", value, ") AS DATETIME(6)) END END"));
                else if (MariaDb)
                    w.Append(String.Concat("CASE WHEN ", value, " REGEXP '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}' THEN CONVERT_TZ(CAST(REGEXP_REPLACE(",
                        value, ", '(Z|[+-][0-9]{2}:[0-9]{2})$', '') AS DATETIME(6)), COALESCE(NULLIF(REGEXP_SUBSTR(", value, ", '[+-][0-9]{2}:[0-9]{2}$'), ''), '+00:00'), '+00:00') END"));
                else
                    w.Append(String.Concat("CASE WHEN ", value, " REGEXP '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}' THEN CAST(TRIM(TRAILING 'Z' FROM ", value, ") AS DATETIME(6)) END"));
            }
            else
                w.Append(value);
        }

        /// <summary>
        /// The RETURNING / JSON_TABLE column type of a scalar kind (strings: utf8mb4_0900_bin / MariaDB utf8mb4_nopad_bin, NO PAD, case sensitive)
        /// </summary>
        String ScalarType(DbJsonNode n, bool table) => n.Scalar switch
        {
            DbJsonScalar.String or DbJsonScalar.Instant => table
                ? String.Concat("VARCHAR(", (n.Length > 0 ? n.Length : 4000).ToString(CultureInfo.InvariantCulture), ")", BinCollate)
                : String.Concat("CHAR(", (n.Length > 0 ? n.Length : 100000).ToString(CultureInfo.InvariantCulture), MariaDb ? ") CHARACTER SET utf8mb4" : ")"),
            DbJsonScalar.Integer => table ? "BIGINT" : "SIGNED",
            DbJsonScalar.Decimal => String.Concat("DECIMAL(", n.Precision.ToString(CultureInfo.InvariantCulture), ",", n.Scale.ToString(CultureInfo.InvariantCulture), ")"),
            DbJsonScalar.Double => "DOUBLE",
            DbJsonScalar.Bool => "JSON",
            _ => throw new ArgumentOutOfRangeException(nameof(n)),
        };

        /// <summary>
        /// EXISTS (SELECT 1 FROM JSON_TABLE(doc, '$.a[*]' COLUMNS (c0 T PATH '$.m', ...)) sw_j WHERE predicate): false for a missing / non array path
        /// </summary>
        void AnyElement(ref DbSqlWriter w, DbJsonNode n)
        {
            // MySql 5.7: no JSON_TABLE, an element predicate has no equivalent
            if (Json57)
                throw Unsupported("A predicate on the elements of a JSON array (Any(x => ...))", "MySql 8.0.4 (JSON_TABLE)");
            var cols = CollectJsonElements(n.Arg);
            // NO_SEMIJOIN: MySql 9.7 turns the correlated JSON_TABLE into a "constant row" semijoin that returns WRONG results (an equality
            // on an element member matched no row of 30, verified); the dependent EXISTS is correct
            w.Append(MariaDb ? "EXISTS (SELECT 1 FROM JSON_TABLE(" : "EXISTS (SELECT /*+ NO_SEMIJOIN() */ 1 FROM JSON_TABLE(");
            JsonDoc(ref w, n);
            w.Append(", ");
            PathText(ref w, n.Path.SqlJson(null, "[*]"));
            w.Append(" COLUMNS (");
            for (var i = 0; i < cols.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append(String.Concat("c", i.ToString(CultureInfo.InvariantCulture), " ", ScalarType(cols[i], true), " PATH "));
                PathText(ref w, cols[i].Path.SqlJson());
            }
            if (cols.Count == 0)
                w.Append("c0 INT PATH '$'");
            w.Append(")) sw_j WHERE ");
            var saved = JsonElements;
            JsonElements = cols;
            try
            {
                JsonPredicate(ref w, n.Arg);
            }
            finally
            {
                JsonElements = saved;
            }
            w.Append(')');
        }

        /// <summary>
        /// [DbJsonIndex]: a functional index on the canonical expression per scalar path; a multi valued index per array of strings
        /// (CAST(JSON_EXTRACT(doc, path) AS CHAR(n) ARRAY): used by the positive Contains, MEMBER OF on the same extraction)
        /// </summary>
        internal override System.Collections.Generic.List<(String Name, String Sql)> JsonIndexes(DbTableDef table)
        {
            var l = new System.Collections.Generic.List<(String, String)>();
            // MariaDB, MySql before 8.0.13: no functional / multi valued indexes, [DbJsonIndex] is ignored (DbSupport None)
            if (MariaDb || !Caps.FunctionalIndices && Caps.ServerVersion != null)
                return l;
            foreach (var ix in table.JsonIndices)
            {
                var name = String.Concat("jx_", ix.Hash);
                var col = Quote(ix.Column.Name);
                String key;
                if (ix.IsArray)
                {
                    var w = new DbSqlWriter(this, 128);
                    try
                    {
                        PathText(ref w, ix.Path.SqlJson(null, "[*]"));
                        key = String.Concat("CAST(JSON_EXTRACT(", col, ", ", w.ToText(), ") AS CHAR(", ix.Length.ToString(CultureInfo.InvariantCulture), ") ARRAY)");
                    }
                    finally
                    {
                        w.Dispose();
                    }
                }
                else
                    key = ExpressionText(ix.Value);
                l.Add((name, String.Concat("CREATE INDEX ", Quote(name), " ON ", table.Ref.Quoted, " ((", key, "))")));
            }
            return l;
        }
    }
}
