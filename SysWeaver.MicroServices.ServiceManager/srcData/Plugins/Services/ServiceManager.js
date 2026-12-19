/**
 * @file ServiceManager.js - the "ServiceManager" tab of the statistics page (services/stats.html): the health of the process as the
 * service manager sees it.
 * A statistics plugin (srcWeb/services/README.md "Statistics plugins"), embedded by the service manager.
 *
 * View:
 *  - KPI tiles: the registered services, lock contention per second (the change of Monitor.LockContentionCount between two updates, with a sparkline), the number
 *    of systems that report values, and the number of failures (every exception tracker of every system, C# ExceptionTracker.GetStats),
 *  - "Failures": the exception trackers that counted failures, the latest first (system, part, count, last time; the last exception as
 *    the tool tip), a click shows the "All" tab,
 *  - "Service manager": the values of the ServiceManager system and of the shared parts it reports (MovingAverage, TaskExt).
 *
 * Globals defined: `swStatsPlugin_ServiceManager`.
 */

/**
 * Build the service manager view.
 * @param {StatsPluginContext} ctx - The page context (stats.js).
 * @returns {{Update: function(StatsPluginContext):void, Interval: number}} The view.
 */
function swStatsPlugin_ServiceManager(ctx) {
    const services = Sw.Kpi({
        Label: _TF("Services", "Label of the number of registered service instances, in the statistics page"), Icon: "server",
        Title: _TF("The service instances registered in the service manager.", "Tool tip of the services tile of the statistics page"), Span: 3,
    });
    const lockTrend = ctx.Trend({ Label: _TF("Lock contention per second, the last minutes", "Accessible name of the chart of the recent lock contention rates") });
    const locks = Sw.Kpi({
        Label: _TF("Lock contention", "Label of the number of times per second that threads waited for a lock, in the statistics page"), Icon: "lock", Unit: "/s",
        Title: _TF("How many times per second a thread had to wait for a lock held by another thread (Monitor.LockContentionCount).", "Tool tip of the lock contention tile of the statistics page"),
        Span: 3,
    });
    locks.E.append(lockTrend.E);
    const systems = Sw.Kpi({
        Label: _TF("Systems", "Label of the number of systems (software parts) that report statistics, in the statistics page"), Icon: "layers",
        Title: _TF("The systems and services that report statistics.", "Tool tip of the systems tile of the statistics page"), Span: 3,
    });
    const failures = Sw.Kpi({
        Label: _TF("Failures", "Label of the total number of failures (exceptions) counted by all systems, in the statistics page"), Icon: "warning",
        Title: _TF("The failures counted by every system since the process started (not every failure is a problem).", "Tool tip of the failures tile of the statistics page"),
        Span: 3, OnClick: () => ctx.Select("All"),
    });

    const failList = Sw.ListCard({
        Title: _TF("Failures", "Title of the card with the parts of the systems that counted failures (exceptions), in the statistics page"),
        Count: true, Span: 6,
        Empty: { Title: _TF("No failures", "Shown in the failures card of the statistics page when no system counted a failure"), Icon: "check" },
    });
    const own = ctx.ValueList({
        Title: _TF("Service manager", "Title of the card with the values of the service manager in the statistics page"), Span: 6,
        Rows: c => c.List("ServiceManager").concat(c.List("MovingAverage"), c.List("TaskExt")).filter(s => !/\.Exception$/.test(s.Name)),
    });

    ctx.Element.append(Sw.Grid({ Content: [services, locks, systems, failures] }).E, Sw.Grid({ Content: [failList, own.Card] }).E);

    let lastCount = null;
    let lastTime = 0;

    /** @param {StatsPluginContext} c */
    const update = c => {
        //  Lock contention per second, from the change of the total count
        const count = Number(c.Value("ServiceManager", "LockContentionCount", 0));
        if (lastCount !== null && c.Time > lastTime) {
            const rate = Math.max(0, (count - lastCount) * 1000 / (c.Time - lastTime));
            locks.Set({ Value: c.Number(rate, rate < 10 ? 1 : 0), Sub: _T("{0} in total", c.Number(count), "Sub line of the lock contention tile of the statistics page, {0} is the total count") });
            lockTrend.Push(rate);
        }
        else
            locks.Set({ Value: "-", Sub: _T("{0} in total", c.Number(count), "Sub line of the lock contention tile of the statistics page, {0} is the total count") });
        lastCount = count;
        lastTime = c.Time;

        services.Set({ Value: c.Number(c.Value("ServiceManager", "Services", 0)) });

        const names = c.Systems();
        systems.Set({ Value: c.Number(names.length), Sub: _T("{0} values", c.Number(c.Stats.length), "Sub line of the systems tile of the statistics page, {0} is the number of statistics values") });

        //  Every exception tracker of every system
        const all = [];
        for (const sys of names)
            for (const e of c.Errors(sys))
                all.push(Object.assign({ System: sys }, e));
        all.sort((a, b) => String(b.Time).localeCompare(String(a.Time)));
        const total = all.reduce((n, e) => n + e.Count, 0);
        failures.Set({ Value: c.Number(total), Sub: _T("in {0} parts", c.Number(all.length), "Sub line of the failures tile of the statistics page, {0} is the number of parts of systems with failures") });
        failList.SetItems(all.map(e => ({
            Key: e.System + "\n" + e.Prefix,
            Text: e.System + " · " + e.Prefix,
            Status: { Text: c.Number(e.Count), Kind: "warning" },
            Meta: e.Time ? Sw.Format.Uptime(e.Time) : "",
            Title: [e.System + " · " + e.Prefix, e.Time ? Sw.Format.TimeStamp(e.Time)[1] : "", e.Exception ? String(e.Exception).split("\n")[0] : ""].filter(x => x).join("\n"),
            OnClick: () => c.Select("All"),
        })));
        own.Update(c);
    };
    return { Update: update, Interval: 2000 };
}
