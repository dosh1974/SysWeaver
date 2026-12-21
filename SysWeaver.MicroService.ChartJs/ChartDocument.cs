using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The checks of a chart document (a Chart.js configuration as the chart page draws it)
    /// </summary>
    public static class ChartDocument
    {
        /// <summary>
        /// The chart types of Chart.js
        /// </summary>
        static readonly HashSet<String> Types = new(StringComparer.Ordinal) { "bar", "line", "pie", "doughnut", "polarArea", "radar", "scatter", "bubble" };

        /// <summary>
        /// The source of the problems (shown with them)
        /// </summary>
        const String Source = "Chart";

        static readonly JsonDocumentOptions ReadOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        };

        /// <summary>
        /// The problems of a chart document: errors for what can't be drawn (not json, an unknown type, no datasets, Chart.js 2 syntax, a time
        /// scale), warnings for what draws badly (no KeepDesign or Title, a dataset without colors, data that doesn't match the labels)
        /// </summary>
        /// <param name="text">The json</param>
        /// <param name="maxChars">The largest document in characters</param>
        /// <returns>The problems</returns>
        public static IReadOnlyList<ValidationProblem> Problems(String text, int maxChars = 1 << 20)
        {
            var p = new List<ValidationProblem>();
            void Error(String m) => p.Add(ValidationProblem.Error(Source, m));
            void Warn(String m) => p.Add(ValidationProblem.Warning(Source, m));
            if ((text?.Length ?? 0) > maxChars)
            {
                Error("The chart is " + text.Length + " characters, at most " + maxChars + " are allowed");
                return p;
            }
            JsonDocument d;
            try
            {
                d = JsonDocument.Parse(text ?? "", ReadOptions);
            }
            catch (JsonException ex)
            {
                Error("Not json: " + ex.Message);
                return p;
            }
            using (d)
            {
                var root = d.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    Error("A chart is a json object with type, data and options");
                    return p;
                }
                var type = Str(root, "type");
                if (type == null)
                    Error("No \"type\" (bar, line, pie, doughnut, polarArea, radar, scatter, bubble)");
                else if (type == "horizontalBar")
                    Error("\"horizontalBar\" is Chart.js 2: use \"type\": \"bar\" with \"options\": {\"indexAxis\": \"y\"}");
                else if (!Types.Contains(type))
                    Error("Unknown chart type " + type.ToQuoted() + " (bar, line, pie, doughnut, polarArea, radar, scatter, bubble)");
                if (!root.TryGetProperty("data", out var data) || (data.ValueKind != JsonValueKind.Object))
                    Error("No \"data\" object (labels and datasets)");
                else
                    CheckData(data, type, Error, Warn);
                if (root.TryGetProperty("options", out var opt) && (opt.ValueKind == JsonValueKind.Object))
                    CheckOptions(opt, Error, Warn);
                if (!(root.TryGetProperty("KeepDesign", out var kd) && (kd.ValueKind == JsonValueKind.True)))
                    Warn("No \"KeepDesign\": true: the chart page replaces the colors and styles with the theme's");
                var title = Str(root, "Title");
                if (String.IsNullOrWhiteSpace(title))
                    Warn("No \"Title\" (the chart page's title and the file name)");
                else if (title.Length > 64)
                    Warn("The \"Title\" is longer than 64 characters");
                Legacy(root, "", Error);
            }
            return p;
        }

        static String Str(JsonElement e, String name)
            => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.String) ? v.GetString() : null;

        static void CheckData(JsonElement data, String type, Action<String> error, Action<String> warn)
        {
            if (!data.TryGetProperty("datasets", out var dss) || (dss.ValueKind != JsonValueKind.Array) || (dss.GetArrayLength() <= 0))
            {
                error("No datasets: \"data\": {\"datasets\": [{\"label\": ..., \"data\": [...]}]}");
                return;
            }
            var labels = data.TryGetProperty("labels", out var l) && (l.ValueKind == JsonValueKind.Array) ? l.GetArrayLength() : -1;
            int i = 0;
            foreach (var ds in dss.EnumerateArray())
            {
                var at = "Dataset " + i++;
                if (ds.ValueKind != JsonValueKind.Object)
                {
                    error(at + " isn't an object");
                    continue;
                }
                var dt = Str(ds, "type");
                if ((dt != null) && !Types.Contains(dt))
                    error(at + ": unknown type " + dt.ToQuoted());
                if (!ds.TryGetProperty("data", out var v) || (v.ValueKind != JsonValueKind.Array))
                {
                    error(at + " has no \"data\" array");
                    continue;
                }
                var t = dt ?? type;
                var points = (t == "scatter") || (t == "bubble");
                if (!points && (labels >= 0) && (v.GetArrayLength() != labels) && v.EnumerateArray().All(x => x.ValueKind is JsonValueKind.Number or JsonValueKind.Null))
                    warn(at + " has " + v.GetArrayLength() + " values for " + labels + " labels");
                if (!ds.TryGetProperty("backgroundColor", out _) && !ds.TryGetProperty("borderColor", out _))
                    warn(at + " has no colors (backgroundColor, borderColor): Chart.js draws it gray");
                foreach (var n in (ReadOnlySpan<String>)["lineTension", "steppedLine"])
                    if (ds.TryGetProperty(n, out _))
                        error(at + ": \"" + n + "\" is Chart.js 2 (" + (n == "lineTension" ? "\"tension\"" : "\"stepped\"") + ")");
            }
        }

        static void CheckOptions(JsonElement opt, Action<String> error, Action<String> warn)
        {
            foreach (var (n, use) in (ReadOnlySpan<(String, String)>)[("legend", "options.plugins.legend"), ("title", "options.plugins.title"), ("tooltips", "options.plugins.tooltip"), ("cutoutPercentage", "options.cutout")])
                if (opt.TryGetProperty(n, out _))
                    error("\"options." + n + "\" is Chart.js 2: use \"" + use + "\"");
            if (opt.TryGetProperty("scales", out var scales) && (scales.ValueKind == JsonValueKind.Object))
            {
                if (scales.TryGetProperty("xAxes", out _) || scales.TryGetProperty("yAxes", out _))
                    error("\"scales.xAxes\" / \"yAxes\" arrays are Chart.js 2: use \"scales\": {\"x\": {...}, \"y\": {...}}");
                foreach (var s in scales.EnumerateObject())
                {
                    if (s.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    var st = Str(s.Value, "type");
                    if (st is "time" or "timeseries")
                        error("scales." + s.Name + ": there is no date adapter, a " + st + " scale can't be drawn: use the dates as labels");
                    if (s.Value.TryGetProperty("ticks", out var tk) && (tk.ValueKind == JsonValueKind.Object))
                        foreach (var n in (ReadOnlySpan<String>)["beginAtZero", "min", "max", "suggestedMin", "suggestedMax"])
                            if (tk.TryGetProperty(n, out _))
                                error("scales." + s.Name + ".ticks." + n + " is Chart.js 2: put \"" + n + "\" on the scale");
                }
            }
            foreach (var n in (ReadOnlySpan<String>)["responsive", "maintainAspectRatio", "aspectRatio"])
                if (opt.TryGetProperty(n, out _))
                    warn("\"options." + n + "\" has no effect: the chart page sizes the chart to its frame");
        }

        /// <summary>
        /// Chart.js 2 names anywhere in the document
        /// </summary>
        static void Legacy(JsonElement e, String path, Action<String> error)
        {
            if (e.ValueKind == JsonValueKind.Object)
                foreach (var p in e.EnumerateObject())
                {
                    var at = path.Length == 0 ? p.Name : path + "." + p.Name;
                    if (p.Name is "gridLines" or "scaleLabel")
                        error(at + " is Chart.js 2: use " + (p.Name == "gridLines" ? "\"grid\"" : "\"title\" (with \"display\" and \"text\")"));
                    Legacy(p.Value, at, error);
                }
            else if (e.ValueKind == JsonValueKind.Array)
                foreach (var x in e.EnumerateArray())
                    Legacy(x, path, error);
        }
    }
}
