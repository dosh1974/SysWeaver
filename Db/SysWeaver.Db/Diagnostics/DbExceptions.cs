using System;
using System.Linq.Expressions;

namespace SysWeaver.Db
{
    /// <summary>
    /// The base of every exception the library throws on its own (one hierarchy, see 14_Contributing.md).
    /// Portable code catches DbException and tests <see cref="Kind"/>; the derived type tells WHICH phase failed:
    /// - <see cref="DbStatementException"/>: the server (or the fake) reported an error, or a write was rejected on a read only db (Kind ReadOnly),
    /// - <see cref="DbTranslationException"/>: an expression / order / column name can't be translated,
    /// - <see cref="DbDefinitionException"/>: an invalid row type / table definition, at bind (Table&lt;T&gt;, As&lt;T&gt;, first use),
    /// - <see cref="DbUsageException"/>: a call rule was broken before anything was sent (<see cref="DbUsageRule"/>),
    /// - <see cref="DbValidationException"/>: a value can't be written (checked before sending),
    /// - <see cref="DbSchemaException"/>: ensure failed (the report says why),
    /// - <see cref="DbConcurrencyException"/>: a [DbVersion] check failed.
    /// Argument checks of the API itself (ArgumentNullException, ArgumentOutOfRangeException) and cancellation (OperationCanceledException) keep
    /// their .NET types: cancellation is never wrapped.
    /// Name clash note: System.Data.Common.DbException is a different type; inside namespace SysWeaver.Db this one wins.
    /// </summary>
    public abstract class DbException : Exception
    {
        /// <summary>
        /// For the derived exceptions
        /// </summary>
        /// <param name="message">The message (values masked per DbParams.LogValues / [DbSensitive])</param>
        /// <param name="kind">The provider neutral kind</param>
        /// <param name="inner">The causing exception, if any</param>
        protected DbException(String message, DbErrorKind kind, Exception inner = null)
            : base(message, inner)
        {
            Kind = kind;
        }

        /// <summary>
        /// The provider neutral error kind (what portable code tests, ex: ex.Kind.IsRetryable())
        /// </summary>
        public DbErrorKind Kind { get; }

#if DEBUG
        /// <summary>
        /// Debug view: "[Kind] TypeName: message" followed by the details of the derived type and the standard exception text (stack, inner)
        /// </summary>
        public override String ToString()
        {
            var details = DebugDetails();
            return String.Concat("[", Kind.ToString(), "] ", details == null ? "" : String.Concat(details, Environment.NewLine), base.ToString());
        }

        /// <summary>
        /// Extra debug lines of a derived exception (null = none)
        /// </summary>
        protected virtual String DebugDetails() => null;
#endif//DEBUG
    }

    /// <summary>
    /// Everything the server (or the fake) reported for a statement (wraps the provider exception as InnerException), plus writes rejected by
    /// the layer on a read only Database / table (Kind ReadOnly, nothing sent), an unknown partition name in a selection and a row beyond the
    /// last range (Kind PartitionMissing). Portable code tests Kind (and reads Sql / Caller); the inner MySqlException / PostgresException and
    /// the message text differ per provider.
    /// Message example (DbParams.LogValues on; off: every value is ?):
    ///   Duplicate key in `Users`.`ix_UserName` (MySql 1062) at UserManagerService.cs:1078
    ///   INSERT INTO `Auth`.`Users` (`UserName`,`Created`) VALUES ('bob','2026-11-21 10:00:00.000000')
    /// "Is it worth retrying?": ex.Kind.IsRetryable().
    /// </summary>
    public sealed class DbStatementException : DbException
    {
        /// <summary>
        /// The statement id (DbStatement.Id), null for failures outside a statement
        /// </summary>
        public String StatementId { get; }
        /// <summary>
        /// The call site, "File.cs:123"
        /// </summary>
        public String Caller { get; }
        /// <summary>
        /// The main table of the statement, null for raw SQL
        /// </summary>
        public DbTableRef Table { get; }
        /// <summary>
        /// Provider error code (MySql error number / PostgreSql SQLSTATE), null when the layer rejected the statement itself
        /// </summary>
        public String ProviderCode { get; }
        /// <summary>
        /// The statement text and parameters (names, types, values masked per DbParams.LogValues / sensitive columns); Sql.ToDebugString() is the
        /// SQL with the values inlined (as ? unless DbParams.LogValues, sensitive ones always masked)
        /// </summary>
        public DbSqlSnapshot Sql { get; init; }

        /// <summary>
        /// True for a unique / primary key violation (Kind == DbErrorKind.DuplicateKey): the insert-or-skip catch filter,
        /// <c>catch (DbStatementException ex) when (ex.IsDuplicateKey)</c>
        /// </summary>
        public bool IsDuplicateKey => Kind == DbErrorKind.DuplicateKey;

        /// <summary>
        /// Create (by the layer)
        /// </summary>
        public DbStatementException(String message, Exception inner, DbErrorKind kind, String statementId, String caller, DbTableRef table, String providerCode)
            : base(message, kind, inner)
        {
            StatementId = statementId;
            Caller = caller;
            Table = table;
            ProviderCode = providerCode;
        }

#if DEBUG
        /// <summary>
        /// Statement id, caller, table, provider code and the SQL (values as the snapshot shows them)
        /// </summary>
        protected override String DebugDetails()
            => String.Concat("Statement: ", StatementId ?? "-", ", caller: ", Caller ?? "-", ", table: ", Table?.Name == null ? "-" : Table.Quoted,
                ", provider code: ", ProviderCode ?? "-",
                Sql == null ? "" : String.Concat(Environment.NewLine, Sql.ToDebugString()));
#endif//DEBUG
    }

    /// <summary>
    /// An expression, an order or a column name that can't be translated (Kind Translation). Thrown when the statement is built (before
    /// anything is sent), the same phase for expressions and names: an unknown member in OrderBy("name"), an unknown column of a dynamic table
    /// query, a Sql.* function the provider doesn't support, LIKE on a nondeterministic collation before PostgreSql 18.
    /// The message contains the full expression text, the failing node and a hint
    /// (ex: "x.Name.ToUpper() == v: string.ToUpper() is not translated, the column collation decides case sensitivity, see [DbText]").
    /// </summary>
    public sealed class DbTranslationException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">What can't be translated, and a hint</param>
        /// <param name="expression">The expression (null for a name based reference)</param>
        /// <param name="member">The member / column name that can't be resolved (null when the failing part is an expression node)</param>
        public DbTranslationException(String message, Expression expression, String member = null) : base(message, DbErrorKind.Translation)
        {
            Expression = expression;
            Member = member;
        }

        /// <summary>
        /// The expression that failed (null for a name based reference such as OrderBy("name"))
        /// </summary>
        public readonly Expression Expression;

        /// <summary>
        /// The member / column name that can't be resolved, null when the failing part is an expression node
        /// </summary>
        public readonly String Member;
    }

    /// <summary>
    /// An invalid row type or table definition (Kind Definition), thrown at bind: db.Table&lt;T&gt;(), table.As&lt;T&gt;(), the first use of a
    /// default table. Ex: a partition column outside the primary key, an unknown member in an index, an identifier that is empty / too long /
    /// not allowed, two bindings of one table with different definitions, names that differ only by case, a Min / Max merge on a type the
    /// provider can't compare (uuid / bool on PostgreSql), a member type without a mapping or converter.
    /// </summary>
    public sealed class DbDefinitionException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">What is wrong, naming the type / member / table</param>
        /// <param name="type">The row type (null when the definition isn't tied to one, ex: a computed table name)</param>
        /// <param name="member">The member at fault (null when it is the type / table as a whole)</param>
        /// <param name="inner">The causing exception, if any</param>
        public DbDefinitionException(String message, Type type, String member = null, Exception inner = null)
            : base(message, DbErrorKind.Definition, inner)
        {
            Type = type;
            Member = member;
        }

        /// <summary>
        /// The row type whose definition is invalid (null when the definition isn't tied to one)
        /// </summary>
        public Type Type { get; }

        /// <summary>
        /// The member at fault, null when it is the type / table as a whole
        /// </summary>
        public String Member { get; }
    }

    /// <summary>
    /// A call rule was broken (Kind Usage), detected by the layer before anything is sent (the rule says which one, see <see cref="DbUsageRule"/>).
    /// These are programming errors: never retried, fix the call.
    /// </summary>
    public sealed class DbUsageException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">What was done, what to do instead</param>
        /// <param name="rule">The broken rule</param>
        /// <param name="caller">The call site that broke the rule ("File.cs:123"), null when unknown</param>
        public DbUsageException(String message, DbUsageRule rule, String caller = null)
            : base(message, DbErrorKind.Usage)
        {
            Rule = rule;
            Caller = caller;
        }

        /// <summary>
        /// The broken rule
        /// </summary>
        public DbUsageRule Rule { get; }

        /// <summary>
        /// The call site that broke the rule ("File.cs:123"), null when unknown. For ConcurrentUse the message also names the call site that
        /// holds the session.
        /// </summary>
        public String Caller { get; }
    }

    /// <summary>
    /// The call rules a <see cref="DbUsageException"/> reports. Each is checked by the layer, before anything is sent to the server (the result
    /// shape rules: when the result arrives, before a row is returned).
    /// </summary>
    public enum DbUsageRule
    {
        /// <summary>
        /// An UpdateWhereAsync without Where (call AllRows() to really update every row)
        /// </summary>
        UpdateWithoutWhere,
        /// <summary>
        /// A delete without Where (call AllRows() to really delete every row)
        /// </summary>
        DeleteWithoutWhere,
        /// <summary>
        /// TruncateAsync inside a transaction (not transactional on every provider: use DeleteAsync(t, x => x.AllRows()) there)
        /// </summary>
        TruncateInTransaction,
        /// <summary>
        /// DbBulkStrategy.Native with ReturnIdentities = true on a table with an identity (the native loaders return no ids)
        /// </summary>
        NativeWithIdentities,
        /// <summary>
        /// An upsert into a table with more than one unique key without [DbUpsertTarget] (MySql would match any unique key), rejected at bind
        /// </summary>
        UpsertAmbiguousKeys,
        /// <summary>
        /// UpdateAsync(row) of an instance that was read with Columns(...) (a partial row: the other members are not the stored values);
        /// partial updates of the read columns are fine
        /// </summary>
        PartialRowUpdate,
        /// <summary>
        /// A session used by two operations at once: from two threads / Task.WhenAll, or a statement while a cursor / stream / reader of the
        /// same session is open (the message names the call site that holds the session)
        /// </summary>
        ConcurrentUse,
        /// <summary>
        /// A disposed (or returned) object used: a Database after DisposeAsync (OpenAsync), a session, cursor, reader or transaction after
        /// its disposal, a cursor / reader / OnCommitted callback of a session that went back to the pool
        /// </summary>
        Disposed,
        /// <summary>
        /// PageAsync with a query that calls Page / Skip / Limit itself (the page is the PageAsync arguments)
        /// </summary>
        PagingInPageQuery,
        /// <summary>
        /// Columns(...) in a read into an existing instance (TryFirstAsync / TryGetAsync always read all mapped columns: use a smaller type with As&lt;T&gt;)
        /// </summary>
        ColumnsOnReusedInstance,
        /// <summary>
        /// A key whose type doesn't match the key members (GetAsync / TryGetAsync; widening is fine, the message lists the expected key types)
        /// </summary>
        KeyTypeMismatch,
        /// <summary>
        /// An API that reuses an instance (TryFirstAsync, cursors with an into row, DbRowBuffer) on a row type that is only constructible through
        /// a constructor with parameters ("DbProduct is immutable, use ...")
        /// </summary>
        ImmutableRow,
        /// <summary>
        /// A default table that is not ensured and not auto creatable (a type without [DbTable]): "Table DbX doesn't exist: call
        /// EnsureAsync&lt;DbX&gt;() or add [DbTable] (AutoEnsure only creates [DbTable] types)"
        /// </summary>
        TableNotEnsured,
        /// <summary>
        /// Raw SQL with per provider variants (DbProviderSql, [DbDefault] / [DbComputed] raw forms) has no variant for the active provider
        /// </summary>
        MissingProviderVariant,
        /// <summary>
        /// Single text raw SQL under DbRawSqlPolicy.PerProviderOnly
        /// </summary>
        RawSqlNotAllowed,
        /// <summary>
        /// A DbParams setter, Converters.Add or Functions.Add after Database.Start froze the params
        /// </summary>
        ParamsFrozen,
        /// <summary>
        /// Database.Start with a provider name that is not registered (the message lists the registered ones)
        /// </summary>
        UnknownProvider,
        /// <summary>
        /// A transaction mode the server doesn't support (ex: DbTxMode.Snapshot without ALLOW_SNAPSHOT_ISOLATION), at BeginAsync / RunAsync
        /// </summary>
        TxModeUnsupported,
        /// <summary>
        /// Explicit identity values inside a transaction on a server where moving the identity past them is DDL (Oracle)
        /// </summary>
        ExplicitIdentityInTransaction,
        /// <summary>
        /// A parameter slot of a statement was not set before execution (DbParamValues / DbSql.Values: never sends a stale value)
        /// </summary>
        ParameterNotSet,
        /// <summary>
        /// ScalarAsync / QueryScalarAsync with a NON nullable result type got no row or NULL (use a nullable type: (long?)Sql.Max(x.Id))
        /// </summary>
        NullScalar,
        /// <summary>
        /// The result columns don't match the requested type: positional mapping (tuples, scalars) with a different column count or types,
        /// DbReader.Read&lt;T1, T2&gt; with a column count mismatch
        /// </summary>
        ResultShape,
        /// <summary>
        /// An unknown column name in a result lookup (DbDynRow / DbDynRows Get / GetColumn by name, the message lists the columns); unknown names
        /// in a query are a DbTranslationException
        /// </summary>
        UnknownColumn,
        /// <summary>
        /// A typed read / write of a dynamic table column with a type other than the column's ClrType (the message names the column and its type)
        /// </summary>
        ColumnValueType,
        /// <summary>
        /// A Sql.* marker function called directly in C# (they only have a meaning inside query expressions)
        /// </summary>
        MarkerCalled,
        /// <summary>
        /// A missing or malformed credentials file (DbParams.CredFile, "user:password"): the message names the path, never the content
        /// </summary>
        CredFile,
        /// <summary>
        /// More statements ran than a DbCapture budget allows (DbCapture.AssertMaxStatements)
        /// </summary>
        StatementBudget,
        /// <summary>
        /// An operation the provider of the database can't do (ex: ExplainAsync with analyze on SQL Server)
        /// </summary>
        NotSupportedByProvider,
    }

    /// <summary>
    /// What a <see cref="DbValidationException"/> rejected
    /// </summary>
    public enum DbValidationRule
    {
        /// <summary>
        /// A DateTime member that is default (0001-01-01): "Created: DateTime not set" (use DateTime? for "no value"), also a not set [DbMerge]
        /// value inserted into a NOT NULL column
        /// </summary>
        NotSet,
        /// <summary>
        /// double / float NaN or Infinity (MySql can't store them: rejected on every provider)
        /// </summary>
        NotANumber,
        /// <summary>
        /// A string with a NUL character (PostgreSql can't store it: rejected on every provider)
        /// </summary>
        NulCharacter,
        /// <summary>
        /// A string / binary value longer than its column (Kind DataTooLong), also a fixed length CHAR(n) / BINARY(n) value of another length
        /// </summary>
        TooLong,
        /// <summary>
        /// NULL into a NOT NULL column (Kind NullViolation)
        /// </summary>
        NullNotAllowed,
        /// <summary>
        /// A number or date outside the column's range (DateTime outside 1000-01-01 .. 9999-12-31, an integer too big for an adopted narrower
        /// column) (Kind DataTooLong)
        /// </summary>
        OutOfRange,
        /// <summary>
        /// A value the column's character set can't hold (a non ascii character in an Ascii member, an Ascii member ending with a space on a
        /// PAD SPACE collation)
        /// </summary>
        Charset,
        /// <summary>
        /// A converter could not represent the value (IDbValueConverter must throw instead of truncating)
        /// </summary>
        Conversion,
        /// <summary>
        /// A raw JSON document ([DbJson(Raw = true)] String / untyped member) is not well formed, not an object / array, or contains U+0000, or a
        /// [DbJson] value can't be serialized (_docs/09_Json.md)
        /// </summary>
        Json,
    }

    /// <summary>
    /// A value that can't be written, checked before anything is sent (so INSERT IGNORE can never turn it into a silent truncation). Kind is
    /// DataTooLong / NullViolation when the server error would have that kind (code that tests Kind catches both the same way), else Validation.
    /// The value text is masked: '?' unless DbParams.LogValues, '***' for [DbSensitive] members and DbParams.SensitiveColumns always.
    /// </summary>
    public sealed class DbValidationException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">What is wrong ("Created: DateTime not set"), the value masked</param>
        /// <param name="rule">What was rejected</param>
        /// <param name="member">The member name ("Created"; the message names the type too)</param>
        /// <param name="value">The value as debug text, already masked per DbParams.LogValues / sensitive members</param>
        public DbValidationException(String message, DbValidationRule rule, String member, String value)
            : base(message, KindOf(rule))
        {
            Rule = rule;
            Member = member;
            Value = value;
        }

        static DbErrorKind KindOf(DbValidationRule rule) => rule switch
        {
            DbValidationRule.TooLong => DbErrorKind.DataTooLong,
            DbValidationRule.OutOfRange => DbErrorKind.DataTooLong,
            DbValidationRule.NullNotAllowed => DbErrorKind.NullViolation,
            _ => DbErrorKind.Validation,
        };

        /// <summary>
        /// What was rejected
        /// </summary>
        public DbValidationRule Rule { get; }

        /// <summary>
        /// The member whose value was rejected, its name as declared in code ("Created")
        /// </summary>
        public String Member { get; }

        /// <summary>
        /// The rejected value as debug text: '?' unless DbParams.LogValues, '***' for sensitive members (always)
        /// </summary>
        public String Value { get; }
    }

    /// <summary>
    /// Ensure failed (Kind Schema): an Error remained with DbSchemaPolicy.ThrowOnError (Incompatible, Lossy on a key column, a missing column
    /// without AllowMissingColumns, a missing unique index), or a read only Database / table doesn't match its type (missing table, missing
    /// column, Lossy or Incompatible type). Also what statements throw while the adoption of their table failed (the cached failure, retried
    /// after a back off). The report is the explanation.
    /// </summary>
    public sealed class DbSchemaException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">Summary of the errors</param>
        /// <param name="report">The full report (every issue, the fix SQL)</param>
        /// <param name="inner">The causing exception (ex: a catalog read that failed), if any</param>
        public DbSchemaException(String message, DbSchemaReport report, Exception inner = null)
            : base(message, DbErrorKind.Schema, inner)
        {
            Report = report;
        }

        /// <summary>
        /// The report of the failed ensure (never null)
        /// </summary>
        public DbSchemaReport Report { get; }
    }

    /// <summary>
    /// A [DbVersion] check failed (Kind Concurrency): the row was changed by someone else since it was read
    /// </summary>
    public sealed class DbConcurrencyException : DbException
    {
        /// <summary>
        /// Create with a message naming the table and key
        /// </summary>
        public DbConcurrencyException(String message) : base(message, DbErrorKind.Concurrency) { }
    }
}
