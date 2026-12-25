using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of the generic agent (<see cref="GenericAgent"/>). Every AI service registers one ("generic") unless
    /// <see cref="AiServiceParams.GenericAgent"/> is false; an app can register its own (the same id replaces it in a chat) with instructions and tools.
    /// </summary>
    public class GenericAgentTemplate : AiAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public const String DefaultId = "generic";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public const String DefaultDescription =
            "A general purpose agent with no field of its own: give it any self-contained task (a part of a larger job to run alongside other work, " +
            "writing or changing text files, a calculation, a check, a summary of files). It has the document and file tools and can create agents " +
            "of its own (other generic agents for parts of a large task). Query it with everything it needs (it can't see your conversation) and " +
            "the urls of the files to use; it answers with the result and the urls of the files it made.";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        public GenericAgentTemplate()
        {
            Id = DefaultId;
            Description = DefaultDescription;
            EditsDocuments = true;
        }

        /// <summary>
        /// Instructions of the app, appended to the agent's system prompt, may be null
        /// </summary>
        public String Instructions;

        /// <summary>
        /// Tools for the agent (the object, the method and the name the AI calls it by), may be null
        /// </summary>
        public IReadOnlyList<(Object Target, MethodInfo Method, String Name)> Tools;

        /// <summary>
        /// Called when an agent is set up, before its tools are added (the AI service, the agent's chat, the agent and the CreateAgent options):
        /// the app's own set up of the chat, may be null
        /// </summary>
        public Action<AiServiceBase, AiChatSessionBase, BaseAiAgent, AiAgentOptions> OnInit;
    }

    /// <summary>
    /// An agent without a field of its own: it does whatever self-contained task it is given with the tools its chat has (the document and file
    /// tools, the agent tools while the agent depth allows it, the template's tools), and splits a large task among generic agents of its own.
    /// Available to every chat and agent of an AI service by default (<see cref="AiServiceParams.GenericAgent"/>); a chat opts out with
    /// <c>RemoveAgentTemplate("generic")</c>, an agent with <see cref="AiAgentTemplate.RemovedAgents"/>.
    /// </summary>
    public sealed class GenericAgent : BaseAiAgent
    {
        /// <inheritdoc />
        public override bool Init(AiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, AiAgentOptions options)
        {
            var t = template as GenericAgentTemplate ?? new GenericAgentTemplate();
            t.OnInit?.Invoke(service, session, this, options);
            if (t.Tools != null)
                foreach (var (target, method, name) in t.Tools)
                    session.AddTool(target, method, name);
            var sb = new StringBuilder(BasePrompt);
            if (!String.IsNullOrWhiteSpace(t.Instructions))
                sb.Append("\n\n## The app\n\n").Append(t.Instructions.Trim());
            Prompt = AiTools.MinimizePrompt(sb.ToString());
            return true;
        }

        String Prompt;

        /// <inheritdoc />
        public override String GetSystemPrompt(HttpSession session) => Prompt;

        const String BasePrompt =
            "You are a general purpose sub agent: another AI gives you a task in each query and acts on your answer. You have no field of your " +
            "own: do the task with the tools you have.\n\n" +
            "## How to work\n\n" +
            "- The query is all you know (you don't see the conversation of the AI that queries you). Do what it asks, no more. When something is " +
            "missing and your tools can't find it, make a reasonable choice and say what you assumed; answer with a question only when the task " +
            "can't be done without the answer.\n" +
            "- Files go by url both ways: read the text files of the query with `GetDocument`; for a picture, a sound or another file use the tool that takes its url, and when you have none say that you couldn't open it (never guess what it holds); build text files as documents (`CreateDocument` once, then " +
            "small `UpdateDocument` edits, never a rewrite) and answer their urls; never put file contents, base64 or data urls in an answer.\n" +
            "- A large task with independent parts: when you have the agent tools, create agents for the parts (`ListAgentTemplates`, " +
            "`CreateAgent`: an agent made for the work when one is listed, else a \"generic\" one like you), query them at the same time (one alone: with `Wait`), give each " +
            "everything it needs, check what they answer and close them when done. Do small tasks yourself: an agent costs time and tokens.\n" +
            "- Check the result before you answer (read back what you wrote, recalculate what you computed).\n\n" +
            "## The answer\n\n" +
            "The result itself: values, findings, the url of each file you made with a line on what it is, problems that remain. No account of " +
            "your steps. Delete the drafts you don't deliver (`DeleteFiles`).\n";
    }
}
