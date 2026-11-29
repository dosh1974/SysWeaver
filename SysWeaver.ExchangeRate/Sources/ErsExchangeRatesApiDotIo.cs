using System;

namespace SysWeaver.ExchangeRate.Sources
{

    /// <summary>
    /// A rate source that gets the rates from exchangeratesapi.io
    /// </summary>
    public sealed class ErsExchangeRatesApiDotIo : ErsApiLayerSource
    {

        /// <summary>
        /// Create the source
        /// </summary>
        /// <param name="p">Parameters (the reference currency must be a valid currency)</param>
        /// <exception cref="Exception">If the reference currency isn't valid</exception>
        public ErsExchangeRatesApiDotIo(ErsExchangeRatesApiDotIoParams p) : base(p, p.RefreshMinutes, p.Reference)
        {
        }

        /// <inheritdoc />
        public override string Source => "https://exchangeratesapi.io/";

        /// <inheritdoc />
        protected override String LatestUrl => "https://api.exchangeratesapi.io/v1/latest";

        /// <inheritdoc />
        protected override String ErrorText(String type, String message) => message;
    }
}
