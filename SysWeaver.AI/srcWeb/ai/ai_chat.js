/**
 * @file ai_chat.js - extends the chat client (`chat/chat.js`) for AI chats: the model dialog and the status line (served as `ai/ai_chat.js`).
 *
 * Loading: by the chat client, before it shows an AI chat (the Join response of an AI chat names it in `Scripts`). Needs `Sw` (sw/core.js,
 * sw/ui.js) and `Sw.Chat` (chat/chat.js).
 *
 * Registers the function of a chat menu item (Sw.Chat.AddActions, C# ChatMenuItem.Action):
 * - `modelSelect(view)` shows a dialog with the models that the user can select in the chat, and changes the model.
 *
 * Shows the model, the reasoning level and the cost of the conversation in the text box of every AI chat that has it on (Sw.Chat.OnChat, C#
 * AiChatModelOptions.StatusLine): `Api/aimodels/GetAiChatStatus` (the chat id) answers an AiChatStatus, or null for no status line.
 *
 * Remembers the model and the reasoning level that the user selected, per chat id (localStorage `SysWeaver.Chat.AiModel.<chat id>`), and selects
 * them again when the chat is opened (ex: after a new login). The server only does that for private chats.
 *
 * Server (C# AiModelsService): `Api/aimodels/GetAiChatModels` (the chat id) answers an AiChatModels, `Api/aimodels/SetAiChatModel`
 * ({ ChatId, ModelId, Service, Reasoning }) changes the model (validated by the server) and tells the clients that the chat menu changed.
 */
(() => {
    "use strict";

    const Sw = window.Sw;
    const el = Sw.el;

    /** Why a model can't be selected (C# AiChatModelBlocks). */
    const Blocks = Object.freeze({ None: 0, Provider: 1, Features: 2 });

    /** The values of the reasoning levels in the chat menu (C# AiReasoning names), the index is the value. */
    const ReasoningValues = Object.freeze(["None", "Minimal", "Low", "Medium", "High", "ExtraHigh", "Max"]);

    /** The id of the menu items that set the reasoning level (C# AiServiceBase.ReasoningKey). */
    const ReasoningKey = "AiReasoning";

    /** A list with more models than this gets a filter box. */
    const FilterFrom = 8;

    /**
     * The names of the reasoning efforts, the index is the value (C# AiReasoning).
     * @returns {string[]} The names.
     */
    const reasoningNames = () => [
        _TF("None", "Name of a reasoning level of an AI model: it answers without thinking first"),
        _TF("Minimal", "Name of a reasoning level of an AI model: it thinks as little as it can before it answers"),
        _TF("Low", "Name of a reasoning level of an AI model: it thinks a little before it answers"),
        _TF("Medium", "Name of a reasoning level of an AI model: it thinks a medium amount before it answers"),
        _TF("High", "Name of a reasoning level of an AI model: it thinks a lot before it answers"),
        _TF("Extra high", "Name of a reasoning level of an AI model: it thinks more than on the level High before it answers"),
        _TF("Max", "Name of a reasoning level of an AI model: it thinks as much as it can before it answers"),
    ];

    /**
     * The names of the model features that matter to a user (C# AiModelFeatures), in the order they are shown.
     * @returns {Object<string, string>} The names by feature tag.
     */
    const featureNames = () => ({
        text: _TF("Text", "Name of a capability of an AI model: it understands text"),
        image: _TF("Images", "Name of a capability of an AI model: it understands images"),
        audio: _TF("Audio", "Name of a capability of an AI model: it understands audio"),
        video: _TF("Video", "Name of a capability of an AI model: it understands video"),
        pdf: _TF("PDF documents", "Name of a capability of an AI model: it understands PDF documents"),
        reasoning: _TF("Reasoning", "Name of a capability of an AI model: it can think before it answers"),
        tools: _TF("Tools", "Name of a capability of an AI model: it can call tools"),
        "image-out": _TF("Creates images", "Name of a capability of an AI model: it can create images"),
        "audio-out": _TF("Creates audio", "Name of a capability of an AI model: it can create audio"),
        "video-out": _TF("Creates video", "Name of a capability of an AI model: it can create video"),
    });

    /**
     * The names of some features.
     * @param {?string} features Comma separated feature tags.
     * @returns {string} The names that are known, comma separated.
     */
    function featureText(features) {
        const tags = new Set((features || "").split(","));
        return Object.entries(featureNames()).filter(([tag]) => tags.has(tag)).map(([, name]) => name).join(", ");
    }

    /**
     * Format a cost.
     * @param {?number} usd The cost in USD.
     * @returns {string} The text, ex: "$0.25", "-" if it isn't known.
     */
    function costText(usd) {
        if (usd === null || usd === undefined)
            return "-";
        //  (small costs keep their significant digits, ex: $0.0125)
        return "$" + (usd >= 0.1 || usd === 0 ? usd.toFixed(2) : String(Number(usd.toPrecision(3))));
    }

    /**
     * Format a number of tokens.
     * @param {?number} count The number.
     * @returns {string} The text, ex: "922 000", "-" if it isn't known.
     */
    const tokenText = count => count ? Sw.Format.Number(count, 0) : "-";

    /**
     * Format a day.
     * @param {?string} day The day, "yyyy-MM-dd".
     * @returns {string} The text in the user's date format, "-" if it isn't known.
     */
    const dayText = day => day ? Sw.Format.LocalText(new Date(day + "T00:00:00Z"), true) : "-";

    /**
     * What a model can do and costs, as the rows of its tool tip and of the dialog.
     * @param {object} models The AiChatModels.
     * @param {object} m The AiChatModel.
     * @returns {{Key: string, Label: string, Value: string, Title: string}[]} The rows.
     */
    function modelRows(models, m) {
        const perMillion = _TF("USD per million tokens", "Tool tip of a cost of an AI model");
        return [
            {
                Key: "Released", Label: _TF("Released", "Label of the day an AI model was released"), Value: dayText(m.Released),
                Title: _TF("The day the model was released, or was first seen if that isn't known", "Tool tip of the release day of an AI model"),
            },
            {
                Key: "Reference", Label: _TF("Reference cost", "Label of the cost in USD of a typical large request to an AI model, used to compare models"), Value: costText(m.ReferenceCost),
                Title: _T("What a request of {0} input, {1} cached input and {2} output tokens costs in USD: a single number to compare models by.",
                    tokenText(models.ReferenceInputTokens), tokenText(models.ReferenceCachedTokens), tokenText(models.ReferenceOutputTokens),
                    "Tool tip that explains the reference cost of an AI model. {0}, {1} and {2} are replaced by numbers of tokens."),
            },
            { Key: "Input", Label: _TF("Input", "Label of the cost of the input tokens of an AI model"), Value: costText(m.InputCost), Title: perMillion },
            { Key: "Cached", Label: _TF("Cached input", "Label of the cost of the cached input tokens of an AI model"), Value: costText(m.CachedInputCost), Title: perMillion },
            { Key: "Output", Label: _TF("Output", "Label of the cost of the output tokens of an AI model"), Value: costText(m.OutputCost), Title: perMillion },
            { Key: "MaxInput", Label: _TF("Max input", "Label of the highest number of tokens that an AI model can read"), Value: tokenText(m.InputTokenLimit), Title: _TF("The most tokens that the model can read", "Tool tip of the highest number of input tokens of an AI model") },
            { Key: "MaxOutput", Label: _TF("Max output", "Label of the highest number of tokens that an AI model can write"), Value: tokenText(m.OutputTokenLimit), Title: _TF("The most tokens that the model can write in an answer", "Tool tip of the highest number of output tokens of an AI model") },
        ];
    }

    /**
     * Why a model can't be selected now.
     * @param {object} m The AiChatModel.
     * @returns {string} The reason, empty if it can be selected.
     */
    function blockedText(m) {
        switch (m.Blocked) {
            case Blocks.Provider:
                return _TF("The conversation can't be moved to another AI provider. Clear the chat to use this model.", "Tool tip of an AI model that can't be selected because the chat has messages that were made with another provider");
            case Blocks.Features:
                return _T("The conversation has content that this model doesn't understand: {0}. Clear the chat to use it.", featureText(m.MissingFeatures),
                    "Tool tip of an AI model that can't be selected because the messages of the chat contain something that it can't read. {0} is replaced by a list of features, ex: Images");
        }
        return "";
    }

    /**
     * The tool tip of a model: why it can't be selected, its costs and its capabilities.
     * @param {object} models The AiChatModels.
     * @param {object} m The AiChatModel.
     * @returns {string} The text.
     */
    function modelTip(models, m) {
        const lines = modelRows(models, m).map(row => row.Label + ": " + row.Value);
        lines.push(_TF("Capabilities", "Label of the list of what an AI model can do") + ": " + (featureText(m.Features) || "-"));
        const blocked = blockedText(m);
        return (blocked ? blocked + "\n\n" : "") + lines.join("\n");
    }

    /** The content of the model dialog: a list of models, the details of the highlighted one and its reasoning level. */
    class ModelPicker {
        /**
         * @param {object} models The AiChatModels.
         */
        constructor(models) {
            const t = this;
            t.Models = models;
            const list = models.Models || [];
            /** @type {?object} The highlighted AiChatModel. */
            t.Selected = list.find(m => m.Current) || null;
            /** @type {?number} The wanted reasoning level: it stays when another model is highlighted that has it too. */
            t.Reasoning = models.Reasoning ?? null;

            t.ListC = Sw.SelectList({
                Label: _TF("AI models", "Accessible name of the list of AI models that can be selected"),
                Empty: { Icon: "search", Title: _TF("No model matches the filter", "Shown in place of a list of AI models when the filter text matches none of them") },
                OnSelect: key => {
                    //  (a filter may hide the highlighted model: it stays highlighted)
                    if (key !== null)
                        t.Select(list[key]);
                },
            });
            //  (the list takes the room of the dialog, modelSelect: it starts at 22rem, a short list as high as its rows)
            t.ListC.E.style.cssText = "flex-basis: " + Math.min(22, list.length * 3.6 + 0.2) + "rem; border: 1px solid var(--sw-border); border-radius: var(--sw-radius-md, 6px);";
            const filter = list.length <= FilterFrom ? null : new Sw.TextBox({
                Type: "search", Icon: "search", Clear: true,
                Placeholder: _TF("Filter", "Placeholder of a text box that filters the list of AI models"),
                AriaLabel: _TF("Filter the AI models", "Accessible name of a text box that filters the list of AI models"),
                OnInput: text => t.ShowList(text),
            });
            t.FactsE = el("div");
            t.TextE = el("div.sw-dialog-text");
            t.LevelC = new Sw.Select({
                Label: _TF("Reasoning level", "Label of a drop down that selects how much an AI model thinks before it answers"),
                Options: [], Value: null,
                OnChange: value => t.Reasoning = value,
            });
            t.E = el("div", { style: { gap: "var(--sw-space-4)" } }, filter ? filter.E : null, t.ListC.E, t.FactsE, t.TextE, t.LevelC.E);
            t.ShowList("");
            if (t.Selected)
                t.Select(t.Selected);
        }

        /**
         * Show the models that match a filter: every word is in the name, the id or the provider.
         * @param {string} filter The filter text.
         */
        ShowList(filter) {
            const t = this;
            const words = filter.toLowerCase().split(/\s+/).filter(x => x);
            const items = [];
            t.Models.Models.forEach((m, key) => {
                const text = (m.Name + " " + m.Id + " " + m.Provider).toLowerCase();
                if (!words.every(word => text.includes(word)))
                    return;
                items.push({
                    Key: key,
                    //  (an image: the icons of the providers have their own colours)
                    Icon: m.Icon ? el("img", { src: new URL(m.Icon, Sw.Url.Root + "chat/").href, alt: "", style: { width: "20px", height: "20px", flex: "none" } }) : null,
                    Text: m.Name,
                    Sub: m.Name === m.Id ? m.Provider : m.Provider + " · " + m.Id,
                    Meta: costText(m.ReferenceCost),
                    Status: m.Current ? _TF("In use", "Mark of the AI model that the chat uses now, in a list of models") : null,
                    Title: modelTip(t.Models, m),
                    Disabled: m.Blocked !== Blocks.None,
                });
            });
            t.ListC.SetItems(items);
            for (const row of t.ListC.ListE.children)
                Sw.Hint.Attach(row);
            const selected = t.Models.Models.indexOf(t.Selected);
            if (items.some(x => x.Key === selected))
                t.ListC.Set(selected, true);
        }

        /**
         * Show the details of the highlighted model and its reasoning levels.
         * @param {object} m The AiChatModel.
         */
        Select(m) {
            const t = this;
            t.Selected = m;
            t.FactsE.replaceChildren(Sw.Facts({ Label: m.Name, Items: modelRows(t.Models, m) }).E);
            t.TextE.replaceChildren(
                el("div", null, el("b", { text: m.Name }), " (" + m.Provider + ")"),
                el("div", null, _TF("Capabilities", "Label of the list of what an AI model can do") + ": " + (featureText(m.Features) || "-")));
            if (m.Description)
                t.TextE.append(el("div", { text: m.Description }));
            const names = reasoningNames();
            const levels = m.ReasoningLevels || [];
            t.LevelC.SetOptions(levels.map(level => ({ Value: level, Label: names[level] })), t.Level());
            t.LevelC.SetDisabled(!levels.length, _TF("The reasoning level of this model can't be selected", "Tool tip of a disabled drop down with the reasoning levels of an AI model"));
        }

        /** Scroll the highlighted model into view (once the list is shown). */
        Reveal() {
            const row = this.ListC.Row(this.ListC.Get());
            if (row)
                row.scrollIntoView({ block: "center" });
        }

        /**
         * The reasoning level to use with the highlighted model.
         * @returns {?number} The wanted level, or the closest that the model has (the higher of two), null if it has none.
         */
        Level() {
            const levels = this.Selected ? this.Selected.ReasoningLevels || [] : [];
            if (!levels.length)
                return null;
            //  (a chat whose model has no levels has no wanted one)
            const wanted = this.Reasoning ?? 2;
            return levels.reduce((best, x) => Math.abs(x - wanted) <= Math.abs(best - wanted) ? x : best);
        }
    }

    /**
     * The localStorage key of the selection of a chat.
     * @param {Sw.Chat.ChatView} view The chat.
     * @returns {string} The key.
     */
    const selectionKey = view => "SysWeaver.Chat.AiModel." + view.ChatId;

    /**
     * Remember what the user selected in a chat.
     * @param {Sw.Chat.ChatView} view The chat.
     * @param {{ModelId: ?string, Service: ?string, Reasoning: ?number}} changes The selected values, the other ones are kept.
     */
    function saveSelection(view, changes) {
        Sw.Storage.Local.SetJson(selectionKey(view), { ...Sw.Storage.Local.GetJson(selectionKey(view), null), ...changes });
    }

    /**
     * Select the remembered model and reasoning level of a chat. The server ignores what can't be selected (ex: a removed model): the chat then
     * keeps its own, the selection stays remembered.
     * @param {Sw.Chat.ChatView} view The chat.
     * @returns {Promise<void>} Resolves when it's done.
     */
    async function restoreSelection(view) {
        const saved = Sw.Storage.Local.GetJson(selectionKey(view), null);
        if (!saved)
            return;
        try {
            await Sw.Net.Send(Sw.Url.Root + "Api/aimodels/SetAiChatModel", {
                ChatId: view.ChatId, ModelId: saved.ModelId ?? null, Service: saved.Service ?? null, Reasoning: saved.Reasoning ?? null, Restore: true,
            });
        }
        catch (e) {
            console.warn("AI chat: failed to restore the model: " + (e.Reason || e.message));
        }
    }

    /**
     * Select the model of an AI chat in a dialog.
     * @param {Sw.Chat.ChatView} view The chat.
     * @returns {Promise<void>} Resolves when the dialog is closed.
     */
    async function modelSelect(view) {
        const api = method => Sw.Url.Root + "Api/aimodels/" + method;
        let models;
        try {
            models = await Sw.Net.Send(api("GetAiChatModels"), view.ChatId);
        }
        catch (e) {
            Sw.Fail(_T("Failed to get the AI models: {0}", e.Reason || e.message, "Error message shown when the list of AI models can't be loaded. {0} is replaced by the reason."));
            return;
        }
        const picker = new ModelPicker(models);
        /** The button that changes the model: disabled while an answer is pending (ex: a message from another tab or by voice). */
        const use = {
            Text: _TF("Use model", "The text of the button that makes a chat use the highlighted AI model"), Kind: "primary", Value: true,
            Disabled: view.IsAnswering() ? view.AnsweringText : false,
            OnClick: async () => {
                const m = picker.Selected;
                const level = picker.Level();
                try {
                    await Sw.Net.Send(api("SetAiChatModel"), { ChatId: view.ChatId, ModelId: m.Id, Service: m.Service, Reasoning: level });
                }
                catch (e) {
                    Sw.Fail(_T("Failed to change the AI model: {0}", e.Reason || e.message, "Error message shown when the AI model of a chat can't be changed. {0} is replaced by the reason."));
                    return false;
                }
                //  (a model without levels: the level for other models is kept)
                saveSelection(view, { ModelId: m.Id, Service: m.Service, ...(level === null ? null : { Reasoning: level }) });
                Sw.Toast(_T("The chat uses {0}", m.Name, "Message shown when the AI model of a chat was changed. {0} is replaced by the name of the model."), { Kind: "success" });
                return undefined;
            },
        };
        const stop = view.OnAnswering(answering => use.Button && use.Button.SetDisabled(answering, view.AnsweringText));
        await Sw.Dialog.Show({
            Title: _TF("Select the AI model", "Title of a dialog where the user selects the AI model of a chat"),
            Id: "ai.model",
            Wide: true,
            //  (nothing is lost when it is closed: the filter and the highlighted model are no unsaved changes)
            AutoDirty: false,
            Content: picker.E,
            Grow: picker.ListC.E,
            Focus: picker.ListC.ListE,
            OnShow: () => picker.Reveal(),
            OnClose: stop,
            Buttons: [
                { Text: _TF("Cancel", "The text of a button on a dialog that when pressed will close the dialog without performing the action"), Value: null },
                use,
            ],
        });
    }

    /**
     * The text of the status line.
     * @param {object} status The AiChatStatus.
     * @returns {string} Ex: "GPT-6 Luna · Low · $0.0125".
     */
    function statusText(status) {
        const parts = [status.ModelName];
        if (status.Reasoning !== null && status.Reasoning !== undefined)
            parts.push(reasoningNames()[status.Reasoning]);
        //  (some of the used models have an unknown cost: at least this much)
        parts.push((status.CostIncomplete ? "≥ " : "") + costText(status.Cost));
        return parts.join(" · ");
    }

    /**
     * Show the status line of an AI chat in its text box and keep it up to date.
     * @param {Sw.Chat.ChatView} view The chat.
     * @returns {Promise<void>} Resolves when it's shown.
     */
    async function showStatus(view) {
        if (!view.Composer)
            return;
        let running = false, again = false;
        const update = async () => {
            //  (one request at a time: a change during it is read after it)
            again = true;
            if (running)
                return;
            running = true;
            try {
                while (again) {
                    again = false;
                    const status = await Sw.Net.Send(Sw.Url.Root + "Api/aimodels/GetAiChatStatus", view.ChatId);
                    view.Composer.SetNote(status ? statusText(status) : null);
                }
            }
            catch (e) {
                console.warn("AI chat: failed to get the status: " + (e.Reason || e.message));
            }
            finally {
                running = false;
            }
        };
        view.On("aistatus", update);
        view.On("menus", update);
        await update();
    }

    Sw.Chat.AddActions({ modelSelect });
    Sw.Chat.OnChat(async view => {
        view.OnValue((key, value) => {
            const level = ReasoningValues.indexOf(value);
            if (key === ReasoningKey && level >= 0)
                saveSelection(view, { Reasoning: level });
        });
        await restoreSelection(view);
        await showStatus(view);
    });
})();
