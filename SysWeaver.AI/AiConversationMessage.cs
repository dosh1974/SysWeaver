using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SysWeaver.AI
{
    /// <summary>
    /// The kinds of messages in an AI conversation
    /// </summary>
    public enum AiMessageKind
    {
        /// <summary>
        /// A message from the user (its text and attachments)
        /// </summary>
        User,
        /// <summary>
        /// An answer of the model (its text, and the tool calls it made in the same message, if any)
        /// </summary>
        Answer,
        /// <summary>
        /// A tool call of the model (a message of only tool calls)
        /// </summary>
        ToolCall,
        /// <summary>
        /// The result of one or more tool calls
        /// </summary>
        ToolResult,
    }

    /// <summary>
    /// A message of an AI conversation (a chat session's history as the model gets it): its id, what it is and whether it is hidden.
    /// Every message the model gets has an id, unique in its chat session (never reused).
    /// User messages and tool results show it inline ("[#12]"), the model's own answers and tool calls are listed by the ListMessages tool.
    /// </summary>
    public sealed class AiConversationMessage
    {
        internal AiConversationMessage(long id, AiMessageKind kind, String tool, String body)
        {
            Id = id;
            Kind = kind;
            Tool = tool;
            Body = body ?? "";
        }

        /// <summary>
        /// The id of the message, unique in its chat session
        /// </summary>
        public readonly long Id;

        /// <summary>
        /// What the message is
        /// </summary>
        public readonly AiMessageKind Kind;

        /// <summary>
        /// The names of the tools called (tool calls, answers with tool calls) or of the tools that gave the results (when the API tells), else null
        /// </summary>
        public readonly String Tool;

        /// <summary>
        /// The content of the message as text, as the model gets it when it is shown (no attachments, no id)
        /// </summary>
        public readonly String Body;

        String InternalHide;

        /// <summary>
        /// If not null, the message is hidden: the model gets "Hidden: " and this text in place of its content (and no attachments).
        /// Set by the HideMessage tool, cleared by the ShowMessage tool.
        /// </summary>
        public String Hide
        {
            get => Volatile.Read(ref InternalHide);
            set => Volatile.Write(ref InternalHide, value);
        }

        /// <summary>
        /// True once the model has asked for the hidden message again: it isn't hidden for it any more (see <see cref="AiChatSessionBase.HideOldResults"/>)
        /// </summary>
        internal volatile bool Wanted;

        /// <summary>
        /// The hide reason of the requests that are sent (a change of <see cref="Hide"/> is applied when the session's next request or next turn is built)
        /// </summary>
        internal String Applied;

        /// <summary>
        /// The prefix of the text that replaces the content of a hidden message
        /// </summary>
        public const String HiddenPrefix = "Hidden: ";

        /// <summary>
        /// The text that replaces the content of a hidden message
        /// </summary>
        /// <param name="reason">The reason it was hidden</param>
        /// <returns>The text</returns>
        public static String HiddenText(String reason) => HiddenPrefix + reason;

        /// <summary>
        /// The arguments of a hidden tool call (json): {"hidden": text}
        /// </summary>
        /// <param name="text">The hidden text (<see cref="HiddenText(string)"/>)</param>
        /// <returns>The json text</returns>
        public static String HiddenArguments(String text) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<String, String> { { "hidden", text } });

        /// <summary>
        /// The inline id of a message, ex: "[#12]"
        /// </summary>
        /// <param name="id">The message id</param>
        /// <returns>The text</returns>
        public static String IdText(long id) => String.Concat("[#", id.ToString(), "]");

        /// <inheritdoc />
        public override string ToString() => String.Concat(IdText(Id), " ", Kind.ToString(), Hide == null ? "" : " (hidden)");
    }

    /// <summary>
    /// What a provider tells about one of its API messages, see <see cref="AiConversationMessages{T}"/>
    /// </summary>
    /// <param name="Kind">What the message is</param>
    /// <param name="Tool">The tool names (calls, or results when the API tells), else null</param>
    /// <param name="Body">The content as text (no attachments)</param>
    public readonly record struct AiMessageInfo(AiMessageKind Kind, String Tool, String Body);

    /// <summary>
    /// Tracks the API messages of a chat session (any API message type): gives every message an id the first time it is sent,
    /// labels user messages and tool results with it ("[#12]") and replaces the content of hidden messages.
    /// The labelled and hidden copies are made once per message (and per hide reason), so the same message is sent the same way every time (prompt caching).
    /// </summary>
    /// <typeparam name="T">The API message type</typeparam>
    public sealed class AiConversationMessages<T> where T : class
    {
        /// <summary>
        /// Create a tracker
        /// </summary>
        /// <param name="session">The chat session</param>
        /// <param name="describe">Describe a message, return null for messages that have no id and can't be hidden (ex: reasoning items)</param>
        /// <param name="label">Get the message as it is sent when shown: a copy with its id inline (user messages, tool results) or the message itself</param>
        /// <param name="hidden">Get the hidden message: a copy with its content replaced by the text (id inline for user messages and tool results), tool call ids kept so that calls and results still pair</param>
        public AiConversationMessages(AiChatSessionBase session, Func<T, AiMessageInfo?> describe, Func<T, long, T> label, Func<T, long, String, T> hidden)
        {
            Session = session;
            Describe = describe;
            Label = label;
            Hidden = hidden;
        }

        readonly AiChatSessionBase Session;
        readonly Func<T, AiMessageInfo?> Describe;
        readonly Func<T, long, T> Label;
        readonly Func<T, long, String, T> Hidden;

        sealed class Entry
        {
            public AiConversationMessage Message;
            public T Labelled;
            public T HiddenItem;
            public String HiddenFor;
        }

        readonly ConditionalWeakTable<T, Entry> Entries = new ConditionalWeakTable<T, Entry>();

        static readonly Entry Untracked = new Entry();

        /// <summary>
        /// Get the messages as they are sent (labelled, hidden ones replaced), and make them the session's current conversation (see ListMessages).
        /// </summary>
        /// <param name="items">The API messages, in order</param>
        /// <param name="newTurn">True for the first request of a turn (a user message): hide changes are applied here if the session doesn't apply them within a turn</param>
        /// <param name="hiddenAt">Optional, set to which of the returned messages are hidden replacements</param>
        /// <returns>The messages to send (one for each input message)</returns>
        public List<T> Map(IEnumerable<T> items, bool newTurn, List<bool> hiddenAt = null)
        {
            var res = new List<T>();
            var sent = new List<AiConversationMessage>();
            var apply = newTurn || Session.HideWithinTurn;
            if (newTurn)
                Session.HideOldResults();
            hiddenAt?.Clear();
            foreach (var item in items)
            {
                if (!Entries.TryGetValue(item, out var e))
                {
                    var d = Describe(item);
                    if (d == null)
                        e = Untracked;
                    else
                    {
                        var v = d.Value;
                        e = new Entry
                        {
                            Message = new AiConversationMessage(Session.NextConversationId(), v.Kind, v.Tool, v.Body),
                        };
                    }
                    Entries.AddOrUpdate(item, e);
                }
                var m = e.Message;
                if (m == null)
                {
                    res.Add(item);
                    hiddenAt?.Add(false);
                    continue;
                }
                if (apply)
                    m.Applied = m.Hide;
                sent.Add(m);
                var h = m.Applied;
                if (h != null)
                {
                    if (!String.Equals(e.HiddenFor, h, StringComparison.Ordinal))
                    {
                        e.HiddenItem = Hidden(item, m.Id, AiConversationMessage.HiddenText(h));
                        e.HiddenFor = h;
                    }
                    res.Add(e.HiddenItem);
                    hiddenAt?.Add(true);
                    continue;
                }
                e.Labelled ??= Label(item, m.Id);
                res.Add(e.Labelled);
                hiddenAt?.Add(false);
            }
            Session.SetConversation(sent);
            return res;
        }

        /// <summary>
        /// A provider replaced a message by a changed copy (ex: thinking removed): the copy keeps the message's id and hide state
        /// </summary>
        /// <param name="from">The old message</param>
        /// <param name="to">The new message</param>
        public void Moved(T from, T to)
        {
            if (ReferenceEquals(from, to))
                return;
            if (!Entries.TryGetValue(from, out var e))
                return;
            //  (the copies were made of the old message)
            Entries.AddOrUpdate(to, e == Untracked ? e : new Entry { Message = e.Message });
        }
    }
}
