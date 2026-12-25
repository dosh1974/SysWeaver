# SysWeaver.AI.UserChat

[⬆ SysWeaver overview](../README.md)

> A private AI chat for every logged in user, with the tools of the registered services, created when the user logs in.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (chat per user) |

## Purpose

Gives each user that logs in a chat with an AI (any `IAiService`: OpenAI, Anthropic, Google, LlamaSharp ...), set up with a system prompt, a welcome message and the AI tools of chosen services (ex: [SysWeaver.AI.Blender](../SysWeaver.AI.Blender/README.md)). The chat lives in the user's http session: logging in starts a new chat, logging out removes it.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Login["HttpServerBase.OnLogin"] --> Svc["UserAiChatService"]
  Svc --> Ai["IAiService.CreateChatSession"]
  Svc --> Tools["IHaveAiTools services<br/>(ex: BlenderService)"]
  Ai --> Chat["chat/Chat.html?id=Ai.AiChat"]
```

- Subscribes to `OnLogin` / `OnLogout` of every `HttpServerBase` (also those added later). On login a chat session is created with `IAiService.CreateChatSession`, configured (model, reasoning, temperature, system prompt, agent name and image), given the tools and added to the session with `AddChatSession`, then the welcome message is posted.
- Tools: every method of `AiTool.GetToolMethods` of each `IHaveAiTools` service (AI services themselves excluded), filtered by `ToolServices`. Each tool keeps its own auth, checked against the user when it is called.
- Menu items: "AI chat" (`chat/Chat.html?id=Ai.AiChat`, any logged in user) and "My files" (`userStorage/index.html`, shown when an `IUserStorageService` is registered).

## Key components

- [`UserAiChatService.cs`](UserAiChatService.cs) — the service
- [`UserAiChatParams.cs`](UserAiChatParams.cs) — the parameters: `AiInstance`, `ChatName` (default "AiChat"), `Model`, `Reasoning`, `Temperature`, `AgentName`, `AgentImageUrl`, `SystemPrompt`, `Welcome` (`${User}` is replaced with the user name), `DefaultTools`, `LookTool` (default true: the tool `LookAtImage(url, question)`, the chat's own model looks at a render or a generated image), `ToolServices`, `ModelMenu` and `ReasoningMenu` (default true: the user can select the model and the reasoning level in the chat menu), `StatusLine` (default true: the text box shows the model, the reasoning level and the cost of the conversation), `MaxUserReferenceCost` (default 3: the highest reference cost in USD of the models that a user without the admin role can select, on top of the limits of the AI service, 0 for no extra limit)

## Using it

Add it to a service manifest after the AI service and the tool services:

```json
{
  "Type": "SysWeaver.AI.UserAiChatService, SysWeaver.AI.UserChat",
  "Params": {
    "AgentName": "Blender AI",
    "ToolServices": [ "BlenderService" ],
    "SystemPrompt": "You create 3D scenes with the Blender tools ..."
  }
}
```

The chat page needs `SysWeaver.Chat.ChatService` in the manifest. The chat id is `<chat name of the AI service>.<ChatName>`; the menu item assumes the defaults ("Ai" and "AiChat").

## Dependencies

- SysWeaver.AI, SysWeaver.MicroServices.ServiceManager
