using System;
using System.Linq;
using SysWeaver.Data;

namespace SysWeaver.AI
{
    /// <summary>
    /// An agent template that has been registered in this process, a row of the "AI agent templates" table (<see cref="AiModelsService.GetAgentTemplateTable"/>)
    /// </summary>
    [TableDataPrimaryKey(nameof(Id), nameof(AgentType), nameof(Where))]
    [TableDataDefaultOrder(nameof(Id), nameof(Where))]
    public sealed class AiAgentTemplateEntry
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Where, ": ", Id);

        /// <summary>
        /// The template id, used to create an agent (<see cref="AiAgentOptions.TypeId"/>)
        /// </summary>
        public String Id;

        /// <summary>
        /// The full name of the C# type of the agent (a <see cref="BaseAiAgent"/>)
        /// </summary>
        public String AgentType;

        /// <summary>
        /// Where the template was added: the name of the AI service for the templates of a service, "chat" for the templates of a single chat
        /// </summary>
        public String Where;

        /// <summary>
        /// The first line of the description of the agent
        /// </summary>
        public String Description;

        /// <summary>
        /// Comma separated models that the agent can use (the default model first), empty if it uses the default model of the service
        /// </summary>
        public String Models;

        /// <summary>
        /// True if the response of the agent is minimized before it is returned to the creating AI
        /// </summary>
        public bool MinimizeResponse;

        /// <summary>
        /// The length of the role text that the agent's system prompt starts with
        /// </summary>
        [TableDataNumber]
        public int RoleLength;

        /// <summary>
        /// How many times the template was registered (a chat template is registered for each chat that adds it)
        /// </summary>
        [TableDataNumber]
        public int Registrations;

        /// <summary>
        /// When the template was first registered (UTC)
        /// </summary>
        public DateTime FirstRegistered;

        /// <summary>
        /// When the template was last registered (UTC)
        /// </summary>
        public DateTime LastRegistered;

        /// <summary>
        /// How many agents have been created from the template since the process started
        /// </summary>
        [TableDataNumber]
        public int Created;

        /// <summary>
        /// How many agents created from the template are open now
        /// </summary>
        [TableDataNumber]
        public int OpenNow;

        internal static AiAgentTemplateEntry From(AiAgentTemplateRegistry.Stats s)
        {
            var t = s.Template;
            var first = t.Description?.Trim();
            if (!String.IsNullOrEmpty(first))
            {
                var nl = first.IndexOfAny(['\r', '\n']);
                if (nl >= 0)
                    first = first.Substring(0, nl).TrimEnd();
            }
            return new AiAgentTemplateEntry
            {
                Id = t.Id,
                AgentType = s.Type.FullName,
                Where = s.Where,
                Description = first,
                Models = t.Models == null ? "" : String.Join(", ", t.Models.Where(x => x != null).Select(x => x.ToString())),
                MinimizeResponse = t.MinimizeResponse,
                RoleLength = t.Role?.Length ?? 0,
                Registrations = s.Registrations,
                FirstRegistered = s.FirstRegistered,
                LastRegistered = s.LastRegistered,
                Created = s.Created,
                OpenNow = s.Open,
            };
        }
    }
}
