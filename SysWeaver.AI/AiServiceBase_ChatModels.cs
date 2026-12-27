using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Chat;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    //  Selecting the model and the reasoning effort of a chat (IAiChatSession.ModelOptions): the menu items, the models of the dialog and the change

    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// The script that extends the chat client for AI chats (srcWeb/ai/ai_chat.js), relative to the chat page
        /// </summary>
        const String ChatScript = AiTools.WebRoot + "ai_chat.js";

        /// <summary>
        /// The function of <see cref="ChatScript"/> that shows the model dialog
        /// </summary>
        const String ModelSelectAction = "modelSelect";

        /// <summary>
        /// The id of the "Reasoning level" menu item, its children set the value
        /// </summary>
        const String ReasoningKey = "AiReasoning";

        /// <summary>
        /// The names of the reasoning efforts in the menu
        /// </summary>
        static readonly IReadOnlyDictionary<AiReasoning, String> ReasoningNames = ReadOnlyData.Dictionary(
            new KeyValuePair<AiReasoning, String>(AiReasoning.None, "None"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.Minimal, "Minimal"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.Low, "Low"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.Medium, "Medium"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.High, "High"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.ExtraHigh, "Extra high"),
            new KeyValuePair<AiReasoning, String>(AiReasoning.Max, "Max")
            );

        /// <summary>
        /// The provider of this service as shown to users, ex: "OpenAI"
        /// </summary>
        String ProviderName
        {
            get
            {
                var n = IconName;
                return String.IsNullOrEmpty(n) ? Name : System.IO.Path.GetFileNameWithoutExtension(n);
            }
        }

        #region Reasoning efforts

        /// <summary>
        /// Get the reasoning efforts that can be selected for a model (from the <see cref="AiModelCatalog"/>)
        /// </summary>
        /// <param name="model">The model id</param>
        /// <returns>The efforts from the least to the most: low, medium and high for a reasoning model without known efforts, empty if the model doesn't reason or isn't known</returns>
        protected internal virtual AiReasoning[] GetReasoningLevels(String model)
        {
            var info = String.IsNullOrEmpty(model) ? null : AiModelCatalog.Get(model);
            if (info == null)
                return [];
            //  (the names are in the order of the enum)
            var names = AiModelDocParser.ReasoningEffortNames;
            var known = new HashSet<String>(AiModelFeatures.Split(info.ReasoningEfforts), StringComparer.Ordinal);
            var res = Enumerable.Range(0, names.Count).Where(x => known.Contains(names[x])).Select(x => (AiReasoning)x).ToArray();
            if (res.Length > 0)
                return res;
            return info.Has(AiModelFeatures.Reasoning) ? [AiReasoning.Low, AiReasoning.Medium, AiReasoning.High] : [];
        }

        /// <summary>
        /// Get the closest of some reasoning efforts (the higher one if two are as close)
        /// </summary>
        /// <param name="levels">The efforts, from the least to the most</param>
        /// <param name="level">The wanted effort</param>
        /// <returns>The closest effort, null if there are none</returns>
        static AiReasoning? ClosestReasoning(AiReasoning[] levels, AiReasoning level)
            => levels.Length <= 0 ? null : levels.OrderBy(x => Math.Abs((int)x - (int)level)).ThenByDescending(x => x).First();

        /// <summary>
        /// The reasoning effort that a chat asks for
        /// </summary>
        AiReasoning GetReasoning(AiChatSessionBase s) => s.Reasoning ?? (s.ModelService ?? this).DefaultReasoning;

        #endregion//Reasoning efforts

        #region Menus

        /// <summary>
        /// The chat menu of a user: the model items (<see cref="IAiChatSession.ModelOptions"/>) and the items that were added to the chat
        /// </summary>
        ChatMenuItem[] GetChatMenus(IAiChatSession chat, ChatScopes scope, HttpSession session)
        {
            var added = chat.GetMenu(session, false);
            //  The items of the AI service that answers the chat now (they change with the model)
            if ((chat is AiChatSessionBase cs) && ((cs.ModelService ?? this).GetProviderMenus(cs, session) is { Length: > 0 } own))
                added = added == null ? own : [.. own, .. added];
            var o = chat.ModelOptions;
            if ((o == null) || (chat is not AiChatSessionBase s) || !MayChangeModel(s, scope, session?.Auth))
                return added;
            var res = new List<ChatMenuItem>();
            if (o.ModelMenu)
                res.Add(new ChatMenuItem
                {
                    Id = "AiModel",
                    Name = "Model",
                    Desc = String.Concat("Select the AI model that answers in this chat.\nNow: ", AiModelCatalog.Get(s.Model)?.Name ?? s.Model),
                    Icon = "sparkle",
                    Action = ModelSelectAction,
                    WhenIdle = true,
                });
            var levels = o.ReasoningMenu ? (s.ModelService ?? this).GetReasoningLevels(s.Model) : [];
            if (levels.Length > 0)
            {
                var current = ClosestReasoning(levels, GetReasoning(s));
                res.Add(new ChatMenuItem
                {
                    Id = ReasoningKey + "Menu",
                    Name = "Reasoning level",
                    Desc = "How much the AI model thinks before it answers: more gives better answers to hard questions, but takes longer and costs more.",
                    Icon = "gauge",
                    WhenIdle = true,
                    Children = levels.Select(x => new ChatMenuItem
                    {
                        Id = ReasoningKey,
                        Name = ReasoningNames[x],
                        Value = x.ToString(),
                        Radio = true,
                        Checked = x == current,
                    }).ToArray(),
                });
            }
            if (added != null)
                res.AddRange(added);
            return res.Count > 0 ? res.ToArray() : null;
        }

        /// <summary>
        /// Items of this AI service in the menu of a chat that it answers now (its model is one of this service), shown after the model items.
        /// The chat clients are told when they change with the model; an item's <see cref="ChatMenuItem.Action"/> is a function of <see cref="ProviderChatScript"/>.
        /// </summary>
        /// <param name="chat">The chat</param>
        /// <param name="session">The http session of the user, null if none</param>
        /// <returns>The items, null for none (the default)</returns>
        protected internal virtual ChatMenuItem[] GetProviderMenus(AiChatSessionBase chat, HttpSession session) => null;

        /// <summary>
        /// A script that extends the chat client for this AI service (ex: the functions of its <see cref="GetProviderMenus"/> items), relative to the chat page,
        /// null for none (the default). Every AI chat loads the scripts of all the AI services: a chat can change to a model of this service at any time.
        /// </summary>
        protected internal virtual String ProviderChatScript => null;

        /// <summary>
        /// The scripts of an AI chat: the one of all AI chats, the ones of the AI services and the chat's own
        /// </summary>
        String[] GetChatScripts(IAiChatSession s)
        {
            var res = new List<String> { ChatScript };
            foreach (var x in AiModelsService.GetServices(Manager).Prepend(this).Distinct())
                if ((x.ProviderChatScript is { Length: > 0 } p) && !res.Contains(p))
                    res.Add(p);
            foreach (var x in s.Scripts ?? [])
                if (!res.Contains(x))
                    res.Add(x);
            return res.ToArray();
        }

        /// <inheritdoc />
        public Task<ChatMenuItem[]> GetMenus(String providerChatId, HttpServerRequest request)
        {
            var s = GetValidatedSession(out var _, out var scope, providerChatId, request);
            return Task.FromResult(GetChatMenus(s, scope, request.Session));
        }

        #endregion//Menus

        #region Status line

        /// <summary>
        /// Tell the clients of a chat of this service that its status line changed
        /// </summary>
        internal void PushStatusChanged(AiChatSessionBase s)
        {
            var id = s.ChatId;
            if (id == null)
                return;
            var session = s.HttpSession;
            ChatController?.Notify(id, "aistatus", session, session != null ? ChatScopes.Session : ChatScopes.Global);
        }

        /// <summary>
        /// Get what the status line of a chat shows, see <see cref="AiModelsService.GetAiChatStatus"/>
        /// </summary>
        internal AiChatStatus GetChatStatus(String providerChatId, HttpServerRequest request)
        {
            if ((GetValidatedSession(out var _, out var _, providerChatId, request) is not AiChatSessionBase s) || !(s.ModelOptions?.StatusLine ?? false))
                return null;
            var model = s.Model;
            var name = AiModelCatalog.Get(model)?.Name;
            var cost = s.Cost;
            return new AiChatStatus
            {
                ModelId = model,
                ModelName = String.IsNullOrEmpty(name) ? model : name,
                Reasoning = ClosestReasoning((s.ModelService ?? this).GetReasoningLevels(model), GetReasoning(s)),
                Cost = cost.Usd,
                CostIncomplete = cost.Incomplete,
            };
        }

        #endregion//Status line

        #region Models

        /// <summary>
        /// True if a user may change the model of a chat: a chat of the user, or a shared chat that the user may clear
        /// </summary>
        static bool MayChangeModel(AiChatSessionBase s, ChatScopes scope, Authorization auth)
            => (scope == ChatScopes.Session) || ((auth != null) && auth.IsValid(s.ClearAuth));

        /// <summary>
        /// Get a chat whose model or reasoning effort the user of a request may change
        /// </summary>
        /// <exception cref="HttpResponseException">409: the chat has a fixed model, or the user may not change it</exception>
        AiChatSessionBase GetChangeableChat(out IChatController controller, out ChatScopes scope, String providerChatId, HttpServerRequest request, bool model)
        {
            var s = GetValidatedSession(out controller, out scope, providerChatId, request) as AiChatSessionBase;
            var o = s?.ModelOptions;
            if ((o == null) || !(o.ModelMenu || (o.ReasoningMenu && !model)))
                throw HttpResponseException.Refused("The AI model of this chat can't be changed");
            if (!MayChangeModel(s, scope, request.Session?.Auth))
                throw HttpResponseException.Refused("You may not change the AI model of this chat");
            return s;
        }

        /// <summary>
        /// True if a model can answer in a chat: text in and out, and tool calls
        /// </summary>
        static bool IsChatModel(AiLlmModel m)
            => AiModelFeatures.Has(m.Features, AiModelFeatures.Tools)
            && AiModelFeatures.Has(m.Features, AiModelFeatures.Text)
            && AiModelFeatures.Has(m.Features, AiModelFeatures.TextOut)
            && !AiModelFeatures.Has(m.Features, AiModelFeatures.Realtime);

        /// <summary>
        /// True if a user may select a model of this service in a chat: the service allows it (the allow and block lists and the cost limits of the service) and
        /// its cost is within the limit of the chat (<see cref="AiChatModelOptions.MaxReferenceCost"/>, not for admins)
        /// </summary>
        bool MaySelectModel(String model, AiChatModelOptions o, Authorization auth)
        {
            if (!IsModelAllowed(model))
                return false;
            var max = o.MaxReferenceCost;
            if ((max <= 0) || ((auth != null) && auth.IsValid(Authorization.RoleAdmin)))
                return true;
            var cost = AiModelCatalog.Get(model)?.ReferenceCost;
            return cost.HasValue ? (cost.Value <= max) : ModelFilter.AllowUnknownCost;
        }

        /// <summary>
        /// The models of this service that a user may select in a chat (deprecated ones can't be selected)
        /// </summary>
        async Task<AiLlmModel[]> GetSelectableModels(AiChatModelOptions o, Authorization auth)
        {
            var seen = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            return (await GetLlmModels().ConfigureAwait(false))
                .Where(x => !String.IsNullOrEmpty(x?.Id) && IsChatModel(x) && !AiModelFeatures.IsDeprecated(x.Features) && MaySelectModel(x.Id, o, auth) && seen.Add(x.Id))
                .ToArray();
        }

        /// <summary>
        /// The AI services whose models can be selected in a chat, the one that runs its model first
        /// </summary>
        AiServiceBase[] GetModelServices(AiChatSessionBase s)
        {
            var current = s.ModelService ?? this;
            if (!s.ModelOptions.OtherProviders)
                return [current];
            return [current, .. AiModelsService.GetServices(Manager).Where(x => x != current)];
        }

        /// <summary>
        /// True if a chat can't be moved to another provider: the model has got messages, or it has agents
        /// </summary>
        static bool HasConversation(AiChatSessionBase s, AiMessageUsageFlags usage)
            => (usage != AiMessageUsageFlags.None) || (s.Agents.Count > 0);

        /// <summary>
        /// Get the models that a user can select in a chat, see <see cref="AiModelsService.GetAiChatModels"/>
        /// </summary>
        internal async Task<AiChatModels> GetChatModels(String providerChatId, HttpServerRequest request)
        {
            var s = GetChangeableChat(out var _, out var _, providerChatId, request, true);
            var auth = request.Session?.Auth;
            var o = s.ModelOptions;
            var services = GetModelServices(s);
            var current = services[0];
            var lists = await Task.WhenAll(services.Select(async x =>
            {
                try
                {
                    return await x.GetSelectableModels(o, auth).ConfigureAwait(false);
                }
                catch
                {
                    //  (a service that can't list its models now, ex: no connection, has none to select)
                    return [];
                }
            })).ConfigureAwait(false);
            //  The model of the chat is always listed
            if (!lists[0].Any(x => String.Equals(x.Id, s.Model, StringComparison.OrdinalIgnoreCase)))
            {
                var m = new AiLlmModel { Id = s.Model };
                AddCatalogInfo([m]);
                lists[0] = [m, .. lists[0]];
            }
            var usage = s.GetMessageUsageFlags();
            var hasConversation = HasConversation(s, usage);
            var res = new List<AiChatModel>();
            for (int i = 0; i < services.Length; ++i)
            {
                var service = services[i];
                var provider = service.ProviderName;
                //  (two services of the same provider: tell them apart)
                if (services.Any(x => (x != service) && String.Equals(x.ProviderName, provider, StringComparison.OrdinalIgnoreCase)) && !String.Equals(provider, service.Name, StringComparison.OrdinalIgnoreCase))
                    provider = String.Concat(provider, " (", service.Name, ')');
                var icon = service.IconUrl;
                res.AddRange(lists[i]
                    .Select(x =>
                    {
                        var isCurrent = (service == current) && String.Equals(x.Id, s.Model, StringComparison.OrdinalIgnoreCase);
                        var missing = isCurrent ? null : AiMessageUsage.GetMissingFeatures(usage, x.Features);
                        return new AiChatModel
                        {
                            Id = x.Id,
                            Name = String.IsNullOrEmpty(x.Name) ? x.Id : x.Name,
                            Description = x.Description,
                            Service = service.Name,
                            Provider = provider,
                            Icon = icon,
                            Features = x.Features,
                            Released = x.Released,
                            ReasoningLevels = service.GetReasoningLevels(x.Id),
                            InputTokenLimit = x.InputTokenLimit,
                            OutputTokenLimit = x.OutputTokenLimit,
                            InputCost = x.InputCost,
                            CachedInputCost = x.CachedInputCost,
                            OutputCost = x.OutputCost,
                            ReferenceCost = x.ReferenceCost,
                            Current = isCurrent,
                            Blocked = hasConversation && (service != current) ? AiChatModelBlocks.Provider : missing != null ? AiChatModelBlocks.Features : AiChatModelBlocks.None,
                            MissingFeatures = missing,
                        };
                    }));
            }
            return new AiChatModels
            {
                //  (a stable sort: the chat's own AI service first among the equal ones)
                Models = res
                    .OrderBy(x => x.Blocked != AiChatModelBlocks.None)
                    .ThenByDescending(x => x.Released ?? DateOnly.MinValue)
                    .ThenBy(x => x.ReferenceCost ?? double.MaxValue)
                    .ThenBy(x => x.Id, StringComparer.Ordinal)
                    .ToArray(),
                Reasoning = ClosestReasoning(current.GetReasoningLevels(s.Model), GetReasoning(s)),
            };
        }

        /// <summary>
        /// Select what the user selected before in a private chat, see <see cref="AiChatModelRequest.Restore"/>
        /// </summary>
        /// <returns>True if the chat uses it, false if it was ignored</returns>
        internal async Task<bool> RestoreChatModel(String providerChatId, AiChatModelRequest r, HttpServerRequest request)
        {
            GetValidatedSession(out var _, out var scope, providerChatId, request);
            if (scope != ChatScopes.Session)
                return false;
            try
            {
                await SetChatModel(providerChatId, r, request).ConfigureAwait(false);
                return true;
            }
            catch (HttpResponseException)
            {
                return false;
            }
        }

        /// <summary>
        /// Change the model and / or the reasoning effort of a chat, see <see cref="AiModelsService.SetAiChatModel"/>
        /// </summary>
        /// <exception cref="HttpResponseException">409 with the reason: the change isn't possible</exception>
        internal async Task SetChatModel(String providerChatId, AiChatModelRequest r, HttpServerRequest request)
        {
            var modelId = r.ModelId?.Trim();
            var s = GetChangeableChat(out var c, out var scope, providerChatId, request, !String.IsNullOrEmpty(modelId));
            var o = s.ModelOptions;
            var current = s.ModelService ?? this;
            var currentModel = s.Model;
            var service = current;
            if (!String.IsNullOrWhiteSpace(r.Service))
                service = GetModelServices(s).FirstOrDefault(x => String.Equals(x.Name, r.Service.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw HttpResponseException.Refused("The AI provider " + r.Service.ToQuoted() + " isn't available in this chat");
            if (String.IsNullOrEmpty(modelId))
            {
                if (service != current)
                    throw HttpResponseException.Refused("Select a model of the AI provider " + r.Service.ToQuoted());
                modelId = currentModel;
            }
            //  The model must be one that the user can select (the one in use may always stay)
            String features = null;
            var change = (service != current) || !String.Equals(modelId, currentModel, StringComparison.OrdinalIgnoreCase);
            if (change)
            {
                var m = (await service.GetSelectableModels(o, request.Session?.Auth).ConfigureAwait(false)).FirstOrDefault(x => String.Equals(x.Id, modelId, StringComparison.OrdinalIgnoreCase))
                    ?? throw HttpResponseException.Refused("The AI model " + modelId.ToQuoted() + " isn't available in this chat");
                modelId = m.Id;
                features = m.Features;
            }
            else
                modelId = currentModel;
            var levels = service.GetReasoningLevels(modelId);
            AiReasoning reasoning;
            if (r.Reasoning is AiReasoning wanted)
            {
                if (r.Restore)
                    wanted = ClosestReasoning(levels, wanted) ?? wanted;
                else if (!levels.Contains(wanted))
                    throw HttpResponseException.Refused("The AI model " + modelId.ToQuoted() + " doesn't have the reasoning level " + (ReasoningNames.TryGetValue(wanted, out var n) ? n : wanted.ToString()).ToQuoted());
                reasoning = wanted;
            }
            else
                reasoning = ClosestReasoning(levels, GetReasoning(s)) ?? GetReasoning(s);
            //  (ex: the page is opened again)
            if (r.Restore && !change && (reasoning == GetReasoning(s)))
                return;

            if (!await s.BeginChange().ConfigureAwait(false))
                throw HttpResponseException.Refused("The AI is answering: wait until it's done (or stop it), then change the model");
            try
            {
                using (await s.ChatQueryLock.Lock().ConfigureAwait(false))
                {
                    //  (another request may have changed it since it was validated)
                    if (((s.ModelService ?? this) != current) || (s.Model != currentModel))
                        throw HttpResponseException.Refused("The AI model was changed by someone else, try again");
                    if (change)
                    {
                        var usage = s.GetMessageUsageFlags();
                        if ((service != current) && HasConversation(s, usage))
                            throw HttpResponseException.Refused("The conversation can't be moved to another AI provider: clear the chat first");
                        var missing = AiMessageUsage.GetMissingFeatures(usage, features);
                        if (missing != null)
                            throw HttpResponseException.Refused("The conversation has content that the AI model " + modelId.ToQuoted() + " doesn't understand (" + missing + "): clear the chat first");
                    }
                    if (service == current)
                    {
                        s.ModelService = service;
                        s.ChangeModel(modelId, reasoning);
                    }
                    else
                        ReplaceChat(s, scope, providerChatId, request.Session, service, modelId, reasoning);
                }
            }
            finally
            {
                s.EndAnswerTurn();
            }
            c.MenusChanged(providerChatId, request.Session, scope);
        }

        /// <summary>
        /// Replace a chat session that has an empty conversation by a session of another AI service, with the same settings, tools and messages
        /// </summary>
        void ReplaceChat(AiChatSessionBase s, ChatScopes scope, String providerChatId, HttpSession session, AiServiceBase service, String model, AiReasoning reasoning)
        {
            static String Tokens(IReadOnlyList<String> x) => x == null ? null : String.Join(',', x);
            var n = service.NewChatSession(s.IsPrivate, new AiSessionParams
            {
                Model = model,
                Reasoning = reasoning,
            }, Tokens(s.JoinAuth), Tokens(s.ClearAuth), false, s.AiMemory, s.OptimizePrompt) as AiChatSessionBase
                ?? throw HttpResponseException.Refused("The AI provider " + service.ProviderName.ToQuoted() + " can't be used in this chat");
            n.TakeOver(s);
            n.ModelService = service;
            n.ChatId = providerChatId;
            if (scope == ChatScopes.Session)
            {
                if (s.HttpSessionOwner != null)
                    Interlocked.Exchange(ref n.HttpSessionOwner, new AiChatSessionBase.HttpSessionLink(n, session))?.Unhook();
                session.Set<IAiChatSession>(SessionChatPrefix + providerChatId, n);
            }
            else
                ChatSessions[providerChatId] = n;
            s.ChatId = null;
            s.Dispose();
        }

        #endregion//Models
    }
}
