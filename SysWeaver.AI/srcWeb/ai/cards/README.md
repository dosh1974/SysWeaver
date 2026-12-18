# cards

[⬆ ai](../README.md)

> Card templates of the AI model tables, served as `ai/cards/models.html`.

| | |
|---|---|
| **Project** | [SysWeaver.AI](../../../README.md) |
| **Kind** | Card templates |

## Purpose

The model row types point at these templates with `[TableDataCard]`, so the model tables of `AiModelsService` (`GetLlmModelTable`, `GetImageModelTable`, `GetModelCatalogTable`) can show each model as a card (the "Card templates" section of the [explore README](../../../../SysWeaver.HttpServer.ExploreModule/srcWeb/explore/README.md#card-templates-card) describes the format). At build time the file is Brotli compressed into `web/ai/cards/` and embedded (see [srcWeb](../../README.md)).

## Contents

| Item | Description |
|---|---|
| [`models.html`](models.html) | Card templates, not a page: `llm` ([`AiLlmModelEntry`](../../../AiModelEntries.cs), cards by default: the provider's logo in the tile, id, service, description, features, name, reasoning efforts, token limits and costs; a used model also gets a "Used" badge, its spend, requests, last use, token counts and last user), `info` ([`AiModelCatalogEntry`](../../../AiModelCatalogEntry.cs), the AI model catalog, table by default: whether a service of the provider blocks the model (and which), id, provider, features, costs, name, reasoning efforts and token limits) and `image` ([`AiImageModelEntry`](../../../AiModelEntries.cs), table by default: the provider's logo in the tile (`AiServiceBase.IconUrl`, `ai/icons/<provider>.svg`), id, service, description, name, whether it can edit and owner; a used model also gets a "Used" badge, its image count, last use and last user). A used model is a marked row (`Used`, `[TableDataMarkRow]`), so its card also has the accent outline. A model that the service doesn't allow (`Blocked`) grades its card as danger (`data-level="${Blocked}" data-danger="1"`): a red frame and tint ([`models.css`](models.css)), a "Blocked" badge and a red line |

## Relationships

- **Part of:** [SysWeaver.AI](../../../README.md)
- **Used by:** `explore/table.js` of [SysWeaver.HttpServer.ExploreModule](../../../../SysWeaver.HttpServer.ExploreModule/README.md) (loads the templates)
