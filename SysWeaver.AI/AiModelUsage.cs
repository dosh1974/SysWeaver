using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace SysWeaver.AI
{
    /// <summary>
    /// The usage of the AI models since the process started (in memory only), per AI service and model:
    /// requests, tokens, the estimated spend (from the <see cref="AiModelCatalog"/> prices at the time of use), the generated images and
    /// when and by whom a model was last used.
    /// The AI services record it (<see cref="AiServiceBase"/>: chats, completions, query sessions and image generation), the
    /// "LLM models" and "Image models" tables show it.
    /// </summary>
    public static class AiModelUsage
    {
        /// <summary>
        /// The usage of one model of one service
        /// </summary>
        public sealed class Stats
        {
            /// <summary>
            /// The name of the AI service (<see cref="AiServiceBase.Name"/>)
            /// </summary>
            public String Service;

            /// <summary>
            /// The model id, as the service reported it
            /// </summary>
            public String Model;

            /// <summary>
            /// The number of recorded requests (a request with tool calls can make several calls to the model)
            /// </summary>
            public long Requests;

            /// <summary>
            /// The number of input tokens, the cached ones included
            /// </summary>
            public long InputTokens;

            /// <summary>
            /// The number of input tokens that were read from the provider's prompt cache
            /// </summary>
            public long CachedTokens;

            /// <summary>
            /// The number of output tokens (reasoning included)
            /// </summary>
            public long OutputTokens;

            /// <summary>
            /// The number of generated or edited images
            /// </summary>
            public long Images;

            /// <summary>
            /// The number of web searches made by the model (<see cref="AiServiceBase.Search"/>)
            /// </summary>
            public long Searches;

            /// <summary>
            /// The estimated spend in USD of the requests whose model has known prices, null if none had
            /// </summary>
            public double? Spend;

            /// <summary>
            /// When the model was last used (UTC)
            /// </summary>
            public DateTime LastUsed;

            /// <summary>
            /// The name of the user that last used the model, null if unknown (ex: a background task)
            /// </summary>
            public String LastUser;

            /// <summary>
            /// Create a copy
            /// </summary>
            internal Stats Clone() => (Stats)MemberwiseClone();
        }

        static readonly ConcurrentDictionary<String, Stats> Entries = new ConcurrentDictionary<String, Stats>(StringComparer.OrdinalIgnoreCase);

        static String GetKey(String service, String model) => String.Concat(service ?? "", "\n", model ?? "");

        static Stats GetEntry(String service, String model)
            => Entries.GetOrAdd(GetKey(service, model), _ => new Stats { Service = service ?? "", Model = model ?? "" });

        /// <summary>
        /// Record the tokens of a request
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="model">The model id</param>
        /// <param name="inputTokens">The input tokens, the cached ones included</param>
        /// <param name="cachedTokens">The input tokens that were read from the provider's prompt cache</param>
        /// <param name="outputTokens">The output tokens (reasoning included)</param>
        /// <param name="user">The name of the user that the request was made for, null if unknown (the user of the current <see cref="AiUsageScope"/> is used)</param>
        public static void RecordTokens(String service, String model, long inputTokens, long cachedTokens, long outputTokens, String user = null)
        {
            if (String.IsNullOrEmpty(model))
                return;
            if (inputTokens < 0)
                inputTokens = 0;
            if (outputTokens < 0)
                outputTokens = 0;
            cachedTokens = Math.Clamp(cachedTokens, 0, inputTokens);
            var cost = AiModelCatalog.Get(model)?.EstimateCost(inputTokens - cachedTokens, outputTokens, cachedTokens);
            var e = GetEntry(service, model);
            lock (e)
            {
                ++e.Requests;
                e.InputTokens += inputTokens;
                e.CachedTokens += cachedTokens;
                e.OutputTokens += outputTokens;
                if (cost.HasValue)
                    e.Spend = (e.Spend ?? 0) + cost.Value;
                Used(e, user);
            }
            AiUsageScope.CurrentChat?.AddCost(cost);
        }

        /// <summary>
        /// Record generated or edited images
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="model">The model id</param>
        /// <param name="count">The number of images</param>
        /// <param name="user">The name of the user that the images were made for, null if unknown (the user of the current <see cref="AiUsageScope"/> is used)</param>
        public static void RecordImages(String service, String model, int count = 1, String user = null)
        {
            if (String.IsNullOrEmpty(model) || (count <= 0))
                return;
            var e = GetEntry(service, model);
            lock (e)
            {
                ++e.Requests;
                e.Images += count;
                Used(e, user);
            }
        }

        /// <summary>
        /// Record web searches (the tokens and the request are recorded by <see cref="RecordTokens"/>)
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="model">The model id</param>
        /// <param name="count">The number of searches</param>
        /// <param name="cost">What the searches cost in USD</param>
        /// <param name="user">The name of the user that the searches were made for, null if unknown (the user of the current <see cref="AiUsageScope"/> is used)</param>
        public static void RecordSearches(String service, String model, int count, double cost, String user = null)
        {
            if (String.IsNullOrEmpty(model) || (count <= 0))
                return;
            var e = GetEntry(service, model);
            lock (e)
            {
                e.Searches += count;
                e.Spend = (e.Spend ?? 0) + cost;
                Used(e, user);
            }
            AiUsageScope.CurrentChat?.AddCost(cost);
        }

        static void Used(Stats e, String user)
        {
            e.LastUsed = DateTime.UtcNow;
            e.LastUser = String.IsNullOrEmpty(user) ? AiUsageScope.CurrentUser : user;
        }

        /// <summary>
        /// Get the usage of a model of a service
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="model">The model id</param>
        /// <returns>A copy of the usage, null if the model hasn't been used</returns>
        public static Stats Get(String service, String model)
        {
            if (!Entries.TryGetValue(GetKey(service, model), out var e))
                return null;
            lock (e)
                return e.Clone();
        }

        /// <summary>
        /// Get the usage of all models
        /// </summary>
        /// <param name="service">Only the models of this service, null for all services</param>
        /// <returns>Copies of the usage</returns>
        public static List<Stats> GetAll(String service = null)
        {
            var res = new List<Stats>();
            foreach (var e in Entries.Values)
            {
                if ((service != null) && !String.Equals(e.Service, service, StringComparison.OrdinalIgnoreCase))
                    continue;
                lock (e)
                    res.Add(e.Clone());
            }
            return res;
        }

        /// <summary>
        /// Forget all usage
        /// </summary>
        public static void Clear() => Entries.Clear();
    }
}
