using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of a json agent (<see cref="JsonAgent"/>): the JSON schema of its documents (optional) and what the app adds to the agent.
    /// Register it with <c>AddAgentTemplate&lt;JsonAgent&gt;(new JsonAgentTemplate { ... })</c> on an AI service or a chat.
    /// </summary>
    public class JsonAgentTemplate : TextAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public new const String DefaultId = "json";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public new const String DefaultDescription = "Writes and changes json documents (data, settings, lists, translations, levels), checked as json and against their JSON schema when there is one. Query it with what to write, the file names and the urls of documents to change; it answers with the document urls.";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        public JsonAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
        }

        /// <summary>
        /// The JSON schema of the documents (comments and trailing commas are allowed), null for any json. Every change of a document whose name
        /// matches <see cref="Pattern"/> is checked against it, and the agent is told the schema.
        /// </summary>
        public String Schema;

        /// <summary>
        /// The type whose JSON schema the documents follow (used when <see cref="Schema"/> is null), null for any json
        /// </summary>
        public Type SchemaType;

        /// <summary>
        /// The file names that the schema checks, ex: "*.level.json"
        /// </summary>
        public String Pattern = "*.json";

        /// <summary>
        /// The JSON schema as text, null if there is none
        /// </summary>
        internal String SchemaText => Schema ?? (SchemaType == null ? null : JsonSchema.GetString(SchemaType, false));
    }

    /// <summary>
    /// An agent that writes json documents (a <see cref="TextAgent"/>): each change is checked as json (the json validator of the service manager)
    /// and against the JSON schema of the template when it has one.
    /// </summary>
    public sealed class JsonAgent : TextAgent
    {
        /// <summary>
        /// The template of the agent
        /// </summary>
        public JsonAgentTemplate JsonTemplate => (JsonAgentTemplate)TextTemplate;

        String Schema;

        /// <inheritdoc />
        protected override TextAgentTemplate DefaultTemplate() => new JsonAgentTemplate();

        /// <inheritdoc />
        protected override bool InitAgent(TextAgentTemplate template, AiAgentOptions options)
        {
            var t = JsonTemplate;
            Schema = t.SchemaText;
            if (Schema != null)
                Session.AddDocumentType(String.IsNullOrWhiteSpace(t.Pattern) ? "*.json" : t.Pattern.Trim(), new AiDocumentType
                {
                    Validator = new JsonSchemaValidator(Schema, "Json schema", "json"),
                });
            return true;
        }

        /// <inheritdoc />
        protected override String BuildPrompt(TextAgentTemplate template)
            => String.Concat(
                "You write and change json documents.\n\n",
                "## How to write them\n\n",
                "- Plain json: double quoted names and strings, no comments, no trailing commas, no NaN or Infinity.\n",
                "- Only the values that are needed: leave out what is the default or empty, unless asked to write it.\n",
                Schema == null ? "" : String.Concat("- The documents (", JsonTemplate.Pattern, ") follow this JSON schema, every change is checked against it:\n\n```json\n", Schema.Trim(), "\n```\n"),
                "\n## Tools\n\n",
                DocumentToolsPrompt,
                "- Change a value with a small edit of its line(s), add an item next to its siblings: never write the document again.\n",
                ConversionsPrompt(),
                "\n",
                AnswerPrompt);
    }
}
