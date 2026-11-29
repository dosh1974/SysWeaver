using System;

namespace SysWeaver.ExchangeRate.Sources
{

    /// <summary>
    /// A rate source that gets the rates from fixer.io
    /// </summary>
    public sealed class ErsFixerDotIo : ErsApiLayerSource
    {

        /// <summary>
        /// Create the source
        /// </summary>
        /// <param name="p">Parameters (the reference currency must be a valid currency)</param>
        /// <exception cref="Exception">If the reference currency isn't valid</exception>
        public ErsFixerDotIo(ErsFixerDotIoParams p) : base(p, p.RefreshMinutes, p.Reference)
        {
        }

        /// <inheritdoc />
        public override string Source => "https://fixer.io/";

        /// <inheritdoc />
        protected override String LatestUrl => "https://data.fixer.io/api/latest";

        /// <inheritdoc />
        protected override String ErrorText(String type, String message) => type;
    }
}
