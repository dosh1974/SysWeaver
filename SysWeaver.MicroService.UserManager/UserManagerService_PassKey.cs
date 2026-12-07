using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;

namespace SysWeaver.MicroService
{


    /// <summary>
    /// Passkey storage (the <see cref="AuthorizerBase"/> passkey methods), the passkeys are stored in the database (<see cref="DbAuthPassKey"/>).
    /// </summary>
    public sealed partial class UserManagerService
    {
        #region Passkey


        /// <summary>
        /// The action type of tokens that allow adding a passkey to a user (see <see cref="GetPassKeyShareToken(Authorization)"/>)
        /// </summary>
        public const String ActionTokenGetResetChallenge = "AddKey";

        /// <summary>
        /// The action types of tokens that can be used to add a passkey to an existing user (and sign in)
        /// </summary>
        static readonly String[] PassKeyTokenTypes = [ActionTokenGetResetChallenge, DbAction.ResetPassword, DbAction.AddPassword];

        /// <summary>
        /// The maximum length of a credential id (standard base64 of the raw id, max 1023 bytes)
        /// </summary>
        public const int MaxPassKeyCredentialIdLength = 1368;

        /// <inheritdoc/>
        public override bool SupportPasskeys => true;

        /// <inheritdoc/>
        public override bool SupportPasskeyTokens => true;

        /// <summary>
        /// Get the internal user id of a user
        /// </summary>
        /// <param name="auth">The user</param>
        /// <returns>The user id or 0 if it isn't a user of this user manager</returns>
        public long GetUid(Authorization auth)
            => (auth?.AuthContext as DbUser)?.Id ?? 0;

        /// <summary>
        /// Get the internal user id of a user of this instance
        /// </summary>
        /// <param name="auth">The user</param>
        /// <returns>The user id or 0 if it isn't a user of this user manager instance</returns>
        long GetOwnUid(Authorization auth)
            => (auth?.Auth == this) ? GetUid(auth) : 0;

        /// <inheritdoc/>
        public override async Task<String> GetPassKeyShareToken(Authorization user)
        {
            var id = GetOwnUid(user);
            if (id == 0)
                return null;
            return (await AddAction(new InternalNewPasswordData
            {
                UserId = id,
            }, ActionTokenGetResetChallenge, UserSubject(id), DateTime.UtcNow + SharePasswordTimeout).ConfigureAwait(false)).Item1;
        }

        /// <inheritdoc/>
        public override TimeSpan PassKeyShareTokenLifeTime => SharePasswordTimeout;

        /// <summary>
        /// How long a passkey proof (<see cref="GetPassKeyProof"/>) can be used
        /// </summary>
        static readonly TimeSpan PassKeyProofLifeTime = TimeSpan.FromMinutes(2);

        sealed class PassKeyProofEntry
        {
            public long UserId;
            /// <summary>The sign in (session authorization) that verified the passkey: the proof works in that session only</summary>
            public Authorization Auth;
            public DateTime Expires;
        }

        /// <summary>
        /// The passkey proofs, keyed by the SHA256 of the proof, kept in memory only
        /// </summary>
        readonly FastMemCache<String, PassKeyProofEntry> PassKeyProofs = new FastMemCache<String, PassKeyProofEntry>(x => x.Expires, StringComparer.Ordinal);

        static String PassKeyProofKey(String proof)
            => Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(proof)));

        /// <inheritdoc/>
        /// <remarks><see cref="SetPassword"/> and <see cref="RemovePassword"/> accept the proof (<see cref="AutheticatedRequest.PassKeyProof"/>) in place of the
        /// current password, once, within 2 minutes (PassKey/Verify checked that the passkey belongs to the signed in user).</remarks>
        public override Task<String> GetPassKeyProof(Authorization user, String credentialId)
        {
            var id = GetOwnUid(user);
            if (id == 0)
                return TaskExt.NullStringTask;
            for (; ; )
            {
                var proof = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                if (PassKeyProofs.TryAdd(PassKeyProofKey(proof), new PassKeyProofEntry { UserId = id, Auth = user, Expires = DateTime.UtcNow + PassKeyProofLifeTime }))
                    return Task.FromResult(proof);
            }
        }

        /// <summary>
        /// Check a passkey proof of a user, and use it up when asked to. A request first checks the proof (consume false), then makes every
        /// check that can refuse it, and uses the proof up (consume true) only right before the change: a refused request leaves the proof usable.
        /// </summary>
        /// <param name="proof">The proof (<see cref="GetPassKeyProof"/>)</param>
        /// <param name="userId">The user that must own it</param>
        /// <param name="auth">The authorization of the calling session (the proof is bound to the sign in that verified the passkey)</param>
        /// <param name="consume">True to use the proof up (only one caller can: the removal is atomic)</param>
        /// <returns>True if the proof is valid (and, with consume, was used up by this call), false if it is unknown, expired, of another user or of another session</returns>
        bool CheckPassKeyProof(String proof, long userId, Authorization auth, bool consume)
        {
            if (String.IsNullOrEmpty(proof) || (proof.Length > 64) || (userId == 0))
                return false;
            var key = PassKeyProofKey(proof);
            if (!(PassKeyProofs.TryGet(key, out var p) && (p != null) && (p.Expires > DateTime.UtcNow) && (p.UserId == userId) && ReferenceEquals(p.Auth, auth)))
                return false;
            return (!consume) || PassKeyProofs.Remove(key);
        }

        PassKeyData ToData(DbAuthPassKey p)
            => p == null ? null : new PassKeyData
            {
                CredentialId = p.CredentialId,
                PublicKey = p.PublicKey,
                UserHandle = p.UserHandle,
                UserGuid = MakeGuid(p.UserId),
                RpId = p.RpId,
                SignCount = p.SignCount,
                Transports = p.Transports,
                BackupEligible = p.BackupEligible,
                BackedUp = p.BackedUp,
                AaGuid = p.AaGuid,
                DeviceId = p.DeviceId,
                DeviceName = p.DeviceName,
                Created = p.Created,
                LastUsed = p.LastUsed,
            };

        static DbAuthPassKey ToDb(PassKeyData p, long userId, DateTime now)
        {
            var credentialId = p.CredentialId;
            if (!credentialId.IsAsciiOnly())
                throw new ArgumentException("Credential id may only contain ascii chars!", nameof(p));
            if (credentialId.Length > MaxPassKeyCredentialIdLength)
                throw new ArgumentException("Credential id may not be longer than " + MaxPassKeyCredentialIdLength + " chars!", nameof(p));
            var deviceId = p.DeviceId;
            if (!deviceId.IsAsciiOnly())
                deviceId = null;
            var rpId = p.RpId;
            if (!rpId.IsAsciiOnly())
                rpId = null;
            var transports = p.Transports;
            if (!transports.IsAsciiOnly())
                transports = null;
            return new DbAuthPassKey
            {
                CredentialId = credentialId,
                PublicKey = p.PublicKey,
                UserHandle = p.UserHandle,
                RpId = rpId.LimitLength(253, ""),
                SignCount = p.SignCount,
                Transports = transports.LimitLength(128, ""),
                BackupEligible = p.BackupEligible,
                BackedUp = p.BackedUp,
                AaGuid = p.AaGuid.LimitLength(36, ""),
                DeviceName = p.DeviceName.LimitLength(64, ""),
                DeviceId = deviceId.LimitLength(64, ""),
                UserId = userId,
                Created = now,
                LastUsed = now,
            };
        }

        /// <inheritdoc/>
        public override async Task<PassKeyData> GetPassKey(String credentialId)
        {
            if (credentialId == null)
                return null;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            return ToData(await c.FirstOrDefaultAsync<DbAuthPassKey>(x => x.CredentialId == credentialId).ConfigureAwait(false));
        }

        async Task<IReadOnlyList<PassKeyData>> GetPassKeys(long userId)
        {
            await using var c = await DbGetAsync().ConfigureAwait(false);
            return (await c.SelectAsync<DbAuthPassKey>(x => x.UserId == userId).ConfigureAwait(false)).Select(ToData).ToList();
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<PassKeyData>> GetPassKeys(Authorization user)
        {
            var uid = GetOwnUid(user);
            if (uid == 0)
                return Task.FromResult<IReadOnlyList<PassKeyData>>(null);
            return GetPassKeys(uid);
        }

        /// <inheritdoc/>
        public override async Task<bool> HaveAnyPassKeys(Authorization user)
        {
            var userId = GetOwnUid(user);
            if (userId == 0)
                return false;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            return (await c.FirstOrDefaultAsync<DbAuthPassKey>(x => x.UserId == userId).ConfigureAwait(false)) != null;
        }

        /// <summary>
        /// Get all passkeys of a user
        /// </summary>
        /// <param name="identifier">User name, email or phone number</param>
        /// <returns>The passkeys of the user, null if the user wasn't found</returns>
        public override async Task<IReadOnlyList<PassKeyData>> FindPassKeys(String identifier)
        {
            if (LoginUnavailable)
                return null;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            var uid = await FindUser(c, identifier).ConfigureAwait(false);
            if (uid == 0)
                return null;
            return (await c.SelectAsync<DbAuthPassKey>(x => x.UserId == uid).ConfigureAwait(false)).Select(ToData).ToList();
        }

        /// <inheritdoc/>
        public override async Task<bool> HaveAssignedPassKey(Authorization user, String deviceId)
        {
            var uid = GetOwnUid(user);
            if (uid == 0)
                return false;
            deviceId = deviceId.LimitLength(64, "");
            await using var c = await DbGetAsync().ConfigureAwait(false);
            return (await c.FirstOrDefaultAsync<DbAuthPassKey>(x => (x.DeviceId == deviceId) && (x.UserId == uid)).ConfigureAwait(false)) != null;
        }

        /// <inheritdoc/>
        public override async Task<Authorization> UsePassKey(String credentialId, long signCount, bool backedUp)
        {
            if (LoginUnavailable)
                return null;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
            await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
            var p = await c.FirstOrDefaultAsync<DbAuthPassKey>(x => x.CredentialId == credentialId).ConfigureAwait(false);
            if (p == null)
                return null;
            var a = await InternalAuthUser(c, p.UserId).ConfigureAwait(false);
            if (a == null)
                return null;
            p.LastUsed = DateTime.UtcNow;
            p.SignCount = signCount;
            p.BackedUp = backedUp;
            await c.UpdateAsync(p, x => new { x.LastUsed, x.SignCount, x.BackedUp }).ConfigureAwait(false);
            await tr.CommitAsync().ConfigureAwait(false);
            return a;
        }

        /// <inheritdoc/>
        public override async Task<bool> AddPassKey(Authorization user, PassKeyData credential)
        {
            var uid = GetOwnUid(user);
            if (uid == 0)
                throw new NoUserLoggedInException();
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
            await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
            await c.InsertAsync(ToDb(credential, uid, DateTime.UtcNow)).ConfigureAwait(false);
            //  A credential was added: the links whose meaning depends on the old state stop working (see ActionTokenGroups)
            await RevokeOnEvent(c, uid, AccountEvents.PassKeyAdded).ConfigureAwait(false);
            await tr.CommitAsync().ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Map the exceptions of the token methods to a result
        /// </summary>
        static async Task<PassKeyTokenResult> TokenResult(Func<Task<Authorization>> f)
        {
            try
            {
                return PassKeyTokenResult.Ok(await f().ConfigureAwait(false));
            }
            catch (TokenExpiredException)
            {
                return PassKeyTokenResult.Expired;
            }
            catch (UserNoLongerExistException)
            {
                return PassKeyTokenResult.Fail(PassKeyTokenErrors.UserNoLongerExist);
            }
            catch (UserDisabledException)
            {
                return PassKeyTokenResult.Fail(PassKeyTokenErrors.UserNoLongerExist);
            }
            catch (UserAlreadyExistException)
            {
                return PassKeyTokenResult.Fail(PassKeyTokenErrors.UserAlreadyExist);
            }
        }

        /// <inheritdoc/>
        public override Task<PassKeyTokenResult> GetPassKeyTokenUser(String token, IAuthorizedRequest context)
            => TokenResult(async () =>
            {
                var id = (await GetPassKeyTokenAction(token, (HttpServerRequest)context).ConfigureAwait(false)).Item2.UserId;
                await using var c = await DbGetAsync().ConfigureAwait(false);
                return (await InternalAuthUser(c, id).ConfigureAwait(false)) ?? throw await NoAuthException(c, id).ConfigureAwait(false);
            });

        /// <inheritdoc/>
        public override Task<PassKeyTokenResult> AddPassKeyUsingToken(String token, PassKeyData credential, IAuthorizedRequest context)
            => TokenResult(async () =>
            {
                var hc = (HttpServerRequest)context;
                var action = await GetPassKeyTokenAction(token, hc).ConfigureAwait(false);
                var id = action.Item2.UserId;
                await using var c = await DbGetAsync().ConfigureAwait(false);
                //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
                await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
                var auth = (await InternalAuthUser(c, id).ConfigureAwait(false)) ?? throw await NoAuthException(c, id).ConfigureAwait(false);
                await c.InsertAsync(ToDb(credential, id, DateTime.UtcNow)).ConfigureAwait(false);
                await DeleteAction(c, action.Item1, action.Item3, hc).ConfigureAwait(false);
                //  A credential was added with a link: the other links of the user stop working (see ActionTokenGroups)
                await RevokeOnEvent(c, id, AccountEvents.PassKeyAdded).ConfigureAwait(false);
                await tr.CommitAsync().ConfigureAwait(false);
                return auth;
            });

        async Task<Tuple<String, InternalNewPasswordData, String>> GetPassKeyTokenAction(String token, HttpServerRequest context)
        {
            foreach (var type in PassKeyTokenTypes)
            {
                var d = await GetAction<InternalNewPasswordData>(token, type, context).ConfigureAwait(false);
                if ((d != null) && ((d.Item2?.UserId ?? 0) != 0))
                    return Tuple.Create(d.Item1, d.Item2, type);
            }
            throw Refused(token);
        }

        /// <inheritdoc/>
        public override async Task<PassKeyNewUserInfo> GetPassKeyNewUserInfo(String token, IAuthorizedRequest context)
        {
            var data = await GetNewUserData(token, (HttpServerRequest)context).ConfigureAwait(false);
            if (data == null)
                return null;
            return new PassKeyNewUserInfo
            {
                UserName = data.UserName,
                Email = data.Email,
                Phone = data.Phone,
                NickName = data.NickName,
            };
        }

        /// <inheritdoc/>
        public override Task<PassKeyTokenResult> CreateUserWithPassKey(String token, PassKeyData credential, IAuthorizedRequest context)
            => TokenResult(() => CreateUser(new AddUserRequest
            {
                Token = token,
            }, (HttpServerRequest)context, false, async (c, id) => await c.InsertAsync(ToDb(credential, id, DateTime.UtcNow)).ConfigureAwait(false)));

        /// <inheritdoc/>
        public override async Task<bool> RenamePassKey(Authorization user, String credentialId, String name)
        {
            var uid = GetOwnUid(user);
            if (uid == 0)
                throw new NoUserLoggedInException();
            await using var c = await DbGetAsync().ConfigureAwait(false);
            var p = await c.FirstOrDefaultAsync<DbAuthPassKey>(x => (x.CredentialId == credentialId) && (x.UserId == uid)).ConfigureAwait(false);
            if (p == null)
                return false;
            p.DeviceName = name?.Trim().LimitLength(64, "");
            await c.UpdateAsync(p, x => new { x.DeviceName }).ConfigureAwait(false);
            return true;
        }

        /// <inheritdoc/>
        public override async Task<PassKeyDeleteResults> DeletePassKey(Authorization user, String credentialId)
        {
            var uid = GetOwnUid(user);
            if (uid == 0)
                throw new NoUserLoggedInException();
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  MIGRATION: isolation (old BeginTransactionAsync ran at REPEATABLE READ, DbTxMode.Snapshot keeps REPEATABLE READ): this transaction reads, then writes based on what it read
            await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
            var p = await c.FirstOrDefaultAsync<DbAuthPassKey>(x => (x.CredentialId == credentialId) && (x.UserId == uid)).ConfigureAwait(false);
            if (p == null)
                return PassKeyDeleteResults.NotFound;
            var keyCount = await c.CountAsync<DbAuthPassKey>(x => x.UserId == uid).ConfigureAwait(false);
            if (keyCount <= 1)
            {
                //  The placeholder row of GetSaltAsync (no hash) is no password
                var hasPwd = IsUsablePassword(await c.FirstOrDefaultAsync<DbAuthPassword>(x => x.UserId == uid).ConfigureAwait(false));
                if (!hasPwd)
                    return PassKeyDeleteResults.LastSignInMethod;
            }
            await c.DeleteAsync<DbAuthPassKey>(x => (x.CredentialId == credentialId) && (x.UserId == uid)).ConfigureAwait(false);
            //  A credential was removed: the links whose meaning depends on the old state stop working (see ActionTokenGroups)
            await RevokeOnEvent(c, uid, AccountEvents.PassKeyRemoved).ConfigureAwait(false);
            await tr.CommitAsync().ConfigureAwait(false);
            return PassKeyDeleteResults.Deleted;
        }


        #endregion//Passkey


    }
}
