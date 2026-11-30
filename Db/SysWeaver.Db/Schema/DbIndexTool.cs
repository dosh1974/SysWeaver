using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// Explicit index operations on existing tables (never part of EnsureAsync).
    /// For bulk imports into big tables: drop secondary indices, load, recreate them from a snapshot taken from the catalog.
    /// <code>
    /// await using var restore = await db.Indices.DropSecondaryAsync(table);   // snapshot of the ACTUAL indices, then DROP INDEX ...
    /// await import(table);
    /// await restore.RestoreAsync();                                          // CREATE INDEX from the snapshot (also runs on dispose)
    /// </code>
    /// Every statement runs on its own session with a short lock wait timeout (retry with backoff), and is logged with its duration.
    /// Remember that queries relying on those indices get slow while they're gone: meant for offline / staging tables.
    /// </summary>
    public sealed class DbIndexTool
    {
        /// <summary>
        /// Drop all non primary, non unique indices (unique ones keep enforcing correctness during the import unless includeUnique)
        /// </summary>
        public async ValueTask<DbIndexSnapshot> DropSecondaryAsync(DbTable table, bool includeUnique = false, CancellationToken ct = default)
        {
            Check(table);
            var info = await Db.CatalogImpl.GetTableAsync(table.Name, table.Schema, false, ct) ?? throw Missing(table);
            var snap = new List<DbIndexInfo>();
            foreach (var ix in info.Indices)
                if (!ix.Primary && (includeUnique || !ix.Unique))
                    snap.Add(ix);
            var res = new DbIndexSnapshot(this, table, snap);
            foreach (var ix in snap)
            {
                var name = ix.Name;
                var text = Render((ref DbSqlWriter w, DbDialect d) => d.DropIndex(ref w, table.Def, name));
                await DbDdlRunner.ExecuteAsync(Db, table, text, ct);
            }
            return res;
        }

        /// <summary>
        /// Create the indices declared in code that are missing in the db (the same thing as AddIndices in a policy, but explicit and for one table).
        /// MySql: ALGORITHM=INPLACE, LOCK=NONE. PostgreSql: CREATE INDEX CONCURRENTLY (per partition + attach for partitioned tables).
        /// </summary>
        public async ValueTask<DbSchemaReport> CreateMissingAsync(DbTable table, bool dryRun = false, CancellationToken ct = default)
        {
            Check(table);
            var start = Db.Time.GetTimestamp();
            var info = await Db.CatalogImpl.GetTableAsync(table.Name, table.Schema, false, ct) ?? throw Missing(table);
            var issues = new List<DbSchemaIssue>();
            foreach (var ix in table.Def.Indices)
            {
                if (Exists(info.Indices, ix.Name, ix.Columns))
                    continue;
                var def = ix;
                var text = Render((ref DbSqlWriter w, DbDialect d) => d.CreateIndex(ref w, table.Def, def));
                if (!dryRun)
                    await DbDdlRunner.ExecuteAsync(Db, table, text, ct);
                issues.Add(new DbSchemaIssue
                {
                    Table = table.Ref,
                    Kind = DbIssueKind.IndexMissing,
                    Severity = ix.Unique ? DbIssueSeverity.Error : DbIssueSeverity.Info,
                    Index = ix.Name,
                    FixSql = text,
                    Applied = !dryRun,
                });
            }
            return new DbSchemaReport { Issues = issues, Elapsed = Db.Time.GetElapsedTime(start) };
        }

#if DEBUG
        /// <summary>
        /// Debug only: the database
        /// </summary>
        public override String ToString() => String.Concat("Index tool of ", Db.LogPrefix);
#endif//DEBUG

        internal readonly Database Db;

        internal DbIndexTool(Database db) => Db = db;

        static DbStatementException Missing(DbTable table) => new DbStatementException(String.Concat("The table ", table.Ref.Quoted, " doesn't exist"), null, DbErrorKind.TableMissing, null, null, table.Ref, null);

        void Check(DbTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (!ReferenceEquals(table.Db, Db))
                throw new ArgumentException(String.Concat("The table ", table.Ref.Quoted, " is bound to another Database"), nameof(table));
            if (table.Role != DbTableRole.Table || Db.TheParams.ReadOnly)
                throw new DbStatementException(String.Concat("The table ", table.Ref.Quoted, " is not owned by this code (role ", table.Role.ToString(), Db.TheParams.ReadOnly ? ", read only Database" : "", "): its indices are never changed"), null, DbErrorKind.ReadOnly, null, null, table.Ref, null);
        }

        /// <summary>
        /// True if an index with the name, or with the same columns, exists
        /// </summary>
        internal static bool Exists(IReadOnlyList<DbIndexInfo> actual, String name, IReadOnlyList<DbIndexColumn> columns)
        {
            foreach (var a in actual)
            {
                if (String.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (a.Columns.Count != columns.Count)
                    continue;
                var same = true;
                for (var i = 0; i < columns.Count && same; ++i)
                    same = String.Equals(a.Columns[i].Column, columns[i].Column, StringComparison.OrdinalIgnoreCase) && a.Columns[i].Descending == columns[i].Descending;
                if (same)
                    return true;
            }
            return false;
        }

        internal delegate void WriteDdl(ref DbSqlWriter w, DbDialect d);

        internal String Render(WriteDdl write)
        {
            var d = Db.Dialect;
            var w = new DbSqlWriter(d, 256);
            try
            {
                write(ref w, d);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }
    }

    /// <summary>
    /// Index definitions captured from the catalog before they were dropped
    /// </summary>
    public sealed class DbIndexSnapshot : IAsyncDisposable
    {
        public DbTableRef Table => TheTable.Ref;
        public IReadOnlyList<DbIndexInfo> Indices => TheIndices;

        /// <summary>
        /// Recreate all indices of the snapshot that are missing now (idempotent)
        /// </summary>
        public async ValueTask RestoreAsync(CancellationToken ct = default)
        {
            var db = Tool.Db;
            var info = await db.CatalogImpl.GetTableAsync(TheTable.Name, TheTable.Schema, false, ct);
            if (info == null)
                return;
            foreach (var ix in TheIndices)
            {
                if (DbIndexTool.Exists(info.Indices, ix.Name, ix.Columns))
                    continue;
                await DbDdlRunner.ExecuteAsync(db, TheTable, CreateText(ix), ct);
            }
            Restored = true;
        }

        /// <summary>
        /// The CREATE INDEX statements (to keep in a log / run by hand if the process dies before restoring)
        /// </summary>
        public String ToScript()
        {
            var l = new String[TheIndices.Count];
            for (var i = 0; i < l.Length; ++i)
                l[i] = String.Concat(CreateText(TheIndices[i]), ";");
            return String.Join("\n", l);
        }

        /// <summary>
        /// Restores if not restored yet
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Restored)
                return;
            await RestoreAsync();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the table, the indices and whether they were restored
        /// </summary>
        public override String ToString() => String.Concat("Index snapshot of ", TheTable.Ref.Quoted, ": ", TheIndices.Count.ToString(), " indices", Restored ? " (restored)" : "");
#endif//DEBUG

        readonly DbIndexTool Tool;
        readonly DbTable TheTable;
        readonly IReadOnlyList<DbIndexInfo> TheIndices;
        bool Restored;

        internal DbIndexSnapshot(DbIndexTool tool, DbTable table, IReadOnlyList<DbIndexInfo> indices)
        {
            Tool = tool;
            TheTable = table;
            TheIndices = indices;
            Restored = indices.Count == 0;
        }

        String CreateText(DbIndexInfo ix)
        {
            var def = new DbIndexDef { Name = ix.Name, Columns = ix.Columns, Unique = ix.Unique, FullText = ix.FullText, Where = ix.Where };
            var t = TheTable;
            return Tool.Render((ref DbSqlWriter w, DbDialect d) => d.CreateIndex(ref w, t.Def, def));
        }
    }

    /// <summary>
    /// Runs explicit DDL (index tool, partition maintenance) on a session of its own: the policy's DDL timeout, short lock waits (row and
    /// metadata locks: a DDL waiting for a metadata lock blocks every later statement on the table, so it gives up early) and retries with a
    /// back off on lock timeouts / deadlocks
    /// </summary>
    internal static class DbDdlRunner
    {
        const int LockWaitSeconds = 5;
        const int Attempts = 4;

        public static async ValueTask ExecuteAsync(Database db, DbTable table, String text, CancellationToken ct)
        {
            var st = db.TextStatement(text, DbStatementKind.Ddl, table.Ref);
            var start = db.Time.GetTimestamp();
            for (var attempt = 1; ; ++attempt)
            {
                try
                {
                    await using (var s = await db.OpenAsync(ct))
                    {
                        var policy = table.Def.Policy ?? db.TheParams.SchemaPolicy ?? DbSchemaPolicy.Default;
                        if (policy.DdlTimeoutSeconds > 0)
                            s.TimeoutSeconds = policy.DdlTimeoutSeconds;
                        s.LockWaitSeconds = LockWaitSeconds;
                        if (db.Provider.Matches("MySql") > 0)
                            await s.SetSessionAsync("lock_wait_timeout", LockWaitSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                        await s.ControlAsync(DbEventKind.Ddl, st, null, null, 0, ct);
                    }
                    db.Msg?.AddMessage(String.Concat(db.LogPrefix, text, " (", db.Time.GetElapsedTime(start).TotalMilliseconds.ToString("0"), " ms)"), MessageLevels.Info);
                    return;
                }
                catch (DbStatementException ex) when (attempt < Attempts && (ex.Kind == DbErrorKind.LockTimeout || ex.Kind == DbErrorKind.Deadlock))
                {
                    db.Msg?.AddMessage(String.Concat(db.LogPrefix, "DDL on ", table.Ref.Quoted, " waited too long for a lock, retrying (attempt ", attempt.ToString(), ")"), MessageLevels.Debug);
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), db.Time, ct);
                }
            }
        }
    }
}
