using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// PostgreSql provider on Npgsql 11 (NpgsqlDataSource, NpgsqlBatch, binary COPY, typed parameters without boxing).
    /// </summary>
    /// <remarks>
    /// Lifetime: created by <c>Database.Start</c> (the constructor opens nothing, see <see cref="DbProvider"/>), <see cref="InitAsync"/> creates the
    /// NpgsqlDataSource (the pool) and probes the server, <see cref="DisposeAsync"/> disposes it. Thread safe after init: the data source is the pool,
    /// every other member is stateless. Credentials only come from the params (CredFile / User / Password through CredentialParams) and are never logged.
    /// </remarks>
    public sealed class PostgreSqlDbProvider : DbProvider
    {
        public override String Name => "PostgreSql";

        /// <summary>
        /// A provider: nothing is opened (the rule of DbProvider), the dialect of the declared default profile is ready for offline rendering
        /// </summary>
        public PostgreSqlDbProvider()
        {
            Dialect = CreateDialect(DefaultCapabilities, null);
        }

        /// <summary>
        /// A PostgreSqlDialect for the profile. Settings come from p when it is a PostgreSqlDbParams, else from p.ProviderOptions (same
        /// property names), else the defaults.
        /// </summary>
        public override DbDialect CreateDialect(DbCapabilities caps, DbParams p) => new PostgreSqlDialect(caps ?? DefaultCapabilities, Typed(p));

        /// <summary>
        /// The PostgreSql settings of any DbParams: the typed class itself, or a PostgreSqlDbParams filled from p.ProviderOptions (never a blind cast)
        /// </summary>
        internal static PostgreSqlDbParams Typed(DbParams p)
        {
            if (p == null)
                return null;
            if (p is PostgreSqlDbParams t)
                return t;
            var r = new PostgreSqlDbParams { TextOrder = p.TextOrder, LockWaitSeconds = p.LockWaitSeconds };
            var o = p.ProviderOptions;
            if (o == null)
                return r;
            String V(String k) => o.TryGetValue(k, out var v) ? v : null;
            int I(String k, int def) => int.TryParse(V(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
            r.TextCollation = V(nameof(PostgreSqlDbParams.TextCollation));
            r.CaseInsensitiveCollation = V(nameof(PostgreSqlDbParams.CaseInsensitiveCollation)) ?? r.CaseInsensitiveCollation;
            var ts = V(nameof(PostgreSqlDbParams.Tablespaces));
            if (ts != null)
                r.Tablespaces = ts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            r.AutoPrepareMinUsages = I(nameof(PostgreSqlDbParams.AutoPrepareMinUsages), r.AutoPrepareMinUsages);
            r.MaxAutoPrepare = I(nameof(PostgreSqlDbParams.MaxAutoPrepare), r.MaxAutoPrepare);
            return r;
        }

        #region Capabilities

        /// <summary>
        /// The capability profile of a server version (server_version_num, ex: 160004). Everything the library needs exists from PostgreSql 12;
        /// the version dependent answers are declarative partitioning (10), hash partitions / DEFAULT partitions / INCLUDE columns (11),
        /// DETACH PARTITION CONCURRENTLY (14) and ANY_VALUE (16).
        /// </summary>
        internal static DbCapabilities BuildCapabilities(int versionNum)
        {
            var major = versionNum / 10000;
            var kinds = DbPartitionKinds.None;
            if (major >= 10)
                kinds = DbPartitionKinds.Range | DbPartitionKinds.List | DbPartitionKinds.SubPartitions;
            if (major >= 11)
                kinds |= DbPartitionKinds.Hash;
            return new DbCapabilities
            {
                MaxParameters = 65535,
                ReadersNeverBlock = true,
                Snapshot = true,
                PoolKeepsSessionState = true,
                ServerStatementTimeout = true,
                Returning = DbReturning.InStatement,
                ListParameters = true,
                Regex = true,
                FullText = true,
                PartitionKinds = kinds,
                OverflowPartition = major >= 11,
                OnlinePartitionDrop = major >= 14,
                IdentityContiguous = false,
                OneRowPerKeyPerStatement = true,
                TrailingSpacesSignificant = true,
                GreatestLeast = true,
                MaxIdentifierLength = 63,
                MaxIndexKeyBytes = 2704,
                MaxVarcharLength = 10485760,
                RowLocks = true,
                MaxInListItems = 0,
                MultiRowReturning = true,
                Schemas = true,
                Routines = true,
                AlterColumnNeedsRebuild = true,
                Deviations = DbDeviations.FullTextLinguistics | DbDeviations.CaseInsensitiveOrder,
                TransactionalDdl = true,
                ErrorEndsTransaction = true,
                InsertReturning = true,
                UpdateReturning = true,
                DeleteReturning = true,
                BulkLoad = true,
                Partitioning = major >= 10,
                PartitionDataDirectory = major >= 10,
                DetachConcurrently = major >= 14,
                Json = true,
                DescendingIndices = true,
                FunctionalIndices = true,
                PartialIndices = true,
                IncludeColumns = major >= 11,
                CheckConstraints = true,
                InstantAddColumn = true,
                WindowFunctions = true,
                Cte = true,
                SkipLocked = true,
                AnyValue = major >= 16,
                SimpleCaseMapping = major >= 17,
                MaxStatementBytes = 1024L * 1024 * 1024,
            };
        }

        static readonly DbCapabilities Default16 = BuildCapabilities(160000);

        /// <summary>
        /// The PostgreSql 16 profile (used before init and offline): TransactionalDdl, InsertReturning / UpdateReturning / DeleteReturning,
        /// MultiRowReturning, ListParameters, RowLocks, Schemas, Routines, DetachConcurrently, AnyValue,
        /// OneRowPerKeyPerStatement, MaxParameters 65535, MaxIdentifierLength 63, BulkLoad (binary COPY).
        /// </summary>
        public override DbCapabilities DefaultCapabilities => Default16;

        /// <summary>
        /// The profile of a PostgreSql major version (offline rendering, ex: DbFake.Start(script, new PostgreSqlDbProvider(),
        /// PostgreSqlDbProvider.Profile(17)) renders Sql.Lower with pg_c_utf8)
        /// </summary>
        public static DbCapabilities Profile(int major) => BuildCapabilities(major * 10000);

        #endregion//Capabilities

        #region Connection string

        const int DefaultPort = 5432;

        /// <summary>
        /// The maintenance database every PostgreSql server has (init connects to it to create the target database)
        /// </summary>
        internal const String MaintenanceDatabase = "postgres";

        /// <summary>
        /// Built with NpgsqlConnectionStringBuilder from any DbParams (PostgreSql settings from PostgreSqlDbParams when p is one, else from
        /// p.ProviderOptions). Always sets No Reset On Close = true (the session undoes its own changes, see DbProvider.CleanUpAsync: no DISCARD ALL
        /// per open), Max Auto Prepare / Auto Prepare Min Usages, Application Name. Npgsql 11 removed multiplexing, so it's not exposed.
        /// withSchema: false = the "postgres" maintenance database (init creates the target database).
        /// </summary>
        /// <remarks>
        /// Session state is set ONCE as startup options (the single place): <c>-c search_path=schema -c TimeZone=UTC -c lock_timeout=Ns</c>
        /// (plus <c>default_transaction_read_only=on</c> for a read only Database). They are the reset values of the session, so RESET ALL in
        /// CleanUpAsync returns to them. The result contains the password: never log it (use <see cref="PostgreSqlDbParams.ToText"/>).
        /// </remarks>
        /// <exception cref="DbUsageException">The credentials file is missing or malformed (<see cref="DbUsageRule.CredFile"/>)</exception>
        public override String BuildConnectionString(DbParams p, bool withSchema)
        {
            ArgumentNullException.ThrowIfNull(p);
            var t = Typed(p);
            var b = new NpgsqlConnectionStringBuilder
            {
                Host = ResolveServer(p.Server),
                Port = p.Port <= 0 ? DefaultPort : p.Port,
                Database = withSchema ? TargetDatabase(p) : MaintenanceDatabase,
                ApplicationName = String.IsNullOrEmpty(p.ApplicationName) ? EnvInfo.AppName : p.ApplicationName,
                CommandTimeout = Math.Max(0, p.TimeoutSeconds),
                SslMode = ToSslMode(p.TlsMode),
                NoResetOnClose = true,
                Enlist = false,
                TcpKeepAlive = true,
                // bulk writes (unnest arrays, COPY) fill it: fewer socket writes than with the default 8 KB
                WriteBufferSize = 32768,
            };
            Credentials(p, b);
            Pool(p, b);
            if (t.AutoPrepareMinUsages > 0 && t.MaxAutoPrepare > 0)
            {
                b.MaxAutoPrepare = t.MaxAutoPrepare;
                b.AutoPrepareMinUsages = t.AutoPrepareMinUsages;
            }
            else
                b.MaxAutoPrepare = 0;
            b.Options = Options(p, withSchema ? p.Schema : null);
            return b.ConnectionString;
        }

        /// <summary>
        /// The database to connect to: DbParams.Database, else the schema (a PostgreSql "database AND schema" of one name)
        /// </summary>
        internal static String TargetDatabase(DbParams p) => !String.IsNullOrEmpty(p.Database) ? p.Database : p.Schema;

        static void Pool(DbParams p, NpgsqlConnectionStringBuilder b)
        {
            var max = p.MaxPoolSize > 0 ? p.MaxPoolSize : 100;
            b.MaxPoolSize = max;
            b.MinPoolSize = Math.Clamp(p.MinPoolSize, 0, max);
            b.ConnectionLifetime = Math.Max(0, p.ConnectionLifeTime);
        }

        static NpgsqlConnectionStringBuilder Credentials(DbParams p, NpgsqlConnectionStringBuilder b)
        {
            try
            {
                // A credentials file must be valid, inline values may be empty (trust / peer / certificate authentication)
                p.GetUserPassword(out var user, out var password, !String.IsNullOrEmpty(p.CredFile));
                if (user.Length > 0)
                    b.Username = user;
                if (password.Length > 0)
                    b.Password = password;
            }
            catch (Exception ex)
            {
                // The messages of CredentialParams name the file, never its content
                throw new DbUsageException(ex.Message, DbUsageRule.CredFile);
            }
            return b;
        }

        static SslMode ToSslMode(String mode)
        {
            if (String.IsNullOrEmpty(mode))
                return SslMode.Disable;
            switch (mode.Trim().ToLowerInvariant())
            {
                case "none":
                case "disable":
                case "disabled":
                    return SslMode.Disable;
                case "preferred":
                case "prefer":
                    return SslMode.Prefer;
                case "required":
                case "require":
                    return SslMode.Require;
                case "verifyca":
                    return SslMode.VerifyCA;
                case "verifyfull":
                    return SslMode.VerifyFull;
            }
            throw new ArgumentOutOfRangeException(nameof(DbParams.TlsMode), mode, "Unknown Tls mode, use None, Preferred, Required, VerifyCA or VerifyFull");
        }

        /// <summary>
        /// The startup options (the single place of session settings): search_path (the schema, quoted when it isn't a plain lower case name), UTC,
        /// lock_timeout, and a read only default transaction for a read only Database. Spaces and backslashes are escaped for the options syntax.
        /// </summary>
        static String Options(DbParams p, String schema)
        {
            var o = new System.Text.StringBuilder(96);
            if (!String.IsNullOrEmpty(schema))
                o.Append("-c search_path=").Append(EscapeOption(SearchPathItem(schema))).Append(' ');
            o.Append("-c TimeZone=UTC -c lock_timeout=").Append(Math.Max(0, p.LockWaitSeconds).ToString(CultureInfo.InvariantCulture)).Append('s');
            if (p.ReadOnly)
                o.Append(" -c default_transaction_read_only=on");
            return o.ToString();
        }

        static String SearchPathItem(String schema)
        {
            var plain = schema.Length > 0 && (schema[0] == '_' || (schema[0] >= 'a' && schema[0] <= 'z'));
            if (plain)
                foreach (var c in schema)
                    if (!(c == '_' || c == '$' || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                    {
                        plain = false;
                        break;
                    }
            return plain ? schema : String.Concat("\"", schema.Replace("\"", "\"\""), "\"");
        }

        static String EscapeOption(String v) => v.Replace("\\", "\\\\").Replace(" ", "\\ ");

        /// <summary>
        /// The server address: null = localhost; a path to a file = its first non comment line; $(Variables) are resolved (PathTemplate)
        /// </summary>
        static String ResolveServer(String server)
        {
            if (String.IsNullOrWhiteSpace(server))
                return "localhost";
            server = server.Trim();
            if (server.Contains("$(", StringComparison.Ordinal))
                server = PathTemplate.Resolve(server);
            if (server.IndexOf('/') >= 0 || server.IndexOf('\\') >= 0)
            {
                var fn = EnvInfo.MakeAbsoulte(server);
                if (File.Exists(fn))
                    foreach (var line in File.ReadLines(fn))
                    {
                        var l = line.Trim();
                        if (l.Length > 0 && l[0] != '#')
                            return l;
                    }
            }
            return server;
        }

        #endregion//Connection string

        PostgreSqlSchemaReader Reader;

        public override DbSchemaReader SchemaReader => Reader ??= new PostgreSqlSchemaReader();

        NpgsqlDataSource Source;
        IMessageHost Msg;

        #region Init

        /// <summary>
        /// 1. Connect to the "postgres" maintenance database with retry (DbParams.InitRetrySeconds), CREATE DATABASE if missing (cannot run in a transaction, not "IF NOT EXISTS": checked via pg_database).
        /// 2. NpgsqlDataSourceBuilder for the target database (logging through the message host).
        /// 3. One batch: version, encoding, collation, extensions, ICU, recovery state -> DbServerInfo / DbCapabilities
        ///    (DetachConcurrently PG14+, AnyValue PG16+, hash / default partitions PG11+).
        /// 4. Unless ReadOnly / the policy forbids it, and only if the catalog says they are missing: CREATE SCHEMA "schema"; CREATE COLLATION for case insensitive
        ///    text (a concurrent instance creating the same object = unique violation 23505 / 42P06 / 42P07 / 42710, treated as success).
        /// 5. Session state as STARTUP OPTIONS on the data source (they survive DISCARD ALL / connection reset, no extra round trip):
        ///    Options = "-c search_path=schema -c TimeZone=UTC -c lock_timeout=DbParams.LockWaitSeconds s",
        ///    Application Name = DbParams.ApplicationName (shows in pg_stat_activity).
        ///    The isolation is per transaction, never a session option: BEGIN ISOLATION LEVEL x (READ COMMITTED is also the PostgreSql default for
        ///    single statements).
        /// </summary>
        public override async ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(p);
            if (Source != null)
                throw new InvalidOperationException("The PostgreSql provider is already initialized");
            Msg = msg;
            var t = Typed(p);
            var database = TargetDatabase(p);
            if (String.IsNullOrEmpty(database))
                throw new ArgumentException("DbParams.Schema (or Database) must name the database", nameof(p));
            if (!p.ReadOnly)
                await EnsureDatabaseAsync(p, database, msg, ct);
            var b = new NpgsqlDataSourceBuilder(BuildConnectionString(p, true));
            if (msg != null)
                b.UseLoggerFactory(new PostgreSqlLogging(msg));
            var source = b.Build();
            try
            {
                var (info, caps) = await ProbeAsync(source, p, ct);
                Source = source;
                Server = info;
                Capabilities = caps;
                Dialect = CreateDialect(caps, p);
                if (!p.ReadOnly)
                    await EnsureSchemaAsync(p, t, msg, ct);
                msg?.AddMessage(String.Concat("PostgreSql ", info.VersionText, " ready: ", p.ToText()), MessageLevels.Info);
            }
            catch
            {
                Source = null;
                await source.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Connect to the maintenance database (retrying while the server starts) and create the target database when it is missing
        /// </summary>
        async ValueTask EnsureDatabaseAsync(DbParams p, String database, IMessageHost msg, CancellationToken ct)
        {
            var cs = new NpgsqlConnectionStringBuilder(BuildConnectionString(p, false)) { Pooling = false };
            var time = p.Time ?? TimeProvider.System;
            var until = time.GetUtcNow().AddSeconds(Math.Max(0, p.InitRetrySeconds));
            var delay = TimeSpan.FromMilliseconds(250);
            for (; ; )
            {
                try
                {
                    await using var con = new NpgsqlConnection(cs.ConnectionString);
                    await con.OpenAsync(ct);
                    await using var cmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = $1", con);
                    cmd.Parameters.Add(new NpgsqlParameter<String> { TypedValue = database, NpgsqlDbType = NpgsqlDbType.Text });
                    if (await cmd.ExecuteScalarAsync(ct) != null)
                        return;
                    cmd.Parameters.Clear();
                    // the defaults (never inherited from a template that may be SQL_ASCII / a slow locale): UTF8, and on 17+ the builtin C.UTF-8
                    // locale (code point order like COLLATE "C", full Unicode character classes, no ICU / libc dependency); lz4 TOAST
                    // compression where the server was built with it (faster than pglz, about the same size)
                    cmd.CommandText = "SELECT current_setting('server_version_num')::int, EXISTS (SELECT 1 FROM pg_settings WHERE name = 'default_toast_compression' AND 'lz4' = ANY(enumvals))";
                    int num;
                    bool lz4;
                    await using (var pr = await cmd.ExecuteReaderAsync(ct))
                    {
                        await pr.ReadAsync(ct);
                        num = pr.GetInt32(0);
                        lz4 = pr.GetBoolean(1);
                    }
                    cmd.CommandText = CreateDatabaseSql(database, num);
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(ct);
                        if (lz4)
                        {
                            cmd.CommandText = String.Concat("ALTER DATABASE ", QuoteIdentifier(database), " SET default_toast_compression = 'lz4'");
                            await cmd.ExecuteNonQueryAsync(ct);
                        }
                        msg?.AddMessage(String.Concat("Created PostgreSql database ", database), MessageLevels.Info);
                    }
                    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
                    {
                        // created by a concurrent instance
                    }
                    return;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName || ex.SqlState == PostgresErrorCodes.InsufficientPrivilege || ex.SqlState == PostgresErrorCodes.InvalidAuthorizationSpecification)
                {
                    // No maintenance database / no right to look at it (managed servers): the target database must exist, connecting to it tells
                    msg?.AddMessage("The maintenance database is not accessible, assuming that the database exists", MessageLevels.Warning);
                    return;
                }
                catch (Exception ex) when (IsTransient(ex) && time.GetUtcNow() < until)
                {
                    msg?.AddMessage(String.Concat("Waiting for PostgreSql (", ex.GetType().Name, ")"), MessageLevels.Debug);
                    await Task.Delay(delay, time, ct);
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
                }
            }
        }

        /// <summary>
        /// CREATE DATABASE "d" ENCODING 'UTF8' TEMPLATE template0, on PostgreSql 17+ also LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8'
        /// (the fastest full Unicode locale: code point order, Unicode case mapping / character classes; the text columns state COLLATE "C"
        /// explicitly anyway)
        /// </summary>
        internal static String CreateDatabaseSql(String database, int serverVersionNum)
            => String.Concat("CREATE DATABASE ", QuoteIdentifier(database), " ENCODING 'UTF8' TEMPLATE template0",
                serverVersionNum >= 170000 ? " LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8'" : "");

        static bool IsTransient(Exception ex)
        {
            if (ex is PostgresException pe)
                return pe.SqlState == PostgresErrorCodes.CannotConnectNow || pe.SqlState == PostgresErrorCodes.TooManyConnections || pe.IsTransient;
            if (ex is NpgsqlException ne)
                return ne.IsTransient || ne.InnerException is SocketException or IOException or TimeoutException;
            return ex is SocketException or TimeoutException or IOException;
        }

        /// <summary>
        /// Everything the probe needs, in one batch: version, server_version_num, encoding, collation of the database, recovery state,
        /// installed extensions, ICU availability, time zone
        /// </summary>
        const String ProbeSql = """
            SELECT version(), current_setting('server_version'), current_setting('server_version_num'), current_setting('server_encoding'),
                   (SELECT datcollate FROM pg_database WHERE datname = current_database()), pg_is_in_recovery(), current_setting('TimeZone'),
                   current_setting('lock_timeout'), current_setting('max_connections'), current_setting('search_path'),
                   EXISTS (SELECT 1 FROM pg_collation WHERE collprovider = 'i'), current_user::text
            """;

        const String ExtensionsSql = "SELECT extname::text FROM pg_extension ORDER BY extname";

        async ValueTask<(DbServerInfo Info, DbCapabilities Caps)> ProbeAsync(NpgsqlDataSource source, DbParams p, CancellationToken ct)
        {
            var vars = new Dictionary<String, String>(StringComparer.Ordinal);
            String text, ver, enc, coll;
            int num;
            await using var con = await source.OpenConnectionAsync(ct);
            await using var batch = new NpgsqlBatch(con)
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand(ProbeSql),
                    new NpgsqlBatchCommand(ExtensionsSql),
                }
            };
            await using var r = await batch.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw new InvalidOperationException("The PostgreSql probe returned no row");
            text = r.GetString(0);
            ver = r.GetString(1);
            num = int.Parse(r.GetString(2), NumberStyles.Integer, CultureInfo.InvariantCulture);
            enc = r.GetString(3);
            coll = r.IsDBNull(4) ? null : r.GetString(4);
            vars["server_version_num"] = r.GetString(2);
            vars["server_encoding"] = enc;
            vars["in_recovery"] = r.GetBoolean(5) ? "on" : "off";
            vars["TimeZone"] = r.GetString(6);
            vars["lock_timeout"] = r.GetString(7);
            vars["max_connections"] = r.GetString(8);
            vars["search_path"] = r.GetString(9);
            vars["icu"] = r.GetBoolean(10) ? "on" : "off";
            vars["user"] = r.GetString(11);
            await r.NextResultAsync(ct);
            var ext = new List<String>();
            while (await r.ReadAsync(ct))
                ext.Add(r.GetString(0));
            vars["extensions"] = String.Join(",", ext);
            if (num < 100000)
                throw new NotSupportedException(String.Concat("PostgreSql ", ver, " is not supported, the minimum is 12 (10 and 11 work with reduced features)"));
            if (!String.Equals(enc, "UTF8", StringComparison.OrdinalIgnoreCase))
                Msg?.AddMessage(String.Concat("The PostgreSql database encoding is ", enc, ", UTF8 is required to store every string"), MessageLevels.Warning);
            // Virtual generated columns (PG18+) are reported by the schema reader (attgenerated 'v'), there is no capability flag for them
            var compatible = text.Contains("CockroachDB", StringComparison.OrdinalIgnoreCase);
            var caps = BuildCapabilities(num);
            var info = new DbServerInfo
            {
                VersionText = ver,
                Version = ParseVersion(num),
                Flavor = compatible ? DbServerFlavor.PostgreSqlCompatible : DbServerFlavor.PostgreSql,
                Product = compatible ? "CockroachDB" : "PostgreSQL",
                CharSet = enc,
                Collation = coll,
                Variables = vars,
                Capabilities = caps,
            };
            return (info, caps);
        }

        static Version ParseVersion(int num)
        {
            // 10+: MMmmmm (160004 = 16.4), before 10: MMmmpp
            var major = num / 10000;
            return new Version(major, num % 10000);
        }

        /// <summary>
        /// CREATE SCHEMA and the case insensitive collation, only when the catalog says they are missing (no lock, no DDL for an existing schema)
        /// </summary>
        async ValueTask EnsureSchemaAsync(DbParams p, PostgreSqlDbParams t, IMessageHost msg, CancellationToken ct)
        {
            var schema = p.Schema;
            if (String.IsNullOrEmpty(schema) || p.SchemaPolicy?.CreateSchema == false)
                return;
            await using var con = await Source.OpenConnectionAsync(ct);
            if (!await ExistsAsync(con, "SELECT 1 FROM pg_namespace WHERE nspname = $1", schema, null, ct))
            {
                await TryCreateAsync(con, String.Concat("CREATE SCHEMA ", QuoteIdentifier(schema)), msg, ct);
                msg?.AddMessage(String.Concat("Created PostgreSql schema ", schema), MessageLevels.Info);
            }
            var ci = t?.CaseInsensitiveCollation;
            if (String.IsNullOrEmpty(ci) || Server.Version.Major < 12)
                return;
            if (!await ExistsAsync(con, "SELECT 1 FROM pg_collation c JOIN pg_namespace n ON n.oid = c.collnamespace WHERE c.collname = $1 AND n.nspname = $2", ci, schema, ct))
                try
                {
                    await TryCreateAsync(con, String.Concat("CREATE COLLATION IF NOT EXISTS ", QuoteIdentifier(schema), ".", QuoteIdentifier(ci),
                        " (provider = icu, locale = 'und-u-ks-level2', deterministic = false)"), msg, ct);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.FeatureNotSupported || ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
                {
                    msg?.AddMessage("The server has no ICU support: case insensitive text columns are not available", MessageLevels.Warning);
                }
        }

        static async ValueTask<bool> ExistsAsync(NpgsqlConnection con, String sql, String a, String b, CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand(sql, con);
            cmd.Parameters.Add(new NpgsqlParameter<String> { TypedValue = a, NpgsqlDbType = NpgsqlDbType.Text });
            if (b != null)
                cmd.Parameters.Add(new NpgsqlParameter<String> { TypedValue = b, NpgsqlDbType = NpgsqlDbType.Text });
            return await cmd.ExecuteScalarAsync(ct) != null;
        }

        /// <summary>
        /// A concurrent instance creating the same object is success (duplicate schema / table / object, unique violation)
        /// </summary>
        static async ValueTask TryCreateAsync(NpgsqlConnection con, String sql, IMessageHost msg, CancellationToken ct)
        {
            try
            {
                await using var cmd = new NpgsqlCommand(sql, con);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DuplicateSchema or PostgresErrorCodes.DuplicateTable or PostgresErrorCodes.DuplicateObject or PostgresErrorCodes.UniqueViolation)
            {
                msg?.AddMessage(String.Concat("Already created by another instance: ", ex.SqlState), MessageLevels.Debug);
            }
        }

        /// <summary>
        /// "name" quoted as an identifier
        /// </summary>
        internal static String QuoteIdentifier(String name) => String.Concat("\"", name.Replace("\"", "\"\""), "\"");

        #endregion//Init

        #region Connections

        /// <summary>
        /// A pooled connection of the data source (startup options already applied)
        /// </summary>
        public override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct)
        {
            var s = Source ?? throw new InvalidOperationException("The PostgreSql provider is not initialized (InitAsync) or already disposed");
            return await s.OpenConnectionAsync(ct);
        }

        /// <summary>
        /// Npgsql's pool return with No Reset On Close only checks what the session already guarantees (no open transaction: the core never
        /// holds after one, the connector state, the lifetime bounded by DbSession.HoldLeaseMs): a clean session can hold its open connection
        /// briefly (see DbProvider.HoldsConnections), its auto prepared statements stay warm
        /// </summary>
        internal override bool HoldsConnections => true;

        /// <summary>
        /// Undo what the session changed (the connection string has No Reset On Close, so nothing is reset when it returns to the pool):
        /// TempTables -> DISCARD TEMP, Settings -> RESET ALL (back to the startup options), Locks -> pg_advisory_unlock_all();
        /// Unknown -> ResetAll (DISCARD ALL without DEALLOCATE ALL). A failure closes the connection instead of pooling it (the backend is terminated, Npgsql drops the
        /// broken connector) and rethrows.
        /// </summary>
        public override async ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct)
        {
            var c = (NpgsqlConnection)con;
            if (c.State != System.Data.ConnectionState.Open)
                return;
            var sql = CleanUpSql(changes);
            if (sql == null)
                return;
            try
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage("PostgreSql session clean up failed, the connection is discarded", ex, MessageLevels.Warning);
                await DiscardAsync(c);
                throw;
            }
        }

        /// <summary>
        /// The statements that undo the changes (null = nothing to do)
        /// </summary>
        /// <summary>
        /// DISCARD ALL without DEALLOCATE ALL: the prepared statements of the connection stay (Npgsql's auto prepared statements are
        /// referenced by command objects of every session that used the connector, a DEALLOCATE would leave them pointing at freed names)
        /// </summary>
        internal const String ResetAll = "CLOSE ALL; SET SESSION AUTHORIZATION DEFAULT; RESET ALL; UNLISTEN *; SELECT pg_advisory_unlock_all(); DISCARD PLANS; DISCARD TEMP; DISCARD SEQUENCES";

        internal static String CleanUpSql(DbSessionChanges changes)
        {
            if ((changes & DbSessionChanges.Unknown) != 0)
                return ResetAll;
            String sql = null;
            if ((changes & DbSessionChanges.TempTables) != 0)
                sql = "DISCARD TEMP";
            if ((changes & DbSessionChanges.Settings) != 0)
                sql = sql == null ? "RESET ALL" : sql + "; RESET ALL";
            if ((changes & DbSessionChanges.Locks) != 0)
                sql = sql == null ? "SELECT pg_advisory_unlock_all()" : sql + "; SELECT pg_advisory_unlock_all()";
            return sql;
        }

        /// <summary>
        /// Make sure a connection is NOT pooled again: terminating our own backend breaks the connector, Npgsql removes broken connectors on close
        /// </summary>
        async ValueTask DiscardAsync(NpgsqlConnection c)
        {
            try
            {
                if (c.State == System.Data.ConnectionState.Open)
                {
                    await using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT pg_terminate_backend(pg_backend_pid())";
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
            catch (Exception)
            {
                // expected: the server closes the connection under the command
            }
        }

        /// <summary>
        /// An NpgsqlCommand of the connection
        /// </summary>
        public override DbCommand CreateCommand(DbConnection con) => ((NpgsqlConnection)con).CreateCommand();

        /// <summary>
        /// An NpgsqlBatch of the connection
        /// </summary>
        public override DbBatch CreateBatch(DbConnection con) => new NpgsqlBatch((NpgsqlConnection)con);

        #endregion//Connections

        #region Parameters

        /// <summary>
        /// new NpgsqlParameter&lt;T&gt; { TypedValue = value, NpgsqlDbType = ... } - no boxing.
        /// Positional parameters ($1, $2), names are ignored (avoids Npgsql's SQL rewriting of @name placeholders).
        /// A list value (T[] / List&lt;T&gt;) is sent as an array of the column type (unnest inserts, = ANY($1)).
        /// </summary>
        public override void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type)
        {
            var db = ParameterType(typeof(T), type);
            if (PostgreSqlWrite<T>.Converted || (db != null && PostgreSqlWrite.Mismatch(typeof(T), db.Value)))
            {
                // Types Npgsql can't write (unsigned integers, sbyte, enums and lists of them): converted, typed where possible, else boxed
                if (PostgreSqlWrite<T>.Converted && PostgreSqlWrite.Typed<T>(db) is NpgsqlParameter typed)
                {
                    if (db != null)
                        typed.NpgsqlDbType = db.Value;
                    if (db == NpgsqlDbType.Timestamp)
                        typed.SourceColumn = PostgreSqlWrite.NoZone;
                    PostgreSqlWrite.SetTyped(typed, value);
                    ((NpgsqlParameterCollection)target).Add(typed);
                    return;
                }
                var cp = new PostgreSqlBoxedParameter(db);
                // a CHAR(32) guid column (adopted): "N" text, remembered for SetParameter (SourceColumn is unused by commands, like MySql)
                if (type.Length == 32 && (type.Kind == DbTypeKind.FixedString || type.Kind == DbTypeKind.String))
                    cp.SourceColumn = PostgreSqlWrite.GuidCompact;
                cp.Value = PostgreSqlWrite.Value(value, db, cp.SourceColumn == PostgreSqlWrite.GuidCompact);
                if (db != null)
                    cp.NpgsqlDbType = db.Value;
                ((NpgsqlParameterCollection)target).Add(cp);
                return;
            }
            var p = new NpgsqlParameter<T> { TypedValue = PostgreSqlTypes.FixKind(value, db) };
            if (db != null)
                p.NpgsqlDbType = db.Value;
            ((NpgsqlParameterCollection)target).Add(p);
        }

        /// <summary>
        /// The NpgsqlDbType of a parameter: the column type, or Array | the column type for a list value, null = inferred from the CLR type
        /// </summary>
        static NpgsqlDbType? ParameterType(Type clr, in DbColumnType type)
        {
            if (type.Kind == DbTypeKind.Default)
                return null;
            var m = PostgreSqlTypes.Map(type);
            if (m == null)
                return null;
            return PostgreSqlTypes.ListElement(clr) != null ? NpgsqlDbType.Array | m.Value : m;
        }

        /// <summary>
        /// Set the value of a parameter created by <see cref="AddParameter{T}"/> (the same T: typed, no boxing)
        /// </summary>
        public override void SetParameter<T>(DbParameter target, T value) => SetValue(target, value);

        static void SetValue<T>(DbParameter target, T value)
        {
            if (!PostgreSqlWrite<T>.Converted && target is NpgsqlParameter<T> tp)
            {
                // (the NpgsqlDbType getter makes strings: only read where it matters)
                if (typeof(T) == typeof(DateTime))
                {
                    var t = tp.NpgsqlDbType;
                    value = PostgreSqlTypes.FixKind(value, t == NpgsqlDbType.Unknown ? null : t);
                }
                tp.TypedValue = value;
                return;
            }
            if (PostgreSqlWrite<T>.Converted && PostgreSqlWrite.SetTyped(target, value))
                return;
            if (target is PostgreSqlBoxedParameter bp)
            {
                // an array made by the previous conversion is reused (only conversions: every array in the parameter is the layer's own then)
                bp.Value = PostgreSqlWrite.Value(value, bp.Type, bp.SourceColumn == PostgreSqlWrite.GuidCompact, PostgreSqlWrite<T>.Converted ? bp.Value : null);
                return;
            }
            if (target is NpgsqlParameter np)
            {
                np.Value = PostgreSqlWrite.Value(value, np.NpgsqlDbType == NpgsqlDbType.Unknown ? null : np.NpgsqlDbType, np.SourceColumn == PostgreSqlWrite.GuidCompact);
                return;
            }
            target.Value = value;
        }

        /// <summary>
        /// The typed setters (see DbProvider.ParamSetter): SetParameter&lt;T&gt; as a plain virtual call
        /// </summary>
        internal override DbParamSetter<T> ParamSetter<T>() => Setter<T>.Instance;

        sealed class Setter<T> : DbParamSetter<T>
        {
            public static readonly Setter<T> Instance = new();

            public override void Set(DbParameter target, T value) => SetValue(target, value);
        }

        #endregion//Parameters

        #region Errors

        /// <summary>
        /// PostgresException.SqlState: 25006 ReadOnly, 23514 (no partition for the row) PartitionMissing, 22001 / 22003 / 22021 DataTooLong / out of range / invalid bytes (NUL), 23505 DuplicateKey, 40P01 Deadlock, 55P03 LockTimeout, 40001 Serialization, 25P02 TransactionAborted, 42P01 TableMissing,
        /// 42703 ColumnMissing, 22001 DataTooLong, 23502 NullViolation, 23503 ForeignKey, 42501 Permission, 42601 Syntax, 57014 CommandTimeout (canceled)
        /// </summary>
        /// <remarks>
        /// Also: 3F000 (no such schema) TableMissing, 28xxx authentication failures Permission, class 08 and 57P01 / 57P02 ConnectionLost, 57P03 / 53300 / 3D000
        /// ConnectionFailed, an NpgsqlException caused by a TimeoutException (command timeout) CommandTimeout, by a socket / IO error ConnectionLost.
        /// The inner exceptions are searched, anything else is Unknown.
        /// </remarks>
        public override DbErrorKind Classify(Exception ex)
        {
            for (var i = 0; ex != null && i < 8; ++i)
            {
                switch (ex)
                {
                    case SysWeaver.Db.DbException de:
                        // the layer's own exceptions (DbStatementException ...) carry the classified kind already
                        return de.Kind;
                    case PostgresException pe:
                        return Classify(pe);
                    case NpgsqlException ne:
                        {
                            var inner = ne.InnerException;
                            if (inner is TimeoutException)
                                return DbErrorKind.CommandTimeout;
                            if (inner is SocketException or IOException)
                                return DbErrorKind.ConnectionLost;
                            if (inner is PostgresException)
                                break;
                            return ne.IsTransient ? DbErrorKind.ConnectionFailed : DbErrorKind.Unknown;
                        }
                    case TimeoutException:
                        return DbErrorKind.ConnectionFailed;
                    case SocketException:
                        return DbErrorKind.ConnectionFailed;
                    case AggregateException ae when ae.InnerExceptions.Count == 1:
                        break;
                    case OperationCanceledException:
                        return DbErrorKind.Unknown;
                }
                ex = ex.InnerException;
            }
            return DbErrorKind.Unknown;
        }

        /// <summary>
        /// The kind of a server error by its SQLSTATE
        /// </summary>
        internal static DbErrorKind Classify(PostgresException pe)
        {
            var s = pe.SqlState;
            switch (s)
            {
                // a JSON document the server refuses (22P02 invalid_text_representation: only when the message is about json)
                case PostgresErrorCodes.InvalidTextRepresentation when pe.MessageText?.Contains("json", StringComparison.OrdinalIgnoreCase) == true:
                case PostgresErrorCodes.UntranslatableCharacter when pe.MessageText?.Contains("json", StringComparison.OrdinalIgnoreCase) == true:
                    return DbErrorKind.InvalidJson;
                // an index row too large (a JSON path index without a length guard)
                case PostgresErrorCodes.ProgramLimitExceeded:
                    return DbErrorKind.DataTooLong;
                case PostgresErrorCodes.UniqueViolation:
                    return DbErrorKind.DuplicateKey;
                case PostgresErrorCodes.DeadlockDetected:
                    return DbErrorKind.Deadlock;
                case PostgresErrorCodes.LockNotAvailable:
                    return DbErrorKind.LockTimeout;
                case PostgresErrorCodes.SerializationFailure:
                    return DbErrorKind.Serialization;
                case PostgresErrorCodes.InFailedSqlTransaction:
                    return DbErrorKind.TransactionAborted;
                case PostgresErrorCodes.QueryCanceled:
                    return DbErrorKind.CommandTimeout;
                case PostgresErrorCodes.StringDataRightTruncation:
                case PostgresErrorCodes.NumericValueOutOfRange:
                case PostgresErrorCodes.CharacterNotInRepertoire:
                case PostgresErrorCodes.UntranslatableCharacter:
                    return DbErrorKind.DataTooLong;
                case PostgresErrorCodes.NotNullViolation:
                    return DbErrorKind.NullViolation;
                case PostgresErrorCodes.ForeignKeyViolation:
                    return DbErrorKind.ForeignKey;
                case PostgresErrorCodes.ReadOnlySqlTransaction:
                    return DbErrorKind.ReadOnly;
                case PostgresErrorCodes.CheckViolation:
                    // "no partition of relation ... found for row" is a check violation without a constraint
                    return String.IsNullOrEmpty(pe.ConstraintName) ? DbErrorKind.PartitionMissing : DbErrorKind.Unknown;
                case PostgresErrorCodes.UndefinedTable:
                case PostgresErrorCodes.InvalidSchemaName:
                    return DbErrorKind.TableMissing;
                case PostgresErrorCodes.UndefinedColumn:
                    return DbErrorKind.ColumnMissing;
                case PostgresErrorCodes.InsufficientPrivilege:
                    return DbErrorKind.Permission;
                case PostgresErrorCodes.SyntaxError:
                    return DbErrorKind.Syntax;
                case PostgresErrorCodes.CannotConnectNow:
                case PostgresErrorCodes.TooManyConnections:
                case PostgresErrorCodes.InvalidCatalogName:
                    return DbErrorKind.ConnectionFailed;
                case PostgresErrorCodes.AdminShutdown:
                case PostgresErrorCodes.CrashShutdown:
                    return DbErrorKind.ConnectionLost;
            }
            if (s.StartsWith("28", StringComparison.Ordinal))
                return DbErrorKind.Permission;
            if (s.StartsWith("08", StringComparison.Ordinal))
                return DbErrorKind.ConnectionLost;
            return DbErrorKind.Unknown;
        }

        #endregion//Errors

        static readonly PostgreSqlBulkLoader Loader = new();

        /// <summary>
        /// COPY t (cols) FROM STDIN (FORMAT BINARY) via BeginBinaryImportAsync + generic WriteAsync&lt;T&gt; per column (generated per row type).
        /// </summary>
        public override IDbBulkLoader GetBulkLoader() => Loader;

        /// <summary>
        /// pg_proc (overloads: one with arity arguments) in the schema, pg_extension for the required extension
        /// </summary>
        internal override async ValueTask<String> CheckFunctionAsync(DbSession s, String schema, String name, int arity, String requires, CancellationToken ct)
        {
            var m = DbSqlHandler.Marker.ToString();
            if (requires != null)
            {
                var ext = await DbCatalogQuery.RowsAsync(s, String.Concat("SELECT 1 FROM pg_catalog.pg_extension WHERE extname = ", m), [requires], ct);
                if (ext.Count == 0)
                    return String.Concat("the extension ", requires, " is not installed (CREATE EXTENSION ", requires, ")");
            }
            var rows = await DbCatalogQuery.RowsAsync(s, String.Concat(
                "SELECT p.pronargs FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = ", m, " AND p.proname = ", m), [schema, name], ct);
            if (rows.Count == 0)
                return String.Concat("the function \"", schema, "\".\"", name, "\" doesn't exist (pg_proc)");
            foreach (var r in rows)
                if (Convert.ToInt32(r[0], CultureInfo.InvariantCulture) == arity)
                    return null;
            return String.Concat("no overload of \"", schema, "\".\"", name, "\" takes ", arity.ToString(CultureInfo.InvariantCulture), " arguments");
        }

        /// <summary>
        /// Dispose the data source (closes the pooled connections). Safe to call twice.
        /// </summary>
        public override async ValueTask DisposeAsync()
        {
            var s = Interlocked.Exchange(ref Source, null);
            if (s != null)
                await s.DisposeAsync();
        }

#if DEBUG
        /// <summary>
        /// Debug only: the state of the provider (initialized, server, dialect)
        /// </summary>
        public override String ToString() => String.Concat("PostgreSqlDbProvider ", Source == null ? "not initialized" : "initialized", Server == null ? "" : String.Concat(", server ", Server.ToText()),
            ", ", Dialect?.GetType().Name ?? "no dialect", ", capabilities: ", Capabilities == null ? "default" : "probed");
#endif//DEBUG
    }
}
