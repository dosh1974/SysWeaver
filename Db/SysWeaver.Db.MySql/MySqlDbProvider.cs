using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// MySql / MariaDB provider on MySqlConnector (MIT, truly async, MySqlDataSource pooling, MySqlBatch, MySqlBulkCopy).
    /// </summary>
    /// <remarks>
    /// Lifetime: constructor (nothing opened, the dialect of <see cref="DefaultCapabilities"/>) -> <see cref="InitAsync"/> (connect with retry,
    /// probe, create the schema, data source with the session prologue) -> use -> <see cref="DisposeAsync"/> (the pool is cleared).
    /// The session prologue is applied by the data source itself whenever it opens a NEW physical connection (MySqlConnector's connection opened
    /// callback), and again by <see cref="CleanUpAsync"/> after a reset: the core never sends it.
    /// </remarks>
    public class MySqlDbProvider : DbProvider
    {
        /// <summary>
        /// "MySql". A MariaDB server behind this provider works (the flavor is probed and the MariaDB forms are rendered), the MariaDb provider
        /// is the explicit choice for MariaDB.
        /// </summary>
        public override String Name => "MySql";

        /// <summary>
        /// True for the MariaDb provider: the offline profile is MariaDB's, the server must be a MariaDB server
        /// </summary>
        protected virtual bool ForMariaDb => false;

        /// <summary>
        /// A provider: nothing is opened (the rule of DbProvider), the dialect of the declared default profile is ready for offline rendering
        /// </summary>
        public MySqlDbProvider()
        {
            Dialect = CreateDialect(DefaultCapabilities, null);
        }

        /// <summary>
        /// A MySqlDialect for the profile (row alias upserts on 8.0.19+, VALUES() on MariaDB, collations resolved per flavor). Settings come
        /// from p when it is a MySqlDbParams, else from p.ProviderOptions (same property names), else the defaults.
        /// </summary>
        public override DbDialect CreateDialect(DbCapabilities caps, DbParams p) => new MySqlDialect(caps ?? DefaultCapabilities, Typed(p), ForMariaDb || (caps ?? DefaultCapabilities).InsertReturning);

        static readonly String[] OptionNames =
        [
            nameof(MySqlDbParams.CharSet), nameof(MySqlDbParams.CharSetCollate), nameof(MySqlDbParams.CharSetCollateCI), nameof(MySqlDbParams.CharSetAsciiCollate),
            nameof(MySqlDbParams.CharSetAsciiCollateCI), nameof(MySqlDbParams.Partitions), nameof(MySqlDbParams.AllowBulkLoad),
            nameof(MySqlDbParams.ServerRSAPublicKeyFile), nameof(MySqlDbParams.AllowPublicKeyRetrieval),
        ];

        static bool Flag(String key, String value)
        {
            if (bool.TryParse(value, out var b))
                return b;
            if (value == "1")
                return true;
            if (value == "0")
                return false;
            throw new ArgumentException(String.Concat("The MySql provider option \"", key, "\" must be true or false"));
        }

        /// <summary>
        /// The MySql settings of any DbParams: the typed class itself, or a MySqlDbParams filled from p.ProviderOptions (never a blind cast).
        /// Option names are the MySqlDbParams property names (case insensitive), optionally prefixed "MySql:"; names prefixed for another
        /// provider ("PostgreSql:...") are skipped, any other unknown name is a startup error (ArgumentException: typos never silently ignored).
        /// </summary>
        internal static MySqlDbParams Typed(DbParams p)
        {
            if (p == null)
                return null;
            if (p is MySqlDbParams m)
                return m;
            var r = new MySqlDbParams { LockWaitSeconds = p.LockWaitSeconds };
            var o = p.ProviderOptions;
            if (o == null)
                return r;
            foreach (var kv in o)
            {
                var k = kv.Key ?? "";
                var colon = k.IndexOf(':');
                if (colon >= 0)
                {
                    if (!String.Equals(k.Substring(0, colon), "MySql", StringComparison.OrdinalIgnoreCase))
                        continue;
                    k = k.Substring(colon + 1);
                }
                var v = kv.Value;
                if (k.Equals(nameof(MySqlDbParams.CharSet), StringComparison.OrdinalIgnoreCase))
                    r.CharSet = v ?? r.CharSet;
                else if (k.Equals(nameof(MySqlDbParams.CharSetCollate), StringComparison.OrdinalIgnoreCase))
                    r.CharSetCollate = v;
                else if (k.Equals(nameof(MySqlDbParams.CharSetCollateCI), StringComparison.OrdinalIgnoreCase))
                    r.CharSetCollateCI = v;
                else if (k.Equals(nameof(MySqlDbParams.CharSetAsciiCollate), StringComparison.OrdinalIgnoreCase))
                    r.CharSetAsciiCollate = v ?? r.CharSetAsciiCollate;
                else if (k.Equals(nameof(MySqlDbParams.CharSetAsciiCollateCI), StringComparison.OrdinalIgnoreCase))
                    r.CharSetAsciiCollateCI = v ?? r.CharSetAsciiCollateCI;
                else if (k.Equals(nameof(MySqlDbParams.Partitions), StringComparison.OrdinalIgnoreCase))
                    r.Partitions = v?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                else if (k.Equals(nameof(MySqlDbParams.AllowBulkLoad), StringComparison.OrdinalIgnoreCase))
                    r.AllowBulkLoad = Flag(kv.Key, v);
                else if (k.Equals(nameof(MySqlDbParams.ServerRSAPublicKeyFile), StringComparison.OrdinalIgnoreCase))
                    r.ServerRSAPublicKeyFile = v;
                else if (k.Equals(nameof(MySqlDbParams.AllowPublicKeyRetrieval), StringComparison.OrdinalIgnoreCase))
                    r.AllowPublicKeyRetrieval = Flag(kv.Key, v);
                else
                    throw new ArgumentException(String.Concat("Unknown MySql provider option \"", kv.Key, "\" in DbParams.ProviderOptions (known: ", String.Join(", ", OptionNames),
                        "; prefix options meant for another provider with its name, ex: \"PostgreSql:TextCollation\")"));
            }
            return r;
        }

        static readonly DbCapabilities Default84 = new DbCapabilities
        {
            MaxParameters = 65535,
            MaxRowsPerInsert = 0,
            ReadersNeverBlock = true,
            Snapshot = true,
            PoolKeepsSessionState = true,
            ServerStatementTimeout = true,
            Returning = DbReturning.AfterStatement,
            ListParameters = false,
            UnsignedIntegers = true,
            Regex = true,
            FullText = true,
            FullTextMinWord = 3,
            PartitionKinds = DbPartitionKinds.Range | DbPartitionKinds.List | DbPartitionKinds.Hash | DbPartitionKinds.Key | DbPartitionKinds.SubPartitions,
            OverflowPartition = true,
            OnlinePartitionDrop = true,
            IdentityContiguous = false,
            OneRowPerKeyPerStatement = true,
            TrailingSpacesSignificant = true,
            GreatestLeast = true,
            MaxIdentifierLength = 64,
            MaxIndexKeyBytes = 3072,
            MaxVarcharLength = 16383,
            RowLocks = true,
            MaxInListItems = 1024,
            MultiRowReturning = false,
            Schemas = true,
            Routines = true,
            AlterColumnNeedsRebuild = true,
            Deviations = DbDeviations.DivisionByZeroIsNull | DbDeviations.SnapshotWriteConflictsUndetected | DbDeviations.UpsertUnchangedAmbiguous | DbDeviations.FullTextLinguistics | DbDeviations.CaseInsensitiveOrder
                | DbDeviations.JsonLaxScalarTypes | DbDeviations.JsonDecimalAsDouble,
            TransactionalDdl = false,
            BulkLoad = false,
            Partitioning = true,
            PartitionDataDirectory = true,
            MaxPartitions = 8192,
            Json = true,
            DescendingIndices = true,
            FunctionalIndices = true,
            CheckConstraints = true,
            InstantAddColumn = true,
            AddColumnImplicitDefault = true,
            WindowFunctions = true,
            Cte = true,
            SkipLocked = true,
            AnyValue = true,
            MaxStatementBytes = 64L * 1024 * 1024,
        };

        /// <summary>
        /// The MySql 8.4 profile (used before init and offline): IdentityContiguous = false (lock mode 2, the 8.x default), BulkLoad = false
        /// (local_infile is probed), RowLocks, Schemas, Routines, FullText, Regex, WindowFunctions, Cte, SkipLocked, AnyValue,
        /// MaxParameters 65535, MaxIdentifierLength 64, MaxIndexKeyBytes 3072, MaxInListItems 1024 (JSON_TABLE above).
        /// </summary>
        public override DbCapabilities DefaultCapabilities => ForMariaDb ? DefaultMaria : Default84;

        static DbCapabilities MariaProfile;

        /// <summary>
        /// The MariaDB 11.4 profile (the offline profile of the MariaDb provider)
        /// </summary>
        static DbCapabilities DefaultMaria => MariaProfile ??= Profile(DbServerFlavor.MariaDb, new Version(11, 4, 5), 2, false, 0, 0);

        /// <summary>
        /// The profile of a MySql server version with the default server settings (innodb_autoinc_lock_mode 2, local_infile off,
        /// lower_case_table_names 0): offline rendering of an older server's forms, ex: DbFake.Start(script, new MySqlDbProvider(), Profile(new Version(5, 7, 15)))
        /// </summary>
        public static DbCapabilities Profile(Version version, bool mariaDb = false) => Profile(mariaDb ? DbServerFlavor.MariaDb : DbServerFlavor.MySql, version ?? throw new ArgumentNullException(nameof(version)), 2, false, 0, 0);

        /// <summary>
        /// The profile of a probed server: the 8.4 profile adjusted by flavor / version and the probed variables
        /// (innodb_autoinc_lock_mode 0 / 1 -> IdentityContiguous, local_infile ON + AllowBulkLoad -> BulkLoad, lower_case_table_names != 0 ->
        /// CaseInsensitiveTableNames, max_allowed_packet -> MaxStatementBytes). MariaDB: InsertReturning (10.5+) / DeleteReturning (the dialect
        /// renders the MariaDB forms for a profile with InsertReturning), no ANY_VALUE, no native JSON, no functional indices.
        /// </summary>
        internal static DbCapabilities Profile(DbServerFlavor flavor, Version v, int lockMode, bool bulk, int lowerCaseNames, long maxPacket, int minWord = 3)
        {
            var maria = flavor == DbServerFlavor.MariaDb;
            bool At(int major, int minor, int build = 0) => v >= new Version(major, minor, build);
            var d = Default84;
            return new DbCapabilities
            {
                MaxParameters = d.MaxParameters,
                MaxRowsPerInsert = d.MaxRowsPerInsert,
                ReadersNeverBlock = true,
                Snapshot = true,
                PoolKeepsSessionState = true,
                ServerStatementTimeout = !maria,
                Returning = maria && At(10, 5) ? DbReturning.InStatement : DbReturning.AfterStatement,
                ListParameters = false,
                UnsignedIntegers = true,
                Regex = true,
                FullText = true,
                FullTextMinWord = minWord,
                PartitionKinds = d.PartitionKinds,
                OverflowPartition = true,
                OnlinePartitionDrop = true,
                IdentityContiguous = lockMode == 0 || lockMode == 1,
                OneRowPerKeyPerStatement = true,
                TrailingSpacesSignificant = maria ? At(10, 2) : At(8, 0),
                GreatestLeast = true,
                MaxIdentifierLength = 64,
                MaxIndexKeyBytes = 3072,
                MaxVarcharLength = d.MaxVarcharLength,
                RowLocks = true,
                // JSON_TABLE (the list form above the bucket limit): MySql 8.0.4+, MariaDB 10.6+; 0 = never switch to it
                MaxInListItems = (maria ? At(10, 6) : At(8, 0, 4)) ? 1024 : 0,
                MultiRowReturning = maria && At(10, 5),
                Schemas = true,
                Routines = true,
                AlterColumnNeedsRebuild = true,
                // MariaDB with innodb_snapshot_isolation (10.6.18, 10.11.8, 11.4.2, 11.6.2+; turned on by the prologue): Snapshot detects write
                // conflicts (error 1020, Serialization)
                // MySql before 8.0: utf8mb4_bin is PAD SPACE ('a' = 'a  '): TrailingSpacesIgnored
                Deviations = (maria && SnapshotIsolation(v) ? d.Deviations & ~DbDeviations.SnapshotWriteConflictsUndetected : d.Deviations)
                    | (!maria && !At(8, 0) ? DbDeviations.TrailingSpacesIgnored : 0),
                TransactionalDdl = false,
                InsertReturning = maria && At(10, 5),
                UpdateReturning = false,
                DeleteReturning = maria && At(10, 5),
                BulkLoad = bulk,
                Partitioning = true,
                PartitionDataDirectory = true,
                MaxPartitions = 8192,
                DetachConcurrently = false,
                // MariaDB: no MAX_EXECUTION_TIME hint (SET STATEMENT max_statement_time is a statement prefix): the client timeout only
                Json = !maria && At(5, 7, 8),
                DescendingIndices = maria ? At(10, 8) : At(8, 0),
                FunctionalIndices = !maria && At(8, 0, 13),
                PartialIndices = false,
                IncludeColumns = false,
                CheckConstraints = maria ? At(10, 2, 1) : At(8, 0, 16),
                InstantAddColumn = maria ? At(10, 3, 2) : At(8, 0, 29),
                AddColumnImplicitDefault = true,
                WindowFunctions = maria ? At(10, 2) : At(8, 0),
                Cte = maria ? At(10, 2, 1) : At(8, 0),
                SkipLocked = maria ? At(10, 6) : At(8, 0, 1),
                AnyValue = !maria && At(5, 7),
                MaxStatementBytes = maxPacket > 0 ? maxPacket : d.MaxStatementBytes,
                CaseInsensitiveTableNames = lowerCaseNames != 0,
                ServerVersion = v,
            };
        }

        /// <summary>
        /// The MariaDB versions with innodb_snapshot_isolation
        /// </summary>
        static bool SnapshotIsolation(Version v)
            => v >= new Version(11, 6, 2) || v >= new Version(11, 4, 2) && v < new Version(11, 5) || v >= new Version(10, 11, 8) && v < new Version(11, 0)
                || v >= new Version(10, 6, 18) && v < new Version(10, 7);

        #region Connection string

        /// <summary>
        /// The server name: a host, or a path to a file holding the address (first non comment line), $(Variables) resolved (PathTemplate)
        /// </summary>
        static String ResolveServer(String server)
        {
            if (String.IsNullOrWhiteSpace(server))
                return "localhost";
            var s = server.IndexOf("$(", StringComparison.Ordinal) >= 0 ? PathTemplate.Resolve(server) : server;
            if (s.IndexOfAny(['/', '\\']) < 0)
                return s.Trim();
            var fn = EnvInfo.MakeAbsoulte(s);
            if (!File.Exists(fn))
                throw new ArgumentException(String.Concat("The server address file ", fn.ToFilename(), " doesn't exist (DbParams.Server is a host name or a file holding it)"));
            foreach (var line in File.ReadAllLines(fn))
            {
                var t = line.Trim();
                if (t.Length > 0 && t[0] != '#')
                    return t;
            }
            throw new ArgumentException(String.Concat("The server address file ", fn.ToFilename(), " has no address line"));
        }

        /// <summary>
        /// The credentials, never stored: from the CredFile ("user:password", first non comment line, read through CredentialParams) when set,
        /// else User / Password. A missing or malformed file is DbUsageException (CredFile) naming the path, never the content.
        /// </summary>
        static void Credentials(DbParams p, out String user, out String password)
        {
            var fn = p.CredFile;
            if (String.IsNullOrEmpty(fn))
            {
                user = p.User ?? "";
                password = SealedValue.UnsealText(p.Password ?? "");
                return;
            }
            String path;
            try
            {
                path = EnvInfo.MakeAbsoulte(PathTemplate.Resolve(fn));
            }
            catch (Exception ex)
            {
                throw new DbUsageException(String.Concat("The credentials file \"", fn, "\" can't be resolved: ", ex.Message), DbUsageRule.CredFile);
            }
            try
            {
                p.GetUserPassword(out user, out password, true);
            }
            catch (Exception ex) when (ex is not DbException)
            {
                // the CredentialParams messages name the file, never its content
                throw new DbUsageException(String.Concat("The credentials file \"", path, "\" is missing or invalid (one \"user:password\" line is expected): ", ex.Message), DbUsageRule.CredFile);
            }
        }

        static MySqlSslMode SslMode(String mode)
        {
            if (String.IsNullOrEmpty(mode))
                return MySqlSslMode.None;
            switch (mode.Trim().ToLowerInvariant())
            {
                case "none":
                case "disabled":
                case "disable":
                    return MySqlSslMode.None;
                case "preferred":
                case "prefer":
                    return MySqlSslMode.Preferred;
                case "required":
                case "require":
                    return MySqlSslMode.Required;
                case "verifyca":
                case "verify-ca":
                    return MySqlSslMode.VerifyCA;
                case "verifyfull":
                case "verify-full":
                    return MySqlSslMode.VerifyFull;
            }
            throw new ArgumentException(String.Concat("Unknown DbParams.TlsMode \"", mode, "\" (None, Preferred, Required, VerifyCA, VerifyFull)"));
        }

        /// <summary>
        /// MySqlDbParams.AllowBulkLoad, its default: on unless the TLS mode verifies the server (then the connector would also answer requests for
        /// client files, which stays a decision of the application)
        /// </summary>
        static bool BulkAllowed(MySqlDbParams m, DbParams p) => m.AllowBulkLoad ?? SslMode(p.TlsMode) is not (MySqlSslMode.VerifyCA or MySqlSslMode.VerifyFull);

        static readonly String DefaultApplicationName = EnvInfo.AppName;

        /// <summary>
        /// Built with MySqlConnectionStringBuilder from any DbParams (MySql specific settings from MySqlDbParams when p is one, else from
        /// p.ProviderOptions): no string templating / concatenation of options (the builder escapes every value).
        /// Credentials: CredFile (read here through CredentialParams, never stored or logged) or User / Password.
        /// Always sets: Pooling, Min/MaxPoolSize, ConnectionLifeTime, ConnectionReset=false (the session undoes its own changes on dispose,
        /// see DbProvider.CleanUpAsync), SslMode (DbParams.TlsMode), CharacterSet, AllowUserVariables=false, IgnoreCommandTransaction (transactions are
        /// SQL statements of the session), DefaultCommandTimeout (DbParams.TimeoutSeconds), ApplicationName (default: the process name),
        /// AllowLoadLocalInfile ONLY when the bulk loader is allowed (MySqlDbParams.AllowBulkLoad; it also checks local_infile at init),
        /// UseAffectedRows=false (found rows, the MySqlConnector default: UPDATE / DELETE return MATCHED rows, the same count as PostgreSql, so
        /// UpdateAsync(row) returns true even if no value changed; upsert counts are normalized by the dialect, see DbUpsertResult),
        /// DateTimeKind=Utc, TreatTinyAsBoolean (TINYINT(1) reads as bool), GuidFormat=None (guids are converted by the layer per column: BINARY(16)
        /// in RFC 4122 big endian order = UUID_TO_BIN(x, 0), written with Guid.TryWriteBytes(span, bigEndian: true, out _), so Guid.CreateVersion7()
        /// keys are time ordered in the clustered index; existing CHAR(36) / CHAR(32) columns are adopted as they are).
        /// </summary>
        public override String BuildConnectionString(DbParams p, bool withSchema)
        {
            ArgumentNullException.ThrowIfNull(p);
            var m = Typed(p);
            Credentials(p, out var user, out var password);
            var b = new MySqlConnectionStringBuilder
            {
                Server = ResolveServer(p.Server),
                Port = p.Port > 0 ? (uint)p.Port : 3306u,
                UserID = user,
                Password = password,
                Pooling = true,
                MinimumPoolSize = (uint)Math.Max(0, p.MinPoolSize),
                MaximumPoolSize = (uint)Math.Max(1, p.MaxPoolSize),
                ConnectionLifeTime = (uint)Math.Max(0, p.ConnectionLifeTime),
                ConnectionReset = false,
                UseAffectedRows = false,
                AllowUserVariables = false,
                GuidFormat = MySqlGuidFormat.None,
                DateTimeKind = MySqlDateTimeKind.Utc,
                TreatTinyAsBoolean = true,
                IgnoreCommandTransaction = true,
                CharacterSet = m.CharSet ?? "utf8mb4",
                AllowLoadLocalInfile = BulkAllowed(m, p),
                SslMode = SslMode(p.TlsMode),
                DefaultCommandTimeout = (uint)Math.Max(0, p.TimeoutSeconds),
                ApplicationName = p.ApplicationName ?? DefaultApplicationName,
            };
            if (withSchema && !String.IsNullOrEmpty(p.Schema))
                b.Database = p.Schema;
            if (!String.IsNullOrEmpty(m.ServerRSAPublicKeyFile))
                b.ServerRsaPublicKeyFile = EnvInfo.MakeAbsoulte(PathTemplate.Resolve(m.ServerRSAPublicKeyFile));
            // without TLS caching_sha2_password (the default plugin of MySql 8+) sends the password encrypted with the server's RSA key on the first
            // login of a user after a server start (the connector only skips that on loopback, a server on the LAN refuses the login: tested on 9.7):
            // the key is asked for, unless a key file is given (then only that key is trusted)
            if (m.AllowPublicKeyRetrieval || b.SslMode == MySqlSslMode.None && String.IsNullOrEmpty(m.ServerRSAPublicKeyFile))
                b.AllowPublicKeyRetrieval = true;
            return b.ConnectionString;
        }

        #endregion//Connection string

        /// <summary>
        /// Reads table definitions back from information_schema (stateless, flavor and name rules from the session's dialect)
        /// </summary>
        public override DbSchemaReader SchemaReader => Reader;

        readonly MySqlSchemaReader Reader = new();

        MySqlDataSource Source;
        IMessageHost Msg;
        String PrologueText;
        String ServerText;
        MySqlBulkLoader Bulk;

        #region Init

        /// <summary>
        /// The probe of InitAsync: server variables (one row) and whether the schema exists, one round trip
        /// </summary>
        const String ProbeSql = "SELECT VERSION(), @@version_comment, @@character_set_server, @@collation_server, @@local_infile, @@innodb_autoinc_lock_mode, @@max_allowed_packet, @@lower_case_table_names, @@sql_mode, @@innodb_stats_on_metadata, @@innodb_ft_min_token_size;\nSELECT SCHEMA_NAME FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @p0";

        static readonly String[] ProbeNames = ["version", "version_comment", "character_set_server", "collation_server", "local_infile", "innodb_autoinc_lock_mode", "max_allowed_packet", "lower_case_table_names", "sql_mode", "innodb_stats_on_metadata", "innodb_ft_min_token_size"];

        /// <summary>
        /// The session prologue: SET SESSION sql_mode, time_zone, innodb_lock_wait_timeout (MySqlDialect.SessionPrologue) + SET SESSION TRANSACTION
        /// READ ONLY for a read only Database
        /// </summary>
        static String Prologue(DbDialect d, DbParams p)
        {
            var w = new DbSqlWriter(d, 256);
            try
            {
                d.SessionPrologue(ref w, p);
                if (p.ReadOnly)
                {
                    w.StatementEnd();
                    w.Append("SET SESSION TRANSACTION READ ONLY");
                }
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        MySqlDataSource BuildSource(String connectionString, bool prologue)
        {
            var b = new MySqlDataSourceBuilder(connectionString);
            if (Msg != null)
                b.UseLoggerFactory(new MySqlLogBridge(Msg));
            if (prologue)
                b.UseConnectionOpenedCallback(OnOpenedAsync);
            return b.Build();
        }

        /// <summary>
        /// MySqlConnector calls this when a pooled connection is handed out: a new physical connection (or one the connector reset) gets the prologue
        /// </summary>
        async ValueTask OnOpenedAsync(MySqlConnectionOpenedContext context, CancellationToken ct)
        {
            if ((context.Conditions & (MySqlConnectionOpenedConditions.New | MySqlConnectionOpenedConditions.Reset)) == 0)
                return;
            await ApplyPrologueAsync(context.Connection, false, ct);
        }

        async ValueTask ApplyPrologueAsync(MySqlConnection con, bool rollback, CancellationToken ct)
        {
            await using var cmd = con.CreateCommand();
            cmd.CommandText = rollback ? String.Concat("ROLLBACK;\n", PrologueText) : PrologueText;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        static bool IsTransientConnect(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is MySqlException m)
                {
                    switch ((int)m.ErrorCode)
                    {
                        case 1040:      // too many connections
                        case 1053:      // server shutdown in progress
                        case 1203:      // too many user connections
                        case 2002:      // can't connect (socket)
                        case 2003:      // can't connect (tcp)
                        case 2006:      // server gone
                        case 2013:      // lost connection
                            return true;
                    }
                    if (m.ErrorCode == MySqlErrorCode.UnableToConnectToHost)
                        return true;
                }
                if (e is SocketException || e is IOException || e is TimeoutException)
                    return true;
            }
            return false;
        }

        async ValueTask<MySqlConnection> ConnectAsync(MySqlDataSource source, DbParams p, CancellationToken ct)
        {
            var time = p.Time ?? TimeProvider.System;
            var start = time.GetTimestamp();
            var limit = TimeSpan.FromSeconds(Math.Max(0, p.InitRetrySeconds));
            var delay = TimeSpan.FromMilliseconds(250);
            var attempt = 0;
            for (; ; )
            {
                try
                {
                    return await source.OpenConnectionAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && IsTransientConnect(ex) && time.GetElapsedTime(start) < limit)
                {
                    ++attempt;
                    // first failure as a warning, then debug (the server may still be booting); messages never contain the password
                    Msg?.AddMessage(String.Concat("[MySql] Can't connect to ", ServerText, " yet (", ex.Message, "), retrying for up to ",
                        p.InitRetrySeconds.ToString(CultureInfo.InvariantCulture), " s"), attempt == 1 ? MessageLevels.Warning : MessageLevels.Debug);
                    await Task.Delay(delay, time, ct);
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(5).Ticks));
                }
                catch (Exception ex) when (ex is MySqlException)
                {
                    throw new DbStatementException(String.Concat("Can't connect to the MySql server ", ServerText, ": ", ex.Message), ex, Classify(ex), "Init:Connect", null, null,
                        ((int)((MySqlException)ex).ErrorCode).ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        static Version ParseVersion(String text)
        {
            if (text == null)
                return new Version(0, 0);
            var n = 0;
            while (n < text.Length && (Char.IsDigit(text[n]) || text[n] == '.'))
                ++n;
            var s = text.Substring(0, n).TrimEnd('.');
            return Version.TryParse(s.IndexOf('.') < 0 ? s + ".0" : s, out var v) ? v : new Version(0, 0);
        }

        static int Int(String s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : -1;

        static bool On(String s) => s == "1" || String.Equals(s, "ON", StringComparison.OrdinalIgnoreCase);

        static HashSet<String> Modes(String sqlMode)
        {
            var h = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            if (sqlMode != null)
                foreach (var m in sqlMode.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    h.Add(m);
            return h;
        }

        /// <summary>
        /// 1. Build the connection string (without schema), create a MySqlDataSource (MySqlDataSourceBuilder, logging bridged to msg: Warning and up).
        /// 2. Connect with retry for InitRetrySeconds on DbParams.Time (only transient errors: server down / booting, too many connections; wrong
        ///    credentials fail at once), logged once as a warning, then as debug.
        /// 3. SELECT VERSION(), @@version_comment, @@character_set_server, @@collation_server, @@local_infile, @@innodb_autoinc_lock_mode,
        ///    @@max_allowed_packet, @@lower_case_table_names, @@sql_mode, @@innodb_stats_on_metadata + whether the schema exists (one round trip)
        ///    -> DbServerInfo (flavor: "MariaDB" in the version -> MariaDb, Percona -> MySqlCompatible; Variables: the probed values by name),
        ///       DbCapabilities (see Profile): lock mode 0 / 1 -> IdentityContiguous, local_infile ON and AllowBulkLoad -> BulkLoad,
        ///       lower_case_table_names != 0 -> CaseInsensitiveTableNames (the dialect's IdentifierComparer), max_allowed_packet -> MaxStatementBytes.
        ///       MySql 8.0.19+: upserts with a row alias (a MySqlDialect detail, not a capability); MariaDB 10.5+: InsertReturning + DeleteReturning;
        ///       Partitioning: always (InnoDB native partitioning, also on MariaDB 10/11).
        ///    innodb_stats_on_metadata=ON is logged as a warning (every metadata read would refresh statistics).
        /// 4. CREATE DATABASE IF NOT EXISTS `schema` CHARACTER SET .. COLLATE .. (resolved per flavor) when it is missing, unless read only or
        ///    the schema policy forbids it (then a missing schema is a startup error); errors are NOT swallowed.
        /// 5. The data source with the schema as default database, and the session prologue applied by its connection opened callback.
        /// 6. Session state, the same on every connection, applied when a physical connection is opened, and again only after a reset done by
        ///    CleanUpAsync (the pool doesn't reset: ConnectionReset=false; a reset reverts SET SESSION values to the globals):
        ///    SET SESSION sql_mode = 'STRICT_TRANS_TABLES,ERROR_FOR_DIVISION_BY_ZERO,NO_ZERO_DATE,NO_ZERO_IN_DATE,ONLY_FULL_GROUP_BY,NO_ENGINE_SUBSTITUTION',
        ///    time_zone = '+00:00', innodb_lock_wait_timeout = DbParams.LockWaitSeconds (+ SET SESSION TRANSACTION READ ONLY for DbParams.ReadOnly).
        ///    One round trip. The prologue is VERIFIED once at init (SELECT @@SESSION.sql_mode after applying it: a proxy or an init_connect that
        ///    rewrites it is a startup error, not silent truncation later).
        ///    The isolation is NOT a session setting: every transaction starts with SET TRANSACTION ISOLATION LEVEL x + START TRANSACTION (Snapshot:
        ///    START TRANSACTION WITH CONSISTENT SNAPSHOT at REPEATABLE READ). A single WRITE outside a transaction gets SET TRANSACTION ISOLATION
        ///    LEVEL READ COMMITTED in the same round trip (it only applies to the next transaction, here: that statement), plain SELECTs need
        ///    nothing (one consistent read either way). RunAsync always names its mode; DbTxMode.Default is READ COMMITTED (fewer gap locks).
        /// 7. lower_case_table_names is read: when != 0 catalog names (schemas and tables) are compared OrdinalIgnoreCase, and on every server two
        ///    bound names that differ only by case are rejected at bind with DbDefinitionException (they are one table on Windows and two on Linux).
        /// </summary>
        public override async ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(p);
            if (Source != null)
                throw new InvalidOperationException("The MySql provider is already initialized (one provider instance per Database)");
            Msg = msg;
            var port = p.Port > 0 ? p.Port : 3306;
            ServerText = String.Concat(ResolveServer(p.Server), ":", port.ToString(CultureInfo.InvariantCulture));
            var m = Typed(p);
            var schema = String.IsNullOrEmpty(p.Schema) ? null : p.Schema;
            DbServerInfo info;
            DbCapabilities caps;
            DbDialect dialect;
            await using (var init = BuildSource(BuildConnectionString(p, false), false))
            {
                await using var con = await ConnectAsync(init, p, ct);
                var vals = new String[ProbeNames.Length];
                var exists = false;
                await using (var cmd = con.CreateCommand())
                {
                    cmd.CommandText = ProbeSql;
                    cmd.Parameters.Add(new MySqlParameter("@p0", MySqlDbType.VarChar) { Value = (Object)schema ?? DBNull.Value });
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (await r.ReadAsync(ct))
                        for (var i = 0; i < vals.Length; ++i)
                            vals[i] = r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
                    await r.NextResultAsync(ct);
                    exists = await r.ReadAsync(ct);
                }
                var vars = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < vals.Length; ++i)
                    vars[ProbeNames[i]] = vals[i];
                var versionText = vals[0] ?? "";
                var comment = vals[1] ?? "";
                var flavor = versionText.IndexOf("MariaDB", StringComparison.OrdinalIgnoreCase) >= 0 || comment.IndexOf("MariaDB", StringComparison.OrdinalIgnoreCase) >= 0
                    ? DbServerFlavor.MariaDb
                    : comment.IndexOf("Percona", StringComparison.OrdinalIgnoreCase) >= 0 ? DbServerFlavor.MySqlCompatible : DbServerFlavor.MySql;
                var version = ParseVersion(versionText);
                var localInfile = On(vals[4]);
                var bulk = localInfile && BulkAllowed(m, p);
                caps = Profile(flavor, version, Int(vals[5]), bulk, Int(vals[7]), long.TryParse(vals[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pk) ? pk : 0, Int(vals[10]));
                info = new DbServerInfo
                {
                    VersionText = versionText,
                    Version = version,
                    Flavor = flavor,
                    Product = flavor == DbServerFlavor.MariaDb ? "MariaDB" : "MySQL",
                    CharSet = vals[2],
                    Collation = vals[3],
                    Variables = vars,
                    Capabilities = caps,
                };
                if (ForMariaDb && flavor != DbServerFlavor.MariaDb)
                    throw new DbUsageException(String.Concat("The MariaDb provider connected to ", info.ToText(), " on ", ServerText, ": use DbParams.Provider = \"MySql\" for MySQL servers"), DbUsageRule.UnknownProvider);
                // the probed flavor decides the forms (a MariaDB before 10.5 has no InsertReturning, CreateDialect would take it for MySql)
                dialect = new MySqlDialect(caps, m, ForMariaDb || flavor == DbServerFlavor.MariaDb);
                // Read only access (DbParams.ReadOnly, or a start that never changes the schema: no AutoEnsure and a policy that creates / alters
                // nothing, as a legacy read only config) only selects, and plain selects work on older servers: the warning is for writers
                var readsOnly = p.ReadOnly || (!p.AutoEnsure && p.SchemaPolicy != null && !p.SchemaPolicy.CreateTables && !p.SchemaPolicy.AltersExisting);
                if (!readsOnly && (flavor == DbServerFlavor.MariaDb ? version < new Version(10, 6) : version < new Version(8, 0)))
                    msg?.AddMessage(String.Concat("[", Name, "] ", info.ToText(), " is older than the supported versions (MySql 8.0+, MariaDB 10.6+): some statements may fail"), MessageLevels.Warning);
                if (!ForMariaDb && flavor == DbServerFlavor.MariaDb)
                    msg?.AddMessage(String.Concat("[MySql] ", info.ToText(), " is a MariaDB server: the MariaDB forms are used, DbParams.Provider = \"MariaDb\" names it explicitly"), MessageLevels.Info);
                if (On(vals[9]))
                    msg?.AddMessage("[MySql] innodb_stats_on_metadata is ON: every catalog read refreshes table statistics (slow on big schemas), turn it off on the server", MessageLevels.Warning);
                if (m.AllowBulkLoad == true && !localInfile)
                    msg?.AddMessage("[MySql] AllowBulkLoad is set but the server has local_infile=OFF: bulk loads use multi row INSERT statements", MessageLevels.Info);
                if (schema != null && !exists)
                {
                    if (p.ReadOnly || !(p.SchemaPolicy?.CreateSchema ?? true))
                        throw new DbStatementException(String.Concat("The schema `", schema, "` doesn't exist on ", ServerText, (p.ReadOnly ? " and the Database is read only" : " and the schema policy doesn't create schemas")),
                            null, DbErrorKind.TableMissing, "Init:Schema", null, null, "1049");
                    var w = new DbSqlWriter(dialect, 128);
                    String create;
                    try
                    {
                        dialect.CreateSchema(ref w, schema, true);
                        create = w.ToText();
                    }
                    finally
                    {
                        w.Dispose();
                    }
                    await using var cc = con.CreateCommand();
                    cc.CommandText = create;
                    try
                    {
                        await cc.ExecuteNonQueryAsync(ct);
                    }
                    catch (MySqlException ex)
                    {
                        throw new DbStatementException(String.Concat("Can't create the schema `", schema, "`: ", ex.Message), ex, Classify(ex), "Init:CreateSchema", null, null, ((int)ex.ErrorCode).ToString(CultureInfo.InvariantCulture));
                    }
                    msg?.AddMessage(String.Concat("[MySql] Created the schema `", schema, "`"), MessageLevels.Info);
                }
            }
            PrologueText = Prologue(dialect, p);
            var source = BuildSource(BuildConnectionString(p, true), true);
            try
            {
                await VerifyPrologueAsync(source, p, info.Flavor == DbServerFlavor.MariaDb || (info.Version.Major > 0 && info.Version < new Version(5, 7, 20)), ct);
            }
            catch
            {
                await source.DisposeAsync();
                throw;
            }
            Source = source;
            NoJsonType = info.Flavor == DbServerFlavor.MariaDb;
            Server = info;
            Capabilities = caps;
            Dialect = dialect;
            msg?.AddMessage(String.Concat("[MySql] Connected to ", info.ToText(), " on ", ServerText, schema == null ? "" : String.Concat(", schema `", schema, "`"),
                ", lock mode ", info.Variables["innodb_autoinc_lock_mode"] ?? "?", ", local_infile ", info.Variables["local_infile"] ?? "?",
                ", lower_case_table_names ", info.Variables["lower_case_table_names"] ?? "?"), MessageLevels.Debug);
        }

        /// <summary>
        /// Open one connection of the final data source (the callback applies the prologue) and read the session values back
        /// </summary>
        async ValueTask VerifyPrologueAsync(MySqlDataSource source, DbParams p, bool txReadOnly, CancellationToken ct)
        {
            await using var con = await source.OpenConnectionAsync(ct);
            await using var cmd = con.CreateCommand();
            // MariaDB before 11.1 and MySql before 5.7.20 only have tx_read_only (MySql 8 removed it)
            cmd.CommandText = txReadOnly
                ? "SELECT @@SESSION.sql_mode, @@SESSION.time_zone, @@SESSION.innodb_lock_wait_timeout, @@SESSION.tx_read_only"
                : "SELECT @@SESSION.sql_mode, @@SESSION.time_zone, @@SESSION.innodb_lock_wait_timeout, @@SESSION.transaction_read_only";
            String mode = null, zone = null, wait = null, ro = null;
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                if (await r.ReadAsync(ct))
                {
                    mode = r.IsDBNull(0) ? null : Convert.ToString(r.GetValue(0), CultureInfo.InvariantCulture);
                    zone = r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1), CultureInfo.InvariantCulture);
                    wait = r.IsDBNull(2) ? null : Convert.ToString(r.GetValue(2), CultureInfo.InvariantCulture);
                    ro = r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3), CultureInfo.InvariantCulture);
                }
            var want = Modes(MySqlDialect.SqlMode);
            var have = Modes(mode);
            String problem = null;
            if (!want.SetEquals(have))
                problem = String.Concat("sql_mode is '", mode, "', expected '", MySqlDialect.SqlMode, "'");
            else if (zone != "+00:00")
                problem = String.Concat("time_zone is '", zone, "', expected '+00:00'");
            else if (wait != p.LockWaitSeconds.ToString(CultureInfo.InvariantCulture))
                problem = String.Concat("innodb_lock_wait_timeout is ", wait, ", expected ", p.LockWaitSeconds.ToString(CultureInfo.InvariantCulture));
            else if (p.ReadOnly && !On(ro))
                problem = "the session is not read only";
            if (problem != null)
                throw new DbStatementException(String.Concat("The MySql session prologue didn't stick on ", ServerText, ": ", problem,
                    " (a proxy or init_connect rewrites session settings: the layer needs strict mode, UTC and its lock wait timeout)"), null, DbErrorKind.Unknown, "Init:Prologue", null, null, null);
        }

        #endregion//Init

        #region Connections and commands

        MySqlDataSource Ready()
        {
            var s = Source;
            if (s == null)
                throw new DbUsageException("The MySql provider isn't initialized (InitAsync) or was disposed", DbUsageRule.Disposed);
            return s;
        }

        /// <summary>
        /// A pooled connection of the data source (truly async); a new physical connection gets the session prologue on open
        /// </summary>
        public override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct) => await Ready().OpenConnectionAsync(ct);

        /// <summary>
        /// Reopens the MySqlConnection object a session closed (CloseConnectionAsync with keep): the same pooled physical connection lease as a new
        /// object (MySqlDataSource.OpenConnectionAsync is CreateConnection + OpenAsync), without a new MySqlConnection per session. A closed object
        /// holds no server session (Close returned it to the pool, a cleared pool discards it there), so reopening it leases a pooled one.
        /// </summary>
        public override ValueTask<DbConnection> OpenConnectionAsync(DbConnection closed, CancellationToken ct)
        {
            var source = Ready();
            var con = closed as MySqlConnection;
            if (con == null || con.State != System.Data.ConnectionState.Closed)
                con = source.CreateConnection();
            var t = con.OpenAsync(ct);
            if (t.IsCompletedSuccessfully)
                return ValueTask.FromResult<DbConnection>(con);
            return OpenedAsync(t, con);
        }

        static async ValueTask<DbConnection> OpenedAsync(Task open, MySqlConnection con)
        {
            await open;
            return con;
        }

        /// <summary>
        /// keep: MySqlConnection.CloseAsync (the physical connection goes back to the pool, the object can be reopened), else DisposeAsync
        /// </summary>
        public override ValueTask<bool> CloseConnectionAsync(DbConnection con, bool keep)
        {
            if (!keep || con is not MySqlConnection mc)
                return base.CloseConnectionAsync(con, false);
            var t = mc.CloseAsync();
            if (t.IsCompletedSuccessfully)
                return ValueTask.FromResult(true);
            return ClosedAsync(t);
        }

        static async ValueTask<bool> ClosedAsync(Task close)
        {
            await close;
            return true;
        }

        /// <summary>
        /// MySqlConnector's pool return (ConnectionReset=false) only checks that the session is connected, its pool generation (ClearPool) and
        /// its lifetime: a clean session can hold its open connection briefly (see DbProvider.HoldsConnections)
        /// </summary>
        internal override bool HoldsConnections => true;

        /// <summary>
        /// Undo what a session changed (DbSessionChanges, recorded by the session), in the session that made the change:
        /// - None: nothing (no round trip).
        /// - Settings only: ROLLBACK (a no op without an open transaction) + the prologue again, one round trip (the core reverts the other
        ///   settings it recorded through SetSessionAsync itself, in reverse order, see DbSessionState).
        /// - TempTables, Locks (GET_LOCK), Unknown (raw connection use, raw SET / LOCK / PREPARE ...): MySqlConnection.ResetConnectionAsync
        ///   (COM_RESET_CONNECTION: rolls back, drops temporary tables, releases GET_LOCK and table locks, reverts session variables, frees
        ///   prepared statements) + the prologue. Temp tables are reset as a whole: the flags don't name them, so bulk staging tables are not
        ///   kept across sessions.
        /// - IdentityInsert: SQL Server only, nothing to undo.
        /// A clean up that fails (or is cancelled) logs a warning and clears the pool of this data source: MySqlConnector then closes this
        /// connection when it is returned instead of pooling it (and the idle ones are reopened on demand). It never throws, except
        /// OperationCanceledException.
        /// </summary>
        public override async ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct)
        {
            if (changes == DbSessionChanges.None || con == null)
                return;
            var mc = (MySqlConnection)con;
            try
            {
                if ((changes & (DbSessionChanges.TempTables | DbSessionChanges.Locks | DbSessionChanges.Unknown)) != 0)
                {
                    await mc.ResetConnectionAsync(ct);
                    // the reset freed the server side prepared statements, but MySqlConnection.ResetConnectionAsync keeps the connector's cache
                    // of them (its pool's own reset clears it): the next PrepareAsync of the same text on this physical connection would find the
                    // stale handle and execute it ("Unknown prepared statement handler"). Without the internals the pool is cleared.
                    if (!MySqlPreparedCache.Forget(mc))
                        throw new InvalidOperationException("The connector's prepared statement cache can't be cleared after a connection reset");
                    await ApplyPrologueAsync(mc, false, ct);
                }
                else if ((changes & DbSessionChanges.Settings) != 0)
                    await ApplyPrologueAsync(mc, true, ct);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage("[MySql] Session clean up failed: the connection is closed instead of being pooled", ex, MessageLevels.Warning);
                try
                {
                    await MySqlConnection.ClearPoolAsync(mc, CancellationToken.None);
                }
                catch (Exception ex2)
                {
                    Msg?.AddMessage("[MySql] Clearing the connection pool failed", ex2, MessageLevels.Warning);
                }
                if (ex is OperationCanceledException)
                    throw;
            }
        }

        /// <summary>
        /// Positional ? placeholders when provably equivalent (MySqlConnector allocates two strings per named placeholder and text protocol
        /// execution, see <see cref="MySqlPositional"/>)
        /// </summary>
        public override String CommandText(String text, IReadOnlyList<DbParamInfo> ps) => MySqlPositional.Rewrite(text, ps);

        /// <summary>
        /// A MySqlCommand on the connection (the core sets text, parameters and the timeout; commands are cached per statement and connection)
        /// </summary>
        public override DbCommand CreateCommand(DbConnection con) => ((MySqlConnection)con).CreateCommand();

        /// <summary>
        /// A MySqlBatch on the connection: several statements in one packet, one result per batch command (each with its own LastInsertedId)
        /// </summary>
        public override DbBatch CreateBatch(DbConnection con) => ((MySqlConnection)con).CreateBatch();

        /// <summary>
        /// MySqlParameter has no generic form: value types box here (the only boxing point in the pipeline for MySql).
        /// MySqlDbType is set explicitly from the column type (no inference per execution). Values are bound as the adopted column wants them:
        /// Guid -> 16 big endian bytes (BINARY(16), the declared type) or "D" / "N" text (CHAR(36) / CHAR(32) columns), DateTime -> UTC (Local is
        /// converted, Unspecified taken as UTC), bool -> 1 / 0 (BIT(1): UInt64), TimeSpan -> ticks (BIGINT), enum -> name (text / ENUM columns) or
        /// the underlying number, null -> DBNull. Values already converted by a DbValueConverter (byte[], String, UInt64 ...) are bound as they are.
        /// </summary>
        public override void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type)
        {
            var dbType = MySqlValues.DbTypeOf(type, typeof(T));
            // MariaDB has no JSON type (an alias of LONGTEXT): a NULL typed JSON fails the prepared execution ("Incorrect arguments to
            // mysqld_stmt_execute"), the document is bound as text
            if (dbType == MySqlDbType.JSON && (NoJsonType || ForMariaDb))
                dbType = MySqlDbType.LongText;
            // positional text (MySqlPositional): no name, so the connector neither normalizes it into a new string nor indexes it
            var p = name == null ? new MySqlParameter { MySqlDbType = dbType } : new MySqlParameter(name, dbType);
            // a CHAR(32) guid column: "N" text (remembered on the parameter for SetParameter, SourceColumn is unused by commands)
            if (type.Length == 32 && (type.Kind == DbTypeKind.FixedString || type.Kind == DbTypeKind.String))
                p.SourceColumn = GuidCompact;
            p.Value = MySqlValues.ToValue(value, dbType, p.SourceColumn == GuidCompact ? 32 : 36);
            ((MySqlParameterCollection)target).Add(p);
        }

        const String GuidCompact = "guid:N";

        /// <summary>
        /// The server is a MariaDB server (no JSON type, also behind the MySql provider): JSON parameters are bound as LONGTEXT
        /// </summary>
        bool NoJsonType;

        /// <summary>
        /// The new value of a reused parameter, converted for the MySqlDbType it was created with (see AddParameter)
        /// </summary>
        public override void SetParameter<T>(DbParameter target, T value) => SetValue(target, value);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static void SetValue<T>(DbParameter target, T value)
        {
            var p = (MySqlParameter)target;
            var current = p.Value;
            if (MySqlValues.Holds(current, value) || MySqlValues.Overwrite(current, value, p.MySqlDbType))
                return;
            p.Value = MySqlValues.ToValue(value, p.MySqlDbType, p.SourceColumn == GuidCompact ? 32 : 36);
        }

        /// <summary>
        /// The typed setters (see DbProvider.ParamSetter): SetParameter&lt;T&gt; as a plain virtual call; String without the run time
        /// type tests of the shared generic code (a String is never reused or overwritten: ToValue is the value itself, null = DBNull)
        /// </summary>
        internal override DbParamSetter<T> ParamSetter<T>() => typeof(T) == typeof(String) ? (DbParamSetter<T>)(Object)StringSetter.Instance : Setter<T>.Instance;

        sealed class Setter<T> : DbParamSetter<T>
        {
            public static readonly Setter<T> Instance = new();

            public override void Set(DbParameter target, T value) => SetValue(target, value);
        }

        sealed class StringSetter : DbParamSetter<String>
        {
            public static readonly StringSetter Instance = new();

            public override void Set(DbParameter target, String value) => ((MySqlParameter)target).Value = value ?? (Object)DBNull.Value;
        }

        /// <summary>
        /// MySqlCommand.LastInsertedId: the id of the OK packet of the last statement (a multi row INSERT reports its FIRST id; an upsert that
        /// updated reports the existing id through the dialect's `Id` = LAST_INSERT_ID(`Id`)), 0 when nothing was generated
        /// </summary>
        public override long LastInsertedId(DbCommand command) => command is MySqlCommand c ? c.LastInsertedId : 0;

        /// <summary>
        /// MySqlConnector 3.0 exposes no LastInsertedId per MySqlBatchCommand: the statements of a batch are one packet to it, the id of the last OK
        /// packet with one is kept in the batch's FIRST command (see <see cref="MySqlBatchId"/>). 0 for the other commands and without the internals.
        /// Ids of several inserts in a batch need an id read in the batch (DbDialect.BatchProbe / BatchCollect).
        /// </summary>
        public override long LastInsertedId(DbBatchCommand command) => command is MySqlBatchCommand c ? MySqlBatchId.Read(c) : 0;

        /// <summary>
        /// See <see cref="MySqlBatchId"/>
        /// </summary>
        internal override bool BatchLastId => MySqlBatchId.Available;

        /// <summary>
        /// Hot statements are prepared (binary protocol: no SQL text parse / value formatting per execution, typed row decoding). 128 distinct
        /// statements per Database at most: max_prepared_stmt_count (16382 by default) is server wide, 128 x 100 connections stays below it.
        /// </summary>
        public override int PrepareLimit => 128;

        /// <summary>
        /// MySqlCommand.PrepareAsync: MySqlConnector keeps prepared statements per server session by text (a no op when already prepared there,
        /// cleared by a connection reset)
        /// </summary>
        public override ValueTask PrepareAsync(DbCommand command, CancellationToken ct) => new ValueTask(command.PrepareAsync(ct));

        #endregion//Connections and commands

        #region Errors

        /// <summary>
        /// MySqlException.ErrorCode: 1792 / 1290 / 1836 ReadOnly, 1526 (no partition for the row) / 1735 (unknown partition) / 1747 PartitionMissing,
        /// 1062 / 1586 / 1022 DuplicateKey, 1213 Deadlock, 1205 / 3572 (NOWAIT) LockTimeout, 1146 / 1051 / 1049 TableMissing, 1054 ColumnMissing,
        /// 1406 / 1264 / 1690 / 1265 / 1366 / 1292 DataTooLong (string / number out of range, a value that can't be stored), 1048 / 1364 NullViolation,
        /// 1451 / 1452 / 1216 / 1217 ForeignKey, 1142 / 1143 / 1044 / 1227 / 1370 Permission, 1064 / 1149 Syntax, CommandTimeoutExpired / 3024
        /// (max_execution_time) / 1317 (interrupted) / 1969 (MariaDB max_statement_time) CommandTimeout, 1045 (access denied: wrong credentials) /
        /// 1040 / 1203 / 1129 / 1130 / 2002 / 2003 / UnableToConnectToHost ConnectionFailed, 2006 / 2013 / 1053 / 4031 / 1927 and I/O errors
        /// ConnectionLost. The layer's own exceptions keep their Kind; inner exceptions are searched.
        /// </summary>
        public override DbErrorKind Classify(Exception ex)
            => ClassifyCore(ex);

        /// <summary> MySql / MariaDB: the server error number (1062, 1213, ...) rather than the SQLSTATE (23000 covers many errors) </summary>
        public override String ErrorCode(Exception ex)
            => ex is MySqlException m && m.Number != 0 ? m.Number.ToString(CultureInfo.InvariantCulture) : base.ErrorCode(ex);

        DbErrorKind ClassifyCore(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is DbException d)
                    return d.Kind;
                if (e is MySqlException m)
                {
                    if (m.ErrorCode == MySqlErrorCode.CommandTimeoutExpired)
                        return DbErrorKind.CommandTimeout;
                    if (m.ErrorCode == MySqlErrorCode.UnableToConnectToHost)
                        return DbErrorKind.ConnectionFailed;
                    var k = ClassifyCode((int)m.ErrorCode);
                    if (k != DbErrorKind.Unknown)
                        return k;
                    // MySql 5.7 ER_FILSORT_ABORT wraps a MAX_EXECUTION_TIME / KILL QUERY interrupt during a filesort ("Sort aborted: Query execution
                    // was interrupted, maximum statement execution time exceeded"); 8.0 reports 3024. Other 1028 causes (sort memory) stay Unknown.
                    if ((int)m.ErrorCode == 1028 && m.Message.Contains("interrupted", StringComparison.OrdinalIgnoreCase))
                        return DbErrorKind.CommandTimeout;
                    // MariaDB ER_CONSTRAINT_FAILED of a column level CHECK ("CONSTRAINT `t.c` failed for ..."): the json_valid check the
                    // server adds to a JSON (LONGTEXT) column, the layer declares no other column checks
                    if ((int)m.ErrorCode == 4025 && m.Message.StartsWith("CONSTRAINT `", StringComparison.Ordinal) && m.Message.IndexOf('.', 12) is var dot and > 0
                        && dot < m.Message.IndexOf('`', 12))
                        return DbErrorKind.InvalidJson;
                    continue;
                }
                if (e is IOException || e is SocketException)
                    return DbErrorKind.ConnectionLost;
                if (e is TimeoutException)
                    return DbErrorKind.CommandTimeout;
            }
            return DbErrorKind.Unknown;
        }

        /// <summary>
        /// A MySql / MariaDB server or client error number as an error kind (Unknown when unmapped)
        /// </summary>
        internal DbErrorKind ClassifyCode(int code)
        {
            switch (code)
            {
                case 1062:
                case 1586:
                case 1022:
                    return DbErrorKind.DuplicateKey;
                case 1213:
                    return DbErrorKind.Deadlock;
                // MariaDB innodb_snapshot_isolation: "Record has changed since last read" (a Snapshot write conflict)
                case 1020:
                    return DbErrorKind.Serialization;
                case 1205:
                case 3572:
                    return DbErrorKind.LockTimeout;
                case 1146:
                case 1051:
                case 1049:
                    return DbErrorKind.TableMissing;
                case 1054:
                    return DbErrorKind.ColumnMissing;
                case 1064:
                case 1149:
                    return DbErrorKind.Syntax;
                case 3140:
                case 3141:
                case 3143:
                    return DbErrorKind.InvalidJson;
                case 1406:
                case 1264:
                case 1690:
                case 1265:
                case 1366:
                case 1292:
                // a JSON index refusing a value (multi valued: an element too long / null / an object / a nested array)
                case 3751:
                case 3907:
                case 3903:
                case 3908:
                    return DbErrorKind.DataTooLong;
                case 1048:
                case 1364:
                case 1263:
                    return DbErrorKind.NullViolation;
                case 1451:
                case 1452:
                case 1216:
                case 1217:
                    return DbErrorKind.ForeignKey;
                case 1044:
                case 1142:
                case 1143:
                case 1227:
                case 1370:
                    return DbErrorKind.Permission;
                case 1792:
                case 1290:
                case 1836:
                    return DbErrorKind.ReadOnly;
                case 1526:
                case 1735:
                case 1747:
                    return DbErrorKind.PartitionMissing;
                case 3024:
                case 1317:
                case 1969:
                    return DbErrorKind.CommandTimeout;
                case 1045:
                case 1040:
                case 1203:
                case 1129:
                case 1130:
                case 2002:
                case 2003:
                case 2005:
                    return DbErrorKind.ConnectionFailed;
                case 2006:
                case 2013:
                case 1053:
                case 1927:
                case 4031:
                    return DbErrorKind.ConnectionLost;
            }
            return DbErrorKind.Unknown;
        }

        #endregion//Errors

        /// <summary>
        /// MySqlBulkCopy (LOAD DATA LOCAL INFILE) fed by a DbDataReader adapter over the rows (no DataTable), null unless the server has
        /// local_infile=ON and the params allow it (DbCapabilities.BulkLoad): the core then uses multi row INSERT statements.
        /// </summary>
        public override IDbBulkLoader GetBulkLoader() => Capabilities?.BulkLoad == true ? (Bulk ??= new MySqlBulkLoader(this)) : null;

        /// <summary>
        /// information_schema.ROUTINES (a FUNCTION of the schema, names are case insensitive) and the number of its parameters
        /// (information_schema.PARAMETERS, position 0 is the result)
        /// </summary>
        internal override async ValueTask<String> CheckFunctionAsync(DbSession s, String schema, String name, int arity, String requires, CancellationToken ct)
        {
            var m = DbSqlHandler.Marker.ToString();
            var rows = await DbCatalogQuery.RowsAsync(s, String.Concat(
                "SELECT (SELECT COUNT(*) FROM information_schema.PARAMETERS p WHERE p.SPECIFIC_SCHEMA = r.ROUTINE_SCHEMA AND p.SPECIFIC_NAME = r.SPECIFIC_NAME AND p.ORDINAL_POSITION > 0)",
                " FROM information_schema.ROUTINES r WHERE r.ROUTINE_TYPE = 'FUNCTION' AND r.ROUTINE_SCHEMA = ", m, " AND r.ROUTINE_NAME = ", m), [schema, name], ct);
            if (rows.Count == 0)
                return String.Concat("the function `", schema, "`.`", name, "` doesn't exist (information_schema.ROUTINES)");
            var n = Convert.ToInt32(rows[0][0], CultureInfo.InvariantCulture);
            return n == arity ? null : String.Concat("the function `", schema, "`.`", name, "` takes ", n.ToString(CultureInfo.InvariantCulture), " arguments, the mapping ", arity.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Dispose the data source (closes the pooled connections); a provider that was never initialized has nothing to dispose
        /// </summary>
        public override async ValueTask DisposeAsync()
        {
            var s = Source;
            Source = null;
            if (s != null)
                await s.DisposeAsync();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the server and state of this provider
        /// </summary>
        public override String ToString() => Source == null
            ? (Server == null ? "MySql provider (not initialized, default profile)" : "MySql provider (disposed)")
            : String.Concat("MySql provider: ", Server?.ToText(), " on ", ServerText, ", bulk ", Capabilities?.BulkLoad == true ? "native" : "statements",
                ", identities ", Capabilities?.IdentityContiguous == true ? "contiguous" : "per row", ", names ", Capabilities?.CaseInsensitiveTableNames == true ? "case insensitive" : "exact");
#endif//DEBUG
    }
}
