using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// A large language model (chat / text generation) of one of the registered AI services (<see cref="IAiService"/>)
    /// </summary>
    public sealed class ChatMcpLlmModel : AiLlmModel
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(Provider, " [", Instance, "] ", base.ToString());

        /// <summary>
        /// The type name of the AI service that provides the model (the class name, ex: "OpenAiService")
        /// </summary>
        public String Provider;

        /// <summary>
        /// The instance name of the AI service in the service manager, null if the instance has no name
        /// </summary>
        public String Instance;

        /// <summary>
        /// Create a model description from a model of an AI service
        /// </summary>
        /// <param name="m">The model as returned by the AI service</param>
        /// <param name="provider">The type name of the AI service</param>
        /// <param name="instance">The instance name of the AI service (can be null)</param>
        /// <returns>A new model description</returns>
        public static ChatMcpLlmModel From(AiLlmModel m, String provider, String instance)
            => new ChatMcpLlmModel
            {
                Id = m.Id,
                Name = m.Name,
                Description = m.Description,
                Owner = m.Owner,
                Created = m.Created,
                Released = m.Released,
                InputTokenLimit = m.InputTokenLimit,
                OutputTokenLimit = m.OutputTokenLimit,
                CanReason = m.CanReason,
                Features = m.Features,
                ReasoningEfforts = m.ReasoningEfforts,
                InputCost = m.InputCost,
                OutputCost = m.OutputCost,
                CachedInputCost = m.CachedInputCost,
                ReferenceCost = m.ReferenceCost,
                Provider = provider,
                Instance = instance,
            };
    }
}
