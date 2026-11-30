using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// The adoption state of one physical table per Database (one per DbTableRef, names folded with the server's identifier comparer):
    /// the adoption version, the column bindings (actual types), the catalog info. Readers take no lock: the version and bindings are
    /// replaced as one immutable snapshot (copy on write). Ensure / adoption update it; until then a table renders with its
    /// declared types (Version 0, Bindings null).
    /// </summary>
    internal sealed class DbTableState
    {
        /// <summary>
        /// The physical table
        /// </summary>
        public readonly DbTableRef Ref;

        public DbTableState(DbTableRef r) => Ref = r;

        /// <summary>
        /// The adoption version (bumped on every adoption change; part of the statement cache key)
        /// </summary>
        public volatile int Version;

        /// <summary>
        /// The actual table from the catalog (null until ensured / validated)
        /// </summary>
        public volatile DbTableInfo Info;

        /// <summary>
        /// The column bindings of the last adoption (null = not adopted: declared types)
        /// </summary>
        public volatile IReadOnlyList<DbColumnBinding> Bindings;

        /// <summary>
        /// True once the table was adopted (statements may enter the execution cache with the actual types)
        /// </summary>
        public bool Adopted => Bindings != null;

        /// <summary>
        /// Adoption / ensure of the table runs at most once at a time
        /// </summary>
        public readonly AsyncLock Lock = new();

        /// <summary>
        /// The table the bindings were adopted onto when it is not the bound name (a [DbRenamedFrom] table found under its old name), else null
        /// </summary>
        public volatile DbTableRef ActualRef;

        /// <summary>
        /// The adopted definitions (declared definition, adopted definition) of the bindings of this table: built on first use per definition
        /// from <see cref="Info"/>, dropped on every adoption
        /// </summary>
        volatile KeyValuePair<DbTableDef, DbTableDef>[] Defs;

        /// <summary>
        /// The definition statements are rendered from: the declared one until the table was adopted, then the adopted one (actual column names,
        /// types and nullability of an existing table; the same instance when nothing differs)
        /// </summary>
        public DbTableDef DefOf(DbTableDef declared)
        {
            var info = Info;
            if (info == null || Bindings == null || declared == null)
                return declared;
            var d = Defs;
            if (d != null)
                foreach (var kv in d)
                    if (ReferenceEquals(kv.Key, declared))
                        return kv.Value;
            var adopted = DbAdoption.AdoptDef(declared.DeclaredDef ?? declared, info, ActualRef);
            var n = d == null ? new KeyValuePair<DbTableDef, DbTableDef>[1] : new KeyValuePair<DbTableDef, DbTableDef>[d.Length + 1];
            if (d != null)
                Array.Copy(d, n, d.Length);
            n[n.Length - 1] = new KeyValuePair<DbTableDef, DbTableDef>(declared, adopted);
            if (ReferenceEquals(Info, info))
                Defs = n;
            return adopted;
        }

        /// <summary>
        /// Set the adoption (catalog info, bindings, actual table) as one change: the adopted definitions are rebuilt, the version bumped
        /// </summary>
        public void Adopt(DbTableInfo info, IReadOnlyList<DbColumnBinding> bindings, DbTableRef actualRef)
        {
            Defs = null;
            ActualRef = actualRef;
            Info = info;
            Bindings = bindings;
            Defs = null;
            Ensured.Clear();
            Failure = null;
            FailureCount = 0;
            Version = Version + 1;
        }

        /// <summary>
        /// The last failed adoption (thrown again until <see cref="RetryAt"/>), null = none
        /// </summary>
        public volatile Exception Failure;

        /// <summary>
        /// When a failed adoption is tried again (UTC ticks of the Database clock)
        /// </summary>
        public long RetryAt;

        /// <summary>
        /// Failed adoptions in a row (the back off doubles per failure)
        /// </summary>
        public int FailureCount;

        /// <summary>
        /// Record a failed adoption: retried after 1 s, doubling up to 1 minute
        /// </summary>
        public void Failed(Exception ex, DateTime now)
        {
            var n = Math.Min(++FailureCount, 7);
            RetryAt = now.AddSeconds(Math.Min(60, 1 << (n - 1))).Ticks;
            Failure = ex;
        }

        /// <summary>
        /// The remaining issues of the ensure runs of this table, per (definition id, policy): a second EnsureAsync with the same policy reads
        /// nothing again
        /// </summary>
        public readonly System.Collections.Concurrent.ConcurrentDictionary<(int Def, DbSchemaPolicy Policy), DbSchemaIssue[]> Ensured = new();

#if DEBUG
        /// <summary>
        /// Debug only: table, version and adoption
        /// </summary>
        public override String ToString() => String.Concat(Ref?.Quoted, " v", Version.ToString(), Adopted ? " adopted" : " declared");
#endif//DEBUG
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Table reference helpers of the dialects
    /// </summary>
    internal static class DbTableRefs
    {
        /// <summary>
        /// The child table of a partition (PostgreSql: &lt;table&gt;_&lt;partition name&gt;, the overflow &lt;table&gt;_pmax)
        /// </summary>
        public static DbTableRef Child(DbDialect d, DbTableRef table, String partition) => DbTableRef.Create(d, table.Schema, String.Concat(table.Name, "_", partition));
    }
}
