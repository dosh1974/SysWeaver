using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// What a <see cref="DbJsonNode"/> computes (_docs/09_Json.md)
    /// </summary>
    public enum DbJsonOp : byte
    {
        /// <summary>
        /// A typed scalar at the path (<see cref="DbJsonNode.Scalar"/>): missing / JSON null -> NULL (R1)
        /// </summary>
        Value,
        /// <summary>
        /// The sub document (object / array) at the path as JSON (JSON null -> NULL)
        /// </summary>
        Query,
        /// <summary>
        /// True when the path exists (also with a JSON null value), false otherwise (never NULL)
        /// </summary>
        Exists,
        /// <summary>
        /// The array at the path contains <see cref="DbJsonNode.Arg"/> (false for a missing / non array path, never NULL)
        /// </summary>
        Contains,
        /// <summary>
        /// The number of elements of the array at the path (NULL for a missing / non array path)
        /// </summary>
        Count,
        /// <summary>
        /// The array at the path has an element (matching <see cref="DbJsonNode.Arg"/> when set: an element predicate whose leaves are
        /// <see cref="Element"/> nodes); false for a missing / non array path, never NULL
        /// </summary>
        Any,
        /// <summary>
        /// A scalar of the current ELEMENT of an Any predicate (<see cref="DbJsonNode.Doc"/> is null, the path is relative to the element)
        /// </summary>
        Element,
        /// <summary>
        /// The document with <see cref="DbJsonNode.Arg"/> written at the path (missing parent objects created, a NULL value writes JSON null;
        /// a NULL document stays NULL), _docs/09_Json.md. <see cref="DbJsonNode.Scalar"/> is the value kind (Json: a serialized document)
        /// </summary>
        Set,
        /// <summary>
        /// The document without the member / element at the path (a missing path: unchanged)
        /// </summary>
        Remove,
    }

    /// <summary>
    /// The kind of scalar a <see cref="DbJsonOp.Value"/> / <see cref="DbJsonOp.Element"/> extracts: decides the canonical SQL expression
    /// (_docs/09_Json.md)
    /// </summary>
    public enum DbJsonScalar : byte
    {
        /// <summary>
        /// Text (<see cref="DbJsonNode.Length"/> characters at most, 0 = unbounded); also DateTime / Guid ... (fixed width text formats)
        /// </summary>
        String,
        /// <summary>
        /// An integer (bigint)
        /// </summary>
        Integer,
        /// <summary>
        /// An exact decimal (<see cref="DbJsonNode.Precision"/>, <see cref="DbJsonNode.Scale"/>)
        /// </summary>
        Decimal,
        /// <summary>
        /// A double
        /// </summary>
        Double,
        /// <summary>
        /// A JSON boolean
        /// </summary>
        Bool,
        /// <summary>
        /// A serialized JSON document (object / array text): the value of a Set
        /// </summary>
        Json,
        /// <summary>
        /// A point in time with an offset (DateTimeOffset): the stored text as a UTC date time (not indexable)
        /// </summary>
        Instant,
    }

    /// <summary>
    /// One step of a JSON path: an object member name or an array index
    /// </summary>
    public readonly struct DbJsonStep : IEquatable<DbJsonStep>
    {
        /// <summary>
        /// The member name (null for an index step)
        /// </summary>
        public readonly String Name;
        /// <summary>
        /// The array index (when Name is null)
        /// </summary>
        public readonly int Index;

        /// <summary>
        /// A member step
        /// </summary>
        public DbJsonStep(String name)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Index = -1;
        }

        /// <summary>
        /// An index step
        /// </summary>
        public DbJsonStep(int index)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            Name = null;
            Index = index;
        }

        /// <summary>
        /// True for an array index step
        /// </summary>
        public bool IsIndex => Name == null;

        /// <inheritdoc/>
        public bool Equals(DbJsonStep o) => Name == o.Name && Index == o.Index;
        /// <inheritdoc/>
        public override bool Equals(object obj) => obj is DbJsonStep s && Equals(s);
        /// <inheritdoc/>
        public override int GetHashCode() => Name?.GetHashCode() ?? Index;
        /// <inheritdoc/>
        public override String ToString() => Name ?? Index.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A JSON path (constant, built at translation time), rendered per server: SQL/JSON <c>$."a"[0]."b"</c> (MySql / SQL Server / jsonpath)
    /// or a PostgreSql text array <c>{"a","0","b"}</c>
    /// </summary>
    public sealed class DbJsonPath
    {
        /// <summary>
        /// The steps from the document root (empty = the root)
        /// </summary>
        public IReadOnlyList<DbJsonStep> Steps { get; }

        /// <summary>
        /// A path of steps
        /// </summary>
        public DbJsonPath(IReadOnlyList<DbJsonStep> steps) => Steps = steps ?? Array.Empty<DbJsonStep>();

        /// <summary>
        /// The root ($)
        /// </summary>
        public static readonly DbJsonPath Root = new(Array.Empty<DbJsonStep>());

        /// <summary>
        /// Parse the portable path subset: <c>$</c>, <c>.name</c> (letters, digits, _), <c>."any name"</c> (\" and \\ escaped), <c>[n]</c>.
        /// Throws FormatException for anything else (wildcards, filters, lax / strict prefixes).
        /// </summary>
        public static DbJsonPath Parse(String path)
        {
            ArgumentNullException.ThrowIfNull(path);
            var s = path.Trim();
            if (s.Length == 0 || s[0] != '$')
                throw new FormatException(String.Concat("The JSON path \"", path, "\" must start with $"));
            var steps = new List<DbJsonStep>();
            var i = 1;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '[')
                {
                    var end = s.IndexOf(']', i);
                    if (end < 0 || !int.TryParse(s.AsSpan(i + 1, end - i - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                        throw new FormatException(String.Concat("The JSON path \"", path, "\": [n] with a non negative integer expected at ", i.ToString(CultureInfo.InvariantCulture)));
                    steps.Add(new DbJsonStep(n));
                    i = end + 1;
                    continue;
                }
                if (c != '.' || i + 1 >= s.Length)
                    throw new FormatException(String.Concat("The JSON path \"", path, "\": . or [ expected at ", i.ToString(CultureInfo.InvariantCulture)));
                ++i;
                if (s[i] == '"')
                {
                    var sb = new StringBuilder();
                    ++i;
                    for (; ; )
                    {
                        if (i >= s.Length)
                            throw new FormatException(String.Concat("The JSON path \"", path, "\": unterminated quoted name"));
                        var ch = s[i++];
                        if (ch == '"')
                            break;
                        if (ch == '\\' && i < s.Length)
                            ch = s[i++];
                        sb.Append(ch);
                    }
                    steps.Add(new DbJsonStep(sb.ToString()));
                    continue;
                }
                var start = i;
                while (i < s.Length && (Char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                    ++i;
                if (i == start)
                    throw new FormatException(String.Concat("The JSON path \"", path, "\": a name expected at ", i.ToString(CultureInfo.InvariantCulture), " (quote other names: .\"a b\")"));
                steps.Add(new DbJsonStep(s.Substring(start, i - start)));
            }
            return new DbJsonPath(steps.ToArray());
        }

        /// <summary>
        /// The first n steps
        /// </summary>
        public DbJsonPath Prefix(int n)
        {
            var a = new DbJsonStep[n];
            for (var i = 0; i < n; ++i)
                a[i] = Steps[i];
            return new DbJsonPath(a);
        }

        /// <summary>
        /// This path followed by the steps of another
        /// </summary>
        public DbJsonPath Concat(DbJsonPath tail)
        {
            var a = new DbJsonStep[Steps.Count + tail.Steps.Count];
            for (var i = 0; i < Steps.Count; ++i)
                a[i] = Steps[i];
            for (var i = 0; i < tail.Steps.Count; ++i)
                a[Steps.Count + i] = tail.Steps[i];
            return new DbJsonPath(a);
        }

        /// <summary>
        /// The SQL/JSON path text: <c>$."a"[0]."b"</c> (every name quoted, '"' and '\' escaped), with a prefix ("strict ", "lax ") and a suffix ("[*]")
        /// </summary>
        public String SqlJson(String prefix = null, String suffix = null)
        {
            var sb = new StringBuilder(prefix);
            sb.Append('$');
            foreach (var s in Steps)
            {
                if (s.IsIndex)
                {
                    sb.Append('[').Append(s.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
                    continue;
                }
                sb.Append(".\"");
                AppendEscaped(sb, s.Name);
                sb.Append('"');
            }
            sb.Append(suffix);
            return sb.ToString();
        }

        /// <summary>
        /// The PostgreSql text array of the path: <c>{"a","0","b"}</c> (every element quoted, '"' and '\' escaped)
        /// </summary>
        public String PgArray()
        {
            var sb = new StringBuilder("{");
            for (var i = 0; i < Steps.Count; ++i)
            {
                if (i > 0)
                    sb.Append(',');
                sb.Append('"');
                var s = Steps[i];
                if (s.IsIndex)
                    sb.Append(s.Index.ToString(CultureInfo.InvariantCulture));
                else
                    AppendEscaped(sb, s.Name);
                sb.Append('"');
            }
            sb.Append('}');
            return sb.ToString();
        }

        static void AppendEscaped(StringBuilder sb, String name)
        {
            foreach (var ch in name)
            {
                if (ch == '"' || ch == '\\')
                    sb.Append('\\');
                sb.Append(ch);
            }
        }

        /// <inheritdoc/>
        public override String ToString() => SqlJson();
    }

    /// <summary>
    /// A path into a JSON document column (_docs/09_Json.md): typed values, sub documents, existence, array tests. Built by the translator
    /// from member chains / indexers on [DbJson] members, Contains / Count / Any on arrays inside documents and the Sql.Json* functions.
    /// </summary>
    public sealed class DbJsonNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Json;
        /// <summary>
        /// What is computed
        /// </summary>
        public DbJsonOp Op { get; init; }
        /// <summary>
        /// The document (a JSON column, or a sub document expression); null for <see cref="DbJsonOp.Element"/>
        /// </summary>
        public DbExprNode Doc { get; init; }
        /// <summary>
        /// The path from the document (from the element for Element)
        /// </summary>
        public DbJsonPath Path { get; init; }
        /// <summary>
        /// The scalar kind of Value / Element, and of the elements of Contains
        /// </summary>
        public DbJsonScalar Scalar { get; init; }
        /// <summary>
        /// String: the most characters (0 = unbounded: a longer value reads as NULL, R1c)
        /// </summary>
        public int Length { get; init; }
        /// <summary>
        /// String: a DateTime text, the trailing Z is removed (shortest fractions then sort in time order, a value without a zone is UTC)
        /// </summary>
        public bool Utc { get; init; }
        /// <summary>
        /// Decimal precision
        /// </summary>
        public byte Precision { get; init; }
        /// <summary>
        /// Decimal scale
        /// </summary>
        public byte Scale { get; init; }
        /// <summary>
        /// Contains: the value; Any: the element predicate (null = any element)
        /// </summary>
        public DbExprNode Arg { get; init; }
        /// <summary>
        /// Contains / Any / Exists: true when the node is a conjunct of a WHERE / ON (position rule P: the INDEXABLE form, which may be NULL
        /// where the total form is false); false = the total form (never NULL)
        /// </summary>
        public bool Positive { get; internal set; }

        /// <summary>
        /// The same node on another document / path
        /// </summary>
        internal DbJsonNode At(DbExprNode doc, DbJsonPath path, DbJsonOp op) => new()
        {
            Op = op, Doc = doc, Path = path, Scalar = Scalar, Length = Length, Utc = Utc, Precision = Precision, Scale = Scale, Arg = Arg, Positive = Positive, Type = Type,
        };
    }
}
