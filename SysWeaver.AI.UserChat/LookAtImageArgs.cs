using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// An image to look at (the tool LookAtImage of the user chats)
    /// </summary>
    public sealed class LookAtImageArgs
    {
        /// <summary>
        /// The url of the image
        /// </summary>
        public String Url;

        /// <summary>
        /// What to look for, null for a description and what looks wrong
        /// </summary>
        public String Question;
    }
}
