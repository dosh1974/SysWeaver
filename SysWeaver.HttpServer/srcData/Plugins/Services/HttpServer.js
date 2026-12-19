/**
 * @file HttpServer.js - the "HttpServer" tab of the statistics page of the service manager (services/stats.html): the traffic,
 * sessions, cache and security of the web server.
 * A statistics plugin (SysWeaver.MicroServices.ServiceManager srcWeb/services/README.md "Statistics plugins"), found by the service
 * manager in this assembly because every web server derives from HttpServerBase (its values: C# HttpServerBase.GetStats, system "HttpServer").
 *
 * View:
 *  - KPI tiles with sparklines: requests per second, bytes per second, active sessions (signed in sessions and users as the sub line),
 *    cache hit ratio (a meter),
 *  - "Sessions": the session counters and requests whose client left,
 *  - "Traffic": the request rates, the cache and the requests that hit no end point,
 *  - "Security": the intrusion reports, the probe trap and the script policy reports,
 *  - "Failures": the exception trackers of the server (listener, handlers, requests, sign in ...) that counted failures.
 *
 * Globals defined: `swStatsPlugin_HttpServer`.
 */

/**
 * Build the web server view.
 * @param {StatsPluginContext} ctx - The page context (stats.js).
 * @returns {{Update: function(StatsPluginContext):void, Interval: number}} The view.
 */
function swStatsPlugin_HttpServer(ctx) {
    const sys = "HttpServer";

    /**
     * A KPI tile with a sparkline.
     * @param {string} label The label.
     * @param {string} icon The icon.
     * @param {string} title The tool tip.
     * @param {object} [meter] The meter options (Sw.Kpi Meter).
     * @returns {{Kpi: object, Trend: object}} The tile and its chart.
     */
    const tile = (label, icon, title, meter) => {
        const kpi = Sw.Kpi({ Label: label, Icon: icon, Title: title, Span: 3, Meter: meter });
        const trend = ctx.Trend({ Label: label });
        kpi.E.append(trend.E);
        return { Kpi: kpi, Trend: trend };
    };
    const requests = tile(_TF("Requests", "Label of the number of requests per second of the web server, in the statistics page"), "speed",
        _TF("Requests per second (a moving average).", "Tool tip of the requests tile of the statistics page"));
    const bytes = tile(_TF("Traffic", "Label of the number of bytes per second sent by the web server, in the statistics page"), "download",
        _TF("Bytes per second (a moving average).", "Tool tip of the traffic tile of the statistics page"));
    const sessions = tile(_TF("Sessions", "Label of the number of active sessions of the web server, in the statistics page"), "users",
        _TF("Active sessions right now.", "Tool tip of the sessions tile of the statistics page"));
    const cache = Sw.Kpi({
        Label: _TF("Cache hits", "Label of the share of requests that were answered from the cache, in the statistics page"), Icon: "db", Unit: "%",
        Title: _TF("How many of the requests that could use the cache were answered from it.", "Tool tip of the cache tile of the statistics page"),
        Span: 3, Meter: { Max: 100, Levels: false },
    });

    const sessionList = ctx.ValueList({
        Title: _TF("Sessions", "Title of the card with the session counters of the web server, in the statistics page"), Span: 6,
        Rows: c => c.List(sys, "Session.").concat(c.List(sys, "ClientGone")), Strip: "Session.",
    });
    const trafficList = ctx.ValueList({
        Title: _TF("Traffic", "Title of the card with the request rates and cache values of the web server, in the statistics page"), Span: 6,
        Rows: c => c.List(sys).filter(s => /per (second|request)$/.test(s.Name) || /^(Cache\.|NotFoundPage\.(Count|Time|Url)$|ExternalRootUri$)/.test(s.Name)),
    });
    const securityList = ctx.ValueList({
        Title: _TF("Security", "Title of the card with the intrusion, probe trap and script policy values of the web server, in the statistics page"), Span: 6,
        Rows: c => c.List(sys).filter(s => /^(Intrusion|ProbeTrap|Probe|Banned|ScriptPolicy)/.test(s.Name)),
        Empty: _TF("No intrusion reports, banned addresses or script policy reports.", "Shown in the security card of the statistics page when there is nothing to report"),
    });
    const failList = Sw.ListCard({
        Title: _TF("Failures", "Title of the card with the parts of the web server that counted failures (exceptions), in the statistics page"),
        Count: true, Span: 6,
        Empty: { Title: _TF("No failures", "Shown in the failures card of the statistics page when the web server counted no failure"), Icon: "check" },
    });

    ctx.Element.append(
        Sw.Grid({ Content: [requests.Kpi, bytes.Kpi, sessions.Kpi, cache] }).E,
        Sw.Grid({ Content: [trafficList.Card, sessionList.Card] }).E,
        Sw.Grid({ Content: [failList, securityList.Card] }).E);

    /** @param {StatsPluginContext} c */
    const update = c => {
        const rps = Number(c.Value(sys, "Requests per second", 0));
        requests.Kpi.Set({ Value: c.Number(rps, rps < 10 ? 2 : 1), Unit: "/s" });
        requests.Trend.Push(rps);

        const bps = Number(c.Value(sys, "Bytes per second", 0));
        const speed = Sw.Format.ByteSpeed(bps, 1).split(" ");
        bytes.Kpi.Set({ Value: speed[0], Unit: speed.slice(1).join(" ") });
        bytes.Trend.Push(bps);

        const cur = Number(c.Value(sys, "Session.Current", 0));
        sessions.Kpi.Set({
            Value: c.Number(cur),
            Sub: _T("{0} signed in, {1} users", c.Number(c.Value(sys, "Session.Authenticated", 0)), c.Number(c.Value(sys, "Session.Users", 0)),
                "Sub line of the sessions tile of the statistics page, {0} is the number of sessions with a signed in user, {1} the number of different users"),
        });
        sessions.Trend.Push(cur);

        const ratio = Number(c.Value(sys, "Cache.Ratio", 0));
        cache.Set({
            Value: c.Number(ratio, 1), MeterValue: ratio,
            Sub: _T("of {0} requests", c.Number(c.Value(sys, "Cache.Request", 0)), "Sub line of the cache tile of the statistics page, {0} is the number of requests that could use the cache"),
        });

        trafficList.Update(c);
        sessionList.Update(c);
        securityList.Update(c);
        failList.SetItems(c.Errors(sys).map(e => ({
            Key: e.Prefix,
            Text: e.Prefix,
            Status: { Text: c.Number(e.Count), Kind: "warning" },
            Meta: e.Time ? Sw.Format.Uptime(e.Time) : "",
            Title: [e.Time ? Sw.Format.TimeStamp(e.Time)[1] : "", e.Exception ? String(e.Exception).split("\n")[0] : ""].filter(x => x).join("\n"),
        })));
    };
    return { Update: update, Interval: 2000 };
}
