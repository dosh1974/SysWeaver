using System;
using System.Reflection;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.Db;
using SysWeaver.MicroService;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.IpLocation.Caches
{


    /// <summary>
    /// An ip location cache that stores the locations in a MySql database (with a memory cache in front of it)
    /// </summary>
    public sealed class IpLocationMySqlCache : IIpLocationCache
    {
        /// <summary>
        /// Create the cache (the database tables are created in the background)
        /// </summary>
        /// <param name="msg">Optional message host, used to report database messages</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public IpLocationMySqlCache(IMessageHost msg = null, IpLocationMySqlCacheParams p = null)
        {
            p = p ?? new IpLocationMySqlCacheParams();
            MaxDays = Math.Max(1, p.DbCachedDays);
            var db = LegacyStart(p, msg);
            Db = db;
            Init(db, p).RunAsync();
            Cache = new FastMemCache<string, Location>(TimeSpan.FromMinutes(Math.Max(1, p.MaxMemCachedMinutes)), StringComparer.Ordinal);
            Ser = SerManager.GetText("json");
        }

        readonly ITextSerializerType Ser;
        readonly FastMemCache<String, Location> Cache;
        readonly int MaxDays;

        Database Db;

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

        static async Task Init(Database db, IpLocationMySqlCacheParams p)
        {
            await db.Ready.ConfigureAwait(false);
            //  InitTable<DbIpLocation>: did nothing when ReadOnly
            if (p.ReadOnly)
                return;
            await db.EnsureAsync(LegacyPolicy, db.Table<DbIpLocation>()).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public ValueTask<Location> Get(string ip, Func<string, Task<Location>> getFromSource)
            => Cache.GetOrUpdateAsync(ip, DbGet, getFromSource);

        static readonly DateTime CityAdded = new DateTime(2026, 09, 07, 09, 45, 00);

        async Task<Location> DbGet(string ip, Func<string, Task<Location>> getFromSource)
        {
            DbIpLocation res;
            await using (var c = await Db.OpenAsync().ConfigureAwait(false))
            {
                res = await c.FirstOrDefaultAsync<DbIpLocation>(x => x.Ip == ip).ConfigureAwait(false);
                if (res != null)
                {
                    var old = DateTime.UtcNow.AddDays(-MaxDays);
                    if (res.Added >= old)
                    {
                        var d = res.Data;
                        if (d == null)
                            return null;
                        var ipl = Ser.FromString<Location>(d);
                        if (ipl.City != null)
                            return ipl;
                        if (res.Added > CityAdded)
                            return ipl;
                    }
                }
            }
            //  The source (a remote service) is asked without a database connection or transaction: a slow source no longer holds a pooled
            //  connection and the row locks for every new address
            var data = await getFromSource(ip).ConfigureAwait(false);
            var json = data == null ? null : Ser.ToString(data);
            //  A location that doesn't fit the column (DbIpLocation.MaxDataLength) is returned but not cached (it was a "Data too long" error before)
            if (json?.Length > DbIpLocation.MaxDataLength)
                return data;
            await using (var c = await Db.OpenAsync().ConfigureAwait(false))
            {
                //  MIGRATION: isolation: was BeginTransactionAsync() = REPEATABLE READ (server default), DbTxMode.Snapshot keeps REPEATABLE READ
                await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
                if (res != null)
                    await c.DeleteAsync(res).ConfigureAwait(false);
                await c.InsertAsync(new DbIpLocation
                {
                    Ip = ip,
                    Added = DateTime.UtcNow,
                    Data = json,
                }).ConfigureAwait(false);
                await tr.CommitAsync().ConfigureAwait(false);
            }
            return data;
        }

        /// <summary>
        /// All locations cached in the DB
        /// </summary>
        /// <param name="r">The table request</param>
        /// <returns>The table data (at most 2000 rows)</returns>
        [WebApi("Debug/{0}")]
        [WebApiAuth(Roles.Debug)]
        [WebMenuTable(null, "Locations", "Locations", null, null)]
        public async Task<TableData> LocationTable(TableDataRequest r)
        {
            //  MIGRATION: the computed Map / Flag / Address / City / AS / Source columns are served by DbTableData (ServeComputed, from the stored members).
            //  The text cells are not cut (MaxCellBytes: Data holds up to 16384 chars of json, the computed members parse it). The filters stay seek only
            //  (DbIpLocation has no [DbAllowFilter]: one row per IP seen, too big for Contains / EndsWith scans; old: allowed). Still new: a 10 s timeout, the EXPLAIN guard
            //  and the cap on the skip (MaxSkip), refused requests throw DbTableDataRefusedException (old GetAsTableData: none of these, bad filters were ignored)
            return await DbTableData.GetAsync(Db.Table<DbIpLocation>(), r, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.RefreshRate = 2000;
                o.MaxAllowedRows = 100000;
            }).ConfigureAwait(false);
        }




    }
}
