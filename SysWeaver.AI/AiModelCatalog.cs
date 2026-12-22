using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SysWeaver.Compression;

namespace SysWeaver.AI
{
    /// <summary>
    /// A catalog of what AI models can do (features such as image, audio and video understanding) and what they cost, keyed by model id.
    /// <para>
    /// The catalog starts with the compiled list that is embedded in this assembly (srcData/AiModels.json).
    /// The AI services push what they learn (from their API and from the official documentation pages) with <see cref="Push"/>,
    /// this only changes the in memory catalog. When actual data changes a warning is reported, stating that the embedded list is out of date:
    /// download the updated list with <see cref="GetCompiledJson"/> (the "GetModelCatalogJson" api of <see cref="AiModelsService"/>) and replace srcData/AiModels.json with it.
    /// </para>
    /// </summary>
    /// <remarks>Thread safe</remarks>
    public static class AiModelCatalog
    {
        /// <summary>
        /// The file name of the compiled list (in srcData and as a download)
        /// </summary>
        public const String FileName = "AiModels.json";

        /// <summary>
        /// The relative path of the compiled list in the source tree
        /// </summary>
        public const String SourcePath = "SysWeaver.AI/srcData/" + FileName;

        static readonly Object Lock = new Object();

        /// <summary>
        /// The catalog (replaced, never modified, when changed), loaded in the static constructor (after all static fields are initialized)
        /// </summary>
        static volatile Dictionary<String, AiModelInfo> Models;

        static AiModelCatalog()
        {
            Models = LoadEmbedded();
        }

        static readonly List<String> ChangeLog = new List<String>();

        static int InternalChangeCount;

        /// <summary>
        /// The number of models in the embedded (compiled) list
        /// </summary>
        public static int EmbeddedCount { get; private set; }

        /// <summary>
        /// The number of changes made to the in memory catalog (0 if it's identical to the embedded list)
        /// </summary>
        public static int ChangeCount => InternalChangeCount;

        /// <summary>
        /// True if the in memory catalog differs from the embedded list (the embedded list is out of date)
        /// </summary>
        public static bool IsModified => InternalChangeCount > 0;

        /// <summary>
        /// All changes made to the in memory catalog (one line per changed value)
        /// </summary>
        /// <returns>The changes, oldest first</returns>
        public static String[] GetChanges()
        {
            lock (Lock)
                return ChangeLog.ToArray();
        }

        #region Lookup

        /// <summary>
        /// Get the information about a model.
        /// If the exact id isn't found, prefixes ("models/") and version suffixes (dates, "-001", "-latest", "-preview") are removed until a match is found,
        /// so "claude-haiku-4-5-20251001" finds "claude-haiku-4-5" and "gpt-4o-2024-08-06" finds "gpt-4o".
        /// Values that a matching entry doesn't have are taken from the entries found by removing more suffixes.
        /// </summary>
        /// <param name="modelId">The model id</param>
        /// <returns>A copy of the information, null if the model isn't known</returns>
        public static AiModelInfo Get(String modelId)
        {
            //  An entry for a snapshot (ex: from the API) may only have some values, the rest are taken from the base model
            var m = Models;
            AiModelInfo res = null;
            foreach (var c in GetLookupIds(modelId))
                if (m.TryGetValue(c, out var v))
                    res = res == null ? v.Clone() : Combine(res, v);
            return res;
        }

        /// <summary>
        /// Get the information about all models (or the models of one provider)
        /// </summary>
        /// <param name="provider">The provider, see <see cref="AiModelProviders"/>, null for all providers</param>
        /// <returns>Copies of the information, sorted by provider and id</returns>
        public static AiModelInfo[] GetAll(String provider = null)
        {
            var l = new List<AiModelInfo>();
            foreach (var x in Models.Values)
                if ((provider == null) || String.Equals(x.Provider, provider, StringComparison.OrdinalIgnoreCase))
                    l.Add(x.Clone());
            Sort(l);
            return l.ToArray();
        }

        /// <summary>
        /// The current catalog, another instance after every change (to detect that something made from the catalog is out of date)
        /// </summary>
        internal static Object Snapshot => Models;

        static readonly Regex DateInId = new Regex(@"-(\d{4})-?(\d{2})-?(\d{2})(?!\d)", RegexOptions.CultureInvariant);

        /// <summary>
        /// Get the day a model was released: from the catalog, the date in the id of a snapshot (ex: "gpt-4o-2024-08-06"), the model that it's a snapshot of,
        /// or when the provider's API says that it was created. The day it was first seen if none of these is known.
        /// </summary>
        /// <param name="modelId">The model id</param>
        /// <param name="created">When the model was created according to the provider's API, null if unknown</param>
        /// <returns>The day, null if nothing is known</returns>
        public static DateOnly? GetReleased(String modelId, DateTime? created = null)
        {
            if (String.IsNullOrWhiteSpace(modelId))
                return null;
            modelId = modelId.Trim();
            if (Models.TryGetValue(modelId, out var exact) && (exact.Released != null))
                return exact.Released;
            var m = DateInId.Match(modelId);
            if (m.Success && DateOnly.TryParseExact(String.Concat(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d;
            var info = Get(modelId);
            return info?.Released ?? (created.HasValue ? DateOnly.FromDateTime(created.Value) : info?.FirstSeen);
        }

        static readonly Regex[] VersionSuffixes =
        [
            new Regex(@"-\d{8}$", RegexOptions.CultureInvariant),
            new Regex(@"-\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant),
            new Regex(@"-\d{2}-\d{4}$", RegexOptions.CultureInvariant),
            new Regex(@"-\d{2}-\d{2}$", RegexOptions.CultureInvariant),
            new Regex(@"-\d{3,4}$", RegexOptions.CultureInvariant),
            new Regex(@"-latest$", RegexOptions.CultureInvariant),
            new Regex(@"-preview$", RegexOptions.CultureInvariant),
            new Regex(@"-exp$", RegexOptions.CultureInvariant),
        ];

        /// <summary>
        /// Get the ids to try when looking up a model, the id itself first, then without prefixes and version suffixes
        /// </summary>
        /// <param name="modelId">The model id</param>
        /// <returns>The candidate ids</returns>
        public static IEnumerable<String> GetLookupIds(String modelId)
        {
            if (String.IsNullOrWhiteSpace(modelId))
                yield break;
            var id = modelId.Trim();
            yield return id;
            var i = id.LastIndexOf('/');
            if (i >= 0)
            {
                id = id.Substring(i + 1);
                yield return id;
            }
            for (; ; )
            {
                var found = false;
                foreach (var r in VersionSuffixes)
                {
                    var m = r.Match(id);
                    if (!m.Success)
                        continue;
                    id = id.Substring(0, m.Index);
                    if (id.Length <= 0)
                        yield break;
                    yield return id;
                    found = true;
                    break;
                }
                if (!found)
                    yield break;
            }
        }

        #endregion//Lookup

        #region Push

        /// <summary>
        /// Push information about models to the in memory catalog.
        /// Only values that are known (non-null) are used, feature tags are added (or removed if prefixed with '-').
        /// Models that aren't in the catalog are added, first seen today if their release day isn't known.
        /// If any actual data is changed, a warning is reported that the embedded list is out of date.
        /// </summary>
        /// <param name="infos">The information to push (the Id must be set)</param>
        /// <param name="source">The name of the source (used in the messages), ex: "OpenAI"</param>
        /// <param name="msg">Optional message host used to report changes</param>
        /// <returns>The number of changed values</returns>
        public static int Push(IEnumerable<AiModelInfo> infos, String source, IMessageHost msg = null)
        {
            if (infos == null)
                return 0;
            List<String> changes = new();
            lock (Lock)
            {
                var models = new Dictionary<String, AiModelInfo>(Models, StringComparer.OrdinalIgnoreCase);
                foreach (var x in infos)
                {
                    var id = x?.Id?.Trim();
                    if (String.IsNullOrEmpty(id))
                        continue;
                    if (!models.TryGetValue(id, out var cur))
                    {
                        cur = new AiModelInfo
                        {
                            Id = id,
                        };
                        var n = Update(cur, x, null);
                        if (n == null)
                            continue;
                        if (cur.Released == null)
                            cur.FirstSeen ??= Today;
                        models[id] = cur;
                        changes.Add(String.Concat(id, ": added (", n, ')'));
                        continue;
                    }
                    var upd = cur.Clone();
                    var c = Update(upd, x, id);
                    if (c == null)
                        continue;
                    models[id] = upd;
                    changes.Add(c);
                }
                if (changes.Count <= 0)
                    return 0;
                Models = models;
                InternalChangeCount += changes.Count;
                ChangeLog.AddRange(changes);
            }
            if (msg != null)
            {
                const int maxShown = 20;
                var sb = new StringBuilder();
                sb.Append(source).Append(": The AI model catalog changed, the embedded list (").Append(SourcePath).Append(") is out of date. ");
                sb.Append("Download the updated list with the AiModelsService GetModelCatalogJson api and replace the file with it. ");
                sb.Append(changes.Count).Append(" change").Append(changes.Count == 1 ? "" : "s").Append(':');
                var c = Math.Min(maxShown, changes.Count);
                for (int i = 0; i < c; ++i)
                    sb.AppendLine().Append("  ").Append(changes[i]);
                if (changes.Count > maxShown)
                    sb.AppendLine().Append("  ... and ").Append(changes.Count - maxShown).Append(" more");
                msg.AddMessage(sb.ToString(), MessageLevels.Warning);
            }
            return changes.Count;
        }

        /// <summary>
        /// Update a model with new information
        /// </summary>
        /// <param name="to">The model to update</param>
        /// <param name="from">The new information</param>
        /// <param name="id">The id to use in the change text, null to return a short summary (for added models)</param>
        /// <returns>A text describing the change, null if nothing changed</returns>
        static String Update(AiModelInfo to, AiModelInfo from, String id)
        {
            StringBuilder sb = null;
            void Append(String text)
            {
                if (sb == null)
                {
                    sb = new StringBuilder();
                    if (id != null)
                        sb.Append(id).Append(": ");
                }
                else
                    sb.Append(", ");
                sb.Append(text);
            }
            void Add(String name, Object a, Object b)
                => Append(id == null ? String.Concat(name, "=", Format(b)) : String.Concat(name, " ", Format(a), " -> ", Format(b)));
            foreach (var f in ValueFields)
            {
                var v = f.GetValue(from);
                if (v == null)
                    continue;
                var c = f.GetValue(to);
                if (ValueEquals(c, v))
                    continue;
                f.SetValue(to, v);
                Add(f.Name, c, v);
            }
            var nf = AiModelFeatures.Apply(to.Features, from.Features);
            if (!String.Equals(nf, to.Features, StringComparison.Ordinal))
            {
                if (id == null)
                    Add(nameof(AiModelInfo.Features), null, nf);
                else
                    //  Only the changed tags, ex: "Features +audio,-pdf"
                    Append(String.Concat(nameof(AiModelInfo.Features), " ", AiModelFeatures.Diff(to.Features, nf)));
                to.Features = nf;
            }
            return sb?.ToString();
        }

        static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

        const String DateFormat = "yyyy-MM-dd";

        static String Format(Object v)
        {
            if (v == null)
                return "null";
            if (v is DateOnly day)
                return day.ToString(DateFormat, CultureInfo.InvariantCulture);
            if (v is double d)
                return d.ToString("R", CultureInfo.InvariantCulture);
            if (v is IFormattable f)
                return f.ToString(null, CultureInfo.InvariantCulture);
            if (v is String s)
                return s.ToQuoted();
            return v.ToString();
        }

        static bool ValueEquals(Object a, Object b)
        {
            if (a == null)
                return b == null;
            if (b == null)
                return false;
            if ((a is double da) && (b is double db))
                return Math.Abs(da - db) <= (Math.Max(Math.Abs(da), Math.Abs(db)) * 1e-9);
            return a.Equals(b);
        }

        /// <summary>
        /// The fields of AiModelInfo that are merged as values (all but Id and Features)
        /// </summary>
        static readonly FieldInfo[] ValueFields = typeof(AiModelInfo)
            .GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => (x.Name != nameof(AiModelInfo.Id)) && (x.Name != nameof(AiModelInfo.Features)))
            .ToArray();

        #endregion//Push

        #region Merge

        /// <summary>
        /// Combine the information about the same model from two sources
        /// </summary>
        /// <param name="high">The information with the highest priority (may be null)</param>
        /// <param name="low">Information that is only used when the high priority information doesn't have a value (may be null)</param>
        /// <returns>The combined information (a new instance), null if both are null</returns>
        public static AiModelInfo Combine(AiModelInfo high, AiModelInfo low)
        {
            if (high == null)
                return low?.Clone();
            var r = high.Clone();
            if (low == null)
                return r;
            foreach (var f in ValueFields)
                if (f.GetValue(r) == null)
                    f.SetValue(r, f.GetValue(low));
            r.Features = AiModelFeatures.Combine(high.Features, low.Features);
            return r;
        }

        /// <summary>
        /// Merge model information from several sources, the first source have the highest priority
        /// </summary>
        /// <param name="sources">The sources in priority order, null sources are ignored</param>
        /// <returns>One combined record per model id</returns>
        public static List<AiModelInfo> Merge(params IEnumerable<AiModelInfo>[] sources)
        {
            var d = new Dictionary<String, AiModelInfo>(StringComparer.OrdinalIgnoreCase);
            var order = new List<String>();
            foreach (var s in sources)
            {
                if (s == null)
                    continue;
                foreach (var x in s)
                {
                    var id = x?.Id?.Trim();
                    if (String.IsNullOrEmpty(id))
                        continue;
                    if (d.TryGetValue(id, out var cur))
                    {
                        d[id] = Combine(cur, x);
                        continue;
                    }
                    var c = x.Clone();
                    c.Id = id;
                    d[id] = c;
                    order.Add(id);
                }
            }
            return order.Select(x => d[x]).ToList();
        }

        /// <summary>
        /// Update the catalog with what is known about the models of a provider: the API (highest priority), the documentation and
        /// optionally models.dev (lowest priority, only for the models known by the API or the documentation).
        /// </summary>
        /// <param name="provider">The provider, see <see cref="AiModelProviders"/></param>
        /// <param name="api">What the provider API tells about the models, may be null</param>
        /// <param name="docs">What the documentation pages tell about the models, may be null</param>
        /// <param name="useModelsDev">True to fill in what's missing from models.dev</param>
        /// <param name="source">The name of the source (used in the messages)</param>
        /// <param name="msg">Optional message host used to report changes and errors</param>
        /// <param name="created">When the models were created according to the API, by model id: the release day of a model that has no other one, may be null</param>
        /// <returns>The number of changed values</returns>
        public static async Task<int> Update(String provider, IEnumerable<AiModelInfo> api, IEnumerable<AiModelInfo> docs, bool useModelsDev, String source, IMessageHost msg = null, IReadOnlyDictionary<String, DateTime> created = null)
        {
            var ids = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            if (api != null)
                foreach (var x in api)
                    ids.Add(x.Id);
            if (docs != null)
                foreach (var x in docs)
                    ids.Add(x.Id);
            if (ids.Count <= 0)
                return 0;
            List<AiModelInfo> third = null;
            if (useModelsDev)
            {
                try
                {
                    third = await AiModelsDevSource.Fetch(provider, ids).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    msg?.AddMessage(String.Concat(source, ": Failed to read models.dev: ", ex.Message), MessageLevels.Debug);
                }
            }
            //  Without the documentation the catalog goes before models.dev, which then only fills in what the catalog doesn't have
            var catalog = Models;
            var known = docs != null ? null : ids.Select(x => catalog.GetValueOrDefault(x)).Where(x => x != null).ToList();
            var merged = Merge(api, docs, known, third);
            //  Models that only the list of the API has (ex: not documented any more) get their release day
            if (created != null)
                foreach (var x in created)
                    if (!ids.Contains(x.Key) && catalog.TryGetValue(x.Key, out var m) && (m.Released == null))
                        merged.Add(new AiModelInfo { Id = m.Id });
            foreach (var x in merged)
            {
                x.Provider ??= provider;
                if (x.Released != null)
                    continue;
                var current = catalog.GetValueOrDefault(x.Id);
                //  (a known release day is kept, ex: when models.dev couldn't be read now)
                if (current?.Released != null)
                    continue;
                if ((created != null) && created.TryGetValue(x.Id, out var c))
                    x.Released = DateOnly.FromDateTime(c);
                else if (current == null)
                    x.FirstSeen = await GetFirstSeen(provider, x.Id).ConfigureAwait(false);
            }
            return Push(merged, source, msg);
        }

        /// <summary>
        /// Get the day a model that isn't in the embedded list was first seen on this computer (today if it's new), kept between runs
        /// </summary>
        static async Task<DateOnly> GetFirstSeen(String provider, String id)
        {
            var today = Today;
            try
            {
                var store = KeyValueStore.AllShared;
                var key = String.Concat("AiModelFirstSeen_", provider, "_", id);
                var text = await store.TryGetAsync<String>(key).ConfigureAwait(false);
                if (DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    return d;
                await store.SetAsync(key, today.ToString(DateFormat, CultureInfo.InvariantCulture)).ConfigureAwait(false);
            }
            catch
            {
                //  (not saved: it's first seen today)
            }
            return today;
        }

        #endregion//Merge

        #region Serialization

        static void Sort(List<AiModelInfo> l)
            => l.Sort((a, b) =>
            {
                var c = String.CompareOrdinal(a.Provider ?? "", b.Provider ?? "");
                if (c != 0)
                    return c;
                return String.CompareOrdinal(a.Id, b.Id);
            });

        /// <summary>
        /// Get the compiled list as json, made from the current in memory catalog.
        /// Use this to replace srcData/AiModels.json when the embedded list is out of date.
        /// </summary>
        /// <returns>The json (utf8)</returns>
        public static Byte[] GetCompiledJson() => ToJson(Models.Values);

        /// <summary>
        /// Write model information as json (an object keyed by model id, sorted by provider and id, indented, null values are omitted).
        /// Costs are written to a "Costs" object without the "Cost" suffix (ex: "InputCost" is written as "Costs": { "Input": 1.25 }).
        /// </summary>
        /// <param name="infos">The model information</param>
        /// <returns>The json (utf8)</returns>
        public static Byte[] ToJson(IEnumerable<AiModelInfo> infos)
        {
            var l = infos.Where(x => !String.IsNullOrEmpty(x?.Id)).ToList();
            Sort(l);
            var buf = new ArrayBufferWriter<Byte>(64 << 10);
            using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions
            {
                Indented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }))
            {
                w.WriteStartObject();
                foreach (var x in l)
                {
                    w.WritePropertyName(x.Id);
                    w.WriteStartObject();
                    bool costs = false;
                    foreach (var f in AllFieldsInOrder)
                    {
                        var isCost = IsCostField(f);
                        var v = f.GetValue(x);
                        if (f.Name == nameof(AiModelInfo.Id))
                            continue;
                        if (v == null)
                            continue;
                        //  (of no use when the release day is known)
                        if ((f.Name == nameof(AiModelInfo.FirstSeen)) && (x.Released != null))
                            continue;
                        if (isCost && !costs)
                        {
                            w.WritePropertyName("Costs");
                            w.WriteStartObject();
                            costs = true;
                        }
                        var name = isCost ? GetCostName(f) : f.Name;
                        switch (v)
                        {
                            case String s:
                                w.WriteString(name, s);
                                break;
                            case double d:
                                w.WriteNumber(name, d);
                                break;
                            case long n:
                                w.WriteNumber(name, n);
                                break;
                            case DateOnly day:
                                w.WriteString(name, day.ToString(DateFormat, CultureInfo.InvariantCulture));
                                break;
                            default:
                                w.WriteString(name, v.ToString());
                                break;
                        }
                    }
                    if (costs)
                        w.WriteEndObject();
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            var res = buf.WrittenSpan.ToArray();
            //  Always use \n line endings (the source file is stored with \n)
            return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(res).Replace("\r\n", "\n") + "\n");
        }

        /// <summary>
        /// Read model information from json (as written by <see cref="ToJson"/>, unknown properties are ignored)
        /// </summary>
        /// <param name="json">The json (utf8)</param>
        /// <returns>The model information</returns>
        public static List<AiModelInfo> FromJson(ReadOnlySpan<Byte> json)
        {
            var res = new List<AiModelInfo>();
            var r = new Utf8JsonReader(json, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            using var doc = JsonDocument.ParseValue(ref r);
            foreach (var m in doc.RootElement.EnumerateObject())
            {
                var x = new AiModelInfo
                {
                    Id = m.Name,
                };
                foreach (var p in m.Value.EnumerateObject())
                {
                    if (p.NameEquals("Costs") && (p.Value.ValueKind == JsonValueKind.Object))
                    {
                        foreach (var c in p.Value.EnumerateObject())
                            if (CostFields.TryGetValue(c.Name, out var cf))
                                SetValue(x, cf, c.Value);
                        continue;
                    }
                    if (Fields.TryGetValue(p.Name, out var f))
                        SetValue(x, f, p.Value);
                }
                x.Features = AiModelFeatures.Normalize(x.Features);
                res.Add(x);
            }
            return res;
        }

        static void SetValue(AiModelInfo x, FieldInfo f, JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.Null)
                return;
            var t = f.FieldType;
            if (t == typeof(String))
                f.SetValue(x, v.GetString());
            else if (t == typeof(double?))
                f.SetValue(x, v.GetDouble());
            else if (t == typeof(long?))
                f.SetValue(x, v.GetInt64());
            else if ((t == typeof(DateOnly?)) && DateOnly.TryParseExact(v.GetString(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                f.SetValue(x, d);
        }

        static bool IsCostField(FieldInfo f) => f.Name.EndsWith("Cost", StringComparison.Ordinal) || (f.Name == nameof(AiModelInfo.LongContextAbove));

        static String GetCostName(FieldInfo f) => f.Name.EndsWith("Cost", StringComparison.Ordinal) ? f.Name.Substring(0, f.Name.Length - 4) : f.Name;

        /// <summary>
        /// The fields in declaration order (the cost fields last)
        /// </summary>
        static readonly FieldInfo[] AllFieldsInOrder = typeof(AiModelInfo)
            .GetFields(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(x => x.MetadataToken)
            .OrderBy(x => IsCostField(x) ? 1 : 0)
            .ToArray();

        static readonly Dictionary<String, FieldInfo> Fields = AllFieldsInOrder.Where(x => !IsCostField(x)).ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);

        static readonly Dictionary<String, FieldInfo> CostFields = AllFieldsInOrder.Where(IsCostField).ToDictionary(GetCostName, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The name of the embedded resource with the compiled list
        /// </summary>
        const String ResourceName = "SysWeaver.AI.data." + FileName + ".br";

        static Dictionary<String, AiModelInfo> LoadEmbedded()
        {
            var d = new Dictionary<String, AiModelInfo>(StringComparer.OrdinalIgnoreCase);
            using var s = typeof(AiModelCatalog).Assembly.GetManifestResourceStream(ResourceName);
            if (s == null)
                return d;
            var data = CompManager.GetFromHttp("br").GetDecompressed(s);
            foreach (var x in FromJson(data.Span))
                d[x.Id] = x;
            EmbeddedCount = d.Count;
            return d;
        }

        #endregion//Serialization

    }
}
