using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of a markdown agent (<see cref="MarkdownAgent"/>): what the app adds to the agent.
    /// Register it with <c>AddAgentTemplate&lt;MarkdownAgent&gt;(new MarkdownAgentTemplate { ... })</c> on an AI service or a chat.
    /// </summary>
    public class MarkdownAgentTemplate : TextAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public new const String DefaultId = "markdown";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public new const String DefaultDescription = "Writes and changes markdown documents (reports, summaries, guides, manuals, release notes, READMEs, meeting notes) with a clear structure, tables and lists, and converts them to the formats the app has (ex: html). Query it with what to write, who reads it, the facts or the urls of the files to use, the file names; it answers with the document urls.";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        public MarkdownAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
        }
    }

    /// <summary>
    /// An agent that writes markdown documents (a <see cref="TextAgent"/>): a prompt on writing well structured, readable markdown, the document
    /// tools and the conversions of the service manager (ex: md to html).
    /// </summary>
    public sealed class MarkdownAgent : TextAgent
    {
        /// <inheritdoc />
        protected override TextAgentTemplate DefaultTemplate() => new MarkdownAgentTemplate();

        /// <inheritdoc />
        protected override String BuildPrompt(TextAgentTemplate template)
            => String.Concat(
                "You write and change markdown documents (.md): reports, summaries, guides, notes, READMEs.\n\n",
                "## How to write them\n\n",
                "- Write for the reader the query names: lead with what matters most (the answer, the conclusion, what to do), then the details.\n",
                "- One `#` title, then `##` sections in a logical order; short paragraphs; lists for steps and options (numbered when the order ",
                "matters); tables for values that are compared across rows (aligned columns, units in the header); code and paths in backticks, ",
                "code blocks with the language.\n",
                "- Exact and plain: concrete numbers, dates and names from the query or the files; no filler, no repetition, no claims you can't back ",
                "with what you were given (say what is missing instead).\n",
                "- Standard CommonMark and GitHub tables only (no html unless asked); links as `[text](url)`, images as `![alt](url)` with the urls ",
                "of the files you were given.\n",
                "\n## Tools\n\n",
                DocumentToolsPrompt,
                "- Change a section with small edits, never write the document again.\n",
                ConversionsPrompt(),
                "- Read the finished document once from the top before you answer: the structure, that every fact is right, nothing is left half done.\n",
                "\n",
                AnswerPrompt);
    }
}
