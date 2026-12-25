using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// Parameters for <see cref="UserAiChatService"/>.
    /// </summary>
    public sealed class UserAiChatParams
    {
        /// <summary>
        /// The instance name of the AI service (<see cref="IAiService"/>) to use, null or empty for the first one.
        /// </summary>
        public String AiInstance;

        /// <summary>
        /// The name of the chat (in the http session of the user), the chat page is "chat/Chat.html?id=[AI service chat name].[ChatName]".
        /// The menu item of the service links to "Ai.AiChat", the default chat name of the AI service and this.
        /// </summary>
        public String ChatName = "AiChat";

        /// <summary>
        /// The model to use, null or empty for the default model of the AI service.
        /// </summary>
        public String Model;

        /// <summary>
        /// The reasoning effort, null for the default of the AI service.
        /// </summary>
        public AiReasoning? Reasoning;

        /// <summary>
        /// If true, "Model" is in the chat menu: the user can select another model, of those that the AI services allow and
        /// <see cref="MaxUserReferenceCost"/> permits (models of another provider only while the chat has no conversation).
        /// </summary>
        public bool ModelMenu = true;

        /// <summary>
        /// If true, "Reasoning level" is in the chat menu: the user can select the reasoning effort of the model.
        /// </summary>
        public bool ReasoningMenu = true;

        /// <summary>
        /// If true, the text box of the chat shows the model, the reasoning effort and the estimated cost of the conversation (small and dimmed, in the
        /// lower right corner).
        /// </summary>
        public bool StatusLine = true;

        /// <summary>
        /// The highest reference cost (USD, see <see cref="AiReferenceCost"/>) of a model that users without an admin role (Admin or Debug) can select,
        /// in addition to the limits of the AI services, 0 or less for no limit. The model that new chats use (<see cref="Model"/>) isn't limited by it.
        /// </summary>
        public double MaxUserReferenceCost = 3;

        /// <summary>
        /// The temperature (0 to 2), negative for the default of the AI service.
        /// </summary>
        public float Temperature = -1;

        /// <summary>
        /// The name of the AI agent, as shown in the chat.
        /// </summary>
        public String AgentName = "AI";

        /// <summary>
        /// The image (url) of the AI agent, as shown in the chat, null for the default.
        /// </summary>
        public String AgentImageUrl;

        /// <summary>
        /// The system prompt (instructions for the AI).
        /// </summary>
        public String SystemPrompt = "You are a helpful assistant. Use markdown in your answers. Show images using markdown image syntax (![description](url)) and give the user links to created files.";

        /// <summary>
        /// The welcome message (markdown) posted in a new chat, "${User}" is replaced with the name of the user. Null or empty for none.
        /// </summary>
        public String Welcome = "Hi ${User}, this is your **private** chat with the AI.";

        /// <summary>
        /// If true, the default tools of the AI service (tables, charts, maps, QR codes, storing files etc) are added to the chat.
        /// </summary>
        public bool DefaultTools = true;

        /// <summary>
        /// If true, the chat has a tool that looks at an image by its url (<c>LookAtImage</c>, with the chat's own model): a render or a generated
        /// image of another tool, so the AI can check what it made.
        /// </summary>
        public bool LookTool = true;

        /// <summary>
        /// The services whose tools (methods marked with [AiTool] or [AiUse]) are added to the chat, by type name (ex: "BlenderService") or full type name.
        /// Null to add the tools of all services that implements <see cref="IHaveAiTools"/>, empty for none.
        /// </summary>
        public String[] ToolServices;
    }
}
