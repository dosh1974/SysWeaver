using System;

namespace SysWeaver.AI
{
    //  What the external agent (the "driver") gets from and gives to the MCP tools of McpAiDriverTools

    /// <summary>
    /// The kinds of sessions that the steps come from
    /// </summary>
    public enum McpAiSessionKinds
    {
        /// <summary>
        /// A chat that a user types in
        /// </summary>
        Chat,
        /// <summary>
        /// An agent of a chat (or of another agent): the chat that created it asks it questions, its answers go back to that chat (not to the user)
        /// </summary>
        Agent,
        /// <summary>
        /// A one-off question of a tool or a service (ex: look at a picture): answer it, the session ends after the answer
        /// </summary>
        Query,
    }

    /// <summary>
    /// The roles of the messages of a session
    /// </summary>
    public enum McpAiRoles
    {
        /// <summary>
        /// The user (in an agent's session: the chat that queries the agent)
        /// </summary>
        User,
        /// <summary>
        /// You (an earlier answer)
        /// </summary>
        Assistant,
        /// <summary>
        /// The result of one of your tool calls
        /// </summary>
        Tool,
    }

    /// <summary>
    /// A file of a message
    /// </summary>
    public sealed class McpAiFile
    {
        /// <summary>
        /// The url of the file (as the chat knows it, also in your answers), or "file:{id}" for one that only you get: read it with ChatGetFile
        /// </summary>
        public String Url;

        /// <summary>
        /// The mime type, ex: "image/png"
        /// </summary>
        [AiOptional]
        public String Mime;
    }

    /// <summary>
    /// A tool call (in your answer, or of an earlier answer)
    /// </summary>
    public sealed class McpAiToolCall
    {
        /// <summary>
        /// The id of the call, its result has the same CallId. Optional in an answer (one is made).
        /// </summary>
        [AiOptional]
        public String Id;

        /// <summary>
        /// The name of the tool, one of the session's tools
        /// </summary>
        public String Name;

        /// <summary>
        /// The arguments: a json object as text, matching the tool's parameters, ex: "{\"Url\":\"https://example.com\"}". Empty for none.
        /// </summary>
        [AiOptional]
        public String Arguments;
    }

    /// <summary>
    /// A message of a session
    /// </summary>
    public sealed class McpAiMessage
    {
        /// <summary>
        /// The number of the message in its session (ChatGetText reads a cut text by it)
        /// </summary>
        public long Id;

        /// <summary>
        /// Who it is from: "User" (in an agent's session: the chat that queries the agent), "Assistant" (you, an earlier answer) or "Tool" (the result of one of your tool calls)
        /// </summary>
        public String Role;

        /// <summary>
        /// The name of the user that wrote it (a chat with several users), null if not known
        /// </summary>
        public String From;

        /// <summary>
        /// The text (markdown). A long text is cut: it ends with a note on how to read the rest (ChatGetText).
        /// </summary>
        public String Text;

        /// <summary>
        /// Files of the message (ex: images that the user attached), null if none
        /// </summary>
        public McpAiFile[] Files;

        /// <summary>
        /// The tool calls of an answer, null if none
        /// </summary>
        public McpAiToolCall[] ToolCalls;

        /// <summary>
        /// A tool result: the id of the call
        /// </summary>
        public String CallId;

        /// <summary>
        /// A tool result: the name of the tool
        /// </summary>
        public String Tool;
    }

    /// <summary>
    /// A tool that you can call in a session (through ChatRespond ToolCalls)
    /// </summary>
    public sealed class McpAiToolInfo
    {
        /// <summary>
        /// The name
        /// </summary>
        public String Name;

        /// <summary>
        /// What it does and returns
        /// </summary>
        public String Description;

        /// <summary>
        /// The json schema of the arguments (as text), null if it takes none
        /// </summary>
        public String Parameters;
    }

    /// <summary>
    /// A model call of a session: answer it with ChatRespond
    /// </summary>
    public sealed class McpAiStep
    {
        /// <summary>
        /// The id to answer with ChatRespond
        /// </summary>
        public String StepId;

        /// <summary>
        /// The session that the step belongs to (its steps keep coming until you answer one without tool calls)
        /// </summary>
        public String Session;

        /// <summary>
        /// What the session is: "Chat" (a user types in it), "Agent" (a chat created it: its answers go back to that chat, not to the user) or
        /// "Query" (a one-off question of a tool: the session ends with your answer)
        /// </summary>
        public String Kind;

        /// <summary>
        /// A short description of the session, ex: "Agent 'webbrowser' of session c1"
        /// </summary>
        public String Title;

        /// <summary>
        /// The session that created this one (an agent), null if none
        /// </summary>
        public String Parent;

        /// <summary>
        /// True if this is the first step of the session you get, or the session was cleared: forget what you know about it, the system prompt,
        /// the tools and the messages are all here
        /// </summary>
        public bool Reset;

        /// <summary>
        /// True if you got this step before but didn't answer it (ex: your call timed out)
        /// </summary>
        public bool Again;

        /// <summary>
        /// The system prompt of the session: your instructions in it. Null if it didn't change since the last step of the session.
        /// </summary>
        public String SystemPrompt;

        /// <summary>
        /// The tools of the session, null if they didn't change since the last step of the session (an empty list: no tools)
        /// </summary>
        public McpAiToolInfo[] Tools;

        /// <summary>
        /// The new messages of the session since its last step: a user message, the results of your tool calls (and user messages sent
        /// while you worked)
        /// </summary>
        public McpAiMessage[] New;

        /// <summary>
        /// About the step (ex: the tools' parameters were left out to keep the step small: ChatGetTools gives them), null if nothing
        /// </summary>
        public String Note;

        internal McpAiStep Clone() => (McpAiStep)MemberwiseClone();
    }

    /// <summary>
    /// A helper to start: a subagent of yours that answers the steps of one session, while you and the other helpers answer theirs
    /// </summary>
    public sealed class McpAiHelperInfo
    {
        /// <summary>
        /// The id that the helper gives in all of its calls (ChatNext, ChatRespond)
        /// </summary>
        public String Helper;

        /// <summary>
        /// The session that it answers
        /// </summary>
        public String Session;

        /// <summary>
        /// "Agent": it answers an agent of the chat until its task is complete; "Query": one question (ex: of a critic), always for a new subagent
        /// </summary>
        public String Kind;

        /// <summary>
        /// A short description of the session, ex: "Agent 'html' of session c1"
        /// </summary>
        public String Title;

        /// <summary>
        /// The task to give the subagent, as it is: it gets everything else from ChatNext
        /// </summary>
        public String Prompt;
    }

    /// <summary>
    /// What ChatNext and ChatRespond return
    /// </summary>
    public sealed class McpAiNext
    {
        /// <summary>
        /// "Step": answer the step with ChatRespond; "StartHelpers": start a subagent in the background for each of Helpers, then call ChatNext again;
        /// "Idle": there was nothing to do, call ChatNext again; "Done": only for a helper, stop; "NotAccepted": the answer wasn't taken, the Note says why
        /// </summary>
        public String Status;

        /// <summary>
        /// The helpers to start (Status "StartHelpers"), else null
        /// </summary>
        public McpAiHelperInfo[] Helpers;

        /// <summary>
        /// The step to answer, null if none
        /// </summary>
        public McpAiStep Step;

        /// <summary>
        /// The number of other steps that wait for you (sessions that work at the same time, ex: agents)
        /// </summary>
        public int Waiting;

        /// <summary>
        /// About the answer that you gave (ChatRespond), or what to do next
        /// </summary>
        public String Note;
    }

    /// <summary>
    /// Wait for work
    /// </summary>
    public sealed class McpAiNextArgs
    {
        /// <summary>
        /// The most seconds to wait for a step, 0 or less for the server's longest wait
        /// </summary>
        [AiOptional]
        public int WaitSeconds;

        /// <summary>
        /// Only for a helper: the id that it was started with, in all of its calls. Leave it out if you aren't one.
        /// </summary>
        [AiOptional]
        public String Helper;

        /// <summary>
        /// False if you can't run subagents in the background: you get the steps of all sessions yourself, one at a time (slow). It is remembered, true
        /// turns the helpers on again. Leave it out for no change.
        /// </summary>
        [AiOptional]
        public bool? Helpers;
    }

    /// <summary>
    /// The answer to a step: text, tool calls or both
    /// </summary>
    public sealed class McpAiRespondArgs
    {
        /// <summary>
        /// The step that you answer
        /// </summary>
        public String StepId;

        /// <summary>
        /// The text of the answer (markdown): what the user sees (in an agent's session: what the chat that queried it gets). With tool calls: a
        /// short note on what you do (it is shown too), or empty.
        /// </summary>
        [AiOptional]
        public String Text;

        /// <summary>
        /// Calls of the session's tools: they run on the server (as the user), their results come in a later step of the same session.
        /// Null or empty: the answer is complete.
        /// </summary>
        [AiOptional]
        public McpAiToolCall[] ToolCalls;

        /// <summary>
        /// The most seconds to wait for the next step, 0 or less for the server's longest wait
        /// </summary>
        [AiOptional]
        public int WaitSeconds;

        /// <summary>
        /// Only for a helper: the id that it was started with, in all of its calls. Leave it out if you aren't one.
        /// </summary>
        [AiOptional]
        public String Helper;
    }

    /// <summary>
    /// A helper that ended
    /// </summary>
    public sealed class McpAiHelperArgs
    {
        /// <summary>
        /// The id of the helper (from the Helpers of ChatNext, or ChatSessions)
        /// </summary>
        public String Helper;
    }

    /// <summary>
    /// Text that the user sees while you work on a step
    /// </summary>
    public sealed class McpAiProgressArgs
    {
        /// <summary>
        /// The step that you work on
        /// </summary>
        public String StepId;

        /// <summary>
        /// The text of the answer so far (markdown), it replaces what was shown before; ChatRespond gives the final text
        /// </summary>
        public String Text;
    }

    /// <summary>
    /// A session to get again
    /// </summary>
    public sealed class McpAiSessionArgs
    {
        /// <summary>
        /// The session, ex: "c1"
        /// </summary>
        public String Session;
    }

    /// <summary>
    /// The whole state of a session
    /// </summary>
    public sealed class McpAiSessionInfo
    {
        /// <summary>
        /// The session
        /// </summary>
        public String Session;

        /// <summary>
        /// What it is
        /// </summary>
        public String Kind;

        /// <summary>
        /// A short description
        /// </summary>
        public String Title;

        /// <summary>
        /// The session that created this one, null if none
        /// </summary>
        public String Parent;

        /// <summary>
        /// The step that waits for your answer, null if none
        /// </summary>
        public String StepId;

        /// <summary>
        /// The system prompt
        /// </summary>
        public String SystemPrompt;

        /// <summary>
        /// The tools
        /// </summary>
        public McpAiToolInfo[] Tools;

        /// <summary>
        /// All messages of the conversation (tool calls of earlier answers may be removed when an answer is complete)
        /// </summary>
        public McpAiMessage[] Messages;
    }

    /// <summary>
    /// The open sessions
    /// </summary>
    public sealed class McpAiSessionList
    {
        /// <summary>
        /// The sessions
        /// </summary>
        public McpAiSessionEntry[] Sessions;
    }

    /// <summary>
    /// An open session
    /// </summary>
    public sealed class McpAiSessionEntry
    {
        /// <summary>
        /// The session
        /// </summary>
        public String Session;

        /// <summary>
        /// What it is
        /// </summary>
        public String Kind;

        /// <summary>
        /// A short description
        /// </summary>
        public String Title;

        /// <summary>
        /// The session that created this one, null if none
        /// </summary>
        public String Parent;

        /// <summary>
        /// The step that waits for your answer, null if none
        /// </summary>
        public String StepId;

        /// <summary>
        /// The number of messages
        /// </summary>
        public int Messages;

        /// <summary>
        /// The id of the helper that answers it, null if none
        /// </summary>
        public String Helper;
    }

    /// <summary>
    /// The full descriptions and parameters of some tools of a session
    /// </summary>
    public sealed class McpAiToolsArgs
    {
        /// <summary>
        /// The session
        /// </summary>
        public String Session;

        /// <summary>
        /// The tool names, null or empty for all
        /// </summary>
        [AiOptional]
        public String[] Names;
    }

    /// <summary>
    /// A file to read
    /// </summary>
    public sealed class McpAiFileArgs
    {
        /// <summary>
        /// The url of the file (from a message or a tool result) or "file:{id}"
        /// </summary>
        public String Url;

        /// <summary>
        /// The session that the file is from (needed for "file:{id}" and for files of the chat's own store)
        /// </summary>
        [AiOptional]
        public String Session;
    }

    /// <summary>
    /// Read a part of the text of a message (a long text is cut in the steps)
    /// </summary>
    public sealed class McpAiTextArgs
    {
        /// <summary>
        /// The session
        /// </summary>
        public String Session;

        /// <summary>
        /// The Id of the message, 0 for the system prompt
        /// </summary>
        public long Message;

        /// <summary>
        /// The first character to return (0 for the start), ex: the offset that the note of the cut text gives
        /// </summary>
        [AiOptional]
        public int Offset;
    }

    /// <summary>
    /// A part of the text of a message
    /// </summary>
    public sealed class McpAiText
    {
        /// <summary>
        /// The text from the offset (at most the server's part length)
        /// </summary>
        public String Text;

        /// <summary>
        /// The offset of this part
        /// </summary>
        public int Offset;

        /// <summary>
        /// The length of the whole text
        /// </summary>
        public int Length;

        /// <summary>
        /// The offset of the next part, null if this part ends the text
        /// </summary>
        public int? Next;
    }
}
