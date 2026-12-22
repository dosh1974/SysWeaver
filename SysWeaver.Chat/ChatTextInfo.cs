using System;

namespace SysWeaver.Chat
{
    /// <summary>
    /// More information about a bold text of a markdown message (ex: a name in a list): the front end makes the text a button that shows the
    /// information when it is hovered or clicked (<see cref="ChatMessage.TextInfos"/>).
    /// </summary>
    public sealed class ChatTextInfo
    {
        /// <summary>
        /// The bold text as it is shown (without markdown escapes)
        /// </summary>
        public String Text;

        /// <summary>
        /// The title of the dialog that a click opens, ex: "Tool"
        /// </summary>
        public String Title;

        /// <summary>
        /// The information
        /// </summary>
        public ChatTextInfoRow[] Rows;
    }

    /// <summary>
    /// A row of a <see cref="ChatTextInfo"/>: "Name: Value"
    /// </summary>
    public sealed class ChatTextInfoRow
    {
        /// <summary>
        /// The name of the value, ex: "Description"
        /// </summary>
        public String Name;

        /// <summary>
        /// The value as plain text (it may have line breaks)
        /// </summary>
        public String Value;

        /// <summary>
        /// A time (UTC) that is shown as the value, in the format that the user has selected. Null to show <see cref="Value"/>
        /// </summary>
        public DateTime? Time;

        /// <summary>
        /// Create an empty row
        /// </summary>
        public ChatTextInfoRow()
        {
        }

        /// <summary>
        /// Create a row
        /// </summary>
        /// <param name="name">The name of the value</param>
        /// <param name="value">The value as plain text</param>
        public ChatTextInfoRow(String name, String value)
        {
            Name = name;
            Value = value;
        }
    }
}
