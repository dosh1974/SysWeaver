using System;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// Format a token price in USD per million tokens, ex: "$2.5000" (4 decimals, as the prices of cheap models and cached tokens are fractions of a cent)
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataTokenCostAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Format a token price in USD per million tokens
        /// </summary>
        public TableDataTokenCostAttribute()
            : base(TableDataFormats.Number, 4, "{0}", "{0} USD per million tokens\nRaw: {2}", "True", "USD")
        {
        }
    }

    /// <summary>
    /// Format an amount in USD with 4 decimals, ex: "$0.0123" (the spend on AI models, where a request often costs a fraction of a cent)
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataSpendAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Format an amount in USD with 4 decimals
        /// </summary>
        public TableDataSpendAttribute()
            : base(TableDataFormats.Number, 4, "{0}", "Raw: {2}", "True", "USD")
        {
        }
    }
}
