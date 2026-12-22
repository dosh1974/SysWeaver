using System;

namespace SysWeaver.Chat
{
    /// <summary>
    /// The icon of some running tools in the text of a message that is still being produced: the front end shows the calls when the icon is
    /// hovered or clicked.
    /// </summary>
    public sealed class ChatToolIcon
    {
        /// <summary>
        /// Where the icon starts in the text of the message (in chars)
        /// </summary>
        public int Pos;

        /// <summary>
        /// The length of the icon in the text of the message (in chars), including the number of calls
        /// </summary>
        public int Length;

        /// <summary>
        /// The calls that the icon stands for
        /// </summary>
        public ChatToolInfo[] Calls;
    }

    /// <summary>
    /// A tool call, see <see cref="ChatToolIcon"/>
    /// </summary>
    public sealed class ChatToolInfo
    {
        /// <summary>
        /// The <see cref="Duration"/> of a call that hasn't ended
        /// </summary>
        public const double InProgress = -1;

        /// <summary>
        /// The name of the tool
        /// </summary>
        public String Name;

        /// <summary>
        /// What the tool does
        /// </summary>
        public String Description;

        /// <summary>
        /// When the call started (UTC), null if it waits for another call
        /// </summary>
        public DateTime? Start;

        /// <summary>
        /// How long the call took in milliseconds, <see cref="InProgress"/> until it ends
        /// </summary>
        public double Duration = InProgress;
    }
}
