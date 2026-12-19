using System;
using System.Linq;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// An agent that a chat can create (with the CreateAgent tool), registered with <see cref="AiServiceBase.AddAgentTemplate{T}"/> (every chat of the
    /// service) or <see cref="IAiChatSession.AddAgentTemplate{T}"/> (one chat).
    /// Returned by the ListAgentTemplates tool, so the texts are written for the model that picks an agent.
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
        /// The models that the agent may use, the default model first.
        /// Null or empty: any model of the AI service of the chat that creates the agent (the default is the default chat model of that service).
        /// </summary>
        public AiAgentModel[] Models;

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
        /// The cost in USD of a reference request (<see cref="AiReferenceCost"/>: InputCost * 10,000 + CachedInputCost * 100,000 + OutputCost * 1,000 tokens),
        /// a single number to compare the prices of models by, null if the input or output cost is unknown.
        /// Filled from the catalog when the templates are listed (if not set).
        /// </summary>
        [TableDataReferenceCost]
        public double? ReferenceCost;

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
        /// null for the agent's default model (the first model that its template lists, or the default model of the AI service),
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
        /// What the agent is doing
        /// </summary>
        public AiAgentStates State;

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
        /// Optional files for the agent: a file with a Name only (no Mime and no Data) is a link to a file (prefer this: give the url of a file),
        /// else the file content (stored for the user, and given to the agent by url).
        /// </summary>
        public MemoryFile[] Files;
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
        /// The files that the agent attached to its response (links: the Name is the url of the file), null if none
        /// </summary>
        public MemoryFile[] Files;
    }
}
