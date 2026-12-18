using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Reads the features, limits and costs of the Anthropic (Claude) models from the official documentation (the markdown versions of the pages):
    /// the models overview (models/overview.md), every model page (models/&lt;model&gt;/overview.md) and the pricing page (pricing.md, also lists retired models).
    /// The pages change now and then, so this will have to be fixed every now and then.
    /// </summary>
    public static class AnthropicModelDocs
    {
        /// <summary>
        /// The base url of the documentation
        /// </summary>
        public const String DocsUrl = "https://platform.claude.com/docs/en";

        /// <summary>
        /// The models overview page
        /// </summary>
        public const String OverviewUrl = DocsUrl + "/about-claude/models/overview.md";

        /// <summary>
        /// The pricing page
        /// </summary>
        public const String PricingUrl = DocsUrl + "/about-claude/pricing.md";

        static readonly Regex ModelPageRegex = new Regex(@"(https://platform\.claude\.com/docs/en/models/[a-z0-9-]+/overview)\b", RegexOptions.CultureInvariant);

        /// <summary>
        /// Fetch the model information from the documentation
        /// </summary>
        /// <returns>The model information</returns>
        public static async Task<List<AiModelInfo>> Fetch()
        {
            var overviewTask = AiModelDocParser.Download(OverviewUrl);
            var pricingTask = AiModelDocParser.Download(PricingUrl);
            var overview = await overviewTask.ConfigureAwait(false);
            var urls = ModelPageRegex.Matches(overview).Select(x => x.Groups[1].Value + ".md").Distinct().ToList();
            if (urls.Count <= 0)
                throw new Exception("No model pages found in " + OverviewUrl);
            var pages = await AiModelDocParser.DownloadAll(urls).ConfigureAwait(false);
            var fromPages = new List<AiModelInfo>();
            foreach (var p in pages)
            {
                var x = ParseModelPage(p);
                if (x != null)
                    fromPages.Add(x);
            }
            var names = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in fromPages)
                if (x.Name != null)
                    names[x.Name] = x.Id;
            var fromPricing = ParsePricing(await pricingTask.ConfigureAwait(false), names);
            //  The model pages are newer and more detailed than the price list
            var res = AiModelCatalog.Merge(fromPages, fromPricing);
            //  Models before the 4.6 generation have dated ids ("claude-haiku-4-5-20251001"), add their alias ("claude-haiku-4-5") too
            var have = new HashSet<String>(res.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var x in res.ToList())
            {
                var m = DatedRegex.Match(x.Id);
                if (!m.Success)
                    continue;
                var alias = x.Id.Substring(0, m.Index);
                if (!have.Add(alias))
                    continue;
                var a = x.Clone();
                a.Id = alias;
                res.Add(a);
            }
            foreach (var x in res)
                x.Provider = AiModelProviders.Anthropic;
            return res;
        }

        static readonly Regex DatedRegex = new Regex(@"-[0-9]{8}$", RegexOptions.CultureInvariant);
        static readonly Regex TitleRegex = new Regex(@"^title:\s*(.+?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex IdRegex = new Regex(@"^Model ID:\s*`([^`]+)`", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex TierRegex = new Regex(@"(\$[0-9.,]+)[^;$]*?\bup to ([0-9,]+) tokens;\s*(\$[0-9.,]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        /// <summary>
        /// Get the model id from a model name, ex: "Claude Opus 4.1" gives "claude-opus-4-1" (the alias convention of the Claude API)
        /// </summary>
        /// <param name="name">The model name</param>
        /// <returns>The model id</returns>
        public static String IdFromName(String name)
        {
            var i = name.IndexOf('(');
            if (i > 0)
                name = name.Substring(0, i);
            name = name.Trim().ToLowerInvariant();
            return Regex.Replace(name, @"[\s.]+", "-");
        }

        /// <summary>
        /// Set a price, with optional tiers ("$0.10 / MTok for prompts up to 100,000 tokens; $0.50 / MTok for prompts over 100,000 tokens")
        /// </summary>
        static void Price(String value, AiModelInfo x, Action<double> set, Action<double> setLong)
        {
            var m = TierRegex.Match(value ?? "");
            if (m.Success)
            {
                var a = AiModelDocParser.ParsePrice(m.Groups[1].Value);
                var b = AiModelDocParser.ParsePrice(m.Groups[3].Value);
                if (a.HasValue)
                    set(a.Value);
                if (b.HasValue && (setLong != null))
                {
                    setLong(b.Value);
                    x.LongContextAbove = AiModelDocParser.ParseTokens(m.Groups[2].Value);
                }
                return;
            }
            var p = AiModelDocParser.ParsePrice(value);
            if (p.HasValue)
                set(p.Value);
        }

        /// <summary>
        /// Parse a model page
        /// </summary>
        /// <param name="text">The markdown of the page</param>
        /// <returns>The model information, null if the page isn't a model page</returns>
        public static AiModelInfo ParseModelPage(String text)
        {
            if (text == null)
                return null;
            text = text.Replace("\r", "");
            var idm = IdRegex.Match(text);
            if (!idm.Success)
                return null;
            var x = new AiModelInfo
            {
                Id = idm.Groups[1].Value.Trim(),
                Provider = AiModelProviders.Anthropic,
            };
            var tm = TitleRegex.Match(text);
            if (tm.Success)
                x.Name = tm.Groups[1].Value.Trim().Trim('"');
            var tags = new List<String>
            {
                //  All Claude models support tool use and prompt caching
                AiModelFeatures.Tools,
                AiModelFeatures.Caching,
            };
            foreach (var t in AiModelDocParser.ParseMarkdownTables(text))
            {
                if ((t.Header.Length < 2) || !t.Header[0].Equals("Feature", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var r in t.Rows)
                {
                    if (r.Length < 2)
                        continue;
                    var key = r[0];
                    var value = r[1];
                    switch (key.ToLowerInvariant())
                    {
                        case "input":
                            Price(value, x, v => x.InputCost = v, v => x.LongInputCost = v);
                            break;
                        case "output":
                            Price(value, x, v => x.OutputCost = v, v => x.LongOutputCost = v);
                            break;
                        case "5m cache write":
                            Price(value, x, v => x.CacheWriteCost = v, null);
                            break;
                        case "1h cache write":
                            Price(value, x, v => x.CacheWriteLongCost = v, null);
                            break;
                        case "cache read":
                            Price(value, x, v => x.CachedInputCost = v, v => x.LongCachedInputCost = v);
                            break;
                        case "batch api":
                            AiModelFeatures.Assert(tags, AiModelFeatures.Batch, value.Contains("discount", StringComparison.OrdinalIgnoreCase));
                            break;
                        case "context window":
                            x.InputTokenLimit = AiModelDocParser.ParseTokens(value);
                            break;
                        case "max output":
                            x.OutputTokenLimit = AiModelDocParser.ParseTokens(value);
                            break;
                        case "default effort":
                            if (value.Length > 0)
                                x.ReasoningEfforts = AnthropicModels.GetReasoningEfforts(x.Id);
                            break;
                        case "thinking":
                            AiModelFeatures.Assert(tags, AiModelFeatures.Reasoning, Regex.IsMatch(value, @"\b(adaptive|extended|yes|always)\b", RegexOptions.IgnoreCase));
                            break;
                        case "input → output":
                        case "input -> output":
                            {
                                var parts = value.Split(['→', '>'], 2);
                                var inp = AiModelDocParser.ParseInputModalities(parts[0], true);
                                tags.AddRange(inp);
                                //  All Claude models with vision accept PDF documents
                                AiModelFeatures.Assert(tags, AiModelFeatures.Pdf, inp.Contains(AiModelFeatures.Image) ? true : null);
                                if (parts.Length > 1)
                                    tags.AddRange(AiModelDocParser.ParseOutputModalities(parts[1], true));
                            }
                            break;
                        case "status":
                            AiModelFeatures.Assert(tags, AiModelFeatures.Deprecated, Regex.IsMatch(value, @"\b(deprecated|retired)\b", RegexOptions.IgnoreCase));
                            break;
                    }
                }
            }
            x.Features = AiModelFeatures.Join(tags);
            return x;
        }

        /// <summary>
        /// Parse the "Model pricing" table of the pricing page
        /// </summary>
        /// <param name="text">The markdown of the pricing page</param>
        /// <param name="names">Model names to ids (from the model pages), other names are converted with <see cref="IdFromName"/></param>
        /// <returns>The model information (costs and the deprecated tag)</returns>
        public static List<AiModelInfo> ParsePricing(String text, IReadOnlyDictionary<String, String> names)
        {
            var d = new Dictionary<String, AiModelInfo>(StringComparer.OrdinalIgnoreCase);
            if (String.IsNullOrEmpty(text))
                return new List<AiModelInfo>();
            text = text.Replace("\r", "");
            foreach (var t in AiModelDocParser.ParseMarkdownTables(text))
            {
                var ic = t.Column("Base input");
                var oc = t.Column("Output");
                if ((t.Column("Model") != 0) || (ic < 0) || (oc < 0))
                    continue;
                var w5 = t.Column("5m cache");
                var w1 = t.Column("1h cache");
                var hc = t.Column("Cache hits");
                foreach (var r in t.Rows)
                {
                    var cell = r[0];
                    var i = cell.IndexOf('(');
                    var name = (i > 0 ? cell.Substring(0, i) : cell).Trim();
                    if (name.Length <= 0)
                        continue;
                    if (!names.TryGetValue(name, out var id))
                        id = IdFromName(name);
                    if (!d.TryGetValue(id, out var x))
                    {
                        x = new AiModelInfo
                        {
                            Id = id,
                            Name = name,
                            Provider = AiModelProviders.Anthropic,
                        };
                        d[id] = x;
                    }
                    var over = Regex.Match(cell, @"over ([0-9,]+) tokens", RegexOptions.IgnoreCase);
                    if (over.Success)
                    {
                        x.LongContextAbove = AiModelDocParser.ParseTokens(over.Groups[1].Value);
                        x.LongInputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, ic));
                        x.LongOutputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, oc));
                        x.LongCachedInputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, hc));
                        continue;
                    }
                    x.InputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, ic));
                    x.OutputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, oc));
                    x.CacheWriteCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, w5));
                    x.CacheWriteLongCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, w1));
                    x.CachedInputCost = AiModelDocParser.ParsePrice(AiModelDocParser.Table.Cell(r, hc));
                    //  All Claude models take text, images and PDF documents (not audio or video) and support tools, prompt caching and batches
                    var tags = new List<String>
                    {
                        AiModelFeatures.Text,
                        AiModelFeatures.Image,
                        AiModelFeatures.Pdf,
                        "-" + AiModelFeatures.Audio,
                        "-" + AiModelFeatures.Video,
                        AiModelFeatures.TextOut,
                        AiModelFeatures.Tools,
                        AiModelFeatures.Caching,
                        AiModelFeatures.Batch,
                    };
                    if (Regex.IsMatch(cell, @"\b(retired|deprecated)\b", RegexOptions.IgnoreCase))
                        tags.Add(AiModelFeatures.Deprecated);
                    x.Features = AiModelFeatures.Join(tags);
                }
                //  Only the first table (the model prices)
                break;
            }
            return d.Values.ToList();
        }
    }
}
