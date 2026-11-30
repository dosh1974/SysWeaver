using System;
using System.Data.SQLite;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// The functions and the collation the dialect needs and SQLite doesn't have, bound to every connection of the provider (C#, deterministic):
    /// - swdb_lower(x) / swdb_upper(x): Unicode simple case mapping (SQLite's lower / upper are ASCII only)
    /// - swdb_regex(x, pattern, ci): .NET regular expressions (1 / 0, NULL for a NULL argument), at most 2 seconds per match
    /// - swdb_sha256(x): the lower case hex SHA-256 of the UTF-8 text
    /// - swdb_split_part(x, separator, n): the n-th (1 based) part, '' beyond the last (PostgreSql split_part)
    /// - swdb_iso_ticks(x): the ticks (UTC) of an ISO 8601 date time text with a T (JSON date times), NULL for any other text
    /// - collation SWDB_CI: case insensitive (ordinal ignoring case: the same as the layer's key comparer)
    /// - collation SWDB_DECIMAL: decimal texts by their value ([DbRoundtrip] decimals: "10" after "9", "1.0" equal to "1", like C#)
    /// Other SQLite tools opening the database file don't have them: a CASE INSENSITIVE column, a [DbRoundtrip] decimal column (their
    /// collations) or a [DbJsonIndex] on a date time path (swdb_iso_ticks) can't be read / written there.
    /// </summary>
    internal static class SqliteFunctions
    {
        /// <summary>
        /// The case insensitive collation
        /// </summary>
        public const String CaseInsensitive = "SWDB_CI";

        /// <summary>
        /// The collation of an exact decimal column ([DbRoundtrip], DECIMAL TEXT): compares the texts as decimals
        /// </summary>
        public const String DecimalOrder = "SWDB_DECIMAL";

        const SQLiteFunctionFlags Flags = SQLiteFunctionFlags.SQLITE_UTF8 | SQLiteFunctionFlags.SQLITE_DETERMINISTIC | SQLiteFunctionFlags.SQLITE_INNOCUOUS;

        static SQLiteFunctionAttribute Scalar(String name, int args) => new SQLiteFunctionAttribute(name, args, FunctionType.Scalar) { FuncFlags = Flags };

        /// <summary>
        /// Bind everything to an open connection
        /// </summary>
        public static void Bind(SQLiteConnection c)
        {
            c.BindFunction(Scalar("swdb_lower", 1), new Lower());
            c.BindFunction(Scalar("swdb_upper", 1), new Upper());
            c.BindFunction(Scalar("swdb_regex", 3), new RegexMatch());
            c.BindFunction(Scalar("swdb_sha256", 1), new Sha256());
            c.BindFunction(Scalar("swdb_split_part", 3), new SplitPart());
            c.BindFunction(Scalar("swdb_iso_ticks", 1), new IsoTicks());
            c.BindFunction(new SQLiteFunctionAttribute(CaseInsensitive, 0, FunctionType.Collation), new CaseInsensitiveCollation());
            c.BindFunction(new SQLiteFunctionAttribute(DecimalOrder, 0, FunctionType.Collation), new DecimalCollation());
        }

        static String Text(Object o) => o switch
        {
            null or DBNull => null,
            String s => s,
            byte[] b => Encoding.UTF8.GetString(b),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => o.ToString(),
        };

        sealed class Lower : SQLiteFunction
        {
            // the C# meaning itself (simple case mapping, the dotted capital I included)
            public override Object Invoke(Object[] args) => Text(args[0]) is { } s ? Sql.Lower(s) : DBNull.Value;
        }

        sealed class Upper : SQLiteFunction
        {
            public override Object Invoke(Object[] args) => Text(args[0]) is { } s ? Sql.Upper(s) : DBNull.Value;
        }

        static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

        sealed class RegexMatch : SQLiteFunction
        {
            public override Object Invoke(Object[] args)
            {
                var s = Text(args[0]);
                var p = Text(args[1]);
                if (s == null || p == null)
                    return DBNull.Value;
                var ci = args[2] is long l && l != 0 || args[2] is bool b && b;
                var o = RegexOptions.CultureInvariant | (ci ? RegexOptions.IgnoreCase : RegexOptions.None);
                return Regex.IsMatch(s, p, o, MatchTimeout) ? 1L : 0L;
            }
        }

        sealed class Sha256 : SQLiteFunction
        {
            public override Object Invoke(Object[] args)
            {
                var s = Text(args[0]);
                if (s == null)
                    return DBNull.Value;
                return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)));
            }
        }

        sealed class SplitPart : SQLiteFunction
        {
            public override Object Invoke(Object[] args)
            {
                var s = Text(args[0]);
                var sep = Text(args[1]);
                if (s == null || sep == null || args[2] is null or DBNull)
                    return DBNull.Value;
                var n = Convert.ToInt64(args[2], CultureInfo.InvariantCulture);
                if (n < 1)
                    return "";
                if (sep.Length == 0)
                    return n == 1 ? s : "";
                var start = 0;
                for (var i = 1; i < n; ++i)
                {
                    var j = s.IndexOf(sep, start, StringComparison.Ordinal);
                    if (j < 0)
                        return "";
                    start = j + sep.Length;
                }
                var e = s.IndexOf(sep, start, StringComparison.Ordinal);
                return e < 0 ? s.Substring(start) : s.Substring(start, e - start);
            }
        }

        sealed class IsoTicks : SQLiteFunction
        {
            public override Object Invoke(Object[] args)
            {
                var s = Text(args[0]);
                if (s == null || s.Length < 19 || s[10] != 'T' || s[4] != '-')
                    return DBNull.Value;
                if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
                    return DBNull.Value;
                return d.UtcTicks;
            }
        }

        sealed class CaseInsensitiveCollation : SQLiteFunction
        {
            public override int Compare(String param1, String param2) => String.Compare(param1, param2, StringComparison.OrdinalIgnoreCase);
        }

        sealed class DecimalCollation : SQLiteFunction
        {
            /// <summary> By value; a text that isn't a decimal sorts after every decimal, ordinal among those (a total order) </summary>
            public override int Compare(String param1, String param2)
            {
                var a = decimal.TryParse(param1, NumberStyles.Float, CultureInfo.InvariantCulture, out var x);
                var b = decimal.TryParse(param2, NumberStyles.Float, CultureInfo.InvariantCulture, out var y);
                if (a && b)
                    return x.CompareTo(y);
                if (a != b)
                    return a ? -1 : 1;
                return String.CompareOrdinal(param1, param2);
            }
        }
    }
}
