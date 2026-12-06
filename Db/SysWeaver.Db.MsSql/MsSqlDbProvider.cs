using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// SQL Server provider on Microsoft.Data.SqlClient 7.1 (SqlBatch, SqlBulkCopy, explicit parameter types).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Lifetime: created by <c>Database.Start</c> (the constructor opens nothing, see <see cref="DbProvider"/>), <see cref="InitAsync"/> creates the
    /// database / schema when missing and probes the server, <see cref="DisposeAsync"/> clears the provider's connection pool. Thread safe after
    /// init. Credentials only come from the params (CredFile / User / Password through CredentialParams, or Windows integrated security) and are
    /// never logged.
    /// </para>
    /// <para>
    /// SqlClient always resets a pooled connection when it is reused (sp_reset_connection, piggybacked on the first request; it can't be turned
    /// off on .NET): temp tables, SET options, IDENTITY_INSERT and the isolation level are gone at the next open, so the session prologue is
    /// empty (DbCapabilities.PoolKeepsSessionState = false: the core sends the configured lock wait with the first statement of a session).
    /// </para>
    /// </remarks>
    public sealed class MsSqlDbProvider : DbProvider
    {
        public override String Name => "MsSql";

        /// <summary>
        /// A provider: nothing is opened (the rule of DbProvider), the dialect of the declared default profile is ready for offline rendering
        /// </summary>
        public MsSqlDbProvider()
        {
            Dialect = CreateDialect(DefaultCapabilities, null);
        }

        /// <summary>
        /// A MsSqlDialect for the profile. Settings come from p when it is a MsSqlDbParams, else from p.ProviderOptions (same property names),
        /// else the defaults.
        /// </summary>
        public override DbDialect CreateDialect(DbCapabilities caps, DbParams p) => new MsSqlDialect(caps ?? DefaultCapabilities, Typed(p));

        /// <summary>
        /// The SQL Server settings of any DbParams: the typed class itself, or a MsSqlDbParams filled from p.ProviderOptions (never a blind cast)
        /// </summary>
        internal static MsSqlDbParams Typed(DbParams p)
        {
            if (p == null)
                return null;
            if (p is MsSqlDbParams t)
                return t;
            var r = new MsSqlDbParams { TextOrder = p.TextOrder, LockWaitSeconds = p.LockWaitSeconds };
            var o = p.ProviderOptions;
            if (o == null)
                return r;
            String V(String k) => o.TryGetValue(k, out var v) ? v : null;
            bool? B(String k) => bool.TryParse(V(k), out var v) ? v : null;
            r.TextCollation = V(nameof(MsSqlDbParams.TextCollation));
            r.CaseInsensitiveCollation = V(nameof(MsSqlDbParams.CaseInsensitiveCollation)) ?? r.CaseInsensitiveCollation;
            r.TrustServerCertificate = B(nameof(MsSqlDbParams.TrustServerCertificate));
            r.IntegratedSecurity = B(nameof(MsSqlDbParams.IntegratedSecurity));
            var fg = V(nameof(MsSqlDbParams.Filegroups));
            if (fg != null)
                r.Filegroups = fg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return r;
        }

        #region Capabilities

        /// <summary>
        /// The capability profile of a server: major version (16 = 2022, 17 = 2025), the database compatibility level, row versioning
        /// (READ_COMMITTED_SNAPSHOT, ALLOW_SNAPSHOT_ISOLATION), full text and the case sensitivity of identifiers (the database collation).
        /// </summary>
        internal static DbCapabilities BuildCapabilities(int major, int compatibility, bool rcsi, bool snapshot, bool fullText, bool ciNames)
        {
            var dev = DbDeviations.TrailingSpacesIgnored | DbDeviations.GuidOrder | DbDeviations.OverflowAlwaysOpen | DbDeviations.CaseInsensitiveOrder
                | DbDeviations.JsonLaxScalarTypes | DbDeviations.JsonDuplicateKeys;
            if (fullText)
                dev |= DbDeviations.FullTextLinguistics | DbDeviations.FullTextEventuallyConsistent;
            return new DbCapabilities
            {
                // 2100 per request: a margin for the statement's own parameters (the core splits batches / IN lists below it)
                MaxParameters = 2000,
                MaxRowsPerInsert = 1000,
                ReadersNeverBlock = rcsi,
                Snapshot = snapshot,
                PoolKeepsSessionState = false,
                ServerStatementTimeout = false,
                Returning = DbReturning.InStatement,
                ListParameters = false,
                UnsignedIntegers = false,
                Regex = major >= 17 && compatibility >= 170,
                FullText = fullText,
                PartitionKinds = DbPartitionKinds.Range,
                OverflowPartition = true,
                OnlinePartitionDrop = true,
                IdentityContiguous = false,
                OneRowPerKeyPerStatement = true,
                TrailingSpacesSignificant = false,
                GreatestLeast = true,
                MaxIdentifierLength = 128,
                MaxIndexKeyBytes = 1700,
                MaxVarcharLength = MsSqlTypes.MaxNVarChar,
                RowLocks = true,
                MaxInListItems = 1000,
                MultiRowReturning = true,
                Schemas = true,
                Routines = true,
                Deviations = dev,
                TransactionalDdl = true,
                InsertReturning = true,
                UpdateReturning = true,
                DeleteReturning = true,
                BulkLoad = true,
                Partitioning = true,
                PartitionDataDirectory = true,
                MaxPartitions = 15000,
                // the native json type (binary, RETURNING, JSON_CONTAINS, JSON indexes): SQL Server 2025 (17); 2022 stores documents as UTF-8 text
                Json = major >= 17,
                DescendingIndices = true,
                FunctionalIndices = false,
                PartialIndices = true,
                IncludeColumns = true,
                CheckConstraints = true,
                InstantAddColumn = true,
                WindowFunctions = true,
                Cte = true,
                SkipLocked = true,
                AnyValue = false,
                SimpleCaseMapping = false,
                MaxStatementBytes = 64L * 1024 * 1024,
                CaseInsensitiveTableNames = ciNames,
            };
        }

        static readonly DbCapabilities Default2022 = BuildCapabilities(16, 160, true, true, false, true);

        /// <summary>
        /// The SQL Server 2022 profile (used before init and offline): compatibility 160, RCSI and snapshot on (what init sets for the databases
        /// it creates), no full text, case insensitive identifiers (the default collations)
        /// </summary>
        public override DbCapabilities DefaultCapabilities => Default2022;

        /// <summary>
        /// The profile of a SQL Server major version at its native compatibility level (offline rendering, ex: DbFake.Start(script,
        /// new MsSqlDbProvider(), MsSqlDbProvider.Profile(17)) renders Sql.IsMatch with REGEXP_LIKE)
        /// </summary>
        public static DbCapabilities Profile(int major) => BuildCapabilities(major, major * 10, true, true, false, true);

        #endregion//Capabilities

        #region Connection string

        /// <summary>
        /// The database every server has (init connects to it to create the target database)
        /// </summary>
        internal const String MasterDatabase = "master";

        /// <summary>
        /// Built with SqlConnectionStringBuilder from any DbParams (SQL Server settings from MsSqlDbParams when p is one, else from
        /// p.ProviderOptions): Data Source (server[,port]), Initial Catalog (master when !withSchema: init creates the target database), Windows
        /// integrated security unless a user / CredFile is configured, Encrypt from TlsMode (None / Preferred -> Optional, Required -> Mandatory,
        /// VerifyCA -> Mandatory with certificate validation, VerifyFull -> Strict), TrustServerCertificate (default unless TlsMode verifies),
        /// Application Name, Command Timeout, pool sizes, Load Balance Timeout = ConnectionLifeTime, MARS off.
        /// </summary>
        /// <remarks>The result can contain the password: never log it (use <see cref="MsSqlDbParams.ToText"/>).</remarks>
        /// <exception cref="DbUsageException">The credentials file is missing or malformed (<see cref="DbUsageRule.CredFile"/>)</exception>
        public override String BuildConnectionString(DbParams p, bool withSchema)
        {
            ArgumentNullException.ThrowIfNull(p);
            var t = Typed(p);
            var tls = (p.TlsMode ?? "").Trim().ToLowerInvariant();
            var verify = tls is "verifyca" or "verifyfull";
            var b = new SqlConnectionStringBuilder
            {
                DataSource = DataSource(p),
                InitialCatalog = withSchema ? TargetDatabase(p) : MasterDatabase,
                ApplicationName = String.IsNullOrEmpty(p.ApplicationName) ? EnvInfo.AppName : p.ApplicationName,
                CommandTimeout = Math.Max(0, p.TimeoutSeconds),
                Encrypt = ToEncrypt(tls),
                TrustServerCertificate = t.TrustServerCertificate ?? !verify,
                MultipleActiveResultSets = false,
                Pooling = true,
                Enlist = false,
                PacketSize = PacketSize,
            };
            Credentials(p, t, b);
            var max = p.MaxPoolSize > 0 ? p.MaxPoolSize : 100;
            b.MaxPoolSize = max;
            b.MinPoolSize = Math.Clamp(p.MinPoolSize, 0, max);
            b.LoadBalanceTimeout = Math.Max(0, p.ConnectionLifeTime);
            return b.ConnectionString;
        }

        /// <summary>
        /// TDS packet size (SqlClient's default is 8000): a row that crosses a packet costs an async continuation and a new packet buffer
        /// (SqlClient replays the row), bulk loads send fewer packets. Below 16384, the most a TLS record of an encrypted connection takes.
        /// </summary>
        const int PacketSize = 16000;

        /// <summary>
        /// The database to connect to: DbParams.Database, else the schema (a "database AND schema" of one name, like PostgreSql)
        /// </summary>
        internal static String TargetDatabase(DbParams p) => !String.IsNullOrEmpty(p.Database) ? p.Database : p.Schema;

        /// <summary>
        /// The schema inside the database: DbParams.Schema, dbo when not set
        /// </summary>
        internal static String TargetSchema(DbParams p) => String.IsNullOrEmpty(p.Schema) ? "dbo" : p.Schema;

        static SqlConnectionEncryptOption ToEncrypt(String tls) => tls switch
        {
            "" or "none" or "disable" or "disabled" or "preferred" or "prefer" => SqlConnectionEncryptOption.Optional,
            "required" or "require" or "verifyca" => SqlConnectionEncryptOption.Mandatory,
            "verifyfull" => SqlConnectionEncryptOption.Strict,
            _ => throw new ArgumentOutOfRangeException(nameof(DbParams.TlsMode), tls, "Unknown Tls mode, use None, Preferred, Required, VerifyCA or VerifyFull"),
        };

        static void Credentials(DbParams p, MsSqlDbParams t, SqlConnectionStringBuilder b)
        {
            if (t.IntegratedSecurity == true)
            {
                b.IntegratedSecurity = true;
                return;
            }
            try
            {
                // A credentials file must be valid; no user at all = Windows integrated security (no credential in configs)
                p.GetUserPassword(out var user, out var password, !String.IsNullOrEmpty(p.CredFile));
                if (user.Length == 0 || t.IntegratedSecurity == true)
                {
                    b.IntegratedSecurity = true;
                    return;
                }
                b.UserID = user;
                b.Password = password;
            }
            catch (Exception ex)
            {
                // The messages of CredentialParams name the file, never its content
                throw new DbUsageException(ex.Message, DbUsageRule.CredFile);
            }
        }

        /// <summary>
        /// The Data Source: null = "." (the local default instance through shared memory); a path to a file = its first non comment line;
        /// $(Variables) are resolved; ",port" is appended for a TCP host without one when DbParams.Port is set
        /// </summary>
        static String DataSource(DbParams p)
        {
            var server = p.Server;
            if (String.IsNullOrWhiteSpace(server))
                server = ".";
            server = server.Trim();
            if (server.Contains("$(", StringComparison.Ordinal))
                server = PathTemplate.Resolve(server);
            // a path to an existing file (host\instance and np:\\.\pipe names contain backslashes too: only an existing file counts)
            if (server.IndexOfAny(['/', '\\']) >= 0 && !server.StartsWith("np:", StringComparison.OrdinalIgnoreCase))
            {
                var fn = EnvInfo.MakeAbsoulte(server);
                if (File.Exists(fn))
                    foreach (var line in File.ReadLines(fn))
                    {
                        var l = line.Trim();
                        if (l.Length > 0 && l[0] != '#')
                        {
                            server = l;
                            break;
                        }
                    }
            }
            var local = server is "." or "(local)" or "localhost" || server.StartsWith("lpc:", StringComparison.OrdinalIgnoreCase) || server.StartsWith("np:", StringComparison.OrdinalIgnoreCase);
            if (p.Port > 0 && !local && server.IndexOf(',') < 0 && server.IndexOf('\\') < 0)
                server = String.Concat(server, ",", p.Port.ToString(CultureInfo.InvariantCulture));
            return server;
        }

        #endregion//Connection string

        MsSqlSchemaReader Reader;

        public override DbSchemaReader SchemaReader => Reader ??= new MsSqlSchemaReader();

        String ConnectionString;

        /// <summary>
        /// The database default collation is UTF-8 (probed; true before init): UTF-8 text columns get varchar parameters, else nvarchar
        /// </summary>
        internal bool Utf8Params = true;
        IMessageHost Msg;

        #region Init

        /// <summary>
        /// 1. Connect to master with retry (DbParams.InitRetrySeconds), CREATE DATABASE if missing, then READ_COMMITTED_SNAPSHOT ON and
        ///    ALLOW_SNAPSHOT_ISOLATION ON (readers never wait for writers, DbTxMode.Snapshot exists; needs exclusive access: done right after
        ///    the CREATE). An existing database without them is used as is (ReadersNeverBlock false: logged at start).
        /// 2. One probe batch on the target database: version, edition, compatibility level, collation, row versioning, full text, the schema.
        /// 3. CREATE SCHEMA when missing (alone in its batch: EXEC(N'CREATE SCHEMA ...'); a concurrent creator, error 2714, is success).
        /// The minimum is SQL Server 2022 (16.x: GREATEST / LEAST, IS DISTINCT FROM, DATETRUNC, bit shifts).
        /// </summary>
        public override async ValueTask InitAsync(DbParams p, IMessageHost msg, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(p);
            if (ConnectionString != null)
                throw new InvalidOperationException("The SQL Server provider is already initialized");
            Msg = msg;
            var database = TargetDatabase(p);
            if (String.IsNullOrEmpty(database))
                throw new ArgumentException("DbParams.Database (or Schema) must name the database", nameof(p));
            if (!p.ReadOnly)
                await EnsureDatabaseAsync(p, database, msg, ct);
            var cs = BuildConnectionString(p, true);
            var schema = TargetSchema(p);
            var (info, caps, schemaExists) = await ProbeAsync(cs, schema, ct);
            ConnectionString = cs;
            Server = info;
            Capabilities = caps;
            Dialect = CreateDialect(caps, p);
            if (!p.ReadOnly && !schemaExists && p.SchemaPolicy?.CreateSchema != false)
                await CreateSchemaAsync(cs, schema, msg, ct);
            msg?.AddMessage(String.Concat("SQL Server ", info.VersionText, " ready: ", p.ToText()), MessageLevels.Info);
        }

        async ValueTask EnsureDatabaseAsync(DbParams p, String database, IMessageHost msg, CancellationToken ct)
        {
            var cs = new SqlConnectionStringBuilder(BuildConnectionString(p, false)) { Pooling = false }.ConnectionString;
            var time = p.Time ?? TimeProvider.System;
            var until = time.GetUtcNow().AddSeconds(Math.Max(0, p.InitRetrySeconds));
            var delay = TimeSpan.FromMilliseconds(250);
            for (; ; )
            {
                try
                {
                    await using var con = new SqlConnection(cs);
                    await con.OpenAsync(ct);
                    await using var cmd = new SqlCommand("SELECT DB_ID(@n)", con);
                    cmd.Parameters.Add(new SqlParameter("@n", SqlDbType.NVarChar, 128) { Value = database });
                    if (await cmd.ExecuteScalarAsync(ct) is not DBNull and not null)
                        return;
                    cmd.Parameters.Clear();
                    var q = QuoteIdentifier(database);
                    // the default collation is UTF-8 (SqlClient then sends varchar parameters as UTF-8: exactly the type of the UTF-8 text columns)
                    cmd.CommandText = String.Concat("CREATE DATABASE ", q, " COLLATE ", MsSqlTypes.CaseInsensitiveCollation);
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (SqlException ex) when (ex.Number == 1801)
                    {
                        // created by a concurrent instance
                        return;
                    }
                    cmd.CommandText = String.Concat("ALTER DATABASE ", q, " SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE; ALTER DATABASE ", q, " SET ALLOW_SNAPSHOT_ISOLATION ON");
                    try
                    {
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    catch (SqlException ex)
                    {
                        msg?.AddMessage(String.Concat("Row versioning could not be enabled on ", database, " (readers can wait for writers): ", ex.Message), MessageLevels.Warning);
                    }
                    msg?.AddMessage(String.Concat("Created SQL Server database ", database), MessageLevels.Info);
                    return;
                }
                catch (SqlException ex) when (ex.Number is 262 or 229 or 916 or 4060)
                {
                    // No right to look at / create databases (managed servers): the target database must exist, connecting to it tells
                    msg?.AddMessage("Can't create databases on this server, assuming that the database exists", MessageLevels.Warning);
                    return;
                }
                catch (Exception ex) when (IsTransient(ex) && time.GetUtcNow() < until)
                {
                    msg?.AddMessage(String.Concat("Waiting for SQL Server (", ex.GetType().Name, ")"), MessageLevels.Debug);
                    await Task.Delay(delay, time, ct);
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
                }
            }
        }

        static bool IsTransient(Exception ex)
        {
            if (ex is SqlException se)
                return se.Class >= 20 || se.Number is -2 or 53 or 233 or 10053 or 10054 or 10060 or 10061 or 40613 or 40501 or 49918 or 49919 or 49920;
            return ex is SocketException or TimeoutException or IOException;
        }

        /// <summary>
        /// The probe (one batch): product version, @@VERSION, edition, database collation, compatibility level, row versioning, full text,
        /// the schema id
        /// </summary>
        const String ProbeSql = """
            SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)), @@VERSION, CAST(SERVERPROPERTY('Edition') AS nvarchar(128)),
                   CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)), d.compatibility_level, d.is_read_committed_snapshot_on,
                   d.snapshot_isolation_state, CAST(FULLTEXTSERVICEPROPERTY('IsFullTextInstalled') AS int), SCHEMA_ID(@s), DB_NAME(),
                   CAST(SERVERPROPERTY('Collation') AS nvarchar(128)), SUSER_SNAME()
            FROM sys.databases d WHERE d.database_id = DB_ID()
            """;

        async ValueTask<(DbServerInfo Info, DbCapabilities Caps, bool SchemaExists)> ProbeAsync(String cs, String schema, CancellationToken ct)
        {
            await using var con = new SqlConnection(cs);
            await con.OpenAsync(ct);
            await using var cmd = new SqlCommand(ProbeSql, con);
            cmd.Parameters.Add(new SqlParameter("@s", SqlDbType.NVarChar, 128) { Value = schema });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                throw new InvalidOperationException("The SQL Server probe returned no row");
            var ver = r.GetString(0);
            var text = r.GetString(1);
            var edition = r.GetString(2);
            var coll = r.IsDBNull(3) ? null : r.GetString(3);
            var compat = Convert.ToInt32(r.GetValue(4), CultureInfo.InvariantCulture);
            var rcsi = r.GetBoolean(5);
            var snapshot = Convert.ToInt32(r.GetValue(6), CultureInfo.InvariantCulture) == 1;
            var fullText = !r.IsDBNull(7) && r.GetInt32(7) == 1;
            var schemaExists = !r.IsDBNull(8);
            var version = Version.TryParse(ver, out var v) ? v : new Version(0, 0);
            if (version.Major < 16)
                throw new NotSupportedException(String.Concat("SQL Server ", ver, " is not supported, the minimum is SQL Server 2022 (16.x)"));
            if (compat < 160)
                Msg?.AddMessage(String.Concat("The database compatibility level is ", compat.ToString(CultureInfo.InvariantCulture), ": GREATEST / LEAST, IS DISTINCT FROM and DATETRUNC need 160 (ALTER DATABASE ... SET COMPATIBILITY_LEVEL = 160)"), MessageLevels.Warning);
            var ciNames = coll == null || coll.Contains("_CI", StringComparison.OrdinalIgnoreCase);
            // varchar parameters are encoded with the database default code page: exact (varchar) only on a UTF-8 database
            Utf8Params = coll != null && coll.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);
            if (!Utf8Params)
                Msg?.AddMessage(String.Concat("The database collation ", coll ?? "?", " is not UTF-8: text parameters are sent as nvarchar (the server converts them; create the database with COLLATE ", MsSqlTypes.CaseInsensitiveCollation, " for exact varchar parameters)"), MessageLevels.Info);
            var caps = BuildCapabilities(version.Major, compat, rcsi, snapshot, fullText, ciNames);
            var vars = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                ["edition"] = edition,
                ["compatibility_level"] = compat.ToString(CultureInfo.InvariantCulture),
                ["read_committed_snapshot"] = rcsi ? "on" : "off",
                ["allow_snapshot_isolation"] = snapshot ? "on" : "off",
                ["full_text"] = fullText ? "installed" : "not installed",
                ["database"] = r.GetString(9),
                ["server_collation"] = r.IsDBNull(10) ? null : r.GetString(10),
                ["user"] = r.IsDBNull(11) ? null : r.GetString(11),
            };
            var info = new DbServerInfo
            {
                VersionText = ver,
                Version = version,
                Flavor = DbServerFlavor.Other,
                Product = "Microsoft SQL Server",
                CharSet = "UTF-16",
                Collation = coll,
                Variables = vars,
                Capabilities = caps,
            };
            return (info, caps, schemaExists);
        }

        static async ValueTask CreateSchemaAsync(String cs, String schema, IMessageHost msg, CancellationToken ct)
        {
            await using var con = new SqlConnection(cs);
            await con.OpenAsync(ct);
            await using var cmd = new SqlCommand(String.Concat("EXEC(N'CREATE SCHEMA ", QuoteIdentifier(schema).Replace("'", "''"), "')"), con);
            try
            {
                await cmd.ExecuteNonQueryAsync(ct);
                msg?.AddMessage(String.Concat("Created SQL Server schema ", schema), MessageLevels.Info);
            }
            catch (SqlException ex) when (ex.Number is 2714 or 2759)
            {
                // created by a concurrent instance
            }
        }

        /// <summary>
        /// [name] quoted as an identifier (] doubled)
        /// </summary>
        internal static String QuoteIdentifier(String name) => String.Concat("[", name.Replace("]", "]]"), "]");

        #endregion//Init

        #region Connections

        /// <summary>
        /// A pooled connection (SqlClient resets it on reuse)
        /// </summary>
        public override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken ct)
        {
            var cs = ConnectionString ?? throw new InvalidOperationException("The SQL Server provider is not initialized (InitAsync) or already disposed");
            var c = new SqlConnection(cs);
            try
            {
                await c.OpenAsync(ct);
                return c;
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// Reopen a closed connection object of an earlier session (no new SqlConnection object)
        /// </summary>
        public override async ValueTask<DbConnection> OpenConnectionAsync(DbConnection closed, CancellationToken ct)
        {
            if (closed is SqlConnection c && c.State == ConnectionState.Closed && ReferenceEquals(c.ConnectionString, ConnectionString))
            {
                await c.OpenAsync(ct);
                return c;
            }
            return await OpenConnectionAsync(ct);
        }

        /// <summary>
        /// SqlClient resets every reused pooled connection (sp_reset_connection: temp tables, SET options, IDENTITY_INSERT, the isolation level),
        /// so most changes need nothing here. Session locks (sp_getapplock with the session as owner) and unknown changes would stay while the
        /// connection waits in the pool: the pool is cleared so the physical connection is closed instead of pooled.
        /// </summary>
        public override ValueTask CleanUpAsync(DbConnection con, DbSessionChanges changes, CancellationToken ct)
        {
            if ((changes & (DbSessionChanges.Locks | DbSessionChanges.Unknown)) != 0 && con is SqlConnection c)
            {
                Msg?.AddMessage("SQL Server session with session locks / unknown changes: its pooled connection is discarded", MessageLevels.Debug);
                SqlConnection.ClearPool(c);
            }
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// A clean session holds its open connection briefly (see DbProvider.HoldsConnections): an open within the hold costs no
        /// sp_reset_connection, no SET LOCK_TIMEOUT round trip and keeps the prepared statements. Only sessions that ran nothing but the layer's
        /// own statements (<see cref="HoldsOnlyUntouched"/>): everything else relies on the pool's reset.
        /// </summary>
        internal override bool HoldsConnections => true;

        internal override bool HoldsOnlyUntouched => true;

        /// <summary>
        /// Hot statements are prepared (per connection): an execution then sends the handle and the values (sp_execute) instead of the text and
        /// a declaration of every parameter (sp_executesql), and the server leaves the column metadata out of the result.
        /// </summary>
        public override int PrepareLimit => 512;

        internal override bool PreparesMultiRow => true;

        internal override bool PreparesOnExecute => true;

        /// <summary>
        /// Marks the command as prepared, nothing is sent: SqlClient prepares with its next execution (sp_prepexec, one round trip) and again
        /// when the connection was closed since. Throws (the statement stays unprepared) when a parameter has no explicit size (raw values).
        /// </summary>
        public override ValueTask PrepareAsync(DbCommand command, CancellationToken ct)
        {
            ((SqlCommand)command).Prepare();
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// A SqlCommand of the connection
        /// </summary>
        public override DbCommand CreateCommand(DbConnection con) => ((SqlConnection)con).CreateCommand();

        /// <summary>
        /// A SqlBatch of the connection
        /// </summary>
        public override DbBatch CreateBatch(DbConnection con) => new SqlBatch((SqlConnection)con);

        #endregion//Connections

        #region Parameters

        /// <summary>
        /// A SqlParameter with an EXPLICIT SqlDbType / Size / Precision / Scale from the column type (SqlClient would derive them from the value:
        /// every string length would be another plan in the server's cache, and an nvarchar parameter against a varchar column converts the
        /// column: CONVERT_IMPLICIT, an index scan). The value is converted where SqlClient can't send the CLR type (see MsSqlValues).
        /// </summary>
        public override void AddParameter<T>(DbParameterCollection target, String name, T value, in DbColumnType type)
        {
            var m = type.Kind == DbTypeKind.Default ? null : MsSqlTypes.Map(type, Utf8Params, Dialect?.Caps?.Json ?? true);
            var p = new SqlParameter { ParameterName = name };
            if (m != null)
            {
                var (t, size, prec, scale) = m.Value;
                p.SqlDbType = t;
                if (size != 0)
                    p.Size = size;
                if (prec != 0)
                    p.Precision = prec;
                if (scale != 0 || t is SqlDbType.DateTime2 or SqlDbType.Time or SqlDbType.Decimal)
                    p.Scale = scale;
                // SqlClient counts datetime2 / time as variable length: Prepare refuses them without a Size (which is not sent, the scale is)
                if (t is SqlDbType.DateTime2 or SqlDbType.Time or SqlDbType.DateTimeOffset)
                    p.Size = 8;
                // a CHAR(32) / NCHAR(32) guid column (adopted): "N" text
                p.Value = MsSqlValues.ToValue(value, t, type.Length);
            }
            else
                p.Value = MsSqlValues.ToValue(value, null, 0);
            ((SqlParameterCollection)target).Add(p);
        }

        /// <summary>
        /// Set the value of a parameter created by <see cref="AddParameter{T}"/> (converted by its SqlDbType)
        /// </summary>
        public override void SetParameter<T>(DbParameter target, T value) => SetValue(target, value);

        static void SetValue<T>(DbParameter target, T value)
        {
            var p = (SqlParameter)target;
            // a String / byte[] is sent as it is for every type of a parameter that had one before
            if (typeof(T) == typeof(String) || typeof(T) == typeof(byte[]))
            {
                if (typeof(T) == typeof(String) && value is not null && p.SqlDbType == SqlDbType.Json)
                    p.Value = MsSqlJson.PlainNumbers((String)(Object)value);
                else
                    p.Value = value is null ? DBNull.Value : value;
                return;
            }
            var t = p.SqlDbType;
            var typed = t != SqlDbType.Variant && !(t == SqlDbType.NVarChar && p.Size == 0);
            // the parameter's previous box is overwritten in place (and set again: the parameter forgets its coerced value)
            p.Value = MsSqlValues.ToValue(value, typed ? t : null, p.Size, p.Value);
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

        /// <summary> SQL Server: the error number (2627, 1205, ...), not the HRESULT of DbException.ErrorCode </summary>
        public override String ErrorCode(Exception ex) => ex is SqlException se ? se.Number.ToString(CultureInfo.InvariantCulture) : base.ErrorCode(ex);

        /// <summary>
        /// SqlException.Number: 2627 / 2601 DuplicateKey, 1205 Deadlock, 1222 LockTimeout, 3960 / 3961 Serialization, -2 CommandTimeout, 208 /
        /// 2812 / 15151 TableMissing, 207 ColumnMissing, 102 / 156 / 105 / 170 Syntax, 2628 / 8152 / 8115 / 220 / 232 / 8114 / 1946 DataTooLong, 13609 / 1007 / 13608 / 13625 / 13643 InvalidJson, 515
        /// NullViolation, 547 ForeignKey (only when the message names a FOREIGN KEY: 547 is also a CHECK), 229 / 230 / 262 / 297 / 300 / 916
        /// Permission, 3906 ReadOnly, 4060 / 18456 / 53 / 233 ConnectionFailed, class 20+ or a broken transport ConnectionLost.
        /// </summary>
        public override DbErrorKind Classify(Exception ex)
        {
            for (var i = 0; ex != null && i < 8; ++i)
            {
                switch (ex)
                {
                    case SysWeaver.Db.DbException de:
                        return de.Kind;
                    case SqlException se:
                        return Classify(se);
                    case TimeoutException:
                    case SocketException:
                        return DbErrorKind.ConnectionFailed;
                    case IOException:
                        return DbErrorKind.ConnectionLost;
                    case OperationCanceledException:
                        return DbErrorKind.Unknown;
                }
                ex = ex.InnerException;
            }
            return DbErrorKind.Unknown;
        }

        /// <summary>
        /// The kind of a server error by its number (the first error of the collection decides, a batch reports the failing statement first)
        /// </summary>
        internal static DbErrorKind Classify(SqlException se)
        {
            var k = Classify(se.Number, se.Message);
            if (k != DbErrorKind.Unknown)
                return k;
            foreach (SqlError e in se.Errors)
            {
                k = Classify(e.Number, e.Message);
                if (k != DbErrorKind.Unknown)
                    return k;
            }
            return se.Class >= 20 ? DbErrorKind.ConnectionLost : DbErrorKind.Unknown;
        }

        internal static DbErrorKind Classify(int number, String message)
        {
            switch (number)
            {
                case 2627:
                case 2601:
                    return DbErrorKind.DuplicateKey;
                case 1205:
                    return DbErrorKind.Deadlock;
                case 1222:
                    return DbErrorKind.LockTimeout;
                case 3960:
                case 3961:
                    return DbErrorKind.Serialization;
                case -2:
                    return DbErrorKind.CommandTimeout;
                case 208:
                case 2812:
                case 15151:
                case 2702:
                    return DbErrorKind.TableMissing;
                case 207:
                    return DbErrorKind.ColumnMissing;
                case 102:
                case 105:
                case 156:
                case 170:
                case 319:
                    return DbErrorKind.Syntax;
                case 13609:
                case 1007:
                case 13608:
                case 13625:
                case 13643:
                    return DbErrorKind.InvalidJson;
                case 1946:
                case 2628:
                case 8152:
                case 8115:
                case 220:
                case 232:
                case 8114:
                case 8134:
                    return number == 8134 ? DbErrorKind.Unknown : DbErrorKind.DataTooLong;
                case 515:
                    return DbErrorKind.NullViolation;
                case 50000:
                    // the THROW of a selection of an unknown partition (MsSqlDialect.PartitionChecks)
                    return message != null && message.Contains(MsSqlDialect.PartitionMissingMarker, StringComparison.Ordinal) ? DbErrorKind.PartitionMissing : DbErrorKind.Unknown;
                case 547:
                    return message != null && message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase) ? DbErrorKind.ForeignKey : DbErrorKind.Unknown;
                case 229:
                case 230:
                case 262:
                case 297:
                case 300:
                case 916:
                case 18456:
                    return number == 18456 ? DbErrorKind.ConnectionFailed : DbErrorKind.Permission;
                case 3906:
                    return DbErrorKind.ReadOnly;
                case 4060:
                case 53:
                case 233:
                case -1:
                    return DbErrorKind.ConnectionFailed;
                case 10053:
                case 10054:
                    return DbErrorKind.ConnectionLost;
            }
            return DbErrorKind.Unknown;
        }

        #endregion//Errors

        static readonly MsSqlBulkLoader Loader = new();

        /// <summary>
        /// SqlBulkCopy over a typed DbDataReader adapter of the rows (inside the session's transaction)
        /// </summary>
        public override IDbBulkLoader GetBulkLoader() => Loader;

        /// <summary>
        /// sys.objects (FN / IF / TF / FS / FT: scalar and table valued functions) + sys.parameters (parameter_id > 0) in the schema
        /// </summary>
        internal override async ValueTask<String> CheckFunctionAsync(DbSession s, String schema, String name, int arity, String requires, CancellationToken ct)
        {
            var m = DbSqlHandler.Marker.ToString();
            var rows = await DbCatalogQuery.RowsAsync(s, String.Concat(
                "SELECT (SELECT COUNT(*) FROM sys.parameters p WHERE p.object_id = o.object_id AND p.parameter_id > 0) FROM sys.objects o ",
                "WHERE o.schema_id = SCHEMA_ID(", m, ") AND o.name = ", m, " AND o.type IN ('FN', 'IF', 'TF', 'FS', 'FT')"), [schema, name], ct);
            if (rows.Count == 0)
                return String.Concat("the function [", schema, "].[", name, "] doesn't exist (sys.objects)");
            if (Convert.ToInt32(rows[0][0], CultureInfo.InvariantCulture) == arity)
                return null;
            return String.Concat("[", schema, "].[", name, "] takes ", Convert.ToInt32(rows[0][0], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture), " arguments, not ", arity.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// Clear the provider's connection pool (closes the pooled connections). Safe to call twice.
        /// </summary>
        public override ValueTask DisposeAsync()
        {
            var cs = Interlocked.Exchange(ref ConnectionString, null);
            if (cs != null)
                using (var c = new SqlConnection(cs))
                    SqlConnection.ClearPool(c);
            return ValueTask.CompletedTask;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the state of the provider (initialized, server, dialect)
        /// </summary>
        public override String ToString() => String.Concat("MsSqlDbProvider ", ConnectionString == null ? "not initialized" : "initialized", Server == null ? "" : String.Concat(", server ", Server.ToText()),
            ", ", Dialect?.GetType().Name ?? "no dialect", ", capabilities: ", Capabilities == null ? "default" : "probed");
#endif//DEBUG
    }
}
