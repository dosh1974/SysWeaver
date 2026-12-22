using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Model information from models.dev (https://models.dev/api.json), an open, community maintained database of AI models (features, limits and costs).
    /// It's used as the lowest priority source: it only fills in what the provider API's and the official documentation pages don't tell.
    /// The download is shared by all AI services (kept for a few hours).
    /// </summary>
    public static class AiModelsDevSource
    {
        /// <summary>
        /// The url of the models.dev database
        /// </summary>
        public const String Url = "https://models.dev/api.json";

        static readonly TimeSpan KeepTime = TimeSpan.FromHours(6);

        static readonly AsyncLock Lock = new AsyncLock();
        static JsonDocument Doc;
        static DateTime DocTime;

        static async Task<JsonDocument> GetDoc()
        {
            using (await Lock.Lock().ConfigureAwait(false))
            {
                var now = DateTime.UtcNow;
                if ((Doc != null) && ((now - DocTime) < KeepTime))
                    return Doc;
                var text = await AiModelDocParser.Download(Url).ConfigureAwait(false);
                var d = JsonDocument.Parse(text);
                Doc?.Dispose();
                Doc = d;
                DocTime = now;
                return d;
            }
        }

        /// <summary>
        /// Get the models of a provider from models.dev
        /// </summary>
        /// <param name="provider">The provider, see <see cref="AiModelProviders"/> (the same names are used by models.dev)</param>
        /// <param name="onlyIds">If not null, only models with these ids are returned</param>
        /// <returns>The model information</returns>
        public static async Task<List<AiModelInfo>> Fetch(String provider, ISet<String> onlyIds = null)
        {
            var res = new List<AiModelInfo>();
            var doc = await GetDoc().ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty(provider, out var p))
                return res;
            if (!p.TryGetProperty("models", out var models) || (models.ValueKind != JsonValueKind.Object))
                return res;
            foreach (var m in models.EnumerateObject())
            {
                var id = m.Name;
                if ((onlyIds != null) && !onlyIds.Contains(id))
                    continue;
                var v = m.Value;
                var tags = new List<String>();
                if (v.TryGetProperty("modalities", out var mod))
                {
                    if (mod.TryGetProperty("input", out var inp))
                    {
                        var s = String.Join(',', Strings(inp));
                        AiModelFeatures.Assert(tags, AiModelFeatures.Text, s.Contains("text"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.Image, s.Contains("image"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.Audio, s.Contains("audio"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.Video, s.Contains("video"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.Pdf, s.Contains("pdf"));
                    }
                    if (mod.TryGetProperty("output", out var outp))
                    {
                        var s = String.Join(',', Strings(outp));
                        AiModelFeatures.Assert(tags, AiModelFeatures.TextOut, s.Contains("text"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.ImageOut, s.Contains("image"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.AudioOut, s.Contains("audio"));
                        AiModelFeatures.Assert(tags, AiModelFeatures.VideoOut, s.Contains("video"));
                    }
                }
                AiModelFeatures.Assert(tags, AiModelFeatures.Reasoning, Bool(v, "reasoning"));
                AiModelFeatures.Assert(tags, AiModelFeatures.Tools, Bool(v, "tool_call"));
                AiModelFeatures.Assert(tags, AiModelFeatures.Structured, Bool(v, "structured_output"));
                if (v.TryGetProperty("status", out var st) && (st.ValueKind == JsonValueKind.String) && (st.GetString() == "deprecated"))
                    tags.Add(AiModelFeatures.Deprecated);
                var x = new AiModelInfo
                {
                    Id = id,
                    Provider = provider,
                    Name = Str(v, "name"),
                    Features = AiModelFeatures.Join(tags),
                };
                if (DateOnly.TryParseExact(Str(v, "release_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var released))
                    x.Released = released;
                if (v.TryGetProperty("reasoning_options", out var ro) && (ro.ValueKind == JsonValueKind.Array))
                    foreach (var o in ro.EnumerateArray())
                        if ((Str(o, "type") == "effort") && o.TryGetProperty("values", out var ev))
                            x.ReasoningEfforts = AiModelDocParser.JoinReasoningEfforts(Strings(ev));
                if (v.TryGetProperty("limit", out var lim))
                {
                    x.InputTokenLimit = Long(lim, "input") ?? Long(lim, "context");
                    x.OutputTokenLimit = Long(lim, "output");
                }
                if (v.TryGetProperty("cost", out var cost))
                {
                    x.InputCost = Num(cost, "input");
                    x.OutputCost = Num(cost, "output");
                    x.CachedInputCost = Num(cost, "cache_read");
                    x.CacheWriteCost = Num(cost, "cache_write");
                    x.AudioInputCost = Num(cost, "input_audio");
                    x.AudioOutputCost = Num(cost, "output_audio");
                    if (cost.TryGetProperty("context_over_200k", out var lc) && (lc.ValueKind == JsonValueKind.Object))
                    {
                        x.LongContextAbove = 200000;
                        x.LongInputCost = Num(lc, "input");
                        x.LongOutputCost = Num(lc, "output");
                        x.LongCachedInputCost = Num(lc, "cache_read");
                    }
                }
                res.Add(x);
            }
            return res;
        }

        static IEnumerable<String> Strings(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Array)
                yield break;
            foreach (var x in e.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String)
                    yield return x.GetString();
        }

        static String Str(JsonElement e, String name)
            => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.String) ? v.GetString() : null;

        static bool? Bool(JsonElement e, String name)
        {
            if (!e.TryGetProperty(name, out var v))
                return null;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }

        static double? Num(JsonElement e, String name)
            => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Number) ? v.GetDouble() : null;

        static long? Long(JsonElement e, String name)
            => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Number) && v.TryGetInt64(out var l) ? l : null;
    }
}
