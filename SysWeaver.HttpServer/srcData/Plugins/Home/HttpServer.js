/**
 * @file HttpServer.js - the "Web server" card of the home page (app/Home.html): a home card plugin (srcWeb/app/README.md
 * "Home card plugins"), embedded in SysWeaver.HttpServer, so every web server service supplies it.
 *
 * Card: the requests per second with a sparkline of the last minutes, the traffic, the sessions (and how many are signed in) and the cache
 * hit ratio, updated every 5 s; "Statistics" opens the HttpServer tab of the statistics page. The title, sizes, auth (the users who may read
 * the statistics, `Api/debug/StatsValues`) and the default visibility are in HttpServer.json.
 *
 * Globals defined: `swHomeCard_HttpServer`.
 */

/**
 * The card of the plugin (the rest of its definition is HttpServer.json).
 * @param {HomeCardContext} plugin - The context of the card (home.js homeLoadPlugins).
 * @returns {{Available: function(HomeCardContext): Promise<boolean>, Create: function(HomeCardContext): Promise<?HTMLElement>}} The card.
 */
function swHomeCard_HttpServer(plugin) {
    const sys = "HttpServer";
    return {
        Available: ctx => ctx.CanCall(ctx.Api("debug/StatsValues")),
        Create: async ctx => {
            const first = await ctx.Stats();
            if (!first || !first.some(s => s.System === sys))
                return null;
            const trend = ctx.Trend({ Label: _TF("Requests per second, the last minutes", "Accessible name of the sparkline of the web server card of the home page") });
            const facts = Sw.Facts({
                Card: false,
                Label: ctx.Title,
                Items: [
                    { Key: "rps", Label: _TF("Requests", "Label of the requests per second in the web server card of the home page"), Value: "" },
                    { Key: "traffic", Label: _TF("Traffic", "Label of the bytes per second in the web server card of the home page"), Value: "" },
                    { Key: "sessions", Label: _TF("Sessions", "Label of the number of sessions in the web server card of the home page"), Value: "" },
                    { Key: "cache", Label: _TF("Cache hits", "Label of the cache hit ratio in the web server card of the home page"), Value: "" },
                ],
            });
            const card = Sw.Card({
                Title: ctx.Title,
                Class: "HomeCard",
                Tools: [{
                    Text: _TF("Statistics", "Button of the web server card of the home page that opens the statistics page"),
                    Title: _TF("Open the web server statistics", "Tool tip of the statistics button of the web server card of the home page"),
                    Kind: "link",
                    OnClick: () => ctx.Navigate("../services/stats.html#" + sys),
                }],
                Body: [facts.E, trend.E],
            });
            /**
             * Show the latest values.
             * @param {Array<object>|null} s - The statistics.
             */
            const update = s => {
                if (!s)
                    return;
                const v = (name, missing) => Number(ctx.Stat(s, sys, name, missing)) || 0;
                const rps = v("Requests per second", 0);
                facts.Set("rps", _T("{0} /s", Sw.Format.Number(rps, rps < 10 ? 2 : 1), "A number of requests per second in the web server card of the home page. {0} is the number"));
                facts.Set("traffic", Sw.Format.ByteSpeed(v("Bytes per second", 0), 1));
                facts.Set("sessions", _T("{0} ({1} signed in)", Sw.Format.Number(v("Session.Current", 0), 0), Sw.Format.Number(v("Session.Authenticated", 0), 0),
                    "The sessions in the web server card of the home page. {0} is the number of sessions, {1} the number with a signed in user"));
                facts.Set("cache", Sw.Format.Number(v("Cache.Ratio", 0), 1) + " %");
                trend.Push(rps);
            };
            update(first);
            ctx.Every(5000, async c => update(await c.Stats()));
            return card;
        },
    };
}
