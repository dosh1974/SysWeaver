using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// The connected server, read once at init (SELECT VERSION() / SHOW server_version_num).
    /// </summary>
    /// <remarks>
    /// Lifetime: created by the provider during <c>InitAsync</c> and then immutable (exposed as <c>db.Server</c>, only valid once the database is ready).
    /// Thread safe (init only properties). Application code uses it for diagnostics and capability questions
    /// (<c>db.Server.Capabilities</c>), never to branch on a provider name.
    /// </remarks>
    public sealed class DbServerInfo
    {
        /// <summary>
        /// Raw version string, ex: "8.4.3", "11.4.2-MariaDB-log", "17.2 (Debian 17.2-1.pgdg120+1)"
        /// </summary>
        public String VersionText { get; init; }

        /// <summary>
        /// The parsed version number (compare with other versions only for diagnostics: code asks <see cref="Capabilities"/> instead).
        /// </summary>
        public Version Version { get; init; }

        /// <summary>
        /// Flavor within a provider (MySql vs MariaDB matter a lot: upsert syntax, RETURNING, JSON, partition limits)
        /// </summary>
        public DbServerFlavor Flavor { get; init; }

        /// <summary>
        /// Product name as the provider reports it ("MySQL", "MariaDB", "PostgreSQL", "Microsoft SQL Server" ...)
        /// </summary>
        public String Product { get; init; }

        /// <summary>
        /// Server default character set / collation (MySql) or encoding / LC_COLLATE (PostgreSql)
        /// </summary>
        public String CharSet { get; init; }
        /// <summary>
        /// The server's default collation (new columns do not use it: text columns get an explicit collation from DbParams.TextOrder).
        /// </summary>
        public String Collation { get; init; }

        /// <summary>
        /// Relevant server variables, ex: MySql local_infile, innodb_autoinc_lock_mode, max_allowed_packet, lower_case_table_names, sql_mode
        /// Exposed for debugging (shown in the stats / debug api).
        /// </summary>
        public System.Collections.Generic.IReadOnlyDictionary<String, String> Variables { get; init; }

        /// <summary>
        /// What the connected server supports (probed at init, the same instance the provider's dialect renders for). The one place application
        /// code asks capability questions: db.Server.Capabilities.Partitioning, never db.Provider.Capabilities and never version numbers.
        /// </summary>
        public DbCapabilities Capabilities { get; init; }

        /// <summary>
        /// Flavor and version text, ex: "MariaDb 11.4.2-MariaDB-log" (for logs and the debug api)
        /// </summary>
        public String ToText() => String.Concat(Flavor.ToString(), " ", VersionText);

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToText()
        /// </summary>
        public override String ToString() => ToText();
#endif//DEBUG
    }

    /// <summary>
    /// The family of the connected server (informative, the core branches on <see cref="DbCapabilities"/>).
    /// </summary>
    public enum DbServerFlavor
    {
        /// <summary>
        /// Oracle MySQL.
        /// </summary>
        MySql,
        /// <summary>
        /// MariaDB (own upsert syntax, RETURNING, collation names).
        /// </summary>
        MariaDb,
        /// <summary>
        /// Percona, Aurora etc: reported as MySql compatible, flagged for diagnostics only
        /// </summary>
        MySqlCompatible,
        /// <summary>
        /// PostgreSQL.
        /// </summary>
        PostgreSql,
        /// <summary>
        /// Aurora PostgreSql, Neon, Cockroach (partial compatibility, not a target)
        /// </summary>
        PostgreSqlCompatible,
        /// <summary>
        /// Any other provider (SQL Server, SQLite ...): the flavor enum is informative only, the core never branches on it (only on capabilities),
        /// DbServerInfo.Product names it
        /// </summary>
        Other,
    }

    /// <summary>
    /// Feature flags for the connected server, the core branches on these, never on version numbers or provider names.
    /// They are QUESTIONS the core needs answered ("can readers block?", "max parameters?"), not names of MySql / PostgreSql features: the
    /// provider specific details (row alias upserts, array parameters, DETACH CONCURRENTLY ...) stay inside the provider's dialect.
    /// Filled by the provider from the version (and probing when a version check isn't enough, ex: local_infile).
    /// EVERY flag defaults to false / 0 (fail closed): a new provider that doesn't answer a question gets the conservative behaviour (no row
    /// locks assumed, no multi row RETURNING, no schemas, no routines, lengths checked by the layer), never a silent assumption.
    /// </summary>
    /// <remarks>
    /// Lifetime: a profile is immutable (init only properties) and owned by one dialect: <c>DbProvider.DefaultCapabilities</c> is the offline /
    /// before init profile, the probed profile replaces it once the server answered (it is then <c>db.Server.Capabilities</c>). Tests make their own
    /// profile with <c>DbFake.Start(script, provider, caps)</c>. Thread safe. Application code reads it (<c>db.Server.Capabilities.Partitioning</c>)
    /// instead of version numbers; the core only ever branches on these flags.
    /// </remarks>
    public sealed class DbCapabilities
    {
        #region Questions every provider answers (the core only reads these)

        /// <summary>
        /// Max parameters per statement (MySql 65535, PostgreSql 65535, SQL Server 2100): batches and IN lists are split below it
        /// </summary>
        public int MaxParameters { get; init; }
        /// <summary>
        /// Max rows in one multi row VALUES statement (0 = no limit; SQL Server 1000)
        /// </summary>
        public int MaxRowsPerInsert { get; init; }
        /// <summary>
        /// Plain reads never wait for writers (MVCC: MySql InnoDB, PostgreSql; SQL Server only with READ_COMMITTED_SNAPSHOT on, probed at init).
        /// DbTxMode's promise "reads never wait" depends on it: init warns when it's false.
        /// </summary>
        public bool ReadersNeverBlock { get; init; }
        /// <summary>
        /// DbTxMode.Snapshot available (SQL Server: ALLOW_SNAPSHOT_ISOLATION, probed), else Snapshot throws <see cref="DbUsageException"/>
        /// (<see cref="DbUsageRule.TxModeUnsupported"/>) at BeginAsync
        /// </summary>
        public bool Snapshot { get; init; }
        /// <summary>
        /// A pooled connection keeps session state (temp tables, settings) between uses. False (SQL Server: sp_reset_connection on reuse):
        /// the session prologue runs on every open and staging temp tables are created per use.
        /// </summary>
        public bool PoolKeepsSessionState { get; init; }
        /// <summary>
        /// The server can enforce a statement time limit (MySql SELECT only, PostgreSql statement_timeout): else only the client timeout applies
        /// </summary>
        public bool ServerStatementTimeout { get; init; }
        /// <summary>
        /// How generated values come back from INSERT: in the statement (RETURNING / OUTPUT) or after it (last insert id)
        /// </summary>
        public DbReturning Returning { get; init; }
        /// <summary>
        /// One parameter can carry a list (= ANY($1) on PostgreSql): IN lists and bulk Arrays use it, else bucketed lists / VALUES batches
        /// </summary>
        public bool ListParameters { get; init; }
        /// <summary>
        /// Unsigned integer column types exist (MySql yes, PostgreSql / SQL Server no: ulong maps to NUMERIC(20) there).
        /// </summary>
        public bool UnsignedIntegers { get; init; }
        /// <summary>
        /// Regular expression matching in predicates (the portable subset only: Sql.Regex).
        /// </summary>
        public bool Regex { get; init; }
        /// <summary>
        /// Full text search (Sql.Match / [DbFullText]) is available.
        /// </summary>
        public bool FullText { get; init; }
        /// <summary>
        /// Words shorter than this aren't in a full text index (MySql innodb_ft_min_token_size, 3 by default; 0 = every word is)
        /// </summary>
        public int FullTextMinWord { get; init; }
        /// <summary>
        /// Partition kinds the server supports (SQL Server: Range only, no hash / key / list): unsupported kinds are bind time errors
        /// (<see cref="DbDefinitionException"/>)
        /// </summary>
        public DbPartitionKinds PartitionKinds { get; init; }
        /// <summary>
        /// Rows beyond the last range land in an overflow partition (MySql pmax) or fail (PostgreSql without DEFAULT, SQL Server never fails:
        /// the last range is open ended)
        /// </summary>
        public bool OverflowPartition { get; init; }
        /// <summary>
        /// A partition can be removed without blocking readers (PostgreSql DETACH CONCURRENTLY, SQL Server SWITCH + TRUNCATE, MySql DROP PARTITION)
        /// </summary>
        public bool OnlinePartitionDrop { get; init; }
        /// <summary>
        /// One multi row insert gets consecutive identities (MySql only with innodb_autoinc_lock_mode 0 / 1). Off: identities are never derived
        /// from a first id; without RETURNING the rows are inserted as separate statements in ONE batch round trip, each returning its id.
        /// </summary>
        public bool IdentityContiguous { get; init; }
        /// <summary>
        /// A statement may not touch the same row twice (PostgreSql ON CONFLICT, SQL Server MERGE 8672): rows are pre merged by key (always done)
        /// </summary>
        public bool OneRowPerKeyPerStatement { get; init; }
        /// <summary>
        /// Trailing spaces count in comparisons ('a' &lt;&gt; 'a '): NO PAD collations (MySql 8 _0900_, PostgreSql). SQL Server: false (always pads):
        /// text keys / unique text columns are reported Lossy there.
        /// </summary>
        public bool TrailingSpacesSignificant { get; init; }
        /// <summary>
        /// GREATEST / LEAST exist (SQL Server 2022+), else CASE
        /// </summary>
        public bool GreatestLeast { get; init; }
        /// <summary>
        /// Max identifier length in bytes (MySql 64, PostgreSql 63, SQL Server 128): every DERIVED name (partitions, indices, constraints,
        /// sequences, staging tables) is checked at bind, never silently truncated by the server; names colliding after shortening are rejected
        /// (<see cref="DbDefinitionException"/>)
        /// </summary>
        public int MaxIdentifierLength { get; init; }
        /// <summary>
        /// Max index key size in bytes (InnoDB 3072, PostgreSql btree ~2704, SQL Server 900 clustered / 1700 nonclustered): checked at bind with the worst case bytes
        /// per character (utf8mb4: 4), rejected (<see cref="DbDefinitionException"/>) on every provider that can't hold it
        /// </summary>
        public int MaxIndexKeyBytes { get; init; }
        /// <summary>
        /// Longest VARCHAR(n) (MySql ~16383 utf8mb4 chars per row budget, PostgreSql 10485760, SQL Server 4000 NVARCHAR): longer lengths and
        /// [DbLength(int.MaxValue)] map to the provider's unbounded text type (TEXT / text / NVARCHAR(MAX))
        /// </summary>
        public int MaxVarcharLength { get; init; }

        // For further providers (SQLite, Oracle ...): additive questions. Like every flag they default to false (fail closed): MySql / PostgreSql
        // / SQL Server set them explicitly

        /// <summary>
        /// Row level locks exist (SQLite: no; Locked / x.Lock() then take the database write lock via BEGIN IMMEDIATE: a declared deviation)
        /// </summary>
        public bool RowLocks { get; init; }
        /// <summary>
        /// Max items in one IN list (Oracle 1000, 0 = no limit): above it the dialect's list form is used (array / JSON / temp table)
        /// </summary>
        public int MaxInListItems { get; init; }
        /// <summary>
        /// A multi row INSERT can return all generated rows (Oracle: no). The portable identity rule: a multi row insert ASSIGNS identities in
        /// input order (PostgreSql WITH ORDINALITY ... ORDER BY, SQL Server INSERT ... SELECT ... ORDER BY, MySql consecutive ids / one statement
        /// per row) and the core SORTS the returned identities ascending before writing them back (no server guarantees the order of returned rows)
        /// </summary>
        public bool MultiRowReturning { get; init; }
        /// <summary>
        /// Moving an identity past explicit ids is DDL (Oracle ALTER TABLE ... RESTART): explicit identities are rejected inside transactions there
        /// (<see cref="DbUsageException"/>, <see cref="DbUsageRule.ExplicitIdentityInTransaction"/>)
        /// </summary>
        public bool ExplicitIdentityNeedsDdl { get; init; }
        /// <summary>
        /// Schemas exist (SQLite: no, one pseudo schema; Oracle: schema = user)
        /// </summary>
        public bool Schemas { get; init; }
        /// <summary>
        /// Stored routines exist (SQLite: no: DbRoutine is a bind time error, DbDefinitionException)
        /// </summary>
        public bool Routines { get; init; }
        /// <summary>
        /// Column changes need a table rebuild (SQLite: create new table, copy, drop, rename, with foreign keys switched off OUTSIDE the
        /// transaction). The dialect writes the whole rebuild script (DbSqlWriter.StatementEnd between statements), always reported as
        /// FixRebuilds, and the core runs the statements the script marks as outside the transaction separately.
        /// </summary>
        public bool AlterColumnNeedsRebuild { get; init; }
        /// <summary>
        /// The empty string is stored as NULL (Oracle): non nullable strings are normalized losslessly ('' &lt;-&gt; NULL), string? members whose
        /// null and "" must stay different are rejected at bind (<see cref="DbDefinitionException"/>)
        /// </summary>
        public bool EmptyStringIsNull { get; init; }
        /// <summary>
        /// Portable rules this provider can only approximate. Each is a NAMED deviation: logged at Start, the portable test
        /// suite skips exactly these (TestDb.Deviates), 07_Portability.md documents them.
        /// </summary>
        public DbDeviations Deviations { get; init; }

        #endregion//Questions

        /// <summary>
        /// A failed statement ends the transaction: every later statement fails until the rollback, and COMMIT rolls back (PostgreSql:
        /// SQLSTATE 25P02). The session then refuses the commit (DbErrorKind.TransactionAborted) instead of reporting a commit that didn't
        /// happen. A savepoint rolled back after the error clears it (only its part ended).
        /// </summary>
        public bool ErrorEndsTransaction { get; init; }

        /// <summary>
        /// DDL can be rolled back (PostgreSql yes, MySql / MariaDB no: DDL commits implicitly; the layer runs its own DDL on its own session).
        /// </summary>
        public bool TransactionalDdl { get; init; }

        /// <summary>
        /// INSERT ... RETURNING (PostgreSql, MariaDB 10.5+). Else LAST_INSERT_ID() is used.
        /// </summary>
        public bool InsertReturning { get; init; }
        /// <summary>
        /// UPDATE ... RETURNING is available.
        /// </summary>
        public bool UpdateReturning { get; init; }
        /// <summary>
        /// DELETE ... RETURNING is available.
        /// </summary>
        public bool DeleteReturning { get; init; }



        /// <summary>
        /// Native bulk load available (MySql requires local_infile=ON on the server and AllowLoadLocalInfile=true in the connection string).
        /// </summary>
        public bool BulkLoad { get; init; }

        /// <summary>
        /// Declarative partitioning is available at all.
        /// </summary>
        public bool Partitioning { get; init; }
        /// <summary>
        /// Partitions can be placed in their own folders / tablespaces (<c>DbTableOptions.PartitionLocations</c>).
        /// </summary>
        public bool PartitionDataDirectory { get; init; }
        /// <summary>
        /// Max partitions per table (MySql 8192)
        /// </summary>
        public int MaxPartitions { get; init; }
        /// <summary>
        /// PostgreSql DETACH PARTITION CONCURRENTLY (PG14+)
        /// </summary>
        public bool DetachConcurrently { get; init; }

        /// <summary>
        /// A native JSON column type exists (else text).
        /// </summary>
        public bool Json { get; init; }
        /// <summary>
        /// Indices can have descending key parts.
        /// </summary>
        public bool DescendingIndices { get; init; }
        /// <summary>
        /// Indices over expressions are supported.
        /// </summary>
        public bool FunctionalIndices { get; init; }
        /// <summary>
        /// Indices with a WHERE clause are supported.
        /// </summary>
        public bool PartialIndices { get; init; }
        /// <summary>
        /// Indices can carry extra non key (INCLUDE) columns.
        /// </summary>
        public bool IncludeColumns { get; init; }
        /// <summary>
        /// CHECK constraints are enforced.
        /// </summary>
        public bool CheckConstraints { get; init; }
        /// <summary>
        /// MySql 8 ALGORITHM=INSTANT for ADD COLUMN (no table rebuild)
        /// </summary>
        public bool InstantAddColumn { get; init; }
        /// <summary>
        /// ADD COLUMN of a NOT NULL column without a default fills the existing rows with the type's implicit value (MySql, MariaDB: 0, '',
        /// false), see <see cref="DbSchemaPolicy.AddNotNullWithImplicitDefault"/>
        /// </summary>
        public bool AddColumnImplicitDefault { get; init; }
        /// <summary>
        /// Window functions (ROW_NUMBER ...) exist: needed by KeepFirst.
        /// </summary>
        public bool WindowFunctions { get; init; }
        /// <summary>
        /// Common table expressions (WITH) exist.
        /// </summary>
        public bool Cte { get; init; }
        /// <summary>
        /// FOR UPDATE SKIP LOCKED is supported.
        /// </summary>
        public bool SkipLocked { get; init; }
        /// <summary>
        /// ANY_VALUE() exists (MySql 5.7+, PostgreSql 16+); else the dialect picks another aggregate for non grouped columns.
        /// </summary>
        public bool AnyValue { get; init; }
        /// <summary>
        /// A built in collation with Unicode SIMPLE case mapping exists for Sql.Lower / Sql.Upper (PostgreSql 17+ pg_c_utf8); else the
        /// dialect uses its best alternative (PostgreSql 14 - 16: "und-x-icu", full mapping: a listed deviation)
        /// </summary>
        public bool SimpleCaseMapping { get; init; }

        /// <summary>
        /// Max statement size in bytes (MySql max_allowed_packet)
        /// </summary>
        public long MaxStatementBytes { get; init; }

        /// <summary>
        /// Table names are case insensitive (MySql on Windows / lower_case_table_names=1, PostgreSql quoted names are case sensitive)
        /// </summary>
        public bool CaseInsensitiveTableNames { get; init; }

        /// <summary>
        /// The server version the profile was made for (null: an offline default profile). A dialect renders the forms of older servers from
        /// it where they differ (MySql before 8.0: VALUES() upserts, LOCK IN SHARE MODE, no 0900 collations, ...)
        /// </summary>
        public Version ServerVersion { get; init; }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Where generated values (identities) come back from an INSERT.
    /// </summary>
    public enum DbReturning
    {
        /// <summary>
        /// INSERT ... RETURNING / OUTPUT inserted.*
        /// </summary>
        InStatement,
        /// <summary>
        /// LAST_INSERT_ID() / the OK packet's id (MySql)
        /// </summary>
        AfterStatement,
    }

    /// <summary>
    /// The partition kinds a server supports (the layer creates time RANGE partitions only; the others are adopted when they exist).
    /// </summary>
    [Flags]
    public enum DbPartitionKinds
    {
        /// <summary>
        /// None.
        /// </summary>
        None = 0,
        /// <summary>
        /// Ranges of a column (the kind used for time partitioning).
        /// </summary>
        Range = 1,
        /// <summary>
        /// Lists of values.
        /// </summary>
        List = 2,
        /// <summary>
        /// Hash of a column.
        /// </summary>
        Hash = 4,
        /// <summary>
        /// MySql KEY (server side hash of any type)
        /// </summary>
        Key = 8,
        /// <summary>
        /// Partitions of partitions.
        /// </summary>
        SubPartitions = 16,
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Named deviations: portable rules a provider can only approximate (the third tier of the portability rule, 07_Portability.md). A provider
    /// declares them in its capabilities (<see cref="DbCapabilities.Deviations"/>), the database logs them at start, and the portable test suite
    /// skips exactly the assertions a declared deviation covers (TestDb.Deviates). Names are enum members, so an unknown name can't exist.
    /// </summary>
    [Flags]
    public enum DbDeviations
    {
        /// <summary>
        /// No deviation.
        /// </summary>
        None = 0,
        /// <summary>
        /// Division by zero gives NULL instead of an error (MySql SELECT, SQLite)
        /// </summary>
        DivisionByZeroIsNull = 1,
        /// <summary>
        /// Locked mode locks the database, not rows (SQLite)
        /// </summary>
        LockedIsDatabaseLock = 2,
        /// <summary>
        /// Snapshot conflicts are not detected (MySql REPEATABLE READ: later writer wins)
        /// </summary>
        SnapshotWriteConflictsUndetected = 4,
        /// <summary>
        /// Full text linguistics (stemming / stop words / min length) differ
        /// </summary>
        FullTextLinguistics = 8,
        /// <summary>
        /// Decimals are REAL (SQLite): exact up to 15 significant digits (a value with more is a validation error, never rounded silently),
        /// SUM / AVG and arithmetic in SQL compute in double ([DbRoundtrip] stores the exact text instead)
        /// </summary>
        DecimalAsDouble = 16,
        /// <summary>
        /// Case insensitive collations order accented / punctuation characters differently (MySql UCA vs PostgreSql ICU)
        /// </summary>
        CaseInsensitiveOrder = 32,
        /// <summary>
        /// A single row upsert that finds an existing row with IDENTICAL values reports Inserted (MySql: 0 affected rows can't be told apart
        /// from an insert for tables without an identity column)
        /// </summary>
        UpsertUnchangedAmbiguous = 64,
        /// <summary>
        /// Trailing spaces are ignored by = and unique keys ('a' and 'a ' are equal, SQL Server pads every comparison): the portable rule is
        /// "trailing spaces count"
        /// </summary>
        TrailingSpacesIgnored = 128,
        /// <summary>
        /// Guid values sort in another order (SQL Server uniqueidentifier: bytes 10-15 first): ORDER BY / keyset paging on a Guid differs from
        /// MySql BINARY(16) / PostgreSql uuid (big endian byte order)
        /// </summary>
        GuidOrder = 256,
        /// <summary>
        /// A range partitioned table always accepts rows beyond the last range (SQL Server: the last partition is open ended), the portable
        /// rule is "overflow: false rejects them"
        /// </summary>
        OverflowAlwaysOpen = 512,
        /// <summary>
        /// Full text indexes are populated asynchronously (SQL Server): a row written now may not be found by Match yet
        /// </summary>
        FullTextEventuallyConsistent = 1024,
        /// <summary>
        /// A JSON path read as another JSON type than its value is converted instead of being NULL (_docs/09_Json.md): MySql / MariaDB /
        /// SQL Server read the string "42" as the number 42 (MySql also 1.5 as the integer 2, true as 1; [n] on a non array as the value
        /// itself); a string path reads numbers / booleans as their text on every server except SQLite. PostgreSql and SQLite are strict.
        /// </summary>
        JsonLaxScalarTypes = 2048,
        /// <summary>
        /// MySql / MariaDB read the non integer numbers of a JSON document as DOUBLE, SQLite compares a REAL: a decimal path with more than ~15
        /// significant digits loses precision
        /// </summary>
        JsonDecimalAsDouble = 4096,
        /// <summary>
        /// A raw JSON document with a duplicate key keeps the FIRST value on SQL Server (MySql / PostgreSql keep the last); typed documents never
        /// have duplicates
        /// </summary>
        JsonDuplicateKeys = 8192,
        /// <summary>
        /// One writer at a time (SQLite): a transaction (Default, Locked, Serializable) holds the database's write lock from its start, so another
        /// session's write waits for its commit (up to LockWaitSeconds) and reads inside it never see another session's commit; no row locks, no
        /// deadlocks between row locks
        /// </summary>
        SingleWriter = 16384,
    }
}
