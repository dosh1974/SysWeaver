using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public abstract partial class AiChatSessionBase
    {
        #region Model selection

        /// <inheritdoc />
        public AiChatModelOptions ModelOptions { get; set; }

        /// <inheritdoc />
        public String[] Scripts { get; set; }

        AiServiceBase InternalModelService;

        /// <summary>
        /// The AI service that runs the model of the chat: <see cref="OwnerService"/> (that also has the agent templates of the chat), or another one after
        /// a user selected a model of another provider
        /// </summary>
        internal AiServiceBase ModelService
        {
            get => InternalModelService ?? OwnerService;
            set => InternalModelService = value;
        }

        /// <summary>
        /// The AI service that runs the model of the chat now (ex: for a completion with the chat's <see cref="AiQuerySessionBase.Model"/>), null if not known
        /// </summary>
        public IAiService ModelAiService => ModelService;

        /// <inheritdoc />
        public abstract AiMessageUsageFlags GetMessageUsageFlags();

        /// <summary>
        /// Use another model of the same provider or another reasoning effort for the coming requests, the API specific part of a model change:
        /// call <see cref="AiQuerySessionBase.SetModel"/> and update everything that depends on the model. When the model differs from
        /// <see cref="AiQuerySessionBase.Model"/>, remove what only the old model can read from the conversation (ex: signed or encrypted reasoning).
        /// No request runs while it's called.
        /// </summary>
        /// <param name="model">The model id (it may be used, see <see cref="AiServiceBase.IsModelAllowed"/>)</param>
        /// <param name="reasoning">The reasoning effort</param>
        protected abstract void ApplyModel(String model, AiReasoning reasoning);

        /// <summary>
        /// Use another model of the same provider or another reasoning effort (call between <see cref="TryBeginChange"/> and <see cref="EndAnswerTurn"/>)
        /// </summary>
        /// <param name="model">The model id</param>
        /// <param name="reasoning">The reasoning effort</param>
        internal void ChangeModel(String model, AiReasoning reasoning)
        {
            var old = Model;
            ApplyModel(model, reasoning);
            Reasoning = reasoning;
            //  (the agent is named after its model unless the application named it)
            if (String.Equals(AgentName, old, StringComparison.Ordinal))
                AgentName = model;
        }

        /// <summary>
        /// The number of user messages that are handled now, from when they came in (before their answer starts) until they are answered
        /// </summary>
        int IncomingMessages;

        /// <summary>
        /// A user message came in: the model may not change until it is handled (call <see cref="EndUserMessage"/> then)
        /// </summary>
        internal void BeginUserMessage()
        {
            lock (InputLock)
                ++IncomingMessages;
        }

        /// <summary>
        /// A user message is handled, see <see cref="BeginUserMessage"/>
        /// </summary>
        internal void EndUserMessage()
        {
            lock (InputLock)
                --IncomingMessages;
        }

        /// <summary>
        /// True if an answer is being written in the chat, as the users see it
        /// </summary>
        bool IsAnswerShown
        {
            get
            {
                lock (Messages)
                    return Messages.Any(x => (x.Flags & Chat.ChatMessageFlags.IsWorking) != 0);
            }
        }

        /// <summary>
        /// <see cref="TryBeginChange"/>, but wait for an answer that is shown as done and is about to end
        /// </summary>
        /// <returns>False if an answer runs or the chat is disposed</returns>
        internal async Task<bool> BeginChange()
        {
            for (int i = 0; !TryBeginChange(); ++i)
            {
                if ((i >= 40) || Disposed || IsAnswerShown)
                    return false;
                await Task.Delay(50).ConfigureAwait(false);
            }
            return true;
        }

        /// <summary>
        /// Reserve the chat for a change that no answer may run during: user messages wait until <see cref="EndAnswerTurn"/>
        /// </summary>
        /// <returns>False if a user message is handled, an answer runs or the chat is disposed</returns>
        internal bool TryBeginChange()
        {
            lock (InputLock)
            {
                if (Disposed || AnswerRunning || (IncomingMessages > 0))
                    return false;
                AnswerRunning = true;
                return true;
            }
        }

        /// <summary>
        /// Become the replacement of another chat session that has an empty conversation (its model is of another AI service): take over everything that
        /// was set or added to it, its chat messages and its file store. The caller stores this session in its place and disposes it.
        /// </summary>
        /// <param name="from">The session to replace</param>
        internal void TakeOver(AiChatSessionBase from)
        {
            TakeSetup(from);
            OwnerService = from.OwnerService;
            ModelOptions = from.ModelOptions;
            Scripts = from.Scripts;
            //  Events
            OnUserMessage = from.OnUserMessage;
            OnAiResponseCompleted = from.OnAiResponseCompleted;
            OnCleared = from.OnCleared;
            //  Menus and commands: this session has its own of the ones that every session makes, the added ones are taken and the removed ones removed
            AddOrder = Interlocked.Read(ref from.AddOrder);
            TakeEntries(Values, from.Values);
            TakeEntries(Commands, from.Commands);
            //  Appearance (a name and an image that are the defaults of the model and the provider follow the new ones)
            ThinkMessage = from.ThinkMessage;
            LimitPatience = from.LimitPatience;
            AnswerChecks = from.AnswerChecks;
            if (!String.Equals(from.AgentName, from.Model, StringComparison.Ordinal))
            {
                AgentName = from.AgentName;
                AgentSpeechName = from.AgentSpeechName;
            }
            if (!String.Equals(from.AgentImageUrl, from.DefaultAgentImageUrl, StringComparison.Ordinal))
                AgentImageUrl = from.AgentImageUrl;
            ErrorName = from.ErrorName;
            ErrorImageUrl = from.ErrorImageUrl;
            DebugImageUrl = from.DebugImageUrl;
            WorkingImageUrl = from.WorkingImageUrl;
            EnableSpeechByDefault = from.EnableSpeechByDefault;
            SpeechNames = from.SpeechNames;
            Voices = from.Voices;
            //  Settings
            AllowUserMarkDown = from.AllowUserMarkDown;
            AllowStore = from.AllowStore;
            CanTranslate = from.CanTranslate;
            CanShowProfile = from.CanShowProfile;
            CanUpload = from.CanUpload;
            AutoRemoveToolCalls = from.AutoRemoveToolCalls;
            OptimizePrompt = from.OptimizePrompt;
            GetSystemPrompt = from.GetSystemPrompt;
            AgentMemoryName = from.AgentMemoryName;
            AgentMemoryFor = from.AgentMemoryFor;
            Enhancer = from.Enhancer;
            ResolvePrompt = from.ResolvePrompt;
            Briefing = from.Briefing;
            FormatUserMessage = from.FormatUserMessage;
            CheckAnswer = from.CheckAnswer;
            IncludeRestApi = from.IncludeRestApi;
            Props = from.Props;
            DocumentTypes = from.DocumentTypes;
            Validators = from.Validators;
            AgentTemplates = from.AgentTemplates;
            HiddenTemplateIds = from.HiddenTemplateIds;
            HiddenTemplateTypes = from.HiddenTemplateTypes;
            var used = from.Usage;
            AddUsage(used.Input, used.CachedInput, used.Output);
            (InternalCost, InternalCostIncomplete) = from.Cost;
            //  Files
            FileStoreLimits = from.FileStoreLimits;
            ExternalFileStore = from.ExternalFileStore;
            TakeFileStore(from);
            //  The messages that are shown (the conversation is empty)
            ConversationIdCounter = Interlocked.Read(ref from.ConversationIdCounter);
            lock (from.Messages)
            {
                lock (Messages)
                {
                    InternalMsgId = from.MsgId;
                    Messages.AddRange(from.Messages);
                    foreach (var x in from.MessageLookup)
                        MessageLookup[x.Key] = x.Value;
                }
            }
        }

        /// <summary>
        /// Make a dictionary have the keys of another one, values that it already has are kept (they are bound to this session)
        /// </summary>
        static void TakeEntries<T>(ConcurrentDictionary<String, T> to, ConcurrentDictionary<String, T> from)
        {
            foreach (var x in to.Keys.Where(x => !from.ContainsKey(x)).ToArray())
                to.TryRemove(x, out var _);
            foreach (var x in from)
                to.TryAdd(x.Key, x.Value);
        }

        #endregion//Model selection

        #region Cost

        readonly Lock CostLock = new Lock();
        double InternalCost;
        bool InternalCostIncomplete;

        /// <summary>
        /// The estimated cost in USD of the conversation: the answers of the chat, its agents and the AI requests that its tools made (generated images
        /// are not included), and true if there also were requests to models with an unknown cost
        /// </summary>
        internal (double Usd, bool Incomplete) Cost
        {
            get
            {
                lock (CostLock)
                    return (InternalCost, InternalCostIncomplete);
            }
        }

        /// <summary>
        /// Add the cost of a request to this chat and the chats that it is an agent of
        /// </summary>
        /// <param name="usd">The cost in USD, null if it isn't known</param>
        internal void AddCost(double? usd)
        {
            for (var c = this; c != null; c = c.ParentChat)
            {
                lock (c.CostLock)
                {
                    if (usd.HasValue)
                        c.InternalCost += usd.Value;
                    else
                        c.InternalCostIncomplete = true;
                }
                c.StatusChanged();
            }
        }

        /// <summary>
        /// Start to count the cost from zero (the conversation was cleared)
        /// </summary>
        void ResetCost()
        {
            lock (CostLock)
            {
                InternalCost = 0;
                InternalCostIncomplete = false;
            }
            StatusChanged();
        }

        /// <summary>
        /// Tell the clients that what the status line shows changed (<see cref="AiChatModelOptions.StatusLine"/>)
        /// </summary>
        void StatusChanged()
        {
            if (ModelOptions?.StatusLine ?? false)
                OwnerService?.PushStatusChanged(this);
        }

        #endregion//Cost
    }
}
