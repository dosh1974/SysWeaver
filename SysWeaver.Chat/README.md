# SysWeaver.Chat

[⬆ SysWeaver overview](../README.md)

> A chat framework: rooms/sessions with pluggable providers (simple in-memory rooms, MySQL-persisted rooms, AI assistants), real-time delivery, translation, file and link sharing and a web chat UI.

| | |
|---|---|
| **Layer** | Chat |
| **Kind** | Micro service + provider contract |

## Purpose

One chat UI and API for very different conversation partners: people in a room, or an AI. Providers decide *what* a chat is; the chat service handles sessions, delivery and the user experience.

## How it fits into SysWeaver

```mermaid
flowchart TB
  UI["web chat UI"] <--> CS["ChatService<br/>web APIs, push"]
  CS --> P1["SimpleChatService<br/>configured rooms"]
  CS --> P2["MySqlChat<br/>persisted rooms"]
  CS --> P3["AI services<br/>AI assistants"]
  CS --> Tr["translator<br/>per-user language"]
  CS --> US["user storage<br/>shared files and links"]
```

`ChatService` picks up every registered `IChatProvider` (also those added later) and serves them through one set of web APIs and the embedded chat page. New messages, edits and removals are pushed to the clients through the HTTP server's session push messages.

## Key features

- Pluggable providers (`IChatProvider`): [SysWeaver.Chat.MySql](../SysWeaver.Chat.MySql/README.md) for persisted rooms, the AI services of [SysWeaver.AI](../SysWeaver.AI/README.md) for AI assistants, `SimpleChatService` for configured in-memory rooms
- Per room permissions (`ChatSessionParams`): join, post, clear, remove own / any message, including anonymous rooms
- Stopping a running response (an AI answer): a provider that can stop one joins with `ChatJoinResponse.CanStop` and implements `IChatProvider.Stop` (the default refuses), the `StopResponse` api calls it, and the chat page shows a stop button in the place of the send button while an answer runs
- Extending the chat page per chat: `ChatJoinResponse.Scripts` (`ChatSessionParams.Scripts`) are .js files that the page loads before it shows the chat, they register functions with `Sw.Chat.AddActions` and the menu items of the server (`ChatMenuItem.Action`) run them. A provider whose chat menu changes implements `IChatProvider.GetMenus` and calls `IChatController.MenusChanged`, the open pages then read the new menu. A script adds to a chat or follows it with `Sw.Chat.OnChat`, `IChatController.Notify` sends it messages of the provider's own
- Text, Markdown and HTML messages (HTML only from the server), message and chat menus, user profiles; AI answers are tagged as such (`ChatMessageFlags.FromAi`)
- On-demand translation of messages into the user's language (when the server has a translator)
- Optional continuous speech input with a wake word
- File and link sharing through the user storage, privately or publicly (`AllowPublicStore`); other services can provide shareable links (`IChatStoreLinkHandler`), and services whose content lives only as long as a chat (`IChatContentStore`, ex: the AI file store) get it copied into the user storage when a link to it is stored (with the files an html page uses)
- AI tools for storing files and links and listing stored ones, used by the AI chat
- An AI tool that deletes stored files and links of the user (`DeleteStoredFilesAndLinks`, [`ChatStorageDeleteTool`](ChatStorageDeleteTool.cs)): a wild card pattern (`*` any text, `?` one character, case ignored; without `/` the file name, with `/` the whole url), files and / or links; a dry run by default that lists the matches; deleting needs `ConfirmedByUser` and an `ExpectedCount` equal to the matches at that moment, at most 500 items per call, links before files, audited (`UserStorage`). Its description tells the AI that deleting can't be undone and that it may only delete what the user asked for, after the user confirmed the list. The tool is a service of its own that `ChatService` registers when `AiCanDeleteStored` is true and a user storage runs, so no AI (chat or MCP) sees it otherwise

## Key components

- [`ChatService`](ChatService.cs) — the micro service: provider registry, web APIs, push delivery, storage and translation
- [`IChatProvider`](IChatProvider.cs) / [`IChatController`](IChatController.cs) — the provider contract and the controller a provider uses to push changes
- [`SimpleChatService`](SimpleChatService.cs) — a provider with rooms configured in the manifest (kept in memory)
- [`ChatDataView`](ChatDataView.cs) — how a message's attached data is shown: `ChatMessage.DataViews` has one `{Raw, Viewer, Source}` per `Data` entry, filled by `ChatService` from the extension viewers / editors (`ChatDataViews.Fill`); providers may set their own
- [`ChatToolIcon`](ChatToolIcon.cs) — the icon of running AI tools in the text of an unfinished message (`ChatMessage.ToolIcons`): its position and its calls (`ChatToolInfo`: name, description, start, duration), shown as a tool tip and, on a click, as a dialog
- [`ChatTextInfo`](ChatTextInfo.cs) — more information about a bold text of a markdown message (`ChatMessage.TextInfos`, in text order), ex: the names in the lists of `/tools` and `/agents`: rows of a name and a value (`ChatTextInfoRow`), shown as a tool tip and, on a click, as a dialog
- [`ChatMenuItem`](ChatMenuItem.cs) — a server menu item; `Checked` / `Radio` make check box / radio items, `Action` runs a function of a script of the chat (see `ChatJoinResponse.Scripts`) instead of sending the value to the server, `WhenIdle` disables it while an AI answer is pending
- [`ChatSessionParams`](ChatSessionParams.cs) — permissions and options of a room / session
- [`ChatServiceParams`](ChatServiceParams.cs) — service parameters: `AllowPublicStore` (default true), `AiCanDeleteStored` (default true: the AI tool `DeleteStoredFilesAndLinks` is available) and the selectable input languages (`InputLanguages`, null: the languages of the HTTP server)
- [`ChatMessage`](ChatMessage.cs) / [`ChatMessageFlags`](ChatMessageFlags.cs) — a message; flags mark unfinished messages, AI answers (shown with an "AI" tag) and messages the user can remove

## Using it

```json
[
  { "Type": "SysWeaver.Chat.SimpleChatService, SysWeaver.Chat",
    "Params": { "Rooms": [ { "Name": "Lobby", "Auth": "" }, { "Name": "Admins", "Auth": "Admin" } ] } },
  { "Type": "SysWeaver.Chat.ChatService, SysWeaver.Chat" }
]
```

## Limitations and considerations

- `SimpleChatService` keeps messages in memory; use the MySQL provider for persistence
- Sharing requires a user storage service (`IUserStorageService`), translation requires a translator on the HTTP server

## Folder layout

| Folder | Content |
|---|---|
| [`srcWeb/`](srcWeb/README.md) | The web chat UI (page, script, styles, icons), compressed and embedded at build time |

## Relationships

- **Project:** [`SysWeaver.Chat.csproj`](SysWeaver.Chat.csproj)
- **Builds on:** [SysWeaver.HttpServer](../SysWeaver.HttpServer/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
- **Used by:** [SysWeaver.AI](../SysWeaver.AI/README.md), [SysWeaver.AI.OpenAI](../SysWeaver.AI.OpenAI/README.md), [SysWeaver.Chat.MySql](../SysWeaver.Chat.MySql/README.md)
- **Third-party:** HtmlAgilityPack, CommunityToolkit.HighPerformance, System.IO.Hashing
