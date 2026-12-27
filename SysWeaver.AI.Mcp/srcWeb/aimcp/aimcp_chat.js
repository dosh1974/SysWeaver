/**
 * @file aimcp_chat.js - the MCP server of a user's chats: start, stop and the connection dialog, and the "MCP agent" item of the chat menu of a
 * chat answered by an external AI agent (C# McpAiService, served as `aimcp/aimcp_chat.js`).
 *
 * Loading: by the chat client, before it shows the chat (the Join response of the chat names it in `Scripts`). Needs `Sw` (sw/core.js,
 * sw/ui.js). Another page of the site may include it too (`Sw.Net.IncludeJs`), without a chat: it uses Sw.AiMcp.
 *
 * Defines `Sw.AiMcp`: `Info()` (the state), `Start()` and `Stop()` (with a toast, an error is shown), `Show(info)` (the connection dialog).
 *
 * With `Sw.Chat` (chat/chat.js) it registers the function of a chat menu item (Sw.Chat.AddActions, C# ChatMenuItem.Action):
 * - `aiMcpServer(view)` starts the MCP server of the user's chats (if it doesn't run) and shows where an external AI agent (Claude Code, Codex,
 *   ...) connects: the url, the API key (redacted, copy options), a client configuration, a command for Claude Code and a prompt for the agent.
 *   While the dialog is open it shows if an agent is connected. The dice gives the server a new random address and API key, Stop stops it.
 *
 * Server (C# McpAiService): `Api/aimcp/McpStart`, `McpInfo`, `McpRenew` answer an McpAiServerInfo
 * ({ Running, Url, ApiKey, Tools, AgentConnected, LastAgentActivity, Prompt, ConfigName }), `McpStop` stops the server.
 */
(() => {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /** How often the dialog asks if an agent is connected (ms). */
    const StatusEvery = 3000;

    const api = method => Sw.Url.Root + "Api/aimcp/" + method;

    /** The styles of the dialog (once). */
    function addStyles() {
        if (document.getElementById("aimcp-styles"))
            return;
        const style = el("style", {
            text: `
.aimcp { display: flex; flex-direction: column; gap: var(--sw-space-3, 12px); }
.aimcp p { margin: 0; }
.aimcp-rows { display: grid; grid-template-columns: auto 1fr auto; gap: var(--sw-space-2, 8px) var(--sw-space-3, 12px); align-items: center; }
.aimcp-label { color: var(--sw-text-2, inherit); white-space: nowrap; }
.aimcp-value { overflow-wrap: anywhere; font-size: 0.9em; padding: 4px 6px; border: 1px solid var(--sw-border); border-radius: var(--sw-radius-md, 6px); }
.aimcp-btns { display: flex; gap: 4px; }
.aimcp-status { display: flex; align-items: center; gap: var(--sw-space-2, 8px); font-weight: 600; }
.aimcp-dot { width: 10px; height: 10px; border-radius: 50%; background: var(--sw-text-3, #999); flex: none; }
.aimcp-dot.on { background: var(--sw-success, #2b8a3e); }
.aimcp-actions { display: flex; flex-wrap: wrap; gap: var(--sw-space-2, 8px); }
.aimcp-hint { color: var(--sw-text-2, inherit); font-size: 0.9em; }
`,
        });
        style.id = "aimcp-styles";
        document.head.append(style);
    }

    /**
     * Call the server.
     * @param {string} method The api.
     * @returns {Promise<object>} The McpAiServerInfo (McpStop: a boolean).
     */
    const call = method => Sw.Net.Send(api(method), null);

    /**
     * The state of the MCP server of the user's chats.
     * @returns {Promise<object>} The McpAiServerInfo; throws when the user may not have one.
     */
    const info = () => call("McpInfo");

    /**
     * Start the MCP server of the user's chats if it doesn't run (the user is told, also why it didn't start).
     * @returns {Promise<?object>} The McpAiServerInfo of the running server, null if it didn't start.
     */
    async function start() {
        try {
            let now = await info();
            if (!now.Running) {
                now = await call("McpStart");
                Sw.Toast(_TF("The MCP server of the chat started", "Toast after the MCP server of an AI chat was started (MCP is a protocol name, keep it)"), { Kind: "ok" });
            }
            return now;
        }
        catch (e) {
            Sw.Fail(_T("The MCP server didn't start: {0}", e.Reason || e.message, "Error message shown when the MCP server of an AI chat can't be started. {0} is the reason. MCP is a protocol name, keep it."));
            return null;
        }
    }

    /**
     * Stop the MCP server of the user's chats (the user is told, also why it didn't stop).
     * @returns {Promise<boolean>} False if it didn't stop.
     */
    async function stop() {
        try {
            await call("McpStop");
            Sw.Toast(_TF("The MCP server of the chat stopped", "Toast after the MCP server of an AI chat was stopped (MCP is a protocol name, keep it)"), { Kind: "ok" });
            return true;
        }
        catch (e) {
            Sw.Fail(_T("The MCP server didn't stop: {0}", e.Reason || e.message, "Error message shown when the MCP server of an AI chat can't be stopped. {0} is the reason. MCP is a protocol name, keep it."));
            return false;
        }
    }

    /**
     * The chat menu item: start the MCP server of the user's chats if it doesn't run, and show the connection dialog.
     * @returns {Promise<void>} Resolves when the dialog is closed.
     */
    async function aiMcpServer() {
        const now = await start();
        if (now)
            await show(now);
    }

    /**
     * The connection dialog.
     * @param {object} first The McpAiServerInfo.
     * @returns {Promise<void>} Resolves when the dialog is closed.
     */
    async function show(first) {
        addStyles();
        let info = first;
        //  (the key masked: only its last 4 characters show)
        const mask = s => "•".repeat(12) + s.slice(-4);
        const copyKey = (fmt, what) => Sw.Clipboard.Copy(fmt(info.ApiKey), { Secret: true, What: what });
        const config = () => JSON.stringify({ mcpServers: { [info.ConfigName]: { type: "http", url: info.Url, headers: { Authorization: "Bearer " + info.ApiKey } } } }, null, 2);
        //  The chats of Claude Desktop only start programs: mcp-remote (run by Node's npx) passes the calls on. (no space in the arguments: the app doesn't
        //  escape them on Windows)
        const desktopConfig = () => JSON.stringify({
            mcpServers: {
                [info.ConfigName]: {
                    command: "npx",
                    args: ["-y", "mcp-remote", info.Url, ...(info.Url.startsWith("http:") ? ["--allow-http"] : []), "--header", "Authorization:${AUTH_HEADER}"],
                    env: { AUTH_HEADER: "Bearer " + info.ApiKey },
                },
            },
        }, null, 2);
        const claudeCommand = () => "claude mcp add --scope user --transport http " + info.ConfigName + " " + info.Url + " --header \"Authorization: Bearer " + info.ApiKey + "\"";

        const urlE = el("code.aimcp-value.sw-selectable");
        const keyE = el("code.aimcp-value");
        const toolsE = el("p");
        const dotE = el("span.aimcp-dot");
        const statusTextE = el("span");
        const promptE = el("code.aimcp-value.sw-selectable");
        const render = () => {
            urlE.textContent = info.Url || "";
            keyE.textContent = info.ApiKey ? mask(info.ApiKey) : "";
            promptE.textContent = info.Prompt || "";
            toolsE.textContent = _T("Connect your AI agent (Claude Code, Codex, ...) to this MCP server ({0} tools): it answers this chat, its agents and the questions of its tools, as the AI model of the chat.", info.Tools,
                "First paragraph of the MCP dialog of an AI chat. {0} is the number of tools, ex: '8'. MCP is a protocol name, keep it.");
            dotE.classList.toggle("on", !!info.AgentConnected);
            statusTextE.textContent = info.AgentConnected
                ? _TF("An agent is connected", "Status in the MCP dialog of an AI chat: an external AI agent calls the MCP server now")
                : _TF("No agent is connected", "Status in the MCP dialog of an AI chat: no external AI agent called the MCP server lately");
        };
        render();

        const dice = new Sw.Button({
            Icon: "dice", Kind: "ghost", Small: true,
            Title: _TF("A new random address and API key: the old ones stop working, your agent needs the new configuration", "Tool tip of the dice button next to the url in the MCP dialog of an AI chat"),
            Label: _TF("New random address and API key", "Accessible name of the dice button next to the url in the MCP dialog of an AI chat"),
            OnClick: async () => {
                const ok = await Sw.Dialog.Confirm({
                    Title: _TF("Renew the MCP address and API key?", "Title of the confirmation before the MCP server of an AI chat gets a new random url and API key (MCP is a protocol name, keep it)"),
                    Text: _TF("The current url and API key stop working at once: every AI agent connected to it needs the new configuration.", "Text of the confirmation before the MCP server of an AI chat gets a new random url and API key"),
                    OkText: _TF("Renew", "Button of the confirmation that gives the MCP server of an AI chat a new random url and API key. A verb, short."),
                    Danger: true,
                });
                if (!ok)
                    return;
                //  (thrown: the button shows the reason)
                info = await call("McpRenew");
                render();
                Sw.Toast(_TF("New MCP address and API key: update your agent's configuration", "Toast after the MCP server of an AI chat got a new random url and API key (MCP is a protocol name, keep it)"), { Kind: "ok" });
            },
        });
        const keyMenu = new Sw.Button({
            Icon: "more", Kind: "ghost", Small: true,
            Title: _TF("Copy the API key, or a value made from it", "Tool tip of the menu button next to the API key in the MCP dialog of an AI chat"),
            Label: _TF("API key copy options", "Accessible name of the menu button next to the API key in the MCP dialog of an AI chat"),
            Menu: () => [
                { Text: _TF("Copy key", "Menu item of the MCP dialog of an AI chat that copies the API key"), Icon: "key", OnClick: () => copyKey(k => k, _TF("API key", "What the copy key menu item of the MCP dialog of an AI chat copies")) },
                { Text: _TF("Copy bearer value", "Menu item of the MCP dialog of an AI chat that copies the bearer authorization value (Bearer and the API key)"), Icon: "copy", Desc: "Bearer {key}", OnClick: () => copyKey(k => "Bearer " + k, _TF("bearer value", "What the copy bearer value menu item of the MCP dialog of an AI chat copies")) },
                { Text: _TF("Copy authorization header", "Menu item of the MCP dialog of an AI chat that copies the http authorization header with the API key"), Icon: "copy", Desc: "Authorization: Bearer {key}", OnClick: () => copyKey(k => "Authorization: Bearer " + k, _TF("authorization header", "What the copy authorization header menu item of the MCP dialog of an AI chat copies")) },
            ],
        });
        const copyConfig = new Sw.Button({
            Text: _TF("Copy config", "Button of the MCP dialog of an AI chat that copies an MCP client configuration (url and API key)"), Icon: "copy", Small: true,
            Title: _TF("Copy an MCP client configuration (Cursor, a .mcp.json file, ...) with the url and the API key", "Tool tip of the Copy config button of the MCP dialog of an AI chat"),
            OnClick: () => Sw.Clipboard.Copy(config(), { Secret: true, What: _TF("MCP client configuration", "What the Copy config button of the MCP dialog of an AI chat copies (MCP is a protocol name, keep it)") }),
        });
        const copyDesktop = new Sw.Button({
            Text: _TF("Copy Claude Desktop config", "Button of the MCP dialog of an AI chat that copies the configuration of the Claude Desktop app (a product name, keep it)"), Icon: "copy", Small: true,
            Title: _TF("Copy the configuration for claude_desktop_config.json (Settings, Developer, Edit config): the chats of the Claude app use the server through mcp-remote, which needs Node.js. The app's Code tab can use the Claude Code command instead.",
                "Tool tip of the Copy Claude Desktop config button of the MCP dialog of an AI chat. claude_desktop_config.json is a file, mcp-remote and Node.js are programs, keep them."),
            OnClick: () => Sw.Clipboard.Copy(desktopConfig(), { Secret: true, What: _TF("Claude Desktop configuration", "What the Copy Claude Desktop config button of the MCP dialog of an AI chat copies") }),
        });
        const copyCommand = new Sw.Button({
            Text: _TF("Copy Claude Code command", "Button of the MCP dialog of an AI chat that copies a command that adds the MCP server to Claude Code (a product name, keep it)"), Icon: "copy", Small: true,
            Title: _TF("Copy the command that adds this MCP server to Claude Code, also to the Code tab of the Claude app (claude mcp add ...)", "Tool tip of the Copy Claude Code command button of the MCP dialog of an AI chat"),
            OnClick: () => Sw.Clipboard.Copy(claudeCommand(), { Secret: true, What: _TF("Claude Code command", "What the Copy Claude Code command button of the MCP dialog of an AI chat copies") }),
        });

        //  Is an agent connected? (asked while the dialog is open)
        let open = true;
        const poll = async () => {
            while (open) {
                await new Promise(r => setTimeout(r, StatusEvery));
                if (!open)
                    break;
                try {
                    const now = await call("McpInfo");
                    if (!now.Running) {
                        info.AgentConnected = false;
                        statusTextE.textContent = _TF("The MCP server stopped", "Status in the MCP dialog of an AI chat when its MCP server ended (ex: unused for an hour). MCP is a protocol name, keep it.");
                        dotE.classList.remove("on");
                        continue;
                    }
                    info = now;
                    render();
                }
                catch {
                    //  (the next poll tries again)
                }
            }
        };
        poll();

        const v = await Sw.Dialog.Show({
            AutoDirty: false,
            Title: _TF("MCP agent", "Title of the dialog of an AI chat where an external AI agent is connected over MCP (MCP is a protocol name, keep it)"),
            Id: "aimcp.server",
            Wide: true,
            Content: el("div.aimcp", null,
                toolsE,
                el("div.aimcp-status", null, dotE, statusTextE),
                el("div.aimcp-rows", null,
                    el("span.aimcp-label", { text: _TF("MCP url", "Label of the url of the MCP server in the MCP dialog of an AI chat (MCP is a protocol name, keep it)") }), urlE,
                    el("span.aimcp-btns", null, dice.E, Sw.CopyButton({ Get: () => info.Url, What: _TF("MCP url", "What the copy button next to the url in the MCP dialog of an AI chat copies (MCP is a protocol name, keep it)") }).E),
                    el("span.aimcp-label", { text: _TF("API key", "Label of the (redacted) API key of the MCP server in the MCP dialog of an AI chat") }), keyE,
                    el("span.aimcp-btns", null, keyMenu.E),
                    el("span.aimcp-label", { text: _TF("Prompt", "Label of the text to give the external AI agent, in the MCP dialog of an AI chat") }), promptE,
                    el("span.aimcp-btns", null, Sw.CopyButton({ Get: () => info.Prompt, What: _TF("prompt", "What the copy button next to the prompt in the MCP dialog of an AI chat copies") }).E)),
                el("div.aimcp-actions", null, copyCommand.E, copyDesktop.E, copyConfig.E),
                el("p.aimcp-hint", { text: _TF("Add the server to your agent, then give it the prompt: it calls ChatNext and answers what you write here, until you tell it to stop.", "Hint in the MCP dialog of an AI chat. ChatNext is the name of a tool, keep it.") }),
                el("p.aimcp-hint", { text: _TF("The agent sees what this chat sees and uses the chat's tools as you. The url and the API key stay the same each time you start the server; the dice gives new ones.", "Hint in the MCP dialog of an AI chat. The dice is the button with a dice icon next to the url.") }),
                el("p.aimcp-hint", { text: _TF("The server stops with Stop, when you log out, or after an hour without use.", "Hint in the MCP dialog of an AI chat. Stop is the name of a button of the dialog.") })),
            Buttons: [
                { Text: _TF("Stop", "Button of the MCP dialog of an AI chat: stops the MCP server. A verb."), Kind: "danger", Value: "stop" },
                { Text: _TF("Close", "Button of the MCP dialog of an AI chat. A verb."), Kind: "primary", Value: null },
            ],
        });
        open = false;
        if (v === "stop")
            await stop();
    }

    Sw.AiMcp = { Info: info, Start: start, Stop: stop, Show: show };
    if (Sw.Chat)
        Sw.Chat.AddActions({ aiMcpServer });
})();
