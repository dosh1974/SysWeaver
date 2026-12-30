using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// How a user can be contacted, see <see cref="UserManagerService.GetContacts"/>
    /// </summary>
    public sealed class UserContact
    {
        /// <summary>
        /// The user id
        /// </summary>
        public long Id;

        /// <summary>
        /// The language of the user, may be null
        /// </summary>
        public String Language;

        /// <summary>
        /// True if the user has an email address
        /// </summary>
        public bool HasEmail;

        /// <summary>
        /// True if the user has a phone number
        /// </summary>
        public bool HasPhone;

        /// <summary>
        /// The email address, only when the values are requested
        /// </summary>
        public String Email;

        /// <summary>
        /// The phone number, only when the values are requested
        /// </summary>
        public String Phone;
    }

    public sealed partial class UserManagerService
    {
        /// <summary>
        /// How many users can be contacted, in a few reads (no user names or tokens). For messages to many users.
        /// </summary>
        /// <param name="userIds">The user ids</param>
        /// <param name="values">True to get the addresses and numbers, false to only get if there are any (nothing is decrypted)</param>
        /// <returns>The contacts per user id, users that don't exist are missing</returns>
        public async Task<IReadOnlyDictionary<long, UserContact>> GetContacts(IEnumerable<long> userIds, bool values)
        {
            ArgumentNullException.ThrowIfNull(userIds);
            var ids = userIds.Distinct().ToList();
            var res = new Dictionary<long, UserContact>(ids.Count);
            if (ids.Count == 0)
                return res;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  In chunks: keeps the IN list (parameters) of one statement bounded
            const int chunk = 1000;
            for (int i = 0; i < ids.Count; i += chunk)
            {
                var part = ids.GetRange(i, Math.Min(chunk, ids.Count - i));
                foreach (var u in await c.SelectAsync<DbUser>(x => part.Contains(x.Id)).ConfigureAwait(false))
                    res[u.Id] = new UserContact { Id = u.Id, Language = u.Language };
                foreach (var e in await c.SelectAsync<DbEmailAddress>(x => part.Contains(x.UserId)).ConfigureAwait(false))
                    if (res.TryGetValue(e.UserId, out var u) && !u.HasEmail)
                    {
                        u.HasEmail = true;
                        if (values)
                            u.Email = Unprotect(e).Email;
                    }
                foreach (var p in await c.SelectAsync<DbPhoneNumber>(x => part.Contains(x.UserId)).ConfigureAwait(false))
                    if (res.TryGetValue(p.UserId, out var u) && !u.HasPhone)
                    {
                        u.HasPhone = true;
                        if (values)
                            u.Phone = Unprotect(p).Phone;
                    }
            }
            return res;
        }
    }
}
