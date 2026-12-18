using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Reads the features, limits and costs of the Google (Gemini, Gemma) models from the official Gemini API documentation (the markdown versions of the pages, "*.md",
    /// served by Google AI Studio, ai.google.dev/gemini-api/docs redirects there): the model list (models.md), every model page (models/&lt;id&gt;.md) and the pricing page (pricing.md).
    /// Prices that are only valid for a period ("through December 31, 2026", "starting January 1, 2027") are picked by the current date.
    /// The pages change now and then, so this will have to be fixed every now and then.
    /// </summary>
    public static class GoogleModelDocs
    {
        /// <summary>
        /// The base url of the documentation
        /// </summary>
        public const String DocsUrl = "https://aistudio.google.com";

        /// <summary>
        /// The model list
        /// </summary>
        public const String ModelsUrl = DocsUrl + "/docs/models.md";

        /// <summary>
        /// The pricing page
        /// </summary>
        public const String PricingUrl = DocsUrl + "/docs/pricing.md";

        static readonly Regex ModelLinkRegex = new Regex(@"\(/docs/models/([a-z0-9][a-z0-9.-]*)\)", RegexOptions.CultureInvariant);

        /// <summary>
        /// Fetch the model information from the documentation
        /// </summary>
        /// <returns>The model information</returns>
        public static async Task<List<AiModelInfo>> Fetch()
        {
            var now = DateTime.UtcNow;
            var modelsTask = AiModelDocParser.Download(ModelsUrl);
            var pricingTask = AiModelDocParser.Download(PricingUrl);
            var models = await modelsTask.ConfigureAwait(false);
            var urls = ModelLinkRegex.Matches(models).Select(x => DocsUrl + "/docs/models/" + x.Groups[1].Value + ".md").Distinct().ToList();
            if (urls.Count <= 0)
                throw new Exception("No model pages found in " + ModelsUrl);
            var pages = await AiModelDocParser.DownloadAll(urls).ConfigureAwait(false);
            var fromPages = new List<AiModelInfo>();
            foreach (var p in pages)
                fromPages.AddRange(ParseModelPage(p, now));
            var fromPricing = ParsePricing(await pricingTask.ConfigureAwait(false), now);
            //  The pricing page is the master price list, the model pages have the features
            var res = AiModelCatalog.Merge(fromPricing, fromPages);
            foreach (var x in res)
                x.Provider = AiModelProviders.Google;
            return res;
        }

        static readonly Regex ModelIdRegex = new Regex(@"\b[a-z][a-z0-9]*(?:[.-][a-z0-9]+)+\b", RegexOptions.CultureInvariant);
        static readonly Regex TitleRegex = new Regex(@"^#\s+(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex PricingSectionRegex = new Regex(@"^##\s+Pricing\b", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex StandardRegex = new Regex(@"^Standard\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>
        /// Capability names (as used on the model pages) and their tags
        /// </summary>
        static readonly IReadOnlyDictionary<String, String> CapabilityMap = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase)
        {
            { "Audio generation", AiModelFeatures.AudioOut },
            { "Code execution", AiModelFeatures.CodeExecution },
            { "Computer use", AiModelFeatures.ComputerUse },
            { "Context caching", AiModelFeatures.Caching },
            { "Caching", AiModelFeatures.Caching },
            { "Function calling", AiModelFeatures.Tools },
            { "Grounding with Google Search", AiModelFeatures.WebSearch },
            { "Search grounding", AiModelFeatures.WebSearch },
            { "Image generation", AiModelFeatures.ImageOut },
            { "Live API", AiModelFeatures.Realtime },
            { "Structured outputs", AiModelFeatures.Structured },
            { "Thinking", AiModelFeatures.Reasoning },
            { "Batch API", AiModelFeatures.Batch },
        };

        static bool? IsSupported(String value)
        {
            var v = value.Trim().ToLowerInvariant();
            if (v.StartsWith("not") || v.StartsWith("no") || v.StartsWith("unsupported"))
                return false;
            if (v.StartsWith("supported") || v.StartsWith("yes") || v.StartsWith("experimental") || v.StartsWith("preview"))
                return true;
            return null;
        }

        /// <summary>
        /// Parse a model page (a page may describe several model variants, the prices on the page are used for the first one)
        /// </summary>
        /// <param name="text">The markdown of the page</param>
        /// <param name="now">The current time (to pick the prices that are valid now)</param>
        /// <returns>The model information</returns>
        public static List<AiModelInfo> ParseModelPage(String text, DateTime now)
        {
            var res = new List<AiModelInfo>();
            if (text == null)
                return res;
            text = text.Replace("\r", "");
            var tm = TitleRegex.Match(text);
            var title = tm.Success ? AiModelDocParser.Strip(tm.Groups[1].Value) : null;
            foreach (var t in AiModelDocParser.ParseHtmlTables(text))
            {
                if ((t.Header.Length < 2) || !t.Header[0].Equals("Property", StringComparison.OrdinalIgnoreCase))
                    continue;
                var x = new AiModelInfo
                {
                    Provider = AiModelProviders.Google,
                };
                List<String> ids = null;
                var tags = new List<String>();
                foreach (var r in t.Rows)
                {
                    if (r.Length < 2)
                        continue;
                    var key = r[0];
                    var value = r[1];
                    if (key.StartsWith("Model code", StringComparison.OrdinalIgnoreCase))
                    {
                        //  Ex: "gemini-2.5-flash-lite", "Gemini API\ngemini-omni-1.2-flash", "lyria-3-clip-preview, lyria-3-pro-preview"
                        ids = ModelIdRegex.Matches(value).Select(m => m.Value).Distinct().ToList();
                        continue;
                    }
                    var lines = value.Split('\n');
                    if (key.StartsWith("Supported data types", StringComparison.OrdinalIgnoreCase))
                    {
                        String inp = null, outp = null;
                        for (int i = 0; i + 1 < lines.Length; ++i)
                        {
                            if (lines[i].StartsWith("Input", StringComparison.OrdinalIgnoreCase))
                                inp = lines[i + 1];
                            else if (lines[i].StartsWith("Output", StringComparison.OrdinalIgnoreCase))
                                outp = lines[i + 1];
                        }
                        if (inp != null)
                            tags.AddRange(AiModelDocParser.ParseInputModalities(inp, true));
                        if (outp != null)
                            tags.AddRange(AiModelDocParser.ParseOutputModalities(outp, true));
                        continue;
                    }
                    if (key.StartsWith("Token limits", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i + 1 < lines.Length; ++i)
                        {
                            var l = lines[i];
                            if (l.StartsWith("Input token limit", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Context window", StringComparison.OrdinalIgnoreCase))
                                x.InputTokenLimit = AiModelDocParser.ParseTokens(lines[i + 1]);
                            else if (l.StartsWith("Output token limit", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Max output", StringComparison.OrdinalIgnoreCase))
                            {
                                //  Embedding models state the output dimensions here (as a single "token")
                                var o = AiModelDocParser.ParseTokens(lines[i + 1]);
                                if (o > 16)
                                    x.OutputTokenLimit = o;
                            }
                        }
                        continue;
                    }
                    if (key.StartsWith("Capabilities", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Consumption", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i + 1 < lines.Length; ++i)
                        {
                            if (!CapabilityMap.TryGetValue(lines[i].Trim(), out var tag))
                                continue;
                            var v = lines[i + 1];
                            AiModelFeatures.Assert(tags, tag, IsSupported(v));
                            //  "Supported (low, medium, high)"
                            if ((tag == AiModelFeatures.Reasoning) && (IsSupported(v) == true))
                            {
                                var p = v.IndexOf('(');
                                if (p > 0)
                                    x.ReasoningEfforts = AiModelDocParser.ParseReasoningEfforts(v.Substring(p));
                            }
                            ++i;
                        }
                        continue;
                    }
                }
                if ((ids?.Count ?? 0) <= 0)
                    continue;
                if (ids[0].Contains("embedding", StringComparison.OrdinalIgnoreCase))
                    tags.Add(AiModelFeatures.Embedding);
                x.Features = AiModelFeatures.Join(tags);
                if ((res.Count == 0) && (ids.Count == 1))
                    x.Name = title;
                foreach (var id in ids)
                {
                    var c = x.Clone();
                    c.Id = id;
                    res.Add(c);
                }
            }
            //  The prices on the page (the first "Standard" table after "## Pricing")
            if (res.Count > 0)
            {
                var pm = PricingSectionRegex.Match(text);
                if (pm.Success)
                {
                    var section = text.Substring(pm.Index);
                    var sm = StandardRegex.Match(section);
                    var start = sm.Success ? sm.Index : 0;
                    var pt = AiModelDocParser.ParseHtmlTables(section.Substring(start)).FirstOrDefault();
                    if (pt != null)
                        SetPrices(res[0], pt, now);
                }
            }
            return res;
        }

        static readonly Regex PromptSizeRegex = new Regex(@"prompts?\s*(<=|≤|>|over|up to)\s*([0-9.,]+\s*[kKmM]?)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Set the prices from a pricing table (Feature, Free Tier, Paid Tier)
        /// </summary>
        /// <param name="x">The model to set the prices of</param>
        /// <param name="t">The table</param>
        /// <param name="now">The current time (to pick the prices that are valid now)</param>
        static void SetPrices(AiModelInfo x, AiModelDocParser.Table t, DateTime now)
        {
            var pc = t.Column("Paid");
            if (pc < 0)
                pc = t.Header.Length - 1;
            foreach (var r in t.Rows)
            {
                var key = AiModelDocParser.Table.Cell(r, 0) ?? "";
                var cell = AiModelDocParser.Table.Cell(r, pc);
                if (cell == null)
                    continue;
                var isInput = key.StartsWith("Input price", StringComparison.OrdinalIgnoreCase);
                var isOutput = key.StartsWith("Output price", StringComparison.OrdinalIgnoreCase);
                var isCache = key.StartsWith("Context caching price", StringComparison.OrdinalIgnoreCase);
                if (!(isInput || isOutput || isCache))
                    continue;
                //  The key may name the modality, ex: "Input price (text, image, video)", "Output price (images)"
                var keyMod = key.IndexOf('(') > 0 ? key.Substring(key.IndexOf('(')) : "";
                foreach (var line in AiModelDocParser.ValidLines(cell, now))
                {
                    //  Storage prices and conversions ("Equivalent to $0.00225 per 10s audio") aren't token prices
                    if (line.Contains("storage", StringComparison.OrdinalIgnoreCase) || line.Contains("per hour", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Equivalent", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var price = AiModelDocParser.ParsePrice(line);
                    if (!price.HasValue)
                        continue;
                    //  Only per token prices (not "$0.039 per image", "$0.005 per minute")
                    if (Regex.IsMatch(line, @"\bper\s+([0-9]+\s*s\b|image|minute|second|request|1,000|video|song)", RegexOptions.IgnoreCase))
                        continue;
                    var mod = line.IndexOf('(') > 0 ? line.Substring(line.IndexOf('(')) : keyMod;
                    bool isLong = false;
                    var ps = PromptSizeRegex.Match(line);
                    if (ps.Success)
                    {
                        var op = ps.Groups[1].Value.ToLowerInvariant();
                        isLong = (op == ">") || (op == "over");
                        if (isLong)
                            x.LongContextAbove ??= AiModelDocParser.ParseTokens(ps.Groups[2].Value);
                    }
                    var audio = Regex.IsMatch(mod, @"\baudio\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(mod, @"\btext\b", RegexOptions.IgnoreCase);
                    var image = Regex.IsMatch(mod, @"\bimages?\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(mod, @"\btext\b", RegexOptions.IgnoreCase);
                    var p = price.Value;
                    if (isInput)
                    {
                        if (audio)
                            x.AudioInputCost ??= p;
                        else if (image)
                            x.ImageInputCost ??= p;
                        else if (isLong)
                            x.LongInputCost ??= p;
                        else
                            x.InputCost ??= p;
                    }
                    else if (isOutput)
                    {
                        if (audio)
                            x.AudioOutputCost ??= p;
                        else if (image)
                            x.ImageOutputCost ??= p;
                        else if (isLong)
                            x.LongOutputCost ??= p;
                        else
                            x.OutputCost ??= p;
                    }
                    else
                    {
                        if (audio || image)
                            continue;
                        if (isLong)
                            x.LongCachedInputCost ??= p;
                        else
                            x.CachedInputCost ??= p;
                    }
                }
            }
        }

        static readonly Regex PricingHeadRegex = new Regex(@"^##\s+(.+?)\s*\{#[^}]*\}\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex PricingIdRegex = new Regex(@"^\*\[`([a-z0-9][a-z0-9.-]*)`\]", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>
        /// Parse the pricing page: every "## Model name {#id}" section with "*[`model-id`](...)*" lines, the first "Standard" table is used
        /// </summary>
        /// <param name="text">The markdown of the pricing page</param>
        /// <param name="now">The current time (to pick the prices that are valid now)</param>
        /// <returns>The model information (only names and costs)</returns>
        public static List<AiModelInfo> ParsePricing(String text, DateTime now)
        {
            var res = new List<AiModelInfo>();
            if (String.IsNullOrEmpty(text))
                return res;
            text = text.Replace("\r", "");
            var heads = PricingHeadRegex.Matches(text);
            for (int i = 0; i < heads.Count; ++i)
            {
                var start = heads[i].Index + heads[i].Length;
                var end = (i + 1) < heads.Count ? heads[i + 1].Index : text.Length;
                var section = text.Substring(start, end - start);
                var ids = PricingIdRegex.Matches(section).Select(x => x.Groups[1].Value).Distinct().ToList();
                if (ids.Count <= 0)
                    continue;
                var sm = StandardRegex.Match(section);
                var t = AiModelDocParser.ParseHtmlTables(sm.Success ? section.Substring(sm.Index) : section).FirstOrDefault();
                if (t == null)
                    continue;
                var name = AiModelDocParser.Strip(heads[i].Groups[1].Value).Replace("🍌", "").Trim();
                foreach (var id in ids)
                {
                    var x = new AiModelInfo
                    {
                        Id = id,
                        Provider = AiModelProviders.Google,
                        Name = ids.Count == 1 ? name : null,
                    };
                    SetPrices(x, t, now);
                    res.Add(x);
                }
            }
            return res;
        }
    }
}
