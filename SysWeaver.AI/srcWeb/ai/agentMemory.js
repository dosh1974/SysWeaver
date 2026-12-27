/**
 * @file ai/agentMemory.js - the page with what the AI agents have learned (ai/agentMemory.html): the table of all entries, a button that
 * downloads the memories of all agents as a json file, and one that uploads such a file. An uploaded file doesn't replace the memories: the
 * server merges it into them, agent by agent, with an AI; a dialog shows how far it is.
 *
 * Server (C# AiModelsService): `Api/aimodels/GetAgentMemoryTable`, `GetAgentMemoryJson`, `GetAgentMemoryMerge` and the file repository
 * "AgentMemory" of the file uploader. Each has its own role: a button is only shown to the users that may call its api.
 *
 * Globals defined: aiAgentMemoryMain.
 */
(() => {
    "use strict";

    const Sw = window.Sw;

    /** The file repository on the server (AiModelsService.AgentMemoryRepoKey) */
    const RepoName = "AgentMemory";

    /** How often the progress of a merge is asked for, in milliseconds */
    const PollTime = 1000;

    /**
     * The url of an api of the AiModelsService.
     * @param {string} method The method.
     * @returns {string} The url, relative to this page.
     */
    const apiUrl = method => "../Api/aimodels/" + method;

    /**
     * What happened, or happens, with the memory of an agent.
     * @param {object} agent The state (C# AiAgentMemoryMergeAgent).
     * @returns {string} A line.
     */
    function agentText(agent) {
        switch (agent.State) {
            case "waiting":
                return _TF("Waiting", "State of the merge of an AI agent's memory: it comes later");
            case "merging":
                return _T("The AI is merging {0} entries with {1} from the file", agent.Before, agent.Uploaded, "State of the merge of an AI agent's memory. {0} is the number of entries it has, {1} the number in the uploaded file");
            case "merged":
                return _T("Merged: {0} entries and {1} from the file are {2} now", agent.Before, agent.Uploaded, agent.After, "Result of the merge of an AI agent's memory. {0} is the number of entries it had, {1} the number in the uploaded file, {2} the number it has now");
            case "added":
                return _T("New here: {0} entries added", agent.After, "Result of the merge of an AI agent's memory that was empty before. {0} is the number of entries it has now");
            case "same":
                return _TF("Unchanged: everything in the file was here already", "Result of the merge of an AI agent's memory when there was nothing new in the uploaded file");
            default:
                return _T("Failed, the memory is as it was: {0}", agent.Error || "", "Result of the merge of an AI agent's memory. {0} is the error message");
        }
    }

    /**
     * Show the merge that runs until it is done, then load the table again.
     * @param {Sw.Table} table The table.
     */
    async function showMerge(table) {
        const el = Sw.el;
        const status = el("p.sw-dialog-text", { attrs: { role: "status" } });
        const list = el("div", { style: { overflow: "auto", minHeight: "6em" } });
        let open = true;
        const dialog = Sw.Dialog.Open({
            Title: _TF("Merge agent memory", "Title of a dialog that shows how an uploaded file is merged into the memories of the AI agents"),
            Id: "ai-agent-memory-merge", Icon: "upload", Wide: true, Grow: list,
            Content: el("div", { style: { display: "flex", flexDirection: "column", minHeight: 0 } }, status, list),
            Buttons: [{ Text: _TF("Close", "Text of a button that closes a dialog"), Value: null }],
            OnClose: () => open = false,
        });
        for (; ;) {
            const merge = await Sw.Net.Get(apiUrl("GetAgentMemoryMerge"), { Reload: true });
            const done = merge.Agents.filter(x => x.State !== "waiting" && x.State !== "merging").length;
            const failed = merge.Agents.filter(x => x.State === "failed").length;
            status.textContent = merge.Error ? _T("{0} can't be used: {1}", merge.File, merge.Error, "{0} is the name of an uploaded file, {1} is the reason why it can't be used")
                : merge.Running ? _T("{0}: {1} of {2} agents are done. It goes on when this is closed.", merge.File, done, merge.Agents.length, "Progress of a merge. {0} is the name of an uploaded file, {1} how many AI agents are done, {2} how many there are")
                    : failed ? _T("{0}: finished, {1} of {2} agents failed. Upload the file again to try those once more.", merge.File, failed, merge.Agents.length, "Result of a merge. {0} is the name of an uploaded file, {1} how many AI agents failed, {2} how many there are")
                        : _T("{0}: finished, {1} agents.", merge.File, merge.Agents.length, "Result of a merge. {0} is the name of an uploaded file, {1} is the number of AI agents");
            list.replaceChildren(...merge.Agents.map(x => el("div", { style: { padding: "0.35em 0" } }, el("strong", x.Name), el("div", agentText(x)))));
            if (!merge.Running) {
                table.UpdateNow();
                if (!open && (merge.Error || failed))
                    Sw.Fail(status.textContent);
                else if (!open)
                    Sw.Info(status.textContent);
                return dialog;
            }
            await new Promise(resolve => setTimeout(resolve, PollTime));
        }
    }

    /**
     * Let the user choose a file and upload it.
     * @param {Sw.Table} table The table.
     */
    async function upload(table) {
        const files = await Sw.Upload.Pick({ Accept: ".json,application/json" });
        if (!files || !files.length)
            return;
        const go = await Sw.Dialog.Confirm(
            _TF("Merge agent memory?", "Title of a question before an uploaded file is merged into the memories of the AI agents"),
            _T("An AI merges \"{0}\" into what the agents know here, one request for each agent that both have. This costs AI credit and changes the memories of all users. Download the memory first if you want to keep it as it is.", files[0].name, "Question before an uploaded file is merged into the memories of the AI agents. {0} is the name of the file"),
            _TF("Merge", "Text of a button that merges an uploaded file into the memories of the AI agents"));
        if (!go)
            return;
        const result = await Sw.Upload.Files(RepoName, files);
        const status = result.Error ? null : result.Status[0];
        if (status !== Sw.Upload.Status.None) {
            Sw.Fail(result.Error ? Sw.ErrorMessage(result.Error) : Sw.Upload.StatusText(status));
            return;
        }
        await showMerge(table);
    }

    /**
     * Run the work of a button and show its error.
     * @param {function(): Promise<*>} work The work.
     */
    async function guarded(work) {
        try {
            await work();
        }
        catch (e) {
            Sw.Fail(Sw.ErrorMessage(e));
        }
    }

    /**
     * Add the buttons to the tool bar of the table, those that the user may use.
     * @param {Sw.Table} table The table.
     */
    async function addTools(table) {
        const [canDownload, canUpload] = await Promise.all([Sw.Access.CanCall(apiUrl("GetAgentMemoryJson")), Sw.Access.CanCall(apiUrl("GetAgentMemoryMerge"))]);
        if (canDownload)
            table.AddTool({
                Text: _TF("Download memory", "Text of a button that downloads what all AI agents have learned as a file"),
                Title: _TF("Download the memories of all agents as a json file", "Tool tip of a button that downloads what all AI agents have learned as a file"),
                Icon: "braces",
                OnClick: () => Sw.Net.Download(apiUrl("GetAgentMemoryJson"), "AgentMemory.json"),
            });
        if (canUpload) {
            table.AddTool({
                Text: _TF("Upload memory", "Text of a button that uploads a file with what AI agents have learned"),
                Title: _TF("Upload a downloaded agent memory: an AI merges it into the memories here", "Tool tip of a button that uploads a file with what AI agents have learned"),
                Icon: "upload",
                OnClick: () => guarded(() => upload(table)),
            });
            //  A merge that was started before (another tab, a reload) is shown again
            const merge = await Sw.Net.Get(apiUrl("GetAgentMemoryMerge"), { Reload: true });
            if (merge.Running)
                guarded(() => showMerge(table));
        }
    }

    /** Page entry of ai/agentMemory.html. */
    window.aiAgentMemoryMain = async function () {
        //  Opened on its own (not in the app): the standard page margin (explore/table.css)
        if (window.top === window.self)
            document.documentElement.classList.add("sw-table-alone");
        const name = _TF("AI agent memory", "Title of the page with what the AI agents have learned");
        document.title = name;
        const removeLoader = Sw.Page.Loading();
        try {
            const table = await Sw.Table.Create({ Url: apiUrl("GetAgentMemoryTable"), Name: name, Page: true, OnFirstLoad: removeLoader });
            await addTools(table);
        }
        catch (e) {
            removeLoader();
            Sw.Fail(Sw.ErrorMessage(e), true);
        }
    };
})();
