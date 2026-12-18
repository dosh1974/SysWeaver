using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Reads the features, limits and costs of the OpenAI models from the official documentation (the markdown versions of the pages):
    /// the model list (all.md), every model page (models/&lt;id&gt;.md) and the pricing page (pricing.md, the master price list).
    /// The pages change now and then, so this will have to be fixed every now and then.
    /// </summary>
    public static class OpenAiModelDocs
    {
        /// <summary>
        /// The base url of the documentation
        /// </summary>
        public const String DocsUrl = "https://developers.openai.com";

        /// <summary>
        /// The page that lists all models
        /// </summary>
        public const String AllModelsUrl = DocsUrl + "/api/docs/models/all.md";

        /// <summary>
        /// The pricing page
        /// </summary>
        public const String PricingUrl = DocsUrl + "/api/docs/pricing.md";

        /// <summary>
        /// The reasoning guide (states the reasoning efforts of some models)
        /// </summary>
        public const String ReasoningGuideUrl = DocsUrl + "/api/docs/guides/reasoning.md";

        static readonly Regex GuideEffortRegex = new Regex(@"\]\((?:https://developers\.openai\.com)?/api/docs/models/([a-z0-9][a-z0-9._-]*?)(?:\.md)?\)\s+supports\s+([^.]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Read the reasoning efforts that the reasoning guide states, ex: "[GPT-6.3 Astra](https://developers.openai.com/api/docs/models/gpt-6.3-astra) supports `low`, `medium`, `high`, `xhigh`, and `max`."
        /// </summary>
        /// <param name="text">The guide (markdown), null if it couldn't be downloaded</param>
        /// <returns>The models with efforts</returns>
        public static List<AiModelInfo> ParseReasoningGuide(String text)
        {
            var res = new List<AiModelInfo>();
            if (String.IsNullOrEmpty(text))
                return res;
            var seen = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in GuideEffortRegex.Matches(text))
            {
                var id = m.Groups[1].Value;
                var e = AiModelDocParser.ParseReasoningEfforts(m.Groups[2].Value);
                if ((e != null) && seen.Add(id))
                    res.Add(new AiModelInfo { Id = id, Provider = AiModelProviders.OpenAi, ReasoningEfforts = e });
            }
            return res;
        }

        /// <summary>
        /// The reasoning efforts of models whose documentation pages don't list them (the o-series, codex and gpt-5 family models).
        /// The values are the ones the API accepts for them (o1-mini, o1-preview and computer-use-preview take no reasoning effort and are not listed).
        /// </summary>
        static readonly IReadOnlyDictionary<String, String> KnownEfforts = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase)
        {
            ["o1"] = "low,medium,high",
            ["o1-pro"] = "low,medium,high",
            ["o3"] = "low,medium,high",
            ["o3-mini"] = "low,medium,high",
            ["o3-pro"] = "low,medium,high",
            ["o4-mini"] = "low,medium,high",
            ["o3-deep-research"] = "medium",
            ["o4-mini-deep-research"] = "medium",
            ["codex-mini-latest"] = "low,medium,high",
            ["gpt-5-mini"] = "minimal,low,medium,high",
            ["gpt-5-nano"] = "minimal,low,medium,high",
            ["gpt-5-codex"] = "low,medium,high",
            ["gpt-5.1-codex"] = "low,medium,high",
            ["gpt-5.1-codex-mini"] = "low,medium,high",
            ["gpt-5.1-codex-max"] = "low,medium,high,xhigh",
            ["gpt-oss-120b"] = "low,medium,high",
            ["gpt-oss-20b"] = "low,medium,high",
        };

        /// <summary>
        /// The known reasoning efforts (<see cref="KnownEfforts"/>) of the models in the documentation (lowest priority)
        /// </summary>
        /// <param name="ids">The ids of the documented models</param>
        static List<AiModelInfo> KnownReasoningEfforts(IReadOnlySet<String> ids)
            => KnownEfforts.Where(x => ids.Contains(x.Key)).Select(x => new AiModelInfo { Id = x.Key, Provider = AiModelProviders.OpenAi, ReasoningEfforts = x.Value }).ToList();

        static readonly Regex ModelLinkRegex = new Regex(@"\((/api/docs/models/([a-z0-9][a-z0-9._-]*)\.md)\)", RegexOptions.CultureInvariant);

        /// <summary>
        /// Fetch the model information from the documentation
        /// </summary>
        /// <returns>The model information</returns>
        public static async Task<List<AiModelInfo>> Fetch()
        {
            var now = DateTime.UtcNow;
            var allTask = AiModelDocParser.Download(AllModelsUrl);
            var pricingTask = AiModelDocParser.Download(PricingUrl);
            var all = await allTask.ConfigureAwait(false);
            var urls = new List<String>();
            var seen = new HashSet<String>(StringComparer.Ordinal);
            foreach (Match m in ModelLinkRegex.Matches(all))
            {
                var slug = m.Groups[2].Value;
                if ((slug == "all") || (slug == "compare"))
                    continue;
                if (seen.Add(slug))
                    urls.Add(DocsUrl + m.Groups[1].Value);
            }
            if (urls.Count <= 0)
                throw new Exception("No model pages found in " + AllModelsUrl);
            var pages = await AiModelDocParser.DownloadAll(urls).ConfigureAwait(false);
            var fromPages = new List<AiModelInfo>();
            for (int i = 0; i < pages.Length; ++i)
            {
                var p = pages[i];
                if (p == null)
                    continue;
                var x = ParseModelPage(p, urls[i]);
                if (x != null)
                    fromPages.Add(x);
            }
            var fromPricing = ParsePricing(await pricingTask.ConfigureAwait(false));
            //  Only keep prices for models that have a page or are chat / text models (the pricing page also lists fine-tuning, tools etc)
            var ids = new HashSet<String>(fromPages.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            fromPricing = fromPricing.Where(x => ids.Contains(x.Id) || x.InputCost.HasValue || x.OutputCost.HasValue).ToList();
            //  The reasoning guide states the efforts of some models that their pages don't
            String guide = null;
            try
            {
                guide = await AiModelDocParser.Download(ReasoningGuideUrl).ConfigureAwait(false);
            }
            catch
            {
                //  The guide only adds efforts, the model pages are the main source
            }
            var fromGuide = ParseReasoningGuide(guide);
            //  The pricing page is the master price list, the known efforts only fill in what no page states
            var res = AiModelCatalog.Merge(fromPricing, fromPages, fromGuide, KnownReasoningEfforts(ids));
            foreach (var x in res)
                x.Provider = AiModelProviders.OpenAi;
            return res;
        }

        static readonly Regex TitleRegex = new Regex(@"^#\s+(.+)$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex IdRegex = new Regex(@"^Model ID:\s*`([^`]+)`", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex StatusRegex = new Regex(@"^Status:\s*(.+)$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        /// <summary>
        /// The ways a model page states its reasoning efforts (the group is the list), ex:
        /// "`reasoning.effort` supports `none`, `low`, `medium` (default), `high`, `xhigh`, and `max`.",
        /// "GPT-5.2-Codex supports `low`, `medium`, `high`, and `xhigh` reasoning effort settings.",
        /// "defaults to (and only supports) `reasoning.effort: high`.",
        /// "Configurable reasoning effort: Easily adjust the reasoning effort (low, medium, high)".
        /// </summary>
        static readonly Regex[] EffortRegexes =
        [
            new Regex(@"effort`?\s+supports:?\s*([^\n]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase),
            new Regex(@"supports\s+((?:`[a-z]+`[\s,]*(?:and\s+|or\s+)?)+)reasoning effort", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase),
            new Regex(@"only supports\)?\s*`reasoning\.effort:\s*([a-z]+)`", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase),
            new Regex(@"reasoning effort\s*\(([a-z,\s]+)\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase),
        ];
        static readonly Regex RejectNoneRegex = new Regex(@"rejects[^\n.]*effort[^\n.]*`none`", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex BulletRegex = new Regex(@"^\s*[-*]\s+(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex SectionRegex = new Regex(@"^##\s+(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex SubSectionRegex = new Regex(@"^###\s+(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>
        /// Get the text of a "## name" section (up to the next "## " heading)
        /// </summary>
        /// <param name="text">The page</param>
        /// <param name="name">The section name (case insensitive)</param>
        /// <returns>The text of the section, null if not found</returns>
        static String GetSection(String text, String name)
        {
            var ms = SectionRegex.Matches(text);
            for (int i = 0; i < ms.Count; ++i)
            {
                if (!String.Equals(ms[i].Groups[1].Value, name, StringComparison.OrdinalIgnoreCase))
                    continue;
                var start = ms[i].Index + ms[i].Length;
                var end = (i + 1) < ms.Count ? ms[i + 1].Index : text.Length;
                return text.Substring(start, end - start);
            }
            return null;
        }

        static List<String> GetBullets(String section)
        {
            var res = new List<String>();
            if (section == null)
                return res;
            foreach (Match m in BulletRegex.Matches(section))
                res.Add(AiModelDocParser.Strip(m.Groups[1].Value));
            return res;
        }

        /// <summary>
        /// Feature names (as used in the "Supported features" and "Supported tools" lists) and their tags
        /// </summary>
        static readonly IReadOnlyDictionary<String, String> FeatureMap = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase)
        {
            { "function_calling", AiModelFeatures.Tools },
            { "structured_outputs", AiModelFeatures.Structured },
            { "prompt_caching", AiModelFeatures.Caching },
            { "web_search", AiModelFeatures.WebSearch },
            { "image_input", AiModelFeatures.Image },
            { "fine_tuning", AiModelFeatures.FineTuning },
            { "code_interpreter", AiModelFeatures.CodeExecution },
            { "computer_use", AiModelFeatures.ComputerUse },
        };

        /// <summary>
        /// Parse a model page
        /// </summary>
        /// <param name="text">The markdown of the page</param>
        /// <param name="url">The url of the page (the id is taken from it if the page doesn't have one)</param>
        /// <returns>The model information, null if the page isn't a model page</returns>
        public static AiModelInfo ParseModelPage(String text, String url)
        {
            text = text.Replace("\r", "");
            var idm = IdRegex.Match(text);
            String id;
            if (idm.Success)
                id = idm.Groups[1].Value.Trim();
            else
            {
                var m = ModelLinkRegex.Match("(" + url.Substring(DocsUrl.Length) + ")");
                if (!m.Success)
                    return null;
                id = m.Groups[2].Value;
            }
            var x = new AiModelInfo
            {
                Id = id,
                Provider = AiModelProviders.OpenAi,
            };
            var tm = TitleRegex.Match(text);
            if (tm.Success)
                x.Name = AiModelDocParser.Strip(tm.Groups[1].Value);
            var tags = new List<String>();
            var st = StatusRegex.Match(text);
            if (st.Success)
                AiModelFeatures.Assert(tags, AiModelFeatures.Deprecated, st.Groups[1].Value.Contains("deprecated", StringComparison.OrdinalIgnoreCase) || st.Groups[1].Value.Contains("retired", StringComparison.OrdinalIgnoreCase));
            else
                tags.Add("-" + AiModelFeatures.Deprecated);

            //  Reasoning efforts (see EffortRegexes)
            foreach (var r in EffortRegexes)
            {
                foreach (Match m in r.Matches(text))
                {
                    var e = AiModelDocParser.ParseReasoningEfforts(m.Groups[1].Value);
                    if (e != null)
                    {
                        x.ReasoningEfforts = e;
                        break;
                    }
                }
                if (x.ReasoningEfforts != null)
                    break;
            }
            if ((x.ReasoningEfforts != null) && RejectNoneRegex.IsMatch(text))
                x.ReasoningEfforts = AiModelDocParser.JoinReasoningEfforts(AiModelFeatures.Split(x.ReasoningEfforts).Where(e => e != "none"));

            //  Model details
            var details = GetSection(text, "Model details");
            bool? imageIn = null;
            if (details != null)
            {
                bool reasoning = false;
                foreach (var b in GetBullets(details))
                {
                    if (b.StartsWith("Input modalities:", StringComparison.OrdinalIgnoreCase))
                    {
                        var t = AiModelDocParser.ParseInputModalities(b.Substring(17), true);
                        tags.AddRange(t);
                        imageIn = t.Contains(AiModelFeatures.Image);
                        continue;
                    }
                    if (b.StartsWith("Output modalities:", StringComparison.OrdinalIgnoreCase))
                    {
                        tags.AddRange(AiModelDocParser.ParseOutputModalities(b.Substring(18), true));
                        continue;
                    }
                    if (b.StartsWith("Unsupported modalities:", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var t in AiModelDocParser.ParseInputModalities(b.Substring(23), false))
                            tags.Add("-" + t);
                        continue;
                    }
                    if (b.StartsWith("Maximum input tokens", StringComparison.OrdinalIgnoreCase))
                    {
                        x.InputTokenLimit = AiModelDocParser.ParseTokens(b.Substring(b.IndexOf(':') + 1));
                        continue;
                    }
                    if (b.EndsWith("context window", StringComparison.OrdinalIgnoreCase))
                    {
                        x.InputTokenLimit ??= AiModelDocParser.ParseTokens(b);
                        continue;
                    }
                    if (b.EndsWith("max output tokens", StringComparison.OrdinalIgnoreCase))
                    {
                        x.OutputTokenLimit = AiModelDocParser.ParseTokens(b);
                        continue;
                    }
                    if (b.StartsWith("Reasoning token support", StringComparison.OrdinalIgnoreCase))
                        reasoning = true;
                }
                AiModelFeatures.Assert(tags, AiModelFeatures.Reasoning, reasoning);
            }

            //  Features, tools and endpoints have priority over the model details (they are combined below)
            var negTags = new List<String>();
            var posTags = new List<String>();
            foreach (var b in GetBullets(GetSection(text, "Unsupported features")))
                if (FeatureMap.TryGetValue(b.Trim(), out var tag))
                    negTags.Add("-" + tag);
            foreach (var b in GetBullets(GetSection(text, "Supported features")))
                if (FeatureMap.TryGetValue(b.Trim(), out var tag))
                    posTags.Add(tag);
            foreach (var b in GetBullets(GetSection(text, "Supported tools")))
                if (FeatureMap.TryGetValue(b.Trim(), out var tag))
                    posTags.Add(tag);

            //  Endpoints
            bool chat = false;
            var ep = GetSection(text, "Endpoints");
            if (ep != null)
            {
                foreach (var t in AiModelDocParser.ParseMarkdownTables(ep))
                {
                    var ec = t.Column("Endpoint");
                    var sc = t.Column("Support");
                    if ((ec < 0) || (sc < 0))
                        continue;
                    foreach (var r in t.Rows)
                    {
                        var name = AiModelDocParser.Table.Cell(r, ec) ?? "";
                        var sup = AiModelDocParser.Table.Cell(r, sc) ?? "";
                        var ok = sup.StartsWith("Supported", StringComparison.OrdinalIgnoreCase);
                        if (name.Equals("Batch", StringComparison.OrdinalIgnoreCase))
                            AiModelFeatures.Assert(posTags, AiModelFeatures.Batch, ok);
                        else if (name.Equals("Realtime", StringComparison.OrdinalIgnoreCase))
                            AiModelFeatures.Assert(posTags, AiModelFeatures.Realtime, ok);
                        else if (name.Equals("Embeddings", StringComparison.OrdinalIgnoreCase) && ok)
                            posTags.Add(AiModelFeatures.Embedding);
                        else if (ok && (name.Equals("Chat Completions", StringComparison.OrdinalIgnoreCase) || name.Equals("Responses", StringComparison.OrdinalIgnoreCase)))
                            chat = true;
                    }
                }
            }
            //  PDF files are accepted by the vision capable models (as file inputs in Chat Completions and Responses)
            if (imageIn.HasValue)
                AiModelFeatures.Assert(posTags, AiModelFeatures.Pdf, imageIn.Value && chat);
            x.Features = AiModelFeatures.Combine(AiModelFeatures.Join(posTags.Concat(negTags)), AiModelFeatures.Join(tags));

            //  Pricing (per modality)
            var pricing = GetSection(text, "Pricing");
            if (pricing != null)
            {
                var heads = SubSectionRegex.Matches(pricing);
                foreach (var t in AiModelDocParser.ParseMarkdownTables(pricing))
                {
                    String head = "";
                    foreach (Match h in heads)
                        if (h.Index < t.Position)
                            head = h.Groups[1].Value;
                    var mc = t.Column("Metric");
                    var pc = t.Column("Price");
                    var uc = t.Column("Unit");
                    if ((mc < 0) || (pc < 0))
                        continue;
                    foreach (var r in t.Rows)
                    {
                        var unit = AiModelDocParser.Table.Cell(r, uc) ?? "1M tokens";
                        if (!unit.Contains("1M tokens", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var metric = AiModelDocParser.Table.Cell(r, mc) ?? "";
                        var price = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, pc));
                        if (!price.HasValue)
                            continue;
                        SetPrice(x, head, metric, price.Value);
                    }
                }
            }
            return x;
        }

        static void SetPrice(AiModelInfo x, String head, String metric, double price)
        {
            var isInput = metric.Equals("Input", StringComparison.OrdinalIgnoreCase);
            var isOutput = metric.Equals("Output", StringComparison.OrdinalIgnoreCase);
            var isCached = metric.StartsWith("Cached input", StringComparison.OrdinalIgnoreCase);
            var isWrite = metric.StartsWith("Cache write", StringComparison.OrdinalIgnoreCase);
            if (head.StartsWith("Text", StringComparison.OrdinalIgnoreCase))
            {
                if (isInput)
                    x.InputCost ??= price;
                else if (isOutput)
                    x.OutputCost ??= price;
                else if (isCached)
                    x.CachedInputCost ??= price;
                else if (isWrite)
                    x.CacheWriteCost ??= price;
                return;
            }
            if (head.StartsWith("Audio", StringComparison.OrdinalIgnoreCase))
            {
                if (isInput)
                    x.AudioInputCost ??= price;
                else if (isOutput)
                    x.AudioOutputCost ??= price;
                return;
            }
            if (head.StartsWith("Image", StringComparison.OrdinalIgnoreCase))
            {
                if (isInput)
                    x.ImageInputCost ??= price;
                else if (isOutput)
                    x.ImageOutputCost ??= price;
            }
        }

        static readonly Regex ShortContextRegex = new Regex(@"up to ([0-9][0-9,]*) input tokens", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex RowContextRegex = new Regex(@"\(\s*<\s*([0-9.,]+\s*[KkMm]?)\s*context length\s*\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Parse the pricing page: the standard text token prices (the first section, before "Fast pricing data") and the
        /// per modality ("Grouped") tables (the first, standard, table of each group is used)
        /// </summary>
        /// <param name="text">The markdown of the pricing page</param>
        /// <returns>The model information (only costs)</returns>
        public static List<AiModelInfo> ParsePricing(String text)
        {
            var d = new Dictionary<String, AiModelInfo>(StringComparer.OrdinalIgnoreCase);
            if (String.IsNullOrEmpty(text))
                return new List<AiModelInfo>();
            text = text.Replace("\r", "");
            AiModelInfo Get(String model)
            {
                if (!d.TryGetValue(model, out var x))
                {
                    x = new AiModelInfo
                    {
                        Id = model,
                        Provider = AiModelProviders.OpenAi,
                    };
                    d[model] = x;
                }
                return x;
            }
            long? defLong = null;
            var sm = ShortContextRegex.Match(text);
            if (sm.Success)
                defLong = AiModelDocParser.ParseTokens(sm.Groups[1].Value);
            var standardEnd = text.IndexOf("### Fast pricing data", StringComparison.OrdinalIgnoreCase);
            if (standardEnd < 0)
                standardEnd = text.IndexOf("### Batch pricing data", StringComparison.OrdinalIgnoreCase);
            var seenGroup = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in AiModelDocParser.ParseMarkdownTables(text))
            {
                var mc = t.Column("Model");
                if (mc != 0)
                    continue;
                var modc = t.Column("Modality");
                if (modc < 0)
                {
                    //  Text token tables, only the standard section
                    if ((standardEnd < 0) || (t.Position > standardEnd))
                        continue;
                    var ic = Col(t, "Short context input", "Input");
                    var oc = Col(t, "Short context output", "Output");
                    var cc = Col(t, "Short context cached input", "Cached input");
                    var wc = Col(t, "Short context 30m write", "30m write");
                    var wlc = Col(t, "Short context 12h write", "12h write");
                    var lic = t.Column("Long context input");
                    var loc = t.Column("Long context output");
                    var lcc = t.Column("Long context cached input");
                    if ((ic < 0) && (oc < 0))
                        continue;
                    foreach (var r in t.Rows)
                    {
                        var name = AiModelDocParser.Table.Cell(r, 0);
                        if (String.IsNullOrEmpty(name))
                            continue;
                        long? limit = defLong;
                        var rm = RowContextRegex.Match(name);
                        if (rm.Success)
                            limit = AiModelDocParser.ParseTokens(rm.Groups[1].Value);
                        var id = CleanModel(name);
                        if (id == null)
                            continue;
                        var x = Get(id);
                        x.InputCost ??= Price(r, ic);
                        x.OutputCost ??= Price(r, oc);
                        x.CachedInputCost ??= Price(r, cc);
                        x.CacheWriteCost ??= Price(r, wc);
                        x.CacheWriteLongCost ??= Price(r, wlc);
                        var li = Price(r, lic);
                        var lo = Price(r, loc);
                        if (li.HasValue || lo.HasValue)
                        {
                            x.LongContextAbove ??= limit;
                            x.LongInputCost ??= li;
                            x.LongOutputCost ??= lo;
                            x.LongCachedInputCost ??= Price(r, lcc);
                        }
                    }
                    continue;
                }
                //  Modality tables (image, audio, realtime): the first table of a (model, modality) is the standard one
                var gi = t.Column("Input");
                var go = t.Column("Output");
                var gc = t.Column("Cached input");
                foreach (var r in t.Rows)
                {
                    var id = CleanModel(AiModelDocParser.Table.Cell(r, 0));
                    var mod = AiModelDocParser.Table.Cell(r, modc) ?? "";
                    if ((id == null) || !seenGroup.Add(id + "|" + mod + "|" + t.Header.Length))
                        continue;
                    var i = Price(r, gi);
                    var o = Price(r, go);
                    var c = Price(r, gc);
                    var x = Get(id);
                    if (mod.Equals("Text", StringComparison.OrdinalIgnoreCase))
                    {
                        x.InputCost ??= i;
                        x.OutputCost ??= o;
                        x.CachedInputCost ??= c;
                    }
                    else if (mod.Equals("Audio", StringComparison.OrdinalIgnoreCase))
                    {
                        x.AudioInputCost ??= i;
                        x.AudioOutputCost ??= o;
                    }
                    else if (mod.Equals("Image", StringComparison.OrdinalIgnoreCase))
                    {
                        x.ImageInputCost ??= i;
                        x.ImageOutputCost ??= o;
                    }
                }
            }
            return d.Values.ToList();
        }

        static int Col(AiModelDocParser.Table t, String a, String b)
        {
            var c = t.Column(a);
            if (c >= 0)
                return c;
            for (int i = 0; i < t.Header.Length; ++i)
                if (String.Equals(t.Header[i], b, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        static double? Price(String[] row, int col)
        {
            var c = AiModelDocParser.Table.Cell(row, col);
            //  Only token prices (not "/ minute", "/ 1M characters")
            if ((c == null) || c.Contains('/'))
                return null;
            return AiModelDocParser.ParsePrice(c);
        }

        static readonly Regex ModelIdRegex = new Regex(@"^[a-z0-9][a-z0-9._:-]*$", RegexOptions.CultureInvariant);

        static String CleanModel(String name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return null;
            var i = name.IndexOf('(');
            if (i > 0)
                name = name.Substring(0, i);
            name = name.Trim();
            //  Only real model ids (ex: not "Whisper")
            return ModelIdRegex.IsMatch(name) ? name : null;
        }
    }
}
