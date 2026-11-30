namespace SysWeaver.Db
{
    /// <summary>
    /// How a transaction sees and protects data. ONE choice instead of four SQL isolation levels with provider specific meanings.
    ///
    /// What EVERY mode guarantees (the "atomic swap" model, like Interlocked.Exchange):
    /// - your own changes are visible to your reads inside the transaction,
    /// - nobody else sees any of your changes before COMMIT, and then sees all of them at once (never a half applied transaction),
    /// - a ROLLBACK (or no commit) leaves no trace.
    ///
    /// What the modes differ in: whether your READS can see other transactions' commits while you run, and whether your reads RESERVE rows.
    /// Plain reads never wait for writers in Default, Snapshot and Locked (MVCC servers keep the last committed version of a row for readers; on SQL Server this
    /// needs READ_COMMITTED_SNAPSHOT, DbCapabilities.ReadersNeverBlock, else init warns and prints the ALTER DATABASE statement): a reader sees the
    /// value before or after a concurrent transaction, never a mix, exactly like reading a field that someone Interlocked.Exchange's.
    /// (Serializable is the exception: MySql turns its plain reads into shared locks.)
    ///
    /// The real danger is read-then-write ("read the balance, add 10, write it back": two transactions do it at once and one update is lost).
    /// That's where you need the equivalent of Interlocked.Add / CompareExchange, in order of preference:
    /// 1. one atomic statement: s.UpdateWhereAsync(t, x => x.Set(y => y.Balance, y => y.Balance + 10)...), UpsertAsync with [DbMerge]  (Interlocked.Add)
    /// 2. a locking read: x.Lock() in the select (or the Locked mode): the row is reserved until commit, others wanting it wait  (a lock)
    /// 3. a conditional atomic statement: UpdateWhereAsync(t, x => { x.Set(y => y.Balance, y => y.Balance - 50); x.Where(y => y.Id == id &amp;&amp; y.Balance >= 50); })
    ///    returns 0 when the condition failed: nothing changed, no lock held  (CompareExchange)
    /// 4. [DbVersion] optimistic check: UpdateAsync(row) fails with DbConcurrencyException if someone changed the row  (CompareExchange on a version)
    ///
    /// Always run transactions through db.RunAsync(mode, s => ...): it commits, rolls back on exceptions, and RETRIES when the server rolled the
    /// transaction back (deadlock, lock wait timeout, serialization failure); the work must be safe to run again.
    /// </summary>
    public enum DbTxMode
    {
        /// <summary>
        /// The default. Every statement sees the latest COMMITTED data (plus your own changes). Reads never wait, writes wait only for writes to the
        /// same rows. Fast, few deadlocks, the same on MySql and PostgreSql (READ COMMITTED).
        /// Two reads of the same row in one transaction can differ if someone committed in between.
        /// SQLite: the transaction takes the database's write lock at its start (BEGIN IMMEDIATE), writers wait for each other.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "one writer at a time: a transaction holds the database's write lock from its start (readers never wait)")]
        Default,

        /// <summary>
        /// All reads see the database as it was at the transaction's first read (a frozen snapshot), plus your own changes. For reports and
        /// exports that must be consistent across many queries. Reads never wait. (REPEATABLE READ on both servers.)
        /// Writing rows someone else changed after your snapshot: PostgreSql aborts with a serialization error (RunAsync retries), MySql writes
        /// on the latest version: use atomic updates or Lock() for read-then-write here too.
        /// </summary>
        [DbSupport(DbTargets.MySql, DbSupportLevel.Partial, "write conflicts are not detected, the later writer wins")]
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "write conflicts are detected only with innodb_snapshot_isolation (MariaDB 10.6.18, 10.11.8, 11.4.2, 11.6.2+), before that the later writer wins")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.None, "no snapshot isolation")]
        Snapshot,

        /// <summary>
        /// Every select in the transaction is a LOCKING read (FOR UPDATE): the rows you read are reserved until commit. Other transactions that
        /// read them with a lock, or try to change them, WAIT until you commit / roll back. Plain reads outside a locked transaction still see the
        /// last committed version (servers don't block them).
        /// The simple, safe mode for read-modify-write code; costs concurrency on hot rows and needs short transactions. Combine with RunAsync
        /// (deadlocks are retried). Lock several rows in ONE read (a select with Where(y => ids.Contains(y.Id)) or y.Id == a || y.Id == b): the layer reads them
        /// in key order. Separate reads lock in the order YOUR code runs them: always read in the same order (ex: lowest id first), else two
        /// transfers in opposite directions deadlock (then RunAsync retries one of them).
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the whole database is locked for writers (BEGIN IMMEDIATE), not rows")]
        Locked,
        // Locked vs Default + x.Lock(): Locked reserves EVERY row any select of the transaction reads; in Default mode x.Lock() on a select
        // reserves just the rows of that select. Both are correct for read-then-write; Locked is simpler, x.Lock() locks less.

        /// <summary>
        /// Full SERIALIZABLE: the result is as if transactions ran one after the other. PostgreSql detects conflicts and aborts one
        /// transaction (retried by RunAsync), MySql turns plain reads into shared locks (readers wait for writers). Highest safety, lowest
        /// throughput; use only with RunAsync.
        /// </summary>
        [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "snapshot isolation: write skew is possible")]
        Serializable,
    }
}
