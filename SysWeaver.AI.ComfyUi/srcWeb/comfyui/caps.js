/**
 * @file caps.js - the ComfyUI workflow capabilities page (caps.html?<workflow name>, entry `comfyCapsMain`).
 * Classic script loaded with `<script defer>` after ../sw/core.js, ../sw/ui.js and ../edit/Edit.js; started from `<body data-sw-main>`.
 *
 * A Design v2 dash page (Sw.PageLayout) for one workflow of ComfyUiApiService (the Edit action of the workflows table):
 *  - the header: the workflow name, what the page is for, and the action *Download config* (Api/comfyui/DownloadWorkflowCaps: the json of
 *    the capabilities that are used, a download named "<workflow>.json", to embed it as srcData/Workflows/<workflow>.json);
 *  - the card *Capabilities*: every value that is used, where it comes from (*Embedded*, *Override* or *None*), and for a value an admin
 *    override changed, the embedded value after it;
 *  - the card *Override* (only for users who may call Api/comfyui/SetWorkflowCapsOverride: Admin, Ops): the object editor (Sw.Edit) of
 *    SysWeaver.AI.ComfyWorkflowCaps without its Workflow member, filled with the values that are used; *Save override* stores them
 *    (SetWorkflowCapsOverride), *Remove override* goes back to the embedded configuration (DeleteWorkflowCapsOverride, asks first),
 *    *Use embedded values* fills the editor with the embedded configuration. Unsaved changes ask before leaving (Sw.Page.SetDirty).
 *
 * Globals defined: `comfyCapsMain`.
 * Library globals used: `Sw.Edit` (edit/Edit.js, the object editor).
 */

/** The url of the ComfyUI api's, relative to this page */
const comfyCapsApi = "../Api/comfyui/";

/** The server type of the capabilities (the editor's type) */
const comfyCapsType = "SysWeaver.AI.ComfyWorkflowCaps";

/** The dirty key of the override editor (Sw.Page.SetDirty) */
const comfyCapsDirtyKey = "comfyCaps";

/**
 * The values of a capabilities object, in the order they are shown.
 * @returns {Array<{Key: string, Label: string}>} The keys and labels.
 */
function comfyCapsFields() {
    return [
        { Key: "MaxDuration", Label: _TF("Longest result", "Label of the longest audio or video a ComfyUI workflow makes, on the workflow capabilities page") },
        { Key: "MinWidth", Label: _TF("Smallest width", "Label of the smallest image width of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "MinHeight", Label: _TF("Smallest height", "Label of the smallest image height of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "MaxWidth", Label: _TF("Largest width", "Label of the largest image width of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "MaxHeight", Label: _TF("Largest height", "Label of the largest image height of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "MaxPixels", Label: _TF("Most pixels", "Label of the largest number of pixels (width x height) of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "Multiple", Label: _TF("Size multiple", "Label of the multiple a ComfyUI workflow rounds the width and height to, on the workflow capabilities page") },
        { Key: "MaxAspect", Label: _TF("Largest aspect ratio", "Label of the largest aspect ratio of a ComfyUI workflow, on the workflow capabilities page") },
        { Key: "Sizes", Label: _TF("Best sizes", "Label of the image sizes a ComfyUI model is made for, on the workflow capabilities page") },
        { Key: "TrueTransparency", Label: _TF("True transparency", "Label of whether a ComfyUI workflow makes a real alpha channel, on the workflow capabilities page") },
        { Key: "Notes", Label: _TF("Notes", "Label of the notes about a ComfyUI workflow, on the workflow capabilities page") },
    ];
}

/**
 * A value of a capabilities object for people.
 * @param {?object} caps - The capabilities (null: none).
 * @param {string} key - The member name.
 * @returns {string} The text ("Not limited" for 0, "-" for an empty text).
 */
function comfyCapsText(caps, key) {
    const v = caps ? caps[key] : null;
    /** Whole numbers without decimals, others with up to 2 */
    const num = n => Sw.Format.Number(n, Number.isInteger(n) ? 0 : 2);
    const notLimited = _TF("Not limited", "A capability of a ComfyUI workflow that has no limit, on the workflow capabilities page");
    switch (key) {
        case "MaxDuration":
            return v > 0 ? _T("{0} s", num(v), "A duration in seconds on the ComfyUI workflow capabilities page. {0} is the number") : notLimited;
        case "MinWidth":
        case "MinHeight":
        case "MaxWidth":
        case "MaxHeight":
            return v > 0 ? _T("{0} px", Sw.Format.Number(v, 0), "A size in pixels on the ComfyUI workflow capabilities page. {0} is the number") : notLimited;
        case "MaxPixels":
            return v > 0 ? _T("{0} MP", Sw.Format.Number(v / 1000000, 2), "A number of mega pixels on the ComfyUI workflow capabilities page. {0} is the number") : notLimited;
        case "Multiple":
            return v > 0 ? Sw.Format.Number(v, 0) : _TF("From the workflow", "The size multiple of a ComfyUI workflow when it is found in the workflow, on the workflow capabilities page");
        case "MaxAspect":
            return v > 0 ? _T("{0}:1", num(v), "An aspect ratio on the ComfyUI workflow capabilities page. {0} is the long side divided by the short side") : notLimited;
        case "Sizes":
            return (v && v.length) ? v.join(", ") : "-";
        case "TrueTransparency":
            return v ? _TF("Yes", "A ComfyUI workflow makes a true transparent result") : _TF("No", "A ComfyUI workflow doesn't make a true transparent result");
        default:
            return v ? String(v) : "-";
    }
}

/**
 * Where the capabilities come from, for people.
 * @param {object} info - The capabilities of the workflow (ComfyWorkflowCapsInfo).
 * @returns {string} The text.
 */
function comfyCapsSource(info) {
    if (info.Override)
        return _TF("An admin override is used", "Where the capabilities of a ComfyUI workflow come from: an admin changed them");
    if (info.Embedded)
        return _TF("The embedded configuration is used", "Where the capabilities of a ComfyUI workflow come from: the configuration built into the service");
    return _TF("No configuration: nothing is limited", "The capabilities of a ComfyUI workflow when it has no configuration");
}

/**
 * The card with every value that is used; a value an override changed shows the embedded value after it.
 * @param {object} info - The capabilities of the workflow (ComfyWorkflowCapsInfo).
 * @returns {object} The card.
 */
function comfyCapsCard(info) {
    const changed = new Set(info.Overridden || []);
    const facts = Sw.Facts({
        Card: false,
        Label: _TF("Capabilities", "Title of the card with the capabilities of a ComfyUI workflow"),
    });
    for (const f of comfyCapsFields()) {
        const fact = facts.Add({ Key: f.Key, Label: f.Label, Value: "" });
        const text = comfyCapsText(info.Effective, f.Key);
        if (changed.has(f.Key)) {
            const was = _T("(embedded: {0})", comfyCapsText(info.Embedded, f.Key), "After a capability an admin override changed: the value of the embedded configuration. {0} is the value");
            fact.ValueE.replaceChildren(Sw.el("span.ComfyCapsChanged", { text: text }), " ", Sw.el("span.ComfyCapsWas", { text: was }));
        } else
            fact.Set(text);
    }
    return Sw.Card({
        Title: _TF("Capabilities", "Title of the card with the capabilities of a ComfyUI workflow"),
        Sub: comfyCapsSource(info),
        Body: facts.E,
    });
}

/**
 * The card with the override editor (for users who may change the capabilities).
 * @param {object} info - The capabilities of the workflow (ComfyWorkflowCapsInfo).
 * @param {string} name - The workflow name.
 * @param {function(object):void} onChanged - Called with the new ComfyWorkflowCapsInfo after a save or a removal.
 * @returns {Promise<object>} The card.
 */
async function comfyCapsEditCard(info, name, onChanged) {
    const type = await Sw.Edit.GetType(comfyCapsType);
    if (!type)
        throw new Error(_TF("The capabilities type is unknown to the server", "Error on the ComfyUI workflow capabilities page"));
    //  The workflow is the one of the page: its member isn't edited
    const t = Object.assign({}, type, { Members: (type.Members || []).filter(m => m.Name !== "Workflow") });
    const opt = new Sw.Edit.Options();
    opt.Title = false;
    opt.Border = false;
    opt.Dev = false;
    const editor = new Sw.Edit(t, undefined, opt);
    await editor.SetObject(Object.assign({}, info.Effective));
    editor.Element.addEventListener("EditChange", () => Sw.Page.SetDirty(comfyCapsDirtyKey, _TF("The override of the workflow capabilities isn't saved", "Unsaved changes on the ComfyUI workflow capabilities page")));

    const save = new Sw.Button({
        Text: _TF("Save override", "Button that stores the edited capabilities of a ComfyUI workflow as an admin override"),
        Title: _TF("Use these capabilities instead of the embedded configuration", "Tool tip of the save override button on the ComfyUI workflow capabilities page"),
        Icon: "save",
        Kind: "primary",
        OnClick: async () => {
            if (!(await editor.Validate(true)))
                return;
            const caps = Object.assign({}, editor.GetObject(), { Workflow: name });
            const res = await Sw.Net.Send(comfyCapsApi + "SetWorkflowCapsOverride", caps);
            Sw.Page.SetDirty(comfyCapsDirtyKey, null);
            Sw.Toast(_T("The capabilities of {0} were saved", name, "Toast after an admin saved the capabilities of a ComfyUI workflow. {0} is the workflow name"), { Kind: "ok" });
            onChanged(res);
        },
    });
    const remove = new Sw.Button({
        Text: _TF("Remove override", "Button that removes the admin override of the capabilities of a ComfyUI workflow"),
        Title: _TF("Use the embedded configuration again", "Tool tip of the remove override button on the ComfyUI workflow capabilities page"),
        Icon: "trash",
        Kind: "danger",
        Disabled: info.Override ? false : _TF("There is no override: the embedded configuration is used", "Why the remove override button of the ComfyUI workflow capabilities page is disabled"),
        OnClick: async () => {
            const ok = await Sw.Cells.ConfirmDanger({
                Title: _TF("Remove the override?", "Title of the dialog that asks before the override of a ComfyUI workflow's capabilities is removed"),
                Item: name,
                Text: _TF("The workflow uses its embedded configuration again.", "Text of the dialog that asks before the override of a ComfyUI workflow's capabilities is removed"),
                OkText: _TF("Remove override", "Button that removes the admin override of the capabilities of a ComfyUI workflow"),
            });
            if (!ok)
                return;
            const res = await Sw.Net.Send(comfyCapsApi + "DeleteWorkflowCapsOverride", name);
            Sw.Page.SetDirty(comfyCapsDirtyKey, null);
            Sw.Toast(_T("{0} uses its embedded configuration", name, "Toast after the override of a ComfyUI workflow's capabilities was removed. {0} is the workflow name"), { Kind: "ok" });
            onChanged(res);
        },
    });
    const embedded = new Sw.Button({
        Text: _TF("Use embedded values", "Button that fills the capabilities editor with the embedded configuration of a ComfyUI workflow"),
        Title: _TF("Fill the editor with the embedded configuration (saved when you select Save override)", "Tool tip of the use embedded values button on the ComfyUI workflow capabilities page"),
        Icon: "undo",
        Kind: "ghost",
        Disabled: info.Embedded ? false : _TF("The workflow has no embedded configuration", "Why the use embedded values button of the ComfyUI workflow capabilities page is disabled"),
        OnClick: async () => {
            await editor.SetObject(Object.assign({}, info.Embedded));
            Sw.Page.SetDirty(comfyCapsDirtyKey, _TF("The override of the workflow capabilities isn't saved", "Unsaved changes on the ComfyUI workflow capabilities page"));
        },
    });
    return Sw.Card({
        Title: _TF("Override", "Title of the card that edits the admin override of a ComfyUI workflow's capabilities"),
        Sub: _TF("Stored on this computer: every service on it uses the override. A request beyond the capabilities is refused.", "Sub title of the override card on the ComfyUI workflow capabilities page"),
        Body: [editor.Element, Sw.el("div.ComfyCapsButtons", {}, save.E, remove.E, embedded.E)],
    });
}

/**
 * Download the json of the capabilities that are used for a workflow (the server sends it as an attachment named "<workflow>.json"; a
 * link with the download attribute, so the page stays as it is).
 * @param {string} name - The workflow name.
 */
function comfyCapsDownload(name) {
    const a = Sw.el("a", { href: comfyCapsApi + "DownloadWorkflowCaps?" + encodeURIComponent(JSON.stringify(name)), download: name + ".json" });
    a.hidden = true;
    document.body.append(a);
    a.click();
    a.remove();
}

/**
 * Entry point of caps.html: the capabilities of the workflow named in the query ("caps.html?<workflow name>").
 * @returns {Promise<void>}
 */
function comfyCapsMain() {
    return Sw.Page.Main(async () => {
        const name = decodeURIComponent(location.search.substring(1).replace(/\+/g, " ")).trim();
        const page = Sw.PageLayout({
            Main: ".ComfyCaps",
            Type: "dash",
            MenuTitle: false,
            Title: name || _TF("Workflow capabilities", "Title of the ComfyUI workflow capabilities page without a workflow in the link"),
            Description: _TF("What the ComfyUI workflow can do: the longest audio or video, the supported resolutions and true transparency.", "Description of the ComfyUI workflow capabilities page"),
        });
        if (!name) {
            page.Add(Sw.StateView({
                Kind: "error",
                Title: _TF("No workflow in the link", "Error of the ComfyUI workflow capabilities page when the link names no workflow"),
                Text: _TF("Open a workflow from the ComfyUI workflows table.", "Text of the error of the ComfyUI workflow capabilities page when the link names no workflow"),
            }));
            return;
        }
        page.Header.AddAction(new Sw.Button({
            Text: _TF("Download config", "Button that downloads the capabilities of a ComfyUI workflow as a json file"),
            Title: _TF("Download the capabilities that are used as a json file (to embed it as srcData/Workflows/<name>.json)", "Tool tip of the download config button on the ComfyUI workflow capabilities page"),
            Icon: "download",
            OnClick: () => comfyCapsDownload(name),
        }));
        const [info, canEdit] = await Promise.all([
            Sw.Net.Send(comfyCapsApi + "GetWorkflowCaps", name),
            Sw.Access.CanCall(comfyCapsApi + "SetWorkflowCapsOverride"),
        ]);
        const area = Sw.el("div.sw-stack");
        page.Add(area);
        /**
         * Show the capabilities (again after a save or a removal).
         * @param {object} i - The capabilities of the workflow (ComfyWorkflowCapsInfo).
         * @returns {Promise<void>}
         */
        const show = async i => {
            const cards = [comfyCapsCard(i).E];
            if (canEdit === true)
                cards.push((await comfyCapsEditCard(i, name, r => show(r))).E);
            area.replaceChildren(...cards);
        };
        await show(info);
    });
}
