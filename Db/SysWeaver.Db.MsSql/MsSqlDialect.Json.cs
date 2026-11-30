using System;
using System.Globalization;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// JSON documents on SQL Server (_docs/09_Json.md): the native json type of 2025 (JSON_VALUE ... RETURNING, JSON_CONTAINS, JSON indexes),
    /// the UTF-8 text form of 2022 (no RETURNING / JSON_CONTAINS: OPENJSON). Strings compare in Latin1_General_100_BIN2_UTF8 (code points, case
    /// sensitive; trailing spaces ignored: TrailingSpacesIgnored).
    /// </summary>
    public sealed partial class MsSqlDialect
    {
        internal override void Json(ref DbSqlWriter w, DbJsonNode n)
        {
            // a scalar document is text: addressed as the element of an array around it (JSON_VALUE needs an object / array)
            if (IsScalarDoc(n))
            {
                var steps = new System.Collections.Generic.List<DbJsonStep> { new DbJsonStep(0) };
                steps.AddRange(n.Path.Steps);
                n = n.At(n.Doc, new DbJsonPath(steps.ToArray()), n.Op);
            }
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
                        ElementScalar(ref w, n, String.Concat("sw_j.c", i.ToString(CultureInfo.InvariantCulture)));
                        return;
                    }
                case DbJsonOp.Query:
                    w.Append("JSON_QUERY(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append(')');
                    return;
                case DbJsonOp.Exists:
                    w.Append("COALESCE(JSON_PATH_EXISTS(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append("), 0) = 1");
                    return;
                case DbJsonOp.Count:
                    w.Append("CASE WHEN ");
                    IsArray(ref w, n);
                    w.Append(" THEN (SELECT COUNT(*) FROM OPENJSON(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append(")) END");
                    return;
                case DbJsonOp.Contains:
                    Contains(ref w, n);
                    return;
                case DbJsonOp.Set:
                    SetPath(ref w, n);
                    return;
                case DbJsonOp.Remove:
                    // lax JSON_MODIFY with NULL deletes the key (on the text form: JSON_MODIFY on the json type can corrupt documents)
                    w.Append("JSON_MODIFY(CAST(");
                    JsonDoc(ref w, n);
                    w.Append(" AS nvarchar(max)), ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append(", NULL)");
                    return;
                case DbJsonOp.Any:
                    AnyElement(ref w, n);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(n), n.Op, "Unknown JSON operation");
        }

        internal override String JsonDocumentText(String json) => MsSqlJson.PlainNumbers(json);

        static bool IsScalarDoc(DbJsonNode n) => n.Doc is DbColumnNode c && c.Type.IsJsonScalar;

        /// <summary>
        /// The document of a node: the column, CAST(CONCAT('[', c, ']') AS json) of a scalar document
        /// </summary>
        new void JsonDoc(ref DbSqlWriter w, DbJsonNode n)
        {
            if (!IsScalarDoc(n))
            {
                base.JsonDoc(ref w, n);
                return;
            }
            w.Append(Caps.Json ? "CAST(CONCAT('[', " : "CONCAT('[', ");
            base.JsonDoc(ref w, n);
            w.Append(Caps.Json ? ", ']') AS json)" : ", ']')");
        }

        /// <summary>
        /// COALESCE(ISJSON(JSON_QUERY(doc, p), ARRAY), 0) = 1: the path is an array (OPENJSON would iterate an object's members; NULL document: false)
        /// </summary>
        void IsArray(ref DbSqlWriter w, DbJsonNode n)
        {
            w.Append("COALESCE(ISJSON(JSON_QUERY(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson());
            w.Append("), ARRAY), 0) = 1");
        }

        /// <summary>
        /// Set (rule R5, _docs/09_Json.md): a scalar on a single level path natively (JSON_MODIFY(JSON_MODIFY(doc, p, 0), 'strict p', @v):
        /// strict writes JSON null for NULL, lax would delete); everything else on the TEXT form (JSON_MODIFY on the json type corrupts a
        /// document when an object is written and modified later: 13643 / DBCC 2578 on 17.0 RTM), parents created as {}, assigned back
        /// </summary>
        void SetPath(ref DbSqlWriter w, DbJsonNode n)
        {
            var steps = n.Path.Steps;
            var native = Caps.Json && steps.Count == 1 && n.Scalar != DbJsonScalar.Json;
            var parents = new System.Collections.Generic.List<int>();
            if (!native)
                for (var j = 1; j < steps.Count; ++j)
                    if (!steps[j].IsIndex)
                        parents.Add(j);
            w.Append("JSON_MODIFY(JSON_MODIFY(");
            for (var i = 0; i < parents.Count; ++i)
                w.Append("JSON_MODIFY(");
            Doc(ref w, n, native);
            foreach (var j in parents)
            {
                var parent = n.Path.Prefix(j).SqlJson();
                w.Append(", ");
                JsonText(ref w, parent);
                w.Append(", JSON_QUERY(COALESCE(CASE WHEN ISJSON(JSON_QUERY(");
                Doc(ref w, n, false);
                w.Append(", ");
                JsonText(ref w, parent);
                w.Append("), OBJECT) = 1 THEN JSON_QUERY(");
                Doc(ref w, n, false);
                w.Append(", ");
                JsonText(ref w, parent);
                w.Append(") END, N'{}')))");
            }
            var path = n.Path.SqlJson();
            w.Append(", ");
            JsonText(ref w, path);
            w.Append(", 0), ");
            JsonText(ref w, "strict " + path);
            w.Append(", ");
            if (n.Scalar == DbJsonScalar.Json)
            {
                w.Append("JSON_QUERY(");
                JsonValue(ref w, n.Arg);
                w.Append(')');
            }
            else
                JsonValue(ref w, n.Arg);
            w.Append(')');
        }

        /// <summary>
        /// The document: as is (native), or its text form CAST(doc AS nvarchar(max))
        /// </summary>
        void Doc(ref DbSqlWriter w, DbJsonNode n, bool native)
        {
            if (native)
            {
                JsonDoc(ref w, n);
                return;
            }
            w.Append("CAST(");
            JsonDoc(ref w, n);
            w.Append(" AS nvarchar(max))");
        }

        /// <summary>
        /// The canonical typed expression of a path (identical in queries and the computed column of its index)
        /// </summary>
        void JsonScalar(ref DbSqlWriter w, DbJsonNode n)
        {
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                    {
                        // R1c: String(n) is at most n characters (RETURNING varchar(4n) caps BYTES: the LEN guard counts code points)
                        var guard = n.Length > 0;
                        if (guard)
                            w.Append("CASE WHEN LEN(");
                        StringText(ref w, n);
                        if (!guard)
                            return;
                        w.Append(") <= ");
                        w.Append(n.Length);
                        w.Append(" THEN ");
                        StringText(ref w, n);
                        w.Append(" END");
                        return;
                    }
                case DbJsonScalar.Instant:
                    w.Append("CAST(SWITCHOFFSET(TRY_CONVERT(datetimeoffset(7), JSON_VALUE(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append("), 127), 0) AS datetime2(6))");
                    return;
                case DbJsonScalar.Bool:
                    w.Append("CASE JSON_VALUE(");
                    JsonDoc(ref w, n);
                    w.Append(", ");
                    JsonText(ref w, n.Path.SqlJson());
                    w.Append(") COLLATE Latin1_General_100_BIN2 WHEN 'true' THEN CAST(1 AS bit) WHEN 'false' THEN CAST(0 AS bit) END");
                    return;
            }
            w.Append("TRY_CAST(JSON_VALUE(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson());
            w.Append(") AS ");
            w.Append(NumberType(n));
            w.Append(')');
        }

        static String NumberType(DbJsonNode n) => n.Scalar switch
        {
            DbJsonScalar.Integer => "bigint",
            DbJsonScalar.Decimal => String.Concat("decimal(", n.Precision.ToString(CultureInfo.InvariantCulture), ",", n.Scale.ToString(CultureInfo.InvariantCulture), ")"),
            _ => "float",
        };

        /// <summary>
        /// The varchar type of a String(n) path: varchar(4n) up to 8000 bytes, else varchar(max)
        /// </summary>
        static String TextType(int length) => length > 0 && length <= 2000 ? String.Concat("varchar(", (length * 4).ToString(CultureInfo.InvariantCulture), ")") : "varchar(max)";

        /// <summary>
        /// CAST(JSON_VALUE(doc, p RETURNING varchar(4n)) AS varchar(4n)) COLLATE Latin1_General_100_BIN2_UTF8 (2022: JSON_VALUE is nvarchar(4000))
        /// </summary>
        void StringText(ref DbSqlWriter w, DbJsonNode n)
        {
            var type = TextType(n.Length);
            // a DateTime text without the trailing Z: shortest fractions then sort in time order
            if (n.Utc)
                w.Append("CAST(REPLACE(");
            w.Append("CAST(JSON_VALUE(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson());
            if (Caps.Json)
            {
                w.Append(" RETURNING ");
                w.Append(type);
            }
            w.Append(") AS ");
            w.Append(type);
            w.Append(") COLLATE ");
            w.Append(MsSqlTypes.CodePointCollation);
            if (n.Utc)
            {
                w.Append(", 'Z', '') AS ");
                w.Append(type);
                w.Append(") COLLATE ");
                w.Append(MsSqlTypes.CodePointCollation);
            }
        }

        /// <summary>
        /// A column of the OPENJSON ... WITH of an Any predicate as the scalar kind
        /// </summary>
        static void ElementScalar(ref DbSqlWriter w, DbJsonNode n, String col)
        {
            switch (n.Scalar)
            {
                case DbJsonScalar.String:
                    if (n.Utc)
                        w.Append("REPLACE(");
                    w.Append("CAST(");
                    w.Append(col);
                    w.Append(" AS varchar(max)) COLLATE ");
                    w.Append(MsSqlTypes.CodePointCollation);
                    if (n.Utc)
                        w.Append(", 'Z', '')");
                    return;
                case DbJsonScalar.Instant:
                    w.Append("CAST(SWITCHOFFSET(TRY_CONVERT(datetimeoffset(7), ");
                    w.Append(col);
                    w.Append(", 127), 0) AS datetime2(6))");
                    return;
                case DbJsonScalar.Bool:
                    w.Append("CASE ");
                    w.Append(col);
                    w.Append(" COLLATE Latin1_General_100_BIN2 WHEN 'true' THEN CAST(1 AS bit) WHEN 'false' THEN CAST(0 AS bit) END");
                    return;
            }
            w.Append("TRY_CAST(");
            w.Append(col);
            w.Append(" AS ");
            w.Append(NumberType(n));
            w.Append(')');
        }

        /// <summary>
        /// 2025: JSON_CONTAINS (typed; strings: the indexable check first (case insensitive in the database collation), then the exact one);
        /// 2022: OPENJSON over the array
        /// </summary>
        void Contains(ref DbSqlWriter w, DbJsonNode n)
        {
            var str = n.Scalar == DbJsonScalar.String;
            var path = n.Path.SqlJson(null, "[*]");
            if (!Caps.Json)
            {
                w.Append('(');
                IsArray(ref w, n);
                w.Append(" AND EXISTS (SELECT 1 FROM OPENJSON(");
                JsonDoc(ref w, n);
                w.Append(", ");
                JsonText(ref w, n.Path.SqlJson());
                w.Append(") sw_e WHERE ");
                if (str)
                {
                    w.Append("sw_e.type = 1 AND CAST(sw_e.value AS varchar(max)) COLLATE ");
                    w.Append(MsSqlTypes.CodePointCollation);
                    w.Append(" = ");
                }
                else
                {
                    w.Append(n.Scalar == DbJsonScalar.Bool ? "sw_e.type = 3 AND " : "sw_e.type = 2 AND ");
                    ElementScalar(ref w, n, "sw_e.value");
                    w.Append(" = ");
                }
                JsonValue(ref w, n.Arg);
                w.Append("))");
                return;
            }
            if (n.Positive && str)
            {
                w.Append("(JSON_CONTAINS(");
                JsonDoc(ref w, n);
                w.Append(", ");
                JsonValue(ref w, n.Arg);
                w.Append(", ");
                JsonText(ref w, path);
                w.Append(") = 1 AND ");
            }
            w.Append("COALESCE(JSON_CONTAINS(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonValue(ref w, n.Arg);
            if (str)
            {
                w.Append(" COLLATE ");
                w.Append(MsSqlTypes.CodePointCollation);
            }
            w.Append(", ");
            JsonText(ref w, path);
            w.Append("), 0) = 1");
            if (n.Positive && str)
                w.Append(')');
        }

        /// <summary>
        /// The array is an array AND (it has an element | EXISTS (SELECT 1 FROM OPENJSON(doc, p) WITH (c0 nvarchar(max) '$.m' ...) sw_j WHERE pred))
        /// </summary>
        void AnyElement(ref DbSqlWriter w, DbJsonNode n)
        {
            w.Append('(');
            IsArray(ref w, n);
            w.Append(" AND EXISTS (SELECT 1 FROM OPENJSON(");
            JsonDoc(ref w, n);
            w.Append(", ");
            JsonText(ref w, n.Path.SqlJson());
            w.Append(')');
            if (n.Arg == null)
            {
                w.Append("))");
                return;
            }
            var cols = CollectJsonElements(n.Arg);
            w.Append(" WITH (");
            for (var i = 0; i < cols.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append("c");
                w.Append(i);
                w.Append(" nvarchar(max) ");
                JsonText(ref w, cols[i].Path.SqlJson());
            }
            if (cols.Count == 0)
                w.Append("c0 nvarchar(max) '$'");
            w.Append(") sw_j WHERE ");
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
            w.Append("))");
        }

        internal override bool IsJsonIndexColumn(String column) => column.StartsWith("sw_j_", StringComparison.Ordinal);

        /// <summary>
        /// [DbJsonIndex]: a computed column with the canonical expression + an index on it per scalar path (PERSISTED for float: imprecise
        /// expressions must be); ONE JSON index per column with array paths (2025). One batch per index: the CREATE INDEX runs through EXEC
        /// (compiled after the column exists).
        /// </summary>
        internal override System.Collections.Generic.List<(String Name, String Sql)> JsonIndexes(DbTableDef table)
        {
            var l = new System.Collections.Generic.List<(String, String)>();
            var t = table.Ref.Quoted;
            System.Collections.Generic.Dictionary<String, System.Collections.Generic.List<String>> arrays = null;
            foreach (var ix in table.JsonIndices)
            {
                if (ix.IsArray)
                {
                    if (!Caps.Json)
                        continue;
                    arrays ??= new();
                    if (!arrays.TryGetValue(ix.Column.Name, out var paths))
                        arrays[ix.Column.Name] = paths = new();
                    paths.Add(ix.Path.SqlJson());
                    continue;
                }
                var name = String.Concat("jx_", ix.Hash);
                var col = String.Concat("sw_j_", ix.Hash);
                var persisted = ix.Value.Scalar == DbJsonScalar.Double ? " PERSISTED" : "";
                var create = String.Concat("CREATE INDEX ", Quote(name), " ON ", t, " (", Quote(col), ")");
                l.Add((name, String.Concat(
                    "IF COL_LENGTH(", NStringText(t), ", ", NStringText(col), ") IS NULL ALTER TABLE ", t, " ADD ", Quote(col), " AS (", ExpressionText(ix.Value), ")", persisted, "; ",
                    "EXEC(", NStringText(create), ")")));
            }
            if (arrays != null)
                foreach (var (column, paths) in arrays)
                {
                    var name = JsonIndexName("jx_", table, column + "|json|" + String.Join(",", paths));
                    var sb = new System.Text.StringBuilder();
                    sb.Append("CREATE JSON INDEX ").Append(Quote(name)).Append(" ON ").Append(t).Append(" (").Append(Quote(column)).Append(") FOR (");
                    for (var i = 0; i < paths.Count; ++i)
                        sb.Append(i > 0 ? ", " : "").Append(NStringText(paths[i]));
                    sb.Append(')');
                    l.Add((name, sb.ToString()));
                }
            return l;
        }
    }
}
