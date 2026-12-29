# SysWeaver.AI.Mcp

[⬆ SysWeaver overview](../README.md)

> An AI service without a language model: an external AI agent (Claude Code, Codex, Claude Desktop, ...) connected over a user's MCP server answers the chats, their agents and the questions of their tools; the tools run on the server as the user.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (AI service, MCP tools) |

## Purpose

`McpAiService` is an `IAiService` like the OpenAI or Anthropic services, with one model, "mcp" (shown as "MCP agent"). Instead of calling an LLM API, every model call of a session becomes a *step* that waits in a mailbox until an external agent takes it and answers it over MCP. Everything else is the usual SysWeaver AI chat: the system prompt, the tools of the services, agents, documents, the file store, the chat UI. The tool calls in the agent's answers run on the server, as the user, exactly as with any other provider.

The user never configures anything on the server: in the chat menu, **MCP agent** starts the user's MCP server (a temporary server of the [McpService](../SysWeaver.AI.McpService/README.md), bound to the user's http session) and shows its url, API key, a client configuration, a Claude Code command and a prompt for the agent.

## How it fits into SysWeaver

```mermaid
flowchart LR
  User["browser (chat)"] --> Chat["chat session<br/>(model 'mcp')"]
  Chat -->|step| Box["mailbox<br/>(per http session)"]
  Agent["external AI agent"] -->|ChatNext / ChatRespond| Mcp["the user's MCP server<br/>(McpService temporary server)"]
  Mcp --> Box
  Box -->|answer, tool calls| Chat
  Chat --> Tools["the chat's tools<br/>(run as the user)"]
  Chat --> Agents["agents of the chat<br/>(sessions of their own)"]
  Agents -->|steps| Box
```

- **One mailbox per http session.** The MCP server is bound to the http session that started it (McpService temporary servers run their tools as that session), and the user's chats live in that session, so the steps of a session's chats, their agents (and theirs) and the queries of their tools go to its mailbox. One server per user: starting it again (from another login) moves it.
- **Steps**, not native MCP tools: a step brings only what the agent hasn't seen of its session (the new messages: the user's, the results of the agent's tool calls), and the session's system prompt and tools when they changed (`Reset` when the agent should forget the session). The agent answers with text and / or tool calls of the session's tools, which run here; their results come in the session's next step.
- **Agents work in parallel, with helpers:** the steps of an agent's session aren't given to the external agent's main loop. `ChatNext` returns `StartHelpers` instead: a list of helpers to start, all agents that were queried in one go together. The main loop starts a background subagent of its own for each (the task is the helper's `Prompt`) and calls `ChatNext` again. A helper gives its id in every call, gets the steps of its session only, and stops at the status `Done`, which comes `HelperLingerSeconds` after the session's answer is complete, or when the session closes. The main loop's context stays small: it never sees the agents' steps.
- **Questions are independent:** a query (ex: of a critic, a look at a picture) is in the list of helpers too, each gets one of its own (`Kind` *Query*), also when a tool of a helper's session asks it. Only the helper that the question was given to can answer it, and only after it opened the attached pictures with `ChatGetFile`, else the answer is refused (*NotAccepted*). So the critics of a review have no memory of each other, and who made something doesn't judge it. A question fails after `QuestionTimeoutSeconds`: its tool reports it and the chat goes on.
- **One helper per session:** each time a helper is asked for it has a new id. When one never comes (`HelperStartSeconds`), stops calling (`HelperTimeoutSeconds`) or is released (`ChatReleaseHelper`) another is asked for, it gets the whole session, and the old one is told to stop if it still calls.
- **An agent without subagents** calls `ChatNext` with `Helpers` false: its main loop then gets the steps of all sessions, one at a time (slow, and the questions aren't independent, but no deadlock: when a chat's tool waits for an agent, the agent's steps come through the same loop meanwhile). The parameter `Helpers` false does it for everyone.
- **Queries** (`IAiService.Complete`, query sessions: ex: a tool that looks at a picture) go to the mailbox of the chat turn that made them (an async local), else to a mailbox of the user of the `AiUsageScope`: one with an agent connected, else one whose MCP server runs.
- **Small steps:** a long tool list goes without the parameters (then with short descriptions), a long text (also the system prompt: message 0) is cut; `ChatGetTools` and `ChatGetText` give the rest (MCP clients limit the size of a tool result, ex: Claude Code about 25000 tokens).

## Key features

- The tools of the MCP server (prefix `Chat`): `ChatNext` (wait for a step), `ChatRespond` (answer a step, returns the next one), `ChatProgress` (text shown while the agent works, also tells that it still works on the step), `ChatReleaseHelper` (a helper failed), `ChatSessions`, `ChatGetSession` (a whole session again, ex: after the agent's context was compacted), `ChatGetTools` (full descriptions and parameters), `ChatGetText` (the rest of a cut text), `ChatGetFile` (a file or picture of a message as MCP image content)
- A step that the agent took but didn't answer is given again after `RedeliverSeconds` (marked `Again`), to a helper as soon as it asks again
- The chat shows a waiting text when no agent takes a step, the turn fails after `NoAgentTimeoutSeconds` without an agent
- The chat menu item **MCP agent** and its dialog (`srcWeb/aimcp/aimcp_chat.js`): the MCP url (copy, dice for a new random address and API key), the redacted API key (copy as key, bearer value or header), copy config, copy a Claude Code command (also for the Code tab of the Claude app), copy a Claude Desktop config (its chats start programs only: `npx mcp-remote`, needs Node.js), the prompt, if an agent is connected, and Stop
- `Sw.AiMcp` of the same script (`Info`, `Start`, `Stop`, `Show`): another page of the site can include it and have a start / stop button of its own (ex: the AI tab of the Gleipnir creator)
- Completions (`IAiService.Complete`) with the caller's tools: the agent's tool calls are the result; the pictures and files of all messages of the conversation go along
- The address and the API key of a user's server are kept (key value store "SysWeaverAiMcp") across starts, restarts and logins, so the agent's configuration keeps working
- The model is free (cost 0), understands text and images and uses tools; usage is an estimate (characters / 4)
- `/mcp` chat command: the state of the user's MCP server

## Key components

- [`McpAiService.cs`](McpAiService.cs) — the AI service: the model, chat and query sessions, the completion (with the pictures of the last message), the mailboxes, the chat menu item and script
- [`McpAiService.Server.cs`](McpAiService.Server.cs) — the user's MCP server: web API's `McpStart`, `McpInfo`, `McpRenew`, `McpStop` (under `Api/aimcp/`), the server instructions
- [`McpAiDriverTools.cs`](McpAiDriverTools.cs) — the MCP tools of the agent
- [`McpAiDriverTypes.cs`](McpAiDriverTypes.cs) — what the agent gets and gives (steps, messages, tool calls)
- [`McpAiMailbox.cs`](McpAiMailbox.cs) — the steps of an http session: sessions wait for answers, the agent for steps
- [`McpAiMailbox.Helpers.cs`](McpAiMailbox.Helpers.cs) — who gets a step: the agent's main loop, or the helper of the session
- [`McpAiConversation.cs`](McpAiConversation.cs) — a session's conversation and what the agent got of it
- [`McpAiRunner.cs`](McpAiRunner.cs) — the request loop (step, answer, tool calls, results, repeat)
- [`McpChatSession.cs`](McpChatSession.cs), [`McpQuerySession.cs`](McpQuerySession.cs) — the chat (and agent) and query sessions
- [`McpAiParams.cs`](McpAiParams.cs) — the parameters
- [`srcWeb/aimcp/`](srcWeb/aimcp) — the chat script with the dialog, and the icon

## Using it

Add an `McpService` and the `McpAiService` to the manifest (before the other AI services if one of those should stay the default: the newest AI service is the default one):

```json
{ "Type": "SysWeaver.AI.McpService, SysWeaver.AI.McpService", "Params": { "Url": "mcp", "Auth": "Admin" } },
{ "Type": "SysWeaver.AI.McpAiService, SysWeaver.AI.Mcp", "Params": { "McpAuth": "" } }
```

In a chat: select the model "MCP agent", open the chat menu > **MCP agent**, add the server to the agent (ex: copy the Claude Code command) and give the agent the prompt. It then answers what is written in the chat until it's told to stop.

Subagents that run in the background can't ask for permission to use a tool: allow the tools of the server beforehand, in Claude Code with `mcp__sysweaver-chat` in `permissions.allow` of its settings.

Parameters (`McpAiParams`, besides those of every AI service): `McpInstance`, `McpAuth` (who may start a server, "" = any logged in user), `WaitSeconds` (45, the longest `ChatNext` wait), `RedeliverSeconds` (180), `NoAgentTimeoutSeconds` (300), `Helpers` (true), `HelperStartSeconds` (180), `HelperTimeoutSeconds` (600), `HelperLingerSeconds` (15), `QuestionTimeoutSeconds` (1800), `MaxToolDescriptionChars` (600), `MaxStepToolChars` (40000), `MaxMessageChars` (30000), `MaxAttachments` (64).

The agent gets everything the user's chats see and the tools run with the user's rights: give the API key only to agents you trust.

## Dependencies

- SysWeaver.AI, SysWeaver.AI.McpService, SysWeaver.MicroServices.ServiceManager, SysWeaver.Storage
