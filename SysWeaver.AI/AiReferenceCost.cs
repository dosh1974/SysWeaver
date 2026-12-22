using System;
using System.Globalization;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// The reference cost of a model: what one reference request costs in USD, a single number to compare the prices of models by.
    /// A reference request is an agent's request in a long conversation: a little new input, a lot of input read from the provider's prompt cache
    /// and a short answer. With these counts the three prices weigh about the same for most models (a cached token typically costs a tenth of an
    /// input token, an output token four to eight input tokens), so no single price decides the order. A model without a cached price pays the
    /// input price for the cached tokens. Real costs vary with the workload and with how verbose a model is (reasoning tokens are output tokens).
    /// </summary>
    public static class AiReferenceCost
    {
        /// <summary>
        /// The new (uncached) input tokens of a reference request (10 times the output)
        /// </summary>
        public const long InputTokens = 1_000_000;

        /// <summary>
        /// The cached input tokens (prompt cache hits) of a reference request (100 times the output)
        /// </summary>
        public const long CachedTokens = 10_000_000;

        /// <summary>
        /// The output tokens (reasoning included) of a reference request
        /// </summary>
        public const long OutputTokens = 100_000;

        /// <summary>
        /// The reference cost from the token prices: InputCost * InputTokens + CachedInputCost * CachedTokens + OutputCost * OutputTokens
        /// </summary>
        /// <param name="inputCost">The cost of input tokens in USD per million tokens, null if unknown</param>
        /// <param name="cachedInputCost">The cost of cached input tokens in USD per million tokens, null if unknown (the input cost applies)</param>
        /// <param name="outputCost">The cost of output tokens in USD per million tokens, null if unknown</param>
        /// <returns>The cost of a reference request in USD, null if the input or the output cost is unknown</returns>
        public static double? Of(double? inputCost, double? cachedInputCost, double? outputCost)
        {
            if (!(inputCost.HasValue && outputCost.HasValue))
                return null;
            return (inputCost.Value * InputTokens + (cachedInputCost ?? inputCost.Value) * CachedTokens + outputCost.Value * OutputTokens) * 1e-6;
        }

        /// <summary>
        /// What a reference request is, ex: "a request of 1,000,000 input, 10,000,000 cached input and 100,000 output tokens"
        /// </summary>
        public static readonly String Description = String.Format(CultureInfo.InvariantCulture,
            "a request of {0:#,0} input, {1:#,0} cached input and {2:#,0} output tokens", InputTokens, CachedTokens, OutputTokens);
    }

    /// <summary>
    /// Format a reference cost (<see cref="AiReferenceCost"/>): USD with 4 decimals, ex: "$0.1250"
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataReferenceCostAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Format a reference cost
        /// </summary>
        public TableDataReferenceCostAttribute()
            : base(TableDataFormats.Number, 4, "{0}", "{0} USD for " + AiReferenceCost.Description + " (the reference cost)\nRaw: {2}", "True", "USD")
        {
        }
    }
}
