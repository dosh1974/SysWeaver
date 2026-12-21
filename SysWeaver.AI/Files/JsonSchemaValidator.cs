using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// Validates json documents against a JSON schema (draft 2020-12 and draft 7 keywords). Add one to a chat, so that the json files the chat
    /// and its agents make are checked against it: <c>chat.AddValidator(JsonSchemaValidator.FromType&lt;Level&gt;(), "*.level.json")</c>.
    /// Comments and trailing commas are allowed, like the other json readers of SysWeaver; json that can't be read is reported once (an error).
    /// </summary>
    /// <remarks>
    /// Supported: boolean schemas, type (also "integer" and OpenAPI's nullable), enum, const, the number, string, array and object limits
    /// (minimum, maximum, exclusiveMinimum, exclusiveMaximum, multipleOf, minLength, maxLength, pattern, items, prefixItems, additionalItems,
    /// minItems, maxItems, uniqueItems, contains, minContains, maxContains, properties, required, additionalProperties, patternProperties,
    /// propertyNames, minProperties, maxProperties, dependentRequired, dependentSchemas, dependencies), allOf, anyOf, oneOf, not, if / then / else
    /// and $ref within the schema ("#", "#/$defs/x", "#/definitions/x", any json pointer). A format (date-time, date, time, email, uri, uuid,
    /// ipv4, ipv6) that doesn't match is a warning; every other problem is an error. Not supported: $ref to other documents, $dynamicRef,
    /// unevaluatedProperties and unevaluatedItems (ignored).
    /// </remarks>
    public sealed class JsonSchemaValidator : IValidator
    {
        /// <inheritdoc />
        public override string ToString() => Name;

        /// <summary>
        /// Create a validator from a JSON schema
        /// </summary>
        /// <param name="schema">The JSON schema (comments and trailing commas are allowed)</param>
        /// <param name="name">The name of the validator (shown with its problems), null for "Json schema"</param>
        /// <param name="extensions">The file extensions it checks (without the dot), null or empty for "json"</param>
        /// <exception cref="ArgumentException">The schema isn't json, or not an object or a boolean</exception>
        public JsonSchemaValidator(String schema, String name = null, params String[] extensions)
        {
            try
            {
                using var d = JsonDocument.Parse(schema ?? throw new ArgumentNullException(nameof(schema)), JsonTextFormat.ReadOptions);
                Root = d.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("The schema isn't json: " + ex.Message, nameof(schema), ex);
            }
            if ((Root.ValueKind != JsonValueKind.Object) && (Root.ValueKind != JsonValueKind.True) && (Root.ValueKind != JsonValueKind.False))
                throw new ArgumentException("A schema must be an object or a boolean", nameof(schema));
            Name = String.IsNullOrWhiteSpace(name) ? "Json schema" : name.Trim();
            Extensions = (extensions == null) || (extensions.Length <= 0) ? ["json"] : extensions.Select(x => x.Trim().TrimStart('.').ToLowerInvariant()).ToArray();
        }

        /// <summary>
        /// Create a validator from the JSON schema of a type (the schema the AI tools use for an argument of the type, <see cref="JsonSchema.GetString"/>)
        /// </summary>
        /// <param name="type">The type</param>
        /// <param name="name">The name of the validator, null for the type name</param>
        /// <param name="extensions">The file extensions it checks (without the dot), null or empty for "json"</param>
        /// <returns>The validator</returns>
        public static JsonSchemaValidator FromType(Type type, String name = null, params String[] extensions)
            => new JsonSchemaValidator(JsonSchema.GetString(type ?? throw new ArgumentNullException(nameof(type)), false), name ?? type.Name, extensions);

        /// <summary>
        /// Create a validator from the JSON schema of a type (see <see cref="FromType(Type, string, string[])"/>)
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="name">The name of the validator, null for the type name</param>
        /// <param name="extensions">The file extensions it checks (without the dot), null or empty for "json"</param>
        /// <returns>The validator</returns>
        public static JsonSchemaValidator FromType<T>(String name = null, params String[] extensions)
            => FromType(typeof(T), name, extensions);

        /// <inheritdoc />
        public String Name { get; }

        /// <inheritdoc />
        public IReadOnlyList<String> Extensions { get; }

        /// <summary>
        /// The schema
        /// </summary>
        readonly JsonElement Root;

        /// <summary>
        /// The most problems that are reported
        /// </summary>
        public const int MaxProblems = 50;

        /// <summary>
        /// The deepest nesting of schemas ($ref included) that is followed
        /// </summary>
        const int MaxDepth = 64;

        /// <inheritdoc />
        public ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            JsonDocument d;
            try
            {
                d = JsonDocument.Parse(text ?? "", JsonTextFormat.ReadOptions);
            }
            catch (JsonException)
            {
                //  (the json validator reports it with its position)
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>([ValidationProblem.Error(Name, "The text isn't json, it can't be checked against the schema")]);
            }
            using (d)
            {
                var ctx = new Context(Root, cancel);
                Check(ctx, d.RootElement, Root, "$", 0);
                if (ctx.Problems.Count <= 0)
                    return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>([]);
                var lines = JsonPositions.Of(text);
                var res = ctx.Problems.Take(MaxProblems).Select(p =>
                {
                    lines.TryGetValue(p.Path, out var pos);
                    var m = String.Concat(p.Path, ": ", p.Message);
                    return p.Warning ? ValidationProblem.Warning(Name, m, pos.Line, pos.Column) : ValidationProblem.Error(Name, m, pos.Line, pos.Column);
                }).ToList();
                if (ctx.Problems.Count > MaxProblems)
                    res.Add(ValidationProblem.Error(Name, "... and " + (ctx.Problems.Count - MaxProblems) + " more problems"));
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>(res);
            }
        }

        #region Checks

        sealed record Problem(String Path, String Message, bool Warning);

        sealed class Context
        {
            public Context(JsonElement root, CancellationToken cancel)
            {
                Root = root;
                Cancel = cancel;
            }

            public readonly JsonElement Root;
            public readonly CancellationToken Cancel;
            public List<Problem> Problems = new();
            public int Steps;

            /// <summary>
            /// Collect the problems of a sub check in a list of their own (anyOf, oneOf, not, if)
            /// </summary>
            public List<Problem> Try(Action check)
            {
                var keep = Problems;
                var mine = new List<Problem>();
                Problems = mine;
                try
                {
                    check();
                }
                finally
                {
                    Problems = keep;
                }
                return mine;
            }

            public void Add(String path, String message, bool warning = false) => Problems.Add(new Problem(path, message, warning));
        }

        static bool IsError(List<Problem> l) => l.Any(x => !x.Warning);

        static String Child(String path, String name) => JsonPositions.ChildPath(path, name);

        static String Item(String path, int index) => String.Concat(path, "[", index.ToString(CultureInfo.InvariantCulture), "]");

        static String Kind(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => IsInteger(v) ? "integer" : "number",
            JsonValueKind.True => "boolean",
            JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => "nothing",
        };

        static bool IsInteger(JsonElement v)
        {
            if (v.TryGetInt64(out _))
                return true;
            return v.TryGetDouble(out var d) && Double.IsFinite(d) && (Math.Floor(d) == d);
        }

        static bool IsType(JsonElement v, String t) => t switch
        {
            "object" => v.ValueKind == JsonValueKind.Object,
            "array" => v.ValueKind == JsonValueKind.Array,
            "string" => v.ValueKind == JsonValueKind.String,
            "number" => v.ValueKind == JsonValueKind.Number,
            "integer" => (v.ValueKind == JsonValueKind.Number) && IsInteger(v),
            "boolean" => (v.ValueKind == JsonValueKind.True) || (v.ValueKind == JsonValueKind.False),
            "null" => v.ValueKind == JsonValueKind.Null,
            _ => true,
        };

        static String Short(JsonElement v)
        {
            var s = v.GetRawText();
            return s.Length <= 60 ? s : s.Substring(0, 57) + "...";
        }

        /// <summary>
        /// Find the schema of a $ref (a json pointer in the root schema)
        /// </summary>
        static bool TryResolve(JsonElement root, String r, out JsonElement s)
        {
            s = root;
            if ((r == null) || !r.StartsWith('#'))
                return false;
            var p = Uri.UnescapeDataString(r.Substring(1));
            if (p.Length == 0)
                return true;
            if (!p.StartsWith('/'))
                return FindAnchor(root, p, out s);
            foreach (var raw in p.Substring(1).Split('/'))
            {
                var part = raw.Replace("~1", "/").Replace("~0", "~");
                if (s.ValueKind == JsonValueKind.Object)
                {
                    if (!s.TryGetProperty(part, out s))
                        return false;
                }
                else if ((s.ValueKind == JsonValueKind.Array) && Int32.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && (i < s.GetArrayLength()))
                {
                    s = s[i];
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Find a schema with "$anchor" (or a draft 7 "$id": "#name") of a name
        /// </summary>
        static bool FindAnchor(JsonElement s, String name, out JsonElement found)
        {
            found = default;
            if (s.ValueKind == JsonValueKind.Object)
            {
                if ((s.TryGetProperty("$anchor", out var a) && (a.ValueKind == JsonValueKind.String) && (a.GetString() == name))
                    || (s.TryGetProperty("$id", out var id) && (id.ValueKind == JsonValueKind.String) && (id.GetString() == "#" + name)))
                {
                    found = s;
                    return true;
                }
                foreach (var p in s.EnumerateObject())
                    if (FindAnchor(p.Value, name, out found))
                        return true;
            }
            else if (s.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in s.EnumerateArray())
                    if (FindAnchor(x, name, out found))
                        return true;
            }
            return false;
        }

        static readonly ConcurrentDictionary<String, Regex> Patterns = new(StringComparer.Ordinal);

        static Regex GetPattern(String p)
            => Patterns.GetOrAdd(p, x => new Regex(x, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

        static void Check(Context c, JsonElement v, JsonElement s, String path, int depth)
        {
            if ((++c.Steps & 1023) == 0)
                c.Cancel.ThrowIfCancellationRequested();
            if (s.ValueKind == JsonValueKind.True)
                return;
            if (s.ValueKind == JsonValueKind.False)
            {
                c.Add(path, "no value is allowed here");
                return;
            }
            if (s.ValueKind != JsonValueKind.Object)
                return;
            if (depth > MaxDepth)
            {
                c.Add(path, "the schema nests too deep (a $ref loop?), not checked further", true);
                return;
            }
            if (s.TryGetProperty("$ref", out var rf) && (rf.ValueKind == JsonValueKind.String))
            {
                var r = rf.GetString();
                if (TryResolve(c.Root, r, out var target))
                    Check(c, v, target, path, depth + 1);
                else
                    c.Add(path, "the schema's $ref " + JsonSerializer.Serialize(r) + " can't be found, not checked", true);
            }
            //  OpenAPI: "nullable": true allows null
            if ((v.ValueKind == JsonValueKind.Null) && s.TryGetProperty("nullable", out var nb) && (nb.ValueKind == JsonValueKind.True))
                return;
            if (s.TryGetProperty("type", out var type))
            {
                bool ok;
                String want;
                if (type.ValueKind == JsonValueKind.String)
                {
                    want = type.GetString();
                    ok = IsType(v, want);
                }
                else if (type.ValueKind == JsonValueKind.Array)
                {
                    var ts = type.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray();
                    want = String.Join(" or ", ts);
                    ok = (ts.Length == 0) || ts.Any(t => IsType(v, t));
                }
                else
                {
                    want = null;
                    ok = true;
                }
                if (!ok)
                {
                    c.Add(path, "expected " + want + ", found " + Kind(v));
                    //  (the other keywords of the type don't apply)
                    return;
                }
            }
            if (s.TryGetProperty("enum", out var en) && (en.ValueKind == JsonValueKind.Array))
            {
                if (!en.EnumerateArray().Any(x => JsonElement.DeepEquals(x, v)))
                {
                    var opts = String.Join(", ", en.EnumerateArray().Take(12).Select(Short));
                    c.Add(path, Short(v) + " isn't one of the allowed values: " + opts + (en.GetArrayLength() > 12 ? ", ..." : ""));
                }
            }
            if (s.TryGetProperty("const", out var cn) && !JsonElement.DeepEquals(cn, v))
                c.Add(path, "must be " + Short(cn));
            switch (v.ValueKind)
            {
                case JsonValueKind.Number:
                    CheckNumber(c, v, s, path);
                    break;
                case JsonValueKind.String:
                    CheckString(c, v, s, path);
                    break;
                case JsonValueKind.Array:
                    CheckArray(c, v, s, path, depth);
                    break;
                case JsonValueKind.Object:
                    CheckObject(c, v, s, path, depth);
                    break;
            }
            CheckCombinations(c, v, s, path, depth);
        }

        static bool TryNumber(JsonElement s, String name, out double d)
        {
            d = 0;
            return s.TryGetProperty(name, out var x) && (x.ValueKind == JsonValueKind.Number) && x.TryGetDouble(out d);
        }

        static String N(double d) => d.ToString("R", CultureInfo.InvariantCulture);

        static void CheckNumber(Context c, JsonElement v, JsonElement s, String path)
        {
            if (!v.TryGetDouble(out var d))
                return;
            //  Draft 4: exclusiveMinimum / exclusiveMaximum are booleans that change minimum / maximum
            var exMinBool = s.TryGetProperty("exclusiveMinimum", out var exm) && (exm.ValueKind == JsonValueKind.True);
            var exMaxBool = s.TryGetProperty("exclusiveMaximum", out var exx) && (exx.ValueKind == JsonValueKind.True);
            if (TryNumber(s, "minimum", out var min) && (exMinBool ? d <= min : d < min))
                c.Add(path, N(d) + " is less than the minimum " + N(min) + (exMinBool ? " (exclusive)" : ""));
            if (TryNumber(s, "maximum", out var max) && (exMaxBool ? d >= max : d > max))
                c.Add(path, N(d) + " is more than the maximum " + N(max) + (exMaxBool ? " (exclusive)" : ""));
            if (TryNumber(s, "exclusiveMinimum", out var emin) && (d <= emin))
                c.Add(path, N(d) + " must be more than " + N(emin));
            if (TryNumber(s, "exclusiveMaximum", out var emax) && (d >= emax))
                c.Add(path, N(d) + " must be less than " + N(emax));
            if (TryNumber(s, "multipleOf", out var mul) && (mul > 0))
            {
                bool ok;
                if (v.TryGetDecimal(out var dv) && s.GetProperty("multipleOf").TryGetDecimal(out var dm))
                    ok = (dv % dm) == 0;
                else
                {
                    var q = d / mul;
                    ok = Math.Abs(q - Math.Round(q)) < 1e-9;
                }
                if (!ok)
                    c.Add(path, N(d) + " isn't a multiple of " + N(mul));
            }
        }

        static void CheckString(Context c, JsonElement v, JsonElement s, String path)
        {
            var t = v.GetString() ?? "";
            int len = -1;
            int Length() => len >= 0 ? len : (len = t.EnumerateRunes().Count());
            if (TryNumber(s, "minLength", out var min) && (Length() < min))
                c.Add(path, "the text has " + Length() + " characters, at least " + N(min) + " are needed");
            if (TryNumber(s, "maxLength", out var max) && (Length() > max))
                c.Add(path, "the text has " + Length() + " characters, at most " + N(max) + " are allowed");
            if (s.TryGetProperty("pattern", out var pt) && (pt.ValueKind == JsonValueKind.String))
            {
                try
                {
                    if (!GetPattern(pt.GetString()).IsMatch(t))
                        c.Add(path, Short(v) + " doesn't match the pattern " + JsonSerializer.Serialize(pt.GetString()));
                }
                catch (ArgumentException)
                {
                    c.Add(path, "the schema's pattern " + JsonSerializer.Serialize(pt.GetString()) + " isn't a valid regular expression, not checked", true);
                }
                catch (RegexMatchTimeoutException)
                {
                    c.Add(path, "the pattern took too long, not checked", true);
                }
            }
            if (s.TryGetProperty("format", out var fm) && (fm.ValueKind == JsonValueKind.String))
            {
                var f = fm.GetString();
                if (!FormatOk(f, t))
                    c.Add(path, Short(v) + " isn't a valid " + f, true);
            }
        }

        static readonly Regex EmailRx = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        static readonly Regex TimeRx = new(@"^\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex DateRx = new(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static bool FormatOk(String format, String t)
        {
            switch (format)
            {
                case "date-time":
                    return (t.Length >= 19) && DateRx.IsMatch(t.Substring(0, 10)) && ((t[10] == 'T') || (t[10] == 't') || (t[10] == ' '))
                        && TimeRx.IsMatch(t.Substring(11)) && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
                case "date":
                    return DateRx.IsMatch(t) && DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
                case "time":
                    return TimeRx.IsMatch(t);
                case "email":
                    return EmailRx.IsMatch(t);
                case "uri":
                    return Uri.TryCreate(t, UriKind.Absolute, out _);
                case "uri-reference":
                    return Uri.TryCreate(t, UriKind.RelativeOrAbsolute, out _);
                case "uuid":
                    return (t.Length == 36) && Guid.TryParseExact(t, "D", out _);
                case "ipv4":
                    return IPAddress.TryParse(t, out var a4) && (a4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) && (t.Count(x => x == '.') == 3);
                case "ipv6":
                    return IPAddress.TryParse(t, out var a6) && (a6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
                default:
                    return true;
            }
        }

        static void CheckArray(Context c, JsonElement v, JsonElement s, String path, int depth)
        {
            var n = v.GetArrayLength();
            if (TryNumber(s, "minItems", out var min) && (n < min))
                c.Add(path, "the array has " + n + " items, at least " + N(min) + " are needed");
            if (TryNumber(s, "maxItems", out var max) && (n > max))
                c.Add(path, "the array has " + n + " items, at most " + N(max) + " are allowed");
            int first = 0;
            //  2020-12: prefixItems + items, draft 7: items as an array + additionalItems
            JsonElement rest = default;
            var hasRest = false;
            if (s.TryGetProperty("prefixItems", out var pre) && (pre.ValueKind == JsonValueKind.Array))
            {
                first = Math.Min(n, pre.GetArrayLength());
                for (int i = 0; i < first; ++i)
                    Check(c, v[i], pre[i], Item(path, i), depth + 1);
                if (s.TryGetProperty("items", out rest))
                    hasRest = true;
            }
            else if (s.TryGetProperty("items", out var items))
            {
                if (items.ValueKind == JsonValueKind.Array)
                {
                    first = Math.Min(n, items.GetArrayLength());
                    for (int i = 0; i < first; ++i)
                        Check(c, v[i], items[i], Item(path, i), depth + 1);
                    if (s.TryGetProperty("additionalItems", out rest))
                        hasRest = true;
                }
                else
                {
                    rest = items;
                    hasRest = true;
                }
            }
            if (hasRest)
            {
                if ((rest.ValueKind == JsonValueKind.False) && (n > first))
                    c.Add(path, "the array has " + n + " items, at most " + first + " are allowed");
                else
                    for (int i = first; i < n; ++i)
                        Check(c, v[i], rest, Item(path, i), depth + 1);
            }
            if (s.TryGetProperty("uniqueItems", out var u) && (u.ValueKind == JsonValueKind.True))
            {
                for (int i = 1; i < n; ++i)
                    for (int j = 0; j < i; ++j)
                        if (JsonElement.DeepEquals(v[i], v[j]))
                        {
                            c.Add(Item(path, i), "is the same as item " + j + " (the items must be unique)");
                            i = n;
                            break;
                        }
            }
            if (s.TryGetProperty("contains", out var contains))
            {
                int found = 0;
                for (int i = 0; i < n; ++i)
                    if (!IsError(c.Try(() => Check(c, v[i], contains, Item(path, i), depth + 1))))
                        ++found;
                var minC = TryNumber(s, "minContains", out var mc) ? mc : 1;
                if (found < minC)
                    c.Add(path, found + " items match the schema of contains, at least " + N(minC) + " must");
                if (TryNumber(s, "maxContains", out var xc) && (found > xc))
                    c.Add(path, found + " items match the schema of contains, at most " + N(xc) + " may");
            }
        }

        static void CheckObject(Context c, JsonElement v, JsonElement s, String path, int depth)
        {
            var names = v.EnumerateObject().Select(x => x.Name).ToList();
            if (TryNumber(s, "minProperties", out var min) && (names.Count < min))
                c.Add(path, "the object has " + names.Count + " properties, at least " + N(min) + " are needed");
            if (TryNumber(s, "maxProperties", out var max) && (names.Count > max))
                c.Add(path, "the object has " + names.Count + " properties, at most " + N(max) + " are allowed");
            if (s.TryGetProperty("required", out var req) && (req.ValueKind == JsonValueKind.Array))
            {
                var missing = req.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Where(x => !v.TryGetProperty(x, out _)).ToArray();
                if (missing.Length > 0)
                    c.Add(path, "the required " + (missing.Length == 1 ? "property " : "properties ") + String.Join(", ", missing.Select(x => JsonSerializer.Serialize(x))) + (missing.Length == 1 ? " is" : " are") + " missing");
            }
            var hasProps = s.TryGetProperty("properties", out var props) && (props.ValueKind == JsonValueKind.Object);
            var hasPat = s.TryGetProperty("patternProperties", out var pats) && (pats.ValueKind == JsonValueKind.Object);
            var hasAdd = s.TryGetProperty("additionalProperties", out var add);
            var extra = new List<String>();
            foreach (var p in v.EnumerateObject())
            {
                var cp = Child(path, p.Name);
                var matched = false;
                if (hasProps && props.TryGetProperty(p.Name, out var ps))
                {
                    matched = true;
                    Check(c, p.Value, ps, cp, depth + 1);
                }
                if (hasPat)
                {
                    foreach (var pp in pats.EnumerateObject())
                    {
                        bool m;
                        try
                        {
                            m = GetPattern(pp.Name).IsMatch(p.Name);
                        }
                        catch (Exception)
                        {
                            m = false;
                        }
                        if (m)
                        {
                            matched = true;
                            Check(c, p.Value, pp.Value, cp, depth + 1);
                        }
                    }
                }
                if (!matched && hasAdd)
                {
                    if (add.ValueKind == JsonValueKind.False)
                        extra.Add(p.Name);
                    else
                        Check(c, p.Value, add, cp, depth + 1);
                }
            }
            if (extra.Count > 0)
            {
                var allowed = hasProps ? String.Join(", ", props.EnumerateObject().Take(20).Select(x => x.Name)) : null;
                c.Add(path, (extra.Count == 1 ? "the property " : "the properties ") + String.Join(", ", extra.Select(x => JsonSerializer.Serialize(x))) + (extra.Count == 1 ? " isn't" : " aren't") + " allowed"
                    + (String.IsNullOrEmpty(allowed) ? "" : " (the properties are: " + allowed + ")"));
            }
            if (s.TryGetProperty("propertyNames", out var pn))
                foreach (var name in names)
                {
                    using var nd = JsonDocument.Parse(JsonSerializer.Serialize(name));
                    var el = nd.RootElement.Clone();
                    if (IsError(c.Try(() => Check(c, el, pn, path, depth + 1))))
                        c.Add(Child(path, name), "the property name isn't allowed by propertyNames");
                }
            void Requires(JsonElement deps)
            {
                foreach (var d in deps.EnumerateObject())
                {
                    if (!v.TryGetProperty(d.Name, out _))
                        continue;
                    if (d.Value.ValueKind == JsonValueKind.Array)
                    {
                        var missing = d.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).Where(x => !v.TryGetProperty(x, out _)).ToArray();
                        if (missing.Length > 0)
                            c.Add(path, "the property " + JsonSerializer.Serialize(d.Name) + " needs " + String.Join(", ", missing.Select(x => JsonSerializer.Serialize(x))));
                    }
                    else
                    {
                        Check(c, v, d.Value, path, depth + 1);
                    }
                }
            }
            if (s.TryGetProperty("dependentRequired", out var dr) && (dr.ValueKind == JsonValueKind.Object))
                Requires(dr);
            if (s.TryGetProperty("dependentSchemas", out var ds) && (ds.ValueKind == JsonValueKind.Object))
                Requires(ds);
            if (s.TryGetProperty("dependencies", out var dp) && (dp.ValueKind == JsonValueKind.Object))
                Requires(dp);
        }

        static void CheckCombinations(Context c, JsonElement v, JsonElement s, String path, int depth)
        {
            if (s.TryGetProperty("allOf", out var all) && (all.ValueKind == JsonValueKind.Array))
                foreach (var x in all.EnumerateArray())
                    Check(c, v, x, path, depth + 1);
            if (s.TryGetProperty("anyOf", out var any) && (any.ValueKind == JsonValueKind.Array))
            {
                var tries = any.EnumerateArray().Select(x => c.Try(() => Check(c, v, x, path, depth + 1))).ToList();
                var ok = tries.FindIndex(x => !IsError(x));
                if (ok < 0)
                    AddClosest(c, path, "doesn't match any of the " + tries.Count + " schemas of anyOf", tries);
                else
                    c.Problems.AddRange(tries[ok]);
            }
            if (s.TryGetProperty("oneOf", out var one) && (one.ValueKind == JsonValueKind.Array))
            {
                var tries = one.EnumerateArray().Select(x => c.Try(() => Check(c, v, x, path, depth + 1))).ToList();
                var oks = Enumerable.Range(0, tries.Count).Where(i => !IsError(tries[i])).ToArray();
                if (oks.Length == 0)
                    AddClosest(c, path, "doesn't match any of the " + tries.Count + " schemas of oneOf", tries);
                else if (oks.Length > 1)
                    c.Add(path, "matches " + oks.Length + " of the schemas of oneOf (number " + String.Join(", ", oks.Select(i => i + 1)) + "), exactly one must match");
                else
                    c.Problems.AddRange(tries[oks[0]]);
            }
            if (s.TryGetProperty("not", out var not))
            {
                if (!IsError(c.Try(() => Check(c, v, not, path, depth + 1))))
                    c.Add(path, "matches the schema of not, it must not");
            }
            if (s.TryGetProperty("if", out var iff))
            {
                var cond = !IsError(c.Try(() => Check(c, v, iff, path, depth + 1)));
                if (cond && s.TryGetProperty("then", out var then))
                    Check(c, v, then, path, depth + 1);
                if (!cond && s.TryGetProperty("else", out var els))
                    Check(c, v, els, path, depth + 1);
            }
        }

        /// <summary>
        /// Report that no schema matched, with the problems of the schema that came closest (the fewest errors)
        /// </summary>
        static void AddClosest(Context c, String path, String message, List<List<Problem>> tries)
        {
            var best = tries.Select((x, i) => (Errors: x.Count(p => !p.Warning), Index: i)).OrderBy(x => x.Errors).First();
            var first = tries[best.Index].FirstOrDefault(p => !p.Warning);
            c.Add(path, message + (first == null ? "" : "; the closest (number " + (best.Index + 1) + ") fails with: " + first.Path + ": " + first.Message));
        }

        #endregion//Checks
    }

    /// <summary>
    /// The positions of the values of a json text by their path ("$", "$.a", "$.list[2]", "$[\"a b\"]"), as <see cref="JsonSchemaValidator"/> names them
    /// </summary>
    static class JsonPositions
    {
        /// <summary>
        /// Get the line and column (1 based) of every value (and of the name of every property) of a json text
        /// </summary>
        /// <param name="text">The json (comments and trailing commas are allowed)</param>
        /// <returns>The positions by path, empty if the text can't be read</returns>
        public static Dictionary<String, (int Line, int Column)> Of(String text)
        {
            var res = new Dictionary<String, (int, int)>(StringComparer.Ordinal);
            var src = Encoding.UTF8.GetBytes(text ?? "");
            //  Line starts (byte offsets)
            var lines = new List<int> { 0 };
            for (int i = 0; i < src.Length; ++i)
                if (src[i] == (Byte)'\n')
                    lines.Add(i + 1);
            (int, int) Pos(long offset)
            {
                var i = lines.BinarySearch((int)offset);
                if (i < 0)
                    i = ~i - 1;
                var col = Encoding.UTF8.GetCharCount(src, lines[i], (int)offset - lines[i]) + 1;
                return (i + 1, col);
            }
            var r = new Utf8JsonReader(src, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 256 });
            //  The path of each open container and the index of its next item (-1 for an object)
            var stack = new Stack<(String Path, int Index)>();
            String pending = null;
            try
            {
                while (r.Read())
                {
                    String Here()
                    {
                        if (pending != null)
                        {
                            var p = pending;
                            pending = null;
                            return p;
                        }
                        if (stack.Count == 0)
                            return "$";
                        var (path, index) = stack.Pop();
                        stack.Push((path, index + 1));
                        return String.Concat(path, "[", index.ToString(CultureInfo.InvariantCulture), "]");
                    }
                    switch (r.TokenType)
                    {
                        case JsonTokenType.PropertyName:
                            {
                                var name = r.GetString();
                                var parent = stack.Peek().Path;
                                pending = ChildPath(parent, name);
                                res.TryAdd(pending, Pos(r.TokenStartIndex));
                                break;
                            }
                        case JsonTokenType.StartObject:
                        case JsonTokenType.StartArray:
                            {
                                var here = Here();
                                res.TryAdd(here, Pos(r.TokenStartIndex));
                                stack.Push((here, r.TokenType == JsonTokenType.StartArray ? 0 : -1));
                                break;
                            }
                        case JsonTokenType.EndObject:
                        case JsonTokenType.EndArray:
                            stack.Pop();
                            break;
                        default:
                            {
                                var here = Here();
                                res.TryAdd(here, Pos(r.TokenStartIndex));
                                break;
                            }
                    }
                }
            }
            catch (JsonException)
            {
            }
            return res;
        }

        /// <summary>
        /// The path of a property: "$.name", or "$[\"a b\"]" for a name that isn't an identifier
        /// </summary>
        internal static String ChildPath(String path, String name)
        {
            foreach (var c in name)
                if (!(Char.IsLetterOrDigit(c) || (c == '_') || (c == '$')))
                    return String.Concat(path, "[", JsonSerializer.Serialize(name), "]");
            return name.Length > 0 && !Char.IsDigit(name[0]) ? String.Concat(path, ".", name) : String.Concat(path, "[", JsonSerializer.Serialize(name), "]");
        }
    }
}
