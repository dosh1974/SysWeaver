using System;
using System.Collections.Generic;
using System.Linq;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// An agent that a chat can create (with the CreateAgent tool), registered with <see cref="AiServiceBase.AddAgentTemplate{T}"/> (every chat of the
    /// service) or <see cref="IAiChatSession.AddAgentTemplate{T}"/> (one chat).
    /// The ListAgentTemplates tool returns its id, description and models (<see cref="AiAgentTemplateInfo"/>), so those texts are written for the model that picks an agent.
    /// </summary>
    public class AiAgentTemplate
    {
        /// <inheritdoc />
        public override string ToString() => Id;

        /// <summary>
        /// The id of the agent template, unique among the templates of a chat, ex: "researcher".
        /// The value to use as the TypeId when creating an agent.
        /// </summary>
        public String Id;

        /// <summary>
        /// What the agent does, what to ask it and what it answers, as markdown.
        /// Also describes the agent specific options (AgentOptions when creating an agent), if the agent has any.
        /// </summary>
        public String Description;

        /// <summary>
        /// One line on what the agent does (ex: "Expert at creating html pages"), listed in the system prompt of the chats that can create it, so their
        /// model knows the agent without listing the templates first. Null: the first sentence of the <see cref="Description"/>.
        /// </summary>
        public String Summary;

        /// <summary>
        /// The <see cref="Summary"/>, or the first sentence of the <see cref="Description"/> (one line, at most <see cref="MaxSummaryLength"/> characters)
        /// </summary>
        /// <returns>The summary, empty if the template has no description</returns>
        public String GetSummary()
        {
            var text = String.IsNullOrWhiteSpace(Summary) ? Description : Summary;
            if (String.IsNullOrWhiteSpace(text))
                return "";
            text = text.Trim();
            var nl = text.IndexOfAny(['\r', '\n']);
            if (nl >= 0)
                text = text.Substring(0, nl).TrimEnd();
            if (String.IsNullOrWhiteSpace(Summary))
            {
                var dot = text.IndexOf(". ", StringComparison.Ordinal);
                if (dot > 0)
                    text = text.Substring(0, dot + 1);
            }
            return text.Length <= MaxSummaryLength ? text : String.Concat(text.AsSpan(0, MaxSummaryLength - 3).TrimEnd(), "...");
        }

        /// <summary>
        /// The longest text that <see cref="GetSummary"/> returns
        /// </summary>
        public const int MaxSummaryLength = 240;

        /// <summary>
        /// The models that the agent may use, the default model first.
        /// Null or empty: any model of the AI service of the chat that creates the agent (the default is the default chat model of that service).
        /// </summary>
        public AiAgentModel[] Models;

        /// <summary>
        /// The answers of the agent are minimized (<see cref="AiTools.MinimizePrompt(string)"/>: code, json, urls and identifiers are kept as they are)
        /// before the chat that queried it gets them: they are input tokens of that chat for the rest of its conversation
        /// </summary>
        public bool MinimizeResponse = true;

        /// <summary>
        /// The text put before the agent's system prompt (<see cref="BaseAiAgent.GetSystemPrompt"/>): that it is an agent whose answers are read by
        /// another AI, so it answers with what is useful to act on only. Null or empty for none
        /// </summary>
        public String Role = DefaultRole;

        /// <summary>
        /// True if the agent builds or changes text documents (svg, json, scripts ...): its chat gets the document tools
        /// (<see cref="AiServiceBase.AddTool_AddDocumentEditing"/>: CreateDocument, UpdateDocument, GetDocument, OpenDocument, CopyDocument, RevertDocument,
        /// ValidateDocument, BeautifyDocument, ConvertDocument). Every agent gets ListFiles and DeleteFiles.
        /// </summary>
        public bool EditsDocuments;

        /// <summary>
        /// The agents that this agent can create besides the AI service's templates (its sub agents, ex: an image generating agent that hands the
        /// clean up to an image editing agent), as templates of its chat. While the agent depth allows it (<see cref="AiServiceBase.MaxAgentDepth"/>)
        /// an agent's chat gets the agent tools (<see cref="AiServiceBase.AddTool_AddAgentSupport"/>) with these templates and the templates of the
        /// AI service (<see cref="AiServiceBase.AddAgentTemplate{T}"/>: at least the generic agent), less <see cref="RemovedAgents"/>. Null or empty
        /// for none. The app binds agents together: a generic agent library doesn't reference another one, the app gives one's template to the other.
        /// </summary>
        public IReadOnlyList<AiSubAgent> SubAgents;

        /// <summary>
        /// The ids of the AI service's agent templates that this agent can't create (<see cref="IAiChatSession.RemoveAgentTemplate(String)"/> on
        /// its chat), ex: <c>["generic"]</c> to opt out of the generic agent. Null or empty for none.
        /// </summary>
        public IReadOnlyList<String> RemovedAgents;

        /// <summary>
        /// The name of the memory that the agents of this template build up over all their tasks (<see cref="AiAgentMemory"/>: general knowledge, shared by all users; letters, digits, '.', '-' and
        /// '_'). Agents of the same type can have memories of their own under different names, ex: generic agents with different instructions ("Critic.Legal", "Critic.Player").
        /// The agent gets the tools AgentAddMemory, AgentSetMemory, AgentGetMemory and AgentRemoveMemory, and the list of the entries in its system prompt. Null: no memory
        /// </summary>
        public String AgentMemoryName;

        /// <summary>
        /// The prompt enhancers that the chat creating the agent can choose from (<see cref="AiAgentOptions.Enhancer"/>): each steers the agent to one
        /// kind of result. Null or empty for none.
        /// </summary>
        public IReadOnlyList<AiPromptEnhancer> Enhancers;

        /// <summary>
        /// The default <see cref="Role"/>
        /// </summary>
        public const String DefaultRole =
            "You are an agent: your answers are read by another AI, not by a person. Answer with only what it needs to act on: results, values, " +
            "file urls, problems that remain. No explanations, preamble, restating the task, summary of the steps you took, pleasantries or offers of more help.\n\n";

        /// <summary>
        /// The roles that may create the agent (comma separated, any of them, see <see cref="Roles"/>): it isn't listed for other users.
        /// Null for everyone, empty for any logged in user.
        /// </summary>
        public String Auth;

        /// <summary>
        /// True if the agent can be created now: a template that isn't available isn't listed (ex: what the agent needs isn't there)
        /// </summary>
        /// <param name="service">The AI service of the chat that would create it</param>
        /// <returns>True by default</returns>
        public virtual bool IsAvailable(AiServiceBase service) => true;

        /// <summary>
        /// A copy of the template (the models are copied too)
        /// </summary>
        /// <returns>A new instance</returns>
        public AiAgentTemplate Clone()
        {
            var c = (AiAgentTemplate)MemberwiseClone();
            c.Models = Models?.Where(x => x != null).Select(x => x.Clone()).ToArray();
            return c;
        }

        /// <summary>
        /// The template with an agent memory: a copy when the name is another one
        /// </summary>
        /// <param name="agentMemoryName">The name, null to keep the template's</param>
        internal AiAgentTemplate WithMemory(String agentMemoryName)
        {
            if (AiAgentMemory.CheckName(agentMemoryName) is not { } name || name == AgentMemoryName)
                return this;
            var c = Clone();
            c.AgentMemoryName = name;
            return c;
        }
    }

    /// <summary>
    /// An agent that another agent can create (<see cref="AiAgentTemplate.SubAgents"/>): its template and agent type
    /// </summary>
    public sealed class AiSubAgent
    {
        /// <inheritdoc />
        public override string ToString() => Template?.Id;

        /// <summary>
        /// The template of the sub agent
        /// </summary>
        public readonly AiAgentTemplate Template;

        /// <summary>
        /// The agent type, created for each agent
        /// </summary>
        public readonly Type AgentType;

        /// <summary>
        /// Creates an agent of <see cref="AgentType"/>
        /// </summary>
        internal readonly Func<BaseAiAgent> Create;

        AiSubAgent(AiAgentTemplate template, Type agentType, Func<BaseAiAgent> create)
        {
            Template = template;
            AgentType = agentType;
            Create = create;
        }

        /// <summary>
        /// A sub agent of an agent type
        /// </summary>
        /// <typeparam name="T">The agent type</typeparam>
        /// <param name="template">The template</param>
        /// <param name="agentMemoryName">The name of the memory that the agents of this template build up over their tasks (<see cref="AiAgentTemplate.AgentMemoryName"/>), null for the one of the
        /// template</param>
        /// <returns>The sub agent, null if the template is null (an agent that isn't available, ex: no ComfyUI)</returns>
        public static AiSubAgent Of<T>(AiAgentTemplate template, String agentMemoryName = null) where T : BaseAiAgent, new()
            => template == null ? null : new AiSubAgent(template.WithMemory(agentMemoryName), typeof(T), () => new T());

        /// <summary>
        /// The same sub agent with another template (ex: a copy with other models)
        /// </summary>
        /// <param name="template">The template</param>
        /// <returns>A new instance</returns>
        public AiSubAgent With(AiAgentTemplate template)
            => new AiSubAgent(template, AgentType, Create);
    }

    /// <summary>
    /// An agent template as the ListAgentTemplates tool returns it (<see cref="AiAgentTemplate"/>: what the model that picks an agent needs, not how the
    /// agent is run)
    /// </summary>
    public class AiAgentTemplateInfo
    {
        /// <inheritdoc />
        public override string ToString() => Id;

        /// <summary>
        /// The id of the agent template, unique among the templates of a chat, ex: "researcher".
        /// The value to use as the TypeId when creating an agent.
        /// </summary>
        public String Id;

        /// <summary>
        /// One line on what the agent does
        /// </summary>
        public String Summary;

        /// <summary>
        /// What the agent does, what to ask it and what it answers, as markdown.
        /// Also describes the agent specific options (AgentOptions when creating an agent), if the agent has any.
        /// </summary>
        public String Description;

        /// <summary>
        /// The models that the agent may use, the default model first; null or empty: any model of the AI service of the chat
        /// </summary>
        public AiAgentModel[] Models;

        /// <summary>
        /// The prompt enhancers of the agent, null if it has none. Each makes it a specialist of one kind of result (its length, size, mood, limits):
        /// use the id as the Enhancer when creating an agent whose task is of that kind.
        /// </summary>
        public AiPromptEnhancerInfo[] Enhancers;
    }

    /// <summary>
    /// A model that an agent may use (<see cref="AiAgentTemplate.Models"/>)
    /// </summary>
    public class AiAgentModel
    {
        /// <inheritdoc />
        public override string ToString() => String.IsNullOrEmpty(Provider) ? Id : String.Concat(Provider, '/', Id);

        /// <summary>
        /// The AI service that runs the model: the name of an AI service (<see cref="AiServiceParams.ChatName"/>) or a catalog provider
        /// (<see cref="AiModelProviders"/>: "openai", "anthropic", "google"), null for the AI service of the chat that creates the agent.
        /// </summary>
        public String Provider;

        /// <summary>
        /// The model id, this is the value to use as the ModelId when creating an agent, ex: "gpt-4.1"
        /// </summary>
        public String Id;

        /// <summary>
        /// When the model was created (if available)
        /// </summary>
        public DateTime? Created;

        /// <summary>
        /// True if the model supports thinking (reasoning), null if unknown.
        /// Filled from the <see cref="AiModelCatalog"/> when the templates are listed (if not set).
        /// </summary>
        public bool? CanReason;

        /// <summary>
        /// Comma separated feature tags from the <see cref="AiModelCatalog"/> (see <see cref="AiModelFeatures"/>), ex: "text,image,pdf,reasoning,tools", null if unknown.
        /// Filled from the catalog when the templates are listed (if not set).
        /// </summary>
        [TableDataTags]
        public String Features;

        /// <summary>
        /// Comma separated reasoning efforts that the model accepts (from the <see cref="AiModelCatalog"/>), ex: "low,medium,high", null if unknown or none.
        /// Filled from the catalog when the templates are listed (if not set).
        /// </summary>
        [TableDataTags]
        public String ReasoningEfforts;

        /// <summary>
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>: InputCost * 1,000,000 + CachedInputCost * 10,000,000 + OutputCost * 100,000 tokens),
        /// a single number to compare the prices of models by, null if the input or output cost is unknown.
        /// Filled from the catalog when the templates are listed (if not set).
        /// </summary>
        [TableDataReferenceCost]
        public double? ReferenceCost;

        /// <summary>
        /// The reasoning effort an agent on this model always uses (the host's choice, ex: the user's setting for agents), null to use the one
        /// the creating chat asks for
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// A copy of the model
        /// </summary>
        /// <returns>A new instance</returns>
        public AiAgentModel Clone() => (AiAgentModel)MemberwiseClone();
    }

    /// <summary>
    /// The agent to create (the input of the CreateAgent tool)
    /// </summary>
    public class AiAgentOptions
    {
        /// <inheritdoc />
        public override string ToString() => ModelId == null ? TypeId : String.Concat(TypeId, " (", ModelId.Length <= 0 ? "same model" : ModelId, ')');

        /// <summary>
        /// The id of the agent template to create an agent from (as listed by the ListAgentTemplates tool)
        /// </summary>
        public String TypeId;

        /// <summary>
        /// Optional name of the AI provider of the model, for a model that more than one provider serves (see the models listed by ListAgentTemplates).
        /// Null to use any provider that serves the model.
        /// </summary>
        public String Provider;

        /// <summary>
        /// The model of the agent:
        /// null for the agent's default model (the first model that its template lists, else the model of the agent that creates it, or the default model of the AI service when a chat of a user does),
        /// "" (empty) for the same model and reasoning effort as the chat that creates the agent (if the agent can't use that model, its default model is used),
        /// else the id of a model (one of the template's models, if it lists any).
        /// </summary>
        public String ModelId;

        /// <summary>
        /// Optional reasoning effort, null for the default (of the model's AI service, or of the creating chat when ModelId is "")
        /// </summary>
        public AiReasoning? ReasoningLevel;

        /// <summary>
        /// Optional agent specific options, what goes here is described by the template (its description), null for none
        /// </summary>
        public String AgentOptions;

        /// <summary>
        /// Optional id of a prompt enhancer of the template (its Enhancers): the agent then makes only that kind of result, by its rules, and the queries say
        /// what is special about each one. Several small results of different kinds: their ids with commas between, for one agent that makes all of them. Null for none. It can't be changed.
        /// </summary>
        [AiOptional]
        public String Enhancer;

        /// <summary>
        /// Make a copy
        /// </summary>
        /// <returns>The copy</returns>
        public AiAgentOptions Clone() => (AiAgentOptions)MemberwiseClone();
    }

    /// <summary>
    /// The state of an agent
    /// </summary>
    public enum AiAgentStates
    {
        /// <summary>
        /// Waiting for a query (QueryAgent)
        /// </summary>
        Idle,
        /// <summary>
        /// Working on a query
        /// </summary>
        Working,
        /// <summary>
        /// The response to the last query is ready (GetAgentResponse)
        /// </summary>
        ResponseReady,
        /// <summary>
        /// The agent is closed
        /// </summary>
        Closed,
    }

    /// <summary>
    /// What an agent is and what it has used (the output of the GetAgentInfo tool)
    /// </summary>
    public class AiAgentInfo
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(AgentId, " (", Model, "): ", State);

        /// <summary>
        /// The id of the agent
        /// </summary>
        public String AgentId;

        /// <summary>
        /// The id of the agent's template
        /// </summary>
        public String TypeId;

        /// <summary>
        /// The AI service that runs the agent's model
        /// </summary>
        public String Provider;

        /// <summary>
        /// The id of the agent's model
        /// </summary>
        public String Model;

        /// <summary>
        /// The reasoning effort, null for the default of the model's AI service
        /// </summary>
        public AiReasoning? ReasoningLevel;

        /// <summary>
        /// The agent specific options that it was created with
        /// </summary>
        public String AgentOptions;

        /// <summary>
        /// The id of the prompt enhancer that it was created with, null if none
        /// </summary>
        public String Enhancer;

        /// <summary>
        /// What the agent is doing
        /// </summary>
        public AiAgentStates State;

        /// <summary>
        /// The tool that runs now and for how long (in the agent or in one of its agents), null if none. A tool that runs long isn't stuck: it may wait for its turn
        /// </summary>
        public String Doing;

        /// <summary>
        /// When the agent was created (UTC)
        /// </summary>
        public DateTime Created;

        /// <summary>
        /// The number of queries that the agent was given
        /// </summary>
        public int Queries;

        /// <summary>
        /// The number of input tokens that the agent's model has used (including the cached ones)
        /// </summary>
        public long InputTokens;

        /// <summary>
        /// The part of the input tokens that were read from the model's cache
        /// </summary>
        public long CachedInputTokens;

        /// <summary>
        /// The number of output tokens that the agent's model has made
        /// </summary>
        public long OutputTokens;

        /// <summary>
        /// The estimated cost in USD of the tokens above (from the model catalog), null if the model's costs aren't known.
        /// The agents that this agent created aren't included.
        /// </summary>
        public double? Cost;

        /// <summary>
        /// The ids of the open agents that this agent created, null if none
        /// </summary>
        public String[] Agents;
    }

    /// <summary>
    /// A query to an agent (the input of the QueryAgent tool)
    /// </summary>
    public class AiAgentQuery
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(AgentId, ": ", Query);

        /// <summary>
        /// The id of the agent, as returned by the CreateAgent tool
        /// </summary>
        public String AgentId;

        /// <summary>
        /// The query, as markdown.
        /// The agent only knows what it is told: give it everything it needs (it doesn't see this conversation).
        /// </summary>
        public String Query;

        /// <summary>
        /// Optional urls of files for the agent (the agent gets them as urls, a tool of the agent reads or looks at them).
        /// </summary>
        [AiOptional]
        public String[] Files;

        /// <summary>
        /// Seconds to wait for the response (at most 300): it is then the answer of this call. 0 to only start the query (to query other agents, or work on, meanwhile).
        /// </summary>
        [AiOptional]
        public int Wait;
    }

    /// <summary>
    /// Which agents to get a response from (the input of the GetAgentResponse tool)
    /// </summary>
    public class AiAgentGetResponse
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat("Wait ", Wait, "s for ", AgentIds == null ? "any agent" : String.Join(", ", AgentIds));

        /// <summary>
        /// The longest time in seconds to wait for a response (at most 300), zero or less to return at once
        /// </summary>
        public int Wait;

        /// <summary>
        /// The ids of the agents to get a response from (as returned by the CreateAgent tool), null or empty for all agents of the chat.
        /// One response is returned: the first agent that has one.
        /// </summary>
        public String[] AgentIds;
    }

    /// <summary>
    /// The response of an agent to a query (the output of the GetAgentResponse tool)
    /// </summary>
    public class AiAgentResponse
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(AgentId ?? "Error", ": ", Response);

        /// <summary>
        /// The id of the agent that the response is from, null if there is no response (an error: the reason is in the response, ex: a time out)
        /// </summary>
        public String AgentId;

        /// <summary>
        /// The response of the agent as markdown (or the reason why there is no response)
        /// </summary>
        public String Response;

        /// <summary>
        /// The urls of the files that the agent attached to its response, null if none
        /// </summary>
        public String[] Files;
    }
}
