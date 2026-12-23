using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using SysWeaver.Auth;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    public partial class ServiceManager
    {
        /// <summary>
        /// The part of an embedded resource name that marks a web page plugin: "&lt;root namespace&gt;.data.Plugins.&lt;Kind&gt;.&lt;Name&gt;.js" (compressed: + ".br").
        /// The source files are srcData/Plugins/&lt;Kind&gt;/&lt;Name&gt;.js, compressed into data/ and embedded by the EmbedLocal target of the project;
        /// an optional &lt;Name&gt;.json next to it is the <see cref="PluginConfig"/> of the plugin. Kinds: <see cref="StatsPluginKind"/> (the tabs of the statistics page) and <see cref="HomeCardKind"/> (the cards of the home page).
        /// </summary>
        public const String PluginMarker = ".data.Plugins.";

        /// <summary>
        /// The plugin kind of the tabs of the statistics page: srcData/Plugins/Services/&lt;Name&gt;.js (see srcWeb/README.md "Statistics plugins").
        /// </summary>
        public const String StatsPluginKind = "Services";

        /// <summary>
        /// The prefix of the global function that a statistics page plugin defines: "swStatsPlugin_&lt;Name&gt;" (see srcWeb/README.md "Statistics plugins").
        /// </summary>
        public const String StatsPluginFunctionPrefix = "swStatsPlugin_";

        /// <summary>
        /// The plugin kind of the cards of the home page: srcData/Plugins/Home/&lt;Name&gt;.js (see SysWeaver.HttpServer/srcWeb/app/README.md "Home card plugins").
        /// </summary>
        public const String HomeCardKind = "Home";

        /// <summary>
        /// The prefix of the global function that a home card plugin defines: "swHomeCard_&lt;Name&gt;".
        /// </summary>
        public const String HomeCardFunctionPrefix = "swHomeCard_";

        /// <summary>
        /// A web page plugin found in an assembly of a registered service
        /// </summary>
        sealed class PluginEntry
        {
            /// <summary>
            /// The kind of the plugin (the folder below srcData/Plugins), ex: "Services" or "Home"
            /// </summary>
            public String Kind;

            /// <summary>
            /// The name of the plugin (the file name without ".js")
            /// </summary>
            public String Name;

            /// <summary>
            /// The assembly that contains the plugin
            /// </summary>
            public Assembly Assembly;

            /// <summary>
            /// The manifest resource name of the plugin
            /// </summary>
            public String Resource;

            /// <summary>
            /// The (uncompressed) script
            /// </summary>
            public ReadOnlyMemory<Byte> Script;

            /// <summary>
            /// The registration order, plugins with the same <see cref="PluginConfig.Order"/> are listed in this order
            /// </summary>
            public long Order;

            /// <summary>
            /// The configuration (&lt;Name&gt;.json, or the defaults)
            /// </summary>
            public PluginConfig Config;
        }

        /// <summary>
        /// The configuration of a web page plugin: srcData/Plugins/&lt;Kind&gt;/&lt;Name&gt;.json next to the script (optional, every value has a default)
        /// </summary>
        public sealed class PluginConfig
        {
            /// <summary>
            /// The name to show (the tab of the statistics page, the card title of the home page), null: the file name
            /// </summary>
            public String Title;

            /// <summary>
            /// One line about what the plugin shows (the Manage dialog of the home page, the tab tool tip of the statistics page)
            /// </summary>
            public String Desc;

            /// <summary>
            /// An icon name of the web ui icon set (Sw.Icon), ex: "speed"
            /// </summary>
            public String Icon;

            /// <summary>
            /// The tokens a user needs to get the plugin, comma separated, any one of them is enough (ex: "Ops,Admin");
            /// null: every user that may call the list api, "" or "*": any signed in user
            /// </summary>
            public String Auth;

            /// <summary>
            /// Home cards: shown by default (a new user, a card the user's layout doesn't list); false: hidden until the user shows it
            /// </summary>
            public bool Show = true;

            /// <summary>
            /// Home cards: the sizes the card supports in dashboard cells (widths MinW - MaxW, heights MinH - MaxH, powers of two from 1 to 16) and its
            /// default size W x H; null: <see cref="HomeCardSizeRange"/>'s defaults. A phone has two columns: a wider card is shown two columns wide there.
            /// </summary>
            public HomeCardSizeRange Size;

            /// <summary>
            /// The default place (lower first; the built-in home cards use 100 - 900), plugins with the same order are listed in the order they were found
            /// </summary>
            public int Order = 1000;
        }

        /// <summary>
        /// Read the configuration of a plugin (&lt;Name&gt;.json next to the script), the defaults if there is none
        /// </summary>
        /// <param name="asm">The assembly</param>
        /// <param name="res">The manifest resource name of the script</param>
        /// <param name="kind">The plugin kind</param>
        /// <param name="key">"Kind/Name" (messages)</param>
        /// <returns>The configuration</returns>
        PluginConfig ReadPluginConfig(Assembly asm, String res, String kind, String key)
        {
            var mi = res.LastIndexOf(".js", StringComparison.Ordinal);
            var cn = String.Concat(res.AsSpan(0, mi), ".json", res.AsSpan(mi + 3));
            PluginConfig c = null;
            if (asm.GetManifestResourceInfo(cn) != null)
            {
                try
                {
                    var data = asm.GetUncompressedResourceData(ref cn);
                    c = JsonSerializer.Deserialize<PluginConfig>(data.Span, DeSerOpt);
                }
                catch (Exception ex)
                {
                    AddMessage(MessageLevels.Warning, $"{Tag} The configuration of the web page plugin \"{key}\" of {asm.GetName().Name} is not valid json, using the defaults", ex);
                }
            }
            c ??= new PluginConfig();
            if (String.IsNullOrWhiteSpace(c.Title))
                c.Title = null;
            if (String.Equals(kind, HomeCardKind, StringComparison.OrdinalIgnoreCase))
            {
                if ((c.Size != null) && !c.Size.IsValid)
                {
                    AddMessage(MessageLevels.Warning, $"{Tag} The home card plugin \"{key}\" of {asm.GetName().Name} has sizes that are not valid (powers of two from 1 to {HomeCardSizeRange.MaxCells}, the smallest not above the largest, the default between them): using the default sizes");
                    c.Size = null;
                }
                c.Size ??= new HomeCardSizeRange();
            }
            return c;
        }

        /// <summary>
        /// The plugins by "Kind/Name" (case insensitive), the first assembly that supplies a name of a kind wins
        /// </summary>
        readonly ConcurrentDictionary<String, PluginEntry> PluginsByKey = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The assemblies that have been searched for plugins
        /// </summary>
        readonly ConcurrentDictionary<Assembly, Byte> PluginAssemblies = new();

        long PluginOrder;

        /// <summary>
        /// True if a plugin kind or name can be a part of a JavaScript identifier: letters, digits and '_' (1 to 64 chars)
        /// </summary>
        /// <param name="name">The name</param>
        static bool IsValidPluginName(ReadOnlySpan<Char> name)
        {
            var l = name.Length;
            if ((l <= 0) || (l > 64))
                return false;
            foreach (var c in name)
            {
                if (!(Char.IsAsciiLetterOrDigit(c) || (c == '_')))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Find the web page plugins of a registered instance: the assembly of its type and of every base type
        /// (ex: a Kestrel server derives from HttpServerBase, so the plugins of SysWeaver.HttpServer are found with it).
        /// </summary>
        /// <param name="instance">The instance that was registered</param>
        void AddPlugins(Object instance)
        {
            for (var t = instance.GetType(); (t != null) && (t != typeof(Object)); t = t.BaseType)
            {
                var asm = t.Assembly;
                if (!PluginAssemblies.TryAdd(asm, 0))
                    continue;
                if (asm.IsDynamic)
                    continue;
                String[] names;
                try
                {
                    names = asm.GetManifestResourceNames();
                }
                catch
                {
                    continue;
                }
                foreach (var res in names)
                    AddPlugin(asm, res);
            }
        }

        /// <summary>
        /// Add a plugin if the resource is one: "&lt;prefix&gt;.data.Plugins.&lt;Kind&gt;.&lt;Name&gt;.js" or "&lt;...&gt;.js.&lt;compression&gt;"
        /// </summary>
        /// <param name="asm">The assembly</param>
        /// <param name="res">The manifest resource name</param>
        void AddPlugin(Assembly asm, String res)
        {
            var mi = res.FastIndexOf(PluginMarker);
            if (mi < 0)
                return;
            var rest = res.AsSpan(mi + PluginMarker.Length);
            var ki = rest.IndexOf('.');
            if (ki <= 0)
                return;
            var kindSpan = rest.Slice(0, ki);
            rest = rest.Slice(ki + 1);
            var ji = rest.IndexOf(".js", StringComparison.Ordinal);
            if (ji < 0)
                return;
            //  "Name.js" or "Name.js.<compression>" (not "Name.json": the configuration, read with the script)
            var after = rest.Slice(ji + 3);
            if ((after.Length > 0) && (after[0] != '.'))
                return;
            var nameSpan = rest.Slice(0, ji);
            if (!(IsValidPluginName(kindSpan) && IsValidPluginName(nameSpan)))
            {
                AddMessage(MessageLevels.Warning, $"{Tag} Ignored the web page plugin \"{res}\" of {asm.GetName().Name}: the folder and the file name must only contain letters, digits and '_'");
                return;
            }
            var kind = kindSpan.ToString();
            var name = nameSpan.ToString();
            var key = String.Concat(kind, "/", name);
            if (PluginsByKey.TryGetValue(key, out var have))
            {
                if (have.Assembly != asm)
                    AddMessage(MessageLevels.Warning, $"{Tag} Ignored the web page plugin \"{key}\" of {asm.GetName().Name}: {have.Assembly.GetName().Name} has a plugin with the same folder and name");
                return;
            }
            ReadOnlyMemory<Byte> script;
            try
            {
                var rn = res;
                script = asm.GetUncompressedResourceData(ref rn);
            }
            catch (Exception ex)
            {
                AddMessage(MessageLevels.Warning, $"{Tag} Failed to read the web page plugin \"{res}\" of {asm.GetName().Name}", ex);
                return;
            }
            var e = new PluginEntry
            {
                Kind = kind,
                Name = name,
                Assembly = asm,
                Resource = res,
                Script = script,
                Order = Interlocked.Increment(ref PluginOrder),
                Config = ReadPluginConfig(asm, res, kind, key),
            };
            if (PluginsByKey.TryAdd(key, e))
                AddMessage(MessageLevels.Debug, $"{Tag} Found the web page plugin \"{key}\" in {asm.GetName().Name}");
        }

        /// <summary>
        /// A web page plugin of a running service
        /// </summary>
        public sealed class PluginInfo
        {
            /// <summary>
            /// The name of the plugin (the file name without ".js"), the end of the global function the script defines (ex: "swStatsPlugin_" + Name)
            /// </summary>
            public String Name;

            /// <summary>
            /// The name to show: the title of the plugin's configuration, else the name
            /// </summary>
            [AutoTranslate]
            [AutoTranslateContext("The name of a card of the home page or of a tab of the statistics page of a web application, keep it short")]
            public String Title;

            /// <summary>
            /// One line about what the plugin shows, null if none
            /// </summary>
            [AutoTranslate]
            [AutoTranslateContext("A description of a card of the home page or of a tab of the statistics page of a web application, named \"{0}\"", nameof(Title))]
            public String Desc;

            /// <summary>
            /// An icon name of the web ui icon set, null if none
            /// </summary>
            public String Icon;

            /// <summary>
            /// Home cards: shown by default (a new user, a card the user's layout doesn't list)
            /// </summary>
            public bool Show;

            /// <summary>
            /// Home cards: the sizes the card supports and its default size, null for other plugins
            /// </summary>
            public HomeCardSizeRange Size;

            /// <summary>
            /// The default place (lower first)
            /// </summary>
            public int Order;

            /// <summary>
            /// A tool tip: the services that supply the plugin (type and instance name) and the assembly
            /// </summary>
            public String Tip;

            /// <summary>
            /// The name of the assembly that contains the plugin
            /// </summary>
            public String Assembly;

            /// <summary>
            /// The running services whose assembly (or the assembly of a base type) contains the plugin: "Type name" or "Type name (instance name)"
            /// </summary>
            public String[] Services;

            /// <summary>
            /// The url of the script, relative to the "Api/" folder
            /// </summary>
            public String Script;
        }

        /// <summary>
        /// True if an assembly is the assembly of the type of an instance or of one of its base types
        /// </summary>
        static bool UsesAssembly(Object instance, Assembly asm)
        {
            for (var t = instance.GetType(); (t != null) && (t != typeof(Object)); t = t.BaseType)
            {
                if (t.Assembly == asm)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The running services that supply the plugins of an assembly: "Type name" or "Type name (instance name)"
        /// </summary>
        static String[] GetPluginServices(IEnumerable<KeyValuePair<Object, ServiceInfo>> instances, Assembly asm)
            => instances
                .Where(x => UsesAssembly(x.Key, asm))
                .Select(x =>
                {
                    var tn = x.Key.GetType().Name;
                    var n = x.Value.Name;
                    return String.IsNullOrEmpty(n) ? tn : String.Concat(tn, " (", n, ')');
                })
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        /// <summary>
        /// May the user of a request get a plugin (the auth of its configuration)?
        /// </summary>
        static bool MayGetPlugin(PluginEntry p, HttpServerRequest context)
        {
            var auth = p.Config?.Auth;
            return (auth == null) || (context?.Session?.Auth).IsValid(auth);
        }

        /// <summary>
        /// The plugins of a kind that belong to a running service and that the user may get, by their configured order, then in the order they were found
        /// </summary>
        /// <param name="kind">The kind, ex: "Services"</param>
        /// <param name="scriptApi">The api of the scripts (relative to "Api/"), ex: "debug/StatsPlugin.js"</param>
        /// <param name="context">The request (the user)</param>
        /// <returns>The plugins</returns>
        PluginInfo[] ListPlugins(String kind, String scriptApi, HttpServerRequest context)
        {
            var instances = Instances.OrderBy(x => x.Value.Order).ToList();
            var plugins = PluginsByKey.Values
                .Where(x => String.Equals(x.Kind, kind, StringComparison.OrdinalIgnoreCase) && MayGetPlugin(x, context))
                .OrderBy(x => x.Config.Order).ThenBy(x => x.Order).ToList();
            var res = new List<PluginInfo>(plugins.Count);
            var sb = new StringBuilder();
            foreach (var p in plugins)
            {
                var services = GetPluginServices(instances, p.Assembly);
                if (services.Length <= 0)
                    continue;
                var asmName = p.Assembly.GetName().Name;
                sb.Clear();
                sb.Append(services.Length == 1 ? "Service: " : "Services: ").AppendJoin(", ", services);
                sb.Append('\n').Append("Assembly: ").Append(asmName);
                var c = p.Config;
                res.Add(new PluginInfo
                {
                    Name = p.Name,
                    Title = c.Title ?? p.Name,
                    Desc = c.Desc,
                    Icon = c.Icon,
                    Show = c.Show,
                    Size = c.Size,
                    Order = c.Order,
                    Tip = sb.ToString(),
                    Assembly = asmName,
                    Services = services,
                    Script = String.Concat(scriptApi, "?", Uri.EscapeDataString(String.Concat("\"", p.Name, "\""))),
                });
            }
            return res.ToArray();
        }

        /// <summary>
        /// The script of a plugin
        /// </summary>
        /// <param name="kind">The kind, ex: "Services"</param>
        /// <param name="name">The name of the plugin</param>
        /// <param name="context">The request (the user)</param>
        /// <returns>The script, an empty script (a comment) if there is no such plugin or the user may not get it</returns>
        ReadOnlyMemory<Byte> GetPluginScript(String kind, String name, HttpServerRequest context)
        {
            if ((name != null) && PluginsByKey.TryGetValue(String.Concat(kind, "/", name), out var p) && MayGetPlugin(p, context))
                return p.Script;
            return EmptyScript;
        }

        static readonly ReadOnlyMemory<Byte> EmptyScript = Encoding.UTF8.GetBytes("// No such plugin\n");

        #region Statistics page

        /// <summary>
        /// The tabs of the statistics page that are supplied by plugins (srcData/Plugins/Services/&lt;Name&gt;.js files embedded in the assemblies of the registered services),
        /// by their configured order (see <see cref="PluginConfig"/>), only those the user may get.
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The plugins</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(5)]
        [WebApiRequestCache(5)]
        public PluginInfo[] StatsPlugins(HttpServerRequest context) => ListPlugins(StatsPluginKind, "debug/StatsPlugin.js", context);

        /// <summary>
        /// The script of a statistics page plugin (see <see cref="StatsPlugins"/>)
        /// </summary>
        /// <param name="name">The name of the plugin</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The script (an empty script if there is no such plugin or the user may not get it)</returns>
        [WebApi("debug/StatsPlugin.js")]
        [WebApiAuth(Roles.Ops)]
        [WebApiRaw("text/javascript")]
        [WebApiClientCache(60)]
        [WebApiRequestCache(60)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        public ReadOnlyMemory<Byte> StatsPlugin(String name, HttpServerRequest context) => GetPluginScript(StatsPluginKind, name, context);

        /// <summary>
        /// The current statistics of all systems and registered services (the values of <see cref="StatsTable"/> as a list), used by the plugins of the statistics page and the home page
        /// </summary>
        /// <returns>The statistics</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1, WebApiCaches.Globally)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        public Stats[] StatsValues() => GetStats().ToArray();

        #endregion//Statistics page

        #region Home page

        /// <summary>
        /// The cards of the home page that are supplied by plugins (srcData/Plugins/Home/&lt;Name&gt;.js files embedded in the assemblies of the registered services),
        /// by their configured order (see <see cref="PluginConfig"/>), only those the user may get (the auth of the configuration; a card may also check more itself).
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The plugins</returns>
        [WebApi]
        [WebApiAuth("")]
        [WebApiClientCache(5)]
        [WebApiRequestCache(5)]
        public PluginInfo[] HomeCardPlugins(HttpServerRequest context) => ListPlugins(HomeCardKind, "HomeCard.js", context);

        /// <summary>
        /// The script of a home card plugin (see <see cref="HomeCardPlugins"/>)
        /// </summary>
        /// <param name="name">The name of the plugin</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The script (an empty script if there is no such plugin or the user may not get it)</returns>
        [WebApi("HomeCard.js")]
        [WebApiAuth("")]
        [WebApiRaw("text/javascript")]
        [WebApiClientCache(60)]
        [WebApiRequestCache(60)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        public ReadOnlyMemory<Byte> HomeCardScript(String name, HttpServerRequest context) => GetPluginScript(HomeCardKind, name, context);

        /// <summary>
        /// The home page layout of a user: the order of the cards, the hidden cards and the chosen sizes
        /// </summary>
        public sealed class HomeLayout
        {
            /// <summary>
            /// The ids of the cards in the order the user placed them (cards that aren't listed keep their default place)
            /// </summary>
            public String[] Order;

            /// <summary>
            /// The ids of the cards the user hid
            /// </summary>
            public String[] Hidden;

            /// <summary>
            /// The sizes the user chose: "&lt;card id&gt;=&lt;columns&gt;x&lt;rows&gt;", each a power of two from 1 to 16 (cards that aren't listed have their default size)
            /// </summary>
            public String[] Sizes;
        }

        /// <summary>
        /// The most card ids of a list in a <see cref="HomeLayout"/>
        /// </summary>
        const int HomeLayoutMaxCards = 256;

        /// <summary>
        /// The longest card id of a <see cref="HomeLayout"/>
        /// </summary>
        const int HomeLayoutMaxIdLength = 128;

        /// <summary>
        /// The most entries of a list in a <see cref="HomeLayout"/> that are looked at (the rest is ignored)
        /// </summary>
        const int HomeLayoutMaxEntries = HomeLayoutMaxCards * 2;

        /// <summary>
        /// The longest "&lt;card id&gt;=&lt;size&gt;" entry of the sizes of a <see cref="HomeLayout"/>
        /// </summary>
        const int HomeLayoutMaxSizeLength = 160;

        /// <summary>
        /// The key of the home layout of a user in <see cref="KeyValueStore.UserApp"/> (a valid file name: user guids may contain ':')
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>The key, null when nobody is signed in</returns>
        static String HomeLayoutKey(HttpServerRequest context)
        {
            var user = context?.Session?.Auth?.Guid;
            if (String.IsNullOrEmpty(user))
                return null;
            return PathExt.SafeFilename(String.Concat("HomeLayout_", user));
        }

        /// <summary>
        /// The card ids of a layout list: the valid ids (<see cref="IsValidHomeCardId"/>) without duplicates, at most 256
        /// </summary>
        /// <param name="ids">The ids sent by the client</param>
        /// <returns>The ids to store</returns>
        static String[] CleanHomeLayoutIds(String[] ids)
        {
            if (ids == null)
                return [];
            var seen = new HashSet<String>(StringComparer.Ordinal);
            var res = new List<String>(Math.Min(ids.Length, HomeLayoutMaxCards));
            var looked = 0;
            foreach (var id in ids)
            {
                if (++looked > HomeLayoutMaxEntries)
                    break;
                if (!IsValidHomeCardId(id))
                    continue;
                if (!seen.Add(id))
                    continue;
                res.Add(id);
                if (res.Count >= HomeLayoutMaxCards)
                    break;
            }
            return res.ToArray();
        }

        /// <summary>
        /// True if a home card id is valid: letters, digits and "_.:-", at most 128 chars
        /// </summary>
        static bool IsValidHomeCardId(String id)
            => !String.IsNullOrEmpty(id) && (id.Length <= HomeLayoutMaxIdLength) && id.All(c => Char.IsAsciiLetterOrDigit(c) || (c == '_') || (c == '.') || (c == ':') || (c == '-'));

        /// <summary>
        /// The sizes of a layout: the valid "&lt;card id&gt;=&lt;columns&gt;x&lt;rows&gt;" entries, one per card, at most 256
        /// </summary>
        /// <param name="sizes">The sizes sent by the client</param>
        /// <returns>The sizes to store</returns>
        static String[] CleanHomeLayoutSizes(String[] sizes)
        {
            if (sizes == null)
                return [];
            var seen = new HashSet<String>(StringComparer.Ordinal);
            var res = new List<String>(Math.Min(sizes.Length, HomeLayoutMaxCards));
            var looked = 0;
            foreach (var x in sizes)
            {
                if (++looked > HomeLayoutMaxEntries)
                    break;
                if ((x == null) || (x.Length > HomeLayoutMaxSizeLength))
                    continue;
                var e = x.LastIndexOf('=');
                if (e <= 0)
                    continue;
                var id = x.Substring(0, e);
                var size = HomeCardSizeRange.CleanSize(x.Substring(e + 1));
                if ((size == null) || !IsValidHomeCardId(id) || !seen.Add(id))
                    continue;
                res.Add(String.Concat(id, "=", size));
                if (res.Count >= HomeLayoutMaxCards)
                    break;
            }
            return res.ToArray();
        }

        /// <summary>
        /// Get the home page layout of the signed in user (stored per application and user in <see cref="KeyValueStore.UserApp"/>)
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The layout, null when the user has no layout (the default layout)</returns>
        [WebApi]
        [WebApiAuth("")]
        public async Task<HomeLayout> GetHomeLayout(HttpServerRequest context)
        {
            var key = HomeLayoutKey(context);
            if (key == null)
                return null;
            return await KeyValueStore.UserApp.TryGetAsync<HomeLayout>(key).ConfigureAwait(false);
        }

        /// <summary>
        /// Set the home page layout of the signed in user (stored per application and user in <see cref="KeyValueStore.UserApp"/>)
        /// </summary>
        /// <param name="layout">The layout, null to go back to the default layout</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the layout was stored</returns>
        [WebApi]
        [WebApiAuth("")]
        public async Task<bool> SetHomeLayout(HomeLayout layout, HttpServerRequest context)
        {
            var key = HomeLayoutKey(context);
            if (key == null)
                return false;
            var store = KeyValueStore.UserApp;
            if (layout == null)
            {
                await store.DeleteAsync(key).ConfigureAwait(false);
                return true;
            }
            await store.SetAsync(key, new HomeLayout
            {
                Order = CleanHomeLayoutIds(layout.Order),
                Hidden = CleanHomeLayoutIds(layout.Hidden),
                Sizes = CleanHomeLayoutSizes(layout.Sizes),
            }).ConfigureAwait(false);
            return true;
        }

        #endregion//Home page

    }
}
