using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// Provider neutral partitioning model, see _docs/04_Partitioning.md. The layer creates TIME / STEP RANGE partitioning (the retention use case)
    /// and fixed KEY / HASH partitioning (ByKey, created with the table only); it never creates List / explicit ranges or sub partitions. Existing tables partitioned another way are adopted and
    /// read / written normally (DbPartitionState reports their scheme), maintenance skips them.
    ///
    ///                       MySql                                         PostgreSql
    ///  ByTime(col, ...)     PARTITION BY RANGE COLUMNS(col) / RANGE(expr)  PARTITION BY RANGE (col) + child tables per interval
    ///  ByStep(col, ...)     PARTITION BY RANGE COLUMNS(col)                PARTITION BY RANGE (col) + child tables per step
    ///  ByKey(cols, n)       PARTITION BY KEY(cols) PARTITIONS n             PARTITION BY HASH (cols) + n child tables (MODULUS n)
    ///
    /// Rules enforced at definition time (both providers, <see cref="DbDefinitionException"/>): partition columns are part of the PK and every
    /// unique index, no foreign keys.
    /// Bounds are half open [from, to), the overflow partition (default on, on BOTH providers) maps to MAXVALUE (MySql) / DEFAULT (PostgreSql).
    /// </summary>
    public abstract class DbPartitioning
    {
        /// <summary>
        /// SQL Server: a shared partition scheme / function to use (null = one per table, named after it). Ignored by other providers.
        /// </summary>
        public String Scheme { get; init; }

        /// <summary>
        /// Explicitly not partitioned (overrides a type attribute)
        /// </summary>
        public static DbPartitioning None => DbNoPartitioning.Instance;

        public abstract DbPartitionKind Kind { get; }

        /// <summary>
        /// Member names (code names) of the partition key
        /// </summary>
        public abstract IReadOnlyList<String> Members { get; }

        /// <summary>
        /// Time RANGE partitions on a DateTime / DateOnly / epoch member, maintained automatically (see <see cref="DbPartitionMaintenance"/>):
        /// - "ahead" future partitions are always kept created
        /// - partitions older than "keep" intervals are dropped (keep is the ONE retention switch: 0 = never, a table without keep never loses a
        ///   partition; DbParams.PartitionDrops = false is a db wide kill switch that only logs what would be dropped), instead of delete based
        ///   retention (a periodic DELETE per table)
        /// - overflow (default true, the SAME on every provider): an overflow partition catches rows beyond the last range (MySql pmax VALUES LESS
        ///   THAN MAXVALUE, PostgreSql DEFAULT), so inserts never fail when maintenance is late; rows that land there are REPORTED, never moved.
        ///   overflow: false = no overflow partition on any provider: such an insert fails with <see cref="DbStatementException"/> (Kind
        ///   PartitionMissing) everywhere, and PostgreSql can DETACH CONCURRENTLY (with a DEFAULT partition it detaches with a short lock timeout
        ///   and retries).
        /// Partition names (fixed, 04_Partitioning.md), named by the UTC start of the range: Month p{yyyyMM} (p202611), Day p{yyyyMMdd}
        /// (p20261121), Year p{yyyy} (p2026), Hour p{yyyyMMddHH}; the overflow partition is pmax. PostgreSql child tables are
        /// {table}_{partition name} (Products_p202611), the overflow is the DEFAULT partition {table}_pmax.
        /// </summary>
        public static DbPartitioning ByTime(String member, DbTimeInterval interval, int ahead = 2, int keep = 0, bool overflow = true) => new DbRangePartitioning(member, interval, 0, ahead, keep, overflow);

        /// <summary>
        /// Range on an integer member with a fixed step, maintained like ByTime (ex: long time slice columns, ids)
        /// </summary>
        public static DbPartitioning ByStep(String member, long step, int ahead = 2, int keep = 0, bool overflow = true) => new DbRangePartitioning(member, null, step, ahead, keep, overflow);

        /// <summary>
        /// A fixed number of hash partitions on the members (spreads rows and IO, e.g. over several disks), created WITH the table and never
        /// maintained (no ranges, nothing expires):
        /// - MySql / MariaDB: PARTITION BY KEY(cols) PARTITIONS n, with (PARTITION p0 DATA DIRECTORY = '..', ...) when locations exist
        /// - PostgreSql: PARTITION BY HASH (cols) and n child tables {table}_p0 .. FOR VALUES WITH (MODULUS n, REMAINDER i), tablespaces round robin
        /// - SQL Server / SQLite: not supported, the table is created unpartitioned (a warning is logged)
        /// count: the number of partitions; 0 = the number of partition locations (DbTableOptions.PartitionLocations, else MySqlDbParams.Partitions /
        /// PostgreSqlDbParams.Tablespaces), and NOT partitioned when that is less than 2 (so setups without locations get plain tables).
        /// members: code member names, empty = the primary key. They must be part of the primary key and of every unique index.
        /// An existing table is never repartitioned: an unpartitioned one is adopted as is (an Info in the schema report).
        /// </summary>
        public static DbPartitioning ByKey(IReadOnlyList<String> members, int count = 0) => new DbKeyPartitioning(members, count);

        /// <summary>
        /// A fixed number of hash partitions on the primary key, see <see cref="ByKey(IReadOnlyList{String}, int)"/>
        /// </summary>
        public static DbPartitioning ByKey(int count = 0) => new DbKeyPartitioning(null, count);

        /// <summary>
        /// A canonical text of the settings (definition interning: equal settings = equal key)
        /// </summary>
        internal abstract String Key { get; }

        /// <summary>
        /// Only the library derives from it
        /// </summary>
        internal DbPartitioning() { }
    }

    /// <summary>
    /// Partitioning kinds. The layer creates Range (ByTime / ByStep) and Key (ByKey: MySql KEY, reported as Hash on PostgreSql); List appears in DbPartitionState of adopted tables only.
    /// </summary>
    public enum DbPartitionKind
    {
        /// <summary>
        /// RANGE partitioning (ByTime / ByStep)
        /// </summary>
        Range,
        /// <summary>
        /// HASH (PostgreSql ByKey tables, adopted MySql HASH tables)
        /// </summary>
        Hash,
        /// <summary>
        /// MySql KEY (ByKey on MySql / MariaDB)
        /// </summary>
        Key,
        /// <summary>
        /// LIST (adopted tables only)
        /// </summary>
        List,
    }

    public enum DbTimeInterval
    {
        Hour,
        Day,
        Week,
        Month,
        Quarter,
        Year,
    }


    /// <summary>
    /// Actual partitioning of a table (from the catalog)
    /// </summary>
    public sealed class DbPartitionState
    {
        public DbPartitionKind Kind { get; init; }
        /// <summary>
        /// Partition expression / columns as reported by the server
        /// </summary>
        public String Expression { get; init; }
        public IReadOnlyList<DbPartitionInfo> Partitions { get; init; }
    }

    public sealed class DbPartitionInfo
    {
        public String Name { get; init; }
        /// <summary>
        /// Upper bound / list values / modulus+remainder as text
        /// </summary>
        public String Bound { get; init; }
        /// <summary>
        /// Parsed bound for range partitions (DateTime / long), null otherwise
        /// </summary>
        public Object UpperBound { get; init; }
        public bool IsOverflow { get; init; }
        public long ApproxRows { get; init; }
        public long DataBytes { get; init; }
        public String Location { get; init; }
    }


    /// <summary>
    /// A list of partition operations computed by diffing wanted vs actual, rendered by the dialect.
    /// </summary>
    public sealed class DbPartitionPlan
    {
        public IReadOnlyList<DbPartitionOp> Ops { get; init; }
        public bool IsEmpty => Ops == null || Ops.Count == 0;

        /// <summary>
        /// Readable list of the operations (one per line, with the SQL the dialect would run)
        /// </summary>
        public String ToText()
        {
            if (IsEmpty)
                return "(no partition operations)";
            var sb = new System.Text.StringBuilder();
            foreach (var o in Ops)
                sb.Append(o.Kind.ToString()).Append(' ').Append(o.Name).Append(o.UpperBound == null ? "" : String.Concat(" < ", o.UpperBound is DateTime d ? d.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : Convert.ToString(o.UpperBound, System.Globalization.CultureInfo.InvariantCulture))).Append(o.Location == null ? "" : " in " + o.Location).Append('\n');
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }

    public readonly record struct DbPartitionOp(DbPartitionOpKind Kind, String Name, Object UpperBound, String Location);

    /// <summary>
    /// A partition operation of a plan.
    /// Ranges are half open [from, to) on every provider (MySql VALUES LESS THAN, PostgreSql FROM / TO, SQL Server RANGE RIGHT). Partition names:
    /// MySql / PostgreSql have real names (p202611 / Products_p202611, overflow pmax / Products_pmax), SQL Server partitions are numbered: the layer derives the same synthetic names
    /// from the boundaries, so maintenance and Partition("p202611") work everywhere. SQL Server: the partition function and
    /// scheme are database objects named after the table unless DbPartitioning.Scheme names a shared one.
    /// </summary>
    public enum DbPartitionOpKind
    {
        /// <summary>
        /// Partition an unpartitioned table (rebuild)
        /// </summary>
        Create,
        /// <summary>
        /// Change partitioning (rebuild)
        /// </summary>
        Repartition,
        Add,
        /// <summary>
        /// Split the overflow partition (MySql REORGANIZE PARTITION pmax INTO (p, pmax); PostgreSql: detach default, create, move rows, attach)
        /// </summary>
        SplitOverflow,
        /// <summary>
        /// SQL Server retention: SWITCH the partition out to an empty staging table (same indices / filegroup), then MERGE RANGE and drop the
        /// staging table. Other providers drop / detach directly (Drop).
        /// </summary>
        SwitchOut,
        /// <summary>
        /// Drop an expired partition (retention: only for tables with Keep, and DbParams.PartitionDrops on)
        /// </summary>
        Drop,
    }


    /// <summary>
    /// Keeps time / step partitioned tables healthy: adds future partitions, drops expired ones.
    /// Runs on a timer (PeriodicTask, default every hour, jittered) for all ensured tables, and on demand.
    /// Every run produces a report (logged, kept for the debug api).
    /// </summary>
    public sealed class DbPartitionMaintenance
    {
        /// <summary>
        /// Compute what would be done (no changes): the tables with a non empty plan
        /// </summary>
        public async ValueTask<IReadOnlyList<(DbTable Table, DbPartitionPlan Plan)>> PlanAsync(CancellationToken ct = default)
        {
            var res = new List<(DbTable, DbPartitionPlan)>();
            foreach (var t in Maintained())
            {
                var p = await PlanAsync(t, ct);
                if (!p.IsEmpty)
                    res.Add((t, p));
            }
            return res;
        }

        /// <summary>
        /// Compute what maintenance would do for ONE table (no changes): the operations of the next run (Add ahead, Drop expired when the table
        /// has Keep, reported only SplitOverflow / Create / Repartition), empty when the table is up to date or not maintained (not time / step
        /// partitioned, or an adopted scheme that differs from the code). Reads the catalog of that table only.
        /// </summary>
        /// <param name="table">The table (must be bound to this Database)</param>
        /// <param name="ct">Cancellation</param>
        public async ValueTask<DbPartitionPlan> PlanAsync(DbTable table, CancellationToken ct = default)
        {
            CheckTable(table);
            return await PlanCoreAsync(table, ct);
        }

        /// <summary>
        /// Apply the plan for all tables (or one): adds ahead, drops expired partitions of tables with Keep (unless DbParams.PartitionDrops is
        /// off: then the drops are only logged). Create / Repartition / SplitOverflow are only reported.
        /// </summary>
        public async ValueTask<DbSchemaReport> RunAsync(DbTable table = null, CancellationToken ct = default)
        {
            var start = Db.Time.GetTimestamp();
            var issues = new List<DbSchemaIssue>();
            if (table != null)
            {
                CheckTable(table);
                await RunTableAsync(table, issues, ct);
            }
            else
                foreach (var t in Maintained())
                {
                    try
                    {
                        await RunTableAsync(t, issues, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Partition maintenance of ", t.Ref.Quoted, " failed: ", ex.Message), ex, MessageLevels.Warning);
                        issues.Add(new DbSchemaIssue { Table = t.Ref, Kind = DbIssueKind.Partitioning, Severity = DbIssueSeverity.Error, Note = "Maintenance failed: " + ex.Message });
                    }
                }
            var report = new DbSchemaReport { Issues = issues, Elapsed = Db.Time.GetElapsedTime(start) };
            LastReport = report;
            return report;
        }

        /// <summary>
        /// Read the actual partitions of a table (with row counts / sizes) for the debug api
        /// </summary>
        public async ValueTask<DbPartitionState> GetAsync(DbTable table, CancellationToken ct = default)
        {
            CheckTable(table);
            var info = await Db.CatalogImpl.GetTableAsync(table.Name, table.Schema, true, ct);
            return info?.Partitioning;
        }

        // Retention is declarative: "keep" on ByTime / ByStep is the one switch (without it nothing is ever dropped). Maintenance adds
        // future ranges ONLY when the live partitioning scheme matches the declared one exactly and the new range is empty (MySql: pmax probed
        // empty; PostgreSql: no DEFAULT partition, or one probed empty through an index on the partition key), and only as metadata operations.
        // Create / Repartition / SplitOverflow are NEVER executed by maintenance (they rebuild or move rows): always report only. Adopted tables
        // whose scheme differs from the code (or that aren't partitioned at all) are skipped with an Info.
        // There are no explicit admin operations (drop before a date, truncate one partition): a chunked DeleteAsync
        // removes rows inside a partition.

        /// <summary>
        /// Interval between automatic runs (null = automatic runs disabled)
        /// </summary>
        public TimeSpan? Interval { get; set; } = TimeSpan.FromHours(1);

        /// <summary>
        /// The report of the last run (null = no run yet), for the debug api
        /// </summary>
        internal DbSchemaReport LastReport;

        readonly Database Db;
        PeriodicTask Timer;
        DateTime NextRun;
        int Running;

        internal DbPartitionMaintenance(Database db) => Db = db;

#if DEBUG
        /// <summary>
        /// Debug only: the interval and the next automatic run
        /// </summary>
        public override String ToString() => String.Concat("Partition maintenance of ", Db.LogPrefix, Interval == null ? "(automatic runs off)" : "every " + Interval.Value.ToString(), Timer == null ? "" : ", next run " + NextRun.ToString("u"));
#endif//DEBUG

        /// <summary>
        /// Start the automatic runs (a PeriodicTask checking every minute whether a run is due; the first run is one jittered Interval after
        /// the start, new tables are created with their ahead partitions). Stopped when life is cancelled (the Database is disposed).
        /// </summary>
        internal void Start(CancellationToken life)
        {
            if (Timer != null || life.IsCancellationRequested)
                return;
            NextRun = Due(Db.Now());
            var t = new PeriodicTask((Func<CancellationToken, Task<bool>>)TickAsync, 60_000, false, true, true);
            if (Interlocked.CompareExchange(ref Timer, t, null) != null)
            {
                t.Dispose();
                return;
            }
            life.Register(static o => ((PeriodicTask)o).Dispose(), t);
            t.Start(true);
        }

        DateTime Due(DateTime now)
        {
            var i = Interval ?? TimeSpan.FromHours(1);
            return now + i * (0.9 + 0.2 * Random.Shared.NextDouble());
        }

        async Task<bool> TickAsync(CancellationToken stop)
        {
            if (Interval == null)
                return true;
            var now = Db.Now();
            if (now < NextRun)
                return true;
            NextRun = Due(now);
            if (Interlocked.Exchange(ref Running, 1) != 0)
                return true;
            try
            {
                var r = await RunAsync(null, stop);
                if (r.Issues.Count > 0)
                    Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Partition maintenance: ", r.Issues.Count.ToString(), " operations / issues in ", r.Elapsed.TotalMilliseconds.ToString("0"), " ms"), MessageLevels.Info);
            }
            catch (Exception ex)
            {
                Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Partition maintenance failed: ", ex.Message), ex, MessageLevels.Warning);
            }
            finally
            {
                Volatile.Write(ref Running, 0);
            }
            return true;
        }

        void CheckTable(DbTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (!ReferenceEquals(table.Db, Db))
                throw new ArgumentException(String.Concat("The table ", table.Ref.Quoted, " is bound to another Database"), nameof(table));
        }

        /// <summary>
        /// The ensured, owned, time / step partitioned tables (one binding per physical table)
        /// </summary>
        List<DbTable> Maintained()
        {
            var l = new List<DbTable>();
            if (Db.TheParams.ReadOnly)
                return l;
            var seen = new HashSet<Object>(ReferenceEqualityComparer.Instance);
            foreach (var t in Db.BoundTables)
            {
                if (t.Role != DbTableRole.Table || t.Def.Partitioning is not DbRangePartitioning || (t as IDbViewSource)?.ViewSource != null)
                    continue;
                var st = t.State;
                if (st == null || !st.Adopted || !seen.Add(st))
                    continue;
                l.Add(t);
            }
            return l;
        }

        static String ColumnOf(DbTable t, DbRangePartitioning rp)
        {
            foreach (var c in t.Def.Columns)
                if (String.Equals(c.Member?.Name, rp.Member, StringComparison.Ordinal))
                    return c.Name;
            return rp.Member;
        }

        static String Unquote(String s) => s?.Replace("`", "").Replace("\"", "").Trim();

        /// <summary>
        /// The plan of one table
        /// </summary>
        async ValueTask<DbPartitionPlan> PlanCoreAsync(DbTable table, CancellationToken ct)
        {
            var empty = new DbPartitionPlan { Ops = Array.Empty<DbPartitionOp>() };
            if (table.Def.Partitioning is not DbRangePartitioning rp)
                return empty;
            var info = await Db.CatalogImpl.GetTableAsync(table.Name, table.Schema, false, ct);
            if (info == null)
                return empty;
            var ops = new List<DbPartitionOp>();
            var live = info.Partitioning;
            if (live == null)
            {
                ops.Add(new DbPartitionOp(DbPartitionOpKind.Create, null, null, null));
                return new DbPartitionPlan { Ops = ops };
            }
            // the live scheme must be the declared one: range on the column, bounds of the declared kind on interval boundaries, the same overflow
            var column = ColumnOf(table, rp);
            var time = rp.Interval != null;
            DbPartitionInfo overflow = null;
            Object last = null;
            var ranges = new List<DbPartitionInfo>();
            var same = live.Kind == DbPartitionKind.Range && String.Equals(Unquote(live.Expression), column, StringComparison.OrdinalIgnoreCase);
            foreach (var p in live.Partitions)
            {
                if (p.IsOverflow)
                {
                    overflow = p;
                    continue;
                }
                if (time ? p.UpperBound is not DateTime : p.UpperBound is not long)
                    same = false;
                else
                {
                    ranges.Add(p);
                    last = p.UpperBound;
                }
            }
            if (same && (overflow != null) != rp.Overflow)
                same = false;
            if (same && last != null)
            {
                if (time)
                {
                    var d = (DateTime)last;
                    same = rp.Start(d) == d;
                }
                else
                    same = ((long)last % rp.Step) == 0;
            }
            if (!same || last == null)
            {
                ops.Add(new DbPartitionOp(DbPartitionOpKind.Repartition, null, null, null));
                return new DbPartitionPlan { Ops = ops };
            }
            // the interval that is "now": the clock for time ranges, the largest value for step ranges
            Object current;
            if (time)
                current = rp.Start(Db.Now());
            else
            {
                var max = await MaxAsync(table, column, ct);
                current = max == null ? 0L : FloorStep(max.Value, rp.Step);
            }
            // add ahead: the current interval and Ahead more must exist
            var target = current;
            for (var i = 0; i <= rp.Ahead; ++i)
                target = NextOf(rp, target);
            var locations = table.Def.PartitionLocations;
            var count = ranges.Count;
            var adds = new List<DbPartitionOp>();
            for (var lower = last; Less(lower, target) && count + adds.Count < 8191; lower = NextOf(rp, lower))
            {
                var upper = NextOf(rp, lower);
                var loc = locations == null || locations.Count == 0 ? null : locations[(count + adds.Count) % locations.Count];
                adds.Add(new DbPartitionOp(DbPartitionOpKind.Add, time ? rp.Name((DateTime)lower) : DbRangePartitioning.StepName((long)lower), upper, loc));
            }
            if (adds.Count > 0)
            {
                // rows in the overflow partition inside the new ranges would be moved (a rebuild): report a split instead
                if (overflow != null && await AnyInAsync(table, overflow.Name, column, last, target, ct))
                    ops.Add(new DbPartitionOp(DbPartitionOpKind.SplitOverflow, overflow.Name, target, null));
                else
                    ops.AddRange(adds);
            }
            // drop expired: ranges entirely older than Keep intervals (never the overflow, never the last range)
            if (rp.Keep > 0)
            {
                var cutoff = current;
                for (var i = 0; i < rp.Keep; ++i)
                    cutoff = rp.Lower(cutoff);
                var left = ranges.Count + adds.Count;
                foreach (var p in ranges)
                {
                    if (left <= 1 && overflow == null)
                        break;
                    if (!Less(cutoff, p.UpperBound))
                    {
                        ops.Add(new DbPartitionOp(DbPartitionOpKind.Drop, p.Name, p.UpperBound, null));
                        --left;
                    }
                }
            }
            return new DbPartitionPlan { Ops = ops };
        }

        static long FloorStep(long v, long step)
        {
            var r = v % step;
            return r < 0 ? v - r - step : v - r;
        }

        static Object NextOf(DbRangePartitioning rp, Object v) => v is DateTime d ? rp.Next(d) : (Object)((long)v + rp.Step);

        static bool Less(Object a, Object b) => a is DateTime x ? x < (DateTime)b : (long)a < (long)b;

        delegate void WriteProbe(ref DbSqlWriter w, DbDialect d);

        /// <summary>
        /// Build a catalog free probe statement (raw shape, cached)
        /// </summary>
        DbSql Probe(DbTable table, DbParamValues values, int count, WriteProbe write)
        {
            var d = Db.Dialect;
            var w = new DbSqlWriter(d, 128);
            try
            {
                write(ref w, d);
                return new DbSql(DbRawSql.Statement(Db, d, w.Span, count, values, table.Ref, DbStatementKind.Select), values) { LogValues = Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(values);
                throw;
            }
            finally
            {
                w.Dispose();
            }
        }

        async ValueTask<long?> MaxAsync(DbTable table, String column, CancellationToken ct)
        {
            using var sql = Probe(table, DbParamValues.Rent(), 0, (ref DbSqlWriter w, DbDialect d) =>
            {
                w.Append("SELECT MAX(");
                d.QuoteIdentifier(ref w, column.AsSpan());
                w.Append(") FROM ");
                w.Table(table.Ref);
            });
            await using var s = await Db.OpenAsync(ct);
            await using var r = await s.ReaderAsync(sql, ct);
            if (!await r.ReadAsync(ct) || r.Inner.IsDBNull(0))
                return null;
            return Convert.ToInt64(r.Inner.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// True if the overflow partition has a row in [from, to) (an exact LIMIT 1 probe through the partition key)
        /// </summary>
        async ValueTask<bool> AnyInAsync(DbTable table, String overflow, String column, Object from, Object to, CancellationToken ct)
        {
            var names = new[] { overflow };
            var values = DbParamValues.Rent();
            if (from is DateTime f)
            {
                values.Set(0, f);
                values.Set(1, (DateTime)to);
            }
            else
            {
                values.Set(0, (long)from);
                values.Set(1, (long)to);
            }
            // portable (no LIMIT / TOP): SELECT CASE WHEN EXISTS (...) THEN 1 ELSE 0 END, one row with 1 when a row is in the range
            using var sql = Probe(table, values, 2, (ref DbSqlWriter w, DbDialect d) =>
            {
                w.Append("SELECT CASE WHEN EXISTS (SELECT 1 FROM ");
                d.PartitionSelection(ref w, table.Ref, table.Def, names);
                w.Append(" WHERE ");
                d.QuoteIdentifier(ref w, column.AsSpan());
                w.Append(" >= ");
                w.Append(DbSqlHandler.Marker);
                w.Append(" AND ");
                d.QuoteIdentifier(ref w, column.AsSpan());
                w.Append(" < ");
                w.Append(DbSqlHandler.Marker);
                w.Append(") THEN 1 ELSE 0 END");
            });
            await using var s = await Db.OpenAsync(ct);
            await using var r = await s.ReaderAsync(sql, ct);
            return await r.ReadAsync(ct) && !r.Inner.IsDBNull(0) && Convert.ToInt64(r.Inner.GetValue(0), System.Globalization.CultureInfo.InvariantCulture) == 1;
        }

        async ValueTask RunTableAsync(DbTable table, List<DbSchemaIssue> issues, CancellationToken ct)
        {
            var plan = await PlanCoreAsync(table, ct);
            if (plan.IsEmpty)
                return;
            var drops = Db.TheParams.PartitionDrops;
            var exec = new List<DbPartitionOp>();
            foreach (var op in plan.Ops)
                switch (op.Kind)
                {
                    case DbPartitionOpKind.Add:
                        exec.Add(op);
                        break;
                    case DbPartitionOpKind.Drop:
                        if (drops)
                            exec.Add(op);
                        else
                        {
                            Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Partition ", op.Name, " of ", table.Ref.Quoted, " is expired but not dropped (DbParams.PartitionDrops is off)"), MessageLevels.Info);
                            issues.Add(new DbSchemaIssue { Table = table.Ref, Kind = DbIssueKind.Partitioning, Severity = DbIssueSeverity.Info, Object = op.Name, Note = "Expired, not dropped (PartitionDrops is off)" });
                        }
                        break;
                    default:
                        {
                            var note = op.Kind switch
                            {
                                DbPartitionOpKind.Create => "The table is not partitioned: partitioning it is a rebuild (policy Partition = WhenEmpty, or a script)",
                                DbPartitionOpKind.Repartition => "The live partitioning differs from the code: not maintained",
                                _ => "Rows in the overflow partition fall into the next ranges: splitting it moves rows (not done by maintenance)",
                            };
                            Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Partition maintenance of ", table.Ref.Quoted, ": ", note), MessageLevels.Warning);
                            issues.Add(new DbSchemaIssue { Table = table.Ref, Kind = DbIssueKind.Partitioning, Severity = DbIssueSeverity.Warning, Object = op.Name, Note = note });
                        }
                        break;
                }
            if (exec.Count == 0)
                return;
            // the dialect renders adds and drops as separate statements, each runs with its own lock wait and retries
            var d = Db.Dialect;
            var w = new DbSqlWriter(d, 512);
            String[] statements;
            try
            {
                d.Partition(ref w, table.Def, new DbPartitionPlan { Ops = exec });
                statements = w.ToStatements();
            }
            finally
            {
                w.Dispose();
            }
            foreach (var text in statements)
            {
                await DbDdlRunner.ExecuteAsync(Db, table, text, ct);
                foreach (var op in exec)
                    if (text.Contains(op.Name, StringComparison.Ordinal))
                        issues.Add(new DbSchemaIssue
                        {
                            Table = table.Ref,
                            Kind = op.Kind == DbPartitionOpKind.Drop ? DbIssueKind.Partitioning : DbIssueKind.PartitionsMissing,
                            Severity = DbIssueSeverity.Info,
                            Object = op.Name,
                            FixSql = text,
                            Applied = true,
                            Note = op.Kind == DbPartitionOpKind.Drop ? "Expired partition dropped" : "Partition added ahead",
                        });
            }
        }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// "Not partitioned" (overrides a type attribute)
    /// </summary>
    internal sealed class DbNoPartitioning : DbPartitioning
    {
        public static readonly DbNoPartitioning Instance = new DbNoPartitioning();
        public override DbPartitionKind Kind => DbPartitionKind.Range;
        public override IReadOnlyList<String> Members => Array.Empty<String>();
        internal override String Key => "none";
#if DEBUG
        /// <summary>
        /// Debug only: none
        /// </summary>
        public override String ToString() => "Not partitioned";
#endif//DEBUG
    }

    /// <summary>
    /// A fixed number of hash partitions (ByKey): MySql KEY, PostgreSql HASH. Never maintained.
    /// </summary>
    internal sealed class DbKeyPartitioning : DbPartitioning
    {
        public DbKeyPartitioning(IReadOnlyList<String> members, int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (members != null)
                foreach (var m in members)
                    ArgumentException.ThrowIfNullOrEmpty(m, nameof(members));
            TheMembers = members == null || members.Count == 0 ? Array.Empty<String>() : System.Linq.Enumerable.ToArray(members);
            Count = count;
        }

        readonly String[] TheMembers;

        /// <summary>
        /// The number of partitions (0 = the number of partition locations, resolved when the definition is built)
        /// </summary>
        public readonly int Count;

        /// <summary>
        /// MySql renders KEY, PostgreSql HASH (both hash the column values)
        /// </summary>
        public override DbPartitionKind Kind => DbPartitionKind.Key;

        /// <summary>
        /// The member names (empty = the primary key, a built definition always has the resolved members)
        /// </summary>
        public override IReadOnlyList<String> Members => TheMembers;

        internal override String Key => String.Concat("key|", String.Join(",", TheMembers), "|", Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "|", Scheme);

#if DEBUG
        /// <summary>
        /// Debug only: members and count
        /// </summary>
        public override String ToString() => String.Concat("Key on ", TheMembers.Length == 0 ? "the primary key" : String.Join(", ", TheMembers), ", ", Count == 0 ? "one per location" : Count.ToString() + " partitions");
#endif//DEBUG
    }

    /// <summary>
    /// Range partitioning on a time or integer member with automatic ranges (ByTime / ByStep)
    /// </summary>
    internal sealed class DbRangePartitioning : DbPartitioning
    {
        public DbRangePartitioning(String member, DbTimeInterval? interval, long step, int ahead, int keep, bool overflow)
        {
            ArgumentException.ThrowIfNullOrEmpty(member);
            ArgumentOutOfRangeException.ThrowIfNegative(ahead);
            ArgumentOutOfRangeException.ThrowIfNegative(keep);
            if (interval == null)
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
            Member = member;
            Interval = interval;
            Step = step;
            Ahead = ahead;
            Keep = keep;
            Overflow = overflow;
            TheMembers = [member];
        }

        readonly String[] TheMembers;
        public readonly String Member;
        /// <summary>
        /// The time interval (null = integer step partitioning)
        /// </summary>
        public readonly DbTimeInterval? Interval;
        public readonly long Step;
        public readonly int Ahead;
        public readonly int Keep;
        public readonly bool Overflow;

        public override DbPartitionKind Kind => DbPartitionKind.Range;
        public override IReadOnlyList<String> Members => TheMembers;

        internal override String Key => String.Concat(Member, "|", Interval?.ToString() ?? Step.ToString(System.Globalization.CultureInfo.InvariantCulture), "|", Ahead.ToString(), "|", Keep.ToString(), "|", Overflow ? "o" : "", "|", Scheme);

        /// <summary>
        /// The UTC start of the interval that contains t
        /// </summary>
        public DateTime Start(DateTime t)
        {
            t = t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t;
            switch (Interval)
            {
                case DbTimeInterval.Hour:
                    return new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Utc);
                case DbTimeInterval.Day:
                    return new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Utc);
                case DbTimeInterval.Week:
                    {
                        var d = new DateTime(t.Year, t.Month, t.Day, 0, 0, 0, DateTimeKind.Utc);
                        var dow = ((int)d.DayOfWeek + 6) % 7;
                        return d.AddDays(-dow);
                    }
                case DbTimeInterval.Month:
                    return new DateTime(t.Year, t.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                case DbTimeInterval.Quarter:
                    return new DateTime(t.Year, ((t.Month - 1) / 3) * 3 + 1, 1, 0, 0, 0, DateTimeKind.Utc);
                default:
                    return new DateTime(t.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            }
        }

        /// <summary>
        /// The start of the next interval
        /// </summary>
        public DateTime Next(DateTime start) => Interval switch
        {
            DbTimeInterval.Hour => start.AddHours(1),
            DbTimeInterval.Day => start.AddDays(1),
            DbTimeInterval.Week => start.AddDays(7),
            DbTimeInterval.Month => start.AddMonths(1),
            DbTimeInterval.Quarter => start.AddMonths(3),
            _ => start.AddYears(1),
        };

        /// <summary>
        /// The fixed partition name of the interval starting at start (04_Partitioning.md)
        /// </summary>
        public String Name(DateTime start) => Interval switch
        {
            DbTimeInterval.Hour => "p" + start.ToString("yyyyMMddHH", System.Globalization.CultureInfo.InvariantCulture),
            DbTimeInterval.Day or DbTimeInterval.Week => "p" + start.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
            DbTimeInterval.Month or DbTimeInterval.Quarter => "p" + start.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture),
            _ => "p" + start.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture),
        };

        /// <summary>
        /// The name of the step partition starting at value
        /// </summary>
        public static String StepName(long start) => start < 0 ? "pm" + (-start).ToString(System.Globalization.CultureInfo.InvariantCulture) : "p" + start.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// The ranges a new table is created with: the current interval and Ahead more (step: from 0), without the overflow partition.
        /// Upper bounds are DateTime (UTC) or long.
        /// </summary>
        public IReadOnlyList<DbPartitionOp> Initial(DateTime utcNow)
        {
            var res = new List<DbPartitionOp>(Ahead + 1);
            if (Interval == null)
            {
                for (var i = 0; i <= Ahead; ++i)
                {
                    var start = i * Step;
                    res.Add(new DbPartitionOp(DbPartitionOpKind.Create, StepName(start), start + Step, null));
                }
                return res;
            }
            var s = Start(utcNow);
            for (var i = 0; i <= Ahead; ++i)
            {
                var n = Next(s);
                res.Add(new DbPartitionOp(DbPartitionOpKind.Create, Name(s), n, null));
                s = n;
            }
            return res;
        }

        /// <summary>
        /// The lower bound of a range (the previous upper bound)
        /// </summary>
        public Object Lower(Object upper) => upper switch
        {
            long l => l - Step,
            DateTime d => Interval switch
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

#if DEBUG
        /// <summary>
        /// Debug only: member, interval / step, ahead, keep, overflow
        /// </summary>
        public override String ToString() => String.Concat("Range on ", Member, " by ", Interval?.ToString() ?? ("step " + Step.ToString()), ", ahead ", Ahead.ToString(), ", keep ", Keep.ToString(), Overflow ? ", overflow" : ", no overflow");
#endif//DEBUG
    }
}
