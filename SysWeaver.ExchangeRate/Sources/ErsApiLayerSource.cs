using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Serialization;

namespace SysWeaver.ExchangeRate.Sources
{

    /// <summary>
    /// A rate source with the "latest" api of the APILayer rate services (fixer.io, exchangeratesapi.io: the same json, an access key in the query string).
    /// The base of <see cref="ErsFixerDotIo"/> and <see cref="ErsExchangeRatesApiDotIo"/>.
    /// </summary>
    public abstract class ErsApiLayerSource : IRateSource, IDisposable
    {
        /// <summary>
        /// Create the source
        /// </summary>
        /// <param name="p">The api key</param>
        /// <param name="refreshMinutes">The minutes between refreshes (at least 1)</param>
        /// <param name="reference">The reference currency (must be a valid currency)</param>
        /// <exception cref="Exception">If the reference currency isn't valid</exception>
        protected ErsApiLayerSource(ApiKeyParams p, int refreshMinutes, String reference)
        {
            P = p;
            RefreshMinutes = Math.Max(1, refreshMinutes);
            var b = IsoData.IsoCurrency.TryGet(reference)?.Iso4217;
            if (b == null)
                throw new Exception(reference.ToQuoted() + " is not a valid reference currency!");
            Reference = b;
            S = SerManager.Get("json");
            Client = new HttpClient();
        }

        HttpClient Client;

        /// <inheritdoc />
        public void Dispose()
        {
            Interlocked.Exchange(ref Client, null)?.Dispose();
        }

        readonly ISerializerType S;
        readonly ApiKeyParams P;

        /// <inheritdoc />
        public abstract string Source { get; }

        /// <summary>
        /// The url of the latest rates, without the query string (ex: "https://data.fixer.io/api/latest")
        /// </summary>
        protected abstract String LatestUrl { get; }

        /// <summary>
        /// The text of a failure answer (the services name the field differently)
        /// </summary>
        /// <param name="type">The "type" of the error</param>
        /// <param name="message">The "message" of the error</param>
        /// <returns>The text, null or empty for a generic message</returns>
        protected abstract String ErrorText(String type, String message);

        /// <summary>
        /// The reference currency (a three letter ISO 4217 code)
        /// </summary>
        public readonly String Reference;

        /// <inheritdoc />
        public int RefreshMinutes { get; init; }

#pragma warning disable CS0649

        sealed class Error
        {
            public string code;
            public string type;
            public string message;
        }

        sealed class Data
        {
            public bool success;
            public long timestamp;
            public string @base;
            public Dictionary<string, decimal> rates;
            public Error error;
        }

#pragma warning restore

        /// <inheritdoc />
        public async Task<Rates> GetRates()
        {
            var b = Reference;
            var key = P.GetApiKey();
            var url = String.Concat(LatestUrl, "?access_key=", key, "&base=", b);
            byte[] data = await Client.GetByteArrayAsync(url).ConfigureAwait(false);
            var d = S.Create<Data>(data.AsSpan());
            if (!d.success)
            {
                var er = d.error;
                var e = er == null ? null : ErrorText(er.type, er.message);
                if (!string.IsNullOrEmpty(e))
                    throw new Exception(e);
                throw new Exception("Failed to get exchange rates!");
            }
            var time = DateTimeOffset.FromUnixTimeSeconds(d.timestamp).UtcDateTime;
            var rates = d.rates;
            return new Rates
            {
                LastUpdated = time,
                Source = Source,
                Reference = d.@base,
                From = rates.Select(x => new Rate { I = x.Key, R = x.Value }).ToArray(rates.Count),
            };
        }
    }
}
