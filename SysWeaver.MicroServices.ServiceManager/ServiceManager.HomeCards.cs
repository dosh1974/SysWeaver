using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    public partial class ServiceManager
    {
        #region Custom home cards

        /// <summary>
        /// A card of the home page that a user made from a page (ex: "Add to home" on a table or a chart): the data it shows comes from data urls
        /// (the auth of those urls decides who gets the card), the page it opens is <see cref="Open"/>, the kind decides how it is drawn.
        /// </summary>
        public sealed class HomeCustomCard
        {
            /// <summary>
            /// The id of the card: "U.&lt;guid&gt;" for a card of the user, "G.&lt;guid&gt;" for a global card (every user that may read its data gets it)
            /// </summary>
            public String Id;

            /// <summary>
            /// How the card is drawn (the home page knows the kinds): "Table" (a table api) or "Chart" (a chart data url)
            /// </summary>
            public String Kind;

            /// <summary>
            /// The name of the card, typed by the user that made it
            /// </summary>
            [AutoTranslate(false)]
            [AutoTranslateDynLanguage(nameof(Language))]
            [AutoTranslateContext("The name of a card of the home page of a web application that a user made from a table or a chart, keep it short")]
            public String Title;

            /// <summary>
            /// The language the title is written in (the language of the user that made the card)
            /// </summary>
            public String Language;

            /// <summary>
            /// True for a global card (every user that may read its data gets it), false for a card of the user
            /// </summary>
            public bool Global;

            /// <summary>
            /// The urls of the data the card shows, relative to the site root (ex: "Api/debug/ProblemsTable"); a user gets the card only if
            /// the user may use every one of them
            /// </summary>
            public String[] Data;

            /// <summary>
            /// The page a click on the card opens, relative to the site root (ex: "explore/table.html?q=..."), with the filters, the order and
            /// the columns the card was made with
            /// </summary>
            public String Open;

            /// <summary>
            /// The configuration of the kind (json): what to show and how (ex: the table state and the hidden columns)
            /// </summary>
            public String Config;

            /// <summary>
            /// The sizes the card supports and its default size (null: the default sizes of its kind)
            /// </summary>
            public HomeCardSizeRange Size;

            /// <summary>
            /// When the card was made (UTC)
            /// </summary>
            public DateTime Created;

            /// <summary>
            /// True if the user that asked may delete the card (a card of the user; a global card only with the Admin or Debug role)
            /// </summary>
            public bool CanDelete;
        }

        /// <summary>
        /// A new custom card of the home page (<see cref="AddHomeCustomCard"/>)
        /// </summary>
        public sealed class HomeCustomCardRequest
        {
            /// <summary>
            /// How the card is drawn: "Table" or "Chart" (letters, digits and '_', at most 32 characters)
            /// </summary>
            public String Kind;

            /// <summary>
            /// The name of the card (1 to 80 characters)
            /// </summary>
            public String Title;

            /// <summary>
            /// True to make a global card: every user that may read its data gets it (only users with the Admin or Debug role)
            /// </summary>
            public bool Global;

            /// <summary>
            /// The urls of the data the card shows, relative to the site root (1 to 4, ex: "Api/debug/ProblemsTable"); the user must be allowed to use every one
            /// </summary>
            public String[] Data;

            /// <summary>
            /// The page a click on the card opens, relative to the site root (ex: "explore/table.html?q=...")
            /// </summary>
            public String Open;

            /// <summary>
            /// The configuration of the kind (json, at most 32 KB)
            /// </summary>
            public String Config;

            /// <summary>
            /// The sizes the card supports and its default size (null: the default sizes of its kind)
            /// </summary>
            public HomeCardSizeRange Size;
        }

        /// <summary>
        /// What the signed in user may do with custom home cards (<see cref="GetHomeCustomCardRights"/>)
        /// </summary>
        public sealed class HomeCustomCardRights
        {
            /// <summary>
            /// True if the user may add cards of the user's own
            /// </summary>
            public bool CanAdd;

            /// <summary>
            /// True if the user may add and delete global cards (the Admin or Debug role)
            /// </summary>
            public bool CanGlobal;

            /// <summary>
            /// The longest card name
            /// </summary>
            public int MaxTitle;
        }

        /// <summary>
        /// The most custom cards of a user, and the most global cards
        /// </summary>
        const int HomeCustomCardMax = 64;

        /// <summary>
        /// The longest name of a custom card
        /// </summary>
        const int HomeCustomCardMaxTitle = 80;

        /// <summary>
        /// The most data urls of a custom card
        /// </summary>
        const int HomeCustomCardMaxData = 4;

        /// <summary>
        /// The longest data url of a custom card
        /// </summary>
        const int HomeCustomCardMaxUrl = 4096;

        /// <summary>
        /// The longest page url of a custom card
        /// </summary>
        const int HomeCustomCardMaxOpen = 16384;

        /// <summary>
        /// The longest configuration of a custom card (chars)
        /// </summary>
        const int HomeCustomCardMaxConfig = 32768;

        /// <summary>
        /// The key of the global cards in <see cref="KeyValueStore.AllApp"/>
        /// </summary>
        const String HomeGlobalCardsKey = "HomeGlobalCards";

        /// <summary>
        /// Serializes the changes of the custom cards (the global list, and every user list)
        /// </summary>
        readonly SemaphoreSlim HomeCardsLock = new(1, 1);

        /// <summary>
        /// The global cards (loaded from <see cref="KeyValueStore.AllApp"/> on first use), replaced as a whole on a change
        /// </summary>
        HomeCustomCard[] HomeGlobalCards;

        /// <summary>
        /// The key of the custom cards of a user in <see cref="KeyValueStore.UserApp"/>
        /// </summary>
        /// <param name="context">The request</param>
        /// <returns>The key, null when nobody is signed in</returns>
        static String HomeUserCardsKey(HttpServerRequest context)
        {
            var user = context?.Session?.Auth?.Guid;
            if (String.IsNullOrEmpty(user))
                return null;
            return PathExt.SafeFilename(String.Concat("HomeCards_", user));
        }

        /// <summary>
        /// True if the user of a request may add and delete global cards (the Admin or Debug role)
        /// </summary>
        static bool MayEditGlobalCards(HttpServerRequest context) => context?.Session?.Auth?.IsValid(Roles.Admin) ?? false;

        /// <summary>
        /// The global cards (loaded once)
        /// </summary>
        async Task<HomeCustomCard[]> GetGlobalCards()
        {
            var g = HomeGlobalCards;
            if (g != null)
                return g;
            await HomeCardsLock.WaitAsync().ConfigureAwait(false);
            try
            {
                g = HomeGlobalCards;
                if (g == null)
                {
                    g = await KeyValueStore.AllApp.TryGetAsync<HomeCustomCard[]>(HomeGlobalCardsKey).ConfigureAwait(false) ?? [];
                    HomeGlobalCards = g;
                }
                return g;
            }
            finally
            {
                HomeCardsLock.Release();
            }
        }

        /// <summary>
        /// A url of a custom card relative to the site root: no scheme, host, leading slash, ".." part or encoded '.', '/' or '\' in the path
        /// </summary>
        static String CleanCardUrl(String url, int maxLength)
        {
            url = url?.Trim();
            if (String.IsNullOrEmpty(url) || (url.Length > maxLength))
                return null;
            if ((url[0] == '/') || (url[0] == '\\') || url.Contains("://", StringComparison.Ordinal) || url.StartsWith("//", StringComparison.Ordinal))
                return null;
            var qi = url.IndexOf('?');
            var path = qi < 0 ? url : url.Substring(0, qi);
            if (path.Contains("..", StringComparison.Ordinal) || path.Contains('\\') || path.Contains(':')
                || path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || path.Contains("%2f", StringComparison.OrdinalIgnoreCase) || path.Contains("%5c", StringComparison.OrdinalIgnoreCase))
                return null;
            foreach (var c in url)
            {
                if (Char.IsControl(c))
                    return null;
            }
            return url;
        }

        /// <summary>
        /// True if the user of a request may use every data url of a card (the auth of the handlers that serve them; a url no handler serves is refused)
        /// </summary>
        static async Task<bool> MayReadCardData(HomeCustomCard card, HttpServerRequest context)
        {
            var data = card.Data;
            if ((data == null) || (data.Length <= 0))
                return false;
            var server = context.Server;
            var session = context.Session;
            foreach (var url in data)
            {
                var a = await server.GetUrlAuth(context.Prefix + url).ConfigureAwait(false);
                if (!a.IsAllowed(session))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A copy of a card for a user (with <see cref="HomeCustomCard.CanDelete"/> for that user)
        /// </summary>
        static HomeCustomCard CardFor(HomeCustomCard c, bool canDelete) => new()
        {
            Id = c.Id,
            Kind = c.Kind,
            Title = c.Title,
            Language = c.Language,
            Global = c.Global,
            Data = c.Data,
            Open = c.Open,
            Config = c.Config,
            Size = c.Size,
            Created = c.Created,
            CanDelete = canDelete,
        };

        /// <summary>
        /// What the signed in user may do with custom home cards (add cards of the user's own, add and delete global cards)
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The rights</returns>
        [WebApi]
        [WebApiAuth("")]
        public HomeCustomCardRights GetHomeCustomCardRights(HttpServerRequest context) => new()
        {
            CanAdd = HomeUserCardsKey(context) != null,
            CanGlobal = MayEditGlobalCards(context),
            MaxTitle = HomeCustomCardMaxTitle,
        };

        /// <summary>
        /// The custom cards of the home page that the signed in user gets: the user's own cards and the global cards, only those whose data
        /// the user may read (the current auth of the data urls, so a card follows the auth of a service that changed)
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The cards, the user's own first, each in the order they were added</returns>
        [WebApi]
        [WebApiAuth("")]
        public async Task<HomeCustomCard[]> GetHomeCustomCards(HttpServerRequest context)
        {
            var key = HomeUserCardsKey(context);
            if (key == null)
                return [];
            var own = await KeyValueStore.UserApp.TryGetAsync<HomeCustomCard[]>(key).ConfigureAwait(false) ?? [];
            var global = await GetGlobalCards().ConfigureAwait(false);
            var canGlobal = MayEditGlobalCards(context);
            var res = new List<HomeCustomCard>(own.Length + global.Length);
            foreach (var c in own)
            {
                if (await MayReadCardData(c, context).ConfigureAwait(false))
                    res.Add(CardFor(c, true));
            }
            foreach (var c in global)
            {
                if (await MayReadCardData(c, context).ConfigureAwait(false))
                    res.Add(CardFor(c, canGlobal));
            }
            return res.ToArray();
        }

        /// <summary>
        /// Add a custom card to the home page: a card of the signed in user, or a global card that every user who may read its data gets
        /// (global cards need the Admin or Debug role). The user must be allowed to use every data url of the card.
        /// </summary>
        /// <param name="card">The card</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The card that was added</returns>
        [WebApi]
        [WebApiAuth("")]
        [WebApiAudit("Home")]
        public async Task<HomeCustomCard> AddHomeCustomCard(HomeCustomCardRequest card, HttpServerRequest context)
        {
            ArgumentNullException.ThrowIfNull(card);
            var key = HomeUserCardsKey(context);
            if (key == null)
                throw HttpResponseException.Refused("Sign in to add cards to the home page");
            if (card.Global && !MayEditGlobalCards(context))
                throw HttpResponseException.Refused("Only users with the Admin or Debug role may add global cards");
            var kind = card.Kind?.Trim();
            if (String.IsNullOrEmpty(kind) || (kind.Length > 32) || !kind.All(c => Char.IsAsciiLetterOrDigit(c) || (c == '_')))
                throw new HttpResponseException(400, "The kind of the card must be 1 to 32 letters, digits or '_'");
            var title = card.Title?.Trim();
            if (String.IsNullOrEmpty(title) || (title.Length > HomeCustomCardMaxTitle) || title.Any(Char.IsControl))
                throw new HttpResponseException(400, $"The name of the card must be 1 to {HomeCustomCardMaxTitle} characters (no line breaks)");
            var dataIn = card.Data ?? [];
            if ((dataIn.Length <= 0) || (dataIn.Length > HomeCustomCardMaxData))
                throw new HttpResponseException(400, $"A card needs 1 to {HomeCustomCardMaxData} data urls");
            var data = new String[dataIn.Length];
            for (int i = 0; i < data.Length; ++i)
                data[i] = CleanCardUrl(dataIn[i], HomeCustomCardMaxUrl) ?? throw new HttpResponseException(400, "A data url must be a url of this site relative to its root (ex: \"Api/debug/ProblemsTable\")");
            var open = CleanCardUrl(card.Open, HomeCustomCardMaxOpen) ?? throw new HttpResponseException(400, "The page url must be a url of this site relative to its root (ex: \"explore/table.html?q=...\")");
            var config = card.Config;
            if (config != null)
            {
                if (config.Length > HomeCustomCardMaxConfig)
                    throw new HttpResponseException(400, $"The configuration of the card is longer than {HomeCustomCardMaxConfig} characters");
                try
                {
                    using var _ = JsonDocument.Parse(config);
                }
                catch (JsonException)
                {
                    throw new HttpResponseException(400, "The configuration of the card is not valid json");
                }
            }
            var size = card.Size?.Clone();
            if ((size != null) && !size.IsValid)
                throw new HttpResponseException(400, $"The sizes of the card must be powers of two from 1 to {HomeCardSizeRange.MaxCells} (1, 2, 4, 8 or 16), the smallest not above the largest and the default between them");
            var c = new HomeCustomCard
            {
                Id = String.Concat(card.Global ? "G." : "U.", Guid.NewGuid().ToString("N")),
                Kind = kind,
                Title = title,
                Language = context.Language,
                Global = card.Global,
                Data = data,
                Open = open,
                Config = config,
                Size = size,
                Created = DateTime.UtcNow,
            };
            if (!await MayReadCardData(c, context).ConfigureAwait(false))
                throw HttpResponseException.Refused("A data url of the card doesn't exist or you may not use it");
            await HomeCardsLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (card.Global)
                {
                    var g = HomeGlobalCards ?? await KeyValueStore.AllApp.TryGetAsync<HomeCustomCard[]>(HomeGlobalCardsKey).ConfigureAwait(false) ?? [];
                    if (g.Length >= HomeCustomCardMax)
                        throw HttpResponseException.Refused($"There are already {HomeCustomCardMax} global cards, delete one first");
                    var n = g.Append(c).ToArray();
                    await KeyValueStore.AllApp.SetAsync(HomeGlobalCardsKey, n).ConfigureAwait(false);
                    HomeGlobalCards = n;
                }
                else
                {
                    var store = KeyValueStore.UserApp;
                    var own = await store.TryGetAsync<HomeCustomCard[]>(key).ConfigureAwait(false) ?? [];
                    if (own.Length >= HomeCustomCardMax)
                        throw HttpResponseException.Refused($"You already have {HomeCustomCardMax} cards of your own, delete one first");
                    await store.SetAsync(key, own.Append(c).ToArray()).ConfigureAwait(false);
                }
            }
            finally
            {
                HomeCardsLock.Release();
            }
            return CardFor(c, true);
        }

        /// <summary>
        /// Delete a custom card of the home page: a card of the signed in user, or a global card (needs the Admin or Debug role; it goes for every user)
        /// </summary>
        /// <param name="id">The id of the card</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the card was deleted, false if there is no such card</returns>
        [WebApi]
        [WebApiAuth("")]
        [WebApiAudit("Home")]
        public async Task<bool> DeleteHomeCustomCard(String id, HttpServerRequest context)
        {
            var key = HomeUserCardsKey(context);
            if ((key == null) || String.IsNullOrEmpty(id))
                return false;
            var global = id.StartsWith("G.", StringComparison.Ordinal);
            if (global && !MayEditGlobalCards(context))
                throw HttpResponseException.Refused("Only users with the Admin or Debug role may delete global cards");
            await HomeCardsLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (global)
                {
                    var g = HomeGlobalCards ?? await KeyValueStore.AllApp.TryGetAsync<HomeCustomCard[]>(HomeGlobalCardsKey).ConfigureAwait(false) ?? [];
                    var n = g.Where(x => !String.Equals(x.Id, id, StringComparison.Ordinal)).ToArray();
                    if (n.Length == g.Length)
                        return false;
                    await KeyValueStore.AllApp.SetAsync(HomeGlobalCardsKey, n).ConfigureAwait(false);
                    HomeGlobalCards = n;
                    return true;
                }
                var store = KeyValueStore.UserApp;
                var own = await store.TryGetAsync<HomeCustomCard[]>(key).ConfigureAwait(false) ?? [];
                var left = own.Where(x => !String.Equals(x.Id, id, StringComparison.Ordinal)).ToArray();
                if (left.Length == own.Length)
                    return false;
                if (left.Length > 0)
                    await store.SetAsync(key, left).ConfigureAwait(false);
                else
                    await store.DeleteAsync(key).ConfigureAwait(false);
                return true;
            }
            finally
            {
                HomeCardsLock.Release();
            }
        }

        #endregion//Custom home cards
    }
}
