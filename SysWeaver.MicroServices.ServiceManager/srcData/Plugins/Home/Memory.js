/**
 * @file Memory.js - the "Memory" tile of the home page (app/Home.html): a home card plugin (SysWeaver.HttpServer srcWeb/app/README.md
 * "Home card plugins"), embedded in the service manager, which reports the EnvInfo values (C# SysWeaver.EnvInfo.GetStats).
 *
 * Tile: the working set of the process (the physical memory mapped to it) with a sparkline of the last minutes, updated every 5 s; a click
 * opens the EnvInfo tab of the statistics page. The title, sizes (a 1x2 tile, 2x2 with a wider sparkline), auth (the users who may read the
 * statistics, `Api/debug/StatsValues`) and the default visibility (hidden until the user shows it) are in Memory.json.
 *
 * Globals defined: `swHomeCard_Memory`.
 */

/**
 * The card of the plugin (the rest of its definition is Memory.json).
 * @param {HomeCardContext} plugin - The context of the card (home.js homeLoadPlugins).
 * @returns {{Available: function(HomeCardContext): Promise<boolean>, Create: function(HomeCardContext): Promise<?HTMLElement>}} The card.
 */
function swHomeCard_Memory(plugin) {
    const sys = "EnvInfo";
    return {
        Available: ctx => ctx.CanCall(ctx.Api("debug/StatsValues")),
        Create: async ctx => {
            const first = await ctx.Stats();
            if (ctx.Stat(first, sys, "WorkingSet") === undefined)
                return null;
            const k = ctx.Kpi({
                Icon: "memory", Label: ctx.Title, Url: "../services/stats.html#" + sys,
                Title: _TF("The physical memory mapped to the service process. Open the environment statistics.", "Tool tip of the memory tile of the home page"),
            });
            const trend = ctx.Trend({ Label: _TF("Memory, the last minutes", "Accessible name of the sparkline of the memory tile of the home page") });
            k.E.append(trend.E);
            /**
             * Show the latest value.
             * @param {Array<object>|null} s - The statistics.
             */
            const update = s => {
                const ws = Number(ctx.Stat(s, sys, "WorkingSet", 0)) || 0;
                const parts = Sw.Format.Bytes(ws, 1).split(" ");
                k.Value.textContent = parts[0];
                k.Unit.textContent = parts.slice(1).join(" ");
                trend.Push(ws);
            };
            update(first);
            ctx.Every(5000, async c => {
                const s = await c.Stats();
                if (s)
                    update(s);
            });
            return k.E;
        },
    };
}
