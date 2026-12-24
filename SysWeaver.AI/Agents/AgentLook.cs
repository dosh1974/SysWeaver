using System;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Lets an agent look at a picture with its own model: one completion with the image, outside the agent's conversation (the image costs no
    /// tokens in later turns)
    /// </summary>
    public static class AgentLook
    {
        /// <summary>
        /// The question asked when none is given
        /// </summary>
        public const String DefaultQuestion = "Describe the picture and list what looks wrong or unpolished.";

        /// <summary>
        /// Have a model look at a picture and answer a question about it
        /// </summary>
        /// <param name="service">The AI service of the model</param>
        /// <param name="model">The model (it must take images), null for the service's default</param>
        /// <param name="image">The image data</param>
        /// <param name="mime">The mime type of the image, ex: "image/png"</param>
        /// <param name="what">What the picture is, put in the system prompt (ex: "a render of a Blender scene"), may be null</param>
        /// <param name="question">The question, null or empty for <see cref="DefaultQuestion"/></param>
        /// <param name="request">The request of the tool that looks, for who counts the tokens (<see cref="OnUsed"/>), may be null</param>
        /// <returns>The model's answer</returns>
        public static async Task<String> Ask(IAiService service, String model, Byte[] image, String mime, String what, String question, HttpServerRequest request = null)
        {
            ArgumentNullException.ThrowIfNull(service);
            ArgumentNullException.ThrowIfNull(image);
            var res = await service.Complete(new AiCompletionRequest
            {
                Model = model,
                SystemPrompt = "You review a picture" + (String.IsNullOrWhiteSpace(what) ? "" : " (" + what.Trim() + ")") +
                    ". Answer briefly and concretely: what you see, and what to fix.",
                Messages =
                [
                    new AiCompletionMessage
                    {
                        Role = AiCompletionRoles.User,
                        Text = String.IsNullOrWhiteSpace(question) ? DefaultQuestion : question.Trim(),
                        Parts = [AiContentPart.CreateImagePart(BinaryData.FromBytes(image), mime ?? "image/png", true)],
                    },
                ],
            }).ConfigureAwait(false);
            Used(request, res, false);
            return res.Text;
        }

        /// <summary>
        /// Raised after a model looked at a picture or heard a sound for a tool: a completion of its own, that the usage events of the AI service
        /// (<see cref="IAiService.OnTokenUse"/>) don't report. The arguments: the request (may be null), the tokens, true if it heard a sound.
        /// </summary>
        public static event Action<HttpServerRequest, AiTokenUse, bool> OnUsed;

        /// <summary>
        /// Report the tokens of a look or a listen (<see cref="OnUsed"/>)
        /// </summary>
        /// <param name="request">The request of the tool, may be null</param>
        /// <param name="result">The model's answer</param>
        /// <param name="heard">True if the model heard a sound, false if it looked at a picture</param>
        public static void Used(HttpServerRequest request, AiCompletionResult result, bool heard)
            => OnUsed?.Invoke(request, new AiTokenUse(result.Model, result.InputTokens, result.CachedTokens, result.OutputTokens), heard);
    }
}
