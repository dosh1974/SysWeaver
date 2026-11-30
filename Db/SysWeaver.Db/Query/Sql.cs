using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// Functions for use inside query expressions and [DbFunction] bodies (see _docs/10_Functions.md).
    /// The scalar functions are real methods: each has a C# implementation (used when called from C#, and for values that only depend on C#
    /// values: those are computed once per execution and sent as parameters) and a rendering per server, defined to give the same result.
    /// Aggregates, sub queries and the server only predicates (Like, Regex, Match) are markers: called directly they throw
    /// <see cref="DbUsageException"/> (<see cref="DbUsageRule.MarkerCalled"/>).
    /// Text is ordinal and counted in code points; arguments are never null unless the signature says so (a null that reaches the server
    /// anyway gives NULL, in C# a String result is null and a value result throws ArgumentNullException); domain errors give null on every side.
    /// </summary>
    public static class Sql
    {
        static T Marker<T>() => throw new DbUsageException("Sql.* aggregates, sub queries and server predicates can only be used inside query expressions", DbUsageRule.MarkerCalled);

        #region Aggregates

        public static long Count() => Marker<long>();
        public static long Count<T>(T value) => Marker<long>();
        public static long CountDistinct<T>(T value) => Marker<long>();
        public static T Sum<T>(T value) => Marker<T>();
        public static T Min<T>(T value) => Marker<T>();
        public static T Max<T>(T value) => Marker<T>();
        /// <summary>
        /// Average as a double on every provider: AVG(CAST(x AS DOUBLE)) / avg(x::float8) (MySql AVG(int) is DECIMAL with 4 digits, PostgreSql numeric:
        /// the same C# result needs the same type in SQL)
        /// </summary>
        public static double Avg<T>(T value) => Marker<double>();
        /// <summary>
        /// MySql ANY_VALUE, PostgreSql ANY_VALUE (16+) or (array_agg(x))[1]
        /// </summary>
        public static T AnyValue<T>(T value) => Marker<T>();

        #endregion//Aggregates

        #region Sub queries (another table, correlated through the outer row)

        // Typed sub queries: the predicate can use the OUTER row (correlation), ex: the number of tags of each question:
        //   x => new { Q = x, Tags = Sql.Count(tags, t => t.QuestionId == x.Id && wanted.Contains(t.TagCode)) }
        // Rendered as (SELECT COUNT(*) FROM `Tags` t WHERE t.`QuestionId` = q.`Id` AND t.`TagCode` IN (...)), the same on both providers.
        // Typed alternative to "JOIN (SELECT .. GROUP BY ..) AS C ON ..", "NOT IN (SELECT .. UNION SELECT ..)" and "UPDATE .. LEFT JOIN" SQL.

        public static long Count<TOther>(DbTable<TOther> table, Expression<Func<TOther, bool>> where) => Marker<long>();
        public static long CountDistinct<TOther, TValue>(DbTable<TOther> table, Expression<Func<TOther, TValue>> value, Expression<Func<TOther, bool>> where) => Marker<long>();
        public static TValue Max<TOther, TValue>(DbTable<TOther> table, Expression<Func<TOther, TValue>> value, Expression<Func<TOther, bool>> where) => Marker<TValue>();
        public static TValue Min<TOther, TValue>(DbTable<TOther> table, Expression<Func<TOther, TValue>> value, Expression<Func<TOther, bool>> where) => Marker<TValue>();
        public static TValue Sum<TOther, TValue>(DbTable<TOther> table, Expression<Func<TOther, TValue>> value, Expression<Func<TOther, bool>> where) => Marker<TValue>();
        /// <summary>
        /// EXISTS (SELECT 1 FROM other WHERE ...). !Sql.Exists(...) is NOT EXISTS (NULL safe, unlike NOT IN).
        /// </summary>
        public static bool Exists<TOther>(DbTable<TOther> table, Expression<Func<TOther, bool>> where) => Marker<bool>();

        #endregion//Sub queries

        #region Predicates

        /// <summary>
        /// value IN (values)
        /// </summary>
        public static bool In<T>(T value, IReadOnlyCollection<T> values)
        {
            if (values == null)
                return false;
            var c = EqualityComparer<T>.Default;
            foreach (var v in values)
                if (c.Equals(v, value))
                    return true;
            return false;
        }

        /// <summary>
        /// value IN (values)
        /// </summary>
        public static bool In<T>(T value, params T[] values) => In(value, (IReadOnlyCollection<T>)values);

        /// <summary>
        /// low &lt;= value &lt;= high
        /// </summary>
        public static bool Between<T>(T value, T low, T high)
        {
            var c = Comparer<T>.Default;
            return c.Compare(value, low) >= 0 && c.Compare(value, high) <= 0;
        }

        /// <summary>
        /// Regular expression match: MySql REGEXP_LIKE(v, p, 'c' / 'i') (ICU, 8.0+), PostgreSql ~ / ~* (POSIX). Case sensitivity is explicit (never
        /// the column collation). Patterns are validated at bind against the portable subset ([...], |, ^, $, *, +, ?, {n,m}; no \d, \b or lookaround).
        /// </summary>
        [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "needs SQL Server 2025 and compatibility level 170")]
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "PCRE (the REGEXP operator): the pattern syntax differs from ICU in details")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, ".NET regular expressions (a function of the provider: not available to other SQLite tools)")]
        public static bool Regex(String value, String pattern, bool caseInsensitive = false) => Marker<bool>();
        /// <summary>
        /// The typed scalar at a constant path of a JSON document (a [DbJson] member of any type, typically JsonNode / String raw JSON):
        /// <c>Sql.JsonValue&lt;int&gt;(x.Extra, "$.counts.a") &gt; 3</c>. Path: <c>$</c>, <c>.name</c>, <c>."any name"</c>, <c>[n]</c>.
        /// Missing / JSON null -> NULL; the same canonical expressions as typed paths (_docs/09_Json.md).
        /// </summary>
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "lax: the value's text cast to the type (the string \"42\" reads as 42, true as 0)")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "JSON text in a character column")]
        public static T JsonValue<T>(Object document, String path) => Marker<T>();
        /// <summary>
        /// True when the constant path exists in the document (also with a JSON null value); false for a missing path / NULL document
        /// </summary>
        public static bool JsonExists(Object document, String path) => Marker<bool>();
        /// <summary>
        /// The sub document (object / array) at the constant path as JSON text (JSON null / missing -> NULL)
        /// </summary>
        public static String JsonQuery(Object document, String path) => Marker<String>();
        /// <summary>
        /// The array at the constant path contains the value (false for a missing / non array path)
        /// </summary>
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "a scan (JSON_CONTAINS): no multi valued index")]
        [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "a scan: no index is used (2025 RTM)")]
        [DbSupport(DbTargets.Sqlite | DbTargets.Db2, DbSupportLevel.Partial, "a scan: no array index")]
        public static bool JsonContains<T>(Object document, String path, T value) => Marker<bool>();
        /// <summary>
        /// The number of elements of the array at the constant path (NULL for a missing / non array path)
        /// </summary>
        [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "JSON text in a character column, counted through JSON_TABLE")]
        public static int? JsonCount(Object document, String path) => Marker<int?>();
        /// <summary>
        /// Raw LIKE pattern (no escaping, caller owns the pattern)
        /// </summary>
        public static bool Like(String value, String pattern) => Marker<bool>();
        /// <summary>
        /// Full text search against a [DbFullText] index, with ONE query grammar on every provider: words (all required), "a phrase",
        /// -excluded, prefix*, at least one required term (else nothing matches). Parsed once and rendered per provider (MySql MATCH ... AGAINST in
        /// boolean mode, PostgreSql to_tsquery with the [DbFullText] text search config, SQL Server CONTAINS); the text of a user never becomes
        /// syntax and never fails. Linguistic details still differ (the declared deviation FullTextLinguistics): MySql IGNORES stop words
        /// ("the") and words shorter than innodb_ft_min_token_size (3), and is case sensitive on case sensitive columns (use
        /// [DbText(CaseInsensitive)], SWDB1218). The columns must be EXACTLY the column set of one [DbFullText] index, the query text a C# value
        /// (both a <see cref="DbTranslationException"/> otherwise).
        /// </summary>
        [DbSupport(DbTargets.MySql, DbSupportLevel.Partial, "stop words and words shorter than innodb_ft_min_token_size (3) are ignored, case sensitive on case sensitive columns")]
        [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "needs the Full-Text Search feature, populated asynchronously")]
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "as MySQL")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "FTS5: case insensitive, accent sensitive, no stemming, no stop words")]
        [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "Oracle Text: an index per column set, not transactional by default")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "the Text Search add on, updated asynchronously")]
        public static bool Match(String query, params String[] columns) => Marker<bool>();
        /// <summary>
        /// Full text rank (for ordering). Rendered as a value where the server has one (MySql MATCH ... AGAINST, PostgreSql ts_rank), as a correlated
        /// sub select on CONTAINSTABLE on SQL Server (a cost per row: order by it only after a selective filter). Values aren't comparable across providers.
        /// </summary>
        [DbSupport(DbTargets.MySql | DbTargets.PostgreSql | DbTargets.MariaDb, DbSupportLevel.Partial, "ranks are not comparable between databases")]
        [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "a correlated CONTAINSTABLE (a cost per row), populated asynchronously; ranks are not comparable")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "bm25 of FTS5: ranks are not comparable between databases")]
        [DbSupport(DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.Partial, "ranks are not comparable between databases, see Match")]
        public static double MatchRank(String query, params String[] columns) => Marker<double>();

        #endregion//Predicates

        #region Values

        /// <summary>
        /// The server's current time (MySql UTC_TIMESTAMP(6), PostgreSql now(), SQLite strftime('%f'): milliseconds), the session's semantics.
        /// Never computed in C# inside a query; called from C# it is DateTime.UtcNow. Prefer <see cref="UtcNow"/> in [DbFunction] bodies.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "milliseconds (the other databases: microseconds)")]
        public static DateTime Now() => DateTime.UtcNow;

        /// <summary>
        /// a unless null, then b: COALESCE(a, b) (the same as a ?? b)
        /// </summary>
        [DbClientEvaluable]
        public static T Coalesce<T>(T value, T fallback) => value ?? fallback;

        /// <summary>
        /// a unless null, then b: COALESCE(a, b) (the same as a ?? b)
        /// </summary>
        [DbClientEvaluable]
        public static T Coalesce<T>(T? value, T fallback) where T : struct => value ?? fallback;

        /// <summary>
        /// Null when a equals b, else a: NULLIF(a, b)
        /// </summary>
        [DbClientEvaluable]
        public static T? NullIf<T>(T value, T other) where T : struct => EqualityComparer<T>.Default.Equals(value, other) ? null : value;

        /// <summary>
        /// Null when a equals b (ordinal), else a: NULLIF(a, b)
        /// </summary>
        [DbClientEvaluable]
        public static String NullIf(String value, String other) => String.Equals(value, other, StringComparison.Ordinal) ? null : value;

        /// <summary>
        /// CASE WHEN cond THEN a ELSE b END (the same as cond ? a : b)
        /// </summary>
        [DbClientEvaluable]
        public static T If<T>(bool condition, T then, T otherwise) => condition ? then : otherwise;

        /// <summary>
        /// The larger value; with nullable arguments: the larger non null one (null only when both are)
        /// </summary>
        [DbClientEvaluable]
        public static T Greatest<T>(T a, T b)
        {
            if (a == null)
                return b;
            if (b == null)
                return a;
            return Comparer<T>.Default.Compare(a, b) >= 0 ? a : b;
        }

        /// <summary>
        /// The smaller value; with nullable arguments: the smaller non null one (null only when both are)
        /// </summary>
        [DbClientEvaluable]
        public static T Least<T>(T a, T b)
        {
            if (a == null)
                return b;
            if (b == null)
                return a;
            return Comparer<T>.Default.Compare(a, b) <= 0 ? a : b;
        }

        /// <summary>
        /// The quarter (1 .. 4) of a date
        /// </summary>
        [DbClientEvaluable]
        public static int Quarter(DateTime value) => (value.Month + 2) / 3;

        /// <summary>
        /// A local value: Let(value, x => body) is body with x = value (C#: body(value)). Inside a query the translator substitutes the value
        /// (a value that only depends on C# values is computed once per execution); the [DbFunction] generator emits it for locals.
        /// </summary>
        public static TResult Let<T, TResult>(T value, Func<T, TResult> body) => body(value);

        /// <summary>
        /// Raw SQL expression (last resort), with interpolation rules
        /// </summary>
        public static T Raw<T>(String sql) => Marker<T>();

        /// <summary>
        /// Call a custom function registered in DbParams.Functions (one template per provider), ex: Sql.Call&lt;double&gt;("Distance", x.Lat, x.Lng, lat, lng)
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "no stored functions: only SQLite's own functions (and C# functions bound to session.Connection)")]
        public static T Call<T>(String function, params Object[] args) => Marker<T>();
        /// <summary>
        /// Value of the incoming row in an upsert (new.c / EXCLUDED.c), used in IDbUpsert custom merges
        /// </summary>
        public static T New<T>(T column) => Marker<T>();

        #endregion//Values

        #region Text (ordinal, code points)

        /// <summary>
        /// Length in code points (C# Length counts UTF-16 units: "😀" is 1 here, 2 there). MySql CHAR_LENGTH, PostgreSql char_length.
        /// </summary>
        [DbClientEvaluable]
        public static long CharLength(String s)
        {
            ArgumentNullException.ThrowIfNull(s);
            return CodePoints(s);
        }

        /// <summary>
        /// Lower case: Unicode simple case mapping (C# ToLowerInvariant), the same everywhere. MySql LOWER(s COLLATE utf8mb4_0900_bin),
        /// PostgreSql lower(s COLLATE pg_c_utf8) (17+, "und-x-icu" before: full mapping, a listed deviation). A text result keeps that
        /// collation (ORDER BY / GROUP BY of it compare by code point). Not case folding: ς / σ, ſ / s stay different.
        /// </summary>
        [DbClientEvaluable]
        public static String Lower(String s)
        {
            if (s == null)
                return null;
            var l = s.ToLowerInvariant();
            // .NET's invariant casing leaves the dotted capital I unmapped, its Unicode simple mapping (the servers') is i
            return l.Contains('İ') ? l.Replace('İ', 'i') : l;
        }

        /// <summary>
        /// Upper case: Unicode simple case mapping (C# ToUpperInvariant), rendered like <see cref="Lower"/>
        /// </summary>
        [DbClientEvaluable]
        public static String Upper(String s)
        {
            if (s == null)
                return null;
            var u = s.ToUpperInvariant();
            // .NET's invariant casing leaves the dotless small i unmapped, its Unicode simple mapping (the servers') is I
            return u.Contains('ı') ? u.Replace('ı', 'I') : u;
        }

        /// <summary>
        /// Removes leading and trailing spaces (U+0020 only, like SQL TRIM, unlike C# Trim())
        /// </summary>
        [DbClientEvaluable]
        public static String TrimSpaces(String s) => s?.Trim(' ');

        /// <summary>
        /// The part of s starting at start (0 based, in code points) with at most length code points; start &lt; 0 counts as 0, length &lt; 0 gives ''
        /// </summary>
        [DbClientEvaluable]
        public static String Substring(String s, int start, int length)
        {
            if (s == null)
                return null;
            if (start < 0)
                start = 0;
            if (length <= 0)
                return "";
            var a = CpOffset(s, start);
            if (a >= s.Length)
                return "";
            var e = CpOffset(s, a, length);
            return s.Substring(a, e - a);
        }

        /// <summary>
        /// The first n code points, n &lt; 0 gives ''
        /// </summary>
        [DbClientEvaluable]
        public static String Left(String s, int n)
        {
            if (s == null)
                return null;
            if (n <= 0)
                return "";
            return s.Substring(0, CpOffset(s, n));
        }

        /// <summary>
        /// The last n code points, n &lt; 0 gives ''
        /// </summary>
        [DbClientEvaluable]
        public static String Right(String s, int n)
        {
            if (s == null)
                return null;
            if (n <= 0)
                return "";
            var len = CodePoints(s);
            if (n >= len)
                return s;
            return s.Substring(CpOffset(s, (int)(len - n)));
        }

        /// <summary>
        /// Pads s on the left to width code points with pad repeated (the last copy cut); never truncates (SQL LPAD does), an empty pad returns s
        /// </summary>
        [DbClientEvaluable]
        public static String PadLeft(String s, int width, String pad) => Pad(s, width, pad, true);

        /// <summary>
        /// Pads s on the right to width code points with pad repeated (the last copy cut); never truncates (SQL RPAD does), an empty pad returns s
        /// </summary>
        [DbClientEvaluable]
        public static String PadRight(String s, int width, String pad) => Pad(s, width, pad, false);

        static String Pad(String s, int width, String pad, bool left)
        {
            if (s == null || pad == null)
                return null;
            var len = CodePoints(s);
            if (len >= width || pad.Length == 0)
                return s;
            var need = (int)(width - len);
            var padLen = (int)CodePoints(pad);
            var sb = new StringBuilder(s.Length + need * 2);
            if (!left)
                sb.Append(s);
            while (need > 0)
            {
                if (need >= padLen)
                {
                    sb.Append(pad);
                    need -= padLen;
                }
                else
                {
                    sb.Append(pad, 0, CpOffset(pad, need));
                    need = 0;
                }
            }
            if (left)
                sb.Append(s);
            return sb.ToString();
        }

        /// <summary>
        /// n copies of s, n &lt;= 0 gives ''
        /// </summary>
        [DbClientEvaluable]
        public static String Repeat(String s, int n)
        {
            if (s == null)
                return null;
            if (n <= 0 || s.Length == 0)
                return "";
            var sb = new StringBuilder(s.Length * n);
            for (var i = 0; i < n; ++i)
                sb.Append(s);
            return sb.ToString();
        }

        /// <summary>
        /// The part at index (0 based) of s split by sep (ordinal), '' when out of range. sep must be a non empty C# value or constant
        /// (an empty one throws <see cref="DbValidationException"/> when the value is bound).
        /// </summary>
        [DbClientEvaluable]
        public static String SplitPart(String s, String sep, int index)
        {
            if (s == null || sep == null)
                return null;
            CheckSeparator(sep);
            if (index < 0)
                return "";
            var start = 0;
            for (var i = 0; i < index; ++i)
            {
                var p = s.IndexOf(sep, start, StringComparison.Ordinal);
                if (p < 0)
                    return "";
                start = p + sep.Length;
            }
            var e = s.IndexOf(sep, start, StringComparison.Ordinal);
            return e < 0 ? s.Substring(start) : s.Substring(start, e - start);
        }

        /// <summary>
        /// Throws DbValidationException for an empty SplitPart separator (bound values are checked with it)
        /// </summary>
        internal static String CheckSeparator(String sep)
        {
            if (sep != null && sep.Length == 0)
                throw new DbValidationException("Sql.SplitPart needs a non empty separator", DbValidationRule.OutOfRange, null, "''");
            return sep;
        }

        /// <summary>
        /// 0 based index (in code points) of the first ordinal match of find, -1 when missing, 0 for ''
        /// </summary>
        [DbClientEvaluable]
        public static long Position(String s, String find)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(find);
            var i = s.IndexOf(find, StringComparison.Ordinal);
            return i < 0 ? -1 : CodePoints(s.AsSpan(0, i));
        }

        /// <summary>
        /// s contains find (ordinal)
        /// </summary>
        [DbClientEvaluable]
        public static bool Contains(String s, String find)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(find);
            return s.Contains(find, StringComparison.Ordinal);
        }

        /// <summary>
        /// s starts with find (ordinal)
        /// </summary>
        [DbClientEvaluable]
        public static bool StartsWith(String s, String find)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(find);
            return s.StartsWith(find, StringComparison.Ordinal);
        }

        /// <summary>
        /// s ends with find (ordinal)
        /// </summary>
        [DbClientEvaluable]
        public static bool EndsWith(String s, String find)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(find);
            return s.EndsWith(find, StringComparison.Ordinal);
        }

        /// <summary>
        /// The number of non overlapping ordinal matches of find in s (left to right), 0 for ''
        /// </summary>
        [DbClientEvaluable]
        public static long Occurrences(String s, String find)
        {
            ArgumentNullException.ThrowIfNull(s);
            ArgumentNullException.ThrowIfNull(find);
            if (find.Length == 0)
                return 0;
            long n = 0;
            var i = 0;
            for (; ; )
            {
                i = s.IndexOf(find, i, StringComparison.Ordinal);
                if (i < 0)
                    return n;
                ++n;
                i += find.Length;
            }
        }

        /// <summary>
        /// Every ordinal match of find replaced by with (left to right, non overlapping); '' as find returns s
        /// </summary>
        [DbClientEvaluable]
        public static String Replace(String s, String find, String with)
        {
            if (s == null || find == null || with == null)
                return null;
            if (find.Length == 0)
                return s;
            return s.Replace(find, with, StringComparison.Ordinal);
        }

        /// <summary>
        /// Concatenation, null counts as '' (never null), like C# +
        /// </summary>
        [DbClientEvaluable]
        public static String Concat(String a, String b) => String.Concat(a, b);

        /// <summary>
        /// Concatenation, null counts as '' (never null), like C# +
        /// </summary>
        [DbClientEvaluable]
        public static String Concat(String a, String b, String c) => String.Concat(a, b, c);

        /// <summary>
        /// Concatenation, null counts as '' (never null), like C# +
        /// </summary>
        [DbClientEvaluable]
        public static String Concat(String a, String b, String c, String d) => String.Concat(a, b, c, d);

        /// <summary>
        /// Concatenation, null counts as '' (never null), like C# +
        /// </summary>
        [DbClientEvaluable]
        public static String Concat(params String[] parts) => String.Concat(parts);

        /// <summary>
        /// The digits of x with a '-' sign, no separators (invariant)
        /// </summary>
        [DbClientEvaluable]
        public static String ToText(long x) => x.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// The digits of x with a '-' sign, no separators (invariant)
        /// </summary>
        [DbClientEvaluable]
        public static String ToText(int x) => x.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Round(x, digits) with exactly digits decimals, '.' separator, no grouping; -0 prints as 0. digits: a constant 0 .. 10.
        /// MySql: CAST(CAST(r AS DECIMAL(65, d)) AS CHAR) (|x| below 10^(65 - d)), PostgreSql round(CAST(CAST(r AS text) AS numeric), d)::text.
        /// </summary>
        [DbClientEvaluable]
        public static String FormatFixed(double x, int digits) => Fixed(Round(x, digits).ToString("F" + Digits(digits).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));

        /// <summary>
        /// Round(x, digits) with exactly digits decimals, '.' separator, no grouping; digits: a constant 0 .. 10
        /// </summary>
        [DbClientEvaluable]
        public static String FormatFixed(decimal x, int digits) => Fixed(Round(x, digits).ToString("F" + Digits(digits).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));

        static String Fixed(String s)
        {
            if (s.Length > 1 && s[0] == '-')
            {
                foreach (var c in s.AsSpan(1))
                    if (c != '0' && c != '.')
                        return s;
                return s.Substring(1);
            }
            return s;
        }

        /// <summary>
        /// The value of an optional '-' and 1 .. 9 ASCII digits, nothing else (no spaces, no '+'), null when it doesn't parse
        /// </summary>
        [DbClientEvaluable]
        public static int? TryParseInt(String s)
        {
            var v = ParseDigits(s, 9);
            return v == null ? null : (int)v.Value;
        }

        /// <summary>
        /// The value of an optional '-' and 1 .. 18 ASCII digits, nothing else (no spaces, no '+'), null when it doesn't parse
        /// </summary>
        [DbClientEvaluable]
        public static long? TryParseLong(String s) => ParseDigits(s, 18);

        static long? ParseDigits(String s, int max)
        {
            if (s == null)
                return null;
            var i = 0;
            var neg = s.Length > 0 && s[0] == '-';
            if (neg)
                i = 1;
            var n = s.Length - i;
            if (n < 1 || n > max)
                return null;
            long v = 0;
            for (; i < s.Length; ++i)
            {
                var c = s[i];
                if (c < '0' || c > '9')
                    return null;
                v = v * 10 + (c - '0');
            }
            return neg ? -v : v;
        }

        /// <summary>
        /// SHA-256 of the UTF-8 bytes of s, 64 lowercase hex digits
        /// </summary>
        [DbClientEvaluable]
        public static String Sha256Hex(String s)
        {
            if (s == null)
                return null;
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
        }

        /// <summary>
        /// Number of code points of a string
        /// </summary>
        internal static long CodePoints(ReadOnlySpan<char> s)
        {
            long n = s.Length;
            for (var i = 0; i < s.Length; ++i)
                if (Char.IsLowSurrogate(s[i]) && i > 0 && Char.IsHighSurrogate(s[i - 1]))
                    --n;
            return n;
        }

        /// <summary>
        /// The UTF-16 offset after count code points from offset (clamped to the length)
        /// </summary>
        static int CpOffset(String s, int offset, int count)
        {
            var i = offset;
            while (count > 0 && i < s.Length)
            {
                i += (Char.IsHighSurrogate(s[i]) && i + 1 < s.Length && Char.IsLowSurrogate(s[i + 1])) ? 2 : 1;
                --count;
            }
            return i;
        }

        static int CpOffset(String s, int count) => CpOffset(s, 0, count);

        #endregion//Text

        #region Numbers

        /// <summary>
        /// a / b, onZero when b = 0
        /// </summary>
        [DbClientEvaluable]
        public static double SafeDivide(double a, double b, double onZero) => b == 0 ? onZero : a / b;

        /// <summary>
        /// a / b truncated toward zero (like C#), onZero when b = 0 (long.MinValue / -1 wraps in C#, the servers report an overflow: a listed
        /// deviation)
        /// </summary>
        [DbClientEvaluable]
        public static long SafeDivide(long a, long b, long onZero) => b == 0 ? onZero : b == -1 ? unchecked(-a) : a / b;

        /// <summary>
        /// The remainder with the sign of a (like C# %), null when b = 0
        /// </summary>
        [DbClientEvaluable]
        public static long? Mod(long a, long b) => b == 0 ? null : b == -1 ? 0 : a % b;

        static readonly double[] Pow10 = [1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10];

        static int Digits(int d)
        {
            if ((uint)d > 10)
                throw new ArgumentOutOfRangeException(nameof(d), d, "The digits of Sql.Round / Sql.FormatFixed must be 0 .. 10");
            return d;
        }

        /// <summary>
        /// 10^d as the double the renderings use (d = 0 .. 10)
        /// </summary>
        internal static double PowerOf10(int d) => Pow10[Digits(d)];

        /// <summary>
        /// Rounded to d decimals, half away from zero, with the formula SIGN(x) * FLOOR(ABS(x) * 10^d + 0.5) / 10^d on every side (not
        /// Math.Round, which rounds half to even). d: a constant 0 .. 10.
        /// </summary>
        [DbClientEvaluable]
        public static double Round(double x, int d)
        {
            var p = Pow10[Digits(d)];
            return Math.Sign(x) * Math.Floor(Math.Abs(x) * p + 0.5) / p;
        }

        /// <summary>
        /// Rounded to d decimals, half away from zero (native ROUND on both servers)
        /// </summary>
        [DbClientEvaluable]
        public static decimal Round(decimal x, int d) => Math.Round(x, Digits(d), MidpointRounding.AwayFromZero);

        /// <summary>
        /// The largest integer &lt;= x
        /// </summary>
        [DbClientEvaluable]
        public static double Floor(double x) => Math.Floor(x);

        /// <summary>
        /// The largest integer &lt;= x
        /// </summary>
        [DbClientEvaluable]
        public static decimal Floor(decimal x) => Math.Floor(x);

        /// <summary>
        /// The smallest integer &gt;= x
        /// </summary>
        [DbClientEvaluable]
        public static double Ceiling(double x) => Math.Ceiling(x);

        /// <summary>
        /// The smallest integer &gt;= x
        /// </summary>
        [DbClientEvaluable]
        public static decimal Ceiling(decimal x) => Math.Ceiling(x);

        /// <summary>
        /// x without its fraction (toward zero)
        /// </summary>
        [DbClientEvaluable]
        public static double Truncate(double x) => Math.Truncate(x);

        /// <summary>
        /// x without its fraction (toward zero)
        /// </summary>
        [DbClientEvaluable]
        public static decimal Truncate(decimal x) => Math.Truncate(x);

        /// <summary>
        /// |x|
        /// </summary>
        [DbClientEvaluable]
        public static double Abs(double x) => Math.Abs(x);

        /// <summary>
        /// |x|
        /// </summary>
        [DbClientEvaluable]
        public static long Abs(long x) => Math.Abs(x);

        /// <summary>
        /// |x|
        /// </summary>
        [DbClientEvaluable]
        public static int Abs(int x) => Math.Abs(x);

        /// <summary>
        /// |x|
        /// </summary>
        [DbClientEvaluable]
        public static decimal Abs(decimal x) => Math.Abs(x);

        /// <summary>
        /// -1, 0 or 1
        /// </summary>
        [DbClientEvaluable]
        public static int Sign(double x) => Math.Sign(x);

        /// <summary>
        /// -1, 0 or 1
        /// </summary>
        [DbClientEvaluable]
        public static int Sign(long x) => Math.Sign(x);

        /// <summary>
        /// -1, 0 or 1
        /// </summary>
        [DbClientEvaluable]
        public static int Sign(decimal x) => Math.Sign(x);

        /// <summary>
        /// x limited to lo .. hi: LEAST(GREATEST(x, lo), hi) (total: never throws, hi wins when lo &gt; hi)
        /// </summary>
        [DbClientEvaluable]
        public static T Clamp<T>(T x, T lo, T hi)
        {
            var c = Comparer<T>.Default;
            var v = c.Compare(x, lo) >= 0 ? x : lo;
            return c.Compare(v, hi) <= 0 ? v : hi;
        }

        /// <summary>
        /// Natural logarithm, null for x &lt;= 0
        /// </summary>
        [DbClientEvaluable]
        public static double? Ln(double x) => x > 0 ? Math.Log(x) : null;

        /// <summary>
        /// Base 10 logarithm, null for x &lt;= 0
        /// </summary>
        [DbClientEvaluable]
        public static double? Log10(double x) => x > 0 ? Math.Log10(x) : null;

        /// <summary>
        /// Square root, null for x &lt; 0
        /// </summary>
        [DbClientEvaluable]
        public static double? Sqrt(double x) => x >= 0 ? Math.Sqrt(x) : null;

        /// <summary>
        /// e^x (an overflow, x above about 709, is an error on the servers)
        /// </summary>
        [DbClientEvaluable]
        public static double Exp(double x) => Math.Exp(x);

        /// <summary>
        /// Sine (radians)
        /// </summary>
        [DbClientEvaluable]
        public static double Sin(double x) => Math.Sin(x);

        /// <summary>
        /// Cosine (radians)
        /// </summary>
        [DbClientEvaluable]
        public static double Cos(double x) => Math.Cos(x);

        /// <summary>
        /// Arc sine (radians), null outside -1 .. 1
        /// </summary>
        [DbClientEvaluable]
        public static double? Asin(double x) => x >= -1 && x <= 1 ? Math.Asin(x) : null;

        /// <summary>
        /// The angle of (x, y) in radians
        /// </summary>
        [DbClientEvaluable]
        public static double Atan2(double y, double x) => Math.Atan2(y, x);

        /// <summary>
        /// Degrees to radians
        /// </summary>
        [DbClientEvaluable]
        public static double Radians(double degrees) => degrees * (Math.PI / 180.0);

        #endregion//Numbers

        #region Dates (UTC)

        /// <summary>
        /// The smallest DateTime the date functions produce (MySql DATETIME's range, enforced on every provider)
        /// </summary>
        public static readonly DateTime MinDate = new DateTime(1000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// The largest DateTime the date functions produce (microsecond precision)
        /// </summary>
        public static readonly DateTime MaxDate = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9999990);

        /// <summary>
        /// The server's time (MySql UTC_TIMESTAMP(6): the statement start; PostgreSql now(): the transaction start; SQLite: the statement, with
        /// milliseconds). Never computed in C# inside a query (never hoisted); called from C# it is DateTime.UtcNow.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "milliseconds (the other databases: microseconds)")]
        public static DateTime UtcNow() => DateTime.UtcNow;

        /// <summary>
        /// The start of the unit containing x, in UTC (IsoWeek: Monday 00:00)
        /// </summary>
        [DbClientEvaluable]
        public static DateTime Truncate(DateTime x, DbTimeUnit unit)
        {
            switch (unit)
            {
                case DbTimeUnit.Minute:
                    return new DateTime(x.Year, x.Month, x.Day, x.Hour, x.Minute, 0, DateTimeKind.Utc);
                case DbTimeUnit.Hour:
                    return new DateTime(x.Year, x.Month, x.Day, x.Hour, 0, 0, DateTimeKind.Utc);
                case DbTimeUnit.Day:
                    return new DateTime(x.Year, x.Month, x.Day, 0, 0, 0, DateTimeKind.Utc);
                case DbTimeUnit.IsoWeek:
                    {
                        var d = new DateTime(x.Year, x.Month, x.Day, 0, 0, 0, DateTimeKind.Utc);
                        var back = ((int)d.DayOfWeek + 6) % 7;
                        return d.Ticks - back * TimeSpan.TicksPerDay < 0 ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc) : d.AddDays(-back);
                    }
                case DbTimeUnit.Month:
                    return new DateTime(x.Year, x.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                case DbTimeUnit.Year:
                    return new DateTime(x.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }
            throw new ArgumentOutOfRangeException(nameof(unit), unit, "Unknown DbTimeUnit");
        }

        static DateTime? InRange(long ticks)
        {
            if (ticks < MinDate.Ticks || ticks > MaxDate.Ticks)
                return null;
            return new DateTime(ticks, DateTimeKind.Utc);
        }

        static DateTime? AddTicks(DateTime x, long n, long unit)
        {
            if (n > MaxDate.Ticks / unit || n < -(MaxDate.Ticks / unit))
                return null;
            return InRange(x.Ticks + n * unit);
        }

        /// <summary>
        /// x + n seconds, null outside 1000-01-01 .. 9999-12-31
        /// </summary>
        [DbClientEvaluable]
        public static DateTime? AddSeconds(DateTime x, long n) => AddTicks(x, n, TimeSpan.TicksPerSecond);

        /// <summary>
        /// x + n hours, null outside 1000-01-01 .. 9999-12-31
        /// </summary>
        [DbClientEvaluable]
        public static DateTime? AddHours(DateTime x, long n) => AddTicks(x, n, TimeSpan.TicksPerHour);

        /// <summary>
        /// x + n UTC days, null outside 1000-01-01 .. 9999-12-31
        /// </summary>
        [DbClientEvaluable]
        public static DateTime? AddDays(DateTime x, long n) => AddTicks(x, n, TimeSpan.TicksPerDay);

        /// <summary>
        /// x + n months, clamped to the last day of the month (Jan 31 + 1 month = Feb 28 / 29), null outside 1000-01-01 .. 9999-12-31
        /// </summary>
        [DbClientEvaluable]
        public static DateTime? AddMonths(DateTime x, int n)
        {
            var m = x.Year * 12L + x.Month - 1 + n;
            if (m < 1000 * 12L || m > 9999 * 12L + 11)
                return null;
            var y = (int)(m / 12);
            var mo = (int)(m % 12) + 1;
            var day = Math.Min(x.Day, DateTime.DaysInMonth(y, mo));
            return InRange(new DateTime(y, mo, day).Ticks + x.TimeOfDay.Ticks);
        }

        static long FloorDiv(long a, long b)
        {
            var q = a / b;
            if (a % b != 0 && (a < 0) != (b < 0))
                --q;
            return q;
        }

        /// <summary>
        /// Whole seconds from from to to, floored (-0.5 s is -1)
        /// </summary>
        [DbClientEvaluable]
        public static long DiffSeconds(DateTime from, DateTime to) => FloorDiv(to.Ticks - from.Ticks, TimeSpan.TicksPerSecond);

        /// <summary>
        /// Seconds since 1970-01-01 UTC, floored
        /// </summary>
        [DbClientEvaluable]
        public static long UnixSeconds(DateTime x) => FloorDiv(x.Ticks - DateTime.UnixEpoch.Ticks, TimeSpan.TicksPerSecond);

        /// <summary>
        /// A part of x in UTC (IsoDayOfWeek: 1 = Monday .. 7 = Sunday)
        /// </summary>
        [DbClientEvaluable]
        public static int DatePart(DateTime x, DbDatePart part) => part switch
        {
            DbDatePart.Year => x.Year,
            DbDatePart.Month => x.Month,
            DbDatePart.Day => x.Day,
            DbDatePart.Hour => x.Hour,
            DbDatePart.Minute => x.Minute,
            DbDatePart.Second => x.Second,
            DbDatePart.IsoDayOfWeek => ((int)x.DayOfWeek + 6) % 7 + 1,
            DbDatePart.DayOfYear => x.DayOfYear,
            _ => throw new ArgumentOutOfRangeException(nameof(part), part, "Unknown DbDatePart"),
        };

        /// <summary>
        /// The UTC date of x
        /// </summary>
        [DbClientEvaluable]
        public static DateOnly ToDateOnly(DateTime x) => DateOnly.FromDateTime(x);

        #endregion//Dates
    }

    /// <summary>
    /// The unit of <see cref="Sql.Truncate(DateTime, DbTimeUnit)"/> (a constant: part of the SQL text)
    /// </summary>
    public enum DbTimeUnit
    {
        /// <summary>The start of the minute</summary>
        Minute,
        /// <summary>The start of the hour</summary>
        Hour,
        /// <summary>The start of the day (00:00 UTC)</summary>
        Day,
        /// <summary>Monday 00:00 UTC of the ISO week</summary>
        IsoWeek,
        /// <summary>The first day of the month</summary>
        Month,
        /// <summary>January 1st</summary>
        Year,
    }

    /// <summary>
    /// The part of <see cref="Sql.DatePart(DateTime, DbDatePart)"/> (a constant: part of the SQL text)
    /// </summary>
    public enum DbDatePart
    {
        /// <summary>The year</summary>
        Year,
        /// <summary>1 .. 12</summary>
        Month,
        /// <summary>1 .. 31</summary>
        Day,
        /// <summary>0 .. 23</summary>
        Hour,
        /// <summary>0 .. 59</summary>
        Minute,
        /// <summary>0 .. 59 (the fraction dropped)</summary>
        Second,
        /// <summary>1 = Monday .. 7 = Sunday</summary>
        IsoDayOfWeek,
        /// <summary>1 .. 366</summary>
        DayOfYear,
    }

    /// <summary>
    /// Functions the dialect must translate (translator -> dialect contract). The [DbFunction] / Sql.* translation composes most functions
    /// from these primitives (CASE, COALESCE, NULLIF, comparisons), so a dialect renders small pieces with its own spelling.
    /// </summary>
    public enum DbSqlFunction
    {
        Count, CountDistinct, Sum, Min, Max, Avg, AnyValue,
        Between, Like, Match, MatchRank,
        /// <summary> A full text match where EVERY word must match as a PREFIX (DbTableData search): args as Match, the query text from
        /// DbDialect.PrefixSearchQuery (MySql "+w1* +w2*" in boolean mode, PostgreSql to_tsquery("'w1':* &amp; 'w2':*")) </summary>
        MatchPrefixes,
        Now, Coalesce, If, Greatest, Least,
        Year, Quarter, Month, Day, Hour, Minute, Second, Date,
        /// <summary> Length = characters on both (MySql CHAR_LENGTH, never LENGTH = bytes). Lower / Upper: Unicode simple case mapping with an
        /// explicit code point collation around the argument (MySql LOWER(x COLLATE utf8mb4_0900_bin), PostgreSql lower(x COLLATE pg_c_utf8)). </summary>
        Length, Lower, Upper, Trim, Substring,
        New,
        /// <summary> Sql.Regex: a predicate (MySql REGEXP_LIKE, PostgreSql ~ / ~*), args: value, pattern, case insensitive (a bool literal) </summary>
        Regex,

        /// <summary> Greatest / Least of nullable arguments (the larger / smaller non null one): MySql GREATEST(COALESCE(a, b), COALESCE(b, a)), PostgreSql GREATEST(a, b) </summary>
        GreatestNullable, LeastNullable,
        /// <summary> NULLIF(a, b) </summary>
        NullIf,
        /// <summary> The argument compared / searched by code point: MySql x COLLATE utf8mb4_0900_bin (CONVERT(x USING utf8mb4) for non Unicode
        /// columns; nothing when x already has an explicit collation), PostgreSql x COLLATE "C" for a column (nothing for values) </summary>
        Ordinal,
        /// <summary> a = b, NULL = NULL is true: MySql a &lt;=&gt; b, PostgreSql a IS NOT DISTINCT FROM b </summary>
        NullSafeEqual,
        /// <summary> a &lt;&gt; b, NULL &lt;&gt; NULL is false: MySql NOT (a &lt;=&gt; b), PostgreSql a IS DISTINCT FROM b </summary>
        NullSafeNotEqual,
        /// <summary> COALESCE(predicate, FALSE) </summary>
        FalseIfNull,
        /// <summary> Removes spaces only: MySql TRIM(s), PostgreSql btrim(s, ' ') </summary>
        TrimSpaces,
        /// <summary> args: s, start (0 based), length; clamped: SUBSTRING(s, GREATEST(start, 0) + 1, GREATEST(length, 0)) </summary>
        SubstringClamped,
        /// <summary> args: s, n: LEFT(s, GREATEST(n, 0)) </summary>
        Left,
        /// <summary> args: s, n: RIGHT(s, GREATEST(n, 0)) </summary>
        Right,
        /// <summary> args: s, width, pad: CASE WHEN CHAR_LENGTH(s) &gt;= width OR pad = '' THEN s ELSE LPAD(s, width, pad) END </summary>
        PadLeft,
        /// <summary> as PadLeft with RPAD </summary>
        PadRight,
        /// <summary> args: s, n: REPEAT(s, n) </summary>
        Repeat,
        /// <summary> args: s (ordinal), sep, index, CHAR_LENGTH(sep) </summary>
        SplitPart,
        /// <summary> args: s (ordinal), find: 0 based position, -1 when missing </summary>
        Position,
        /// <summary> args: s (ordinal), find: a bool </summary>
        Contains,
        /// <summary> args: s (ordinal), find, CHAR_LENGTH(find): a bool </summary>
        StartsWith,
        /// <summary> args: s (ordinal), find, CHAR_LENGTH(find): a bool </summary>
        EndsWith,
        /// <summary> args: s (ordinal), find, CHAR_LENGTH(find): the number of non overlapping matches </summary>
        Occurrences,
        /// <summary> args: s (ordinal), find, with </summary>
        Replace,
        /// <summary> args: x (an integer): its decimal text </summary>
        ToText,
        /// <summary> args: x (rounded already), digits (an int literal): the fixed point text </summary>
        FormatFixed,
        /// <summary> args: s: an int or null </summary>
        TryParseInt,
        /// <summary> args: s: a long or null </summary>
        TryParseLong,
        /// <summary> args: s: SHA-256 of the UTF-8 bytes as lowercase hex </summary>
        Sha256Hex,
        /// <summary> args: x, digits (an int literal): native decimal ROUND </summary>
        RoundDecimal,
        /// <summary> FLOOR(x) </summary>
        Floor,
        /// <summary> CEILING(x) </summary>
        Ceiling,
        /// <summary> Toward zero: MySql TRUNCATE(x, 0), PostgreSql trunc(x) </summary>
        Truncate,
        /// <summary> ABS(x) </summary>
        Abs,
        /// <summary> SIGN(x) as an int </summary>
        Sign,
        /// <summary> LN(x) (the translator guards the domain) </summary>
        Ln,
        /// <summary> LOG10(x) (the translator guards the domain) </summary>
        Log10,
        /// <summary> SQRT(x) (the translator guards the domain) </summary>
        Sqrt,
        /// <summary> EXP(x) </summary>
        Exp,
        /// <summary> SIN(x) </summary>
        Sin,
        /// <summary> COS(x) </summary>
        Cos,
        /// <summary> ASIN(x) (the translator guards the domain) </summary>
        Asin,
        /// <summary> ATAN2(y, x) </summary>
        Atan2,
        /// <summary> RADIANS(x) </summary>
        Radians,
        /// <summary> Signed 64 bit a &amp; b (MySql: CAST(.. AS SIGNED), its bit operators are unsigned) </summary>
        BitAnd,
        /// <summary> Signed 64 bit a | b </summary>
        BitOr,
        /// <summary> Signed 64 bit a ^ b (PostgreSql #) </summary>
        BitXor,
        /// <summary> Signed 64 bit ~a </summary>
        BitNot,
        /// <summary> Signed 64 bit a &lt;&lt; n (n an int literal) </summary>
        ShiftLeft,
        /// <summary> Arithmetic a &gt;&gt; n (n an int literal) </summary>
        ShiftRight,
        /// <summary> (long)x of a floating point / decimal x: toward zero (MySql CAST(TRUNCATE(x, 0) AS SIGNED), PostgreSql trunc(x)::int8) </summary>
        ToLong,
        /// <summary> args: x, unit (a DbTimeUnit literal): the start of the unit in UTC </summary>
        TruncateTime,
        /// <summary> args: x, n: x + n seconds </summary>
        AddSeconds,
        /// <summary> args: x, n: x + n hours </summary>
        AddHours,
        /// <summary> args: x, n: x + n UTC days </summary>
        AddDays,
        /// <summary> args: x, n: x + n months (clamped to the month's end) </summary>
        AddMonths,
        /// <summary> args: from, to: whole seconds, floored </summary>
        DiffSeconds,
        /// <summary> args: x: seconds since 1970-01-01 UTC, floored </summary>
        UnixSeconds,
        /// <summary> args: x, part (a DbDatePart literal): an int </summary>
        DatePart,
        /// <summary> args: x: the UTC date </summary>
        ToDateOnly,
        /// <summary> args: a column in a stored form ([DbRoundtrip], DbColumnDef.Stored): its value where SQL needs one. Ticks: the server's date
        /// time (or time of a TimeOnly member), microseconds; a char code: a one character text (UTF-16 code unit) </summary>
        StoredValue,
        /// <summary> args: ticks (a BIGINT of 100 ns since 0001-01-01 UTC): the server's UTC date time, microseconds (floored) </summary>
        TicksToDateTime,
        /// <summary> args: a server date time: its ticks (BIGINT, microseconds * 10) </summary>
        DateTimeToTicks,
        /// <summary> args: ticks since midnight: the server's time, microseconds (floored) </summary>
        TicksToTime,
        /// <summary> args: a server time: its ticks since midnight </summary>
        TimeToTicks,
    }

    /// <summary>
    /// A translated argument of a function / operator hook: the node, written through the callback (DbExprWriter) so the dialect never needs
    /// to walk sub nodes itself (it may inspect Node.Kind / Node.Type to choose a form)
    /// </summary>
    public readonly struct DbExprArg
    {
        /// <summary>
        /// The translated argument
        /// </summary>
        public readonly DbExprNode Node;

        /// <summary>
        /// Wrap a node
        /// </summary>
        public DbExprArg(DbExprNode node) => Node = node;
    }

    /// <summary>
    /// Callback from the dialect into the translator to write an argument
    /// </summary>
    public delegate void DbExprWriter(ref DbSqlWriter w, in DbExprArg arg);
}

namespace SysWeaver.Db
{
    /// <summary>
    /// A custom SQL function: data only, no provider subclassing. Templates use {0}..{n} for the arguments (columns or parameters).
    /// <code>
    /// p.Functions.Add(new DbFunctionDef("Distance", new() { ["MySql"] = "ST_Distance_Sphere(POINT({1}, {0}), POINT({3}, {2}))", ["PostgreSql"] = "earth_distance(ll_to_earth({0}, {1}), ll_to_earth({2}, {3}))" }));
    /// </code>
    /// Templates are raw SQL: they count in DbParams.RawSql / RawSqlCallSites, every registered template is checked at Start against the ACTIVE
    /// provider (a missing template is a startup error, not a first use error), and the result type is fixed by casting the template result
    /// to the C# type of Sql.Call&lt;T&gt; (MySql / returns DECIMAL, PostgreSql real: ties would sort differently otherwise). Templates needing an
    /// extension (earthdistance, pg_trgm) list it in RequiredExtensions, checked at Start.
    /// </summary>
    public sealed record DbFunctionDef(String Name, System.Collections.Generic.Dictionary<String, String> Templates, params String[] RequiredExtensions);
}
