# srcData

[⬆ SysWeaver.AI](../README.md)

> The compiled AI model catalog, embedded into the assembly at build time.

| | |
|---|---|
| **Project** | [SysWeaver.AI](../README.md) |
| **Kind** | Embedded data |

## Purpose

The `EmbedLocal` target in [`SysWeaver.AI.csproj`](../SysWeaver.AI.csproj) passes the files in this folder to Compress (`_tools/compress`, Brotli) with `data/` as output and embeds `data/**/*.br`. The generated `data/` folder is not in the repository. At runtime [`AiModelCatalog`](../AiModelCatalog.cs) reads the resource `SysWeaver.AI.data.AiModels.json.br` as its starting point.

## Contents

| Item | Description |
|---|---|
| [`AiModels.json`](AiModels.json) | The compiled list: an object keyed by model id (sorted by provider and id), every model with `Provider`, `Name`, `Features` (comma separated tags, see [`AiModelFeatures`](../AiModelFeatures.cs)), `ReasoningEfforts` (comma separated, the provider's names), `InputTokenLimit`, `OutputTokenLimit`, `Released` (the release day, `yyyy-MM-dd`; `FirstSeen` instead when it isn't known: the day the model was added) and `Costs` (USD per 1M tokens: `Input`, `Output`, `CachedInput`, `CacheWrite`, `CacheWriteLong`, `AudioInput`, `AudioOutput`, `ImageInput`, `ImageOutput`, and `LongInput`, `LongOutput`, `LongCachedInput` for prompts above `LongContextAbove` tokens). Unknown values are left out |

## Updating

The AI services update the catalog in memory from the provider API's, the official documentation pages and models.dev, and report a warning when the data differs from this file. Download the updated list with the *Download catalog* button of the *LLM models* and *Model catalog* pages, or `Api/aimodels/GetModelCatalogJson` of `AiModelsService` (`Roles.AdminOps`; with `update` true to refresh from all AI services first) and replace `AiModels.json` with it. The file is written by `AiModelCatalog.ToJson`, so a download only differs where the data changed.

## Relationships

- **Part of:** [SysWeaver.AI](../README.md)
- **Uses:** [Compress](https://github.com/dosh1974/SysWeaver.Tools/blob/main/Compress/README.md) at build time
- **Used by:** [`AiModelCatalog.cs`](../AiModelCatalog.cs)
