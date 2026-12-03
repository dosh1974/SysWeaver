using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using SysWeaver.Auth;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;
using SysWeaver.Net;
using SysWeaver.Security;
using SysWeaver.Data;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The data of an undo link (<see cref="DbAction.UndoEmail"/>): the account as it was before an e-mail address change
    /// </summary>
    sealed class InternalUndoEmailData
    {
        public long UserId { get; set; }
        /// <summary>The address before the change (the notice with the link was sent to it)</summary>
        public String OldEmail { get; set; }
        /// <summary>The address it was changed to</summary>
        public String NewEmail { get; set; }
        /// <summary>The user name before the change</summary>
        public String OldUserName { get; set; }
        /// <summary>The nick name before the change</summary>
        public String OldNickName { get; set; }
        /// <summary>The phone number at the time of the change, null for none</summary>
        public String OldPhone { get; set; }
        /// <summary>When the address was changed (UTC)</summary>
        public DateTime Changed { get; set; }
    }

    /// <summary>
    /// The undo links of the signed in user's e-mail address changes (<see cref="UserManagerService.GetEmailUndoState"/>)
    /// </summary>
    public sealed class EmailUndoState
    {
        /// <summary>The number of undo links that still work</summary>
        public int Live;
        /// <summary>The number of them that this session may end (<see cref="UserManagerService.KeepEmailChange"/>): its device signed in to the account long before
        /// those changes (<see cref="UserManagerParams.KeepEmailDeviceDays"/>), or it signed in with a passkey that existed before them</summary>
        public int CanEnd;
        /// <summary>When the last of them stops working (UTC), null if none works</summary>
        public DateTime? Expires;
    }

    public sealed partial class UserManagerService
    {
        #region Undo an e-mail address change

        /// <summary>
        /// How long the undo link in the changed e-mail notice works (set by the constructor from <see cref="UserManagerParams.UndoEmailHours"/>, default 72 hours)
        /// </summary>
        readonly TimeSpan UndoEmailTimeout = TimeSpan.FromHours(72);

        /// <summary>
        /// The passkeys created this long before the change (or later) are removed by an undo (the one who took the account may have
        /// added one just before changing the address)
        /// </summary>
        readonly TimeSpan UndoPassKeyWindow = TimeSpan.FromHours(24);

        /// <summary>
        /// Make the undo link for an e-mail address change (sent to the old address with the notice). Call it after the change is committed:
        /// the change revokes the e-mail links of the account.
        /// </summary>
        async Task<String> AddUndoEmail(InternalUndoEmailData data)
        {
            //  One undo link per changed address: a second change (A -> B -> C) doesn't replace the link sent to A with the one sent to B
            var tokens = await AddAction(data, DbAction.UndoEmail, UserSubject(data.UserId, UndoVariant), data.Changed + UndoEmailTimeout, replace: false).ConfigureAwait(false);
            return tokens.Item1;
        }

        /// <summary>
        /// The cause of an undo link that the owner ended (<see cref="KeepEmailChange"/>)
        /// </summary>
        public const String CauseKept = "Kept";

        /// <summary>
        /// The live undo links of a user (<see cref="DbAction.UndoEmail"/>) with their data
        /// </summary>
        async Task<List<Tuple<DbAction, InternalUndoEmailData>>> GetUndoEmails(DbSession c, long userId)
        {
            var tag = StoredTagPrefix(SubjectTokens.Tag(DbAction.UndoEmail, UserSubject(userId, UndoVariant)));
            //  MIGRATION: the old SQL was UPPER(Token) LIKE UPPER(tag)% (case insensitive), reproduced with Sql.Upper
            var rows = await c.SelectAsync<DbAction>(x => x.Type == DbAction.UndoEmail && Sql.Upper(x.Token).StartsWith(tag.ToUpper())).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            var res = new List<Tuple<DbAction, InternalUndoEmailData>>();
            foreach (var row in rows)
            {
                if (row.Expiration < now)
                    continue;
                InternalUndoEmailData d;
                try
                {
                    d = Data.FromData<InternalUndoEmailData>(ActionData(row));
                }
                catch
                {
                    continue;
                }
                //  The tag is a (keyed) hash: check the owner from the data
                if ((d == null) || (d.UserId != userId))
                    continue;
                res.Add(Tuple.Create(row, d));
            }
            return res;
        }

        /// <summary>
        /// True if the passkey existed before an e-mail address change: an undo of that change keeps it (see <see cref="UndoPassKeyWindow"/>),
        /// so the one who changed the address can't have added it.
        /// </summary>
        bool PassKeyPredates(DbAuthPassKey key, InternalUndoEmailData change)
            => key.Created < (change.Changed - UndoPassKeyWindow);

        /// <summary>
        /// A device must have signed in to the account this long before an e-mail address change to end its undo link without a passkey
        /// (set by the constructor from <see cref="UserManagerParams.KeepEmailDeviceDays"/>, default 14 days, zero = off)
        /// </summary>
        readonly TimeSpan KeepEmailDeviceAge = TimeSpan.FromDays(14);

        /// <summary>
        /// What proves to <see cref="KeepEmailChange"/> that the session belongs to the owner and not to whoever changed the address (who knows the password):
        /// a sign in with a passkey that existed before the change (<see cref="PassKeyPredates"/>), or this device (the device cookie, remembered by the auth
        /// manager's recent devices) signed in to the account at least <see cref="KeepEmailDeviceAge"/> before the change. Passkeys are optional: the device
        /// works without them.
        /// </summary>
        /// <param name="c">The connection</param>
        /// <param name="session">The session</param>
        /// <param name="userId">The signed in user</param>
        /// <returns>A test per change: true if the session may end its undo link</returns>
        async Task<Func<InternalUndoEmailData, bool>> KeepEmailProof(DbSession c, HttpSession session, long userId)
        {
            var passKey = session.SignInPassKey;
            var key = passKey == null ? null : await c.FirstOrDefaultAsync<DbAuthPassKey>(x => x.UserId == userId && x.CredentialId == passKey).ConfigureAwait(false);
            var age = KeepEmailDeviceAge;
            var device = age > TimeSpan.Zero ? AuthMan?.DeviceFirstSignIn(session) : null;
            return change => ((key != null) && PassKeyPredates(key, change)) || ((device != null) && (device.Value < (change.Changed - age)));
        }

        /// <summary>
        /// The undo links of the signed in user's e-mail address changes that are still live, and how many of them the session may end (<see cref="KeepEmailChange"/>).
        /// </summary>
        /// <param name="context">Context, handled internally</param>
        /// <returns>The state, null when no user manager user is signed in</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<EmailUndoState> GetEmailUndoState(HttpServerRequest context)
        {
            var user = context.Session.Auth?.AuthContext as DbUser;
            if (user == null)
                return null;
            var userId = user.Id;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            var undos = await GetUndoEmails(c, userId).ConfigureAwait(false);
            var may = await KeepEmailProof(c, context.Session, userId).ConfigureAwait(false);
            return new EmailUndoState
            {
                Live = undos.Count,
                CanEnd = undos.Count(x => may(x.Item2)),
                Expires = undos.Count == 0 ? null : undos.Max(x => x.Item1.Expiration),
            };
        }

        /// <summary>
        /// "It was me": end the undo links of the signed in user's e-mail address changes, so whoever controls an old address (ex: a recycled mailbox, a former employer)
        /// can't take the account back with them.
        /// <para>The one who took an account knows its password, so a password (or a code sent to the new address) proves nothing here. The session must be on a device
        /// that signed in to the account at least <see cref="UserManagerParams.KeepEmailDeviceDays"/> before the change (whoever changed the address with a stolen
        /// password signs in from a new device), or have signed in with a passkey that existed before the change (one that an undo of the change keeps, see
        /// <see cref="UndoPassKeyWindow"/>); passkeys are optional, the device is enough (see <see cref="KeepEmailProof"/>).
        /// The undo links of changes that are newer than the device's first sign in (or the passkey) keep working.</para>
        /// </summary>
        /// <param name="context">Context, handled internally</param>
        /// <returns>The number of undo links that stopped working</returns>
        /// <exception cref="HttpResponseException">403 the session is neither on a device known long before the changes nor signed in with a passkey that existed before them, 404 no live undo link</exception>
        /// <exception cref="NoUserLoggedInException">No user manager user is signed in</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        [WebApiServiceRateLimit(100, 1, 200, 5)]
        [WebApiIpRateLimit(10, 60, 5, 5)]
        public async Task<int> KeepEmailChange(HttpServerRequest context)
        {
            var user = context.Session.Auth?.AuthContext as DbUser ?? throw new NoUserLoggedInException();
            var userId = user.Id;
            int ended = 0;
            int live;
            await using (var c = await DbGetAsync().ConfigureAwait(false))
            {
                //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
                await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
                var undos = await GetUndoEmails(c, userId).ConfigureAwait(false);
                live = undos.Count;
                if (live == 0)
                    throw HttpResponseException.Gone("There is no change of the e-mail address that can still be undone", 404);
                var may = await KeepEmailProof(c, context.Session, userId).ConfigureAwait(false);
                var keep = undos.Where(x => may(x.Item2)).ToList();
                if (keep.Count == 0)
                    throw HttpResponseException.Refused("Use a device that you signed in with well before the e-mail address was changed (or sign in with a passkey that you had before the change): a password alone doesn't prove that you made the change. Otherwise the undo link stops working by itself", 403);
                foreach (var x in keep)
                {
                    var t = x.Item1.Token;
                    //  Deleted rows (long, was int): at most 1 (by key), counted and returned as before
                    ended += (int)await c.DeleteAsync<DbAction>(r => r.Token == t).ConfigureAwait(false);
                }
                await tr.CommitAsync().ConfigureAwait(false);
                foreach (var x in keep)
                    MarkDeadKey(x.Item1.Token, CauseKept);
            }
            Manager.AddMessage(MessageLevels.Info, $"User #{userId}: {ended} of {live} e-mail change undo link(s) ended by the owner (a device known long before the change, or a passkey older than it)");
            return ended;
        }

        /// <summary>
        /// The link of the notice to the old e-mail address after a change ("This wasn't me"): give the account back to the owner of that address.
        /// <list type="bullet">
        /// <item>The old e-mail address is the account's address again (and the user name / nick name, if they were the address).</item>
        /// <item>The phone number is the one at the time of the change again.</item>
        /// <item>The passkeys created after (or shortly before) the change are removed.</item>
        /// <item>The password stops working: a reset link and code are sent to the old address.</item>
        /// <item>Every other link of the account stops working, and every session of the account is signed out.</item>
        /// </list>
        /// Anyone with the link can use it (no sign in: the account may be taken), once. Only the deletion of the account revokes it.
        /// </summary>
        /// <param name="token">The token of the link</param>
        /// <param name="context">Context, handled internally</param>
        /// <returns>The address the reset instructions were sent to (the old address)</returns>
        /// <exception cref="HttpResponseException">409: the old address now belongs to another account</exception>
        [WebApi]
        [WebApiAudit(AuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_Token))]
        public async Task<String> UndoEmailChange(String token, HttpServerRequest context)
        {
            if (String.IsNullOrEmpty(token) || (token.Length <= 32))
                throw Refused(token);
            var dataD = await GetAction<InternalUndoEmailData>(token, DbAction.UndoEmail, null).ConfigureAwait(false);
            if (dataD == null)
                throw Refused(token);
            token = dataD.Item1;
            var data = dataD.Item2;
            var userId = data.UserId;
            var oldEmail = data.OldEmail;
            String currentEmail = null;
            String currentPhone = null;
            bool phoneRestored = false;
            int passKeys = 0;
            await using (var c = await DbGetAsync().ConfigureAwait(false))
            {
                //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
                await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
                var user = await GetDbUser(c, userId).ConfigureAwait(false);
                if (user == null)
                    throw new UserNoLongerExistException(userId);
                await ThrowIfDisabled(c, userId).ConfigureAwait(false);
                var other = await FindDbEmail(c, oldEmail).ConfigureAwait(false);
                if ((other != null) && (other.UserId != userId))
                    throw HttpResponseException.Refused(String.Concat("The address ", oldEmail.ToQuoted(), " now belongs to another account: contact the support of this site to get your account back"));
                //  The address
                var current = await GetDbEmail(c, userId).ConfigureAwait(false);
                currentEmail = current?.Email;
                if (!oldEmail.FastEquals(currentEmail))
                {
                    if (current != null)
                        await c.DeleteAsync(current).ConfigureAwait(false);
                    await InsertEmail(c, new DbEmailAddress
                    {
                        Email = oldEmail,
                        UserId = userId,
                    }).ConfigureAwait(false);
                }
                //  The user name and nick name, when the change made them the new address (no other account may use the old name)
                bool nameChanged = false;
                if ((currentEmail != null) && user.UserName.FastEquals(currentEmail) && !user.UserName.FastEquals(data.OldUserName)
                    && !String.IsNullOrEmpty(data.OldUserName)
                    && (((await FindDbUserByName(c, data.OldUserName).ConfigureAwait(false))?.Id ?? userId) == userId))
                {
                    user.UserName = data.OldUserName;
                    nameChanged = true;
                }
                if ((currentEmail != null) && user.NickName.FastEquals(currentEmail) && !String.IsNullOrEmpty(data.OldNickName))
                {
                    user.NickName = data.OldNickName;
                    nameChanged = true;
                }
                if (nameChanged)
                    await UpdateUserNames(c, user).ConfigureAwait(false);
                //  The phone number at the time of the change
                var phone = await GetDbPhone(c, userId).ConfigureAwait(false);
                currentPhone = phone?.Phone;
                if (!String.Equals(currentPhone, data.OldPhone, StringComparison.Ordinal))
                {
                    if (phone != null)
                        await c.DeleteAsync(phone).ConfigureAwait(false);
                    var oldPhone = data.OldPhone;
                    if ((oldPhone != null) && (await FindDbPhone(c, oldPhone).ConfigureAwait(false) == null))
                    {
                        await InsertPhone(c, new DbPhoneNumber
                        {
                            Phone = oldPhone,
                            UserId = userId,
                        }).ConfigureAwait(false);
                    }
                    phoneRestored = true;
                }
                //  The passkeys made after (or shortly before) the change
                var since = data.Changed - UndoPassKeyWindow;
                //  Deleted rows (long, was int): only logged
                passKeys = (int)await c.DeleteAsync<DbAuthPassKey>(x => x.UserId == userId && x.Created >= since).ConfigureAwait(false);
                //  The password stops working (the one who changed the address knows it): no hash, a new one must be chosen
                var pwd = await c.FirstOrDefaultAsync<DbAuthPassword>(x => x.UserId == userId).ConfigureAwait(false);
                if (pwd != null)
                {
                    SetPasswordHash(pwd, null);
                    pwd.MustResetPassword = true;
                    await c.UpdateAsync(pwd, x => new { x.ScramSalt, x.ScramIterations, x.StoredKey, x.MustResetPassword }).ConfigureAwait(false);
                }
                //  This link is used, the other undo links and every other link of the account stop working
                await DeleteAction(c, token, DbAction.UndoEmail, null).ConfigureAwait(false);
                await RevokeActions(c, UserSubject(userId, UndoVariant), CauseUsed, null, DbAction.UndoEmail).ConfigureAwait(false);
                await RevokeOnEvent(c, userId, AccountEvents.PasswordForcedReset).ConfigureAwait(false);
                await RevokeOnEvent(c, userId, AccountEvents.EmailChanged).ConfigureAwait(false);
                await tr.CommitAsync().ConfigureAwait(false);
            }
            var signedOut = SignOutUser(context, userId, "The account was given back to the owner of its old e-mail address: sign in again");
            Manager.AddMessage(MessageLevels.Warning, $"User #{userId}: the e-mail address change was undone from the link sent to the old address, {passKeys} passkey(s) removed, {signedOut} session(s) signed out, the password must be chosen again");
            //  Done: the events and the reset message can't undo it
            try
            {
                if (!oldEmail.FastEquals(currentEmail))
                    await RaiseOnEmailChanged(userId, oldEmail, currentEmail).ConfigureAwait(false);
                if (phoneRestored)
                {
                    if (currentPhone != null)
                        await RaiseOnPhoneRemoved(userId, currentPhone).ConfigureAwait(false);
                    if (data.OldPhone != null)
                        await RaiseOnPhoneAdded(userId, data.OldPhone).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Manager.AddMessage(MessageLevels.Warning, $"User #{userId}: an event handler failed after the e-mail address change was undone", ex);
            }
            try
            {
                //  This browser gets the code too (the owner opened the link here)
                await SendResetPassword(oldEmail, false, false, context?.Session, LinkRoot(context), GetMessageParams(context), context?.Session?.Language).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Manager.AddMessage(MessageLevels.Warning, $"User #{userId}: failed to send the password reset after the e-mail address change was undone (the forgot password page sends a new one)", ex);
            }
            return oldEmail;
        }

        #endregion//Undo an e-mail address change
    }
}
