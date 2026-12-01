using System;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.MicroService.Db;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    public sealed partial class UserManagerService
    {
        #region Profile

        /// <summary>
        /// The facts of a user manager account for the profile page: the phone number and when the account was created ("User account")
        /// </summary>
        /// <param name="auth">A user of this authorizer</param>
        /// <returns>The facts, null if the user isn't a user of this user manager</returns>
        public override async Task<UserProfileFacts> GetProfileFactsAsync(Authorization auth)
        {
            var uid = GetOwnUid(auth);
            if (uid == 0)
                return null;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            var user = await GetDbUser(c, uid).ConfigureAwait(false);
            if (user == null)
                return null;
            var phone = await GetDbPhone(c, uid).ConfigureAwait(false);
            return new UserProfileFacts
            {
                Kind = "User account",
                Phone = phone?.Phone,
                Created = user.Created,
            };
        }

        /// <summary>
        /// True for a user of this user manager when nick names may be changed (<see cref="UserManagerParams.CanSetNickName"/>)
        /// </summary>
        /// <param name="auth">The user</param>
        /// <returns>True if the nick name can be changed</returns>
        public override bool CanChangeNickName(Authorization auth) => CanSetNickName && (GetOwnUid(auth) != 0);

        /// <summary>
        /// Change the nick name of a user of this user manager (see <see cref="SetNickName(long, string)"/>)
        /// </summary>
        /// <param name="auth">The user</param>
        /// <param name="nickName">The new nick name</param>
        /// <returns>The nick name the user has now</returns>
        /// <exception cref="HttpResponseException">410: the account no longer exists</exception>
        public override async Task<String> ChangeNickNameAsync(Authorization auth, String nickName)
        {
            var uid = GetOwnUid(auth);
            if ((uid == 0) || !CanSetNickName)
                throw new NotSupportedException("The nick name of this user can't be changed");
            var t = await SetNickName(uid, nickName).ConfigureAwait(false);
            if (t.Item3 == null)
                throw HttpResponseException.Gone("Your user account no longer exists", 410);
            return t.Item3;
        }

        #endregion//Profile
    }
}
