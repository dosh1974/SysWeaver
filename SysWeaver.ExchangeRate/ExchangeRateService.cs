using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.IsoData;
using SysWeaver.MicroService;

namespace SysWeaver.ExchangeRate
{

    /// <summary>
    /// Provides exchange rates, collected (and kept updated) from the available rate sources (<see cref="IRateSource"/>)
    /// </summary>
    [RequiredDep<IRateSource>]
    [WebApiUrl("ExchangeRates")]
    [WebMenuPath(null, "Data/ExchangeRates", "Exchange rates", "Exchange rates and their sources", "IconRefund", 10)]
    public sealed partial class ExchangeRateService : IDisposable, IPerfMonitored, IHaveStats, IRunTimeWebApiAuth
    {
        /// <summary>
        /// Create the service, all rate sources of the manager are used
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public ExchangeRateService(ServiceManager manager, ExchangeRateParams p = null)
        {
            p = p ?? new ExchangeRateParams();
            Manager = manager;

            var auth = p.Auth;
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                { nameof(RatesTable), auth },
                { nameof(SourcesTable), auth },
                { nameof(AllRatesTable), auth },
            }.Freeze();


            Dictionary<String, String> newToOldMap = new(StringComparer.Ordinal);
            foreach (var x in p.OldToNewRateMap.Nullable())
            {
                var kv = x?.Trim();
                if (String.IsNullOrEmpty(kv))
                    continue;
                var r = kv.Split('=');
                if (r.Length != 2)
                    throw new ArgumentException("Must contain a Key=Value pair, found " + x.ToQuoted(), nameof(p.OldToNewRateMap));
                var k = r[0].FastTrimToUpper();
                var v = r[1].FastTrimToUpper();
                if (k.Length <= 0)
                    throw new ArgumentException("Must contain a Key=Value pair, found " + x.ToQuoted(), nameof(p.OldToNewRateMap));
                if (v.Length <= 0)
                    throw new ArgumentException("Must contain a Key=Value pair, found " + x.ToQuoted(), nameof(p.OldToNewRateMap));
                newToOldMap.Add(k, v);
            }
            var cacheFolder = p.CacheFolder;
            List<RateSource> sources = new List<RateSource>();
            Sources = sources;
            List<Task> updateNow = new List<Task>();
            var utcNowTicks = DateTime.UtcNow.Ticks;
            var maxAge = TimeSpan.FromMinutes(3);
            var maxSchedule = TimeSpan.FromMinutes(1);
            var pf = PerfMon;
            foreach (var x in manager.GetAll<IRateSource>(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Oldest))
            {
                var s = new RateSource(x, cacheFolder, pf, newToOldMap);
                sources.Add(s);
                var updateTicks = TimeSpan.TicksPerMinute * x.RefreshMinutes;
                var nextPeriod = (utcNowTicks / updateTicks) + 1;
                var nextUpdate = new DateTime(nextPeriod * updateTicks, DateTimeKind.Utc);
                var cr = s.Rates;
                if (cr == null)
                {
                    updateNow.Add(s.UpdateRates());
                }
                else
                {
                    if ((nextUpdate - cr.LastUpdated) < maxAge)
                        updateNow.Add(s.UpdateRates());
                }
            }
            if (updateNow.Count > 0)
                Task.WhenAll(updateNow).RunAsync();
            foreach (var x in sources)
                x.StartUpdating(maxSchedule);
        }
        
        /// <inheritdoc />
        public void Dispose()
        {
            foreach (var x in Sources)
                x.Dispose();
        }

        readonly List<RateSource> Sources;


        readonly ServiceManager Manager;

        const String SystemName = "ExchangeRate";

        /// <inheritdoc />
        public PerfMonitor PerfMon { get; } = new PerfMonitor(SystemName);

        public IReadOnlyDictionary<string, string> MethodAuths { get; init; }

        /// <summary>
        /// The source currently used for rates, or a note when no source has any rates yet (a fresh install without a cache, all sources failing).
        /// </summary>
        public override string ToString()
        {
            GetSourceRates(out var x);
            return x?.S?.ToString() ?? "No rates available yet";
        }

        /// <summary>
        /// Get all rates
        /// </summary>
        /// <returns></returns>
        RateCache GetSourceRates(out RateSource src)
        {
            RateCache best = null;
            src = null;
            TimeSpan bestTime = TimeSpan.MaxValue;
            var now = DateTime.UtcNow;
            foreach (var x in Sources)
            {
                var r = x.Rates;
                if (r == null)
                    continue;
                var age = now - r.LastUpdated;
                if (age < bestTime)
                {
                    best = r;
                    bestTime = age;
                    src = x;
                }
                if (age < x.Fail)
                    return r;
            }
            return best;
        }

        /// <summary>
        /// Get the current rates (from the source with the most recently updated rates, a source that updates in time is preferred)
        /// </summary>
        /// <returns>The rates, null if no source has any rates yet</returns>
        public RateCache GetRates()
            => GetSourceRates(out var _);

        /// <summary>
        /// Get rates if they have been updated
        /// </summary>
        /// <param name="newerThan">The time of the rates that the caller already has (UTC)</param>
        /// <returns>The rates if they are newer than <paramref name="newerThan"/>, else null</returns>
        [WebApi]
        [WebApiAuth(Roles.Service)]
        public Rates SyncRates(DateTime newerThan)
        {
            var r = GetRates();
            if (r == null)
                return null;
            if (r.LastUpdated <= newerThan)
                return null;
            return r.Original;
        }

        /// <summary>
        /// The current exchange rates
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth]
        [WebMenuTable(null, "Data/ExchangeRates/RatesTable", "Current rates", null, "IconCashBill", 1)]
        [WebApiClientCache(10)]
        [WebApiRequestCache(14)]
        public TableData RatesTable(TableDataRequest request)
        {
            request = request ?? new TableDataRequest();
            var comp = "USD";
            Decimal compMag = 1000;


            var c = GetRates();
            if (c == null)
                return null;
            var from = IsoCurrency.TryGet(c.Reference);
            if (from == null) 
                return null;

            var compI = IsoCurrency.TryGet(comp);
            if (compI == null)
                return null;
            comp = compI.Iso4217;


            var data = TableDataTools.Get(request, 15000, c.Original.From.Select(x => new RateRow(c, x, compI, compMag)).Where(x => x.Iso4217 != null));
            var cols = data.Cols;
            if (cols != null)
            {
                data.Title = "Exchange rates";
                var cl = cols.Length;
                var col = cols[RateColumn];
                col.Title = "One " + from.Iso4217;
                col.Desc = "Value of " + from.ToString(1, CurrencyFormatOptions.ApplyThousandsSeparator | CurrencyFormatOptions.Symbol) + " (one " + from.Iso4217 + ") in local currency";
                col = cols[ToColumn];
                col.Format = RateRow.CurrencyFormat(comp);
                col.Title = compMag + " local in " + comp;
                col.Desc = "Value of " + compMag + " local units in " + compI.Name + " (" + comp + ")";
                col = cols[FromColumn];
                col.Title = compMag + " " + comp + " in local";
                col.Desc = "Value of " + compI.ToString(compMag, CurrencyFormatOptions.ApplyThousandsSeparator | CurrencyFormatOptions.Symbol) + " (" + comp + ") in local currency";
            }
            return data;
        }


        /// <summary>
        /// The sources for exchange rates
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth]
        [WebMenuTable(null, "Data/ExchangeRates/SourceTables", "Sources", null, "IconTableCountry", 2)]
        [WebApiClientCache(10)]
        [WebApiRequestCache(14)]
        public TableData SourcesTable(TableDataRequest request)
        {
            GetSourceRates(out var cs);
            return TableDataTools.Get(request, 15000, Sources.Select(x => new SourceRow(x, cs)));
        }

        /// <summary>
        /// The exchange rates from all sources
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth]
        [WebMenuTable(null, "Data/ExchangeRates/AllRatesTable", "All rates", null, "IconCashBills", 3)]
        [WebApiClientCache(10)]
        [WebApiRequestCache(14)]
        public TableData AllRatesTable(TableDataRequest request)
        {
            request = request ?? new TableDataRequest();
            var comp = "USD";
            Decimal compMag = 1000;

            var compI = IsoCurrency.TryGet(comp);
            if (compI == null)
                return null;
            comp = compI.Iso4217;

            List<AllRateRow> a = new List<AllRateRow>();
            foreach (var ss in Sources)
            {
                var rates = ss.Rates;
                if (rates != null)
                {
                    var s = rates.Source;
                    var sr = rates.Reference;
                    foreach (var x in rates.Original.From)
                    {
                        var t = new AllRateRow(s, sr, rates, x, compI, compMag);
                        if (t.Iso4217 != null)
                            a.Add(t);
                    }
                }
            }
            var data = TableDataTools.Get(request, 15000, a);
            var cols = data.Cols;
            if (cols != null)
            {
                data.Title = "All exchange rates";
                var cl = cols.Length;
                var col = cols[SRateColumn];
                col.Title = "One reference";
                col.Desc = "Value of one reference unit in local currency";
                col = cols[SToColumn];
                col.Format = RateRow.CurrencyFormat(comp);
                col.Title = compMag + " local in " + comp;
                col.Desc = "Value of " + compMag + " local units in " + compI.Name + " (" + comp + ")";
                col = cols[SFromColumn];
                col.Title = compMag + " " + comp + " in local";
                col.Desc = "Value of " + compI.ToString(compMag, CurrencyFormatOptions.ApplyThousandsSeparator | CurrencyFormatOptions.Symbol) + " (" + comp + ") in local currency";
            }
            return data;
        }

        static readonly int RateColumn = TableDataTools.GetColumnIndex<RateRow>(nameof(RateRow.Rate));
        static readonly int ToColumn = TableDataTools.GetColumnIndex<RateRow>(nameof(RateRow.To));
        static readonly int FromColumn = TableDataTools.GetColumnIndex<RateRow>(nameof(RateRow.From));

        static readonly int SRateColumn = TableDataTools.GetColumnIndex<AllRateRow>(nameof(RateRow.Rate));
        static readonly int SToColumn = TableDataTools.GetColumnIndex<AllRateRow>(nameof(RateRow.To));
        static readonly int SFromColumn = TableDataTools.GetColumnIndex<AllRateRow>(nameof(RateRow.From));


        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            foreach (var x in Sources)
            {
                foreach (var t in x.Fails.GetStats(SystemName, String.Join(x.S.Source, "Fails.", '.')))
                    yield return t;
             }
        }
    }

}
