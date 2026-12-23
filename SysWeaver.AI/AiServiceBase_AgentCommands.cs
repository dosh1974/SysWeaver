using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        #region Agent commands

        /// <summary>
        /// Register the chat commands "agents" and "agent"
        /// </summary>
        void AddAgentCommands()
        {
            AddCommand("agents", CmdAgents, null, "List the agent templates of this chat and its open agents");
            AddCommand("agent", CmdAgent, "<agent id or template id> [/command arguments]", "Show all details of an agent, or run a command (ex: /tools, /agents, /agent) against its chat");
        }

        static Chat.ChatMessage Md(StringBuilder p, List<Chat.ChatTextInfo> infos)
            => new Chat.ChatMessage
            {
                Text = p.ToString(),
                Format = Chat.ChatMessageFormats.MarkDown,
                TextInfos = infos.Count > 0 ? infos.ToArray() : null,
            };

        /// <summary>
        /// Markdown safe text, line breaks kept
        /// </summary>
        static String MdText(String text)
            => String.IsNullOrEmpty(text) ? "" : AiTools.MdEscape(text.Trim()).Replace("\r\n", "\n").Replace("\n", "  \n");

        static AiChatSessionBase AsChat(IAiChatSession s)
            => s as AiChatSessionBase ?? throw new Exception("Agent commands need an AI chat session");

        /// <summary>
        /// The models of a template in order, as markdown: the default (the first usable one) is bold, the ones that can't be used are struck out
        /// </summary>
        String DescribeModels(AiAgentTemplate t)
        {
            var models = t.Models;
            if ((models == null) || (models.Length <= 0))
                return "the default model of the service";
            var sb = new StringBuilder();
            bool first = true;
            foreach (var m in models)
            {
                if (m == null)
                    continue;
                var usable = IsUsable(m);
                if (sb.Length > 0)
                    sb.Append(", ");
                var name = AiTools.MdEscape(m.ToString());
                if (!usable)
                    sb.Append("~~").Append(name).Append("~~ (unavailable)");
                else
                {
                    sb.Append(first ? "**" + name + "**" : name);
                    first = false;
                }
                if (m.Reasoning != null)
                    sb.Append(" (").Append(AiTools.MdEscape(m.Reasoning.Value.ToString())).Append(" reasoning)");
            }
            return sb.Length <= 0 ? "none available" : sb.ToString();
        }

        /// <summary>
        /// The usable models of a template as plain text, the default first
        /// </summary>
        String UsableModels(AiAgentTemplate t)
        {
            var models = t.Models;
            if ((models == null) || (models.Length <= 0))
                return "the default model of the service";
            var usable = models.Where(IsUsable).Select(m => m.Reasoning == null ? m.ToString() : String.Concat(m, " (", m.Reasoning.Value, " reasoning)")).ToArray();
            return usable.Length <= 0 ? "none available" : String.Join(", ", usable);
        }

        /// <summary>
        /// Append the templates that a chat can create agents from, and its open agents: one line each, the details are in the text infos
        /// </summary>
        void AppendAgents(StringBuilder p, List<Chat.ChatTextInfo> infos, AiChatSessionBase s, HttpServerRequest r)
        {
            var haveDebug = r.Session.IsValid(["debug"]);
            var service = s.OwnerService ?? this;
            if (!s.ALlTools.Any(x => x.Key == "CreateAgent"))
                p.AppendLine("This session doesn't have the agent tools (CreateAgent), it can't create agents.  ");
            var templates = GetAgentTemplates(s, r.Session).OrderBy(x => x.Template.Id, StringComparer.OrdinalIgnoreCase).ToList();
            p.Append("Agent templates (").Append(templates.Count).AppendLine("):");
            foreach (var e in templates)
            {
                var t = e.Template;
                p.Append("- **").Append(AiTools.MdEscape(t.Id)).AppendLine("**");
                var rows = new List<Chat.ChatTextInfoRow>
                {
                    new("Agent template", t.Id),
                    new("Type", haveDebug ? e.Type.FullName : e.Type.Name),
                    new("Models", service.UsableModels(t)),
                };
                if (haveDebug)
                    rows.Add(new("Added by", e.Where));
                rows.Add(new("Description", t.Description?.Trim()));
                infos.Add(new Chat.ChatTextInfo { Text = t.Id, Title = "Agent template", Rows = rows.ToArray() });
            }
            var agents = s.Agents.All.OrderBy(x => x.Created).ToList();
            p.AppendLine();
            p.Append("Open agents (").Append(agents.Count).AppendLine("):");
            foreach (var a in agents)
            {
                var o = a.Options;
                var state = a.IsRunning ? "running" : "idle";
                p.Append("- **").Append(AiTools.MdEscape(a.Id)).Append("** (").Append(AiTools.MdEscape(a.Template.Id)).Append("), ").AppendLine(state);
                infos.Add(new Chat.ChatTextInfo
                {
                    Text = a.Id,
                    Title = "Agent",
                    Rows =
                    [
                        new("Agent", a.Id),
                        new("Agent template", a.Template.Id),
                        new("Provider", o.Provider ?? a.Service.Name),
                        new("Model", o.ModelId ?? a.Session.Model),
                        new("Reasoning", o.ReasoningLevel?.ToString() ?? "default"),
                        new("State", state),
                        new("Created", null) { Time = a.Created },
                        new("Description", a.Template.Description?.Trim()),
                    ],
                });
            }
        }

        Task<Chat.ChatMessage> CmdAgents(String args, IAiChatSession cs, HttpServerRequest r)
        {
            var s = AsChat(cs);
            var p = new StringBuilder();
            var infos = new List<Chat.ChatTextInfo>();
            p.AppendLine("Agents in this session:");
            p.AppendLine();
            AppendAgents(p, infos, s, r);
            return Task.FromResult(Md(p, infos));
        }

        async Task<Chat.ChatMessage> CmdAgent(String args, IAiChatSession cs, HttpServerRequest r)
        {
            var s = AsChat(cs);
            args = args?.Trim();
            if (String.IsNullOrEmpty(args))
                throw new Exception("Expected an agent id or a template id as argument, ex: /agent painter /tools. " + KnownAgentIds(s, r.Session));
            var sp = args.IndexOfAny([' ', '\t', '\r', '\n']);
            var id = sp < 0 ? args : args.Substring(0, sp);
            var rest = sp < 0 ? "" : args.Substring(sp).Trim();
            if ((rest.Length > 0) && (rest[0] != '/'))
                throw new Exception("Expected a command that starts with / after the agent id (ex: /tools), got " + rest.ToQuoted());

            if (s.Agents.TryGet(id, out var open))
            {
                var chat = open.Session;
                if (rest.Length <= 0)
                {
                    var p = new StringBuilder();
                    var infos = new List<Chat.ChatTextInfo>();
                    AppendOpenAgentHeader(p, open);
                    await AppendTemplateDetails(p, infos, GetOpenEntry(s, open), chat, r).ConfigureAwait(false);
                    return Md(p, infos);
                }
                return await RunNested(rest, chat, open.Service, r).ConfigureAwait(false);
            }
            if (!TryGetAgentTemplate(s, r.Session, id, out var entry))
                throw new Exception("There is no agent or agent template " + id.ToQuoted() + ". " + KnownAgentIds(s, r.Session));
            return await Probe(s, entry, r, async chat =>
            {
                if (rest.Length <= 0)
                {
                    var p = new StringBuilder();
                    var infos = new List<Chat.ChatTextInfo>();
                    await AppendTemplateDetails(p, infos, entry, chat, r).ConfigureAwait(false);
                    return Md(p, infos);
                }
                return await RunNested(rest, chat, chat.OwnerService ?? this, r).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        String KnownAgentIds(AiChatSessionBase s, HttpSession user)
        {
            var agents = s.Agents.All.Select(x => x.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            var templates = GetAgentTemplates(s, user).Select(x => x.Template.Id).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            return "Open agents: " + (agents.Length <= 0 ? "none" : String.Join(", ", agents)) + ". Templates: " + (templates.Length <= 0 ? "none" : String.Join(", ", templates)) + ".";
        }

        /// <summary>
        /// The template entry of an open agent (the template the agent was made from, else a description of it)
        /// </summary>
        AiAgentTemplates.Entry GetOpenEntry(AiChatSessionBase s, AiAgentInstance open)
        {
            if (TryGetAgentTemplate(s, null, open.Template.Id, out var e))
                return e;
            return new AiAgentTemplates.Entry(open.Template, open.Agent?.GetType() ?? typeof(BaseAiAgent), null, "removed", null);
        }

        /// <summary>
        /// Run a command of the form "/name arguments" against a chat: the commands of the chat, then the ones of its AI service (never a tool)
        /// </summary>
        async Task<Chat.ChatMessage> RunNested(String text, AiChatSessionBase chat, AiServiceBase service, HttpServerRequest r)
        {
            var x = text.IndexOfAny([' ', '\t', '\r', '\n']);
            if (x < 0)
                x = text.Length;
            var name = text.Substring(1, x - 1);
            var cmdArgs = text.Substring(x).TrimStart();
            if (!chat.Commands.TryGetValue(name, out var cmd))
                if (!(service ?? this).Commands.TryGetValue(name, out cmd))
                    if (!Commands.TryGetValue(name, out cmd))
                        throw new Exception("The command " + name.ToQuoted() + " is unknown, known commands: " + String.Join(", ", chat.Commands.Keys.Concat((service ?? this).Commands.Keys).Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal)));
            if (!IsAuth(r, cmd.Auth))
                throw new Exception("You are not authorized to execute the command " + name.ToQuoted() + (cmd.Auth.Count > 0 ? ", one of these auth tokens is required: " + String.Join(", ", cmd.Auth) : ", a user must be logged in"));
            return await cmd.Fn(cmdArgs, chat, r).ConfigureAwait(false) ?? new Chat.ChatMessage { Text = "(no output)", Format = Chat.ChatMessageFormats.Text };
        }

        static void AppendOpenAgentHeader(StringBuilder p, AiAgentInstance a)
        {
            var o = a.Options;
            p.Append("## Agent ").AppendLine(AiTools.MdEscape(a.Id));
            p.Append("- Chat id: `").Append(a.ChatId).AppendLine("`");
            p.Append("- Provider: ").AppendLine(AiTools.MdEscape(o.Provider ?? a.Service.Name));
            p.Append("- Model: ").AppendLine(AiTools.MdEscape(o.ModelId ?? a.Session.Model ?? "?"));
            p.Append("- Reasoning: ").AppendLine(o.ReasoningLevel?.ToString() ?? "default");
            p.Append("- Created: ").AppendLine(a.Created.ToString("yyyy-MM-ddTHH:mm:ssZ"));
            p.Append("- State: ").AppendLine(a.IsRunning ? "running" : "idle");
            p.AppendLine();
        }

        /// <summary>
        /// The details of a template and of the agent chat made from it (its tools, agent templates and system prompt)
        /// </summary>
        async Task AppendTemplateDetails(StringBuilder p, List<Chat.ChatTextInfo> infos, AiAgentTemplates.Entry entry, AiChatSessionBase chat, HttpServerRequest r)
        {
            var t = entry.Template;
            var service = chat.OwnerService ?? this;
            var haveDebug = r.Session.IsValid(["debug"]);
            p.Append("## Template ").AppendLine(AiTools.MdEscape(t.Id));
            p.Append("- C# type: `").Append(entry.Type.FullName).AppendLine("`");
            p.Append("- Added by: ").AppendLine(AiTools.MdEscape(entry.Where));
            p.Append("- Models: ").AppendLine(service.DescribeModels(t));
            p.Append("- Minimize response: ").AppendLine(t.MinimizeResponse ? "yes" : "no");
            var subs = t.SubAgents?.Where(x => x?.Template != null).Select(x => AiTools.MdEscape(x.Template.Id)).ToList();
            p.Append("- Sub agents: ").AppendLine(subs?.Count > 0 ? String.Join(", ", subs) : "none");
            p.Append("- Description:  \n").AppendLine(MdText(t.Description));
            p.AppendLine();
            p.Append("Role:  \n").AppendLine(String.IsNullOrWhiteSpace(t.Role) ? "*(none)*" : MdText(t.Role));
            p.AppendLine();
            if (chat.Commands.TryGetValue("tools", out var tools))
            {
                var m = await tools.Fn(null, chat, r).ConfigureAwait(false);
                p.AppendLine(m?.Text ?? "");
                if (m?.TextInfos != null)
                    infos.AddRange(m.TextInfos);
            }
            p.AppendLine();
            var inner = new StringBuilder();
            service.AppendAgents(inner, infos, chat, r);
            p.AppendLine("### Agents of this agent");
            p.AppendLine(inner.ToString());
            string prompt = null;
            try
            {
                prompt = await chat.BuildSystemPrompt(r.Session).ConfigureAwait(false);
            }
            catch
            {
            }
            p.Append("System prompt: ").Append(prompt == null ? 0 : prompt.Length).AppendLine(" characters");
            if (haveDebug && (prompt != null))
                p.AppendLine(String.Join(StringTools.EscapeMD(prompt), "\n```\n", "\n```"));
        }

        /// <summary>
        /// Make a short lived chat session of an agent template (not registered, never sent a message), run something on it and dispose it
        /// </summary>
        async Task<Chat.ChatMessage> Probe(AiChatSessionBase s, AiAgentTemplates.Entry entry, HttpServerRequest r, Func<AiChatSessionBase, Task<Chat.ChatMessage>> run)
        {
            AiChatSessionBase chat = null;
            BaseAiAgent agent = null;
            try
            {
                try
                {
                    var (service, c, opts) = NewAgentChat(s, entry, new AiAgentOptions { TypeId = entry.Template.Id });
                    chat = c;
                    InitAgent(entry, "probe", service, chat, opts, a => agent = a);
                }
                catch (Exception ex)
                {
                    return new Chat.ChatMessage
                    {
                        Text = "The agent " + AiTools.MdEscape(entry.Template.Id) + " can't be created here: " + AiTools.MdEscape(ex.SafeMessage()),
                        Format = Chat.ChatMessageFormats.MarkDown,
                    };
                }
                return await run(chat).ConfigureAwait(false);
            }
            finally
            {
                if (agent is IDisposable d)
                {
                    try
                    {
                        d.Dispose();
                    }
                    catch
                    {
                    }
                }
                if (chat != null)
                {
                    try
                    {
                        chat.CloseAgents();
                        chat.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }

        #endregion//Agent commands
    }
}
