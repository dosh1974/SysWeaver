# ai

[⬆ srcWeb](../README.md)

> Web assets of SysWeaver.AI that are served under the `ai/` url root.

| | |
|---|---|
| **Project** | [SysWeaver.AI](../../README.md) |
| **Kind** | Embedded web assets |

## Purpose

Mirrors the url layout: everything below this folder ends up in `web/ai/` and is served as `ai/…` (`AiTools.WebRoot` is `"../ai/"`). It holds the script that adds the AI features to the chat page, the page of the model tables, the icon folder and the card templates of the model tables.

## Contents

| Item | Description |
|---|---|
| [`ai_chat.js`](ai_chat.js) | Loaded by the chat page of every AI chat (`ChatJoinResponse.Scripts`): registers the chat action `modelSelect`, the dialog that selects the model (the latest first) and the reasoning level (`GetAiChatModels` / `SetAiChatModel` of [`AiModelsService`](../../AiModelsService.cs)), remembers the selection per chat id in local storage (`SysWeaver.Chat.AiModel.<chat id>`) and restores it in private chats, and shows the status line in the text box (`GetAiChatStatus`): the model, the reasoning level and the cost of the conversation. The dialog is shown by the top window, so it only uses `Sw` components and inline styles |
| [`models.html`](models.html), [`models.js`](models.js) | The *LLM models* (`?table=llm`) and *Model catalog* (`?table=catalog`) pages of the menu: the table with a *Download catalog* button (`Api/aimodels/GetModelCatalogJson`), which is only shown to the users that may call it (`Roles.AdminOps`) |
| [`agentMemory.html`](agentMemory.html), [`agentMemory.js`](agentMemory.js) | The *AI agent memory* page of the menu: the table of all entries (`GetAgentMemoryTable`), *Download memory* (`GetAgentMemoryJson`) and *Upload memory* (the file repository `AgentMemory`; the dialog follows `GetAgentMemoryMerge`), each only for the users that may call its api |
| [`cards/`](cards/README.md) | Card templates of the AI model tables |
| [`icons/`](icons/README.md) | Status icons of AI chats and the predefined smiley images |

## Relationships

- **Part of:** [SysWeaver.AI](../../README.md)
- **Related:** [`AiTools.cs`](../../AiTools.cs) (url roots)
