/**
 * @file mcp_connect.js - the MCP connect page (mcp_connect/index.html, entry `mcpConnectMain`): how an MCP client connects to an end point
 * of the McpService. Classic script loaded with `<script defer>` after ../sw/core.js and ../sw/ui.js.
 *
 * Behavior:
 * - The McpService redirects "{Url}/index.html" and a browser GET of the end point (Accept: text/html) here, with "?url={Url}" (the end
 *   point, relative to the site root: "mcp", or "mcp_{guid}" for a temporary server). Without (or with an invalid) url the page uses "mcp".
 * - The Connection card shows the full url of the end point (copy button).
 * - The API key box (a password box with reveal): the pasted key is only used in this page, it's never sent anywhere. The headers card
 *   shows the headers of the key, redacted (the last 4 characters of the key), each with a copy button that copies the real header line:
 *   "Authorization: Bearer <key>", "x-api-key: <key>" and, for a "name:key" API key, "Authorization: Basic base64(name:key)" (a key
 *   without a name has no Basic header). A "name:key" key sends the key part as Bearer / x-api-key (as the authorizer expects).
 *   The client config is an MCP client configuration (Claude Code, Claude Desktop, ...) with the url and the Bearer header.
 *
 * Globals defined: `mcpConnectMain`.
 */
(function () {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /** @type {string} The end point used without a (valid) "url" query parameter: McpParams.Url's default. */
    const DefaultUrl = "mcp";

    /**
     * The end point of the "url" query parameter: a relative path (letters, digits, "_", "-", ".", "/"), never another site.
     * @returns {string} The path, relative to the site root.
     */
    function endPoint() {
        const u = (new URLSearchParams(location.search).get("url") || "").trim().replace(/^\/+|\/+$/g, "");
        return /^[A-Za-z0-9_\-./]+$/.test(u) && !u.split("/").includes("..") ? u : DefaultUrl;
    }

    /**
     * The absolute url of the end point.
     * @returns {string} The url.
     */
    function fullUrl() {
        try {
            return new URL(Sw.Url.Root + endPoint(), location.href).href;
        }
        catch {
            return endPoint();
        }
    }

    /**
     * The base64 of the UTF-8 bytes of a text (the Basic scheme).
     * @param {string} s The text.
     * @returns {string} The base64.
     */
    function base64(s) {
        let b = "";
        for (const c of new TextEncoder().encode(s))
            b += String.fromCharCode(c);
        return btoa(b);
    }

    /**
     * The parts of a pasted API key: a "name:key" key (SysWeaver's API keys) or a plain key (ex: a temporary MCP server's).
     * @param {string} s The pasted key.
     * @returns {{Token: string, Basic: string|null}} The bearer token (the key part) and the Basic credentials (null without a name).
     */
    function parse(s) {
        const k = (s || "").trim();
        const i = k.indexOf(":");
        if (i > 0 && i < k.length - 1)
            return { Token: k.slice(i + 1), Basic: k };
        return { Token: k, Basic: null };
    }

    /**
     * A secret with only its last 4 characters shown.
     * @param {string} s The secret.
     * @returns {string} The redacted text.
     */
    const redact = s => s ? "•".repeat(12) + s.slice(-4) : "";

    function mcpConnectMain() {
        const page = Sw.PageLayout({
            Type: "form",
            Title: _TF("Connect to MCP", "Title of the page that shows how to connect an AI agent to an MCP server (MCP is a protocol name, keep it)"),
            Description: _TF("Connect your AI agent (Claude, ...) to this MCP server: the url, and the authorization headers of your API key, ready to copy.", "Description of the MCP connect page (MCP is a protocol name, keep it)"),
        });

        /**
         * A row: a label, a value (mono) and a copy button that copies the real value.
         * @param {string} label The label.
         * @param {string} what What is copied (the copy button's tool tip and message).
         * @param {function(): string} get The value to copy ("" = nothing to copy).
         * @param {boolean} secret The shown value is redacted (the copy button never shows the value).
         * @returns {{E: HTMLElement, ValueE: HTMLElement}} The row.
         */
        function row(label, what, get, secret) {
            const valueE = el(secret ? "code.mcpc-value.mcpc-redacted" : "code.mcpc-value.sw-selectable");
            const copy = Sw.CopyButton({ Get: get, What: what, Generic: !!secret });
            return { E: el("div.mcpc-row", null, el("span.mcpc-label", { text: label }), valueE, copy.E), ValueE: valueE };
        }

        // ------------------------------------------------------------------ connection

        const url = fullUrl();
        const urlRow = row(_TF("Url", "Label of the url of the MCP server on the MCP connect page. A noun."),
            _TF("MCP url", "What the copy button next to the url of the MCP connect page copies (MCP is a protocol name, keep it)"), () => url, false);
        urlRow.ValueE.textContent = url;
        page.Add(Sw.Card({
            Title: _TF("Connection", "Title of the card with the url of the MCP server on the MCP connect page"),
            Body: el("div.mcpc-body", null,
                el("div.mcpc-rows", null, urlRow.E),
                el("p.mcpc-hint", { text: _TF("MCP clients send json-rpc requests to this url (POST, the \"Streamable HTTP\" transport) with an API key in one of the headers below.", "Hint under the url on the MCP connect page") })),
        }));

        // ------------------------------------------------------------------ the API key and its headers

        let key = { Token: "", Basic: null };
        const bearer = () => key.Token ? "Authorization: Bearer " + key.Token : "";
        const basic = () => key.Basic ? "Authorization: Basic " + base64(key.Basic) : "";
        const xApiKey = () => key.Token ? "x-api-key: " + key.Token : "";
        const config = token => JSON.stringify({ mcpServers: { "mcp": { type: "http", url, headers: { Authorization: "Bearer " + token } } } }, null, 2);

        const keyBox = new Sw.TextBox({
            Label: _TF("API key", "Label of the box where the user pastes an API key on the MCP connect page"),
            Placeholder: _TF("Paste your API key", "Placeholder of the API key box of the MCP connect page"),
            Type: "password", Reveal: true, Mono: true, AutoComplete: "off", SpellCheck: false,
            Hint: _TF("Only used in this page: it isn't sent anywhere.", "Hint under the API key box of the MCP connect page"),
            OnInput: v => { key = parse(v); show(); },
            OnChange: v => { key = parse(v); show(); },
        });

        const bearerRow = row(_TF("Bearer", "Label of the 'Authorization: Bearer' header on the MCP connect page (a technical name, keep it)"),
            _TF("Bearer header", "What the copy button next to the Bearer header of the MCP connect page copies"), bearer, true);
        const keyRow = row("x-api-key", //  SwWeb:no-tr (a header name)
            _TF("x-api-key header", "What the copy button next to the x-api-key header of the MCP connect page copies (x-api-key is a header name, keep it)"), xApiKey, true);
        const basicRow = row(_TF("Basic", "Label of the 'Authorization: Basic' header on the MCP connect page (a technical name, keep it)"),
            _TF("Basic header", "What the copy button next to the Basic header of the MCP connect page copies"), basic, true);
        const configRow = row(_TF("Client config", "Label of the MCP client configuration (json) on the MCP connect page"),
            _TF("MCP client configuration", "What the copy button next to the client configuration of the MCP connect page copies (MCP is a protocol name, keep it)"), () => key.Token ? config(key.Token) : "", true);
        configRow.E.classList.add("mcpc-config");
        const emptyE = el("p.mcpc-hint", { text: _TF("Paste an API key above to get its headers.", "Text of the headers card of the MCP connect page while no API key is pasted") });
        const basicHint = el("p.mcpc-hint");
        const rowsE = el("div.mcpc-rows", null, bearerRow.E, keyRow.E, basicRow.E, configRow.E);

        /** Show the (redacted) headers of the pasted key. */
        function show() {
            const has = !!key.Token;
            emptyE.hidden = has;
            rowsE.hidden = !has;
            basicHint.hidden = !has;
            if (!has)
                return;
            const t = redact(key.Token);
            bearerRow.ValueE.textContent = "Authorization: Bearer " + t;
            keyRow.ValueE.textContent = "x-api-key: " + t;
            basicRow.E.hidden = !key.Basic;
            basicRow.ValueE.textContent = key.Basic ? "Authorization: Basic " + redact(base64(key.Basic)) : "";
            configRow.ValueE.textContent = config(t);
            basicHint.textContent = key.Basic
                ? _TF("A \"name:key\" API key: Bearer and x-api-key send the key part, Basic sends both (base64).", "Hint under the headers of the MCP connect page for an API key with a name")
                : _TF("A key without a name (\"name:key\") has no Basic header: use Bearer or x-api-key.", "Hint under the headers of the MCP connect page for an API key without a name");
        }

        page.Add(Sw.Card({
            Title: _TF("API key", "Title of the card with the API key box and its headers on the MCP connect page"),
            Body: el("div.mcpc-body", null, keyBox.E, emptyE, rowsE, basicHint),
        }));
        show();
    }

    window.mcpConnectMain = mcpConnectMain;
})();
