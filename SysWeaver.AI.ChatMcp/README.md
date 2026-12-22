# SysWeaver.AI.ChatMcp

[⬆ SysWeaver overview](../README.md)

> Lets MCP clients use the language models of all registered SysWeaver AI services: list the models and complete a single prompt.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (MCP tools of a [SysWeaver.AI.McpService](../SysWeaver.AI.McpService/README.md)) |

## Purpose

Give an agent one place to reach every LLM of the process, whatever the provider: [OpenAI](../SysWeaver.AI.OpenAI/README.md), [Anthropic](../SysWeaver.AI.Anthropic/README.md), [Google](../SysWeaver.AI.Google/README.md) or [LlamaSharp](../SysWeaver.AI.LlamaSharp/README.md). Ex: an agent asks a local model for a cheap first draft, or a second model for a review.

## How it fits into SysWeaver

```mermaid
flowchart LR
  C["MCP client"] --> M["McpService"]
  M -- "ChatMcpGetLlmModels / ChatMcpComplete" --> S["ChatMcpService"]
  S --> A1["IAiService (OpenAiService)"]
  S --> A2["IAiService (AnthropicAiService)"]
```

The service registers its two tools with a `McpService` of the service manager (`McpInstance`, null for any), also when that service is registered later; they are not web API's. It finds all local `IAiService` instances in the service manager. A model is identified by its provider (the type name of its service, ex: `OpenAiService`), the instance name of the service in the service manager and the model id.

## Key features

- `ChatMcpGetLlmModels`: the models of all AI services (`ChatMcpLlmModel`, an `AiLlmModel` with `Provider` and `Instance`), without the ones that their provider has deprecated (those still work when asked for by id)
- `ChatMcpComplete` (`ChatMcpRequest`): a system prompt, a prompt and attached files (`MemoryFile`) sent to one model, with optional temperature, max tokens and reasoning effort; returns the response text or an error text (`ChatMcpResponse`)
- Model lookup: an empty `Provider` or `Instance` matches any service that has the model (when several do, the newest registered service is used, as in the service manager). Without a `Model` the default chat model of the service selected by `Provider` and / or `Instance` is used; a model id that isn't listed is still passed to a service that `Provider` or `Instance` selects
- The model list and the lookup are updated every `RefreshSeconds` (default 300) and when an AI service is registered or unregistered; a service whose model list fails is logged and skipped
- Attached files: images become image parts, text files (`text/*`) are added as text, audio files (`audio/*`) are audio input (OpenAI: `audio/wav` or `audio/mpeg`, the Responses API also `audio/mp4`, `audio/webm` and `audio/ogg`, on models that take audio), other files are file parts; a file without data and mime type is a link (the name is the url, a data uri is also accepted)
- Both tools use the auth in `Auth` (default "": any logged in user); the MCP end point also requires its own `Auth`

## Key components

- [`ChatMcpService`](ChatMcpService.cs) — the tools and their registration, the model lookup and the file conversion
- [`ChatMcpLlmModel`](ChatMcpLlmModel.cs), [`ChatMcpRequest`](ChatMcpRequest.cs), [`ChatMcpResponse`](ChatMcpResponse.cs) — the tool types
- [`ChatMcpParams`](ChatMcpParams.cs) — parameters

## Using it

Register with an MCP end point (in any order):

```json
{ "Type": "SysWeaver.AI.McpService, SysWeaver.AI.McpService", "Params": { "Url": "mcp", "Auth": "service" } },
{ "Type": "SysWeaver.AI.ChatMcpService, SysWeaver.AI.ChatMcp", "Params": { "McpInstance": null, "Auth": "service", "RefreshSeconds": 300 } }
```

A `ChatMcpComplete` request:

```json
{ "Provider": "OpenAiService", "Model": "gpt-4.1", "SystemPrompt": "Answer briefly.", "Prompt": "What is the capital of Sweden?" }
```

## Limitations and considerations

- Single prompt only: no conversation history, no tools and no streaming
- The response is text only (`Files` is null, the completions of the AI services return no files)
- Only local AI services are used (not remote proxies), and the tools are registered with one `McpService` (moved to another matching one if it is unregistered)
- Every call costs tokens of the selected provider: set `Auth` accordingly

## Relationships

- **Project:** [`SysWeaver.AI.ChatMcp.csproj`](SysWeaver.AI.ChatMcp.csproj)
- **Builds on:** [SysWeaver.AI](../SysWeaver.AI/README.md), [SysWeaver.AI.McpService](../SysWeaver.AI.McpService/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
