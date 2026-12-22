using System;
using System.Linq;
using System.Reflection;
using System.Text;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters of the HideMessage tool
    /// </summary>
    public sealed class AiHideMessage
    {
        /// <summary>
        /// The id of the message (the number of its "[#12]", or as ListMessages lists it)
        /// </summary>
        public int Id;

        /// <summary>
        /// Why it is hidden, a short summary of what you need to remember of it (it replaces the message's content)
        /// </summary>
        public String Reason;
    }

    /// <summary>
    /// Parameters of the ShowMessage tool
    /// </summary>
    public sealed class AiShowMessage
    {
        /// <summary>
        /// The id of the message (the number of its "[#12]")
        /// </summary>
        public int Id;

        /// <summary>
        /// True to also get the message's content now (its text, no attachments)
        /// </summary>
        public bool Get;
    }

    /// <summary>
    /// The tools a model uses to hide messages of its conversation (to keep its context small) and show them again.
    /// One instance serves every chat session (the tool cache binds a tool name to one instance): the session is the one of the tool call's context.
    /// </summary>
    sealed class AiMessageTools
    {
        AiMessageTools()
        {
        }

        /// <summary>
        /// The most messages ListMessages lists
        /// </summary>
        const int MaxListed = 30;

        internal static readonly AiMessageTools Instance = new AiMessageTools();

        internal static readonly MethodInfo Method_HideMessage = typeof(AiMessageTools).GetMethod(nameof(HideMessage), BindingFlags.NonPublic | BindingFlags.Instance);
        internal static readonly MethodInfo Method_ShowMessage = typeof(AiMessageTools).GetMethod(nameof(ShowMessage), BindingFlags.NonPublic | BindingFlags.Instance);
        internal static readonly MethodInfo Method_ListMessages = typeof(AiMessageTools).GetMethod(nameof(ListMessages), BindingFlags.NonPublic | BindingFlags.Instance);

        static AiChatSessionBase SessionOf(HttpServerRequest request)
        {
            Object c = null;
            request?.Properties.TryGetValue(OpenAiToolExt.RequestAiToolContext, out c);
            return ((c as AiToolContext)?.Session as AiChatSessionBase) ?? throw new Exception("The messages can only be changed from a chat");
        }

        static AiConversationMessage Find(AiChatSessionBase s, long id)
            => s.ConversationMessages.FirstOrDefault(x => x.Id == id) ?? throw new Exception(String.Concat("There is no message #", id.ToString(), " in this conversation (ListMessages lists them)"));

        String When(AiChatSessionBase s) => s.HideWithinTurn ? "from your next request" : "from the next user message";

        /// <summary>
        /// Hide a message of this conversation, to keep your context small and focused: from then on you get "Hidden: " and the reason in place of its content (and none of its attachments).
        /// Only worth it for a large result (thousands of characters) right after you have used it: hiding an old one makes everything after it be read anew at full price.
        /// Large old tool results are hidden for you between the user's messages.
        /// Make the reason a short summary of what you still need to know of it.
        /// User messages and tool results start with their id ("[#12]"), ListMessages lists every message with its id.
        /// ShowMessage shows it again.
        /// </summary>
        /// <param name="data">The message and the reason</param>
        /// <param name="request"></param>
        /// <returns>What was done</returns>
        [AiTool("🙈")]
        String HideMessage(AiHideMessage data, HttpServerRequest request)
        {
            var s = SessionOf(request);
            var reason = data?.Reason?.Trim();
            if (String.IsNullOrEmpty(reason))
                throw new Exception("Give a reason: a short summary of what you need to remember of the message");
            var m = Find(s, data.Id);
            m.Hide = reason;
            return String.Concat("Message #", m.Id.ToString(), " is hidden ", When(s), ".");
        }

        /// <summary>
        /// Show a message of this conversation that was hidden (by the server or HideMessage, its "Hidden: ..." text stands in its place): from then on you get its content again (its text, no attachments).
        /// Set get to true to also get its content now.
        /// </summary>
        /// <param name="data">The message, and whether to get its content now</param>
        /// <param name="request"></param>
        /// <returns>What was done, or the message's content</returns>
        [AiTool("🐵")]
        String ShowMessage(AiShowMessage data, HttpServerRequest request)
        {
            var s = SessionOf(request);
            var m = Find(s, data?.Id ?? 0);
            var was = m.Hide;
            m.Hide = null;
            m.Wanted = true;
            if (data.Get)
                return m.Body;
            return was == null
                ? String.Concat("Message #", m.Id.ToString(), " was not hidden.")
                : String.Concat("Message #", m.Id.ToString(), " is shown ", When(s), ".");
        }

        /// <summary>
        /// List the large messages of this conversation (the ones worth hiding) and the hidden ones: the id, what it is (user, answer, tool call, tool result), its size in chars and the start of its content, or why it is hidden.
        /// Tool results and user messages show their id already: you rarely need this.
        /// </summary>
        /// <param name="minChars">The least size to list, 0 for 1000</param>
        /// <param name="request"></param>
        /// <returns>One line per message</returns>
        [AiTool("📜")]
        String ListMessages(int minChars, HttpServerRequest request)
        {
            var s = SessionOf(request);
            var sb = new StringBuilder();
            var least = minChars > 0 ? minChars : 1000;
            var all = s.ConversationMessages;
            //  (the list becomes a message of the conversation too: only the largest)
            var list = all.Where(x => (x.Hide != null) || (x.Body.Length >= least)).ToList();
            if (list.Count > MaxListed)
                list = list.OrderByDescending(x => x.Hide == null ? x.Body.Length : 0).Take(MaxListed).OrderBy(x => x.Id).ToList();
            foreach (var m in list)
            {
                sb.Append('#').Append(m.Id).Append(' ');
                switch (m.Kind)
                {
                    case AiMessageKind.User:
                        sb.Append("user");
                        break;
                    case AiMessageKind.Answer:
                        sb.Append("answer");
                        break;
                    case AiMessageKind.ToolCall:
                        sb.Append("tool call");
                        break;
                    case AiMessageKind.ToolResult:
                        sb.Append("tool result");
                        break;
                }
                if (m.Tool != null)
                    sb.Append(" (").Append(m.Tool).Append(')');
                var body = m.Body;
                sb.Append(", ").Append(body.Length).Append(" chars");
                var h = m.Hide;
                if (h != null)
                {
                    sb.Append(", hidden: ").Append(h).Append('\n');
                    continue;
                }
                var p = body.Length > 80 ? body.Substring(0, 80) + "…" : body;
                sb.Append(": ").Append(p.Replace('\n', ' ').Replace('\r', ' ')).Append('\n');
            }
            if (list.Count < all.Count)
                sb.Append(all.Count - list.Count).Append(" more messages, ").Append(all.Except(list).Sum(x => (long)x.Body.Length)).Append(" chars together\n");
            return sb.Length > 0 ? sb.ToString() : "No messages yet.";
        }
    }
}
