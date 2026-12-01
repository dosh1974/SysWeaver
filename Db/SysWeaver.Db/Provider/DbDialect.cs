using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// The per provider SQL "vocabulary".
    /// The core builds statements by walking its own query model and calls the dialect for every provider specific piece.
    /// Rule of thumb: if the core has an "if (provider == ...)" it's a bug, it should be a dialect method or a capability flag.
    ///
    /// All statement methods write into a <see cref="DbSqlWriter"/>, nothing on the statement path returns strings (no temporary strings while
    /// building); <see cref="Quote"/> and <see cref="Placeholder"/> are string conveniences for raw SQL builders and tests.
    /// </summary>
    /// <remarks>
    /// Lifetime: a dialect is IMMUTABLE and bound to one capability profile (<see cref="Caps"/>). The provider creates it
    /// (<c>DbProvider.CreateDialect(caps, p)</c>): first from its declared default profile (so SQL can be rendered offline, in unit tests and before
    /// the server answered), and again from the probed profile when init completed, which replaces <c>DbProvider.Dialect</c>. Each instance has its
    /// own <see cref="Id"/>, so statements rendered by an old profile are never served for the new one.
    /// Thread safety: fully thread safe (no mutable state; the writer passed to each method is the caller's).
    /// Relation: the core builds provider neutral models (<see cref="DbSelectModel"/>, <see cref="DbWriteModel"/>, <see cref="DbExprNode"/>) and the
    /// dialect turns them into text; <see cref="DbStandardDialect"/> is the ready made rendering of standard SQL that MySql and PostgreSql derive
    /// from; <see cref="DbCapabilities"/> answers what the server supports (the core branches on those, never on a provider name);
    /// <see cref="DbProvider"/> owns the connection side. A new provider needs no core change (07_Portability.md).
    /// The methods are for provider authors and the core: application code never calls a dialect directly (use <c>ToSelectSql</c> and friends to see SQL).
    /// </remarks>
    public abstract partial class DbDialect
    {
        #region Whole statements (what a new provider overrides first)

        // The core hands the dialect provider neutral models (DbSelectModel / DbWriteModel, see DbStatementModel.cs) and the dialect renders the
        // whole statement. The default implementations (DbStandardDialect) render standard SQL using the fragment hooks further down
        // (Limit, Lock, UpsertTail ...), which is what MySql and PostgreSql use. A provider whose SQL has another SHAPE (SQL Server: TOP,
        // OFFSET / FETCH, table hints, MERGE; Oracle; SQLite) overrides the statement methods and ignores the fragment hooks it doesn't need.
        // Rule for the core: it never concatenates SQL itself, it only builds models.

        /// <summary>
        /// Render a whole SELECT (also the Exists / Count / Scalar forms) from the model: select list, FROM (partition selection, hints), WHERE,
        /// GROUP BY, HAVING, ORDER BY, paging and lock. Never writes values, only parameter placeholders (see <see cref="Parameter"/>).
        /// </summary>
        public abstract void WriteSelect(ref DbSqlWriter w, DbSelectModel select);
        /// <summary>
        /// Render a whole write (INSERT, INSERT ignore, upsert, UPDATE, DELETE, KeepFirst delete) from the model.
        /// </summary>
        public abstract void WriteWrite(ref DbSqlWriter w, DbWriteModel write);

        /// <summary>
        /// Render an expression node (columns, parameters, operators, functions, sub queries). Nodes are concrete classes with a Kind
        /// (DbExprKind, see DbStatementModel.cs); the default switches on node.Kind, renders the standard forms and calls the hooks below (Divide,
        /// OrderTerm, CastTo, Concat, BoolPredicate, Predicate, Function, InList) for the provider specific ones. A dialect overrides it only for
        /// the node kinds it renders differently and calls base for the rest.
        /// </summary>
        public virtual void WriteExpression(ref DbSqlWriter w, DbExprNode node)
        {
            if (BoolValues || !Adapt(ref w, node, false, 0))
                WriteNode(ref w, node, 0);
        }

        /// <summary>
        /// Render an expression in a PREDICATE position (WHERE, HAVING, ON, a CASE WHEN). The same as <see cref="WriteExpression"/> on servers
        /// with a boolean value type; without one (<see cref="BoolValues"/> false) a bool VALUE there becomes a predicate (<see cref="BoolPredicate"/>).
        /// </summary>
        public virtual void WritePredicate(ref DbSqlWriter w, DbExprNode node)
        {
            if (BoolValues || !Adapt(ref w, node, true, 0))
                WriteNode(ref w, node, 0);
        }

        /// <summary>
        /// True (default: MySql, PostgreSql) when the server has a boolean VALUE type: a predicate can be selected, compared and passed to a function,
        /// a bool column is a predicate. False (SQL Server): the renderer tracks predicate positions (WHERE, HAVING, AND / OR / NOT operands, CASE
        /// WHEN) and value positions (select list, SET, comparison operands, function arguments, THEN / ELSE): a bool value in a predicate position
        /// goes through <see cref="BoolPredicate"/>, a predicate in a value position through <see cref="PredicateValue"/>, bool literals through
        /// <see cref="BoolLiteral"/>.
        /// </summary>
        internal virtual bool BoolValues => true;

        /// <summary>
        /// A bool literal (also the empty IN list): standard TRUE / FALSE; SQL Server 1 / 0 as a value, 1 = 1 / 1 = 0 as a predicate
        /// </summary>
        internal virtual void BoolLiteral(ref DbSqlWriter w, bool value, bool predicate) => w.Append(value ? "TRUE" : "FALSE");

        /// <summary>
        /// A predicate used as a value (selected, compared, a function argument) on a server without a boolean value type: SQL Server
        /// CASE WHEN p THEN 1 WHEN NOT (p) THEN 0 END (NULL stays NULL). Only called when <see cref="BoolValues"/> is false.
        /// </summary>
        internal virtual void PredicateValue(ref DbSqlWriter w, DbExprNode predicate)
        {
            w.Append("CASE WHEN ");
            WriteNode(ref w, predicate, 0);
            w.Append(" THEN 1 WHEN NOT (");
            WriteNode(ref w, predicate, 0);
            w.Append(") THEN 0 END");
        }

        /// <summary>
        /// True when a value function renders a predicate (SQL Server: IS [NOT] DISTINCT FROM of NullSafeEqual): such a call in a value
        /// position goes through <see cref="PredicateValue"/>. Only read when <see cref="BoolValues"/> is false.
        /// </summary>
        internal virtual bool FunctionIsPredicate(DbSqlFunction function) => false;

        /// <summary>
        /// Statement scoped settings around one statement (SQL Server SET LOCK_TIMEOUT 0 for ForUpdateNoWait, reset after). Sent in the same
        /// round trip as the statement; nothing by default.
        /// </summary>
        public virtual void StatementPrologue(ref DbSqlWriter w, DbSelectModel select) { }
        /// <summary>
        /// The counterpart of <see cref="StatementPrologue"/>: statements that run after the statement (restore a statement scoped setting).
        /// Nothing by default.
        /// </summary>
        public virtual void StatementEpilogue(ref DbSqlWriter w, DbSelectModel select) { }

        /// <summary>
        /// Functions live in a schema: an extern [DbFunction] call is rendered schema qualified (default). False (SQLite): functions belong to
        /// the connection, the call is the bare name.
        /// </summary>
        internal virtual bool SchemaFunctions => true;

        /// <summary>
        /// Statements a new connection needs (session settings that the pool keeps or not, see DbCapabilities.PoolKeepsSessionState).
        /// MySql: SET SESSION sql_mode, time_zone ...; PostgreSql: none (startup options); SQL Server: SET XACT_ABORT ON, ANSI settings.
        /// </summary>
        /// <remarks>Must keep savepoints usable: SQL Server SET XACT_ABORT OFF (ON would doom the whole transaction on any error, breaking nested
        /// BeginAsync savepoints); RunAsync rolls back on errors itself.</remarks>
        public abstract void SessionPrologue(ref DbSqlWriter w, DbParams p);

        /// <summary>
        /// True when the connection pool resets the lock wait on reuse (SQL Server sp_reset_connection: LOCK_TIMEOUT back to -1) and the
        /// DbParams default must be sent again by each session (read only when DbCapabilities.PoolKeepsSessionState is false). Default false.
        /// </summary>
        internal virtual bool LockWaitResetByPool => false;

        /// <summary>
        /// Raw SQL that may change session state (the session gets a full reset on dispose): SET / USE / LOCK / PREPARE / CREATE TEMPORARY /
        /// GET_LOCK / pg_advisory_lock ... A dialect adds its server's forms (SQL Server: #temp tables, sp_getapplock) and calls base.
        /// </summary>
        internal virtual bool ChangesSessionState(String text)
        {
            var s = text.AsSpan().TrimStart();
            if (s.StartsWith("/*"))
            {
                var e = s.IndexOf("*/");
                if (e >= 0)
                    s = s.Slice(e + 2).TrimStart();
            }
            return s.StartsWith("SET ", StringComparison.OrdinalIgnoreCase) || s.StartsWith("USE ", StringComparison.OrdinalIgnoreCase) || s.StartsWith("LOCK ", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("PREPARE ", StringComparison.OrdinalIgnoreCase) || s.StartsWith("CREATE TEMPORARY", StringComparison.OrdinalIgnoreCase) || s.StartsWith("CREATE TEMP ", StringComparison.OrdinalIgnoreCase)
                || s.Contains("GET_LOCK", StringComparison.OrdinalIgnoreCase) || s.Contains("pg_advisory_lock", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// How a transaction starts in a mode. The isolation is ALWAYS per transaction, never per session (a pooled connection must not keep a
        /// mode): MySql SET TRANSACTION ISOLATION LEVEL x; START TRANSACTION (Snapshot: START TRANSACTION WITH CONSISTENT SNAPSHOT at REPEATABLE
        /// READ), PostgreSql BEGIN ISOLATION LEVEL x, SQLite BEGIN IMMEDIATE for Locked / Serializable, Oracle SET TRANSACTION as the first statement.
        /// Sent with the first statement of the transaction, never as its own round trip.
        /// </summary>
        public virtual void BeginTransaction(ref DbSqlWriter w, DbTxMode mode) => throw new NotSupportedException(String.Concat(GetType().Name, " has no transaction statements"));

        /// <summary>
        /// Write a session setting change (MySql SET SESSION name = value, PostgreSql SET name = value, SQL Server SET name value). The ONLY way the
        /// core changes session state (DbSession.SetSessionAsync), so the change is recorded and CleanUpAsync can revert it.
        /// </summary>
        public virtual void SetSession(ref DbSqlWriter w, String name, String value) => throw new NotSupportedException(String.Concat(GetType().Name, " has no session settings"));

        /// <summary>
        /// The value of a session setting, the same rule on every provider: null = DEFAULT (the server's default), a plain number (-12, 0.5) as
        /// it is (numeric settings reject quoted values on MySql), anything else as a string literal (never verbatim SQL)
        /// </summary>
        internal void SessionValue(ref DbSqlWriter w, String value)
        {
            if (value == null)
            {
                w.Append("DEFAULT");
                return;
            }
            var number = value.Length > 0;
            var dot = false;
            for (var i = 0; i < value.Length && number; ++i)
            {
                var c = value[i];
                if (c == '.' && !dot && i > 0 && i < value.Length - 1)
                    dot = true;
                else if (!(c >= '0' && c <= '9') && !(c == '-' && i == 0 && value.Length > 1))
                    number = false;
            }
            if (number)
                w.Append(value);
            else
                Literal(ref w, value);
        }

        /// <summary>
        /// Write the session setting of the row lock wait timeout (DbSession.LockWaitSeconds / DbRunOptions.LockWaitSeconds): MySql
        /// SET SESSION innodb_lock_wait_timeout = n, PostgreSql SET lock_timeout = 'ns'. Writes nothing by default (no such setting: the
        /// property is then ignored). Applied through the session settings path (recorded, reverted on dispose).
        /// </summary>
        internal virtual void LockWaitSetting(ref DbSqlWriter w, int seconds)
        {
        }

        /// <summary>
        /// The prefix of an EXPLAIN of a statement (DbSession.ExplainAsync): "EXPLAIN " / "EXPLAIN ANALYZE " by default (MySql and PostgreSql
        /// accept both); a provider may override it for a structured format (MySql FORMAT=JSON, PostgreSql (FORMAT JSON)).
        /// </summary>
        internal virtual void Explain(ref DbSqlWriter w, bool analyze) => w.Append(analyze ? "EXPLAIN ANALYZE " : "EXPLAIN ");

        /// <summary>
        /// The prefix of a plan only EXPLAIN whose result is ONE JSON text (DbTableData's MaxEstimatedRows / MaxPartitionsScanned check):
        /// MySql "EXPLAIN FORMAT=JSON ", PostgreSql "EXPLAIN (FORMAT JSON) ". Never ANALYZE: the statement is planned, not run.
        /// Returns false (nothing written) when the dialect has no JSON plan (the check is then skipped).
        /// </summary>
        internal virtual bool ExplainJson(ref DbSqlWriter w) => false;

        /// <summary>
        /// A plan mode instead of a prefix (SQL Server): the statements that switch it on / off, each sent alone; while it is on, a statement
        /// returns its estimated plan (one row, one text column: XML) instead of running. Null (default) = the dialect has none.
        /// </summary>
        internal virtual (String On, String Off)? PlanMode => null;

        /// <summary>
        /// The statement text with its parameter placeholders replaced by literals of the values: for a <see cref="PlanMode"/> plan only (SQL
        /// Server returns no plan for a parameterized RPC; the planned text never runs). Null when the dialect can't.
        /// </summary>
        internal virtual String InlineValues(String text, Object[] values) => null;

        /// <summary>
        /// A server side time limit INSIDE a select, written right after the SELECT keyword (MySql "/*+ MAX_EXECUTION_TIME(ms) */ ").
        /// Returns false (nothing written) when the dialect has none.
        /// </summary>
        internal virtual bool SelectTimeLimit(ref DbSqlWriter w, int milliseconds) => false;

        /// <summary>
        /// A statement that limits the execution time of the following statements of the CURRENT transaction (PostgreSql
        /// SELECT set_config('statement_timeout', 'ms', true): the SET LOCAL semantics, reverted by COMMIT / ROLLBACK / ROLLBACK TO SAVEPOINT;
        /// a SELECT, so it doesn't mark the session for a full reset the way raw SET text does). Returns false (nothing written) when the dialect
        /// has none.
        /// </summary>
        internal virtual bool LocalTimeLimit(ref DbSqlWriter w, int milliseconds) => false;

        /// <summary>
        /// One round trip batches (DbBatch): the statement sent after every write of a batch to read its affected rows and generated id (one row,
        /// two columns), because the connector reports neither per batch command (MySql: SELECT ROW_COUNT(), LAST_INSERT_ID()). Null = the
        /// dialect doesn't batch: the statements run one by one.
        /// </summary>
        internal virtual String BatchProbe => null;

        /// <summary>
        /// The probe of several writes in one batch without a result set per write (null = <see cref="BatchProbe"/> after each)
        /// </summary>
        internal virtual DbBatchCollect BatchCollect => null;

        /// <summary>
        /// True when the ids a session generates strictly increase (row to row, statement to statement) and <see cref="BatchProbe"/> reports the
        /// FIRST id of a multi row INSERT: identities of multi row inserts can then be proven from the first ids of consecutive statements
        /// without DbCapabilities.IdentityContiguous (DbSession.ProvenIds.cs). Default false.
        /// </summary>
        internal virtual bool ProvesIdentities => false;

        /// <summary>
        /// The provider's read of a non NULL text column through a <see cref="DbTextCache"/> (repeating values without a string per row):
        /// a static <c>String Read(DbDataReader r, int ordinal, DbTextCache cache)</c> that falls back to <c>GetString</c> for any other reader
        /// or column kind. Null (default) = text columns are read with <c>GetFieldValue&lt;String&gt;</c>.
        /// </summary>
        internal virtual System.Reflection.MethodInfo TextRead => null;

        /// <summary>
        /// The provider's read of a non NULL binary column as an array the caller owns, where <c>GetFieldValue&lt;byte[]&gt;</c> copies more than once: a
        /// static <c>byte[] Read(DbDataReader r, int ordinal)</c>. Null (default) = GetFieldValue, codecs read into a buffer of the thread.
        /// </summary>
        internal virtual System.Reflection.MethodInfo BytesRead => null;

        /// <summary>
        /// The provider's read of a non NULL JSON column from its UTF-8 bytes (no string per document): a static generic
        /// <c>T Read&lt;T&gt;(DbDataReader r, int ordinal, IDbUtf8Read&lt;T&gt; conv)</c> that falls back to <c>conv.FromText(r.GetString(ordinal))</c> for any other
        /// reader or column kind. Null (default) = the converter gets the string.
        /// </summary>
        internal virtual System.Reflection.MethodInfo Utf8Read => null;

        Func<System.Data.Common.DbDataReader, int, DbTextCache, String> TheTextReader;

        /// <summary>
        /// <see cref="TextRead"/> as a delegate (null = none)
        /// </summary>
        internal Func<System.Data.Common.DbDataReader, int, DbTextCache, String> TextReader
            => TheTextReader ?? (TextRead is { } m ? TheTextReader = m.CreateDelegate<Func<System.Data.Common.DbDataReader, int, DbTextCache, String>>() : null);

        /// <summary>
        /// True when every typed getter of this reader (GetInt32 ... GetString, GetFieldValue&lt;T&gt;, <see cref="TextRead"/>) THROWS on a NULL
        /// value instead of returning a default: the compiled row readers then skip IsDBNull for the columns adoption found NOT NULL
        /// and fall back to the checked read when one throws. Default false (the fake reader returns defaults).
        /// </summary>
        internal virtual bool NullReadThrows(System.Data.Common.DbDataReader r) => false;

        /// <summary>
        /// True when the connector reports the affected rows per batch command (DbBatchCommand.RecordsAffected, Npgsql) and a batch stops at
        /// the first failing command: bulk chunks are then pipelined in one DbBatch without a probe (PostgreSql unnest chunks, RETURNING read
        /// per command). False (default): only dialects with a <see cref="BatchProbe"/> pipeline bulk chunks.
        /// </summary>
        internal virtual bool BatchAffected => false;

        /// <summary>
        /// Around writes with explicit identity values: before (SQL Server SET IDENTITY_INSERT t ON, one table per session: recorded as
        /// DbSessionChanges.IdentityInsert and turned OFF by CleanUpAsync even after a failure) and after (PostgreSql setval(...), SQL Server
        /// IDENTITY_INSERT OFF). MySql: nothing.
        /// </summary>
        public abstract void ExplicitIdentity(ref DbSqlWriter w, DbTableDef table, bool before);

        /// <summary>
        /// Savepoint statements (MySql / PostgreSql: SAVEPOINT / RELEASE SAVEPOINT / ROLLBACK TO SAVEPOINT; SQL Server: SAVE TRANSACTION,
        /// no release, ROLLBACK TRANSACTION name)
        /// </summary>
        public abstract void Savepoint(ref DbSqlWriter w, String name, DbSavepointOp op);

        /// <summary>
        /// The end of a ROOT transaction begun in a mode: MySql / PostgreSql COMMIT / ROLLBACK (default). SQL Server: the isolation level is
        /// SESSION scoped there (restored after a non default mode), and after a deadlock / severe error the server has rolled back already
        /// (IF @@TRANCOUNT > 0 ROLLBACK). An EMPTY text (a savepoint release on SQL Server) is not sent at all.
        /// </summary>
        public virtual void EndTransaction(ref DbSqlWriter w, bool commit, DbTxMode mode) => w.Append(commit ? "COMMIT" : "ROLLBACK");

        /// <summary>
        /// True (SQL Server) when a batch keeps executing the commands after a failed one (one RPC per command, XACT_ABORT OFF) and a batch
        /// command can't begin or end a transaction (an RPC must leave @@TRANCOUNT as it found it: error 266). Then BEGIN and COMMIT are sent
        /// on their own, and several writes are pipelined only inside the batch's OWN transaction (a failure rolls all of it back, so the
        /// commands that ran after the failed one never commit); inside a caller's transaction they run statement by statement.
        /// Default false (MySql probes, NpgsqlBatch stops at the first failure and carries BEGIN / COMMIT).
        /// </summary>
        internal virtual bool BatchContinuesAfterError => false;

        /// <summary>
        /// The rows from which DbBulkStrategy.Auto prefers the native loader (when DbWriteOptions.NativeThreshold is 0): the break even point
        /// of the provider's loader vs its multi row statements. Default 20000.
        /// </summary>
        internal virtual int NativeBulkThreshold => 20000;

        /// <summary>
        /// Inserts with identities, insert ignores and upserts of at least this many rows go through a temporary table (DbSession.Staged.cs), 0 = never
        /// </summary>
        internal virtual int StagedWriteRows => 0;

        /// <summary>
        /// The stage table, quoted
        /// </summary>
        internal virtual String StageName => null;

        /// <summary>
        /// (Re)create the empty stage table with the columns of the rows and their position (an int column named sw_rn)
        /// </summary>
        internal virtual String StageCreate(DbTableDef table, in DbColumnSet columns) => throw new NotSupportedException();

        internal virtual String StageClear => null;

        internal virtual String StageDrop => null;

        /// <summary>
        /// Parameters of one chunk statement of a bulk write (0 = as many as the server allows, DbCapabilities.MaxParameters): for servers whose
        /// execution time grows faster than the parameters
        /// </summary>
        internal virtual int ChunkParameters => 0;

        /// <summary>
        /// The paging tail of a select the core writes as raw text (DbDynTable), with a marker per value: standard " LIMIT m" and " OFFSET m"
        /// when skip (returns false: the limit value is bound first). SQL Server: " ORDER BY (SELECT NULL)" when not ordered, then
        /// " OFFSET m ROWS FETCH NEXT m ROWS ONLY" (returns true: the skip value is bound first, 0 when !skip).
        /// </summary>
        internal virtual bool RawPaging(ref DbSqlWriter w, bool ordered, bool skip, char marker)
        {
            w.Append(" LIMIT ");
            w.Append(marker);
            if (skip)
            {
                w.Append(" OFFSET ");
                w.Append(marker);
            }
            return false;
        }

        /// <summary>
        /// Rename a table in its schema (a [DbRenamedFrom] fix): standard / MySql 8+ / PostgreSql ALTER TABLE a RENAME TO b; SQL Server EXEC sp_rename
        /// </summary>
        public virtual void RenameTable(ref DbSqlWriter w, DbTableRef from, DbTableRef to)
        {
            w.Append("ALTER TABLE ");
            w.Table(from);
            w.Append(" RENAME TO ");
            QuoteIdentifier(ref w, to.Name.AsSpan());
        }

        /// <summary>
        /// Rename a column (a [DbRenamedFrom] fix, metadata only): standard ALTER TABLE t RENAME COLUMN a TO b; SQL Server EXEC sp_rename
        /// </summary>
        public virtual void RenameColumn(ref DbSqlWriter w, DbTableRef table, String from, String to)
        {
            w.Append("ALTER TABLE ");
            w.Table(table);
            w.Append(" RENAME COLUMN ");
            QuoteIdentifier(ref w, from.AsSpan());
            w.Append(" TO ");
            QuoteIdentifier(ref w, to.AsSpan());
        }

        /// <summary>
        /// Rename a column knowing its current definition (actual, as the catalog reports it): the form of a server without RENAME COLUMN
        /// (MySql 5.7: CHANGE COLUMN with the unchanged definition). Writing nothing means "no fix": the member stays adopted onto the old column.
        /// </summary>
        public virtual void RenameColumn(ref DbSqlWriter w, DbTableRef table, String from, String to, DbColumnInfo actual) => RenameColumn(ref w, table, from, to);

        /// <summary>
        /// The order the SERVER sorts keys in (bulk writes are sorted in key order for deadlock avoidance, and must match the index order:
        /// SQL Server uniqueidentifier and collations sort differently from .NET)
        /// </summary>
        public abstract IComparer<T> KeyComparer<T>(in DbColumnType type);

        /// <summary>
        /// DDL as a list of statements (SQL Server: CREATE SCHEMA / VIEW / PROCEDURE must each be alone in a batch, no IF NOT EXISTS: the
        /// dialect emits the existence checks itself)
        /// </summary>
        public virtual bool DdlNeedsSeparateBatches => false;

        #endregion//Whole statements

        /// <summary>
        /// For derived dialects. The profile is kept for the life of the instance (a dialect never changes its mind).
        /// </summary>
        /// <param name="caps">The capability profile this dialect renders for (a provider's default profile, or the probed server)</param>
        protected DbDialect(DbCapabilities caps)
        {
            Caps = caps;
            Id = System.Threading.Interlocked.Increment(ref NextId);
        }

        static int NextId;

        /// <summary>
        /// The capability profile this dialect renders for
        /// </summary>
        public readonly DbCapabilities Caps;

        /// <summary>
        /// A process unique id of this INSTANCE (not of the provider type): the first part of the statement cache key. Two dialects of the same
        /// provider with different capability profiles (ex: a probed server and DbFake with IdentityContiguous = false) render different text
        /// and must never share a cached statement, which a provider name could not tell apart.
        /// </summary>
        public int Id { get; }

        /// <summary>
        /// How the SERVER compares identifiers (table names, DbFakeScript.When(table, kind)): MySql with lower_case_table_names = 1 and SQL Server
        /// are case insensitive, PostgreSql (quoted names) is exact. Created from the probed settings, so it matches the server's behaviour.
        /// </summary>
        public abstract StringComparer IdentifierComparer { get; }

        #region Identifiers and literals

        /// <summary>
        /// Write a quoted identifier, MySql: `a``b`, PostgreSql: "a""b"
        /// </summary>
        public abstract void QuoteIdentifier(ref DbSqlWriter w, ReadOnlySpan<char> name);

        /// <summary>
        /// Validate an identifier from code / config (table names are often computed at runtime: "Room_" + roomName).
        /// Rejects empty, too long (silent truncation on PostgreSql would be a disaster), control chars, and (by default) anything outside [A-Za-z0-9_$-].
        /// Throws <see cref="DbDefinitionException"/> with a clear message (what names the kind of identifier).
        /// </summary>
        public abstract void ValidateIdentifier(String name, String what);

        /// <summary>
        /// Apply the naming convention (AsIs, Lower, SnakeCase).
        /// Default is AsIs on all providers: names exactly as in code (no translation, no surprises, same names on MySql and PostgreSql).
        /// PostgreSql folds UNQUOTED names to lower case, so AsIs names are always quoted (the interpolated SQL handler does it for you). SnakeCase is opt in.
        /// </summary>
        public abstract String ApplyNaming(String codeName, DbNaming naming);

        /// <summary>
        /// Write the placeholder for parameter n (MySql "@p{n}", PostgreSql "${n+1}"). The ONE way to write a placeholder (DbSqlWriter has no
        /// Parameter()): the index comes from the statement's single parameter counter (owned by DbShapeBuilder / the expression translator,
        /// shared with sub queries), so indices are 0..n-1 without gaps and every one is set before execution.
        /// </summary>
        public abstract void Parameter(ref DbSqlWriter w, int index);

        /// <summary>
        /// The quoted identifier as a string (MySql `a``b`, PostgreSql "a""b"), the same text <see cref="QuoteIdentifier"/> writes. For raw
        /// SQL builders and tests: the statement path writes into a DbSqlWriter and never allocates this string. Not validated (use
        /// <see cref="ValidateIdentifier"/> for names from config / user input).
        /// </summary>
        public virtual String Quote(String identifier) => QuoteText(identifier);

        /// <summary>
        /// The placeholder of parameter index as a string (MySql "@p0", PostgreSql "$1"), the same text <see cref="Parameter"/> writes. For raw
        /// SQL builders and tests (expected SQL); the statement path writes placeholders through Parameter only.
        /// </summary>
        public virtual String Placeholder(int index) => PlaceholderText(index);

        /// <summary>
        /// Write a value as a literal. Used ONLY for: shape constants (NULL, TRUE, a LIMIT that is part of the shape: DbLiteralNode), DDL
        /// (defaults, partition bounds), the MySql Statements bulk strategy's VALUES, and debug output (DbSql.ToDebugString). NEVER for query
        /// values: those are always parameters (a value rendered as a literal would also split the statement cache per value).
        /// </summary>
        public abstract void Literal<T>(ref DbSqlWriter w, T value);

        /// <summary>
        /// Escape EVERY LIKE meta character in a value with the portable escape character, the backslash: % _ \ [ ] are prefixed with \ (golden
        /// SQL tests: "`Name` LIKE @p0" with the value "50\%%").
        /// The portable LIKE pattern rule (every provider): % and _ are the wildcards, \ escapes the next character, [ and ] are reserved (write
        /// \[ and \]: a character class on SQL Server, a plain bracket elsewhere). MySql / PostgreSql use \ as their default escape; SQL Server
        /// has none and appends <see cref="LikeEscapeClause"/>. The value is always a PARAMETER, never a literal, so the backslash never appears
        /// in a string literal (no sql_mode / standard_conforming_strings dependency).
        /// </summary>
        public virtual String EscapeLike(String value) => EscapeLikeDefault(value);

        /// <summary>
        /// Appended after every LIKE pattern the core renders (null: the server's default escape is the backslash, MySql / PostgreSql).
        /// SQL Server: " ESCAPE '\'". Dialects that render LIKE in their own Predicate hook append it there too.
        /// </summary>
        internal virtual String LikeEscapeClause => null;

        #endregion//Identifiers and literals

        #region Types

        /// <summary>
        /// Map a provider neutral type to the SQL type, ex: String(64, Ascii) -> "VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin"
        /// </summary>
        public abstract void ColumnType(ref DbSqlWriter w, in DbColumnType type);

        /// <summary>
        /// Refine the default mapping of a member for this provider (ex: Guid -> BINARY(16) on MySql, uuid on PostgreSql;
        /// DateTime -> DATETIME(6) on MySql, timestamptz(6) on PostgreSql (UTC instants); UInt64 -> BIGINT UNSIGNED on MySql, NUMERIC(20) on
        /// PostgreSql; TimeSpan -> BIGINT ticks on both; byte[] -> LONGBLOB / bytea, VARBINARY(n) on MySql only with [DbLength(n)]).
        /// </summary>
        public abstract DbColumnType MapType(Type clrType, in DbColumnType wanted);

        /// <summary>
        /// The column type of a [DbRoundtrip] member: a type of this server that gives back every value of the member type (wanted = the
        /// default mapping, returned for types that round trip anyway). Default: decimal -> DECIMAL(57,28), DateTime / DateTimeOffset /
        /// TimeOnly -> BIGINT ticks, char -> its UTF-16 code unit (INT). The result goes through <see cref="MapType"/> like any type.
        /// </summary>
        public virtual DbColumnType RoundtripType(Type clrType, in DbColumnType wanted) => DbRoundtrip.Default(clrType, wanted);

        #region Routines (DbRoutine, ensured by EnsureAsync)

        /// <summary>
        /// A text literal of this dialect as a string
        /// </summary>
        internal String TextLiteral(String value)
        {
            var w = new DbSqlWriter(this, value.Length + 8);
            try
            {
                Literal(ref w, value);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// A query for a code owned routine: one row per routine with that name in the schema (or, where an unqualified CREATE puts it elsewhere,
        /// the session's current schema), the configured schema first: (schema, "FUNCTION" / "PROCEDURE", the marker comment or NULL)
        /// </summary>
        internal virtual String RoutineLookup(String schema, String name) => throw new NotSupportedException(String.Concat(GetType().Name, " has no stored routines"));

        /// <summary>
        /// The statement that stores the body hash marker on a routine (kind: "FUNCTION" / "PROCEDURE")
        /// </summary>
        internal virtual String RoutineMark(String schema, String name, String kind, String marker) => throw new NotSupportedException(String.Concat(GetType().Name, " has no stored routines"));

        /// <summary>
        /// The statement that drops a routine (kind: "FUNCTION" / "PROCEDURE"), before it is created again with a changed body
        /// </summary>
        internal virtual String RoutineDrop(String schema, String name, String kind) => String.Concat("DROP ", kind, " ", Quote(schema), ".", Quote(name));

        #endregion//Routines

        /// <summary>
        /// The converter needed between the member type and what the connector reads / writes natively (null = none).
        /// Ex: MySql UInt64 is read with GetFieldValue&lt;ulong&gt; (GetInt64 would wrap values above long.MaxValue), PostgreSql UInt64 via decimal.
        /// Returns null when no conversion is needed (the connector reads / writes the member type natively).
        /// </summary>
        public abstract IDbValueConverter GetConverter(Type clrType, in DbColumnType type);

        #endregion//Types

        #region Statements

        // Fragment hooks take PARAMETER INDICES (allocated by the core in the model, see DbSelectModel.LimitParameter), never values: the text
        // of a statement never depends on a value, so one cached statement serves every value. Statements (INSERT / UPDATE / DELETE / upsert)
        // are rendered whole by WriteWrite from DbWriteModel, there is no INSERT fragment hook.

        /// <summary>
        /// LIMIT / OFFSET with parameter placeholders: "LIMIT @p3 OFFSET @p4" (MySql / PostgreSql). OFFSET without LIMIT differs: MySql needs
        /// LIMIT 18446744073709551615 OFFSET @p4.
        /// </summary>
        /// <remarks>Fragment hook of the standard rendering. Dialects that override WriteSelect may not use it.</remarks>
        public virtual void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter) => throw new NotSupportedException("Fragment hook of DbStandardDialect, not used by this dialect");

        /// <summary>
        /// Write the list part of "x IN (...)" for count values starting at parameter firstParameter: "IN (@p2, @p3, ...)" (MySql, bucketed),
        /// "= ANY($3)" (PostgreSql, one array parameter: count is 1), "IN (SELECT v FROM JSON_TABLE(...))" (MySql above 1024 values).
        /// not: NOT IN / &lt;&gt; ALL.
        /// </summary>
        public virtual void InList(ref DbSqlWriter w, int firstParameter, int count, bool not) => throw new NotSupportedException("Fragment hook of DbStandardDialect, not used by this dialect");

        /// <summary>
        /// The number of parameters an IN list of count values occupies (typed queries and raw SQL collection holes use the same bucketing, so
        /// statement texts are bounded and shared): MySql rounds up to a power of two, up to 1024 (the last value is repeated as padding, above
        /// that the JSON_TABLE form takes ONE parameter); PostgreSql always 1 (one array parameter). 0 values: 0 (the predicate renders as FALSE).
        /// Called once per statement shape on a cache miss, the cached statement keeps the result.
        /// </summary>
        public abstract int InBucket(int count);

        /// <summary>
        /// The upsert tail: MySql "AS new ON DUPLICATE KEY UPDATE ..." (or VALUES() on MariaDB), PostgreSql "ON CONFLICT (pk) DO UPDATE SET ...".
        /// Merge semantics come from <see cref="DbMergeOp"/> per column (or the per call override).
        /// </summary>
        public virtual void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges) => throw new NotSupportedException("Fragment hook of DbStandardDialect, not used by this dialect");

        /// <summary>
        /// Write a merge expression for a column, ex Add: "`c` = `c` + new.`c`" / "c = t.c + EXCLUDED.c"
        /// </summary>
        public abstract void MergeExpression(ref DbSqlWriter w, in DbMergeColumn merge);

        /// <summary>
        /// Write the aggregate used for a merge op in an aggregating select (Add -> SUM, Max -> MAX, Set -> ANY_VALUE / MIN on PG ...)
        /// </summary>
        public abstract void MergeAggregate(ref DbSqlWriter w, in DbMergeColumn merge);

        /// <summary>
        /// How the generated identity is returned: RETURNING col (PostgreSql / MariaDB) or "; SELECT LAST_INSERT_ID()" / MySqlCommand.LastInsertedId
        /// </summary>
        public virtual DbIdentityStrategy IdentityStrategy => throw new NotSupportedException("Fragment hook of DbStandardDialect");

        /// <summary>
        /// A single row upsert reports inserted / updated through an extra RETURNING column: the SQL expression that is true for an inserted
        /// row (PostgreSql "(xmax = 0)"), null = the affected row count tells (MySql: 1 inserted, 2 updated). DbUpsertResult is the same either way.
        /// </summary>
        internal virtual String UpsertInsertedFlag => null;

        /// <summary>
        /// Rewrites the query text of Sql.Match / Sql.MatchRank (the portable grammar, <see cref="DbFullTextQuery"/>) to the server's own syntax
        /// when the parameter is evaluated; null = the text is passed as it is. index: the searched index (null = not known, TableData).
        /// </summary>
        internal virtual Func<String, String> FullTextRewrite(DbIndexDef index) => null;

        /// <summary>
        /// The query text of DbSqlFunction.MatchPrefixes (every word required, as a prefix). Default: MySql boolean mode "+w1* +w2*"
        /// </summary>
        internal virtual String PrefixSearchQuery(IReadOnlyList<String> words)
        {
            var parts = new String[words.Count];
            for (var i = 0; i < parts.Length; ++i)
                parts[i] = String.Concat("+", words[i], "*");
            return String.Join(" ", parts);
        }

        /// <summary>
        /// Row locking suffix: "FOR UPDATE", "FOR UPDATE SKIP LOCKED", "FOR SHARE"
        /// </summary>
        public virtual void Lock(ref DbSqlWriter w, DbLockMode mode) => throw new NotSupportedException("Fragment hook of DbStandardDialect, not used by this dialect");

        /// <summary>
        /// Write a call to a Sql.* marker function (Sql.Count, Sql.Max, Sql.Now, Sql.Year...)
        /// Called by the expression translator, args are written through the callback.
        /// Returns false if the function isn't supported (the translator throws <see cref="DbTranslationException"/> with the expression text and a hint).
        /// </summary>
        public abstract bool Function(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg);

        // Expression semantics that differ between servers: the translator never writes these operators itself, so the same C# gives the
        // same result everywhere (C# semantics win where they exist).

        /// <summary>
        /// a / b with C# semantics: integer operands truncate (MySql: a DIV b, PostgreSql: a / b), decimals / doubles divide (MySql: a / b,
        /// PostgreSql: a::numeric / b). Division by zero is the one documented difference: PostgreSql raises an error, MySql returns NULL in a
        /// SELECT (an error in writes under strict mode). Not emulated: guard the divisor in code (Sql.If(b == 0, ..., a / b)).
        /// </summary>
        public abstract void Divide(ref DbSqlWriter w, in DbExprArg a, in DbExprArg b, bool integer, DbExprWriter writeArg);

        /// <summary>
        /// One ORDER BY term: the term, DESC when descending. NULLs sort where the server puts them (MySql / SQL Server: first ascending, PostgreSql:
        /// last ascending; a behaviour difference, _docs/07_Portability.md). MySql: `c` / `c` DESC, PostgreSql: "c" / "c" DESC.
        /// </summary>
        public abstract void OrderTerm(ref DbSqlWriter w, in DbExprArg term, bool descending, DbExprWriter writeArg);

        /// <summary>
        /// CAST to a column type. MySql CAST only knows SIGNED / UNSIGNED / DECIMAL(p,s) / DOUBLE / CHAR / BINARY / DATE / DATETIME(n) / JSON,
        /// so BIGINT becomes SIGNED, DECIMAL always gets its precision (a bare DECIMAL is (10,0)). PostgreSql: x::type.
        /// </summary>
        public abstract void CastTo(ref DbSqlWriter w, in DbExprArg value, in DbColumnType type, DbExprWriter writeArg);

        /// <summary>
        /// String concatenation with C# semantics (null = empty, separators kept): every part wrapped in COALESCE(part, ''):
        /// MySql CONCAT(COALESCE(a, ''), ' ', COALESCE(b, '')) (never CONCAT_WS: it drops the separator next to a NULL), PostgreSql
        /// COALESCE(a, '') || ' ' || COALESCE(b, ''), SQL Server CONCAT (treats NULL as '' already). y.First + " " + y.Last = " Smith" everywhere.
        /// </summary>
        public abstract void Concat(ref DbSqlWriter w, ReadOnlySpan<DbExprArg> parts, DbExprWriter writeArg);

        /// <summary>
        /// A bare bool member / expression used as a predicate (x => x.Enabled): MySql / PostgreSql `Enabled`, SQL Server [Enabled] = 1
        /// </summary>
        public abstract void BoolPredicate(ref DbSqlWriter w, in DbExprArg value, bool negate, DbExprWriter writeArg);

        /// <summary>
        /// Predicate style functions (full text match, regex, LIKE): separate from value functions, because some servers only have them as
        /// predicates (SQL Server CONTAINS / FREETEXT). Returns false if unsupported (the translator throws <see cref="DbTranslationException"/>
        /// naming the provider).
        /// </summary>
        public abstract bool Predicate(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg);


        /// <summary>
        /// Prefix used to tag statements with their origin, ex: "/* UserManagerService.cs:1078 */ " (shown in processlist / pg_stat_activity / slow logs)
        /// </summary>
        public virtual void Tag(ref DbSqlWriter w, String file, int line) => TagDefault(ref w, file, line);

        /// <summary>
        /// Partition selection for a query (MySql "PARTITION (p1, p2)" after the table name, PostgreSql: the child table name is used instead,
        /// SQL Server: a derived table with a range predicate on the partition column, from def). def: the table definition (null when the core
        /// doesn't know it: a dialect that needs it throws).
        /// </summary>
        public virtual void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions) => throw new NotSupportedException("Fragment hook of DbStandardDialect, not used by this dialect");

        #endregion//Statements

        #region DDL

        // DDL is only ever written for what the schema policy allows (see DbSchemaPolicy): creating missing things is the default, everything
        // that changes an existing table is opt in and reported as a script first.

        /// <summary>
        /// CREATE SCHEMA (MySql: CREATE DATABASE) [IF NOT EXISTS].
        /// </summary>
        public abstract void CreateSchema(ref DbSqlWriter w, String schema, bool ifNotExists);
        /// <summary>
        /// CREATE TABLE with columns, keys, indices, table options and partitioning. Used for tables the catalog reported MISSING only.
        /// </summary>
        public abstract void CreateTable(ref DbSqlWriter w, DbTableDef table, bool ifNotExists);
        /// <summary>
        /// DROP TABLE. Never issued by ensure or maintenance; exists for tests and explicit tools.
        /// </summary>
        public abstract void DropTable(ref DbSqlWriter w, DbTableRef table, bool ifExists);
        /// <summary>
        /// ALTER TABLE ... ADD COLUMN (policy: AddColumns).
        /// </summary>
        public abstract void AddColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column);
        /// <summary>
        /// ALTER TABLE ... MODIFY / ALTER COLUMN to the wanted definition (policy: WidenColumns / AlterColumns). The actual column is passed so the
        /// dialect can keep what is not being changed (charset, default).
        /// </summary>
        public abstract void AlterColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column, DbColumnInfo actual);
        /// <summary>
        /// ALTER TABLE ... DROP COLUMN (policy: DropColumns, off by default).
        /// </summary>
        public abstract void DropColumn(ref DbSqlWriter w, DbTableDef table, String column);
        /// <summary>
        /// CREATE INDEX (policy: AddIndices / FixIndices).
        /// </summary>
        public abstract void CreateIndex(ref DbSqlWriter w, DbTableDef table, DbIndexDef index);
        /// <summary>
        /// DROP INDEX (policy: DropIndices, off by default).
        /// </summary>
        public abstract void DropIndex(ref DbSqlWriter w, DbTableDef table, String index);
        /// <summary>
        /// Replace the primary key (policy: FixPrimaryKey, off by default: a rebuild of the whole table).
        /// </summary>
        public abstract void ReplacePrimaryKey(ref DbSqlWriter w, DbTableDef table);

        /// <summary>
        /// Table options (MySql: ENGINE, ROW_FORMAT, COMPRESSION, KEY_BLOCK_SIZE, COMMENT; PostgreSql: WITH (fillfactor=..), COMMENT ON TABLE)
        /// </summary>
        public abstract void AlterTableOptions(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbOptionDiff> changes);

        /// <summary>
        /// Write the statements to partition / repartition a table, or to apply a partition maintenance plan.
        /// MySql: one ALTER TABLE ... (PARTITION BY / ADD PARTITION / DROP PARTITION / REORGANIZE PARTITION).
        /// PostgreSql: multiple statements (CREATE TABLE ... PARTITION OF ..., ALTER TABLE ... DETACH PARTITION [CONCURRENTLY], DROP TABLE).
        /// </summary>
        public abstract void Partition(ref DbSqlWriter w, DbTableDef table, DbPartitionPlan plan);

        /// <summary>
        /// True when CREATE TABLE renders key / hash partitioning (DbPartitioning.ByKey): MySql / MariaDB KEY, PostgreSql HASH.
        /// Other dialects create such tables unpartitioned (the definition drops the partitioning and the creation logs a warning).
        /// </summary>
        public virtual bool KeyPartitioning => false;

        /// <summary>
        /// The database wide partition locations used when a table has no DbTableOptions.PartitionLocations (MySqlDbParams.Partitions,
        /// PostgreSqlDbParams.Tablespaces, MsSqlDbParams.Filegroups), null = none. ByKey with Count 0 makes one partition per location.
        /// </summary>
        public virtual IReadOnlyList<String> DefaultPartitionLocations => null;

        /// <summary>
        /// Maintenance (MySql OPTIMIZE TABLE / ANALYZE TABLE, PostgreSql VACUUM (ANALYZE) - not allowed in a transaction)
        /// </summary>
        public abstract void Maintenance(ref DbSqlWriter w, DbTableRef table, DbMaintenance op);

        #endregion//DDL
    }

    /// <summary>
    /// How code names become identifiers.
    /// </summary>
    public enum DbNaming
    {
        /// <summary>
        /// Exactly as in code (the default on every provider, always quoted).
        /// </summary>
        AsIs,
        /// <summary>
        /// Lower case.
        /// </summary>
        Lower,
        /// <summary>
        /// snake_case (opt in).
        /// </summary>
        SnakeCase,
    }

    /// <summary>
    /// How a generated identity value comes back from an INSERT.
    /// </summary>
    public enum DbIdentityStrategy
    {
        /// <summary>
        /// In the result of the statement (RETURNING / OUTPUT): PostgreSql, MariaDB, SQL Server.
        /// </summary>
        Returning,
        /// <summary>
        /// The connector reports the last generated id (MySql).
        /// </summary>
        LastInsertId,
    }

    /// <summary>
    /// Row locking of a select (needs a transaction).
    /// </summary>
    public enum DbLockMode
    {
        /// <summary>
        /// No lock.
        /// </summary>
        None,
        /// <summary>
        /// FOR UPDATE: the rows are reserved until the transaction ends.
        /// </summary>
        ForUpdate,
        /// <summary>
        /// FOR UPDATE SKIP LOCKED: rows locked by others are left out (work queues).
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no row locks: nothing is skipped, a writer waits for the database lock")]
        ForUpdateSkipLocked,
        /// <summary>
        /// FOR UPDATE NOWAIT: fail at once instead of waiting when a row is locked.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no row locks: waits up to the lock wait for the database lock instead of failing at once")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "a lock timeout of the session, not of the statement")]
        ForUpdateNoWait,
        /// <summary>
        /// FOR SHARE: others may read and share-lock the rows, nobody may change them.
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no row locks: a plain read")]
        [DbSupport(DbTargets.Oracle, DbSupportLevel.None, "no shared row locks")]
        ForShare,
    }

    /// <summary>
    /// The savepoint statement to write (nested <c>BeginAsync</c> = savepoint).
    /// </summary>
    public enum DbSavepointOp
    {
        /// <summary>
        /// Create the savepoint.
        /// </summary>
        Create,
        /// <summary>
        /// Release (forget) the savepoint after the nested transaction committed.
        /// </summary>
        Release,
        /// <summary>
        /// Roll back to the savepoint.
        /// </summary>
        Rollback,
    }

    /// <summary>
    /// Maintenance INTENTS, the dialect picks the statement: Optimize = OPTIMIZE TABLE / VACUUM / ALTER INDEX ALL ... REBUILD,
    /// Analyze = ANALYZE TABLE / ANALYZE / UPDATE STATISTICS
    /// </summary>
    public enum DbMaintenance
    {
        Optimize,
        Analyze,
    }

    /// <summary>
    /// One column in an upsert / merge
    /// </summary>
    public readonly record struct DbMergeColumn(DbColumnDef Column, DbMergeOp Op, DbColumnDef Compare);
}
