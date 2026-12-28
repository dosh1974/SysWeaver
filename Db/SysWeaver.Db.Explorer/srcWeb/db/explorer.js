/**
 * @file db/explorer.js - the database explorer (db/explorer.html, entry `dbExplorerMain`; menu item registered by DbExplorerService, which
 * also has the auth of every api here). Classic script loaded with `<script defer>` after ../sw/core.js, ../sw/ui.js and ../explore/table.js
 * (../ui/code.js is loaded when the create code is shown).
 *
 * Server api (C# DbExplorerService): Api/DbExplorer/GetServers; GetServerInfo, GetServerStats (a server id); GetConnectionInfo (a connection
 * id); GetTables, GetSchemaInfo, GetSchemaStats (a schema id); TableRows (a table api), GetTableInfo, GetTableStats, GetTableCreate (all:
 * "schema id|table name").
 *
 * - Left panel: a tree, every item can be selected: Servers > server > Connections > connection and Schemas > schema > table. The filter finds
 *   any item. Every schema on a server is there: the ones that the services use first, the others are dimmed. The tables of every schema are
 *   read in the background when the page opens, a few schemas at a time.
 * - Right panel: the tabs of the selected item. The info and statistics apis return sections: the facts are in the tabs "Info" and "Stats",
 *   every table is a tab of its own (so the tabs depend on what the server has). A database table also has "Data" (first) and "Create" (last).
 *   The last tab that the user opened is remembered per kind of item (ex: "Columns" for tables, "Tables" for schemas).
 * - A "View" button on a row of a table goes to the tree item of the row (a server, connection, schema or table).
 * - Narrow screens: the tree is replaced by a button with the selected item, that shows the tree.
 * Remembered in local storage: the selected item and the tabs (StateKey), the open branches (Sw.Tree), the size of the panel (Sw.Split) and
 * the sort order, filter and columns of every table (Sw.Table). The selection is also in the url (`n` = the tree item, `v` = the tab), a url
 * with an item wins over the remembered one.
 *
 * Globals defined: `dbExplorerMain`.
 */
(function () {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    const Api = "../Api/DbExplorer/";
    /** The tree is replaced by a button on screens that match this (same width as in explorer.css). */
    const Narrow = "(max-width: 759px)";
    /** Reading the statistics of a big server can take a while (ms). */
    const Timeout = 120000;
    /** The cell format of the "View" buttons. */
    const ViewFormat = "DbExplorerView";
    /** Local storage key of the selection: {Node: tree item id, Tabs: {kind of item: tab id}}. */
    const StateKey = "SysWeaver.DbExplorer.State";
    /** The tables of at most this many schemas are read at the same time. */
    const MaxReads = 4;

    /** The icons of the tabs with a table, by the title of the section (C# DbExplorerQueries and DbExplorerService). */
    const TabIcons = {
        "Rights": "key", "All schemas": "db", "Databases": "db", "Engines": "cpu", "Variables": "sliders", "Features": "puzzle", "Extensions": "puzzle",
        "Compile options": "settings", "Files": "file",
        "Sessions": "session", "Users": "users", "Waits": "clock", "Memory": "memory", "Counters": "gauge",
        "Tables": "tables", "Foreign keys": "link", "Referenced by": "network", "Constraints": "lock", "Checks": "check", "Triggers": "bolt",
        "Routines": "braces", "Events": "calendar",
        "Columns": "columns", "Indexes": "sort", "Options": "settings", "Partitions": "layers", "View": "eye",
        "Slow statements": "warning", "Application statements": "terminal", "Table use": "chartLine", "Index use": "speed",
        "Index values": "list", "Index sizes": "drive", "Not available": "alert",
    };

    /**
     * Entry point of db/explorer.html.
     * @returns {Promise<void>}
     */
    function dbExplorerMain() {
        return Sw.Page.Main(async () => {
            const remove = Sw.Page.Loading();
            try {
                //  (a 403 is shown by Sw.Page.Main as "not allowed")
                await build(await Sw.Net.Send(Api + "GetServers", null));
            }
            finally {
                remove();
            }
        });
    }

    /** "~1 234", the estimated rows of a table. */
    const rowsText = x => x.Rows === null || x.Rows === undefined ? "" : "~" + Sw.Format.Number(x.Rows);

    /**
     * Build the page.
     * @param {Array<object>} servers The servers (C# DbExplorerServer).
     * @returns {Promise<void>}
     */
    async function build(servers) {
        const page = Sw.PageLayout({ Type: "fill", Title: _TF("Database explorer", "Title of a page that shows the tables and the data of databases"), Compact: true });

        if (!servers.length) {
            page.Add(Sw.StateView({
                Kind: "empty", Icon: "db",
                Title: _TF("No databases", "Title shown on the database explorer page when no service uses a database"),
                Text: _TF("None of the running services was created with a database connection.", "Text shown on the database explorer page when no service uses a database"),
            }));
            return;
        }

        // ---------------------------------------------------------------- the tree items

        /** Tree item id -> item: {Id, Kind, Text, Icon, Hint, Title, Kids, Server, Connection, Schema, Table} */
        const nodes = new Map();
        const add = n => {
            nodes.set(n.Id, n);
            return n;
        };
        const schemaNodeId = id => "schema|" + id;
        const tableNodeId = (schemaId, table) => "table|" + schemaId + "|" + table;

        /** The class of a tree item that belongs to a schema: the ones that no service uses are dimmed. */
        const schemaClass = c => c.Used === false ? "dbx-unused" : "dbx-used";
        /** What a schema is, for the tool tip and the list of schemas. */
        const schemaUse = c => c.Used !== false ? _TF("Used by a service", "Tells that a database schema is used by a service of this application")
            : c.System ? _TF("The server's own", "Tells that a database schema belongs to the database server itself, ex: information_schema")
                : _TF("Not used by a service", "Tells that a database schema isn't used by any service of this application");

        /** Per schema id: {Node, Tables, Failed, Ready (a promise, never rejected)}. */
        const schemas = new Map();

        const root = add({ Id: "servers", Kind: "servers", Text: _TF("Servers", "Tree item: the list of database servers"), Icon: "server" });
        root.Kids = servers.map(s => {
            const server = add({ Id: "server|" + s.Id, Kind: "server", Text: s.Name, Hint: s.Provider, Icon: "server", Server: s });
            const connections = add({ Id: "connections|" + s.Id, Kind: "connections", Text: _TF("Connections", "Tree item: the list of connections of services to a database server"), Icon: "link", Server: s });
            connections.Kids = s.Connections.map(c => add({ Id: "connection|" + c.Id, Kind: "connection", Text: c.Name, Hint: c.Schema, Title: c.Service, Icon: "link", Server: s, Connection: c }));
            const list = add({ Id: "schemas|" + s.Id, Kind: "schemas", Text: _TF("Schemas", "Tree item: the list of schemas on a database server"), Icon: "db", Server: s });
            list.Kids = s.Schemas.map(c => {
                const n = add({ Id: schemaNodeId(c.Id), Kind: "schema", Text: c.Name, Title: c.Name + "\n" + schemaUse(c), Class: schemaClass(c), Icon: "db", Server: s, Schema: c, Kids: [] });
                schemas.set(c.Id, { Node: n, Tables: [], Failed: false, Ready: null });
                return n;
            });
            server.Kids = [connections, list];
            return server;
        });

        /** A tree item as Sw.Tree wants it. */
        const treeItem = n => ({
            Text: n.Text, Value: n.Id, Icon: n.Icon, Hint: n.Hint, Title: n.Title, Class: n.Class,
            Children: n.Note ? [{ Text: n.Note, Value: n.Id + "|", Title: n.Note }] : n.Kids && n.Kids.length ? n.Kids.map(treeItem) : undefined,
        });

        /** The selected tree item. */
        let current = null;

        const tree = new Sw.Tree({
            Items: [treeItem(root)], Key: "SysWeaver.DbExplorer.Tree", ChooseBranches: true, Counts: false, CurrentText: false, MaxMatches: 1000,
            Label: _TF("Database servers", "Accessible name of the tree of database servers, connections, schemas and tables"),
            OnSelect: it => {
                const n = nodes.get(it.Value);
                if (n)
                    select(n);
                else
                    //  (a note, ex: "Loading...")
                    tree.Set(current.Id);
                showTree(false);
            },
        });

        /** The timer of the next update of the tree, 0: none. */
        let treeTimer = 0;
        /** Show the changed items in the tree. */
        const updateTree = () => {
            clearTimeout(treeTimer);
            treeTimer = 0;
            tree.SetItems([treeItem(root)]);
        };

        /** The reads that wait for their turn, and how many are running. */
        const queue = [];
        let reads = 0;
        /** Run a read when less than MaxReads are running. */
        const readSlot = async run => {
            if (reads >= MaxReads)
                await new Promise(go => queue.push(go));
            else
                ++reads;
            try {
                return await run();
            }
            finally {
                //  (the slot is handed over)
                const next = queue.shift();
                if (next)
                    next();
                else
                    --reads;
            }
        };

        /**
         * Read the tables of a schema (in the background, the tree is updated).
         * @param {string} id The schema.
         * @returns {Promise<void>} Never rejected.
         */
        const loadTables = id => {
            const s = schemas.get(id);
            const n = s.Node;
            n.Note = _TF("Loading...", "Shown in a list of database tables while it is loading");
            s.Failed = false;
            s.Ready = (async () => {
                try {
                    s.Tables = await readSlot(() => Sw.Net.Send(Api + "GetTables", id));
                    for (const k of n.Kids)
                        nodes.delete(k.Id);
                    n.Kids = s.Tables.map(x => add({
                        Id: tableNodeId(id, x.Name), Kind: "table", Text: x.Name, Hint: rowsText(x), Icon: x.Kind.includes("View") ? "eye" : "table",
                        Title: [x.Name, x.Kind, x.Comment].filter(v => v).join("\n"), Class: n.Class, Server: n.Server, Schema: n.Schema, Table: x,
                    }));
                    n.Hint = Sw.Format.Number(s.Tables.length);
                    n.Note = null;
                }
                catch (e) {
                    //  (selecting the schema shows why, its refresh reads the tables again)
                    console.warn("The tables of a schema could not be read", e);
                    s.Failed = true;
                    n.Note = _TF("The tables could not be read", "Shown in a list of database tables when reading it failed");
                }
                //  (many schemas can arrive at the same time)
                treeTimer ||= setTimeout(updateTree, 50);
            })();
            return s.Ready;
        };

        // ---------------------------------------------------------------- go to an item from a table

        Sw.Cells.FormatFormatters.set(ViewFormat, (e, value) => {
            Sw.Cells.Reset(e, ViewFormat);
            Sw.Cells.SetNodes(e, "view:" + value, () => {
                const n = value ? nodes.get(value) : null;
                return n ? [new Sw.Button({
                    Icon: "eye", Small: true, Kind: "ghost", Text: _TF("View", "Button on a row of a table that shows the item of the row, ex: a database table"),
                    AriaLabel: _T("View {0}", n.Text, "Accessible name of a button that shows an item. {0} is the name of the item, ex: a database table"),
                    OnClick: () => select(n),
                }).E] : [];
            });
            return e;
        });

        /** The section with a "View" column first: get(row) = the id of a tree item (no button if there is no such item). */
        const withView = (s, get) => {
            const ids = s.Rows.map(get);
            if (!ids.some(id => id && nodes.has(id)))
                return s;
            return Object.assign({}, s, {
                Cols: [{ Name: "View", Title: _TF("View", "Button on a row of a table that shows the item of the row, ex: a database table"), Type: "System.String", Format: ViewFormat, Props: 0 }, ...s.Cols],
                Rows: s.Rows.map((r, i) => [ids[i] && nodes.has(ids[i]) ? ids[i] : null, ...r]),
            });
        };

        /** The tree item id of a table by its name in the texts of the server ("table" or "schema.table", any case), null if it isn't in the schema. */
        const findTable = (n, name) => {
            if (!name || !n.Schema)
                return null;
            const plain = String(name).replace(/["`\[\]]/g, "");
            const low = plain.toLowerCase();
            const list = schemas.get(n.Schema.Id).Tables;
            let t = list.find(x => x.Name === plain) || list.find(x => x.Name.toLowerCase() === low);
            if (!t) {
                const own = n.Schema.Name.toLowerCase().split(".").pop() + ".";
                if (low.startsWith(own))
                    t = list.find(x => x.Name.toLowerCase() === low.slice(own.length));
            }
            if (t)
                return tableNodeId(n.Schema.Id, t.Name);
            //  A table in another schema
            for (const c of n.Server.Schemas) {
                const start = c.Name.toLowerCase() + ".";
                t = low.startsWith(start) ? schemas.get(c.Id).Tables.find(x => x.Name.toLowerCase() === low.slice(start.length)) : null;
                if (t)
                    return tableNodeId(c.Id, t.Name);
            }
            return null;
        };

        /** Add the "View" column to a section of the server that has something to view. */
        const linkSection = (n, s) => {
            const at = s.View && s.Cols ? s.Cols.findIndex(c => c.Name === s.View) : -1;
            if (at < 0)
                return s;
            if (s.ViewSchema)
                return withView(s, r => {
                    const x = n.Server.Schemas.find(c => c.Name.toLowerCase() === String(r[at]).toLowerCase());
                    return x ? schemaNodeId(x.Id) : null;
                });
            //  (a connection: the tables of its schema)
            const from = n.Schema ? n : n.Connection ? nodes.get(schemaNodeId(n.Connection.SchemaId)) : null;
            return from ? withView(s, r => findTable(from, r[at])) : s;
        };

        // ---------------------------------------------------------------- the content of the items

        const text = (name, title) => ({ Name: name, Title: title, Type: "System.String" });
        const number = (name, title) => ({ Name: name, Title: title, Type: "System.Int64" });

        const send = (api, arg) => Sw.Net.Send(Api + api, arg, { Timeout });

        const nameTitle = _TF("Name", "Column title: the name of a database server, connection or schema");
        const providerTitle = _TF("Provider", "Column title: the kind of database, ex: MySql");
        const schemaTitle = _TF("Schema", "Column title: the name of a database schema");

        /** Per kind of item: the requests of its page, each returns sections. */
        const pages = {
            servers: n => [async () => [withView({
                Title: n.Text, Icon: n.Icon,
                Cols: [text("Name", nameTitle), text("Provider", providerTitle), number("Connections", _TF("Connections", "Column title: the number of connections to a database server")), number("Schemas", _TF("Schemas", "Column title: the number of schemas on a database server"))],
                Rows: servers.map(s => [s.Name, s.Provider, s.Connections.length, s.Schemas.length]),
            }, r => "server|" + servers.find(s => s.Name === r[0] && s.Provider === r[1]).Id)]],
            server: n => [() => send("GetServerInfo", n.Server.Id), () => send("GetServerStats", n.Server.Id)],
            connections: n => [async () => [withView({
                Title: n.Text, Icon: n.Icon,
                Cols: [text("Name", nameTitle), text("Schema", schemaTitle), text("Service", _TF("Service", "Column title: the service that uses a database connection")), text("Id", _TF("Id", "Column title: the id of a database connection"))],
                Rows: n.Server.Connections.map(c => [c.Name, c.Schema, c.Service, c.Id]),
            }, r => "connection|" + r[3])]],
            connection: n => [async () => {
                const [r] = await Promise.all([send("GetConnectionInfo", n.Connection.Id), schemas.get(n.Connection.SchemaId).Ready]);
                return r;
            }],
            schemas: n => [async () => {
                await Promise.all(n.Server.Schemas.map(s => schemas.get(s.Id).Ready));
                const useTitle = _TF("Use", "Column title: tells if a database schema is used by a service");
                const ids = new Map(n.Server.Schemas.map(s => [s.Name, schemaNodeId(s.Id)]));
                return [withView({
                    Title: n.Text, Icon: n.Icon,
                    Text: n.Server.SchemasFailed ? _TF("The schemas could not be read from the server: only the ones that the services use are listed.", "Shown above a list of database schemas when reading the list from the server failed") : null,
                    Cols: [text("Name", nameTitle), text("Use", useTitle), number("Tables", _TF("Tables", "Column title: the number of tables in a database schema")), number("Rows", _TF("Rows (estimate)", "Column title: the estimated number of rows in a database schema")), number("Connections", _TF("Connections", "Column title: the number of connections that use a database schema"))],
                    Rows: n.Server.Schemas.map(s => {
                        const x = schemas.get(s.Id);
                        return [s.Name, schemaUse(s), x.Failed ? null : x.Tables.length, x.Failed ? null : x.Tables.reduce((a, t) => a + (t.Rows || 0), 0), n.Server.Connections.filter(c => c.SchemaId === s.Id).length];
                    }),
                }, r => ids.get(r[0]))];
            }],
            schema: n => [
                async () => {
                    const [r] = await Promise.all([send("GetSchemaInfo", n.Schema.Id), schemas.get(n.Schema.Id).Ready]);
                    return r;
                },
                () => send("GetSchemaStats", n.Schema.Id),
            ],
            table: n => [() => send("GetTableInfo", n.Schema.Id + "|" + n.Table.Name), () => send("GetTableStats", n.Schema.Id + "|" + n.Table.Name)],
        };

        // ---------------------------------------------------------------- the content of the tabs: show(host, alive) returns a function that removes it

        /** The rows of a database table. */
        const showData = async (host, alive, n) => {
            const e = el("div.sw-fill.sw-fill-table", { style: { flex: "1" } });
            host.replaceChildren(e);
            const param = n.Schema.Id + "|" + n.Table.Name;
            const t = await Sw.Table.Create({ Url: Api + "TableRows", Element: e, Param: param, KeyParam: param, Name: n.Table.Name, Header: false });
            return () => t.Destroy();
        };

        /** The sql that creates a database table. */
        const showCreate = async (host, alive, n) => {
            const [r] = await Promise.all([send("GetTableCreate", n.Schema.Id + "|" + n.Table.Name), Sw.Net.IncludeJs(null, "../ui/code.js")]);
            if (!alive())
                return;
            const editor = new Sw.CodeEditor({ Value: r.Sql.replace(/\r\n/g, "\n"), Language: "sql", ReadOnly: true, AutoComplete: false });
            host.replaceChildren(
                el("div.dbx-code-head", null,
                    el("p.dbx-note", {
                        text: r.Generated
                            ? _TF("Made from the description of the table, details can be missing.", "Text above the SQL code that creates a database table, when the code is not the server's own")
                            : _TF("The server's own code.", "Text above the SQL code that creates a database table, when it comes from the database server"),
                    }),
                    Sw.CopyButton({
                        Value: r.Sql, What: _TF("SQL code", "What a copy button copies: the SQL code that creates a database table"),
                        Text: _TF("Copy", "Button that copies the SQL code that creates a database table"),
                    })),
                editor.E);
            editor.Refresh();
            return () => editor.Destroy();
        };

        /** Sections with facts, below each other. */
        const showFacts = (host, sections) => {
            host.replaceChildren(el("div.dbx-sections", null, ...sections.map(s => el("section.dbx-section", null,
                Sw.SectionTitle(s.Title),
                s.Text ? el("p.dbx-note", { text: s.Text }) : null,
                Sw.Facts({
                    Label: s.Title,
                    Items: s.Facts.map(f => {
                        const v = Sw.Format.Value(f.Type, f.Value, f.Format);
                        return { Label: f.Name, Value: v.Text, Title: v.Title };
                    }),
                }).E))));
        };

        /** A section with a table. */
        const showRows = async (host, s, kind) => {
            const e = el("div.sw-fill.sw-fill-table", { style: { flex: "1" } });
            host.replaceChildren(...(s.Text ? [el("p.dbx-note.dbx-table-note", { text: s.Text })] : []), e);
            const t = await Sw.Table.Create({
                Element: e, Name: s.Title, KeyParam: kind, Rows: s.Rows, Header: false,
                Cols: s.Cols.map(c => ({ Name: c.Name, Title: c.Title, Type: c.Type, Format: c.Format, Props: c.Props })),
            });
            return () => t.Destroy();
        };

        const showError = (host, e, retry) => host.replaceChildren(Sw.StateView({
            Kind: "error",
            Title: _TF("This could not be read from the database", "Title of an error on a tab of the database explorer page"),
            Text: Sw.Net.Message(_TF("Read from the database", "Name of the action that failed: read information from a database"), e),
            Actions: [new Sw.Button({ Text: _TF("Try again", "Button that tries to read from a database again"), OnClick: retry })],
        }).E);

        // ---------------------------------------------------------------- the tabs

        const q = new URLSearchParams(location.search);
        const stored = Sw.Storage.Local.GetJson(StateKey, null) || {};
        /** Per kind of item, the tab to open: the last one that the user selected, if the item has it. */
        const wanted = Object.assign({}, stored.Tabs);
        /** Tab id -> {Host, Show, Gen (request counter), Loaded, Clean (removes the content)}. */
        const states = new Map();
        /** The tabs are changed by the page (not by the user). */
        let updating = false;
        /** Selection counter, the answer for an older selection is ignored. */
        let gen = 0;

        const tabs = new Sw.Tabs({
            Label: _TF("Views of the selection", "Accessible name of the tabs that show different information about a database or a database table"),
            Class: "dbx-main",
            OnSelect: tab => {
                if (updating || !tab)
                    return;
                wanted[current.Kind] = tab.Id;
                saveState();
                open(tab.Id);
            },
        });
        tabs.Tools.append(new Sw.Button({
            Icon: "refresh", Kind: "ghost", Small: true, Title: _TF("Refresh", "Tool tip of the button that reads the information about the selected item again"),
            OnClick: () => {
                const s = current.Schema || null;
                if (s && (current.Kind === "schema" || schemas.get(s.Id).Failed))
                    loadTables(s.Id);
                show(current);
            },
        }).E);

        /** Remove the content of a tab. */
        const clear = s => {
            ++s.Gen;
            s.Loaded = false;
            s.Clean?.();
            s.Clean = null;
            s.Host.replaceChildren();
        };

        const showLoading = host => host.replaceChildren(Sw.StateView({ Kind: "loading", Title: _TF("Loading...", "Shown on a tab of the database explorer while the content is loading") }).E);

        /** Show the content of a tab (once). A tab without Show waits for the server. */
        const open = async id => {
            const s = states.get(id);
            if (!s || s.Loaded)
                return;
            if (!s.Show) {
                showLoading(s.Host);
                return;
            }
            s.Loaded = true;
            const g = ++s.Gen;
            const alive = () => g === s.Gen;
            showLoading(s.Host);
            try {
                const clean = await s.Show(s.Host, alive);
                if (alive())
                    s.Clean = clean;
                else
                    clean?.();
            }
            catch (e) {
                if (alive())
                    showError(s.Host, e, () => {
                        clear(s);
                        open(id);
                    });
            }
        };

        /**
         * Set the tabs, the content of the ones that are kept (same Id and Keep) stays.
         * @param {Array<{Id: string, Title: string, Icon: string, Show: ?function, Keep: boolean}>} defs The tabs in order.
         */
        const setTabs = defs => {
            updating = true;
            const same = tabs.All().map(t => t.Id).join("\n") === defs.map(d => d.Id).join("\n");
            const focus = tabs.Strip.contains(document.activeElement);
            const old = new Map(states);
            if (!same)
                for (const t of tabs.All())
                    tabs.Remove(t);
            states.clear();
            for (const d of defs) {
                let s = old.get(d.Id);
                old.delete(d.Id);
                if (!s)
                    s = { Host: el("div.dbx-view"), Gen: 0, Loaded: false, Clean: null };
                else if (!d.Keep)
                    clear(s);
                s.Show = d.Show;
                states.set(d.Id, s);
                if (!same)
                    tabs.Add({ Id: d.Id, Title: d.Title, Icon: d.Icon, Content: s.Host, Select: false });
            }
            old.forEach(clear);
            const first = defs[0].Id;
            const want = wanted[current.Kind];
            tabs.Select(states.has(want) ? want : first);
            if (focus)
                tabs.Active.Head.focus();
            updating = false;
            open(tabs.Active.Id);
        };

        const infoTab = Show => ({ Id: "info", Title: _TF("Info", "Title of the tab that shows information about a database or a database table"), Icon: "info", Show });
        const statsTab = Show => ({ Id: "stats", Title: _TF("Stats", "Title of the tab that shows statistics of a database or a database table"), Icon: "chart", Show });

        /** Show an item of the tree on the right panel. */
        const show = async n => {
            const g = ++gen;
            const isTable = n.Kind === "table";
            const data = { Id: "data", Title: _TF("Data", "Title of the tab that shows the rows of a database table"), Icon: "table", Show: (host, alive) => showData(host, alive, n) };
            const create = { Id: "create", Title: _TF("Create", "Title of the tab that shows the SQL code that creates a database table"), Icon: "code", Show: (host, alive) => showCreate(host, alive, n) };

            //  Until the server answers: the tabs of the last item if it was of the same kind (they are most likely the same), else the known ones
            if (states.size && shownKind === n.Kind)
                setTabs(tabs.All().map(t => t.Id === "data" ? data : t.Id === "create" ? create : { Id: t.Id, Title: t.Title, Show: null }));
            else
                setTabs(isTable ? [data, infoTab(null), create] : [infoTab(null)]);
            shownKind = n.Kind;

            const results = await Promise.allSettled(pages[n.Kind](n).map(f => f()));
            if (g !== gen)
                return;
            const defs = isTable ? [Object.assign(data, { Keep: true })] : [];
            const ids = new Set();
            const failed = [];
            results.forEach((r, i) => {
                const tab = i ? statsTab : infoTab;
                if (r.status === "rejected") {
                    defs.push(tab(host => showError(host, r.reason, () => show(n))));
                    return;
                }
                const facts = r.value.filter(s => s.Facts);
                if (facts.length)
                    defs.push(tab(host => showFacts(host, facts)));
                for (const s of r.value.filter(s => s.Cols)) {
                    //  (the statistics that the server refused come last, once)
                    if (s.Title === "Not available") {
                        failed.push(s);
                        continue;
                    }
                    let id = "t:" + s.Title;
                    while (ids.has(id))
                        id += "+";
                    ids.add(id);
                    const linked = linkSection(n, s);
                    defs.push({ Id: id, Title: s.Title, Icon: s.Icon || TabIcons[s.Title] || "table", Show: host => showRows(host, linked, n.Kind) });
                }
            });
            if (isTable)
                defs.push(Object.assign(create, { Keep: true }));
            if (failed.length) {
                const s = Object.assign({}, failed[0], { Rows: failed.flatMap(x => x.Rows) });
                defs.push({ Id: "t:" + s.Title, Title: s.Title, Icon: TabIcons[s.Title], Show: host => showRows(host, s, n.Kind) });
            }
            if (!defs.length)
                defs.push(infoTab(host => host.replaceChildren(Sw.StateView({ Kind: "empty", Title: _TF("Nothing to show", "Shown on a tab of the database explorer when the server has no information or statistics") }).E)));
            setTabs(defs);
        };
        let shownKind = null;

        // ---------------------------------------------------------------- selection

        /** Remember the selection, in local storage and in the url. */
        const saveState = () => {
            Sw.Storage.Local.SetJson(StateKey, { Node: current.Id, Tabs: wanted });
            const u = new URL(location.href);
            for (const [k, v] of [["n", current.Id], ["v", wanted[current.Kind]]])
                if (v)
                    u.searchParams.set(k, v);
                else
                    u.searchParams.delete(k);
            history.replaceState(history.state, "", u);
        };

        /** Select an item of the tree. */
        const select = n => {
            if (treeTimer)
                updateTree();
            tree.Set(n.Id);
            if (current && current.Id === n.Id)
                return;
            current = n;
            barButton.SetText(n.Kind === "table" ? n.Schema.Name + "." + n.Text : n.Text);
            saveState();
            show(n);
        };

        // ---------------------------------------------------------------- layout

        const filter = new Sw.TextBox({
            AriaLabel: _TF("Filter the tree", "Accessible name of the box that filters a tree of database servers, schemas and tables by name"),
            Placeholder: _TF("Filter", "Placeholder of the box that filters a list of database tables by name"),
            Icon: "search", Clear: true, Width: "100%",
            OnInput: () => tree.SetFilter(filter.Get()),
        });
        const side = el("div.dbx-side", null, el("div.dbx-filter", null, filter.E), tree.E);

        const split = new Sw.Split({
            A: side, B: tabs.E, Size: 0.24, Min: 180, Key: "SysWeaver.DbExplorer.Split",
            Label: _TF("Resize the tree", "Accessible name of the bar between the tree of database servers and the information about the selected item"),
        });
        split.E.classList.add("dbx-split");

        //  Narrow screens: a button with the selected item, it shows the tree instead of the tabs
        const mq = window.matchMedia(Narrow);
        let treeShown = false;
        const barButton = new Sw.Button({
            Icon: "list", Text: " ", Block: true, Title: _TF("Select a server, schema or table", "Tool tip of the button that shows the tree of database servers, schemas and tables"),
            OnClick: () => showTree(!treeShown),
        });
        const bar = el("div.dbx-bar", null, barButton.E);
        const layout = () => {
            bar.hidden = !mq.matches;
            barButton.E.setAttribute("aria-expanded", treeShown ? "true" : "false");
            split.Collapse(!mq.matches ? null : treeShown ? "B" : "A");
        };
        const showTree = on => {
            treeShown = on;
            layout();
            if (on && mq.matches && current)
                tree.Set(current.Id);
        };
        page.Add(bar, split.E);
        mq.addEventListener("change", layout);
        layout();

        // ---------------------------------------------------------------- start

        //  (the schema of the item to open first, then in the order of the tree: the used ones first)
        const opens = (q.get("n") || stored.Node || "").split("|")[1];
        [...schemas.keys()].sort((a, b) => (b === opens) - (a === opens)).forEach(loadTables);
        //  The first time: the lists are open
        if (!tree.Open.size)
            for (const s of servers) {
                tree.Reveal("connection|" + s.Connections[0].Id);
                tree.Reveal(schemaNodeId(s.Schemas[0].Id));
            }
        else
            tree.SetItems([treeItem(root)]);

        const id = q.get("n") || stored.Node || "";
        const kind = id.split("|")[0];
        if (q.get("n") && q.get("v"))
            wanted[kind] = q.get("v");
        let start = nodes.get(id);
        if (!start && kind === "table") {
            //  A table: its schema must be read (the last "|" is before the table name, a schema id has none)
            const s = id.split("|")[1];
            if (schemas.has(s)) {
                await schemas.get(s).Ready;
                start = nodes.get(id) || nodes.get(schemaNodeId(s));
            }
        }
        if (!current)
            select(start || root);
    }

    window.dbExplorerMain = dbExplorerMain;
})();
