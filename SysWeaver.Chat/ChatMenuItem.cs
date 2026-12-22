using System;
using System.Collections.Generic;
using System.Linq;
using SysWeaver.Auth;

namespace SysWeaver.Chat
{


    /// <summary>
    /// A menu item that the server (the chat provider) adds to the chat menu or to the menu of a message.
    /// A leaf item sends its Id and value to the provider (the SetValue api); items with children are sub menus.
    /// </summary>
    public class ChatMenuItem
    {
        /// <summary>
        /// The id used when setting a chat value.
        /// </summary>
        public String Id;

        /// <summary>
        /// The display name (shown in menu)
        /// </summary>
        public String Name;

        /// <summary>
        /// A title (description) shown in menu when hovering.
        /// </summary>
        public String Desc;

        /// <summary>
        /// Icon class to use
        /// </summary>
        public String Icon;
        
        /// <summary>
        /// The value to set when this is clicked (only valid if there are no children)
        /// </summary>
        public String Value;

        /// <summary>
        /// The name of a client function that runs when this is clicked (only valid if there are no children), instead of sending the value to the
        /// provider. A script of the chat (<see cref="ChatJoinResponse.Scripts"/>) registers it with <c>Sw.Chat.AddActions</c>, ex: "modelSelect".
        /// The item isn't shown when no loaded script has the function.
        /// </summary>
        public String Action;

        /// <summary>
        /// The auth required for this
        /// </summary>
        public String Auth;

        /// <summary>
        /// Null for a plain item, else a check box item (true = checked): the menu shows a check mark for the current state,
        /// ex: an option that is on (send a <see cref="Value"/> that switches it).
        /// </summary>
        public bool? Checked;

        /// <summary>
        /// With <see cref="Checked"/>: a radio item (one of a group of choices, the checked one is the current choice).
        /// </summary>
        public bool Radio;

        /// <summary>
        /// True for an item that can't be used while an AI answer is pending (a message is being sent or an answer is written): the menu shows it
        /// disabled then, with the reason. The provider must refuse the change too.
        /// </summary>
        public bool WhenIdle;

        /// <summary>
        /// Any child items
        /// </summary>
        public ChatMenuItem[] Children;

        /// <summary>
        /// Get the pre-processed tokens of <see cref="Auth"/> (parsed once per value), for <see cref="AuthExt.IsValid(Authorization, IReadOnlyList{string})"/>.
        /// </summary>
        /// <returns>The same as <see cref="Authorization.GetRequiredTokens(string)"/> of <see cref="Auth"/></returns>
        public IReadOnlyList<String> GetAuthTokens() => RequiredTokensCache.Get(ref AuthTokens, Auth);

        /// <summary>
        /// The parsed <see cref="Auth"/> (cached per reference of the requirement string, not copied by <see cref="CopyTo(ChatMenuItem)"/>)
        /// </summary>
        RequiredTokensCache AuthTokens;

        /// <summary>
        /// Copy everything but the children
        /// </summary>
        /// <param name="dest"></param>
        public void CopyTo(ChatMenuItem dest)
        {
            dest.Id = Id;
            dest.Name = Name;
            dest.Desc = Desc;
            dest.Icon = Icon;
            dest.Value = Value;
            dest.Action = Action;
            dest.Auth = Auth;
            dest.Checked = Checked;
            dest.Radio = Radio;
            dest.WhenIdle = WhenIdle;
        }

        /// <summary>
        /// Make a clone
        /// </summary>
        /// <returns></returns>
        public ChatMenuItem Clone(bool children = true)
        {
            var t = new ChatMenuItem();
            CopyTo(t);
            if (children)
                t.Children = Children?.Select(x => x.Clone())?.ToArray();
            return t;
        }

    }

}
