using System;
using System.Globalization;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Range partitioning on SQL Server: a partition FUNCTION (the boundaries, RANGE RIGHT: half open ranges [lower, upper)) and a partition
    /// SCHEME (the filegroups) per table. SQL Server has no partition NAMES, only numbers that shift when a range is merged: the layer's names
    /// (p202611, p1000, pmax) are derived from the bounds, and the naming rule is stored in the function name so the catalog reader reports the
    /// same names the core plans with:
    /// <c>pf_&lt;table&gt;_&lt;unit&gt;[_o]</c> (unit: h, d, w, mo, q, y for time intervals, s&lt;step&gt; for integer steps; _o = an overflow
    /// partition is declared), the scheme is <c>ps_&lt;same suffix&gt;</c>.
    /// </summary>
    /// <remarks>
    /// Partition k (1 based, $PARTITION order) of n boundaries b1 &lt; ... &lt; bn: k = 1 is (-inf, b1) and named after its lower bound
    /// Lower(b1); 1 &lt; k &lt;= n is [b(k-1), bk) named after b(k-1); k = n + 1 is [bn, +inf): the overflow partition "pmax" when declared,
    /// else not reported (it exists physically and stays empty: the OverflowAlwaysOpen deviation).
    /// </remarks>
    internal static class MsSqlPartitions
    {
        /// <summary>
        /// The unit code of a range partitioning: h, d, w, mo, q, y, s&lt;step&gt;
        /// </summary>
        public static String Unit(DbRangePartitioning rp) => rp.Interval switch
        {
            DbTimeInterval.Hour => "h",
            DbTimeInterval.Day => "d",
            DbTimeInterval.Week => "w",
            DbTimeInterval.Month => "mo",
            DbTimeInterval.Quarter => "q",
            DbTimeInterval.Year => "y",
            null => String.Concat("s", rp.Step.ToString(CultureInfo.InvariantCulture)),
            _ => "y",
        };

        static String Suffix(String table, DbRangePartitioning rp) => String.Concat(table, "_", Unit(rp), rp.Overflow ? "_o" : "");

        /// <summary>
        /// The partition function of a table: pf_&lt;table&gt;_&lt;unit&gt;[_o]
        /// </summary>
        public static String Function(String table, DbRangePartitioning rp) => String.Concat("pf_", Suffix(table, rp));

        /// <summary>
        /// The partition scheme of a table: ps_&lt;table&gt;_&lt;unit&gt;[_o]
        /// </summary>
        public static String Scheme(String table, DbRangePartitioning rp) => String.Concat("ps_", Suffix(table, rp));

        /// <summary>
        /// The naming rule of a partition function name (false: not a function the layer created, the partitions get generic names)
        /// </summary>
        public static bool TryParse(String function, out DbTimeInterval? interval, out long step, out bool overflow)
        {
            interval = null;
            step = 0;
            overflow = false;
            if (function == null || !function.StartsWith("pf_", StringComparison.Ordinal))
                return false;
            var s = function.AsSpan();
            if (s.EndsWith("_o"))
            {
                overflow = true;
                s = s.Slice(0, s.Length - 2);
            }
            var u = s.LastIndexOf('_');
            if (u < 3)
                return false;
            var unit = s.Slice(u + 1);
            switch (unit)
            {
                case "h":
                    interval = DbTimeInterval.Hour;
                    return true;
                case "d":
                    interval = DbTimeInterval.Day;
                    return true;
                case "w":
                    interval = DbTimeInterval.Week;
                    return true;
                case "mo":
                    interval = DbTimeInterval.Month;
                    return true;
                case "q":
                    interval = DbTimeInterval.Quarter;
                    return true;
                case "y":
                    interval = DbTimeInterval.Year;
                    return true;
            }
            if (unit.Length > 1 && unit[0] == 's' && long.TryParse(unit.Slice(1), NumberStyles.None, CultureInfo.InvariantCulture, out step) && step > 0)
                return true;
            step = 0;
            return false;
        }

        /// <summary>
        /// The lower bound of the range that ends at upper
        /// </summary>
        public static Object Lower(Object upper, DbTimeInterval? interval, long step) => upper switch
        {
            long l => l - step,
            DateTime d => interval switch
            {
                DbTimeInterval.Hour => d.AddHours(-1),
                DbTimeInterval.Day => d.AddDays(-1),
                DbTimeInterval.Week => d.AddDays(-7),
                DbTimeInterval.Month => d.AddMonths(-1),
                DbTimeInterval.Quarter => d.AddMonths(-3),
                _ => d.AddYears(-1),
            },
            _ => null,
        };

        /// <summary>
        /// The upper bound of the range that starts at lower
        /// </summary>
        public static Object Upper(Object lower, DbTimeInterval? interval, long step) => lower switch
        {
            long l => l + step,
            DateTime d => interval switch
            {
                DbTimeInterval.Hour => d.AddHours(1),
                DbTimeInterval.Day => d.AddDays(1),
                DbTimeInterval.Week => d.AddDays(7),
                DbTimeInterval.Month => d.AddMonths(1),
                DbTimeInterval.Quarter => d.AddMonths(3),
                _ => d.AddYears(1),
            },
            _ => null,
        };

        /// <summary>
        /// The layer's name of the range starting at lower (DbRangePartitioning.Name / StepName)
        /// </summary>
        public static String Name(Object lower, DbTimeInterval? interval) => lower switch
        {
            long l => DbRangePartitioning.StepName(l),
            DateTime d => interval switch
            {
                DbTimeInterval.Hour => "p" + d.ToString("yyyyMMddHH", CultureInfo.InvariantCulture),
                DbTimeInterval.Day or DbTimeInterval.Week => "p" + d.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                DbTimeInterval.Month or DbTimeInterval.Quarter => "p" + d.ToString("yyyyMM", CultureInfo.InvariantCulture),
                _ => "p" + d.ToString("yyyy", CultureInfo.InvariantCulture),
            },
            _ => null,
        };

        /// <summary>
        /// The range [lower, upper) of a layer partition name of a table (false: not a name of this partitioning, or the overflow "pmax")
        /// </summary>
        public static bool TryRange(String name, DbTimeInterval? interval, long step, out Object lower, out Object upper)
        {
            lower = upper = null;
            if (name == null || name.Length < 2 || name[0] != 'p' || name == "pmax")
                return false;
            if (interval == null)
            {
                var neg = name.StartsWith("pm", StringComparison.Ordinal);
                if (!long.TryParse(name.AsSpan(neg ? 2 : 1), NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                    return false;
                lower = neg ? -v : v;
                upper = (neg ? -v : v) + step;
                return true;
            }
            var fmt = interval switch
            {
                DbTimeInterval.Hour => "yyyyMMddHH",
                DbTimeInterval.Day or DbTimeInterval.Week => "yyyyMMdd",
                DbTimeInterval.Month or DbTimeInterval.Quarter => "yyyyMM",
                _ => "yyyy",
            };
            if (!DateTime.TryParseExact(name.AsSpan(1), fmt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d))
                return false;
            d = DateTime.SpecifyKind(d, DateTimeKind.Utc);
            lower = d;
            upper = Upper(d, interval, 0);
            return true;
        }
    }
}
