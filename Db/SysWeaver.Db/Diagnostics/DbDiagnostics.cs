using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace SysWeaver.Db
{
    /// <summary>
    /// Everything debugging related for a Db, see _docs/05_Diagnostics.md.
    ///
    /// What you get without writing any code:
    /// - Every exception of the library derives from <see cref="DbException"/> (Kind, see DbExceptions.cs); every exception from a statement is
    ///   a <see cref="DbStatementException"/> with: the SQL (values shown as ? unless DbParams.LogValues), the statement id, the caller (file:line),
    ///   the table, the elapsed time, the provider error code and a classified <see cref="DbErrorKind"/>.
    ///   Cancellation is never wrapped: an OperationCanceledException stays one.
    /// - Slow statements (DbParams.SlowStatementMs) logged as warnings with the inlined SQL and the caller.
    /// - Optional logging of all statements (DbParams.LogStatements) through IMessageHost.
    /// - A ring buffer of the last N statements (DbParams.RecentStatements) for the debug api: time, caller, elapsed, rows, error, inlined SQL.
    /// - Per statement stats (count, rows, total / avg / max time, errors) keyed by statement id, exposed via IHaveStats / the debug api,
    ///   sortable to find the most expensive statements.
    /// - Statement tags (DbParams.TagStatements): Id (default) = "/* Select:s.Users:3F2A9C01 */", part of the cached text, free, and stable so
    ///   performance_schema / pg_stat_statements group by it; DbStatementStats.Callers maps an id to the call sites.
    ///   Caller = "/* Select:s.Users:3F2A9C01 UserService.cs:120 */" for debugging sessions: the text is cached per (statement, call site), a finite set,
    ///   but each call site becomes its own prepared statement on the server.
    /// - Values in debug text (logs, exceptions, Recent, Capture, ToDebugString) are shown as ? unless DbParams.LogValues (default false:
    ///   production logs never carry data; tests and development turn it on).
    /// - Sensitive values are masked EVERYWHERE debug text is produced, also with LogValues on: members with [DbSensitive], and columns named
    ///   EXACTLY in DbParams.SensitiveColumns (no name patterns) show as '***'.
    /// - Active statements (db.Diagnostics.Active): what runs right now, since when, from where, on which session: a hung query is visible.
    /// - Every query object renders its SQL in the debugger (DebuggerDisplay) and via ToSelectSql() / ToUpdateSql() ... without executing.
    /// - The connectors' ActivitySource / Meter (MySqlConnector, Npgsql) still work for OpenTelemetry.
    /// </summary>
    /// <remarks>
    /// Lifetime: one per Database (db.Diagnostics). Thread safe: statements of every session record into it concurrently.
    /// </remarks>
    public sealed class DbDiagnostics
    {
        internal DbDiagnostics(Database db)
        {
            Db = db;
            var n = Math.Max(0, db.Params?.RecentStatements ?? 0);
            Slots = new RecentSlot[n];
            for (var i = 0; i < n; ++i)
                Slots[i] = new RecentSlot();
        }

        readonly Database Db;

        #region Recent

        /// <summary>
        /// One entry of the recent statements ring: raw fields (statement reference, typed copy of the values, caller reference + line,
        /// timings), the record and snapshot are only made when read
        /// </summary>
        sealed class RecentSlot
        {
            public long Seq;
            public DbEventKind Kind;
            public DbStatement Statement;
            public DbParamValues Values;
            public String File;
            public int Line;
            public DateTime Time;
            /// <summary>
            /// Not 0: the Stopwatch timestamp of the end (the system clock: Time is made from it when read, one clock read less per statement)
            /// </summary>
            public long Stamp;
            public double ElapsedMs;
            public long Rows;
            public String Error;
            public long SessionId;
            public DbTxMode? Mode;
            public int Attempt;
        }

        readonly RecentSlot[] Slots;
        long NextSeq;

        // end: the timestamp of the end when the clock is the system's (TimeProvider.System: the time is made from it when the ring is read),
        // else 0 (the time is read now)
        void AddRecent(DbEventKind kind, DbSession s, DbStatement st, DbParamValues v, String file, int line, double ms, long rows, String error, long end = 0)
        {
            var slots = Slots;
            if (slots.Length == 0)
                return;
            var seq = Interlocked.Increment(ref NextSeq);
            var slot = slots[(int)((seq - 1) % slots.Length)];
            var logValues = Db.LogValues;
            lock (slot)
            {
                if (slot.Seq > seq)
                    return;
                slot.Seq = seq;
                slot.Kind = kind;
                slot.Statement = st;
                if (logValues && v != null && st != null && st.Params.Count > 0)
                {
                    var c = slot.Values ??= new DbParamValues();
                    c.Reset();
                    v.CopyTo(c, 0);
                }
                else
                    slot.Values?.Reset();
                slot.File = file;
                slot.Line = line;
                slot.Stamp = end;
                slot.Time = end != 0 ? default : Db.Now();
                slot.ElapsedMs = ms;
                slot.Rows = rows;
                slot.Error = error;
                slot.SessionId = s?.SessionId ?? 0;
                slot.Mode = s?.TxModeOrNull;
                slot.Attempt = s?.Attempt ?? 1;
            }
        }

        /// <summary>
        /// Most recent statements, newest first.
        /// Recording is allocation free: a slot per statement in a ring (statement reference, a TYPED copy of the parameter values into pooled
        /// slots when DbParams.LogValues, the caller file string reference + line, timings). Snapshots, masking and the debug text are made only
        /// when read. Transaction life cycle events (Begin, Commit, Rollback, Savepoint, Retry) are recorded too (Kind).
        /// </summary>
        public IReadOnlyList<DbStatementRecord> Recent
        {
            get
            {
                var slots = Slots;
                var l = new List<(long Seq, DbStatementRecord R)>(slots.Length);
                var logValues = Db.LogValues;
                var nowTs = Stopwatch.GetTimestamp();
                var now = DateTime.UtcNow;
                foreach (var slot in slots)
                    lock (slot)
                    {
                        if (slot.Seq == 0)
                            continue;
                        l.Add((slot.Seq, new DbStatementRecord
                        {
                            Time = slot.Stamp != 0 ? now - Stopwatch.GetElapsedTime(slot.Stamp, nowTs) : slot.Time,
                            StatementId = slot.Statement?.Id,
                            Caller = DbCallers.Text(slot.File, slot.Line),
                            ElapsedMs = slot.ElapsedMs,
                            Rows = slot.Rows,
                            Error = slot.Error,
                            Kind = slot.Kind,
                            SessionId = slot.SessionId,
                            Sql = slot.Statement == null ? null : DbSnapshots.Create(slot.Statement, slot.Values, logValues && slot.Values != null),
                            Mode = slot.Mode,
                            Attempt = slot.Attempt,
                        }));
                    }
                l.Sort((a, b) => b.Seq.CompareTo(a.Seq));
                var r = new DbStatementRecord[l.Count];
                for (var i = 0; i < r.Length; ++i)
                    r[i] = l[i].R;
                return r;
            }
        }

        /// <summary>
        /// Statements executing right now (with elapsed time so far, caller, session id, attempt number)
        /// </summary>
        public IReadOnlyList<DbStatementRecord> Active
        {
            get
            {
                var l = new List<DbStatementRecord>();
                var now = Db.Time.GetTimestamp();
                foreach (var s in Db.OpenSessions)
                {
                    var st = s.CurrentStatement;
                    if (st == null)
                        continue;
                    l.Add(new DbStatementRecord
                    {
                        Time = Db.Now(),
                        StatementId = st.Id,
                        Caller = DbCallers.Text(s.CurrentFile, s.CurrentLine),
                        ElapsedMs = Db.Time.GetElapsedTime(s.CurrentStart, now).TotalMilliseconds,
                        Kind = DbEventKind.Statement,
                        SessionId = s.SessionId,
                        Sql = DbSnapshots.Create(st, null, false),
                        Mode = s.TxModeOrNull,
                        Attempt = s.Attempt,
                    });
                }
                return l;
            }
        }

        #endregion//Recent

        #region Stats

        readonly ConcurrentDictionary<String, DbStatementStats> StatsById = new(StringComparer.Ordinal);

        /// <summary>
        /// Stats per statement id
        /// </summary>
        public IReadOnlyCollection<DbStatementStats> Statements
        {
            get
            {
                var l = new List<DbStatementStats>(StatsById.Count);
                foreach (var kv in StatsById)
                    l.Add(kv.Value);
                l.Sort((a, b) => b.TotalMs.CompareTo(a.TotalMs));
                return l;
            }
        }

        /// <summary>
        /// Reset the counters of every statement (the statements stay listed)
        /// </summary>
        public void ResetStats()
        {
            foreach (var kv in StatsById)
                kv.Value.Reset();
        }

        /// <summary>
        /// The most statement ids with stats: raw SQL with values embedded in the text has a new id per value (the stats would grow for the
        /// Database's lifetime). Beyond this, a new statement keeps its own counters but isn't listed.
        /// </summary>
        internal const int MaxStats = 16384;

        int StatsFull;

        DbStatementStats StatsOf(DbStatement st)
        {
            if (st.StatsRegistered)
                return st.Stats;
            if (StatsById.Count >= MaxStats && !StatsById.ContainsKey(st.Id))
            {
                st.StatsRegistered = true;
                if (Interlocked.Exchange(ref StatsFull, 1) == 0)
                    Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, MaxStats.ToString(), " distinct statements: new ones are not added to the statement stats (values embedded in raw SQL text?)"), MessageLevels.Info);
                return st.Stats;
            }
            var s = StatsById.GetOrAdd(st.Id, st.Stats);
            st.Stats = s;
            st.StatsRegistered = true;
            return s;
        }

        #endregion//Stats

        #region Observers and capture

        IDbObserver[] Observers = Array.Empty<IDbObserver>();

        /// <summary>
        /// Add an observer (custom logging / tracing / test assertions). Observers are called synchronously on the executing thread, keep them cheap.
        /// Dispose the result to remove it.
        /// </summary>
        public IDisposable Observe(IDbObserver observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            for (; ; )
            {
                var o = Observers;
                var n = new IDbObserver[o.Length + 1];
                o.CopyTo(n, 0);
                n[^1] = observer;
                if (Interlocked.CompareExchange(ref Observers, n, o) == o)
                    break;
            }
            return new Unsubscribe(this, observer);
        }

        sealed class Unsubscribe : IDisposable
        {
            DbDiagnostics D;
            readonly IDbObserver O;

            public Unsubscribe(DbDiagnostics d, IDbObserver o)
            {
                D = d;
                O = o;
            }

            public void Dispose()
            {
                var d = Interlocked.Exchange(ref D, null);
                if (d == null)
                    return;
                for (; ; )
                {
                    var o = d.Observers;
                    var i = Array.IndexOf(o, O);
                    if (i < 0)
                        return;
                    var n = new IDbObserver[o.Length - 1];
                    Array.Copy(o, 0, n, 0, i);
                    Array.Copy(o, i + 1, n, i, o.Length - i - 1);
                    if (Interlocked.CompareExchange(ref d.Observers, n, o) == o)
                        return;
                }
            }
        }

        internal readonly AsyncLocal<DbCapture> CurrentCapture = new();

        /// <summary>
        /// Captures created and not disposed yet: 0 = no flow can have one, the statement path skips the AsyncLocal read
        /// </summary>
        internal int Captures;

        /// <summary>
        /// Capture all statements executed by the current async flow until disposed (AsyncLocal), great for tests and for "what did this request do":
        /// <code>
        /// using (var cap = db.Diagnostics.Capture())
        /// {
        ///     await DoStuff();
        ///     msg.AddMessage(cap.ToText());     // all statements with timing and callers (values inlined when DbParams.LogValues)
        /// }
        /// </code>
        /// </summary>
        public DbCapture Capture()
        {
            Interlocked.Increment(ref Captures);
            var c = new DbCapture(this, CurrentCapture.Value);
            CurrentCapture.Value = c;
            return c;
        }

        #endregion//Observers and capture

        #region Raw SQL call sites

        sealed class RawSite
        {
            public String File;
            public int Line;
            public String Text;
            public String[] Providers;
            public long Count;
        }

        readonly ConcurrentDictionary<(String File, int Line), RawSite> RawSites = new();

        /// <summary>
        /// Every raw SQL call site that executed in this process (file:line, the text, whether it has per provider variants), ordered by file and
        /// line: the inventory to review before switching providers (07_Portability.md)
        /// </summary>
        public IReadOnlyList<DbRawSqlSite> RawSqlCallSites
        {
            get
            {
                var l = new List<DbRawSqlSite>(RawSites.Count);
                foreach (var kv in RawSites)
                {
                    var s = kv.Value;
                    l.Add(new DbRawSqlSite { File = s.File, Line = s.Line, Text = s.Text, Providers = s.Providers ?? Array.Empty<String>(), Count = Interlocked.Read(ref s.Count) });
                }
                l.Sort((a, b) =>
                {
                    var r = String.CompareOrdinal(a.File, b.File);
                    return r != 0 ? r : a.Line.CompareTo(b.Line);
                });
                return l;
            }
        }

        /// <summary>
        /// Count a raw SQL execution of a call site; returns true the first time the site is seen (DbRawSqlPolicy.Warn logs once per site)
        /// </summary>
        internal bool RawSql(String file, int line, DbStatement st, IReadOnlyList<String> providers)
        {
            var key = (file ?? "", line);
            if (RawSites.TryGetValue(key, out var site))
            {
                Interlocked.Increment(ref site.Count);
                return false;
            }
            String[] p = null;
            if (providers != null && providers.Count > 0)
            {
                p = new String[providers.Count];
                for (var i = 0; i < p.Length; ++i)
                    p[i] = providers[i];
            }
            var n = new RawSite { File = file ?? "", Line = line, Text = st.Text, Providers = p };
            var added = RawSites.GetOrAdd(key, n);
            Interlocked.Increment(ref added.Count);
            return ReferenceEquals(added, n);
        }

        #endregion//Raw SQL call sites

        #region Recording (called by the execution pipeline)

        /// <summary>
        /// The builder of statement log lines (per thread, kept while at most MaxLogText chars)
        /// </summary>
        [ThreadStatic]
        static StringBuilder LogText;

        const int MaxLogText = 8192;

        /// <summary>
        /// A statement finished (or failed): stats, recent ring, capture, observers, logging
        /// </summary>
        internal void Statement(DbSession s, DbStatement st, DbParamValues v, String file, int line, long startTimestamp, long rows, DbStatementException error)
        {
            var time = Db.Time;
            var end = time.GetTimestamp();
            var elapsed = time.GetElapsedTime(startTimestamp, end);
            var ms = elapsed.TotalMilliseconds;
            StatsOf(st).Add(elapsed.Ticks, rows, error != null, file, line);
            // the system clock: the ring keeps the end timestamp, its time is made when read (one UtcNow less per statement)
            AddRecent(DbEventKind.Statement, s, st, v, file, line, ms, rows, error?.Message, ReferenceEquals(time, TimeProvider.System) && end != 0 ? end : 0);
            var cap = Volatile.Read(ref Captures) == 0 ? null : CurrentCapture.Value;
            if (cap != null)
                cap.Add(this, MakeRecord(DbEventKind.Statement, s, st, v, file, line, ms, rows, error?.Message, s?.TxModeOrNull));
            var obs = Observers;
            if (obs.Length > 0)
            {
                var sql = DbSql.RentEvent(st, v, Db.LogValues);
                var e = new DbStatementEvent(DbEventKind.Statement, s?.SessionId ?? 0, s?.Attempt ?? 1, TimeSpan.Zero, sql, file, line, elapsed, rows, s?.Transaction != null);
                foreach (var o in obs)
                {
                    try
                    {
                        if (error == null)
                            o.OnExecuted(e);
                        else
                            o.OnFailed(e, error);
                    }
                    catch (Exception ex)
                    {
                        Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Statement observer ", o.GetType().Name, " failed"), ex, MessageLevels.Warning);
                    }
                }
                DbSql.ReturnEvent(sql);
            }
            var msg = Db.Msg;
            if (msg == null)
                return;
            var p = Db.Params;
            var slow = p.SlowStatementMs > 0 && ms >= p.SlowStatementMs;
            var level = p.LogStatements;
            if (!slow && level == null && error == null)
                return;
            // one reused builder per thread, one string per logged statement (no parts, no intermediate SQL text)
            var sb = LogText ?? new StringBuilder(256);
            LogText = null;
            String text;
            try
            {
                var inv = CultureInfo.InvariantCulture;
                sb.Append(Db.LogPrefix).Append(slow ? "Slow statement " : "Statement ").Append(st.Id).Append(" at ").Append(DbCallers.Text(file, line)).Append(": ");
                sb.Append(inv, $"{ms:0.0}").Append(" ms, ").Append(inv, $"{rows}").Append(" rows");
                if (error != null)
                    sb.Append(", failed: ").Append(error.Kind.ToString());
                sb.Append("\r\n");
                DbDebugText.AppendInline(sb, st, v, Db.LogValues, false);
                text = sb.ToString();
            }
            finally
            {
                sb.Clear();
                if (sb.Capacity <= MaxLogText)
                    LogText = sb;
            }
            if (slow)
                msg.AddMessage(text, MessageLevels.Warning);
            else if (level != null)
                msg.AddMessage(text, level.Value);
        }

        /// <summary>
        /// A transaction life cycle event (Begin, Commit, Rollback, Savepoint, Retry) or DDL
        /// </summary>
        internal void Event(DbEventKind kind, DbSession s, DbStatement st, String file, int line, DbTxMode? mode)
        {
            AddRecent(kind, s, st, null, file, line, 0, 0, null);
            var obs = Observers;
            if (obs.Length == 0)
                return;
            var sql = st == null ? null : DbSql.RentEvent(st, null, false);
            var e = new DbStatementEvent(kind, s?.SessionId ?? 0, s?.Attempt ?? 1, TimeSpan.Zero, sql, file, line, TimeSpan.Zero, 0, mode != null);
            foreach (var o in obs)
            {
                try
                {
                    o.OnExecuted(e);
                }
                catch (Exception ex)
                {
                    Db.Msg?.AddMessage(String.Concat(Db.LogPrefix, "Statement observer ", o.GetType().Name, " failed"), ex, MessageLevels.Warning);
                }
            }
            DbSql.ReturnEvent(sql);
        }

        DbStatementRecord MakeRecord(DbEventKind kind, DbSession s, DbStatement st, DbParamValues v, String file, int line, double ms, long rows, String error, DbTxMode? mode) => new DbStatementRecord
        {
            Time = Db.Now(),
            StatementId = st?.Id,
            Caller = DbCallers.Text(file, line),
            ElapsedMs = ms,
            Rows = rows,
            Error = error,
            Kind = kind,
            SessionId = s?.SessionId ?? 0,
            Sql = st == null ? null : DbSnapshots.Create(st, v, Db.LogValues),
            Mode = mode,
            Attempt = s?.Attempt ?? 1,
        };

        /// <summary>
        /// The exception of a failed statement: classified kind, the statement (values masked per LogValues / sensitive), caller, table,
        /// provider code; the provider's message is included only with LogValues (server messages can quote values)
        /// </summary>
        internal DbStatementException Failure(Exception inner, DbErrorKind kind, DbStatement st, DbParamValues v, String file, int line)
        {
            var caller = DbCallers.Text(file, line);
            var snap = DbSnapshots.Create(st, v, Db.LogValues);
            String code = null;
            if (inner is System.Data.Common.DbException de)
                code = de.SqlState ?? (de.ErrorCode != 0 ? de.ErrorCode.ToString(CultureInfo.InvariantCulture) : null);
            var sb = new StringBuilder(256);
            sb.Append(KindText(kind));
            if (st.Table != null)
                sb.Append(" on ").Append(st.Table.Quoted);
            if (code != null)
                sb.Append(" (").Append(Db.Provider.Name).Append(' ').Append(code).Append(')');
            if (caller != null)
                sb.Append(" at ").Append(caller);
            if (Db.LogValues && inner != null)
                sb.Append(": ").Append(inner.Message);
            sb.Append("\r\n").Append(snap.ToDebugString());
            return new DbStatementException(sb.ToString(), inner, kind, st.Id, caller, st.Table, code) { Sql = snap };
        }

        static String KindText(DbErrorKind kind) => kind switch
        {
            DbErrorKind.DuplicateKey => "Duplicate key",
            DbErrorKind.Deadlock => "Deadlock",
            DbErrorKind.LockTimeout => "Lock wait timeout",
            DbErrorKind.Serialization => "Serialization failure",
            DbErrorKind.CommandTimeout => "Command timeout",
            DbErrorKind.ConnectionFailed => "Connection failed",
            DbErrorKind.ConnectionLost => "Connection lost",
            DbErrorKind.TableMissing => "Table missing",
            DbErrorKind.ColumnMissing => "Column missing",
            DbErrorKind.Syntax => "Syntax error",
            DbErrorKind.DataTooLong => "Data too long",
            DbErrorKind.NullViolation => "NULL into a NOT NULL column",
            DbErrorKind.ForeignKey => "Foreign key violation",
            DbErrorKind.Permission => "Permission denied",
            DbErrorKind.ReadOnly => "Read only",
            DbErrorKind.PartitionMissing => "Partition missing",
            _ => "Statement failed",
        };

        #endregion//Recording

#if DEBUG
        /// <summary>
        /// Debug only: statements with stats, recent entries, observers
        /// </summary>
        public override String ToString() => String.Concat(StatsById.Count.ToString(), " statements, ", Interlocked.Read(ref NextSeq).ToString(), " recorded, ", Observers.Length.ToString(), " observers, ", RawSites.Count.ToString(), " raw sites");
#endif//DEBUG
    }

    /// <summary>
    /// Call site texts ("File.cs:123")
    /// </summary>
    internal static class DbCallers
    {
        static readonly ConcurrentDictionary<(String, int), String> Texts = new();

        public static String Text(String file, int line)
        {
            if (file == null)
                return null;
            var key = (file, line);
            if (Texts.TryGetValue(key, out var t))
                return t;
            t = String.Concat(System.IO.Path.GetFileName(file), ":", line.ToString(CultureInfo.InvariantCulture));
            if (Texts.Count < 65536)
                Texts.TryAdd(key, t);
            return t;
        }
    }

    /// <summary>
    /// Immutable snapshots of executed statements (masked values)
    /// </summary>
    internal static class DbSnapshots
    {
        public static DbSqlSnapshot Create(DbStatement st, DbParamValues v, bool logValues)
        {
            var n = st.Params.Count;
            var vals = n == 0 ? Array.Empty<String>() : new String[n];
            var sens = st.Sensitive;
            for (var i = 0; i < n; ++i)
            {
                if (sens != null && i < sens.Length && sens[i])
                    vals[i] = "***";
                else if (!logValues || v == null)
                    vals[i] = "?";
                else
                    vals[i] = DbValueText.Of(v, i);
            }
            return new DbSqlSnapshot
            {
                Text = st.Text,
                Params = st.Params,
                Values = vals,
                Literals = DbDebugText.Literals(st, v, logValues && v != null),
                Dialect = st.Dialect,
            };
        }
    }

    /// <summary>
    /// The plain text of a parameter value (snapshots: "bob", "42", "[1, 2, 3]" for arrays)
    /// </summary>
    internal static class DbValueText
    {
        struct Visitor : IDbParamVisitor
        {
            public String Result;

            public void Visit<T>(int index, T value) => Result = Text(value);
        }

        public static String Of(DbParamValues v, int index)
        {
            var vis = new Visitor();
            v.VisitOne(index, ref vis);
            return vis.Result ?? "NULL";
        }

        public static String Text(Object value)
        {
            switch (value)
            {
                case null:
                    return "NULL";
                case String s:
                    return s;
                case byte[] b:
                    return Convert.ToHexString(b);
                case System.Collections.IEnumerable e:
                    {
                        var sb = new StringBuilder("[");
                        var first = true;
                        foreach (var x in e)
                        {
                            if (!first)
                                sb.Append(", ");
                            first = false;
                            sb.Append(Text(x));
                        }
                        return sb.Append(']').ToString();
                    }
                case IFormattable f:
                    return f.ToString(null, CultureInfo.InvariantCulture);
            }
            return value.ToString();
        }
    }

    /// <summary>
    /// One raw SQL call site (DbDiagnostics.RawSqlCallSites)
    /// </summary>
    public sealed class DbRawSqlSite
    {
        /// <summary>
        /// Source file of the call (CallerFilePath)
        /// </summary>
        public String File { get; init; }

        /// <summary>
        /// Source line of the call (CallerLineNumber)
        /// </summary>
        public int Line { get; init; }

        /// <summary>
        /// The statement text as executed (placeholders, no values)
        /// </summary>
        public String Text { get; init; }

        /// <summary>
        /// The providers the call site has variants for (DbProviderSql.For), empty for single text raw SQL
        /// </summary>
        public IReadOnlyList<String> Providers { get; init; }

        /// <summary>
        /// True if the call site uses per provider variants (DbProviderSql) instead of one text
        /// </summary>
        public bool HasProviderVariants => Providers?.Count > 0;

        /// <summary>
        /// Number of executions in this process
        /// </summary>
        public long Count { get; init; }

#if DEBUG
        /// <summary>
        /// Debug only: call site, count and text
        /// </summary>
        public override String ToString() => String.Concat(System.IO.Path.GetFileName(File), ":", Line.ToString(), " x", Count.ToString(), HasProviderVariants ? " [" + String.Join(", ", Providers) + "]" : "", " ", Text);
#endif//DEBUG
    }

    /// <summary>
    /// Observer of statement execution.
    /// </summary>
    public interface IDbObserver
    {
        /// <summary>
        /// A statement (or transaction life cycle event) completed
        /// </summary>
        void OnExecuted(in DbStatementEvent e);
        /// <summary>
        /// A statement failed
        /// </summary>
        void OnFailed(in DbStatementEvent e, DbStatementException ex);
    }

    /// <summary>
    /// Data passed to observers (a struct, nothing allocated unless the observer asks for the debug text).
    /// VALID ONLY DURING THE CALLBACK: Sql refers to pooled parameter storage. Keep Snapshot() if you need it later.
    /// Kind covers statements and the transaction life cycle (Begin, Commit, Rollback, Savepoint, Retry of a RunAsync attempt),
    /// ConnectionWait is the time spent waiting for a pooled connection (separate from Elapsed = execution).
    /// </summary>
    public readonly struct DbStatementEvent
    {
        public readonly DbEventKind Kind;
        public readonly long SessionId;
        public readonly int Attempt;
        public readonly TimeSpan ConnectionWait;
        public readonly DbSql Sql;

        /// <summary>
        /// An immutable copy of the statement and its values (masked per DbParams.LogValues / sensitive columns), null for events without a statement
        /// </summary>
        public DbSqlSnapshot Snapshot() => Sql == null ? null : DbSnapshots.Create(Sql.Statement, Sql.Values, Sql.LogValues);

        public readonly String CallerFile;
        public readonly int CallerLine;
        public readonly TimeSpan Elapsed;
        public readonly long Rows;
        public readonly bool InTransaction;

        public DbStatementEvent(DbEventKind kind, long sessionId, int attempt, TimeSpan connectionWait, DbSql sql, String callerFile, int callerLine, TimeSpan elapsed, long rows, bool inTransaction)
        {
            Kind = kind;
            SessionId = sessionId;
            Attempt = attempt;
            ConnectionWait = connectionWait;
            Sql = sql;
            CallerFile = callerFile;
            CallerLine = callerLine;
            Elapsed = elapsed;
            Rows = rows;
            InTransaction = inTransaction;
        }

#if DEBUG
        /// <summary>
        /// Debug only: kind, session, caller, timing and the statement
        /// </summary>
        public override String ToString() => String.Concat(Kind.ToString(), " #", SessionId.ToString(), " attempt ", Attempt.ToString(), " at ", DbCallers.Text(CallerFile, CallerLine), ", ", Elapsed.TotalMilliseconds.ToString("0.0"), " ms, ", Rows.ToString(), " rows: ", Sql?.Text);
#endif//DEBUG
    }

    /// <summary>
    /// An entry in the recent statements buffer (debug text rendered lazily)
    /// </summary>
    public sealed class DbStatementRecord
    {
        public DateTime Time { get; init; }
        public String StatementId { get; init; }
        public String Caller { get; init; }
        public double ElapsedMs { get; init; }
        public long Rows { get; init; }
        public String Error { get; init; }
        public DbEventKind Kind { get; init; }
        public long SessionId { get; init; }
        public DbSqlSnapshot Sql { get; init; }

        /// <summary>
        /// The mode of the transaction the statement / event ran in (for Begin: the mode it started), null outside a transaction
        /// </summary>
        public DbTxMode? Mode { get; init; }

        /// <summary>
        /// The RunAsync attempt the statement / event belongs to (1 = the first attempt, 2 = the first retry ...), 1 outside RunAsync
        /// </summary>
        public int Attempt { get; init; }

        /// <summary>
        /// One line: elapsed, rows, caller, kind and the debug SQL
        /// </summary>
        public String ToText() => String.Concat(ElapsedMs.ToString("0.0", CultureInfo.InvariantCulture), " ms, ", Rows.ToString(CultureInfo.InvariantCulture), " rows, ", Caller ?? "?", Kind == DbEventKind.Statement ? "" : " " + Kind.ToString(),
            Attempt > 1 ? " attempt " + Attempt.ToString(CultureInfo.InvariantCulture) : "", Error == null ? "" : " FAILED: " + Error.Split('\n')[0].TrimEnd(), Sql == null ? "" : ": " + Sql.ToDebugString());

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }

    /// <summary>
    /// Aggregated stats of a statement id (lock free counters, updated after each execution)
    /// </summary>
    public sealed class DbStatementStats
    {
        public String Id { get; init; }
        /// <summary>
        /// The (main) table of the statement, null for raw SQL
        /// </summary>
        public DbTableRef Table { get; init; }
        public String Sql { get; init; }

        long TheCount;
        long TheErrors;
        long TheRows;
        long TheTicks;
        long TheMaxTicks;
        readonly List<Site> Sites = new();

        public long Count => Interlocked.Read(ref TheCount);
        public long Errors => Interlocked.Read(ref TheErrors);
        public long Rows => Interlocked.Read(ref TheRows);
        public double TotalMs => TimeSpan.FromTicks(Interlocked.Read(ref TheTicks)).TotalMilliseconds;
        public double MaxMs => TimeSpan.FromTicks(Interlocked.Read(ref TheMaxTicks)).TotalMilliseconds;
        public double AvgMs
        {
            get
            {
                var c = Count;
                return c == 0 ? 0 : TotalMs / c;
            }
        }

        /// <summary>
        /// Distinct call sites that executed this statement
        /// </summary>
        public IReadOnlyCollection<String> Callers
        {
            get
            {
                lock (Sites)
                {
                    var r = new List<String>(Sites.Count);
                    foreach (var s in Sites)
                        r.Add(DbCallers.Text(s.File, s.Line));
                    return r;
                }
            }
        }

        internal void Add(long ticks, long rows, bool error, String file, int line)
        {
            Interlocked.Increment(ref TheCount);
            if (error)
                Interlocked.Increment(ref TheErrors);
            if (rows > 0)
                Interlocked.Add(ref TheRows, rows);
            Interlocked.Add(ref TheTicks, ticks);
            for (; ; )
            {
                var m = Interlocked.Read(ref TheMaxTicks);
                if (ticks <= m || Interlocked.CompareExchange(ref TheMaxTicks, ticks, m) == m)
                    break;
            }
            if (file == null)
                return;
            // the site of the last call (a statement is usually executed from one site): no lock, no scan (a lock per statement
            // would be contended by concurrent executions of a hot statement)
            var last = LastSite;
            if (last != null && last.Line == line && ReferenceEquals(last.File, file))
                return;
            lock (Sites)
            {
                foreach (var s in Sites)
                    if (s.Line == line && (ReferenceEquals(s.File, file) || s.File == file))
                    {
                        if (ReferenceEquals(s.File, file))
                            LastSite = s;
                        return;
                    }
                if (Sites.Count < 64)
                {
                    var n = new Site(file, line);
                    Sites.Add(n);
                    LastSite = n;
                }
            }
        }

        sealed class Site
        {
            public Site(String file, int line)
            {
                File = file;
                Line = line;
            }

            public readonly String File;
            public readonly int Line;
        }

        /// <summary>
        /// The last recorded call site (a site in Sites)
        /// </summary>
        volatile Site LastSite;

        internal void Reset()
        {
            Interlocked.Exchange(ref TheCount, 0);
            Interlocked.Exchange(ref TheErrors, 0);
            Interlocked.Exchange(ref TheRows, 0);
            Interlocked.Exchange(ref TheTicks, 0);
            Interlocked.Exchange(ref TheMaxTicks, 0);
        }

#if DEBUG
        /// <summary>
        /// Debug only: id, counters and the text
        /// </summary>
        public override String ToString() => String.Concat(Id, ": ", Count.ToString(), "x, ", Errors.ToString(), " errors, ", Rows.ToString(), " rows, total ", TotalMs.ToString("0.0"), " ms, max ", MaxMs.ToString("0.0"), " ms");
#endif//DEBUG
    }

    /// <summary>
    /// The statements of one async flow. Also the test helper: assertions and SQL snapshots without a mocking framework.
    /// </summary>
    /// <remarks>
    /// Created by <see cref="DbDiagnostics.Capture"/>, records until disposed (the async flow that created it and the flows it starts).
    /// Thread safe.
    /// </remarks>
    public sealed class DbCapture : IDisposable
    {
        internal DbCapture(DbDiagnostics owner, DbCapture previous)
        {
            Owner = owner;
            Previous = previous;
        }

        readonly DbDiagnostics Owner;
        readonly DbCapture Previous;
        readonly List<DbStatementRecord> Records = new();
        int DisposedFlag;

        bool Disposed => Volatile.Read(ref DisposedFlag) != 0;

        internal void Add(DbDiagnostics from, DbStatementRecord r)
        {
            for (var c = this; c != null; c = c.Previous)
                if (!c.Disposed && ReferenceEquals(c.Owner, from))
                    lock (c.Records)
                        c.Records.Add(r);
        }

        /// <summary>
        /// The captured statements, in execution order
        /// </summary>
        public IReadOnlyList<DbStatementRecord> Statements
        {
            get
            {
                lock (Records)
                    return Records.ToArray();
            }
        }

        /// <summary>
        /// Throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.StatementBudget"/>, a test assertion inside the exception hierarchy) if more
        /// than max statements ran (N+1 detection), listing them
        /// </summary>
        public void AssertMaxStatements(int max)
        {
            var s = Statements;
            if (s.Count <= max)
                return;
            var sb = new StringBuilder();
            sb.Append(s.Count).Append(" statements ran, at most ").Append(max).Append(" allowed:");
            foreach (var r in s)
                sb.Append("\r\n  ").Append(r.ToText());
            throw new DbUsageException(sb.ToString(), DbUsageRule.StatementBudget);
        }

        /// <summary>
        /// Statement texts (values as parameter names, tags stripped) for snapshot tests: stable across runs
        /// </summary>
        public String Snapshot()
        {
            var sb = new StringBuilder();
            foreach (var r in Statements)
            {
                var t = r.Sql?.Text ?? "";
                if (t.StartsWith("/*", StringComparison.Ordinal))
                {
                    var e = t.IndexOf("*/", StringComparison.Ordinal);
                    if (e > 0)
                        t = t.Substring(e + 2).TrimStart();
                }
                sb.Append(t).Append("\r\n");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Readable report: count, total time, then one line per statement (elapsed, rows, caller, debug SQL with values per DbParams.LogValues)
        /// </summary>
        public String ToText()
        {
            var s = Statements;
            var total = 0.0;
            foreach (var r in s)
                total += r.ElapsedMs;
            var sb = new StringBuilder();
            sb.Append(s.Count).Append(" statements, ").Append(total.ToString("0.0", CultureInfo.InvariantCulture)).Append(" ms");
            foreach (var r in s)
                sb.Append("\r\n").Append(r.ToText());
            return sb.ToString();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG

        /// <summary>
        /// Stop capturing (the statements stay readable)
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref DisposedFlag, 1) != 0)
                return;
            Interlocked.Decrement(ref Owner.Captures);
            if (ReferenceEquals(Owner.CurrentCapture.Value, this))
                Owner.CurrentCapture.Value = Previous;
        }
    }

    // The exceptions (DbException and the derived ones, DbStatementException included) live in DbExceptions.cs.
}

namespace SysWeaver.Db
{
    public enum DbEventKind
    {
        Statement,
        Begin,
        Commit,
        Rollback,
        Savepoint,
        /// <summary>
        /// A RunAsync attempt failed with a retryable error and is retried
        /// </summary>
        Retry,
        /// <summary>
        /// Schema / partition DDL
        /// </summary>
        Ddl,
    }

    /// <summary>
    /// Immutable copy of an executed statement: the (cached, shared) text + a copy of the parameter values (? unless DbParams.LogValues,
    /// sensitive values masked). ToDebugString() renders the SQL with values inlined (? unless DbParams.LogValues), on demand.
    /// </summary>
    public sealed class DbSqlSnapshot
    {
        public String Text { get; init; }
        public IReadOnlyList<DbParamInfo> Params { get; init; }
        public IReadOnlyList<String> Values { get; init; }

        /// <summary>
        /// The masked SQL literal of every parameter
        /// </summary>
        internal String[] Literals { get; init; }

        /// <summary>
        /// The dialect that rendered the text (placeholder syntax)
        /// </summary>
        internal DbDialect Dialect { get; init; }

        /// <summary>
        /// The SQL with the values inlined as literals (? unless DbParams.LogValues, sensitive ones always masked)
        /// </summary>
        public String ToDebugString() => DbDebugText.InlineLiterals(Text, Dialect, Literals);

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToDebugString()
        /// </summary>
        public override String ToString() => ToDebugString();
#endif//DEBUG
    }

    /// <summary>
    /// Marks a member whose values must never appear in logs, exceptions, debug text or the dynamic TableData path
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class DbSensitiveAttribute : Attribute
    {
    }
}
