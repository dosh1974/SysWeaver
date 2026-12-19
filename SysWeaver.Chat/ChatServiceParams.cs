using System;

namespace SysWeaver.Chat
{
    /// <summary>
    /// Parameters of the ChatService.
    /// </summary>
    public sealed class ChatServiceParams
    {
        /// <summary>
        /// If true, the user can store files in chat in a way that anyone can look at them
        /// </summary>
        public bool AllowPublicStore = true;

        /// <summary>
        /// If true, AI chats get the tool DeleteStoredFilesAndLinks (<see cref="ChatStorageDeleteTool"/>), that deletes stored files and links of the user (wild cards).
        /// If false, no AI sees the tool (the users can still delete their own files on the user storage pages).
        /// </summary>
        public bool AiCanDeleteStored = true;

        /// <summary>
        /// Array of input languages that are allowed (can be selected).
        /// If null, the setup in the http server is used.
        /// </summary>
        public String[] InputLanguages;
    }

}
