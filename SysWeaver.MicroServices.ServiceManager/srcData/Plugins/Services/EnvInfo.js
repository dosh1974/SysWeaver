/**
 * @file EnvInfo.js - the "EnvInfo" tab of the statistics page (services/stats.html): the environment of the process.
 * A statistics plugin (srcWeb/services/README.md "Statistics plugins"), embedded by the service manager, which reports the
 * EnvInfo values (C# SysWeaver.EnvInfo.GetStats).
 *
 * View: a facts strip (application, executable, machine, operating system, platform, cpu, 64-bit process, started), the KPI
 * tiles "Uptime" and "Working set" (with a sparkline of the working set) and every EnvInfo value as a list.
 *
 * Globals defined: `swStatsPlugin_EnvInfo`.
 */

/**
 * Build the EnvInfo view.
 * @param {StatsPluginContext} ctx - The page context (stats.js).
 * @returns {{Update: function(StatsPluginContext):void, Interval: number}} The view.
 */
function swStatsPlugin_EnvInfo(ctx) {
    const sys = "EnvInfo";
    const facts = Sw.Facts({ Label: _TF("Environment", "Accessible name of the facts strip of the environment tab of the statistics page") });
    /** The facts: [key, stat name, label]. */
    const factDefs = [
        ["app", "AppDisplayName", _TF("Application", "Label of the application name in the environment tab of the statistics page")],
        ["exe", "Executable", _TF("Executable", "Label of the executable file name in the environment tab of the statistics page")],
        ["machine", "MachineName", _TF("Machine", "Label of the computer name in the environment tab of the statistics page")],
        ["os", "OsVersion", _TF("Operating system", "Label of the operating system in the environment tab of the statistics page")],
        ["platform", "OsPlatform", _TF("Platform", "Label of the general operating system type (ex: Windows, Linux) in the environment tab of the statistics page")],
        ["cpu", "ProcessorArchitecture", _TF("Processor", "Label of the cpu architecture in the environment tab of the statistics page")],
        ["bits", "Is64BitProcess", _TF("64-bit process", "Label of whether the process runs as 64-bit in the environment tab of the statistics page")],
        ["start", "AppStart", _TF("Started", "Label of the time the process started in the environment tab of the statistics page")],
    ];
    for (const [key, name, label] of factDefs)
        facts.Add({ Key: key, Label: label, Value: "", Copy: key !== "start" && key !== "bits" });

    const uptime = Sw.Kpi({
        Label: _TF("Uptime", "Label of the time the process has been running, in the environment tab of the statistics page"), Icon: "clock",
        Title: _TF("How long the process has been running.", "Tool tip of the uptime tile of the statistics page"), Span: 3,
    });
    const memTrend = ctx.Trend({ Label: _TF("Working set, the last minutes", "Accessible name of the chart of the recent working set values") });
    const mem = Sw.Kpi({
        Label: _TF("Working set", "Label of the memory of the process (the physical memory mapped to it), in the environment tab of the statistics page"), Icon: "memory",
        Title: _TF("The physical memory mapped to the process.", "Tool tip of the working set tile of the statistics page"), Span: 3,
    });
    mem.E.append(memTrend.E);
    const list = ctx.ValueList({ Title: _TF("All values", "Title of the card with every value of a system in the statistics page"), Span: 6, Rows: c => c.List(sys) });

    ctx.Element.append(facts.E, Sw.Grid({ Content: [uptime, mem, list.Card] }).E);

    /** @param {StatsPluginContext} c */
    const update = c => {
        for (const [key, name] of factDefs) {
            const s = c.Get(sys, name);
            const f = facts.Get(key);
            if (!f)
                continue;
            f.Set(s ? c.Text(s) : "-");
            if (s && s.Description)
                f.SetTitle(s.Description);
        }
        const start = c.Value(sys, "AppStart");
        uptime.Set({ Value: start ? Sw.Format.Uptime(start) : "-" });
        const ws = Number(c.Value(sys, "WorkingSet", 0));
        const bytes = Sw.Format.Bytes(ws, 1).split(" ");
        mem.Set({ Value: bytes[0], Unit: bytes.slice(1).join(" ") });
        memTrend.Push(ws);
        list.Update(c);
    };
    return { Update: update, Interval: 5000 };
}
