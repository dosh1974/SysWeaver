using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;

namespace SysWeaver.Net
{
    public abstract partial class HttpServerBase
    {

        #region Variables


        /// <summary>
        /// Static template variables: the "Key=Value" pairs from <see cref="HttpServerBaseParams.Variables"/> and the application colors ("Color.Background", "Color.Color", "Color.Acc1", "Color.Acc2")
        /// and the web client options ("Client.OptimizedSend": "true" / "false", see <see cref="HttpServerBaseParams.OptimizedSend"/>; "Client.StartPage" and
        /// "Client.AnonymousStartPage", see <see cref="HttpServerBaseParams.StartPage"/>).
        /// </summary>
        readonly IReadOnlyDictionary<String, String> TempVars;


        /// <summary>
        /// Check a start page of the shell (<see cref="HttpServerBaseParams.StartPage"/>, <see cref="HttpServerBaseParams.AnonymousStartPage"/>):
        /// a local url relative to the site root (no scheme, no "//", no leading "/" or "\"); anything else is ignored with a warning.
        /// </summary>
        /// <param name="msg">Where to warn</param>
        /// <param name="name">The name of the parameter</param>
        /// <param name="url">The url</param>
        /// <returns>The url, or "" for none</returns>
        static String LocalStartPage(IMessageHost msg, String name, String url)
        {
            url = url?.Trim();
            if (String.IsNullOrEmpty(url))
                return "";
            if (url[0] == '/' || url[0] == '\\' || url.IndexOf(':') >= 0 || url.AsSpan().IndexOfAny('<', '>', '"') >= 0)
            {
                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}{name} must be a local url relative to the site root (ex: \"mediaPlayer/index.html\"), found \"{url}\", the first main menu item is used!");
                return "";
            }
            return url;
        }


        /// <summary>
        /// Template variable groups, keyed by group name, a variable "Group.Name" is resolved by the group "Group" (ex: "${EnvInfo.AppName}").
        /// Services can add their own groups, the built-in groups are "Env" and "EnvInfo".
        /// </summary>
        public readonly ConcurrentDictionary<String, ITemplateVariableGroup> TempVarGroups = new(StringComparer.Ordinal);


        static readonly IReadOnlySet<String> DynamnicPrefix = ReadOnlyData.Set(StringComparer.Ordinal,
            "Session", "Server", "Request"
        );

        /// <summary>
        /// Check if a variable is dynamic (prefix "Session.", "Server.", "Request." or a dynamic variable group).
        /// </summary>
        /// <summary>
        /// The names of the per request (dynamic) variables, see <see cref="GetVars"/>
        /// </summary>
        static readonly IReadOnlySet<String> DynamicVarNames = ReadOnlyData.Set(StringComparer.Ordinal,
            "Server.UTC", "Request.Prefix", "Request.IP", "Session.Lang", "Session.User", "Session.UserName", "Session.Email", "Session.Domain", "Session.NickName"
        );

        /// <summary>
        /// Check if a name is a server defined template variable: a static variable, a per request variable (see <see cref="GetVars"/>) or a member of a variable group (ex: "EnvInfo.AppName").
        /// Templates only replace these, any other "${...}" token is kept as is.
        /// </summary>
        /// <param name="name">The variable name (without any transform prefix)</param>
        /// <returns>True if the name is a template variable</returns>
        public bool IsTemplateVariable(String name)
        {
            if (TempVars.ContainsKey(name) || DynamicVarNames.Contains(name))
                return true;
            var k = name.IndexOf('.');
            //  The groups use an ordinal comparer, look up the group name without allocating it
            return (k > 0) && TempVarGroups.GetAlternateLookup<ReadOnlySpan<Char>>().ContainsKey(name.AsSpan(0, k));
        }

        bool IsDynamic(String s)
        {
            var k = s.IndexOf('.');
            if (k < 0)
                return false;
            var key = s.Substring(0, k);
            if (DynamnicPrefix.Contains(key))
                return true;
            if (TempVarGroups.TryGetValue(key, out var tt))
                return tt.IsDynamic;
            return false;
        }

        /// <summary>
        /// Check if a template uses any dynamic variables (responses using it can't be cached globally).
        /// </summary>
        /// <param name="temp">The template</param>
        /// <returns>True if any variable is dynamic</returns>
        public bool IsDynamic(TextTemplate temp)
        {
            foreach (var x in temp.Vars)
            {
                if (IsDynamic(x))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Get the per request template variables.
        /// If <paramref name="isDynamic"/> is true, "Server.UTC", "Request.Prefix", "Request.IP", "Session.Lang" and (if a user is logged in) "Session.User", "Session.UserName", "Session.Email", "Session.Domain" and "Session.NickName" are added.
        /// Query string parameters are never used as template variables.
        /// </summary>
        /// <param name="isDynamic">True to include the dynamic variables</param>
        /// <param name="request">The request</param>
        /// <returns>A new dictionary</returns>
        /// <remarks>These variables take precedence over static variables and variable groups when a template is applied.
        /// Values are inserted as is unless the template uses an encoding modifier.
        /// "Server.UTC" is formatted as "yyyy-MM-dd HH:mm:ss" (24 hour clock, invariant culture).</remarks>
        public static Dictionary<String, String> GetVars(bool isDynamic, HttpServerRequest request)
        {
            if (!isDynamic)
                return new Dictionary<string, string>(StringComparer.Ordinal);
            var s = request.Session;
            var a = s.Auth;
            //  Created with room for all variables (no resize while adding them)
            var vars = new Dictionary<string, string>(a != null ? 9 : 4, StringComparer.Ordinal);
            vars["Server.UTC"] = GetUtcText();
            vars["Request.Prefix"] = request.Prefix;
            vars["Request.IP"] = request.GetIpAddress();
            vars["Session.Lang"] = s.Language ?? s.ClientLanguage ?? "en";
            if (a != null)
            {
                var un = a.Username;
                vars["Session.User"] = un;
                vars["Session.UserName"] = un;
                vars["Session.Email"] = a.Email;
                vars["Session.Domain"] = a.Domain;
                vars["Session.NickName"] = a.NickName;
            }
            return vars;
        }

        /// <summary>
        /// The same variables as <see cref="GetVars"/> (same names, values and order) in one small read only object instead of a new dictionary (used per request by the server)
        /// </summary>
        /// <param name="isDynamic">True to get the dynamic (request dependent) variables, else there are none</param>
        /// <param name="request">The request</param>
        /// <returns>The variables (read only)</returns>
        internal static IReadOnlyDictionary<String, String> GetRequestVars(bool isDynamic, HttpServerRequest request)
        {
            if (!isDynamic)
                return RequestVars.Empty;
            var s = request.Session;
            return new RequestVars(GetUtcText(), request.Prefix, request.GetIpAddress(), s.Language ?? s.ClientLanguage ?? "en", s.Auth);
        }

        /// <summary>
        /// The variables of <see cref="GetVars"/> as fields (see <see cref="GetRequestVars"/>)
        /// </summary>
        sealed class RequestVars : IReadOnlyDictionary<String, String>
        {
            public static readonly RequestVars Empty = new RequestVars();

            RequestVars()
            {
            }

            public RequestVars(String utc, String prefix, String ip, String lang, SysWeaver.Auth.Authorization a)
            {
                Utc = utc;
                Prefix = prefix;
                Ip = ip;
                Lang = lang;
                if (a != null)
                {
                    User = a.Username;
                    Email = a.Email;
                    Domain = a.Domain;
                    NickName = a.NickName;
                    Count = 9;
                }
                else
                {
                    Count = 4;
                }
            }

            readonly String Utc;
            readonly String Prefix;
            readonly String Ip;
            readonly String Lang;
            readonly String User;
            readonly String Email;
            readonly String Domain;
            readonly String NickName;

            public int Count { get; }

            /// <summary>
            /// The index of a name (the order of <see cref="GetVars"/>), -1 if not present
            /// </summary>
            int IndexOf(String key)
            {
                ArgumentNullException.ThrowIfNull(key);
                var i = key switch
                {
                    "Server.UTC" => 0,
                    "Request.Prefix" => 1,
                    "Request.IP" => 2,
                    "Session.Lang" => 3,
                    "Session.User" => 4,
                    "Session.UserName" => 5,
                    "Session.Email" => 6,
                    "Session.Domain" => 7,
                    "Session.NickName" => 8,
                    _ => -1,
                };
                return i < Count ? i : -1;
            }

            static readonly String[] Names = ["Server.UTC", "Request.Prefix", "Request.IP", "Session.Lang", "Session.User", "Session.UserName", "Session.Email", "Session.Domain", "Session.NickName"];

            String Get(int i) => i switch
            {
                0 => Utc,
                1 => Prefix,
                2 => Ip,
                3 => Lang,
                4 => User,
                5 => User,
                6 => Email,
                7 => Domain,
                _ => NickName,
            };

            public bool TryGetValue(String key, out String value)
            {
                var i = IndexOf(key);
                if (i < 0)
                {
                    value = null;
                    return false;
                }
                value = Get(i);
                return true;
            }

            public bool ContainsKey(String key) => IndexOf(key) >= 0;

            public String this[String key]
            {
                get
                {
                    var i = IndexOf(key);
                    if (i < 0)
                        throw new KeyNotFoundException(key);
                    return Get(i);
                }
            }

            public IEnumerable<String> Keys
            {
                get
                {
                    for (int i = 0; i < Count; ++i)
                        yield return Names[i];
                }
            }

            public IEnumerable<String> Values
            {
                get
                {
                    for (int i = 0; i < Count; ++i)
                        yield return Get(i);
                }
            }

            public IEnumerator<KeyValuePair<String, String>> GetEnumerator()
            {
                for (int i = 0; i < Count; ++i)
                    yield return new KeyValuePair<String, String>(Names[i], Get(i));
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// The "Server.UTC" text of a second
        /// </summary>
        sealed class UtcText
        {
            public UtcText(long second, String text)
            {
                Second = second;
                Text = text;
            }
            public readonly long Second;
            public readonly String Text;
        }

        static UtcText LastUtcText;

        /// <summary>
        /// DateTime.UtcNow as "yyyy-MM-dd HH:mm:ss" (invariant culture): the text has a resolution of a second, so it's formatted once per second (not per request)
        /// </summary>
        static String GetUtcText()
        {
            var sec = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;
            var l = Volatile.Read(ref LastUtcText);
            if ((l != null) && (l.Second == sec))
                return l.Text;
            var text = new DateTime(sec * TimeSpan.TicksPerSecond, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            Volatile.Write(ref LastUtcText, new UtcText(sec, text));
            return text;
        }




        /// <summary>
        /// Apply a template, variables are resolved from (in order): <paramref name="vars"/>, <paramref name="extra"/>, the static variables and the variable groups.
        /// Unknown variables resolve to null.
        /// </summary>
        /// <param name="template">The template</param>
        /// <param name="vars">The per request variables (see <see cref="GetVars"/>)</param>
        /// <param name="extra">Optional extra variables (translations), may be null</param>
        /// <returns>The UTF-8 encoded result</returns>
        public ReadOnlyMemory<Byte> ApplyTemplate(TextTemplate template, IReadOnlyDictionary<String, String> vars, IReadOnlyDictionary<String, String> extra)
        {
            using (TrackApplyTemplate.Track())
            {
                //  UTF-8 written from the template (no text string), a state instead of a closure
                return template.GetUtf8(new TemplateVarState(this, vars, extra), static (s, key) => s.Server.GetTemplateVar(s.Vars, s.Extra, key));
            }
        }

        /// <summary>
        /// <see cref="ApplyTemplate"/> into a buffer rented with <see cref="ArrayPoolStream.Rent(int)"/> (no new array per request), the same bytes.
        /// </summary>
        /// <param name="template">The template</param>
        /// <param name="vars">The per request variables (see <see cref="GetVars"/>)</param>
        /// <param name="extra">Optional extra variables (translations), may be null</param>
        /// <param name="rented">The rented buffer, the caller returns it with <see cref="ArrayPoolStream.Return(byte[])"/> when the result is no longer used</param>
        /// <returns>The UTF-8 encoded result (in <paramref name="rented"/>)</returns>
        internal ReadOnlyMemory<Byte> ApplyTemplateRented(TextTemplate template, IReadOnlyDictionary<String, String> vars, IReadOnlyDictionary<String, String> extra, out Byte[] rented)
        {
            using (TrackApplyTemplate.Track())
            {
                rented = template.GetUtf8Rented(new TemplateVarState(this, vars, extra), static (s, key) => s.Server.GetTemplateVar(s.Vars, s.Extra, key), out var length);
                return new ReadOnlyMemory<Byte>(rented, 0, length);
            }
        }

        readonly struct TemplateVarState
        {
            public TemplateVarState(HttpServerBase server, IReadOnlyDictionary<String, String> vars, IReadOnlyDictionary<String, String> extra)
            {
                Server = server;
                Vars = vars;
                Extra = extra;
            }
            public readonly HttpServerBase Server;
            public readonly IReadOnlyDictionary<String, String> Vars;
            public readonly IReadOnlyDictionary<String, String> Extra;
        }

        /// <summary>
        /// The value of a template variable (see <see cref="ApplyTemplate"/>), null if unknown
        /// </summary>
        String GetTemplateVar(IReadOnlyDictionary<String, String> vars, IReadOnlyDictionary<String, String> extra, String key)
        {
            if (vars.TryGetValue(key, out var v))
                return v;
            if (extra?.TryGetValue(key, out v) ?? false)
                return v;
            if (TempVars.TryGetValue(key, out v))
                return v;
            var i = key.IndexOf('.');
            if (i < 0)
                return null;
            if (!TempVarGroups.GetAlternateLookup<ReadOnlySpan<Char>>().TryGetValue(key.AsSpan(0, i), out var fn))
                return null;
            return fn.GetTemplateVariableValue(GetGroupVarName(key, i));
        }

        /// <summary>
        /// The member part of group variable names (ex: "EnvInfo.AppVersion" -> "AppVersion"): templates are applied per request and use the same names every time,
        /// so the part is kept instead of a new string per variable per request
        /// </summary>
        readonly ConcurrentDictionary<String, String> GroupVarNames = new(StringComparer.Ordinal);

        /// <summary>
        /// The max number of kept names in <see cref="GroupVarNames"/> (cleared when full, the names come from the templates so the number is small)
        /// </summary>
        const int MaxGroupVarNames = 4096;

        /// <summary>
        /// The member part of a group variable name
        /// </summary>
        /// <param name="key">The variable name</param>
        /// <param name="dot">The index of the first '.' in the name</param>
        /// <returns>The text after the dot</returns>
        String GetGroupVarName(String key, int dot)
        {
            var c = GroupVarNames;
            if (c.TryGetValue(key, out var name))
                return name;
            name = key.Substring(dot + 1);
            if (c.Count >= MaxGroupVarNames)
                c.Clear();
            c.TryAdd(key, name);
            return name;
        }

        IEnumerable<TemplateVariableValue> GetTemplateVars(HttpServerRequest request)
        {
            var seen = new HashSet<String>();
            var s = GetVars(false, request);
            foreach (var x in GetVars(true, request))
            {
                var k = x.Key;
                bool isDyn = !s.ContainsKey(k);
                if (seen.Add(k))
                    yield return new TemplateVariableValue(k, x.Value, isDyn);
            }
            foreach (var x in TempVars)
            {
                var k = x.Key;
                if (seen.Add(k))
                    yield return new TemplateVariableValue(k, x.Value);
            }
            foreach (var x in TempVarGroups)
            {
                var pre = x.Key + ".";
                var d = x.Value.IsDynamic;
                foreach (var y in x.Value.EnumTemplateVariableValues())
                {
                    var k = pre + y.Key;
                    if (seen.Add(k))
                        yield return new TemplateVariableValue(k, y.Value, d);
                }
            }
        }

        /// <summary>
        /// Get all template variables (with their values for the current request).
        /// </summary>
        /// <param name="r">Table parameters</param>
        /// <param name="request">The request</param>
        /// <returns>The table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Dev)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, MenuDevelopment + "/{0}", "Template variables", null, "IconTableTemplates", 5)]
        public TableData TemplateVariables(TableDataRequest r, HttpServerRequest request) => TableDataTools.Get(r, 1000, GetTemplateVars(request));


        #endregion//Variables


        /// <summary>
        /// Get the translations of a language template as variables (untranslated if there is no translator or the language is English).
        /// The result only depends on the language and is cached in <see cref="LanguageTemplate.LangVars"/>, so variables inside of the translations are NOT substituted here,
        /// that is done per request by <see cref="SubstituteTranslationVars"/> (else the values of the first request would be cached and shown to everyone).
        /// If a translation variable whose name starts with 'V' is only inserted html encoded in the template (ex: "${#Vr1}"), html encoding transforms of its inner variables are removed
        /// (ex: "Welcome ${#Session.NickName}" becomes "Welcome ${Session.NickName}"), so that the values aren't html encoded twice.
        /// </summary>
        /// <param name="language">The language to translate to</param>
        /// <param name="temp">The language template</param>
        /// <returns>The translation variables, null if the template has no texts</returns>
        async Task<IReadOnlyDictionary<String, String>> GetTranslationVars(String language, LanguageTemplate temp)
        {
            var v = temp.Vars;
            if (v == null)
                return null;
            var l = v.Count;
            if (l <= 0)
                return null;
            var r = new Dictionary<String, String>(l, StringComparer.Ordinal);
            var tr = Translator;
            var noTrans = (tr == null) || String.IsNullOrEmpty(language) || language.FastEquals("en");
            if (noTrans)
            {
                for (int i = 0; i < l; ++i)
                {
                    var d = v[i];
                    r.Add(d.VarName, d.Text);
                }
            }
            else
            {
                using var _ = TrackGetTranslationVars.Track();
                using var __ = TranslationVarsTrackers.Track(language);
                var trs = await v.ConvertAsync(async d => await tr.TranslateSafe(d.Text, language, "en", await AddVariableContext(d.Text, d.Context, language).ConfigureAwait(false)).ConfigureAwait(false)).ConfigureAwait(false);
                for (int i = 0; i < l; ++i)
                    r.Add(v[i].VarName, trs[i]);
            }
            var vv = r.ToList();
            for (int i = 0; i < l; ++ i)
            {
                var kv = vv[i];
                var key = kv.Key;
                if (key[0] != 'V')
                    continue;
                var nv = kv.Value;
                //  The variable is html encoded when it's inserted, so html encoding the inner variables would encode them twice
                if (HaveInnerHtmlEncodedVars(nv) && IsOnlyUsedHtmlEncoded(temp.Text, key))
                    r[key] = RemoveInnerHtmlEncoding(nv);
            }
            if (!noTrans)
            {
                r["EnvInfo.AppDescription"] = await tr.TranslateSafe(EnvInfo.AppDescription, language, "en", String.Concat("This is a description of the application named \"", EnvInfo.AppDisplayName, "\" and is displayed to the user"));
            }
            var frozen = r.Freeze();
            //  Most pages have no translation that uses other variables: the templates are made once here, so a request doesn't scan the translations for them
            var inner = GetInnerTemplates(frozen);
            if (inner.Length > 0)
                InnerTemplates.AddOrUpdate(frozen, inner);
            return frozen;
        }

        /// <summary>
        /// The templates of the translations (made by <see cref="GetTranslationVars"/>) that use other variables, there is no entry if there are none
        /// (<see cref="SubstituteTranslationVars"/> returns the translations as they are)
        /// </summary>
        readonly ConditionalWeakTable<IReadOnlyDictionary<String, String>, KeyValuePair<String, TextTemplate>[]> InnerTemplates = new();

        /// <summary>
        /// Create the templates of the translation variables whose name starts with 'V' (a text that contains other variables)
        /// </summary>
        KeyValuePair<String, TextTemplate>[] GetInnerTemplates(IReadOnlyDictionary<String, String> translations)
        {
            List<KeyValuePair<String, TextTemplate>> res = null;
            foreach (var kv in translations)
            {
                var key = kv.Key;
                var v = kv.Value;
                if ((key.Length <= 0) || (key[0] != 'V') || (v == null) || (v.IndexOf("${", StringComparison.Ordinal) < 0))
                    continue;
                var t = new TextTemplate(v, "${", "}", IsTemplateVariable);
                if (t.HaveVars)
                    (res ??= new()).Add(new(key, t));
            }
            return res?.ToArray() ?? [];
        }

        /// <summary>
        /// <see cref="GetTranslationVars"/> as a delegate, made once (a method group is a new delegate per call, it's used per templated request)
        /// </summary>
        Func<String, LanguageTemplate, Task<IReadOnlyDictionary<String, String>>> GetTranslationVarsFunc;

        Func<String, LanguageTemplate, Task<IReadOnlyDictionary<String, String>>> TranslationVarsFunc => GetTranslationVarsFunc ??= GetTranslationVars;

        /// <summary>
        /// Get the translations of a language template for a request: the variables inside of them are substituted, and the variables that depend on the language are added
        /// </summary>
        /// <param name="langTemplate">The language template</param>
        /// <param name="template">The template of the file, may be null</param>
        /// <param name="language">The language of the request</param>
        /// <param name="vars">The per request variables (see <see cref="GetVars"/>), may be null</param>
        /// <returns>The variables, may be null</returns>
        async ValueTask<IReadOnlyDictionary<String, String>> GetLangVars(LanguageTemplate langTemplate, TextTemplate template, String language, IReadOnlyDictionary<String, String> vars)
        {
            var translations = await langTemplate.LangVars.GetOrUpdateAsync(language, TranslationVarsFunc, langTemplate).ConfigureAwait(false);
            if (vars == null)
                return translations;
            IReadOnlyDictionary<String, String> langValues = null;
            if (template != null)
            {
                if (!LanguageKeys.TryGetValue(template, out var keys))
                {
                    var texts = (langTemplate.Vars ?? []).Where(x => x.VarName.StartsWith('V')).SelectMany(x => new TextTemplate(x.Text, "${", "}", IsTemplateVariable).Vars);
                    keys = GetLanguageKeys(template.Vars.Concat(texts));
                    LanguageKeys.AddOrUpdate(template, keys);
                }
                if (keys.Length > 0)
                    langValues = await GetLanguageValues(keys, language).ConfigureAwait(false);
            }
            return SubstituteTranslationVars(translations, vars, langValues);
        }

        /// <summary>
        /// The variables of a file (its template and the texts in it) that belong to groups with values per language
        /// </summary>
        readonly ConditionalWeakTable<TextTemplate, KeyValuePair<String, String[]>[]> LanguageKeys = new();

        /// <summary>
        /// Get the variables that belong to a <see cref="ILanguageTemplateVariableGroup"/>
        /// </summary>
        /// <param name="names">Variable names (without any transform)</param>
        /// <returns>The group names and the keys to get from each, empty if there are none</returns>
        KeyValuePair<String, String[]>[] GetLanguageKeys(IEnumerable<String> names)
            => names
                .Distinct(StringComparer.Ordinal)
                .Select(x => (Name: x, Dot: x.IndexOf('.')))
                .Where(x => x.Dot > 0)
                .GroupBy(x => x.Name.Substring(0, x.Dot), x => x.Name.Substring(x.Dot + 1), StringComparer.Ordinal)
                .Where(x => TempVarGroups.TryGetValue(x.Key, out var g) && (g is ILanguageTemplateVariableGroup))
                .Select(x => new KeyValuePair<String, String[]>(x.Key, x.ToArray()))
                .ToArray();

        /// <summary>
        /// Get the values in a language of the variables from <see cref="GetLanguageKeys"/>
        /// </summary>
        /// <returns>The values by variable name (ex: "Group.Name"), a missing variable uses the value of its group without a language</returns>
        async ValueTask<IReadOnlyDictionary<String, String>> GetLanguageValues(KeyValuePair<String, String[]>[] keys, String language)
        {
            //  (the same rule as GetTranslationVars: the texts are in English if they aren't translated)
            if ((Translator == null) || String.IsNullOrEmpty(language))
                language = "en";
            var res = new Dictionary<String, String>(StringComparer.Ordinal);
            foreach (var x in keys)
            {
                if (!TempVarGroups.TryGetValue(x.Key, out var g) || (g is not ILanguageTemplateVariableGroup lg))
                    continue;
                try
                {
                    foreach (var kv in await lg.GetTemplateVariableValues(language, x.Value).ConfigureAwait(false))
                    {
                        if (kv.Value != null)
                            res[String.Concat(x.Key, ".", kv.Key)] = kv.Value;
                    }
                }
                catch (Exception ex)
                {
                    //  The page is still served, with the values that don't depend on the language
                    LanguageValueExceptions.OnException(ex);
                }
            }
            return res;
        }

        readonly ExceptionTracker LanguageValueExceptions = new ExceptionTracker();

        /// <summary>
        /// Tell the translator about the variables of a text that have values per language: they are kept, and what they are replaced with (the sentence must fit it).
        /// </summary>
        /// <param name="text">The text to translate</param>
        /// <param name="context">The context of the text, may be null</param>
        /// <param name="language">The language that the text is translated to</param>
        /// <returns>The context, unchanged if the text has no such variables</returns>
        async ValueTask<String> AddVariableContext(String text, String context, String language)
        {
            if ((text == null) || (text.IndexOf("${", StringComparison.Ordinal) < 0))
                return context;
            var keys = GetLanguageKeys(new TextTemplate(text, "${", "}", IsTemplateVariable).Vars);
            if (keys.Length <= 0)
                return context;
            var values = await GetLanguageValues(keys, language).ConfigureAwait(false);
            var sb = new StringBuilder(context);
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append("The text has variables, written as ${Name}. Copy every variable to the translation exactly as it is written, with the ${ and the }: never translate, change, add or leave out a variable. They are replaced after the translation, so write the text to fit what replaces the variable (never write the replacement yourself):");
            //  (without transforms the names are the tokens as they are written)
            foreach (var token in new TextTemplate(text, "${", "}", false, false).Vars)
            {
                var written = String.Concat("${", token, "}");
                var t = new TextTemplate(written, "${", "}", IsTemplateVariable);
                if (!t.HaveVars || (GetLanguageKeys(t.Vars).Length <= 0))
                    continue;
                sb.Append("\n- ").Append(written).Append(" is replaced with \"")
                    .Append(t.Get(new TemplateVarState(this, RequestVars.Empty, values), static (s, key) => s.Server.GetTemplateVar(s.Vars, s.Extra, key))).Append('"');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Substitute the variables inside of the translation variables whose name starts with 'V' (ex: "Welcome ${Session.NickName}"), using the per request variables,
        /// the values in the language of the request, the static variables and the variable groups (as <see cref="ApplyTemplate"/>).
        /// </summary>
        /// <param name="translations">The (cached) translation variables, see <see cref="GetTranslationVars"/>, may be null</param>
        /// <param name="vars">The per request variables (see <see cref="GetVars"/>)</param>
        /// <param name="langValues">The variables that depend on the language, may be null</param>
        /// <returns><paramref name="translations"/> if there is nothing to substitute or add, else a new dictionary</returns>
        IReadOnlyDictionary<String, String> SubstituteTranslationVars(IReadOnlyDictionary<String, String> translations, IReadOnlyDictionary<String, String> vars, IReadOnlyDictionary<String, String> langValues)
        {
            if (translations == null)
                return langValues;
            InnerTemplates.TryGetValue(translations, out var inner);
            if ((inner == null) && (langValues == null))
                return translations;
            var r = new Dictionary<String, String>(translations, StringComparer.Ordinal);
            if (langValues != null)
            {
                foreach (var kv in langValues)
                    r[kv.Key] = kv.Value;
            }
            if (inner != null)
            {
                var state = new TemplateVarState(this, vars, langValues);
                foreach (var x in inner)
                    r[x.Key] = x.Value.Get(state, static (s, key) => s.Server.GetTemplateVar(s.Vars, s.Extra, key));
            }
            return r;
        }

        /// <summary>
        /// Check if any translation variable whose name starts with 'V' (a translated text that contains other variables) uses a dynamic variable (ex: "Welcome ${#Session.NickName}").
        /// A template using such a translation variable must be treated as dynamic (it's output depends on the request), even if the template text itself have no dynamic variables.
        /// </summary>
        /// <param name="temp">The language template, may be null</param>
        /// <returns>True if any translation variable uses a dynamic variable</returns>
        bool HaveDynamicTranslationVars(LanguageTemplate temp)
        {
            var v = temp?.Vars;
            if (v == null)
                return false;
            foreach (var d in v)
            {
                var name = d.VarName;
                if (String.IsNullOrEmpty(name) || (name[0] != 'V'))
                    continue;
                var text = d.Text;
                if ((text == null) || (text.IndexOf("${", StringComparison.Ordinal) < 0))
                    continue;
                if (IsDynamic(new TextTemplate(text, "${", "}", IsTemplateVariable)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Get the length of an html encoding transform prefix ("#" or "@", optionally preceded by one of "_", "^" or "~") at a position, 0 if none
        /// </summary>
        static int GetHtmlEncodingTransformLength(String text, int pos, out int encPos)
        {
            encPos = pos;
            var tl = text.Length;
            if (pos >= tl)
                return 0;
            var c = text[pos];
            if ((c == '_') || (c == '^') || (c == '~'))
            {
                ++encPos;
                if (encPos >= tl)
                    return 0;
                c = text[encPos];
            }
            if ((c != '#') && (c != '@'))
                return 0;
            return encPos - pos + 1;
        }

        /// <summary>
        /// Check if a text have any variables using an html encoding transform, ex: "${#Session.NickName}"
        /// </summary>
        static bool HaveInnerHtmlEncodedVars(String text)
        {
            if (text == null)
                return false;
            for (int p = text.IndexOf("${", StringComparison.Ordinal); p >= 0; p = text.IndexOf("${", p + 2, StringComparison.Ordinal))
            {
                if (GetHtmlEncodingTransformLength(text, p + 2, out _) > 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Remove the html encoding transforms of all variables in a text (case transforms are kept), ex: "Hi ${_#Name}" => "Hi ${_Name}"
        /// </summary>
        static String RemoveInnerHtmlEncoding(String text)
        {
            var sb = new StringBuilder(text.Length);
            int s = 0;
            for (int p = text.IndexOf("${", StringComparison.Ordinal); p >= 0; p = text.IndexOf("${", p + 2, StringComparison.Ordinal))
            {
                if (GetHtmlEncodingTransformLength(text, p + 2, out var encPos) <= 0)
                    continue;
                sb.Append(text, s, encPos - s);
                s = encPos + 1;
            }
            sb.Append(text, s, text.Length - s);
            return sb.ToString();
        }

        /// <summary>
        /// Check if all uses of a variable in a template text are html encoded ("${#Var}" or "${¤Var}", optionally with a case transform), and that it's used at least once
        /// </summary>
        static bool IsOnlyUsedHtmlEncoded(String templateText, String varName)
        {
            if (templateText == null)
                return false;
            var find = String.Concat(varName, "}");
            bool found = false;
            for (int p = templateText.IndexOf(find, StringComparison.Ordinal); p >= 0; p = templateText.IndexOf(find, p + 1, StringComparison.Ordinal))
            {
                var e = p - 1;
                if (e < 2)
                    return false;
                var c = templateText[e];
                if ((c != '#') && (c != '¤'))
                    return false;
                --e;
                c = templateText[e];
                if ((c == '_') || (c == '^') || (c == '~'))
                {
                    --e;
                    if (e < 1)
                        return false;
                }
                if ((templateText[e] != '{') || (templateText[e - 1] != '$'))
                    return false;
                found = true;
            }
            return found;
        }



    }


}
