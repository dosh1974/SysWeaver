using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using SysWeaver.Compression;

namespace SysWeaver.AI
{
    /// <summary>
    /// What a ComfyUI workflow can do: the longest audio / video it makes, the resolutions it supports and if it makes a true transparent result.
    /// The configuration of a workflow is embedded in this assembly (srcData/Workflows/[workflow name].json) and an admin can override it
    /// (<see cref="ComfyWorkflowCapsStore"/>, stored in <see cref="KeyValueStore.AllShared"/>).
    /// A value of 0 (or null) is "not limited / not known": no check is made.
    /// </summary>
    public sealed class ComfyWorkflowCaps
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Workflow.ToQuoted(), ": ", Describe());

        /// <summary>
        /// The name of the workflow (the file name without the extension), as used in the Workflow parameter
        /// </summary>
        public String Workflow;

        /// <summary>
        /// Audio and video: the longest result the workflow makes, in seconds (a longer Duration is refused), 0 if not limited
        /// </summary>
        [EditRange(0, 60 * 60 * 24)]
        public double MaxDuration;

        /// <summary>
        /// Image and video: the smallest width in pixels, 0 if not limited
        /// </summary>
        [EditRange(0, 16384)]
        public int MinWidth;

        /// <summary>
        /// Image and video: the smallest height in pixels, 0 if not limited
        /// </summary>
        [EditRange(0, 16384)]
        public int MinHeight;

        /// <summary>
        /// Image and video: the largest width in pixels, 0 if not limited
        /// </summary>
        [EditRange(0, 16384)]
        public int MaxWidth;

        /// <summary>
        /// Image and video: the largest height in pixels, 0 if not limited
        /// </summary>
        [EditRange(0, 16384)]
        public int MaxHeight;

        /// <summary>
        /// Image and video: the most pixels (width x height), 0 if not limited
        /// </summary>
        [EditRange(0, 268435456)]
        public long MaxPixels;

        /// <summary>
        /// Image and video: the width and height are rounded to a multiple of this, 0 to use the multiple found in the workflow (8 for images, 16 for videos, or the multiple of a resolution node)
        /// </summary>
        [EditRange(0, 512)]
        public int Multiple;

        /// <summary>
        /// Image and video: the largest aspect ratio (the long side divided by the short side, ex: 2.5), 0 if not limited
        /// </summary>
        [EditRange(0, 100)]
        public double MaxAspect;

        /// <summary>
        /// Image and video: the sizes the model is made for (best results), ex: "1024x1024", "1280x720" (a hint for the caller, other sizes within the limits are allowed)
        /// </summary>
        public String[] Sizes;

        /// <summary>
        /// Image and video: true if the workflow makes a true transparent result (an alpha channel made by the model, not a background removal), false if not;
        /// a request for a transparent result is refused when this is false and the workflow has no Transparent parameter
        /// </summary>
        public bool TrueTransparency;

        /// <summary>
        /// Optional notes about the capabilities (for the caller, ex: an AI: what the model is best at, how long a render takes)
        /// </summary>
        [EditMultiline]
        public String Notes;

        /// <summary>
        /// True if the workflow makes audio or video (a duration applies)
        /// </summary>
        /// <param name="type">The task type</param>
        /// <returns>True for audio and video tasks</returns>
        public static bool HasDuration(ComfyTaskTypes type)
            => type is ComfyTaskTypes.TextToVideo or ComfyTaskTypes.ImagesToVideo or ComfyTaskTypes.TextToMusic or ComfyTaskTypes.TextToSpeech or ComfyTaskTypes.TextToSound;

        /// <summary>
        /// True if the workflow makes images or video (a resolution and transparency apply)
        /// </summary>
        /// <param name="type">The task type</param>
        /// <returns>True for image and video tasks</returns>
        public static bool IsVisual(ComfyTaskTypes type)
            => type is ComfyTaskTypes.TextToImage or ComfyTaskTypes.ImagesToImage or ComfyTaskTypes.TextToVideo or ComfyTaskTypes.ImagesToVideo;

        /// <summary>
        /// A short description of the capabilities, ex: "max 20 s, 256-1920 x 256-1088, multiple of 32, true transparency"
        /// </summary>
        /// <returns>The description, "no limits" if nothing is set</returns>
        public String Describe()
        {
            var l = new List<String>();
            if (MaxDuration > 0)
                l.Add("max " + MaxDuration.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s");
            static String Range(int min, int max) => (min > 0) && (max > 0) ? (min + "-" + max) : (max > 0 ? ("max " + max) : (min > 0 ? ("min " + min) : "any"));
            if ((MinWidth > 0) || (MaxWidth > 0) || (MinHeight > 0) || (MaxHeight > 0))
                l.Add(Range(MinWidth, MaxWidth) + " x " + Range(MinHeight, MaxHeight));
            if (MaxPixels > 0)
                l.Add("max " + (MaxPixels / 1000000.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " MP");
            if (Multiple > 0)
                l.Add("multiple of " + Multiple);
            if (MaxAspect > 0)
                l.Add("max aspect " + MaxAspect.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + ":1");
            if ((Sizes != null) && (Sizes.Length > 0))
                l.Add("best at " + String.Join(", ", Sizes));
            if (TrueTransparency)
                l.Add("true transparency");
            return l.Count > 0 ? String.Join(", ", l) : "no limits";
        }

        /// <summary>
        /// Check the duration of a request.
        /// </summary>
        /// <param name="seconds">The requested duration in seconds (0 or less: the workflow default, not checked)</param>
        /// <returns>The reason it's refused, null if it's fine</returns>
        public String CheckDuration(double seconds)
        {
            if ((seconds <= 0) || (MaxDuration <= 0) || (seconds <= MaxDuration))
                return null;
            return String.Concat("The workflow ", Workflow.ToQuoted(), " makes at most ", MaxDuration.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                " seconds, got a Duration of ", seconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), " seconds!");
        }

        /// <summary>
        /// Check the size of a request.
        /// </summary>
        /// <param name="width">The requested width in pixels (0: the workflow default, not checked)</param>
        /// <param name="height">The requested height in pixels (0: the workflow default, not checked)</param>
        /// <returns>The reason it's refused, null if it's fine</returns>
        public String CheckSize(int width, int height)
        {
            if ((width <= 0) || (height <= 0))
                return null;
            var p = String.Concat("The workflow ", Workflow.ToQuoted(), " ");
            var got = String.Concat(", got ", width.ToString(), "x", height.ToString(), "! Supported: ", Describe());
            if ((MinWidth > 0) && (width < MinWidth))
                return String.Concat(p, "needs a width of at least ", MinWidth.ToString(), got);
            if ((MinHeight > 0) && (height < MinHeight))
                return String.Concat(p, "needs a height of at least ", MinHeight.ToString(), got);
            if ((MaxWidth > 0) && (width > MaxWidth))
                return String.Concat(p, "supports a width of at most ", MaxWidth.ToString(), got);
            if ((MaxHeight > 0) && (height > MaxHeight))
                return String.Concat(p, "supports a height of at most ", MaxHeight.ToString(), got);
            if ((MaxPixels > 0) && (((long)width * height) > MaxPixels))
                return String.Concat(p, "supports at most ", MaxPixels.ToString(), " pixels (width x height)", got);
            if (MaxAspect > 0)
            {
                var a = (double)Math.Max(width, height) / Math.Min(width, height);
                if (a > MaxAspect + 0.0001)
                    return String.Concat(p, "supports an aspect ratio of at most ", MaxAspect.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), ":1", got);
            }
            return null;
        }

        /// <summary>
        /// The nearest size that the workflow makes, in the same shape as far as its aspect ratio allows: a small one is made larger, a large one smaller, the short side of a long strip gets longer
        /// </summary>
        /// <param name="width">The requested width in pixels</param>
        /// <param name="height">The requested height in pixels</param>
        /// <returns>The size: the requested one when it is fine, not set (0) or can't be fitted</returns>
        public (int Width, int Height) FitSize(int width, int height)
        {
            if (CheckSize(width, height) == null)
                return (width, height);
            double x = width, y = height;
            if (MaxAspect > 0)
            {
                x = Math.Max(x, y / MaxAspect);
                y = Math.Max(y, x / MaxAspect);
            }
            var grow = Math.Max(1, Math.Max(MinWidth / x, MinHeight / y));
            (x, y) = (x * grow, y * grow);
            var shrink = Math.Min(1, Math.Min(MaxWidth > 0 ? MaxWidth / x : 1, MaxHeight > 0 ? MaxHeight / y : 1));
            if (MaxPixels > 0)
                shrink = Math.Min(shrink, Math.Sqrt(MaxPixels / (x * y)));
            (x, y) = (x * shrink, y * shrink);
            //  In the steps of the model, so that the rounding when it runs doesn't change it again
            var step = Math.Max(1, Multiple);
            int Step(double v, int min, int max)
            {
                var r = Math.Max(step, (int)Math.Round(v / step) * step);
                if (r < min)
                    r = (min + step - 1) / step * step;
                return (max > 0) && (r > max) ? max / step * step : r;
            }
            int w = Step(x, MinWidth, MaxWidth), h = Step(y, MinHeight, MaxHeight);
            //  (rounded over the most pixels or the longest shape: a step less of the long side)
            for (int i = 0; (i < 4) && (CheckSize(w, h) != null); ++i)
            {
                if (w >= h)
                    w -= step;
                else
                    h -= step;
            }
            return (w > 0) && (h > 0) && (CheckSize(w, h) == null) ? (w, h) : (width, height);
        }

        /// <summary>
        /// Create a copy with every value cleaned: negative numbers become 0, a min above a max is dropped, sizes must be "[width]x[height]".
        /// </summary>
        /// <param name="workflow">The workflow name to use (null keeps the name of this instance)</param>
        /// <returns>The cleaned copy</returns>
        public ComfyWorkflowCaps Clean(String workflow = null)
        {
            static int Pos(int v) => Math.Max(0, Math.Min(v, 16384));
            static double PosD(double v) => Double.IsFinite(v) && (v > 0) ? v : 0;
            var c = new ComfyWorkflowCaps
            {
                Workflow = (workflow ?? Workflow)?.Trim(),
                MaxDuration = Math.Min(PosD(MaxDuration), 60 * 60 * 24),
                MinWidth = Pos(MinWidth),
                MinHeight = Pos(MinHeight),
                MaxWidth = Pos(MaxWidth),
                MaxHeight = Pos(MaxHeight),
                MaxPixels = Math.Max(0, Math.Min(MaxPixels, 268435456L)),
                Multiple = Math.Max(0, Math.Min(Multiple, 512)),
                MaxAspect = Math.Min(PosD(MaxAspect), 100),
                TrueTransparency = TrueTransparency,
                Notes = String.IsNullOrWhiteSpace(Notes) ? null : (Notes.Length > 4000 ? Notes.Substring(0, 4000) : Notes.Trim()),
            };
            if ((c.MinWidth > 0) && (c.MaxWidth > 0) && (c.MinWidth > c.MaxWidth))
                c.MinWidth = 0;
            if ((c.MinHeight > 0) && (c.MaxHeight > 0) && (c.MinHeight > c.MaxHeight))
                c.MinHeight = 0;
            if (Sizes != null)
            {
                var sizes = new List<String>();
                foreach (var s in Sizes.Take(64))
                {
                    var t = s?.Trim().ToLowerInvariant();
                    if (String.IsNullOrEmpty(t) || (t.Length > 11))
                        continue;
                    var i = t.IndexOf('x');
                    if ((i <= 0) || !int.TryParse(t.AsSpan(0, i), out var w) || !int.TryParse(t.AsSpan(i + 1), out var h) || (w <= 0) || (h <= 0) || (w > 16384) || (h > 16384))
                        continue;
                    var n = String.Concat(w.ToString(), "x", h.ToString());
                    if (!sizes.Contains(n))
                        sizes.Add(n);
                }
                c.Sizes = sizes.Count > 0 ? sizes.ToArray() : null;
            }
            return c;
        }

        /// <summary>
        /// The names of the values that differ between two configurations (the workflow name is not compared)
        /// </summary>
        /// <param name="a">One configuration (null: every value 0 / null / false)</param>
        /// <param name="b">The other configuration (null: every value 0 / null / false)</param>
        /// <returns>The member names that differ, ex: "MaxDuration"</returns>
        public static String[] Differences(ComfyWorkflowCaps a, ComfyWorkflowCaps b)
        {
            a ??= new ComfyWorkflowCaps();
            b ??= new ComfyWorkflowCaps();
            var l = new List<String>();
            if (a.MaxDuration != b.MaxDuration) l.Add(nameof(MaxDuration));
            if (a.MinWidth != b.MinWidth) l.Add(nameof(MinWidth));
            if (a.MinHeight != b.MinHeight) l.Add(nameof(MinHeight));
            if (a.MaxWidth != b.MaxWidth) l.Add(nameof(MaxWidth));
            if (a.MaxHeight != b.MaxHeight) l.Add(nameof(MaxHeight));
            if (a.MaxPixels != b.MaxPixels) l.Add(nameof(MaxPixels));
            if (a.Multiple != b.Multiple) l.Add(nameof(Multiple));
            if (a.MaxAspect != b.MaxAspect) l.Add(nameof(MaxAspect));
            if (!(a.Sizes ?? []).SequenceEqual(b.Sizes ?? [])) l.Add(nameof(Sizes));
            if (a.TrueTransparency != b.TrueTransparency) l.Add(nameof(TrueTransparency));
            if (!String.Equals(a.Notes ?? "", b.Notes ?? "", StringComparison.Ordinal)) l.Add(nameof(Notes));
            return l.ToArray();
        }

        /// <summary>
        /// The json options of the configuration files: fields, comments and trailing commas allowed, case insensitive names, indented output with LF line ends, default values left out
        /// </summary>
        public static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            NewLine = "\n",
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        };

        /// <summary>
        /// The configuration as json (the format of the embedded files, srcData/Workflows/[workflow name].json)
        /// </summary>
        /// <returns>The json text</returns>
        public String ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        /// <summary>
        /// Read a configuration from json
        /// </summary>
        /// <param name="json">The json text</param>
        /// <returns>The configuration</returns>
        public static ComfyWorkflowCaps FromJson(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<ComfyWorkflowCaps>(json, JsonOptions);
    }


    /// <summary>
    /// The capabilities of a workflow from every source: the embedded configuration, the admin override and the one that is used.
    /// </summary>
    public sealed class ComfyWorkflowCapsInfo
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Workflow.ToQuoted(), Override == null ? "" : " (overridden)", ": ", Effective?.Describe());

        /// <summary>
        /// The name of the workflow
        /// </summary>
        public String Workflow;

        /// <summary>
        /// The configuration embedded in the assembly, null if there is none
        /// </summary>
        public ComfyWorkflowCaps Embedded;

        /// <summary>
        /// The configuration an admin stored, null if not overridden
        /// </summary>
        public ComfyWorkflowCaps Override;

        /// <summary>
        /// The configuration that is used: the override, else the embedded one, else no limits
        /// </summary>
        public ComfyWorkflowCaps Effective;

        /// <summary>
        /// The values of the override that differ from the embedded configuration (empty if not overridden)
        /// </summary>
        public String[] Overridden;
    }


    /// <summary>
    /// The workflow capabilities: the configurations embedded in this assembly (srcData/Workflows/*.json, compressed into data/ and embedded as
    /// "SysWeaver.AI.data.Workflows.[file].json.br") and the overrides of admins (one key per workflow in <see cref="KeyValueStore.AllShared"/>, loaded at start).
    /// </summary>
    public static class ComfyWorkflowCapsStore
    {
        /// <summary>
        /// The resource name prefix of the embedded configurations
        /// </summary>
        const String ResourcePrefix = "SysWeaver.AI.data.Workflows.";

        /// <summary>
        /// The key prefix of an override in <see cref="KeyValueStore.AllShared"/>, followed by the workflow name in lower case (characters other than
        /// letters, digits, '-', '_' and '.' become '_')
        /// </summary>
        public const String KeyPrefix = "SysWeaver.AI.ComfyUi.Caps.";

        static readonly IReadOnlyDictionary<String, ComfyWorkflowCaps> Embedded = LoadEmbedded();

        static readonly ConcurrentDictionary<String, ComfyWorkflowCaps> Overrides = LoadOverrides();

        /// <summary>
        /// The workflows that have an embedded configuration
        /// </summary>
        public static IEnumerable<String> EmbeddedNames => Embedded.Keys;

        /// <summary>
        /// Get the embedded configuration of a workflow
        /// </summary>
        /// <param name="workflow">The workflow name (case insensitive)</param>
        /// <returns>The configuration (don't change it), null if there is none</returns>
        public static ComfyWorkflowCaps GetEmbedded(String workflow)
            => (workflow != null) && Embedded.TryGetValue(workflow, out var c) ? c : null;

        /// <summary>
        /// Get the admin override of a workflow
        /// </summary>
        /// <param name="workflow">The workflow name (case insensitive)</param>
        /// <returns>The configuration (don't change it), null if not overridden</returns>
        public static ComfyWorkflowCaps GetOverride(String workflow)
            => (workflow != null) && Overrides.TryGetValue(workflow, out var c) ? c : null;

        /// <summary>
        /// Get the configuration that is used for a workflow: the override, else the embedded one, else one without limits
        /// </summary>
        /// <param name="workflow">The workflow name (case insensitive)</param>
        /// <returns>The configuration (don't change it)</returns>
        public static ComfyWorkflowCaps GetEffective(String workflow)
            => GetOverride(workflow) ?? GetEmbedded(workflow) ?? new ComfyWorkflowCaps { Workflow = workflow };

        /// <summary>
        /// Get the configurations of a workflow from every source
        /// </summary>
        /// <param name="workflow">The workflow name</param>
        /// <returns>The configurations</returns>
        public static ComfyWorkflowCapsInfo GetInfo(String workflow)
        {
            var e = GetEmbedded(workflow);
            var o = GetOverride(workflow);
            return new ComfyWorkflowCapsInfo
            {
                Workflow = workflow,
                Embedded = e,
                Override = o,
                Effective = o ?? e ?? new ComfyWorkflowCaps { Workflow = workflow },
                Overridden = o == null ? [] : ComfyWorkflowCaps.Differences(e, o),
            };
        }

        /// <summary>
        /// Store an admin override of a workflow (replaces any previous override)
        /// </summary>
        /// <param name="caps">The configuration, the workflow name is required</param>
        /// <returns>The stored (cleaned) configuration</returns>
        public static async Task<ComfyWorkflowCaps> SetOverride(ComfyWorkflowCaps caps)
        {
            ArgumentNullException.ThrowIfNull(caps);
            var c = caps.Clean();
            if (String.IsNullOrEmpty(c.Workflow))
                throw new ArgumentException("A workflow name is required");
            await KeyValueStore.AllShared.SetAsync(GetKey(c.Workflow), c.ToJson()).ConfigureAwait(false);
            Overrides[c.Workflow] = c;
            return c;
        }

        /// <summary>
        /// Remove the admin override of a workflow (the embedded configuration is used again)
        /// </summary>
        /// <param name="workflow">The workflow name</param>
        /// <returns>True if there was an override</returns>
        public static async Task<bool> DeleteOverride(String workflow)
        {
            if (String.IsNullOrWhiteSpace(workflow))
                return false;
            workflow = workflow.Trim();
            await KeyValueStore.AllShared.DeleteAsync(GetKey(workflow)).ConfigureAwait(false);
            return Overrides.TryRemove(workflow, out var _);
        }

        /// <summary>
        /// The key of the override of a workflow in <see cref="KeyValueStore.AllShared"/>
        /// </summary>
        /// <param name="workflow">The workflow name</param>
        /// <returns>The key</returns>
        static String GetKey(String workflow)
        {
            var sb = new StringBuilder(KeyPrefix, KeyPrefix.Length + workflow.Length);
            foreach (var ch in workflow.ToLowerInvariant())
                sb.Append(Char.IsAsciiLetterOrDigit(ch) || (ch == '-') || (ch == '_') || (ch == '.') ? ch : '_');
            return sb.ToString();
        }

        /// <summary>
        /// Read the embedded configurations (the workflow name is the Workflow value of a file, else the file name)
        /// </summary>
        static IReadOnlyDictionary<String, ComfyWorkflowCaps> LoadEmbedded()
        {
            var d = new Dictionary<String, ComfyWorkflowCaps>(StringComparer.OrdinalIgnoreCase);
            var asm = typeof(ComfyWorkflowCapsStore).Assembly;
            foreach (var res in asm.GetManifestResourceNames())
            {
                if (!res.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                    continue;
                var name = res.EndsWith(".br", StringComparison.Ordinal) ? res.Substring(0, res.Length - 3) : res;
                if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var r = res;
                    var data = asm.GetUncompressedResourceData(ref r);
                    var c = ComfyWorkflowCaps.FromJson(data.Span);
                    if (c == null)
                        continue;
                    var wf = String.IsNullOrWhiteSpace(c.Workflow) ? name.Substring(ResourcePrefix.Length, name.Length - ResourcePrefix.Length - 5) : c.Workflow;
                    c = c.Clean(wf);
                    d[c.Workflow] = c;
                }
                catch
                {
                    //  A bad file is skipped (the workflow then has no limits)
                }
            }
            return d.Freeze();
        }

        /// <summary>
        /// Read the overrides of admins from <see cref="KeyValueStore.AllShared"/>
        /// </summary>
        static ConcurrentDictionary<String, ComfyWorkflowCaps> LoadOverrides()
        {
            var d = new ConcurrentDictionary<String, ComfyWorkflowCaps>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var store = KeyValueStore.AllShared;
                foreach (var key in store.FindKeys(KeyPrefix + "*").ToList())
                {
                    try
                    {
                        var json = store.TryGet<String>(key);
                        if (String.IsNullOrEmpty(json))
                            continue;
                        var c = ComfyWorkflowCaps.FromJson(Encoding.UTF8.GetBytes(json));
                        if (String.IsNullOrWhiteSpace(c?.Workflow))
                            continue;
                        c = c.Clean();
                        d[c.Workflow] = c;
                    }
                    catch
                    {
                        //  A bad override is skipped (the embedded configuration is used)
                    }
                }
            }
            catch
            {
                //  No store: no overrides
            }
            return d;
        }
    }
}
