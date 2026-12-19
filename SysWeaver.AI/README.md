# SysWeaver.AI

[⬆ SysWeaver overview](../README.md)

> API agnostic AI (LLM) functionality for SysWeaver: the chat provider, tool calling of service methods, AI memory, default tools and the service/session base classes that the AI provider projects build on.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Library (base classes and interfaces) |

## Purpose

Hold everything that is common to all AI providers, so that a provider project ([OpenAI](../SysWeaver.AI.OpenAI/README.md), [Google](../SysWeaver.AI.Google/README.md), [Anthropic](../SysWeaver.AI.Anthropic/README.md), [LlamaSharp](../SysWeaver.AI.LlamaSharp/README.md)) only implements the actual API calls. Code that consumes AI (the host and MCP services, LLM based translation and language identification) works against `IAiService` and so with any provider.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Tools["services implementing IHaveAiTools<br/>methods with AiTool / AiUse"] --> B["AiServiceBase"]
  B --> O["OpenAiService"]
  B --> G["GoogleAiService"]
  B --> A["AnthropicAiService"]
  B --> L["LlamaSharpAiService"]
  B -- "IChatProvider" --> Chat["SysWeaver.Chat"]
```

A provider derives from `AiServiceBase` and implements `CreateAiChatSession`, `CreateAiQuerySession` and `FetchModels` (optionally overriding `Complete` and `AddDefaultTools`). Its sessions derive from `AiChatSessionBase` / `AiQuerySessionBase` and implement the API calls (`QueryCore`, `CompleteCore`, `CompleteUpdateCore`, `ClearApiMessages`, `WriteConversation`, `SystemPrompt`; the public `Query`, `Complete` and `CompleteUpdate` wrap them), using the base's `AiCalls` to execute tool calls. Every call gets a `CancellationToken`, which the provider passes to its requests to the model and to `AiCalls`. Provider specific web APIs are declared in the derived service, since the API url is based on the declaring type.

## Key features

- `IAiService` is an `IChatProvider`, so AI chats appear in the [SysWeaver.Chat](../SysWeaver.Chat/README.md) UI, with chat commands (`help` / `commands`, `clear`, `tools`, `tool <name>`; `prompt` and `save` for users with the `debug` role)
- Attachments of a user message: images are sent to the model as content; every other file (a sound, a json file ...) is listed by url after the text (before `FormatUserMessage`, so the session's formatter sees the list), so the model knows it is there and a tool can read it. Chat session events: `OnUserMessage`, `OnAiResponseCompleted` and `OnCleared` (after the messages were cleared). Clearing a chat stops the answer it is working on (`CancelTurn`; the session's `TurnCancel` is the running turn's token): the turn ends before its next round of tool calls, while its text streams, and in the OpenAI responses stream, so the clear doesn't wait for a long tool loop to finish
- Prompt optimizing: the text the user writes in a chat is minimized before it is sent to the model (`AiTools.MinimizePrompt`: filler words and phrases go, negations, conditions, code, quotes and urls stay), the chat shows it as written. On by default (`AiServiceParams.OptimizePrompt`), a session can be created with another value (`CreateChatSession(..., optimizePrompt)`) or changed (`IAiChatSession.OptimizePrompt`); `Complete` on a chat session minimizes its text the same way (`UserText`)
- Conversation messages: every message a chat's model gets has an id, unique in the session (`AiConversationMessage`, `AiChatSessionBase.ConversationMessages`): user messages and tool results show it inline ("[#12]"), the model's answers and tool calls are listed by the `ListMessages` tool. The model keeps its context small with `HideMessage` (id, reason: from then on it gets "Hidden by you: " and the reason in place of the content, no attachments; a hidden tool call keeps its call id and gets `{"hidden": ...}` as its arguments, so calls and results still pair) and `ShowMessage` (id, get: shows it again, `get` returns its text now). Every chat session has these three tools. The OpenAI and LlamaSharp sessions apply a change from the model's next request; Anthropic and Google, whose thinking is signed against the conversation, from the next user message. The providers keep their API messages as they are and send copies (`AiConversationMessages<T>` makes the labelled and hidden copies once per message, so a message is sent the same way every time: prompt caching)
- Tool calling: methods marked `[AiTool]` / `[AiUse]` (attributes defined in [SysWeaver.Common](../SysWeaver.Common/README.md)) on registered services implementing `IHaveAiTools` are picked up automatically, also when services are added later; JSON schemas and descriptions are generated from signatures and XML documentation
- Default tools for chat sessions: predefined images, file and flag icons, QR codes, tables, data, charts, maps, calculator, elapsed time, URL display, file/link storage and REST API call validation (tools that live in other services are only added when those services are registered)
- The REST tool (`ValidateRestApiCall`, a default tool) runs a local api with the user's rights, but never an audited api (sign in, account changes, administration): text that a model reads (a web page, a file, another user's message) can't make it change an account in the user's name (prompt injection). Image urls given to a model's tools are fetched with `WebTools.PublicHttpClient` (public internet addresses only)
- Per user AI memory (`IAiMemory`) exposed to the model as memory tools; `KeyValueStorageAiMemory` stores it in the application key/value store (a named one, `new KeyValueStorageAiMemory(name)`, keeps entries of its own: ex: one per agent) and, when registered as a service, shows each user's memory in an "AI memory" table
- Stopping a request: `IAiQuerySession.Query`, `IAiChatSession.Complete` and `CompleteUpdate` take a `CancellationToken`, the stateless `IAiService.Complete` stops with `AiCompletionRequest.Cancel`. A stopped call aborts its request to the model, starts no more tools (a tool that runs finishes first; every tool call of the conversation still gets a result: `AiQuerySessionBase.StoppedToolResult`) and throws an `OperationCanceledException`. A chat answer runs as a turn: `IAiChatSession.CancelTurn` stops it (the chat's stop button: `IChatProvider.Stop`, `ChatJoinResponse.CanStop`; clearing the chat), and its text so far stays in the chat, marked as stopped (⏹)
- Stateless completion (`IAiService.Complete`) with caller defined tools (returned to the caller, not executed) and image / file attachments (`AiCompletionMessage.Parts`, also on tool results), used by [SysWeaver.AI.HostService](../SysWeaver.AI.HostService/README.md); implemented natively by the OpenAI, Google, Anthropic and LlamaSharp services, the default implementation falls back to a query session with a transcript (tools ignored)
- Model listing (`GetLlmModels`, `GetImageModels`, `GetImageEditModels`, cached for 5 minutes) and one set of model pages for all AI services under the *Data / AI models* menu, served by `AiModelsService` (`Api/aimodels/...`, admins): *LLM models* (`GetLlmModelTable`, every model of every service with the provider's logo, its features, reasoning efforts, limits, costs in USD and usage, cards by default), *Image models* (`GetImageModelTable`, with the provider's logo (`AiServiceBase.IconUrl`), whether the model can edit and its usage) and *Model catalog* (`GetModelCatalogTable`). A model that has been used is marked (an accent edge in the table, an accent outline, a "Used" badge and its usage on the card; templates in `srcWeb/ai/cards/models.html`). The first `AiServiceBase` that is registered in a service manager registers the `AiModelsService`, it is unregistered with the last one (reference counted)
- Usage statistics per service and model, in memory since the service started (`AiModelUsage`): requests, input, cached and output tokens, the estimated spend in USD (from the catalog prices at the time of use), generated images, when the model was last used and by whom. Everything is recorded in the base classes: `AiServiceBase.Complete`, the chats and the queries of every query session a service gives out (`IAiService.CreateQuerySession` and the providers' own typed `CreateQuerySession`; `AiQuerySessionBase.Query` wraps the provider's `QueryCore`), and the images through `RecordImageUse`. The user is the signed in user of a chat, or the one named by an `AiUsageScope.Begin(user)` around the call (the host service does this for its callers). Every request is recorded by the service that made it, also one made inside another (a chat's tool that asks another model is that model's request, with its own cached tokens); the session `Complete` uses internally isn't recorded again
- Cost limits for the language models per service instance, checked before the allow and block lists: `AiServiceParams.MaxReferenceCost` (USD, 0 for no limit) refuses the models whose reference cost is higher, and unless `AllowUnknownCost` is true (false by default; true by default for LlamaSharp, whose local models aren't in the catalog) a model whose cost the catalog doesn't know is refused. A refused model is treated like a blocked one
- Allowed and blocked models per service instance (`AiServiceParams.AllowedModels` / `BlockedModels` for the language models, `AllowedImageModels` / `BlockedImageModels` for the image models; model id patterns, `*` and `?` are wildcards, case is ignored; when an allow list has any pattern its block list is ignored; `AiModelFilter`). A blocked model isn't returned by any model list (`GetLlmModels`, `GetImageModels`, `GetImageEditModels`, `GetModelInfo`, so neither by the host service, ChatMcp or the apps) and every call that takes a model refuses it with an `AiModelBlockedException` (sessions, typed clients, `Complete` with an `AiCompletionException` "model_not_found", image generation and editing; a blocked default model is reported as a warning at start). Only the model pages of `AiModelsService` show them, marked as blocked (a *Blocked* column; on the cards a red frame, a "Blocked" badge and a red line; the catalog page names the services that block a model)
- Concurrency limits for chats and image generation, usage events (`OnUse`; `OnTokenUse` with an `AiTokenUse` that also has the cached part of the input, which the providers add to the chat's `AiUsageScope`) and performance monitoring
- API agnostic image creation: `IAiImageGenService.TextToImage` (`TextToImagePrompt`) and `IAiImageEditService.ImageToImage` (`ImageToImagePrompt`), implemented by the OpenAI, Google and ComfyUI services, with model listing (`IAiImageGenService.GetImageModels`, `IAiImageEditService.GetImageEditModels` returning `AiImageEditModel`; ComfyUI lists its text to image / images to image workflows, the default first). An empty model uses `DefaultImageModel` / `DefaultImageEditModel` (if that model isn't listed by `GetImageModels` anymore, the most suitable listed model is used), an unset width / height uses `DefaultImageWidth` / `DefaultImageHeight` (1280x720)
- AI model catalog (`AiModelCatalog`): what each model can do and what it costs, keyed by model id, which the provider API's mostly don't tell. Every `AiModelInfo` has a name, comma separated feature tags (`AiModelFeatures`: input understanding `text`, `image`, `audio`, `video`, `pdf`; output `text-out`, `image-out`, `audio-out`, `video-out`, `embedding`; capabilities such as `reasoning`, `tools`, `structured`, `caching`, `web-search`, `realtime`, `batch`, `deprecated`), the reasoning efforts the model accepts (comma separated, in the provider's names, ex: `none,low,medium,high,xhigh,max`), token limits and costs in USD per 1M tokens (input, output, cached input, short and long lived cache writes, audio and image tokens, and the long context prices above a prompt size). `Get` also finds snapshots ("gpt-4o-2024-08-06" finds "gpt-4o"); `EstimateCost` prices a request. `GetLlmModels` adds the features and costs to `AiLlmModel`, with its `ReferenceCost`
- Reference cost (`AiReferenceCost`): one number to compare the prices of models by, the cost in USD of a reference request, an agent's request in a long conversation: `InputCost * InputTokens + CachedInputCost * CachedTokens + OutputCost * OutputTokens` with the constants `InputTokens` 1,000,000, `CachedTokens` 10,000,000 and `OutputTokens` 100,000 (a model without a cached price pays the input price for them). With these counts the three prices weigh about the same for most models. `AiLlmModel`, `AiModelInfo`, the table rows and the model cards have it (`TableDataReferenceCost`: hover shows what a reference request is)
- The catalog starts with the compiled list embedded from [`srcData/AiModels.json`](srcData/README.md). The OpenAI, Anthropic and Google services update it in memory in the background (`AiServiceParams.ModelCatalogUpdateHours`, 24 by default, `UpdateModelCatalog`), from the provider API (highest priority), the official documentation pages (markdown versions, parsed by `OpenAiModelDocs`, `AnthropicModelDocs`, `GoogleModelDocs` with the helpers of `AiModelDocParser`) and [models.dev](https://models.dev) (lowest priority, only fills in what is missing). Any service can push what it knows with `AiModelCatalog.Push` (a '-' prefixed tag states that a model lacks a feature). When actual data changes a warning says that the embedded list is out of date: download the new list with `Api/aimodels/GetModelCatalogJson` (admins, `update` true to refresh from all services first) and replace `srcData/AiModels.json` with it. The documentation pages change now and then, so the parsers have to be fixed every now and then
- Agents: a chat with the agent tools (`AiServiceBase.AddTool_AddAgentSupport`) can create agents, each an AI with its own chat session, and give them tasks that run in the background. The tools: `ListAgentTemplates` (`AiAgentTemplate`, the usable models filled in from the catalog), `CreateAgent` (`AiAgentOptions`, returns the agent id), `QueryAgent` (`AiAgentQuery`, returns null when started, else the reason), `GetAgentResponse` (`AiAgentGetResponse`, waits up to 300 s for the first ready `AiAgentResponse`), `GetAgentInfo` (`AiAgentInfo`: provider, model, state, queries, tokens and their estimated cost), `StopAgent` (aborts the running query, the agent stays open and its response is the answer so far) and `CloseAgent`. An agent is a class derived from `BaseAiAgent`, registered with a template on the service (`AddAgentTemplate<T>`, `RemoveAgentTemplate<T>`, also on `IAiService`) or on a single chat (`IAiChatSession.AddAgentTemplate<T>`, replacing a service template with the same id). Creating one makes a chat session as the creating user (same http session, join and clear auth), registered in the user's http session under the id `<chat id>/<agent id>`; it shares the creating chat's AI memory (and memory tools) and gets the user storage tools that the creating chat has, then `BaseAiAgent.Init` gets the service, the session and the options (with the chosen model) to add its tools; the abstract `BaseAiAgent.GetSystemPrompt` is the session's system prompt function. `AiAgentOptions.ModelId` null is the agent's default model (the template's first usable model, else the service default), "" the creating chat's model and reasoning effort when the agent may use it, `Provider` picks the AI service when several serve a model (a template model's provider is a service name or catalog provider: the creating service first, then the other AI services of the service manager). A query is sent through the chat as a user message (a leading `/` or `-` is escaped), its answer is the last AI message after it. Agents can add the agent tools to their own sessions (recursive agents), up to `AiServiceParams.MaxAgentDepth` levels (3) with at most `MaxAgentsPerChat` (8) open per chat. Agents are closed with the chat that created them: when it's cleared, removed (`RemoveChat`, `RemoveChatSession`) or disposed (`IAiChatSession` is `IDisposable`; a chat stored in an http session is disposed when that session closes), and stopping the chat's answer stops their queries. Closing an agent stops its query, closes its own agents, disposes the `BaseAiAgent` if it is `IDisposable` and then its chat session
- Common service parameters (`AiServiceParams`: endpoint, API key, timeout, default models, allowed models and cost limits, reasoning effort, prompt optimizing, concurrency, model catalog updates, agent limits) and session parameters (`AiSessionParams`: model, reasoning)

## Key components

- [`IAiService`](IAiService.cs) — the provider agnostic AI service contract (chat provider, tool cache, sessions, completion, models)
- [`AiServiceBase`](AiServiceBase.cs) — base class for providers: chat provider, tool registration, commands, default tools
- [`AiChatSessionBase`](AiChatSessionBase.cs) / [`AiQuerySessionBase`](AiQuerySessionBase.cs) — base classes for conversation and stateless query sessions (tools, memory tools, system prompt)
- [`AiConversationMessage`](AiConversationMessage.cs) — the messages of a conversation (id, kind, hidden), tracked per provider by `AiConversationMessages<T>`; [`AiMessageTools`](AiMessageTools.cs) — the `HideMessage`, `ShowMessage` and `ListMessages` tools
- [`BaseAiAgent`](BaseAiAgent.cs) — the base class of an agent; [`AiAgentTypes`](AiAgentTypes.cs) — the agent templates and the data of the agent tools; [`AiServiceBase_Agents`](AiServiceBase_Agents.cs) — the agent templates, the agent tools and `AddTool_AddAgentSupport`; [`AiAgents`](AiAgents.cs) — the open agents of a chat
- [`AiToolExt`](AiToolExt.cs) — use a tool as a chat command (`AsCommand`); the tools and their JSON schemas are in [SysWeaver.AI.Tools](../SysWeaver.AI.Tools/README.md)
- [`KeyValueStorageAiMemory`](KeyValueStorageAiMemory.cs) — per user AI memory
- [`AiModelCatalog`](AiModelCatalog.cs) / [`AiModelInfo`](AiModelInfo.cs) / [`AiModelFeatures`](AiModelFeatures.cs) — the AI model catalog (features, reasoning efforts, limits and costs per model); [`AiModelsService`](AiModelsService.cs) — the model pages of all AI services (rows: [`AiLlmModelEntry` / `AiImageModelEntry`](AiModelEntries.cs)); [`AiModelUsage`](AiModelUsage.cs) / [`AiUsageScope`](AiUsageScope.cs) — the usage statistics; [`AiModelFilter`](AiModelFilter.cs) — the allowed / blocked models of a service (cost limits, allow and block lists); [`AiModelCatalogEntry`](AiModelCatalogEntry.cs) — the rows of the catalog page; [`TableDataTokenCost` / `TableDataSpend`](TableDataTokenCostAttribute.cs) — USD formats of the tables; [`AiReferenceCost`](AiReferenceCost.cs) — the reference cost and its format; [`AiModelDocParser`](AiModelDocParser.cs) and [`AiModelsDevSource`](AiModelsDevSource.cs) — the shared sources of its updates

## Using it

Make a method of any registered service available as a tool (no reference to an AI provider needed):

```csharp
public sealed class WeatherService : IHaveAiTools
{
    /// <summary>Current temperature in a city, in degrees Celsius</summary>
    [AiUse]
    public double GetTemperature(string city) => 21.5;
}
```

Use any provider through `IAiService`, adding the tools a session may call:

```csharp
IAiService ai = manager.Get<IAiService>();
var chat = ai.CreateChatSession(true);
chat.AddRegistredTool("WeatherServiceGetTemperature");   // tool name: type name (or [AiToolPrefix]) + method name
ai.AddChat(chat, "Weather");
```

Let a chat create agents:

```csharp
public sealed class ResearchAgent : BaseAiAgent
{
    public override bool Init(AiServiceBase service, AiChatSessionBase session, AiAgentOptions options)
    {
        session.AddRegistredTool("WebSearchServiceSearch");
        return true;
    }

    public override string GetSystemPrompt(HttpSession session)
        => "You research a topic and answer with a short summary and the sources.";
}

aiService.AddAgentTemplate<ResearchAgent>(new AiAgentTemplate { Id = "researcher", Description = "Researches a topic on the web" });
aiService.AddTool_AddAgentSupport(chat);
```

## Limitations and considerations

- Registered tools are not added to sessions automatically; the code creating a session chooses which tools it may call (`AddTool`, `AddRegistredTool`) besides the default tools
- A tool call executes the method with the auth of the requesting user — only expose methods that are safe for those users
- Chat sessions are created by code (`AddChat`, `AddChatSession`), users can't create new AI chats from the chat UI

## Folder layout

| Folder | Content |
|---|---|
| [`srcData/`](srcData/README.md) | The compiled AI model catalog (`AiModels.json`), compressed and embedded at build time |
| [`srcWeb/`](srcWeb/README.md) | Shared AI chat icons (error, debug, working), predefined smiley images and the card templates of the model tables, compressed and embedded at build time |

## Relationships

- **Project:** [`SysWeaver.AI.csproj`](SysWeaver.AI.csproj)
- **Builds on:** [SysWeaver.AI.Tools](../SysWeaver.AI.Tools/README.md), [SysWeaver.Chat](../SysWeaver.Chat/README.md), [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.IsoData](../SysWeaver.IsoData/README.md), [SysWeaver.Media.Png](../SysWeaver.Media.Png/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
- **Used by:** [SysWeaver.AI.OpenAI](../SysWeaver.AI.OpenAI/README.md), [SysWeaver.AI.Google](../SysWeaver.AI.Google/README.md), [SysWeaver.AI.Anthropic](../SysWeaver.AI.Anthropic/README.md), [SysWeaver.AI.LlamaSharp](../SysWeaver.AI.LlamaSharp/README.md), [SysWeaver.AI.HostService](../SysWeaver.AI.HostService/README.md)
- **Third-party:** Newtonsoft.Json
