

using Newtonsoft.Json;
using SkiaSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using SysWeaver.AI;
using SysWeaver.Chart;
using SysWeaver.Data;
using SysWeaver.Net;
using SysWeaver.Serialization;
using SysWeaver.Serialization.NewtonsoftJson;
using SysWeaver.WebBrowser;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Creates charts (Chart.js configurations) from tables and data, and exports them using the registered chart exporters
    /// </summary>
    [AiToolPrefix("")]
    public sealed class ChartJsService : IHaveAiTools, IDisposable, IChatStoreLinkHandler
    {
        /// <summary>
        /// Create the service, chart exporters of the other services are added (and saving as links if there is a user storage service)
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public ChartJsService(ServiceManager manager, ChartJsParams p = null)
        {
            p = p ?? new ChartJsParams();
            ApiModule = manager.TryGet<ApiHttpServerModule>(ServiceInstanceTypes.LocalOnly);
            Manager = manager;
            foreach (var x in manager.UniqueInstances)
                AddExporter(x as IHaveChartExporters);
            var us = manager.TryGet<IUserStorageService>();
            if (us != null)
            {
                var s = SerManager.Get("json");
                if (s != null)
                {
                    JsonSer = s;
                    var exp = new UserStorageChartExporter[3];
                    StorageExporters = exp;
                    for (int i = 0; i < 3; ++i)
                    {
                        var ss = new UserStorageChartExporter(us, ChartSerialize, i);
                        exp[i] = ss;
                        AddExporter(ss);
                    }
                }
            }
            manager.OnServiceAdded += Manager_OnServiceAdded;
            manager.OnServiceRemoved += Manager_OnServiceRemoved;
            //  (a browser service draws charts on the server: the chart agent's ChartRender and ChartLookAt)
            BrowserWait = manager.GetWhenReady<IBrowserService>(b => Browser = b);
        }

        readonly IDisposable BrowserWait;

        /// <summary>
        /// The browser service that draws charts on the server (<see cref="Render"/>, the chart agent of SysWeaver.MicroService.ChartJs.AI), null
        /// if there is none
        /// </summary>
        public IBrowserService Browser { get; private set; }

        /// <summary>
        /// The link of the chart page that shows the chart of a url (relative to the server's root, ex: "../aifiles/c/x/Sales.chart.json")
        /// </summary>
        /// <param name="url">The url of the chart json</param>
        /// <returns>The link, relative to a page of the server: "../chart/chart.html?q=..."</returns>
        public static String ChartPageUrl(String url)
        {
            var u = (url ?? "").Trim();
            while (u.StartsWith("../", StringComparison.Ordinal))
                u = u.Substring(3);
            return "../chart/chart.html?q=" + Uri.EscapeDataString("../" + u.TrimStart('/'));
        }

        /// <summary>
        /// The expiring file store of the charts that are drawn (the browser reads them without a session)
        /// </summary>
        IAiExpiringFileStore RenderStore;

        readonly Object RenderStoreLock = new();

        IAiExpiringFileStore GetRenderStore()
        {
            lock (RenderStoreLock)
            {
                if (RenderStore != null)
                    return RenderStore;
                var stores = Manager.TryGet<IAiFileStores>() ?? throw new InvalidOperationException("Drawing charts needs the AI file store service (an AI service registers it)");
                RenderStore = stores.CreateExpiringStore("chartrender_" + Guid.NewGuid().ToString("N"), TimeSpan.FromMinutes(2), 64 << 20);
                return RenderStore;
            }
        }

        /// <summary>
        /// The script that waits for the chart page to show its chart and draws it with the page's own export (Sw.Chart.RenderImage): {W}, {H},
        /// {T} (transparent) and {F} (Png or Svg) are replaced. No "=>": some browsers take a script with one for a function.
        /// </summary>
        const String RenderScript =
            "new Promise(function (res, rej) { var n = 0; (function wait() { var v = window.Sw && Sw.Chart && Sw.Chart.Current; " +
            "if (v && v.LastError) { rej(new Error(v.LastError)); return; } if (v && v.OrgStr) { res(v); return; } " +
            "if (++n > 400) { rej(new Error('The chart page showed no chart: ' + (document.body ? document.body.innerText.slice(0, 300) : ''))); return; } " +
            "setTimeout(wait, 50); })(); }).then(function (v) { return Sw.Chart.RenderImage(v.Fresh(), {W}, {H}, {T}, '{F}', 1, v.Fmt); })";

        /// <summary>
        /// Draw a chart (a Chart.js configuration as json) the way the chart page shows it, with the browser service: the chart page loads it and
        /// exports it with its own png / svg export (the default theme)
        /// </summary>
        /// <param name="json">The chart</param>
        /// <param name="width">The width in pixels</param>
        /// <param name="height">The height in pixels</param>
        /// <param name="svg">True for svg, false for png</param>
        /// <param name="transparent">True for no background</param>
        /// <param name="request">A request of the server (its prefix is the address of the chart page), null for the first prefix of the http server</param>
        /// <param name="timeout">The most time it may take</param>
        /// <returns>The image</returns>
        /// <exception cref="InvalidOperationException">There is no browser service, or the chart can't be drawn (the page's message)</exception>
        public async Task<Byte[]> Render(String json, int width, int height, bool svg, bool transparent, HttpServerRequest request, TimeSpan timeout)
        {
            var b = Browser ?? throw new InvalidOperationException("There is no browser service to draw charts with");
            var prefix = request?.Prefix ?? Manager.TryGet<HttpServerBase>()?.AllPrefixes?.FirstOrDefault()?.Replace("*", "127.0.0.1")
                ?? throw new InvalidOperationException("The address of the chart page isn't known");
            var store = GetRenderStore();
            var url = await store.AddFile("chart.json", HttpServerTools.JsonMime, Encoding.UTF8.GetBytes(json ?? ""), true).ConfigureAwait(false);
            try
            {
                var page = prefix + ChartPageUrl(url).Substring(3);
                var script = RenderScript
                    .Replace("{W}", width.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{H}", height.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    .Replace("{T}", transparent ? "true" : "false", StringComparison.Ordinal)
                    .Replace("{F}", svg ? "Svg" : "Png", StringComparison.Ordinal);
                var dataUri = await b.EvaluateInPage(page, width, height, script, timeout).ConfigureAwait(false);
                var comma = dataUri?.IndexOf(',') ?? -1;
                if ((comma < 0) || !dataUri.StartsWith("data:", StringComparison.Ordinal) || (dataUri.LastIndexOf(";base64", comma, StringComparison.Ordinal) < 0))
                    throw new InvalidOperationException("The chart page didn't answer an image");
                return Convert.FromBase64String(dataUri.Substring(comma + 1));
            }
            finally
            {
                store.Delete(url);
            }
        }

        readonly ISerializerType JsonSer;
        readonly UserStorageChartExporter[] StorageExporters;


        /// <inheritdoc />
        public async Task<string> HandleLink(IUserStorageService us, string url, UserStorageScopes scope, HttpServerRequest context)
        {
            var ss = StorageExporters;
            if (ss == null)
                return null;
            if (!url.FastStartsWith("chart/chart.html"))
                return null;
            var s = ss[(int)scope];
            var pp = url.Substring(17);
            var qp = HttpServerTools.GetQueryParamsLowerKey(HttpUtility.ParseQueryString(pp));
            if (!qp.TryGetValue("q", out var q))
                return null;
            if (q.FastIndexOf("://") < 0)
                q = HttpServerTools.CleanupPaths(context.Prefix + "chart/" + q);
            //  InternalRead doesn't run a handler that the session may not use (null is returned)
            var data = await context.Server.InternalRead(q, context.Session).ConfigureAwait(false);
            if (data == null)
                throw HttpResponseException.Refused("The chart data can't be read: it doesn't exist or you are not allowed to read it");
            var ds = JsonSer.Create<ChartJsConfig>(data.Item1);
            var mem = await s.Export(ds, context).ConfigureAwait(false);
            return mem.Name;
        }


        readonly ApiHttpServerModule ApiModule;

        /// <inheritdoc />
        public void Dispose()
        {
            var manager = Manager;
            manager.OnServiceRemoved -= Manager_OnServiceRemoved;
            manager.OnServiceAdded -= Manager_OnServiceAdded;
            BrowserWait?.Dispose();
            lock (RenderStoreLock)
            {
                RenderStore?.Dispose();
                RenderStore = null;
            }
        }

        readonly ServiceManager Manager;

        static readonly JsonSerializerSettings SerOptions = new JsonSerializerSettings
        {
            Formatting = Formatting.None,
            TypeNameHandling = TypeNameHandling.None,
            ContractResolver = MemberResolver.Instance,
            NullValueHandling = NullValueHandling.Ignore,
        };


        /// <summary>
        /// Used to serialize a chart
        /// </summary>
        /// <param name="c"></param>
        /// <returns></returns>
        public static ReadOnlyMemory<Byte> ChartSerialize(ChartJsConfig c)
        {
            var st = JsonConvert.SerializeObject(c, SerOptions);
            return st.ToUTF8();
        }

        /// <summary>
        /// Get an url to an advanced chart.
        /// </summary>
        /// <param name="chart">The chart in the format of a Graph.js configuration</param>
        /// <param name="request"></param>
        /// <returns>An url to a html page containing the generated chart</returns>
        [AiUse]
        [AiTool("📊✨")]
        [AiHideMcp]
        String BuildAdvancedChart(ChartJsConfig chart, HttpServerRequest request)
        {
            var c = ChartSerialize(chart);
            var uri = request.OpenAiAddMessageFile(HttpServerTools.JsonMime, c, chart.Title ?? "Chart");
            uri = "../chart/chart.html?q=../chat/" + uri;
            return uri;
        }

        /// <summary>
        /// Use this function to display an advanced chart.
        /// </summary>
        /// <param name="chart">The data required to generate the chart</param>
        /// <param name="request"></param>
        /// <returns>True if successful</returns>
        [AiUse]
        [AiTool("📊🖥️")]
        [AiHideMcp]
        bool DisplayAdvancedChart(ChartJsConfig chart, HttpServerRequest request)
        {
            var url = BuildAdvancedChart(chart, request);
            if (url == null)
                return false;
            var c = request.Properties[OpenAiToolExt.RequestAiToolContext] as IAiToolContext;
            if (c == null)
                return false;
            c.AddLink(url);
            return true;

        }

        /// <summary>
        /// Display a chart of a chart document (a .chart.json url, ex: from the chart agent, or a Chart.js json file): the chart is kept with
        /// the message
        /// </summary>
        /// <param name="url">The url of the chart document</param>
        /// <param name="request"></param>
        /// <returns>The link of the chart page that shows it</returns>
        [AiUse]
        [AiTool("📊🖥️")]
        [AiHideMcp]
        async Task<String> DisplayChartDocument(String url, HttpServerRequest request)
        {
            if (String.IsNullOrWhiteSpace(url))
                throw new ArgumentException("The url argument is missing");
            var data = await ReadChartFile(url.Trim().Trim('"'), request).ConfigureAwait(false);
            if (data.Length > (4 << 20))
                throw new ArgumentException("The chart is too large");
            var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
            var errors = ChartDocument.Problems(text, 4 << 20).Where(x => x.Severity == ValidationSeverity.Error).ToList();
            if (errors.Count > 0)
                throw new ArgumentException("It isn't a chart: " + String.Join("; ", errors.Select(x => x.Message)));
            String title = null;
            try
            {
                using var d = System.Text.Json.JsonDocument.Parse(text, new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip });
                if (d.RootElement.TryGetProperty("Title", out var t) && (t.ValueKind == System.Text.Json.JsonValueKind.String))
                    title = t.GetString();
            }
            catch
            {
            }
            var uri = request.OpenAiAddMessageFile(HttpServerTools.JsonMime, Encoding.UTF8.GetBytes(text), String.IsNullOrWhiteSpace(title) ? "Chart" : title);
            var link = "../chart/chart.html?q=../chat/" + uri;
            (request.Properties[OpenAiToolExt.RequestAiToolContext] as IAiToolContext)?.AddLink(link);
            return link;
        }

        /// <summary>
        /// Read a chart file of a tool call: a file of the chat's file store, else an url of this server (read with the request's session)
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="request">The request of the tool call</param>
        /// <returns>The file's bytes</returns>
        /// <exception cref="ArgumentException">The file can't be read</exception>
        static async Task<Byte[]> ReadChartFile(String url, HttpServerRequest request)
        {
            var store = (request?.Properties[OpenAiToolExt.RequestAiToolContext] as IAiToolContext)?.FileStore;
            if ((store != null) && store.IsStoreUrl(url))
            {
                var f = await store.TryRead(url).ConfigureAwait(false);
                return f?.Data ?? throw new ArgumentException("The chart " + url.ToQuoted() + " can't be read");
            }
            if (url.FastIndexOf("://") >= 0)
            {
                var prefix = request?.Prefix;
                if ((prefix == null) || !url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Only charts of the file store and of this server can be shown");
                url = url.Substring(prefix.Length);
            }
            while (url.StartsWith("../", StringComparison.Ordinal))
                url = url.Substring(3);
            //  InternalRead doesn't run a handler that the session may not use (null is returned)
            var data = await request.Server.InternalRead(request.Prefix + url.TrimStart('/'), request.Session).ConfigureAwait(false);
            return data?.Item1.ToArray() ?? throw new ArgumentException("The chart " + url.ToQuoted() + " can't be read, or you may not read it");
        }

        /// <summary>
        /// Get an url (html) to a customizable chart, with the specified paramateres.
        /// </summary>
        /// <param name="chart">The data required to generate the chart</param>
        /// <param name="request"></param>
        /// <returns>An url to a html page containing the generated chart</returns>
        [AiUse]
        [AiTool("📊✨")]
        String BuildChart(Chart chart, HttpServerRequest request)
        {
            var labels = chart.Labels;
            var llength = labels.Length;
            var seenLabels = new HashSet<String>(StringComparer.Ordinal);
            for (int i = 0; i < llength; ++i)
            {
                var labelName = labels[i]?.Trim();
                if (String.IsNullOrEmpty(labelName))
                    throw new Exception("Label may not be null or empty at index " + i);
                if (!seenLabels.Add(labelName.FastToLower()))
                    throw new Exception("Label " + labelName.ToQuoted() + " is used more than one, second occurence was at index " + i);
            }
            var s = chart.Series;
            var l = s.Length;


            var seenDataSet = new HashSet<String>(StringComparer.Ordinal);
            var d = new ChartJsDataSet[l];
            for (int i = 0; i < l; ++i)
            {
                var ss = s[i];
                var setName = ss.Name?.Trim();
                if (String.IsNullOrEmpty(setName))
                    throw new Exception("Serie (data set) name may not be null or empty for series at index" + i);
                if (!seenDataSet.Add(setName.FastToLower()))
                    throw new Exception("Serie (data set) with name " + setName.ToQuoted() + " is used more than one, second occurence was for series at index " + i);

                var dd = new ChartJsDataSet
                {
                    label = setName,
                };
                d[i] = dd;
                var col = ss.Color?.Trim();
                if (String.IsNullOrEmpty(col))
                    col = "#99a";
                var cols = ss.Colors;
                var fillOpacity = ss.FillOpacity;
                if ((cols != null) && (cols.Length > 0))
                {
                    Array.Resize(ref cols, llength);
                    for (int j = 0; j < llength; ++j)
                    {
                        var fc = cols[j]?.Trim();
                        cols[j] = String.IsNullOrEmpty(fc) ? col : fc;
                    }
                    if (fillOpacity >= 1)
                        dd.backgroundColor = cols;
                    else
                        dd.backgroundColor = cols.Select(col => HtmlColors.MakeTransparent(col, fillOpacity)).ToArray();
                    dd.borderColor = cols;
                } else
                {
                    if (fillOpacity >= 1)
                        dd.backgroundColor = [col];
                    else
                        dd.backgroundColor = [HtmlColors.MakeTransparent(col, fillOpacity)];
                    dd.borderColor = [col];
                }
                dd.borderWidth = ss.BorderWidth;
                //var p = new ChartJsDataPoint[llength];
                var p = new double[llength];
                dd.data = p;
                var sd = ss.Values ?? Array.Empty<double>();
                var sdl = sd.Length;
                for (int j = 0; j < llength; ++j)
                {
                    p[j] = j < sdl ? sd[j] : 0;
                    /*
                    p[j] = new ChartJsDataPoint
                    {
                        x = labels[j],
                        y = j < sdl ? sd[j] : 0,
                    };*/
                }
            }
            var cc = new ChartJsConfig
            {
                type = Chart.TypeNames[(int)chart.Type],
                options = new ChartJsOptions
                {
                    maintainAspectRatio = false,
                    tension = chart.SmoothLines ? 1 : 0,
                },
                data = new ChartJsData
                {
                    labels = labels,
                    datasets = d,
                },
                RefreshRate = 24 * 60 * 60 * 1000,
            };
            if (chart.Stack)
            {
                cc.options.scales = cc.options.scales ?? new ChartJsScalesOptions();
                cc.options.scales.y = cc.options.scales.y ?? new ChartJsScaleOptions();
                cc.options.scales.y.stacked = true;
            }
            if (chart.Horizontal)
                cc.options.indexAxis = "y";

            var sort = chart.SortBySeries;
            if (!String.IsNullOrEmpty(sort))
            {
                bool desc = sort[0] == '-';
                if (desc)
                    sort = sort.Substring(1);
                ChartJsDataSet sortBy = null;
                var i = l;
                while (i > 0)
                {
                    --i;
                    sortBy = d[i];
                    if (sortBy.label == sort)
                        break;
                }
                int[] indices = new int[llength];
                for (i = 0; i < llength; ++i)
                    indices[i] = i;
                var vals = sortBy.data;
                if (desc)
                    Array.Sort(indices, (a, b) => vals[b].CompareTo(vals[a]));
                else
                    Array.Sort(indices, (a, b) => vals[a].CompareTo(vals[b]));
                /*
                                if (desc)
                                    Array.Sort(indices, (a, b) => vals[b].y.CompareTo(vals[a].y));
                                else
                                    Array.Sort(indices, (a, b) => vals[a].y.CompareTo(vals[b].y));
                */
                cc.data.labels = cc.data.labels.Reordered(indices);
                for (i = 0; i < l; ++i)
                {
                    var ds = cc.data.datasets[i];
                    ds.data = ds.data.Reordered(indices);
                    if (ds.backgroundColor?.Length == llength)
                        ds.backgroundColor = ds.backgroundColor.Reordered(indices);
                    if (ds.borderColor?.Length == llength)
                        ds.borderColor = ds.borderColor.Reordered(indices);
                }
            }
            var title = chart.Title;
            if (!String.IsNullOrEmpty(title))
            {
                cc.options.plugins = cc.options.plugins ?? new ChartJsPlugins();
                cc.options.plugins.title = new ChartJsTitle
                {
                    text = title.Split('\n', StringSplitOptions.TrimEntries),
                    display = true,
                    fullSize = true,
                    font = new ChartJsFontOptions
                    {
                        weight = "bold",
                    },
                };
            }

            if (cc.options.scales == null)
                cc.options.scales = new ChartJsScalesOptions();
            cc.options.scales.r = new ChartJsScaleOptions
            {
                display = true,
                pointLabels = new ChartJsPointLabel
                {
                    display = true,
                    centerPointLabels = true,
                },
                ticks = new ChartJsTickOptions
                {
                    display = true,
                    backdropColor = "",
                }
            };

            cc.options.plugins = cc.options.plugins ?? new ChartJsPlugins();
            cc.options.plugins.legend = new ChartJsLegend
            {
                display = true,
            };
            var vtitle = chart.ValueTitle;
            if (!String.IsNullOrEmpty(vtitle))
            {
                cc.options.scales = cc.options.scales ?? new ChartJsScalesOptions();

                if (chart.Horizontal)
                {
                    cc.options.scales.x = cc.options.scales.x ?? new ChartJsScaleOptions();
                    cc.options.scales.x.title = new ChartJsTitle
                    {
                        display = true,
                        text = vtitle.Split('\n', StringSplitOptions.TrimEntries),
                    };

                }
                else
                {
                    cc.options.scales.y = cc.options.scales.y ?? new ChartJsScaleOptions();
                    cc.options.scales.y.title = new ChartJsTitle
                    {
                        display = true,
                        text = vtitle.Split('\n', StringSplitOptions.TrimEntries),
                    };
                }
            }

            var c = ChartSerialize(cc);
            var uri = request.OpenAiAddMessageFile(HttpServerTools.JsonMime, c, chart.Title ?? "Chart");
            if (uri.FastIndexOf("://") > 0)
            {
                var baseStart = uri.FastIndexOf("/mcp/files/");
                if (baseStart < 0)
                    baseStart = uri.FastIndexOf("/storage/");
                if (baseStart > 0)
                {
                    uri = uri.Substring(0, baseStart) + "/chart/chart.html?q=" + uri;
                    return uri;
                }
            }
            uri = "../chart/chart.html?q=../chat/" + uri;
            return uri;
        }


        /// <summary>
        /// Use this function to display a chart.
        /// </summary>
        /// <param name="chart">The data required to generate the chart</param>
        /// <param name="request"></param>
        /// <returns>True if successful</returns>
        [AiUse]
        [AiTool("📊🖥️")]
        [AiHideMcp]
        bool DisplayChart(Chart chart, HttpServerRequest request)
        {
            var url = BuildChart(chart, request);
            if (url == null)
                return false;
            var c = request.Properties[OpenAiToolExt.RequestAiToolContext] as IAiToolContext;
            if (c == null)
                return false;
            c.AddLink(url);
            return true;

        }


        /// <summary>
        /// Returns chart data for peformance mesaurement.
        /// Returns in progress and max concurrency data.
        /// </summary>
        /// <returns>Graph data as json (for each method: the number of calls in progress and the peak)</returns>
        [WebApiAuth(Roles.Debug)]
        [WebApi]
        [WebApiRaw(HttpServerTools.JsonMime)]
        [WebMenuChart(null, "Monitoring/MethodGraph", "Method calls chart", "A chart showing all active method calls and their peak", null, 12)]
        public ReadOnlyMemory<Byte> PerformanceChart()
        {
            var p = Manager.GetPerformanceEntries().ToList();
            p.Sort((a, b) =>
            {
                var i = String.Compare(a.System, b.System);
                if (i != 0)
                    return i;
                return String.Compare(a.Name, b.Name);
            });
            var c = p.Count;
            String[] labels = new string[c];
            double[] dataInp = new double[c];
            double[] maxC = new double[c];
            //            ChartJsDataPoint[] dataInp = new ChartJsDataPoint[c];
            //            ChartJsDataPoint[] maxC = new ChartJsDataPoint[c];
            String[] backCols = new string[c];
            String[] edgeCols = new string[c];
            for (int i = 0; i < c; ++i)
            {
                var x = p[i];
                var l = String.Join(" / ", x.System, x.Name);
                HashColors.GetRandom(out var hue, out var _sat, HashColors.SeedFromString(x.System));
                HashColors.GetRandom(out var _hue, out var sat, HashColors.SeedFromString(x.Name));
                var back = HashColors.GetWeb(hue, sat, 0.8, 0.1);
                var edge = HashColors.GetWeb(hue, sat, 0.8);
                backCols[i] = back;
                edgeCols[i] = edge;

                labels[i] = l;
                dataInp[i] = x.InProgress;
                maxC[i] = x.MaxConcurrency;
                /*                dataInp[i] = new ChartJsDataPoint
                                {
                                    x = l,
                                    y = x.InProgress,
                                };
                                maxC[i] = new ChartJsDataPoint
                                {
                                    x = l,
                                    y = x.MaxConcurrency,
                                };
                */
            }
            return ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 2000,
                ValueLabel = 4,
                ValidTypes = [ "barv", "linev", "polararea" ],
                data = new ChartJsData
                {
                    labels = labels,
                    datasets = [
                        new ChartJsDataSet
                        {
                            categoryPercentage = 0.98,
                            label = "In progress",
                            data = dataInp,
                            backgroundColor = edgeCols,
                        },
                        new ChartJsDataSet
                        {
                            categoryPercentage = 0.98,
                            label = "Max concurrency",
                            data = maxC,
                            backgroundColor = backCols,
                            borderColor = edgeCols,
                            //xAxisID = "x2",
                            borderWidth = 2,
                        },
                    ]
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        title = new ChartJsTitle
                        {
                            text = ["Monitored functions"],
                            display = true,
                            fullSize = true,
                            font = new ChartJsFontOptions
                            {
                                weight = "bold",
                            }
                        }
                    },
                    maintainAspectRatio = false,
                    scales = new ChartJsScalesOptions
                    {
                        x = new ChartJsScaleOptions
                        {
                            stacked = true,
                        },
                        y = new ChartJsScaleOptions
                        {
                            stacked = false,
                            ticks = new ChartJsTickOptions
                            {
                                beginAtZero = true,
                            },
                        }
                    }
                }
            });
        }





        /// <summary>
        /// Returns true if the TableChart api is available.
        /// </summary>
        /// <returns>True if the web api module is available, so <see cref="TableChart"/> can be used</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public bool TableChartAvailable() => ApiModule != null;


        static String GetColumnName(TableDataColumn col)
        {
            return col.Title;
        }


        sealed class GetValState
        {
            public readonly DateTime BaseTime;

            public GetValState(DateTime baseTime)
            {
                BaseTime = baseTime;
            }
        }

        delegate double GetValDel(Object o, GetValState s);

        sealed class ValTypes
        {
            public readonly int Precision;
            public readonly GetValDel GetVal;
            public readonly String Unit;

            public ValTypes(GetValDel getVal, int precision = 0, string unit = null)
            {
                Precision = precision;
                GetVal = getVal;
                Unit = unit;
            }
        }




        static double DefVal(Object o, GetValState s)
        {
            //  Fast paths for the most common boxed types (same result as Convert.ChangeType)
            if (o is Double d)
                return d;
            if (o is Int64 l)
                return l;
            if (o is Int32 i)
                return i;
            return (Double)Convert.ChangeType(o, typeof(Double));
        }

        static IReadOnlyDictionary<Type, ValTypes> GetDataConverters()
        {
            var d = new Dictionary<Type, ValTypes>()
            {

                { typeof(SByte), new ValTypes(DefVal) },
                { typeof(Int16), new ValTypes(DefVal) },
                { typeof(Int32), new ValTypes(DefVal) },
                { typeof(Int64), new ValTypes(DefVal) },
                { typeof(Byte), new ValTypes(DefVal) },
                { typeof(UInt16), new ValTypes(DefVal) },
                { typeof(UInt32), new ValTypes(DefVal) },
                { typeof(UInt64), new ValTypes(DefVal) },

                { typeof(Single), new ValTypes(DefVal, -2) },
                { typeof(Double), new ValTypes(DefVal, -2) },
                { typeof(Decimal), new ValTypes(DefVal, -2) },

                { typeof(Boolean), new ValTypes((o, s) => (Boolean)o ? 1.0 : 0.0) },
                { typeof(TimeSpan), new ValTypes((o, s) =>
                {
                    //  A boxed value (data that wasn't passed through json)
                    if (o is TimeSpan ts)
                        return ts.TotalSeconds;
                    var valStr = o as String;
                    if (String.IsNullOrEmpty(valStr))
                        return 0;
                    var age = TimeSpan.Parse(valStr);
                    return age.TotalSeconds;
                   }, -3, "seconds") },
                { typeof(DateTime), new ValTypes((o, s) =>
                {
                    var time = s.BaseTime;
                    if (o == null)
                        return 0;
                    var t = o.GetType();
                    DateTime val;
                    if (t == typeof(String))
                    {
                        var valStr = o as String;
                        if (String.IsNullOrEmpty(valStr))
                            return 0;
                        val = DateTime.Parse(valStr);
                    }else
                    {
                        val = (DateTime)o;
                    }
                    var age = time - val;
                    return age.TotalSeconds;
                } , -3, "seconds") },

            };
            return d.Freeze();
        }

        static readonly IReadOnlyDictionary<Type, ValTypes> DataConverters = GetDataConverters();

        /// <summary>
        /// The supported column types (the keys of <see cref="DataConverters"/>) by their full and assembly qualified names.
        /// A fixed set (bounded, no stale misses, only core library types are kept alive), a name is only added if Type.GetType(name) returns the type
        /// </summary>
        static readonly IReadOnlyDictionary<String, Type> ColumnTypes = GetColumnTypes();

        static IReadOnlyDictionary<String, Type> GetColumnTypes()
        {
            var d = new Dictionary<String, Type>(StringComparer.Ordinal);
            foreach (var t in DataConverters.Keys)
            {
                foreach (var name in new[] { t.FullName, t.AssemblyQualifiedName })
                {
                    if ((name != null) && (Type.GetType(name) == t))
                        d[name] = t;
                }
            }
            return d.Freeze();
        }

        /// <summary>
        /// Same as Type.GetType(typeName), the supported types are looked up in <see cref="ColumnTypes"/>
        /// </summary>
        /// <param name="typeName">The type name of a column</param>
        /// <returns>The type or null if not found</returns>
        static Type GetColumnType(String typeName)
            => ((typeName != null) && ColumnTypes.TryGetValue(typeName, out var t)) ? t : Type.GetType(typeName);



        static Type StripTask(Type t)
        {
            if (!t.IsGenericType)
                return t;
            var ga = t.GetGenericTypeDefinition();
            if (ga != typeof(Task<>))
                if (ga != typeof(ValueTask<>))
                    return t;
            return t.GetGenericArguments()[0];
        }

        /// <summary>
        /// Returns chart data for a table: calls a web api that returns table data and charts the result
        /// </summary>
        /// <param name="p">The table api to call (and its table request options) and how to chart the table</param>
        /// <param name="request">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json</returns>
        /// <exception cref="UserNotAllowedException">The caller isn't allowed to use the table api</exception>
        /// <exception cref="Exception">The api doesn't exist or doesn't return table data</exception>
        [WebApi]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public async Task<ReadOnlyMemory<Byte>> TableChart(TableChartParams p, HttpServerRequest request)
        {
            var am = ApiModule;
            var api = am.TryGet(p.TableApi);
            if (api == null)
                throw new Exception("API " + p.TableApi.ToQuoted() + " is not found!");
            if (!request.Session.IsValid(api.Auth))
                throw new UserNotAllowedException();
            var opt = p.Options;
            if (opt != null)
                opt.Cc = 0;
            var ser = am.DefaultSerializer;
            var apiParams = ser.Serialize(opt);
            var res = await api.InvokeAsync(request, apiParams).ConfigureAwait(false);
            var tableType = StripTask(api.MethodInfo.ReturnType);
            TableData data;
            if (tableType == typeof(TableData))
            {
                data = ser.Create<TableData>(res);
            }else
            {
                if (!tableType.IsGenericType)
                    throw new Exception("API " + p.TableApi.ToQuoted() + " doesn't return table data!");
                if (tableType.GetGenericTypeDefinition() != typeof(TypedTableData<>))
                    throw new Exception("API " + p.TableApi.ToQuoted() + " doesn't return table data!");
                data = TableDataTools.FromTypedData(tableType, ser, res.Span);
            }
            return ChartSerialize(CreateTableChart(p, data, DateTime.UtcNow));
        }

        /// <summary>
        /// Create the chart for some table data.
        /// </summary>
        /// <param name="p">The chart parameters</param>
        /// <param name="data">The table data</param>
        /// <param name="now">The time to compute ages (DateTime values) from</param>
        /// <returns>The chart</returns>
        static ChartJsConfig CreateTableChart(TableChartParams p, TableData data, DateTime now)
        {
            var cols = data.Cols;
            var cc = cols.Length;
            Dictionary<String, int> colMap = new Dictionary<string, int>(cc, StringComparer.Ordinal);
            for (int i = 0; i < cc; ++ i)
                colMap[cols[i].Name] = i;
            //  Column indices (a column can only be used once, so at most cc keys + values)
            var keys = new int[cc];
            var values = new int[cc];
            var usedColumns = new bool[cc];
            int keyCount = 0;
            foreach (var key in p.Keys)
            {
                if (key == null)
                    continue;
                var col = colMap[key];
                if (usedColumns[col])
                    throw new Exception("Key " + key.ToQuoted() + " is used more than once!");
                usedColumns[col] = true;
                keys[keyCount] = col;
                ++keyCount;
            }
            int setCount = 0;
            foreach (var key in p.Values)
            {
                var col = colMap[key];
                if (usedColumns[col])
                    throw new Exception("Value" + key.ToQuoted() + " have already been used!");
                usedColumns[col] = true;
                values[setCount] = col;
                ++setCount;
            }
            var rows = data.Rows;
            var rowCount = rows.Length;
            if (keyCount <= 0)
                throw new Exception("No keys!");
            if (setCount <= 0)
                throw new Exception("No values!");


            String[] labels = new string[rowCount];
            ChartJsDataSet[] dataSets = new ChartJsDataSet[setCount];
            GetValDel[] getData = new GetValDel[setCount];
            double[][] setData = new double[setCount][];

            var seed = String.Join('|', p.TableApi, p.Title, String.Join('|', p.Keys), String.Join('|', p.Values));
            var setGrad = setCount > 1;
            var gc = setGrad ? setCount : rowCount;
            var grad = ColorTools.HtmlRandomGradient(gc, seed, 0.4);
            var gradBorder = ColorTools.HtmlRandomGradient(gc, seed, 1.0);
            var dcs = DataConverters;
            int precision = -2;
            for (int i = 0; i < setCount; ++i)
            {
                var col = cols[values[i]];
                var t = GetColumnType(col.Type);
                if (t == null)
                    throw new Exception("Invalid type found for column: " + col.Name.ToQuoted());
                if (!dcs.TryGetValue(t, out var typeInfo))
                    throw new Exception("Unsupported type " + t.FullName.ToQuoted() + " found for column: " + col.Name.ToQuoted());
                getData[i] = typeInfo.GetVal;
                var newP = typeInfo.Precision;
                if (i == 0)
                {
                    precision = newP;
                }else
                {
                    bool pre = precision < 0;
                    if (pre)
                        precision = -precision;
                    bool newPre = newP < 0;
                    if (newPre)
                        newP = -newP;
                    if (newP > precision)
                        precision = newP;
                    if ((pre == newPre) && pre)
                        precision = -precision;
                }
                var sd = new double[rowCount];
                setData[i] = sd;
                dataSets[i] = new ChartJsDataSet
                {
                    label = GetColumnName(col),
                    data = sd,
                    backgroundColor = setGrad ? [grad[i]] : grad,
                    borderColor = setGrad ? [gradBorder[i]] : gradBorder,
                };
            }

            var state = new GetValState(now);
            if (keyCount == 1)
            {
                //  Single key, String.Join of one value is the value (or empty)
                var key = keys[0];
                for (int ri = 0; ri < rowCount; ++ri)
                {
                    var src = rows[ri].Values;
                    labels[ri] = src[key]?.ToString() ?? String.Empty;
                    for (int i = 0; i < setCount; ++i)
                        setData[i][ri] = getData[i](src[values[i]], state);
                }
            }
            else
            {
                String[] labelTemp = new string[keyCount];
                var sep = p.KeySeparator;
                for (int ri = 0; ri < rowCount; ++ri)
                {
                    var src = rows[ri].Values;
                    for (int i = 0; i < keyCount; ++i)
                        labelTemp[i] = src[keys[i]]?.ToString();
                    labels[ri] = String.Join(sep, labelTemp);
                    for (int i = 0; i < setCount; ++i)
                        setData[i][ri] = getData[i](src[values[i]], state);
                }
            }
            var title = p.Title;
            var haveTitle = !String.IsNullOrEmpty(title);

            var config = new ChartJsConfig
            {
                Precision = precision,
                RefreshRate = (int)data.RefreshRate,
                data = new ChartJsData
                {
                    labels = labels,
                    datasets = dataSets
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        title = new ChartJsTitle
                        {
                            text = haveTitle ? [title] : null,
                            display = haveTitle,
                            fullSize = true,
                            font = new ChartJsFontOptions
                            {
                                weight = "bold",
                            }
                        }
                    },
                    maintainAspectRatio = false,
                }
            };
            return config;
        }

        #region Chart exporters


        WebMenuItem[] ChartExporterUserMenu = [];
        WebMenuItem[] ChartExporterMenu = [];


        /// <summary>
        /// Get the menu items for all registered chart exporters
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The exporters the caller can use (the ones that require a user are only included for a signed in user)</returns>
        [WebApi]
        public WebMenuItem[] GetChartExporters(HttpServerRequest context) => context.Session?.Auth == null ? ChartExporterMenu : ChartExporterUserMenu;


        public override string ToString() => "Chart exporters: " + ChartExporters.Count;

        /// <summary>
        /// Export some chart using a specified exporter
        /// </summary>
        /// <param name="export">The exporter to use (ExportAs), the chart data and the export options</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>A "file" with the exported data</returns>
        [WebApi]
        public Task<MemoryFile> ExportChart(ExportChartRequest export, HttpServerRequest context)
        {
            if (!ChartExporters.TryGetValue(export?.ExportAs ?? "", out var exporter))
                throw new HttpResponseException(400, String.Concat((export?.ExportAs ?? "").ToQuoted(), " is not an export format of this chart, use one of: ", String.Join(", ", ChartExporters.Keys.Order())));
            if (exporter.RequireUser)
                if (context.Session?.Auth == null)
                    throw new HttpResponseException(403, String.Concat("Sign in to export to ", export.ExportAs.ToQuoted()));
            switch (exporter.InputType)
            {
                case ChartExportInputTypes.Data:
                    return exporter.Export(export.Data, context, export.Options);
            }
            return exporter.Export(export.DataStr, context, export.Options);
        }


        void UpdateMenu()
        {
            List<Tuple<double, WebMenuItem>> items = new List<Tuple<double, WebMenuItem>>();
            List<Tuple<double, WebMenuItem>> userItems = new List<Tuple<double, WebMenuItem>>();
            var t = ChartExporters;
            lock (t)
            {
                foreach (var x in t)
                {
                    var v = x.Value;
                    var item = Tuple.Create(v.Order, new WebMenuItem
                    {
                        Id = v.Name,
                        Name = v.Name,
                        IconClass = v.Icon,
                        Type = WebMenuItemTypes.Js,
                        Title = v.Desc,
                        Data = ((int)v.InputType).ToString(),
                    });
                    userItems.Add(item);
                    if (!v.RequireUser)
                        items.Add(item);
                }
                ChartExporterMenu = items.OrderBy(x => x.Item1).Select(x => x.Item2).ToArray();
                ChartExporterUserMenu = userItems.OrderBy(x => x.Item1).Select(x => x.Item2).ToArray();
            }
        }


        void Manager_OnServiceAdded(object instance, ServiceInfo info)
        {
            AddExporter(instance as IHaveChartExporters);
        }

        void Manager_OnServiceRemoved(object instance, ServiceInfo info)
        {
            RemoveExporter(instance as IHaveChartExporters);
        }

        /// <summary>
        /// Add a chart exporter
        /// </summary>
        /// <param name="exp">The exporter</param>
        /// <returns>True if it was added, false if an exporter with the same name already exists</returns>
        public bool AddExporter(IChartExporter exp)
        {
            if (!ChartExporters.TryAdd(exp.Name, exp))
                return false;
            UpdateMenu();
            return true;
        }

        /// <summary>
        /// Remove a chart exporter
        /// </summary>
        /// <param name="exp">The exporter (removed by its name)</param>
        /// <returns>True if it was removed</returns>
        public bool RemoveExporter(IChartExporter exp)
        {
            if (!ChartExporters.TryRemove(exp.Name, out var _))
                return false;
            UpdateMenu();
            return true;
        }


        /// <summary>
        /// Add all chart exporters of an object
        /// </summary>
        /// <param name="exp">The object, can be null</param>
        /// <returns>The number of exporters that were added</returns>
        public int AddExporter(IHaveChartExporters exp)
        {
            if (exp == null)
                return 0;
            var t = exp.ChartExporters;
            if (t == null)
                return 0;
            int c = 0;
            foreach (var x in t)
                if (x != null)
                    if (AddExporter(x))
                        ++c;
            return c;
        }

        /// <summary>
        /// Remove all chart exporters of an object
        /// </summary>
        /// <param name="exp">The object, can be null</param>
        /// <returns>The number of exporters that were removed</returns>
        public int RemoveExporter(IHaveChartExporters exp)
        {
            if (exp == null)
                return 0;
            var t = exp.ChartExporters;
            if (t == null)
                return 0;
            int c = 0;
            foreach (var x in t)
                if (x != null)
                    if (RemoveExporter(x))
                        ++c;
            return c;
        }


        readonly ConcurrentDictionary<String, IChartExporter> ChartExporters = new ConcurrentDictionary<string, IChartExporter>(StringComparer.Ordinal);


        #endregion//Chart exporters



    }




}
