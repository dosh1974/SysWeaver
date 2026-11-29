using SysWeaver.Auth;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;
using SysWeaver.Net.IconModule;
using SysWeaver.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

[assembly: SysWeaver.ResourceOrder(-100)]

namespace SysWeaver.Net.ExploreModule
{

    /// <summary>
    /// A module that lets a developer explore the end points and content of the HTTP server, by adding "explore" at any level of the url.
    /// </summary>
    [WebMenuEmbedded(null, "Debug/Explore", "Explore", "explore", "Explore the HTTP server end points", "IconExplore", 1, "Debug,Dev,Ops")]
    [WebMenuEmbedded(null, "Debug/LogoDesign", "App theme", "explore/logo.html", "The icon, logo, banner and colours of this app, and previews of the ones other seeds give (copy a seed into AppInfo AppSeed to change them)", "IconLogo", 11, "Debug")]
    [WebMenuEmbedded(null, "Debug/Icons", "Icons", "explore/icons.html", "Shows all available icons ('icons/*.svg' files)", "IconImage", 10, "Debug,Dev")]
    [WebApiUrl("debug/explore")]
    public sealed class ExploreHttpServerModule : IHttpServerModule, IHttpRequestHandler, IPerfMonitored
    {
        /// <summary>
        /// Ignore, used internally
        /// </summary>
        public HttpServerRequest Redirected { get; set; }

        /// <inheritdoc/>
        public PerfMonitor PerfMon { get; private set; } = new PerfMonitor(nameof(ExploreHttpServerModule));

        const String Name = "explore";

        /// <summary>
        /// Create the module.
        /// </summary>
        /// <param name="dataModule">The static data module, supplies the default client cache duration.</param>
        /// <param name="iconModule">The icon module, used to show folder icons and previews.</param>
        /// <param name="p">Optional parameters, null to use the defaults.</param>
        public ExploreHttpServerModule(StaticDataHttpServerModule dataModule, IconHttpServerModule iconModule, ExploreHttpServerModuleParams p = null)
        {
            var pp = p ?? new ExploreHttpServerModuleParams();
            PerfMon.Enabled = pp.PerMon;
            var auth = pp.Auth;
            var t = GetType();
            var asm = t.Assembly;
            var bn = t.Namespace + ".data.";
            var mem = asm.GetUncompressedResourceData(bn + "index.html");
            var text = Encoding.UTF8.GetString(mem.Span);

            Auth = SysWeaver.Auth.Authorization.GetRequiredTokens(auth);
            ClientCacheDuration = pp.ClientCacheDuration ?? dataModule.ClientCacheDuration;
            Compression = HttpCompressionPriority.GetSupportedEncoders(pp.Compression);

            FolderIcon = WebUtility.HtmlEncode(iconModule.FolderName);
            Main = new TextTemplate(text, "$(", ")");
            PreviewThemeCss = new TextTemplate(Encoding.UTF8.GetString(asm.GetUncompressedResourceData(bn + "PreviewTheme.css").Span), "$(", ")");
            ToJson = (SerManager.Get("json") as ITextSerializer) ?? throw new NullReferenceException();
            Icons = iconModule;
        }

        /// <summary>
        /// A description of the module.
        /// </summary>
        /// <returns>A short description text.</returns>
        public override string ToString() => "Provides functionality to explore a web server, add \"" + Name + "\" at any level to explore the content";

        readonly ITextSerializer ToJson;
        readonly TextTemplate Main;
        readonly TextTemplate PreviewThemeCss;
        readonly String FolderIcon;
        readonly IconHttpServerModule Icons;


        /// <summary>
        /// Make json text safe to put inside an html script element: '&lt;', '&gt;' and '&amp;' become their json unicode escapes (backslash u003C,
        /// u003E and u0026; they only occur inside json strings, where the escapes are the same characters), so no value can end the script
        /// ("&lt;/script&gt;") or start a comment
        /// </summary>
        /// <param name="json">The json</param>
        /// <returns>The same json, script safe</returns>
        internal static String ScriptSafeJson(String json)
        {
            if (json.AsSpan().IndexOfAny('<', '>', '&') < 0)
                return json;
            return json.Replace("<", "\\u003C", StringComparison.Ordinal).Replace(">", "\\u003E", StringComparison.Ordinal).Replace("&", "\\u0026", StringComparison.Ordinal);
        }

        #region IHttpServerModule

        /// <inheritdoc/>
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            var l = context.LocalUrl;
            var key = Name;
            if (!l.FastEndsWith(key))
                return null;
            var kl = key.Length;
            var ll = l.Length - kl - 1;
            if ((ll >= 0) && (l[ll] != '/'))
                return null;
            return this;
        }
        /// <inheritdoc/>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(string root = null) => HttpServerTools.NoEndPoints;

        #endregion//IHttpServerModule

        #region IHttpRequestHandler

        /// <inheritdoc/>
        public HttpRequestData Get(HttpServerRequest request)
        {
            using (PerfMon.Track(nameof(GetAsync)))
            {
                var l = request.LocalUrl;
                l = l.Substring(0, l.Length - Name.Length);
                var ll = l.Length;
                List<ExploreItem> items = new List<ExploreItem>();
                foreach (var x in request.Server.EnumEndPoints(l))
                {
                    if (x == null)
                        continue;
                    var a = x.Auth;
                    var rcd = x.RequestCacheDuration;
                    items.Add(new ExploreItem
                    {
                        Name = x.Uri.Substring(ll),
                        Method = x.Method,
                        Type = x.Type,
                        ClientCacheDuration = x.ClientCacheDuration,
                        RequestCacheDuration = rcd < 0 ? -rcd : rcd,
                        PerSession = rcd < 0,
                        CompPreference = x.CompPreference,
                        PreCompressed = x.PreCompressed,
                        Auth = a == null ? null : String.Join(',', a),
                        Location = x.Location,
                        Size = x.Size,
                        LastModified = x.LastModified,
                        Mime = x.Mime,
                    });
                }
                var basePath = UrlHelper.ParentFolderRef(l.Count(x => x == '/'));
                var icons = Icons;
                var baseUrl = request.Url;
                var split = request.QueryStringStart;
                baseUrl = baseUrl.Substring(0, (split > 0 ? (split - 1) : baseUrl.Length) - Name.Length);
                var data = new ExploreData
                {
                    FolderSuffix = "/" + Name,
                    FolderIcon = basePath + icons.FolderName,
                    VirtualFolderIcon = basePath + icons.VirtualFolderName,
                    ApiIcon = basePath + icons.ApiFolderName,
                    IconBase = basePath + icons.BasePath,
                    ExtIconBase = basePath + icons.ExtPrefix,
                    MimeIconBase = basePath + icons.MimePrefix,
                    Items = items.ToArray(),
                    LocalUrl = l,
                    BaseUrl = baseUrl,
                };
                //  The json goes into an inline script: '<', '>' and '&' are escaped (the json serializer leaves them, and the url, the folder and the
                //  file names are in it: a "</script>" in any of them ended the script and ran the rest as html). The same values for the page.
                var s = ScriptSafeJson(ToJson.ToString(data));
                request.SetResMime(Mimes.HtmlText);
                var bn = basePath + Name + "/" + Name;
                Dictionary<String, String> vars = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                { "BASE", basePath },
                { "FOLDERICON", basePath + FolderIcon },
                { "STYLECSSFILE", basePath + "common/theme.css" },
                { "CSSFILE", bn + ".css" },
                { "JSFILE", bn + ".js" },
                { "COMMONJSFILE", basePath + "common/common.js" },
                { "TITLE", WebUtility.HtmlEncode(l.Length <= 0 ? "<ROOT>" : l) },
                { "DATA", s },
            };
                var txt = Main.Get(vars);
                return new HttpRequestData(Encoding.UTF8.GetBytes(txt));
            }
        }


        /// <inheritdoc/>
        public ValueTask<HttpRequestData> GetAsync(HttpServerRequest request)
        {
            throw new NotImplementedException();
        }

        /// <inheritdoc/>
        public int ClientCacheDuration { get; private set; } = 1;

        /// <inheritdoc/>
        public int RequestCacheDuration { get; private set; } = 15;

        /// <inheritdoc/>
        public HttpCompressionPriority Compression { get; private set; }

        /// <inheritdoc/>
        public ICompDecoder Decoder => null;

        /// <inheritdoc/>
        public IReadOnlyList<string> Auth { get; private set; }

        /// <inheritdoc/>
        public ValueTask<String> GetCacheKey(HttpServerRequest request) => TaskExt.NullStringValueTask;

        /// <inheritdoc/>
        public string GetEtag(out bool useAsync, HttpServerRequest request)
        {
            useAsync = false;
            return null;
        }


        #endregion//IHttpRequestHandler


        #region Tables

        /// <summary>
        /// Get information about all serializer formats known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCache(30)]
        [WebApiRequestCache(30)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, HttpServerBase.MenuData + "/{0}", "Serializers", null, "IconTableSerializer", 51)]
        public TableData SerializerTable(TableDataRequest r) => TableDataTools.Get(r, 30000, SerManager.All.Select(x => new SerData(x)));

        /// <summary>
        /// Get information about all compression formats known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCache(30)]
        [WebApiRequestCache(30)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, HttpServerBase.MenuData + "/{0}", "Compression formats", null, "IconTableCompression", 50)]
        public TableData CompressionTable(TableDataRequest r) => TableDataTools.Get(r, 30000, CompManager.All.Select(x => new CompData(x)));


        #endregion//Tables

        /// <summary>
        /// Get the current application seed
        /// </summary>
        /// <returns>The current application seed</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public int GetAppSeed() => EnvInfo.AppSeed;

        /// <summary>
        /// The four base colors of the application theme for some logo seeds (the colors an app with that AppSeed gets, as the generated logos).
        /// </summary>
        /// <param name="seeds">The seeds (at most 100)</param>
        /// <returns>The colors of each seed, in the same order</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public SeedColors[] GetSeedColors(int[] seeds)
            => (seeds ?? Array.Empty<int>()).Take(100).Select(x => new SeedColors(x, new HashColors(EnvInfo.AppName, x))).ToArray();

        /// <summary>
        /// The application theme for a logo seed, as a style sheet: the [data-theme="application"] colors an app with that AppSeed gets
        /// (from the embedded text template srcData/PreviewTheme.css).
        /// Used by the theme preview of the logo design page: "explore/themepreview.html?useTheme=application@../Api/debug/explore/PreviewTheme.css%3F123".
        /// </summary>
        /// <param name="seed">The seed</param>
        /// <returns>The style sheet (text/css)</returns>
        [WebApi("PreviewTheme.css")]
        [WebApiAuth(Roles.Debug)]
        [WebApiRaw("text/css")]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public ReadOnlyMemory<Byte> PreviewTheme(int seed)
        {
            var c = new SeedColors(seed, new HashColors(EnvInfo.AppName, seed));
            var vars = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                { "Seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                { "Background", c.Background },
                { "Main", c.Main },
                { "Acc1", c.Acc1 },
                { "Acc2", c.Acc2 },
            };
            return Encoding.UTF8.GetBytes(PreviewThemeCss.Get(vars));
        }

        /// <summary>
        /// The four base colors of the application theme of a seed (the "application" theme of common/theme.css, always "#rrggbb").
        /// </summary>
        public sealed class SeedColors
        {
            /// <summary>
            /// The colors of a seed.
            /// </summary>
            /// <param name="seed">The seed</param>
            /// <param name="c">The colors of the seed</param>
            public SeedColors(int seed, HashColors c)
            {
                Seed = seed;
                Background = c.Background;
                Main = c.Acc1;
                Acc1 = c.Acc3;
                Acc2 = c.Acc4;
            }

            /// <summary>
            /// The seed
            /// </summary>
            public int Seed;
            /// <summary>
            /// The background color (--ThemeBackground, HashColors.Background)
            /// </summary>
            public String Background;
            /// <summary>
            /// The main (text) color (--ThemeMain, HashColors.Acc1)
            /// </summary>
            public String Main;
            /// <summary>
            /// The first accent color (--ThemeAcc1, HashColors.Acc3)
            /// </summary>
            public String Acc1;
            /// <summary>
            /// The second accent color (--ThemeAcc2, HashColors.Acc4)
            /// </summary>
            public String Acc2;
        }


        /// <summary>
        /// Get all icons (icons/*.svg), used to visualize what icons we can use.
        /// </summary>
        /// <param name="r">Parameters for sorting and filtering</param>
        /// <param name="req"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.Dev)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic(WebApiCaches.Globally)]
        public IconInfo[] GetIcons(TableDataRequest r, HttpServerRequest req)
        {
            var path = String.IsNullOrEmpty(r?.Param) ? "icons/" : r.Param;
            if (!path.FastEndsWith("/"))
                path += "/";
            var server = req.Server;
            var icons = TableDataTools.SortAndFilter(r, server.EnumEndPoints(path)
                .Where(
                    x => x.Mime?.FastStartsWith("image/") ?? false)
                .Select(
                    x => new IconInfo(x))
                ).ToArray();
            return icons;
        }

        #region Data References

        /// <summary>
        /// Get table data from a table data reference.
        /// The returned rows are capped at <see cref="TableDataTools.DefaultMaxAllowedRows"/> (a request with no limit, or above the cap, gets the cap).
        /// </summary>
        /// <param name="request">The request parameters, must contain a table data reference in the Params</param>
        /// <param name="context"></param>
        /// <returns>The data contained is the table ref</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCache(5)]
        public TableData DataRefTable(TableDataRequest request, HttpServerRequest context)
        {
            var r = request.Param;
            if (String.IsNullOrEmpty(r))
                throw new Exception("Must specify a data table reference as the Param!");
            var td = context.GetTableData(r);
            if (td == null)
                throw new Exception("Unknown data table reference (expired?)");
            var data = td.Get();
            data = data.Filter(request, TableDataTools.DefaultMaxAllowedRows);
            return new TableData
            {
                Rows = data.Rows,
                RowCount = data.Rows.LongLength + Math.Max(0, request.Row),
                RefreshRate = td.TimeToLive * 900,
            }.HandleCc(request.Cc, data.Cols, data.Title);
        }

        /// <summary>
        /// Get a link to a page that displays an interactive table, showing the content of a table data reference
        /// </summary>
        /// <param name="dataRefId">The table data reference to explore</param>
        /// <returns>A link to a page</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        public String GetTableDataRefUrl(String dataRefId)
            => String.Concat("../explore/table.html?q=../Api/debug/explore/", nameof(DataRefTable), "&p=", Uri.EscapeDataString(dataRefId));

        
        sealed class DataRefRow
        {
            public DataRefRow(DataReference r, KeyValuePair<String, HttpSession> s)
            {
                Scope = r.Scope;
                Id = r.Id;
                TimeToLive = r.TimeToLive;
                Created = r.Created;
                Expires = r.Expires;
                UseCounter = r.UseCounter;
                Type = r.GetType().Name;
                var t = r as TableDataReference;
                var ss = s.Value;
                if (t != null)
                {
                    Show = ss == null ? r.Id : String.Join("@", r.Id, s.Key);
                    Columns = t.Get().Cols.Length;
                    Rows = t.Rows;
                }
                if (ss != null)
                {
                    SessionId = s.Key;
                    SessionUser = ss.Auth?.Username;
                }
            }
            /// <summary>
            /// Scope of the data reference
            /// </summary>
            public DataScopes Scope;

            /// <summary>
            /// Id of the data reference
            /// </summary>
            public String Id;

            /// <summary>
            /// Data life time (every time the data is requested it will be kept alive for this many seconds)
            /// </summary>
            public int TimeToLive;

            /// <summary>
            /// When the data expires
            /// </summary>
            public DateTime Created;

            /// <summary>
            /// When the data expires
            /// </summary>
            public DateTime Expires;

            /// <summary>
            /// Number of times this data was been used (after creation)
            /// </summary>
            public long UseCounter;

            /// <summary>
            /// Name of the data type
            /// </summary>
            public String Type;

            /// <summary>
            /// Table data may be shown
            /// </summary>
            [TableDataUrl("Show", "table.html?q=../Api/debug/explore/DataRefTable&p={0}", "Click to show the table data")]
            public String Show;

            /// <summary>
            /// Number of columns (if this is table)
            /// </summary>
            public int Columns;

            /// <summary>
            /// Number of rows (if this is table)
            /// </summary>
            public long Rows;

            /// <summary>
            /// The session that owns this data (if it's session data)
            /// </summary>
            public String SessionId;

            /// <summary>
            /// User name of the user logged in to the session (if it's session data)
            /// </summary>
            public String SessionUser;

        }

        /// <summary>
        /// A table with all data references.
        /// Data references is a way of working with tabular data witout actuall sending the data to clients (until finally requested).
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCache(4000)]
        [WebMenuTable(null, HttpServerBase.MenuDevelopment + "/{0}", "Data table references", null, null, 4)]
        public TableData DataTableReferencesTable(TableDataRequest request, HttpServerRequest context)
            => TableDataTools.Get(request, 5000, context.Server.AllDataReferences.Select(x => new DataRefRow(x.Item1, x.Item2)));


        #endregion//Data References


    }

    /// <summary>
    /// Information about an icon end point, as listed by the icon explorer page.
    /// </summary>
    public sealed class IconInfo
    {
        internal IconInfo(IHttpServerEndPoint e)
        {
            var loc = e.Uri;
            Url = loc;
            var ll = loc.LastIndexOf('/') + 1;
            loc = ll > 0 ? loc.Substring(ll, loc.Length - ll) : loc;
            Name = loc;
            Location = e.Location;
            LastModified = e.LastModified;
            Size = e.Size ?? -1;
        }
        /// <summary>
        /// Create an empty instance (used by serializers).
        /// </summary>
        public IconInfo()
        {
        }
        /// <summary>
        /// The name of the icon (the last part of the url).
        /// </summary>
        public String Name;
        /// <summary>
        /// The url of the icon.
        /// </summary>
        public String Url;
        /// <summary>
        /// The location (source) of the icon, see <see cref="IHttpServerEndPoint.Location"/>.
        /// </summary>
        public String Location;
        /// <summary>
        /// The size of the icon in bytes, -1 if unknown.
        /// </summary>
        public long Size;
        /// <summary>
        /// The time when the icon was last modified.
        /// </summary>
        public DateTime LastModified;
    }

}
