using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Stores audited API calls and their clients in a MySql database (batched writes), and shows them in tables
    /// </summary>
    [WebApiUrl("Audit")]
    [WebMenuPath(null, "Admin/Audit", "Audit", "Audit information (API calls and clients)", "icons/fingerprint.svg", 10)]
    [WebMenuEmbedded(null, "Admin/Audit/Browser", "Audit browser", ApiAuditTools.BrowserUrl, "Search the audited API calls: who did what, when and from where", "icons/search.svg", -1, ApiAuditTools.ReadAuth)]
    public sealed partial class MySqlApiAuditService : IApiAuditService, IApiAuditReportService, IDisposable
    {
        /// <summary>
        /// Create the service, the database is initialized in the background and queued audit data is written every 100 ms
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Parameters, null uses defaults</param>
        public MySqlApiAuditService(ServiceManager manager, MySqlApiAuditParams p = null)
        {
            p = p ?? new MySqlApiAuditParams();
            Manager = manager;
            Db = LegacyStart(p, manager);
            InitDb(Db, p).RunAsync();
            WriteTask = new PeriodicTask(WriteData, 100);
        }

        // MIGRATION: old ReadOnly = "don't create / alter tables" (writes were allowed); the new DbParams.ReadOnly is strict.
        static Database LegacyStart(DbParams p, IMessageHost msg)
        {
            var ro = p.ReadOnly;
            if (!ro)
                return Database.Start(p, msg);
            p.ReadOnly = false;
            var auto = p.AutoEnsure;
            p.AutoEnsure = false;
            var policy = p.SchemaPolicy;
            p.SchemaPolicy = DbSchemaPolicy.ReportOnly;   // never creates or alters anything (schema, tables, columns, indices): only reports
            try
            {
                return Database.Start(p, msg);
            }
            finally
            {
                p.ReadOnly = ro;
                p.AutoEnsure = auto;
                p.SchemaPolicy = policy;
            }
        }

        // MIGRATION: old InitTable/ValidateTable added missing columns and indices (it also altered / dropped columns: not done anymore)
        static readonly DbSchemaPolicy LegacyPolicy = DbSchemaPolicy.AddMissing;

        /// <summary>
        /// Was c.InsertAsync(call). MIGRATION: a new call has End = default(DateTime) (0001-01-01 was stored); the typed insert of SysWeaver.Db rejects
        /// a default DateTime, so this is the same INSERT as raw SQL (every column, values as parameters; raw values aren't validated).
        /// </summary>
        static async ValueTask InsertCall(DbSession c, DbAuditApiCall x)
        {
            var t = c.Db.Table<DbAuditApiCall>();
            await c.ExecuteAsync($"INSERT INTO {t} ({t.Col(y => y.Id)},{t.Col(y => y.Api)},{t.Col(y => y.Group)},{t.Col(y => y.State)},{t.Col(y => y.Begin)},{t.Col(y => y.End)},{t.Col(y => y.Input)},{t.Col(y => y.Output)},{t.Col(y => y.UserName)},{t.Col(y => y.UserGuid)},{t.Col(y => y.Session)},{t.Col(y => y.ClientId)}) VALUES ({x.Id},{x.Api},{x.Group},{x.State},{x.Begin},{x.End},{x.Input},{x.Output},{x.UserName},{x.UserGuid},{x.Session},{x.ClientId})").ConfigureAwait(false);
        }

        /// <summary>
        /// The service manager, used to find an ip location service (<see cref="IIpLocation"/>)
        /// </summary>
        readonly ServiceManager Manager;

        volatile bool IsDisposing;

        /// <summary>
        /// Stops accepting audit data and stops the write task
        /// </summary>
        public void Dispose()
        {
            IsDisposing = true;
            Interlocked.Exchange(ref WriteTask, null)?.Dispose();

        }

        PeriodicTask WriteTask;


        /// <summary>
        /// The client rows used by one batch of calls, by (ip, language, time zone, user agent, device id): a client with many calls in a batch is
        /// read once and written once (<see cref="WriteClients"/>), not once per call
        /// </summary>
        sealed class BatchClient
        {
            public DbAuditApiClient Row;
            public bool Changed;
        }

        /// <summary>
        /// Get the id of the client of a call (the client row is created or counted)
        /// </summary>
        async Task<long> GetClient(DbSession c, Temp t, Dictionary<(String, String, String, String, String), BatchClient> batch)
        {
            var ua = (t.UserAgent ?? "").LimitLength(768, "");
            var key = (t.Ip, t.Language, t.TimeZone, ua, t.DeviceId);
            if (batch.TryGetValue(key, out var bc))
            {
                var r = bc.Row;
                r.Count += 1;
                r.Last = t.Time;
                r.LastId = t.Id;
                bc.Changed = true;
                return r.Id;
            }
            var client = await c.FirstOrDefaultAsync<DbAuditApiClient>(x =>
            x.Ip == t.Ip &&
            x.Language == t.Language &&
            x.TimeZone == t.TimeZone &&
            x.UserAgent == ua &&
            x.DeviceId == t.DeviceId).ConfigureAwait(false);
            var nd = new DbAuditApiClient
            {
                Ip = t.Ip,
                Language = t.Language,
                TimeZone = t.TimeZone,
                UserAgent = ua,
                DeviceId = t.DeviceId,
                Count = 1,
                First = t.Time,
                FirstId = t.Id,
                Last = t.Time,
                LastId = t.Id,
            };
            if (client == null)
            {
                nd.Id = await c.InsertAsync(nd).ConfigureAwait(false);
                batch[key] = new BatchClient { Row = nd };
                return nd.Id;
            }
            //  The database compares the texts by its collation (ex: case insensitive): another key of this batch may already have this row, it's
            //  counted there (two copies of the row would each write their own count, and one increment would be lost)
            foreach (var other in batch.Values)
            {
                if (other.Row.Id != client.Id)
                    continue;
                var r = other.Row;
                r.Count += 1;
                r.Last = t.Time;
                r.LastId = t.Id;
                other.Changed = true;
                batch[key] = other;
                return r.Id;
            }
            client.Count += 1;
            client.Last = t.Time;
            client.LastId = t.Id;
            batch[key] = new BatchClient { Row = client, Changed = true };
            return client.Id;
        }

        /// <summary>
        /// Write the counted client rows of a batch (one update per client row, keys that share a row share the entry)
        /// </summary>
        static async Task WriteClients(DbSession c, Dictionary<(String, String, String, String, String), BatchClient> batch)
        {
            foreach (var x in batch.Values.Distinct())
                if (x.Changed)
                    await c.UpdateAsync(x.Row, r => new { r.Count, r.Last, r.LastId }).ConfigureAwait(false);
        }

        readonly ITextSerializerType JsonSer = SerManager.GetText("json");

        /// <inheritdoc />
        public async Task Flush()
            => await WriteData().ConfigureAwait(false);

        readonly AsyncLock WriteLock = new();

        async Task<bool> WriteData()
        {
            using var _ = await WriteLock.Lock().ConfigureAwait(false);
            var q = Calls;
            for (; ; )
            {
                List<Temp> write = null;
                while (q.TryDequeue(out var t))
                {
                    write = write ?? new List<Temp>();
                    write.Add(t);
                }
                if (write == null)
                    return true;

                var count = write.Count;
                Dictionary<long, DbAuditApiCall> calls = new Dictionary<long, DbAuditApiCall>(count);
                List<DbAuditApiCall> orderedCalls = new List<DbAuditApiCall>(count);
                var ser = JsonSer;
                await using (var c = await Db.OpenAsync().ConfigureAwait(false))
                {
                    // MIGRATION: isolation (old: REPEATABLE READ, new DbTxMode.Snapshot: REPEATABLE READ too), the client rows are read (GetClient) and
                    // then written (counted) in this transaction
                    await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
                    var clients = new Dictionary<(String, String, String, String, String), BatchClient>();
                    for (int i = 0; i < count; ++ i)
                    {
                        var temp = write[i];
                        DbAuditApiCall data;
                        var id = temp.Id;
                        var type = temp.Type;
                        var auth = temp.Auth;
                        var val = temp.Value;
                        if (type == 0)
                        {
                            var clientId = await GetClient(c, temp, clients).ConfigureAwait(false);
                            var api = temp.Api;
                            data = new DbAuditApiCall
                            {
                                Api = api.Uri,
                                Begin = temp.Time,
                                ClientId = clientId,
                                Group = api.AuditGroup.LimitLength(32, ""),
                                Id = id,
                                Input = val == null ? null : ser.ToStringWithoutType(val).LimitLength(MaxDataLength, ""),
                                UserGuid = auth?.Guid,
                                Session = temp.SessionId,
                                UserName = auth?.Username,
                            };
                            orderedCalls.Add(data);
                            calls[id] = data;
                        }
                        else
                        {
                            if (!calls.TryGetValue(id, out data))
                            {
                                data = new DbAuditApiCall
                                {
                                    Id = id,
                                };
                                orderedCalls.Add(data);
                                calls[id] = data;
                            }
                            data.State = type;
                            data.End = temp.Time;
                            data.UserGuid = auth?.Guid;
                            data.UserName = auth?.Username;
                            if (type == 1)
                                data.Output = val == null ? null : ser.ToStringWithoutType(val).LimitLength(MaxDataLength, "");
                            else
                                data.Output = (temp.Value as Exception).Message.LimitLength(MaxDataLength, "");
                        }
                    }
                    await WriteClients(c, clients).ConfigureAwait(false);
                    foreach (var oc in orderedCalls)
                    {
                        if (oc.Api == null)
                        {
                            await c.UpdateAsync(oc, x => new { x.State, x.End, x.UserGuid, x.UserName, x.Output }).ConfigureAwait(false);
                        }
                        else
                        {
                            await InsertCall(c, oc).ConfigureAwait(false);
                        }
                    }
                    await tr.CommitAsync().ConfigureAwait(false);   
                }

            }
        }

        static async Task InitDb(Database db, MySqlApiAuditParams p)
        {
            await db.Ready.ConfigureAwait(false);
            //  InitTable did nothing when ReadOnly
            if (p.ReadOnly)
                return;
            await db.EnsureAsync(LegacyPolicy, db.Table<DbAuditApiCall>()).ConfigureAwait(false);
            await db.EnsureAsync(LegacyPolicy, db.Table<DbAuditApiClient>()).ConfigureAwait(false);
        }

        sealed class Temp
        {

            public readonly Byte Type;
            public readonly long Id;
            public readonly Auth.Authorization Auth;
            public readonly String TimeZone;
            public readonly String UserAgent;
            public readonly String Language;
            public readonly String DeviceId;
            public readonly String SessionId;
            public readonly String Ip;
            public readonly IHttpApiAudit Api;
            public readonly object Value;
            public readonly DateTime Time;

            public Temp(byte type, long id, object value, Auth.Authorization auth, string sessionId, string deviceId, string timeZone, string userAgent, string language, string ip, IHttpApiAudit api)
            {
                Type = type;
                Id = id;
                DeviceId = deviceId;
                Value = value;
                Auth = auth;
                TimeZone = timeZone;
                UserAgent = userAgent;
                Language = language;
                Ip = ip;
                Api = api;
                SessionId = sessionId;
                Time = DateTime.UtcNow;
            }

            public Temp(byte type, long id, object value, Auth.Authorization auth)
            {
                Time = DateTime.UtcNow;
                Type = type;
                Id = id;
                Value = value;
                Auth = auth;
            }

        }


        readonly ConcurrentQueue<Temp> Calls = new ConcurrentQueue<Temp>();

        /// <inheritdoc />
        public void OnApiBegin(long id, HttpServerRequest r, IHttpApiAudit api, object value)
        {
            if (IsDisposing)
                return;
            //  r is null for a system event (no request: no user, session or client)
            var s = r?.Session;
            Calls.Enqueue(new Temp(0, id, value, s?.Auth, s?.TokenHash ?? "", s?.DeviceId ?? "", s?.ClientTimeZone ?? "", s?.UserAgent ?? "", s?.ClientLanguage ?? "", r?.GetIpAddress() ?? "", api));
        }

        /// <inheritdoc />
        public void OnApiEnd(long id, HttpServerRequest r, IHttpApiAudit api, object value)
        {
            if (IsDisposing)
                return;
            Calls.Enqueue(new Temp(1, id, value, r?.Session.Auth));
        }

        /// <inheritdoc />
        public void OnApiException(long id, HttpServerRequest r, IHttpApiAudit api, Exception ex)
        {
            if (IsDisposing)
                return;
            Calls.Enqueue(new Temp(2, id, ex, r?.Session.Auth));
        }

        readonly Database Db;

        const String AuditAuth = Roles.Admin + ",Ops";


        static void RemoveAllButLast(ref TableDataFilter[] filters, String removeKey)
        {
            var c = filters.Length;
            List<TableDataFilter> n = new(c);
            --c;
            for (int i = 0; i < c - 1; ++i)
            {
                var f = filters[i];
                if (!f.ColName.FastEquals(removeKey))
                    n.Add(f);
            }
            if (n.Count == c)
                return;
            n.Add(filters[c]);
            filters = n.ToArray();
        }

        /// <summary>
        /// Show all auditable API calls made
        /// </summary>
        /// <param name="r">Table request</param>
        /// <returns>Auditable API calls made</returns>
        [WebApi]
        [WebApiAuth(AuditAuth)]
        [WebMenuTable(null, "Admin/Audit/Api calls", "API calls", null, "icons/network.svg", 0)]
        [WebApiRequestCache(1)]
        public async Task<TableData> ApiCallTable(TableDataRequest r)
        {
            if (r.Param != null)
            {
                var id = long.Parse(r.Param);
                r.Filters = r.Filters.Push(new TableDataFilter
                {
                    ColName = nameof(DbAuditApiCall.ClientId),
                    Op = TableDataFilterOps.Equals,
                    Value = r.Param
                });
                RemoveAllButLast(ref r.Filters, nameof(DbAuditApiCall.ClientId));
            }
            //  MIGRATION: DbTableData refuses unindexed filters, caps the skip (MaxSkip), cuts text cells to MaxCellBytes and has a 10 s timeout +
            //  EXPLAIN guard (old GetAsTableData: none of these). No [DbAllowSort] / [DbAllowFilter] on DbAuditApiCall: every stored column is indexed, the column
            //  props make the UI offer only the seeking filters (no Contains / EndsWith / NotEqual / NoneOf on this big table)
            return await DbTableData.GetAsync(Db.Table<DbAuditApiCall>(), r, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.RefreshRate = 2000;
                o.MaxAllowedRows = 100000;
                o.Hide(x => x.ClientId, r.Param != null);
            }).ConfigureAwait(false);
        }


        /// <summary>
        /// Show all client's that made an auditable API call
        /// </summary>
        /// <param name="r">Table request</param>
        /// <returns>Clients</returns>
        [WebApi]
        [WebApiAuth(AuditAuth)]
        [WebMenuTable(null, "Admin/Audit/Clients", "Clients", null, "icons/computer.svg", 1)]
        [WebApiRequestCache(1)]
        public async Task<TableData> ClientTable(TableDataRequest r)
        {
            if (r.Param != null)
            {
                var id = long.Parse(r.Param);
                r.Filters = r.Filters.Push(new TableDataFilter
                {
                    ColName = nameof(DbAuditApiClient.Id),
                    Op = TableDataFilterOps.Equals,
                    Value = r.Param
                });
                RemoveAllButLast(ref r.Filters, nameof(DbAuditApiClient.Id));
            }
            //  MIGRATION: DbTableData refuses unindexed filters, caps the skip (MaxSkip), cuts text cells to MaxCellBytes and has a 10 s timeout +
            //  EXPLAIN guard (old GetAsTableData: none of these). No [DbAllowSort] / [DbAllowFilter] on DbAuditApiClient: LastId / FirstId (Last / First are indexed and sort the
            //  same way) and UserAgent (up to 4096 chars) would scan the whole client table, the UI offers no filter / sort on them
            return await DbTableData.GetAsync(Db.Table<DbAuditApiClient>(), r, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.RefreshRate = 2000;
                o.MaxAllowedRows = 100000;
                o.Hide(x => x.Id, r.Param != null);
            }).ConfigureAwait(false);
        }

    }
}
