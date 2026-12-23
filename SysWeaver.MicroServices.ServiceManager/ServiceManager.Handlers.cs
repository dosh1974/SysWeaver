using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The debug tables of what is registered with the service manager: the handlers of file extensions, the web page plugins and the home cards
    /// </summary>
    [WebMenuPath(null, "Data/Handlers", "Handlers", "The registered handlers of file extensions, web page plugins and home cards", "IconEndPoints", 45)]
    public partial class ServiceManager
    {
        #region Handler tables

        /// <summary>
        /// A viewer or an editor page of a file extension, a row of <see cref="ExtensionViewersTable"/> and <see cref="ExtensionEditorsTable"/>
        /// </summary>
        [TableDataPrimaryKey(nameof(Extension))]
        [TableDataDefaultOrder(nameof(Extension))]
        public sealed class ExtensionPageRow
        {
            /// <summary>
            /// The file extension (without the leading dot)
            /// </summary>
            [TableDataFileExtension]
            public String Extension;

            /// <summary>
            /// File type icon
            /// </summary>
            [TableDataFileExtensionImage]
            public String I;

            /// <summary>
            /// The mime type of the file extension
            /// </summary>
            [TableDataMime]
            public String Mime;

            /// <summary>
            /// The name of the page that handles the extension
            /// </summary>
            public String Name;

            /// <summary>
            /// The url format of the page (from the site root): {0} is the read url, {1} the save url and {2} the delete url
            /// </summary>
            public String Url;
        }

        /// <summary>
        /// A format converter of a pair of file extensions, a row of <see cref="ExtensionConvertersTable"/>
        /// </summary>
        [TableDataPrimaryKey(nameof(From), nameof(To), nameof(Order))]
        [TableDataDefaultOrder(nameof(From), nameof(To), nameof(Order))]
        public sealed class ExtensionConverterRow
        {
            /// <summary>
            /// The file extension that is read (without the leading dot)
            /// </summary>
            [TableDataFileExtension]
            public String From;

            /// <summary>
            /// The file extension that is written (without the leading dot)
            /// </summary>
            [TableDataFileExtension]
            public String To;

            /// <summary>
            /// The name of the converter
            /// </summary>
            public String Name;

            /// <summary>
            /// True if this converter is used for the pair (the first one registered)
            /// </summary>
            public bool Used;

            /// <summary>
            /// The registration order of the converters of the pair (1 is the first)
            /// </summary>
            public int Order;

            /// <summary>
            /// The mime type of the file extension that is read
            /// </summary>
            [TableDataMime]
            public String FromMime;

            /// <summary>
            /// The mime type of the file extension that is written
            /// </summary>
            [TableDataMime]
            public String ToMime;

            /// <summary>
            /// The C# type of the converter
            /// </summary>
            public String Type;

            /// <summary>
            /// The assembly of the converter
            /// </summary>
            public String Assembly;
        }

        /// <summary>
        /// A validator or a beautifier of a file extension, a row of <see cref="ExtensionValidatorsTable"/> and <see cref="ExtensionBeautifiersTable"/>
        /// </summary>
        [TableDataPrimaryKey(nameof(Extension), nameof(Order))]
        [TableDataDefaultOrder(nameof(Extension), nameof(Order))]
        public sealed class ExtensionHandlerRow
        {
            /// <summary>
            /// The file extension (without the leading dot)
            /// </summary>
            [TableDataFileExtension]
            public String Extension;

            /// <summary>
            /// File type icon
            /// </summary>
            [TableDataFileExtensionImage]
            public String I;

            /// <summary>
            /// The mime type of the file extension
            /// </summary>
            [TableDataMime]
            public String Mime;

            /// <summary>
            /// The name of the handler
            /// </summary>
            public String Name;

            /// <summary>
            /// True if the handler is used: every validator of an extension is, but only the first beautifier registered
            /// </summary>
            public bool Used;

            /// <summary>
            /// The registration order of the handlers of the extension (1 is the first)
            /// </summary>
            public int Order;

            /// <summary>
            /// The C# type of the handler
            /// </summary>
            public String Type;

            /// <summary>
            /// The assembly of the handler
            /// </summary>
            public String Assembly;
        }

        /// <summary>
        /// A web page plugin, a row of <see cref="PluginsTable"/>
        /// </summary>
        [TableDataPrimaryKey(nameof(Kind), nameof(Name))]
        [TableDataDefaultOrder(nameof(Kind), nameof(Order), nameof(Name))]
        public sealed class PluginRow
        {
            /// <summary>
            /// The kind of the plugin: "Services" is a tab of the statistics page, "Home" a card of the home page
            /// </summary>
            public String Kind;

            /// <summary>
            /// The name of the plugin (the file name of its script)
            /// </summary>
            public String Name;

            /// <summary>
            /// The name that is shown
            /// </summary>
            public String Title;

            /// <summary>
            /// What the plugin shows
            /// </summary>
            [TableDataText(64)]
            public String Desc;

            /// <summary>
            /// The tokens a user needs to get the plugin, any one of them is enough
            /// </summary>
            [TableDataAuth]
            public String Auth;

            /// <summary>
            /// The default place (lower first)
            /// </summary>
            public int Order;

            /// <summary>
            /// True if a running service supplies the plugin (else it isn't shown)
            /// </summary>
            public bool Active;

            /// <summary>
            /// The running services that supply the plugin
            /// </summary>
            [TableDataTags]
            public String Services;

            /// <summary>
            /// The icon name
            /// </summary>
            public String Icon;

            /// <summary>
            /// The size of the script (uncompressed)
            /// </summary>
            [TableDataByteSize]
            public long ScriptSize;

            /// <summary>
            /// The assembly that contains the plugin
            /// </summary>
            public String Assembly;
        }

        /// <summary>
        /// A card of the home page, a row of <see cref="HomeCardsTable"/>
        /// </summary>
        [TableDataPrimaryKey(nameof(Source), nameof(Id))]
        [TableDataDefaultOrder(nameof(Source), nameof(Order), nameof(Title))]
        public sealed class HomeCardRow
        {
            /// <summary>
            /// Where the card comes from: "Plugin" (a service supplies it) or "Global" (a user added it for everyone)
            /// </summary>
            public String Source;

            /// <summary>
            /// The name of the plugin, or the id of the global card
            /// </summary>
            public String Id;

            /// <summary>
            /// The title of the card
            /// </summary>
            public String Title;

            /// <summary>
            /// What the card shows (a plugin), or the data urls that it shows (a global card)
            /// </summary>
            [TableDataText(64)]
            public String Desc;

            /// <summary>
            /// The kind of a global card (ex: a table or a chart)
            /// </summary>
            public String Kind;

            /// <summary>
            /// The tokens a user needs to get the card, any one of them is enough. A global card follows the auth of its data: "Same as the data".
            /// </summary>
            [TableDataAuth]
            public String Auth;

            /// <summary>
            /// True if the card is shown until the user hides it
            /// </summary>
            public bool Show;

            /// <summary>
            /// The default size in dashboard cells (columns x rows)
            /// </summary>
            public String Size;

            /// <summary>
            /// The smallest size in dashboard cells (columns x rows)
            /// </summary>
            public String MinSize;

            /// <summary>
            /// The largest size in dashboard cells (columns x rows)
            /// </summary>
            public String MaxSize;

            /// <summary>
            /// The default place of a plugin (lower first)
            /// </summary>
            public int Order;

            /// <summary>
            /// The assembly that contains the plugin
            /// </summary>
            public String Assembly;
        }

        /// <summary>
        /// The mime type of a file extension (lower case, without the dot), null if unknown
        /// </summary>
        static String GetExtensionMime(String ext)
            => MimeTypeMap.TryGetMimeType(ext, out var m, false) ? m.Item1 : null;

        /// <summary>
        /// The name of a page: its file name without the extension, ex: "mediaView/MediaView.html?link={0}" => "MediaView"
        /// </summary>
        static String GetPageName(String url)
        {
            if (String.IsNullOrEmpty(url))
                return url;
            var end = url.IndexOfAny(['?', '#']);
            var path = end < 0 ? url : url.Substring(0, end);
            var name = path.Substring(path.LastIndexOf('/') + 1);
            var dot = name.LastIndexOf('.');
            return dot > 0 ? name.Substring(0, dot) : name;
        }

        static IEnumerable<ExtensionPageRow> GetPageRows(IEnumerable<KeyValuePair<String, String>> pages)
            => pages.Select(x => new ExtensionPageRow
            {
                Extension = x.Key,
                I = x.Key,
                Mime = GetExtensionMime(x.Key),
                Name = GetPageName(x.Value),
                Url = x.Value,
            });

        static IEnumerable<ExtensionHandlerRow> GetHandlerRows<T>(IEnumerable<KeyValuePair<String, T[]>> handlers, Func<T, String> getName, bool allUsed) where T : class
            => handlers.SelectMany(x => x.Value.Select((h, i) =>
            {
                var type = h.GetType();
                return new ExtensionHandlerRow
                {
                    Extension = x.Key,
                    I = x.Key,
                    Mime = GetExtensionMime(x.Key),
                    Name = getName(h) ?? type.Name,
                    Used = allUsed || (i == 0),
                    Order = i + 1,
                    Type = type.FullName,
                    Assembly = type.Assembly.GetName().Name,
                };
            }));

        IEnumerable<ExtensionConverterRow> GetConverterRows()
            => ConvertersByPair.SelectMany(x =>
            {
                //  The key is "from>to"
                var sep = x.Key.IndexOf('>');
                var from = x.Key.Substring(0, sep);
                var to = x.Key.Substring(sep + 1);
                return x.Value.Select((c, i) =>
                {
                    var type = c.GetType();
                    return new ExtensionConverterRow
                    {
                        From = from,
                        To = to,
                        Name = c.Name ?? type.Name,
                        Used = i == 0,
                        Order = i + 1,
                        FromMime = GetExtensionMime(from),
                        ToMime = GetExtensionMime(to),
                        Type = type.FullName,
                        Assembly = type.Assembly.GetName().Name,
                    };
                });
            });

        /// <summary>
        /// The auth that a user needs to get a plugin: the one of its configuration, else the one of the api that lists its kind
        /// </summary>
        static String GetPluginAuth(PluginEntry p)
            => p.Config.Auth ?? (String.Equals(p.Kind, HomeCardKind, StringComparison.OrdinalIgnoreCase) ? "" : Roles.Ops);

        IEnumerable<PluginRow> GetPluginRows()
        {
            var instances = Instances.OrderBy(x => x.Value.Order).ToList();
            return PluginsByKey.Values.Select(p =>
            {
                var services = GetPluginServices(instances, p.Assembly);
                var c = p.Config;
                return new PluginRow
                {
                    Kind = p.Kind,
                    Name = p.Name,
                    Title = c.Title ?? p.Name,
                    Desc = c.Desc,
                    Auth = GetPluginAuth(p),
                    Order = c.Order,
                    Active = services.Length > 0,
                    Services = String.Join(", ", services),
                    Icon = c.Icon,
                    ScriptSize = p.Script.Length,
                    Assembly = p.Assembly.GetName().Name,
                };
            });
        }

        static String CardSize(int w, int h) => String.Concat(w.ToString(), "x", h.ToString());

        async Task<List<HomeCardRow>> GetHomeCardRows(HttpServerRequest context)
        {
            var res = new List<HomeCardRow>();
            var instances = Instances.ToList();
            foreach (var p in PluginsByKey.Values)
            {
                if (!String.Equals(p.Kind, HomeCardKind, StringComparison.OrdinalIgnoreCase) || (GetPluginServices(instances, p.Assembly).Length <= 0))
                    continue;
                var c = p.Config;
                var s = c.Size ?? new HomeCardSizeRange();
                res.Add(new HomeCardRow
                {
                    Source = "Plugin",
                    Id = p.Name,
                    Title = c.Title ?? p.Name,
                    Desc = c.Desc,
                    Auth = GetPluginAuth(p),
                    Show = c.Show,
                    Size = CardSize(s.W, s.H),
                    MinSize = CardSize(s.MinW, s.MinH),
                    MaxSize = CardSize(s.MaxW, s.MaxH),
                    Order = c.Order,
                    Assembly = p.Assembly.GetName().Name,
                });
            }
            foreach (var c in await GetGlobalCards().ConfigureAwait(false))
            {
                //  (as on the home page: only the cards whose data the user may read)
                if (!await MayReadCardData(c, context).ConfigureAwait(false))
                    continue;
                var s = c.Size ?? new HomeCardSizeRange();
                res.Add(new HomeCardRow
                {
                    Source = "Global",
                    Id = c.Id,
                    Title = c.Title,
                    Desc = String.Join('\n', c.Data),
                    Kind = c.Kind,
                    Auth = "Same as the data",
                    Show = true,
                    Size = CardSize(s.W, s.H),
                    MinSize = CardSize(s.MinW, s.MinH),
                    MaxSize = CardSize(s.MaxW, s.MaxH),
                });
            }
            return res;
        }

        /// <summary>
        /// The time in ms between the refreshes of the handler tables
        /// </summary>
        const int HandlerTableRefresh = 30000;

        /// <summary>
        /// The pages that show files, by file extension
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Extension viewers", "The pages that show files, by file extension", "IconTable", 1)]
        public TableData ExtensionViewersTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetPageRows(Viewers), "Extension viewers");

        /// <summary>
        /// The pages that edit files, by file extension
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Extension editors", "The pages that edit files, by file extension", "IconTable", 2)]
        public TableData ExtensionEditorsTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetPageRows(Editors), "Extension editors");

        /// <summary>
        /// The format converters, by the file extensions they read and write
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Extension converters", "The format converters, by the file extensions they read and write", "IconTable", 3)]
        public TableData ExtensionConvertersTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetConverterRows(), "Extension converters");

        /// <summary>
        /// The validators of texts, by file extension (all validators of an extension are used)
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Extension validators", "The validators of texts, by file extension", "IconTable", 4)]
        public TableData ExtensionValidatorsTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetHandlerRows(ValidatorsByExt, x => x.Name, true), "Extension validators");

        /// <summary>
        /// The beautifiers of texts, by file extension (the first beautifier of an extension is used)
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Extension beautifiers", "The beautifiers of texts, by file extension", "IconTable", 5)]
        public TableData ExtensionBeautifiersTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetHandlerRows(BeautifiersByExt, x => x.Name, false), "Extension beautifiers");

        /// <summary>
        /// The web page plugins found in the assemblies of the services: the tabs of the statistics page and the cards of the home page
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Plugins", "The web page plugins of the services: tabs of the statistics page and cards of the home page", "IconTable", 6)]
        public TableData PluginsTable(TableDataRequest r) => TableDataTools.Get(r, HandlerTableRefresh, GetPluginRows(), "Plugins");

        /// <summary>
        /// The cards that are added to the home page: the ones of the services (plugins) and the global cards whose data the user may read.
        /// The cards that users added for themselves and the cards that are built into the page aren't listed.
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.DevAdmin)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(5, WebApiCaches.PerSession)]
        [WebMenuTable(null, "Data/Handlers/{0}", "Home cards", "The cards that services and users (global cards) add to the home page", "IconTable", 7)]
        public async Task<TableData> HomeCardsTable(TableDataRequest r, HttpServerRequest context)
            => TableDataTools.Get(r, HandlerTableRefresh, await GetHomeCardRows(context).ConfigureAwait(false), "Home cards");

        #endregion//Handler tables
    }
}
