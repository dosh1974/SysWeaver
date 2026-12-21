using System;
using System.Collections.Generic;

namespace SysWeaver.Chat
{

    /// <summary>
    /// A service that serves content of chats that lives only as long as the chat (ex: the files an AI makes).
    /// Storing a link to such content (<see cref="ChatService.StoreLink"/>) copies the files into the user storage (also the ones an html page uses),
    /// and the chat shows such pages with the html viewer and a source view.
    /// </summary>
    public interface IChatContentStore
    {
        /// <summary>
        /// The site root relative url prefixes of the content (ex: "aifiles/"), lower case, ending with a "/"
        /// </summary>
        IReadOnlyList<String> ChatContentPrefixes { get; }
    }

}
