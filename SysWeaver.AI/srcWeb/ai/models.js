/**
 * @file ai/models.js - the pages with the AI model tables that have a button to download the model catalog (ai/models.html).
 *
 * Url parameter `table`: "llm" (the default, the language models of all AI services) or "catalog" (the AI model catalog).
 * Server (C# AiModelsService): `Api/aimodels/GetLlmModelTable`, `Api/aimodels/GetModelCatalogTable` and, for the button,
 * `Api/aimodels/GetModelCatalogJson`. Each has its own role: the button is only shown to the users that may call its api.
 *
 * Globals defined: aiModelsMain.
 */
(() => {
    "use strict";

    const Sw = window.Sw;

    /**
     * The url of an api of the AiModelsService.
     * @param {string} method The method.
     * @returns {string} The url, relative to this page.
     */
    const apiUrl = method => "../Api/aimodels/" + method;

    /**
     * Add the button that downloads the model catalog to the tool bar of a table, if the user may download it.
     * @param {Sw.Table} table The table.
     */
    async function addDownload(table) {
        const url = apiUrl("GetModelCatalogJson");
        if (!await Sw.Access.CanCall(url))
            return;
        table.AddTool({
            Text: _TF("Download catalog", "Text of a button that downloads the list of all known AI models with their features and costs as a file"),
            Title: _TF("Download the current AI model catalog (the features, limits and costs of the models of all providers) as a json file", "Tool tip of a button that downloads the list of all known AI models as a file"),
            Icon: "braces",
            OnClick: () => Sw.Net.Download(url, "AiModels.json"),
        });
    }

    /** Page entry of ai/models.html. */
    window.aiModelsMain = async function () {
        //  Opened on its own (not in the app): the standard page margin (explore/table.css)
        if (window.top === window.self)
            document.documentElement.classList.add("sw-table-alone");
        const isCatalog = Sw.Url.Get("table") === "catalog";
        const name = isCatalog ? _TF("Model catalog", "Title of the page with a table of all known AI models") : _TF("LLM models", "Title of the page with a table of the large language models of the AI services");
        document.title = name;
        const removeLoader = Sw.Page.Loading();
        try {
            const table = await Sw.Table.Create({
                Url: apiUrl(isCatalog ? "GetModelCatalogTable" : "GetLlmModelTable"), Name: name, Page: true, OnFirstLoad: removeLoader,
            });
            await addDownload(table);
        }
        catch (e) {
            removeLoader();
            Sw.Fail(Sw.ErrorMessage(e), true);
        }
    };
})();
