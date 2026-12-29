# SysWeaver.AI.Google

[⬆ SysWeaver overview](../README.md)

> LLM integration for SysWeaver using the Google Gemini API (or Vertex AI): an AI service and chat provider that can call methods of your services as tools, generate and edit images and keep an AI memory.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (AI provider) |

## Purpose

The Google provider for [SysWeaver.AI](../SysWeaver.AI/README.md), built on the [Google.GenAI](https://www.nuget.org/packages/Google.GenAI) package ([API reference](https://ai.google.dev/api)). It uses Gemini natively, with the Gemini Developer API or Vertex AI.

## How it fits into SysWeaver

`GoogleAiService` derives from `AiServiceBase` and so is an `IAiService` and an `IChatProvider`: AI chats appear in the [SysWeaver.Chat](../SysWeaver.Chat/README.md) UI, and registered service methods marked `[AiTool]` / `[AiUse]` can be called by the model. It is interchangeable with [SysWeaver.AI.OpenAI](../SysWeaver.AI.OpenAI/README.md), [SysWeaver.AI.Anthropic](../SysWeaver.AI.Anthropic/README.md) and [SysWeaver.AI.LlamaSharp](../SysWeaver.AI.LlamaSharp/README.md) for code that uses `IAiService` (such as [SysWeaver.AI.HostService](../SysWeaver.AI.HostService/README.md)).

## Key features

- Chat sessions (streaming) and query sessions
- Model, thinking (reasoning) effort and service tier selectable per session (`GoogleSessionParams`)
- Tool calling of annotated service methods, plus the default tools of [SysWeaver.AI](../SysWeaver.AI/README.md); thought signatures are preserved in the conversation history
- Native stateless completion (`Complete`) with caller defined tools and image / file parts (inline data with their mime type, so audio and video are native input on models that take them; `AiContentPart.VideoFps` sets how many frames of a second the model looks at, 1 by default, at most 24): system instruction, user / model contents, function calls and function responses (matched by id or name), tool config (auto / none / any), streaming (`onText`), max tokens, temperature and thinking; tool result images are multimodal function responses on Gemini 3+ (parts after the function responses on older models); thought signatures are returned in `AiCompletionToolCall.Signature`
- Image generation and editing tools using Gemini image models, and image generation using Imagen models (available to users with the `Debug` or `Content` role)
- `IAiImageGenService` and `IAiImageEditService`: the closest supported aspect ratio and resolution (1K, 2K or 4K where supported), the negative prompt is appended to the prompt, transparency isn't supported
- Debug APIs (chat, token counting, image generation and editing); its models are listed with those of the other AI services on the model pages of `AiModelsService` (*Data / AI models*, see [SysWeaver.AI](../SysWeaver.AI/README.md))
- AI model catalog updates: the token limits and thinking support of the Models API and [`GoogleModelDocs`](GoogleModelDocs.cs), which reads the markdown documentation served by Google AI Studio (`aistudio.google.com/docs/models.md`, every model page and `pricing.md`; prices that change on a date are picked by the current date); the model pages and the compiled list download are those of `AiModelsService` (see [SysWeaver.AI](../SysWeaver.AI/README.md))
- Gemini Developer API or Vertex AI (`VertexAI`, `Project`, `Location`), configurable endpoint, API version, network timeout and concurrency limits for chats and image generation

## Key components

- [`GoogleAiService`](GoogleAiService.cs) — the AI service: chat provider, session factory, image and debug APIs
- [`GoogleChatSession`](GoogleChatSession.cs) — chat session
- [`GoogleQuerySession`](GoogleQuerySession.cs) — stateless query session
- [`GoogleAiParams`](GoogleAiParams.cs) — service and session parameters

## Using it

```json
{ "Type": "SysWeaver.AI.GoogleAiService, SysWeaver.AI.Google", "Params": { "CredFile": "$(KeyFolder)/GoogleGemini.txt" } }
```
```csharp
IAiService ai = manager.Get<GoogleAiService>();
var chat = ai.CreateChatSession(true, new GoogleSessionParams { Model = "gemini-2.5-flash", Tier = GoogleServiceTier.Flex });
```

Default models (`GoogleAiParams`): chat `gemini-3.8-flash`, image generation and editing `gemini-3.1-flash-lite-image`.

## Limitations and considerations

- Requires an API key (`ApiKey` or `CredFile`) or Vertex AI credentials and incurs usage costs; tool calls can multiply requests
- Exposing methods as tools lets the model call them on behalf of the user — only expose methods that are safe for the requesting user
- Stateless completions: tool call ids are generated when the API doesn't return any (prefix `sw_call_`, not sent back); calls without a `Signature` get a dummy thought signature on Gemini 3+ models
- Gemini has no participant names, the user name is added as a text part
- Image editing is only supported by Gemini image models (not Imagen)

## Folder layout

| Folder | Content |
|---|---|
| [`srcWeb/`](srcWeb/README.md) | Agent icon of the provider (`srcWeb/ai/icons/Google.svg`), optimised, compressed and embedded at build time |

## Relationships

- **Project:** [`SysWeaver.AI.Google.csproj`](SysWeaver.AI.Google.csproj)
- **Builds on:** [SysWeaver.AI](../SysWeaver.AI/README.md)
- **Third-party:** Google.GenAI
