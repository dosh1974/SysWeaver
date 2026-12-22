using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The description of a public field or property in the JSON schema generated for an AI tool, in place of its XML documentation (and of its type's).
    /// The schema of every tool is sent with every request of a chat: use it where the documentation is long (ex: examples for programmers).
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class AiDescriptionAttribute : Attribute
    {
        /// <summary>
        /// Set the description of a member in an AI tool schema.
        /// </summary>
        /// <param name="description">The description, as short as it can be.</param>
        public AiDescriptionAttribute(String description)
        {
            Description = description;
        }

        /// <summary>
        /// The description of the member.
        /// </summary>
        public readonly String Description;
    }
}
