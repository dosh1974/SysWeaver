using System;
using System.Threading.Tasks;

namespace SysWeaver.Auth
{
    /// <summary>
    /// What an authorizer knows about one of its users besides the <see cref="Authorization"/> (shown on the profile page, auth/Profile.html).
    /// Every value is optional (null: not known or not used by the authorizer).
    /// </summary>
    public sealed class UserProfileFacts
    {
        /// <summary>The phone number of the account, null for none</summary>
        public String Phone;

        /// <summary>When the account was created (UTC), null if not known</summary>
        public DateTime? Created;

        /// <summary>
        /// A short name of the kind of account, ex: "Built-in user" (a user of the server configuration) or "User account", null for none.
        /// English, translated by the page.
        /// </summary>
        public String Kind;
    }

    public abstract partial class AuthorizerBase
    {
        #region Profile

        /// <summary>
        /// The facts of a user for the profile page (phone number, when the account was created ...). The default knows nothing (null).
        /// </summary>
        /// <param name="auth">A user of this authorizer (signed in, not an API key)</param>
        /// <returns>The facts, null if the authorizer knows nothing more</returns>
        public virtual Task<UserProfileFacts> GetProfileFactsAsync(Authorization auth) => NoProfileFacts;

        /// <summary>
        /// A completed task with no profile facts
        /// </summary>
        protected static readonly Task<UserProfileFacts> NoProfileFacts = Task.FromResult<UserProfileFacts>(null);

        /// <summary>
        /// True if the user may change the nick name (<see cref="ChangeNickNameAsync"/>). The default is false.
        /// </summary>
        /// <param name="auth">A user of this authorizer</param>
        /// <returns>True if the nick name can be changed</returns>
        public virtual bool CanChangeNickName(Authorization auth) => false;

        /// <summary>
        /// Change the nick name of a user (only called when <see cref="CanChangeNickName"/> is true). The sessions of the user get the new name.
        /// </summary>
        /// <param name="auth">A user of this authorizer</param>
        /// <param name="nickName">The new nick name (trimmed, not empty)</param>
        /// <returns>The nick name the user has now (also when it already was the name)</returns>
        /// <exception cref="Exception">The name is refused (the message says why)</exception>
        public virtual Task<String> ChangeNickNameAsync(Authorization auth, String nickName)
            => throw new NotSupportedException("The nick name of this user can't be changed");

        #endregion//Profile
    }
}
