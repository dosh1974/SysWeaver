using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;

namespace SysWeaver.Auth
{

    /// <summary>
    /// Stored users without a password (they sign in with passkeys), the passkey tokens (a new user from an invitation, a passkey added on another
    /// device from a QR code) and the password of the signed in stored user (add, change, remove: auth/MyPassword.html).
    /// </summary>
    public sealed partial class SimpleAuthorizer
    {
        #region No password

        ScramVerifier InternalNoPasswordVerifier;

        /// <summary>
        /// The verifier of a stored user without a password: made from a random secret of this process that is never stored or sent, so no proof
        /// matches it. A sign in attempt costs and answers the same as for a user with a password (who has no password can't be told from outside).
        /// </summary>
        String NoPasswordVerifier
        {
            get
            {
                var v = InternalNoPasswordVerifier;
                if (v == null)
                {
                    v = ScramTools.CreateVerifier(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), AppHashString, InternalScramDefaults.Iterations);
                    v = Interlocked.CompareExchange(ref InternalNoPasswordVerifier, v, null) ?? v;
                }
                return v.ToString();
            }
        }

        /// <summary>
        /// The guid of a user of this authorizer
        /// </summary>
        String UserGuidOf(String userName) => String.Concat(GuidPrefix, ':', HashTools.GetHashString(userName));

        /// <summary>
        /// Remove the passkeys of a user (a removed stored user: a new user with the same name gets the same guid and must not get them)
        /// </summary>
        void RemovePassKeysOf(String userName)
        {
            var g = UserGuidOf(userName);
            int n;
            lock (PassKeyLock)
            {
                var keys = PassKeys;
                var k = keys.Where(x => !String.Equals(x.UserGuid, g, StringComparison.Ordinal)).ToArray();
                n = keys.Length - k.Length;
                if (n > 0)
                    SavePassKeys(k);
            }
            if (n > 0)
                Msg?.AddMessage(MessageLevels.Info, $"{LogPrefix}The {n} passkey(s) of the removed user {userName.ToQuoted()} were removed");
        }

        /// <summary>
        /// The number of passkeys of a user
        /// </summary>
        int PassKeyCountOf(String guid) => PassKeys.Count(x => String.Equals(x.UserGuid, guid, StringComparison.Ordinal));

        #endregion//No password

        #region Passkey tokens

        /// <summary>
        /// How long a passkey share token (the QR code of "Add a passkey on another device") can be used
        /// </summary>
        static readonly TimeSpan ShareTokenLifeTime = TimeSpan.FromMinutes(10);

        sealed class PassKeyShare
        {
            public String UserGuid;
            public DateTime Expires;
        }

        /// <summary>
        /// The passkey share tokens, keyed by <see cref="InviteTokenHash"/> of the token, kept in memory only
        /// </summary>
        readonly FastMemCache<String, PassKeyShare> PassKeyShares = new FastMemCache<String, PassKeyShare>(x => x.Expires, StringComparer.Ordinal);

        /// <inheritdoc/>
        /// <remarks>Passkey share tokens (QR codes) for every user that may use passkeys, and new stored users from invitations (when invitations are enabled).</remarks>
        public override bool SupportPasskeyTokens => Params.AllowPasskeys;

        /// <inheritdoc/>
        public override TimeSpan PassKeyShareTokenLifeTime => ShareTokenLifeTime;

        /// <inheritdoc/>
        public override Task<String> GetPassKeyShareToken(Authorization user)
        {
            var g = GetPassKeyUser(user);
            if (g == null)
                return TaskExt.NullStringTask;
            for (; ; )
            {
                var token = NewInviteToken();
                if (PassKeyShares.TryAdd(InviteTokenHash(token), new PassKeyShare { UserGuid = g, Expires = DateTime.UtcNow + ShareTokenLifeTime }))
                    return Task.FromResult(token);
            }
        }

        PassKeyShare TryGetShare(String token)
        {
            if (String.IsNullOrEmpty(token) || (token.Length > 64) || !PassKeyShares.TryGet(InviteTokenHash(token), out var s) || (s == null) || (s.Expires <= DateTime.UtcNow))
                return null;
            return s;
        }

        /// <inheritdoc/>
        public override Task<PassKeyTokenResult> GetPassKeyTokenUser(String token, IAuthorizedRequest context)
        {
            var s = TryGetShare(token);
            if (s == null)
                return Task.FromResult(PassKeyTokenResult.Expired);
            var auth = GetUserAuthFromGuid(s.UserGuid);
            return Task.FromResult(auth == null ? PassKeyTokenResult.Fail(PassKeyTokenErrors.UserNoLongerExist) : PassKeyTokenResult.Ok(auth));
        }

        /// <inheritdoc/>
        public override async Task<PassKeyTokenResult> AddPassKeyUsingToken(String token, PassKeyData credential, IAuthorizedRequest context)
        {
            var s = TryGetShare(token);
            //  (a token is used once)
            if ((s == null) || !PassKeyShares.Remove(InviteTokenHash(token)))
                return PassKeyTokenResult.Expired;
            var auth = GetUserAuthFromGuid(s.UserGuid);
            if (auth == null)
                return PassKeyTokenResult.Fail(PassKeyTokenErrors.UserNoLongerExist);
            if (!await AddPassKey(auth, credential).ConfigureAwait(false))
                return PassKeyTokenResult.Expired;
            return PassKeyTokenResult.Ok(auth);
        }

        /// <summary>
        /// The passkey token of an invitation: the invitation token, followed by ':' and the chosen name unless the invitation forces a name
        /// (invitation tokens and names never have a ':').
        /// </summary>
        /// <param name="token">The passkey token</param>
        /// <param name="inviteId">The id of the invitation</param>
        /// <param name="name">The name of the new user</param>
        /// <returns>The invitation, null if the token is invalid, the invitation is unknown or has expired, or the name is invalid</returns>
        InviteData TryGetPasskeyInvite(String token, out String inviteId, out String name)
        {
            inviteId = null;
            name = null;
            if (!InvitesEnabled || !Params.AllowPasskeys || String.IsNullOrEmpty(token) || (token.Length > 256))
                return null;
            var i = token.IndexOf(':');
            var it = i < 0 ? token : token.Substring(0, i);
            if ((it.Length <= 0) || (it.Length > 64))
                return null;
            var id = InviteTokenHash(it);
            if (!Invites.TryGet(id, out var data) || (data == null) || (data.Expires <= DateTime.UtcNow))
                return null;
            if (data.ForcedName != null)
                name = data.ForcedName;
            else if (i > 0)
            {
                try
                {
                    name = ValidateName(token.Substring(i + 1), nameof(name));
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
            if (name == null)
                return null;
            inviteId = id;
            return data;
        }

        /// <inheritdoc/>
        public override Task<PassKeyNewUserInfo> GetPassKeyNewUserInfo(String token, IAuthorizedRequest context)
        {
            var data = TryGetPasskeyInvite(token, out _, out var name);
            if (data == null)
                return Task.FromResult<PassKeyNewUserInfo>(null);
            return Task.FromResult(new PassKeyNewUserInfo { UserName = name });
        }

        /// <inheritdoc/>
        /// <remarks>Accept an invitation with a passkey instead of a password: the stored user is added without a password (see <see cref="AcceptInvite"/>).</remarks>
        public override Task<PassKeyTokenResult> CreateUserWithPassKey(String token, PassKeyData credential, IAuthorizedRequest context)
        {
            if ((context?.CallerAuth != null) || (credential == null))
                return Task.FromResult(PassKeyTokenResult.Expired);
            var data = TryGetPasskeyInvite(token, out var id, out var name);
            if (data == null)
                return Task.FromResult(PassKeyTokenResult.Expired);
            Authorization auth;
            lock (ApiKeyLock)
            {
                var r = ReadStoredUserRecords();
                if (r.Any(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) || Auths.ContainsKey(name.FastToLower()))
                    return Task.FromResult(PassKeyTokenResult.Fail(PassKeyTokenErrors.UserAlreadyExist));
                //  Only one caller can use an invitation
                if (!Invites.Remove(id) || (data.Expires <= DateTime.UtcNow))
                    return Task.FromResult(PassKeyTokenResult.Expired);
                //  The passkey first: a user without a password and without a passkey couldn't sign in
                if (!AddPassKeyOfGuid(UserGuidOf(name), credential))
                {
                    Invites.TryAdd(id, data);
                    return Task.FromResult(PassKeyTokenResult.Expired);
                }
                AddStoredUserLocked(r, name, "", data.Tokens, data.Domain, CreationInfo.Invited(data.CreatedBy, data.CreatedByIp, context),
                    "with a passkey (no password) using the invitation " + id.Substring(0, 12).ToQuoted() + " of " + (data.CreatedBy ?? "an unknown caller").ToQuoted() + CallerIpText(context));
                auth = Auths.TryGetValue(name.FastToLower(), out var e) ? e.Auth : null;
            }
            return Task.FromResult(auth == null ? PassKeyTokenResult.Fail(PassKeyTokenErrors.UserNoLongerExist) : PassKeyTokenResult.Ok(auth));
        }

        #endregion//Passkey tokens

        #region Own password

        /// <summary>
        /// Menu User/MyPassword "Change password": a signed in stored user with a password
        /// </summary>
        Task<bool> CanChangeOwnPassword(Authorization auth, WebMenuItem item)
            => OwnStoredUser(auth) is { NoPassword: false } ? TaskExt.TrueTask : TaskExt.FalseTask;

        /// <summary>
        /// Menu User/AddMyPassword "Add a password": a signed in stored user without a password (it signs in with passkeys)
        /// </summary>
        Task<bool> CanAddOwnPassword(Authorization auth, WebMenuItem item)
            => OwnStoredUser(auth) is { NoPassword: true } ? TaskExt.TrueTask : TaskExt.FalseTask;

        /// <summary>
        /// The stored user of a (strong) authorization of this authorizer, null if it isn't one
        /// </summary>
        UserEntry OwnStoredUser(Authorization auth)
        {
            if (!Params.AllowStoredUsers || (auth == null) || (auth.Auth != this) || auth.WeakMethod)
                return null;
            if (!Auths.TryGetValue((auth.Username ?? "").FastToLower(), out var e) || (e.Source != UserSources.Stored) || e.IsApiKey)
                return null;
            return String.Equals(e.Auth.Guid, auth.Guid, StringComparison.Ordinal) ? e : null;
        }

        UserEntry RequireOwnStoredUser(IAuthorizedRequest context)
            => OwnStoredUser(context?.CallerAuth) ?? throw SysWeaver.Net.HttpResponseException.Refused("Only a built-in (stored) user can change its password here", 403);

        /// <summary>
        /// How long a passkey proof (<see cref="GetPassKeyProof"/>) can be used
        /// </summary>
        static readonly TimeSpan PassKeyProofLifeTime = TimeSpan.FromMinutes(2);

        sealed class PassKeyProofEntry
        {
            public String UserGuid;
            public DateTime Expires;
        }

        /// <summary>
        /// The passkey proofs, keyed by <see cref="InviteTokenHash"/> of the proof, kept in memory only
        /// </summary>
        readonly FastMemCache<String, PassKeyProofEntry> PassKeyProofs = new FastMemCache<String, PassKeyProofEntry>(x => x.Expires, StringComparer.Ordinal);

        /// <inheritdoc/>
        /// <remarks>Only for a signed in stored user (the My password page): <see cref="SetOwnPassword"/> and <see cref="RemoveOwnPassword"/> accept the
        /// proof (<see cref="OwnPasswordProof.PassKeyProof"/>) in place of the current password, once, within 2 minutes.</remarks>
        public override Task<String> GetPassKeyProof(Authorization user, String credentialId)
        {
            var e = OwnStoredUser(user);
            if (e == null)
                return TaskExt.NullStringTask;
            var g = e.Auth.Guid;
            if (!PassKeys.Any(x => String.Equals(x.CredentialId, credentialId, StringComparison.Ordinal) && String.Equals(x.UserGuid, g, StringComparison.Ordinal)))
                return TaskExt.NullStringTask;
            for (; ; )
            {
                var token = NewInviteToken();
                if (PassKeyProofs.TryAdd(InviteTokenHash(token), new PassKeyProofEntry { UserGuid = g, Expires = DateTime.UtcNow + PassKeyProofLifeTime }))
                    return Task.FromResult(token);
            }
        }

        /// <summary>
        /// Refuse (403) unless the caller proved who it is: a passkey proof (<see cref="GetPassKeyProof"/>, used up) or the proof of the current password
        /// (a user without a password must use a passkey)
        /// </summary>
        void CheckOwnProof(UserEntry e, OwnPasswordProof proof)
        {
            var pk = proof?.PassKeyProof;
            if (!String.IsNullOrEmpty(pk))
            {
                var h = (pk.Length <= 64) ? InviteTokenHash(pk) : null;
                if ((h != null) && PassKeyProofs.TryGet(h, out var p) && (p != null) && (p.Expires > DateTime.UtcNow)
                    && String.Equals(p.UserGuid, e.Auth.Guid, StringComparison.Ordinal) && PassKeyProofs.Remove(h))
                    return;
                throw SysWeaver.Net.HttpResponseException.Refused("The passkey check has expired, try again", 403);
            }
            if (e.NoPassword)
                throw SysWeaver.Net.HttpResponseException.Refused("Confirm it is you with one of your passkeys", 403);
            CheckCurrentPassword(e, proof?.Current);
        }

        /// <summary>
        /// Refuse (403) when the proof of the current password is wrong
        /// </summary>
        static void CheckCurrentPassword(UserEntry e, String current)
        {
            Byte[] k = null;
            try
            {
                if (!String.IsNullOrEmpty(current) && (current.Length <= 128))
                    k = Convert.FromBase64String(current);
            }
            catch (FormatException)
            {
            }
            if ((k == null) || !CryptographicOperations.FixedTimeEquals(k, e.Verifier.StoredKey))
                throw SysWeaver.Net.HttpResponseException.Refused("The current password is wrong", 403);
        }

        static Object AuditInputFilter_SetOwnPassword(long id, Object obj)
        {
            if (obj is not SetOwnPasswordRequest r)
                return obj;
            return new SetOwnPasswordRequest
            {
                Current = String.IsNullOrEmpty(r.Current) ? r.Current : "*****",
                PassKeyProof = String.IsNullOrEmpty(r.PassKeyProof) ? r.PassKeyProof : "*****",
                Verifier = String.IsNullOrEmpty(r.Verifier) ? r.Verifier : "*****",
            };
        }

        static Object AuditInputFilter_RemoveOwnPassword(long id, Object obj)
        {
            if (obj is not OwnPasswordProof r)
                return obj;
            return new OwnPasswordProof
            {
                Current = String.IsNullOrEmpty(r.Current) ? r.Current : "*****",
                PassKeyProof = String.IsNullOrEmpty(r.PassKeyProof) ? r.PassKeyProof : "*****",
            };
        }

        /// <summary>
        /// The password of the signed in stored user (auth/MyPassword.html): if it has one, its passkeys and what the page needs to prove the current password
        /// and to make a new verifier.
        /// </summary>
        /// <param name="context">The caller (handled internally by the web api)</param>
        /// <returns>The password information</returns>
        /// <exception cref="SysWeaver.Net.HttpResponseException">403: the caller isn't a stored user</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAuth]
        public OwnPasswordInfo GetOwnPassword(IAuthorizedRequest context = null)
        {
            var e = RequireOwnStoredUser(context);
            var name = e.Auth.Username;
            var v = e.Verifier;
            return new OwnPasswordInfo
            {
                Name = name,
                HasPassword = !e.NoPassword,
                PassKeys = PassKeyCountOf(e.Auth.Guid),
                AuthSalt = AuthTools.ComputeSimpleSalt(name.FastToLower(), AppHashString),
                Salt = e.NoPassword ? null : Convert.ToBase64String(v.Salt),
                CurrentIterations = e.NoPassword ? 0 : v.Iterations,
                Iterations = InternalScramDefaults.Iterations,
                Binding = AppHashString,
                PasswordPolicy = PasswordPolicy,
            };
        }

        /// <summary>
        /// Write a new verifier of the signed in stored user ("" = no password), apply it and sign the caller in again
        /// (the change signs out every session of the user, see <see cref="UpdateUsers"/>)
        /// </summary>
        async Task<bool> SetOwnVerifier(IAuthorizedRequest context, UserEntry e, String verifier, String what)
        {
            var name = e.Auth.Username;
            //  (read before the sessions are signed out: the session signs in again with it)
            var passKey = context.CallerPassKey;
            Authorization auth;
            lock (ApiKeyLock)
            {
                var r = ReadStoredUserRecords();
                var u = r.FirstOrDefault(x => String.Equals(x.Name, name, StringComparison.Ordinal));
                if (u == null)
                    throw SysWeaver.Net.HttpResponseException.Gone("You are no longer a stored user");
                u.Verifier = verifier;
                WriteStoredUserRecords(r);
                Msg?.AddMessage(MessageLevels.Info, $"{LogPrefix}The user {name.ToQuoted()} {what}{CallerIpText(context)}");
                UpdateUsers();
                auth = Auths.TryGetValue(name.FastToLower(), out var ne) ? ne.Auth : null;
            }
            //  The other sessions of the user are signed out (they may be someone else's), this one is signed in again (as with a passkey when it did)
            if (auth != null)
                await context.SignIn(auth, passKey).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Add or change the password of the signed in stored user. The password is never sent, only its SCRAM verifier (as <see cref="AcceptInvite"/>).
        /// The caller proves who it is (<see cref="OwnPasswordProof"/>): with a passkey proof (the passkey service's verify ceremony, see
        /// <see cref="GetPassKeyProof"/>; a user that forgot its password, or has none) or the proof of the current password: the base64 SCRAM stored
        /// key of it (made with the <see cref="OwnPasswordInfo.Salt"/> and <see cref="OwnPasswordInfo.CurrentIterations"/> of <see cref="GetOwnPassword"/>).
        /// The other sessions of the user are signed out, the calling session stays signed in.
        /// </summary>
        /// <param name="request">The proof and the new verifier</param>
        /// <param name="context">The caller (handled internally by the web api)</param>
        /// <returns>True when the password was set</returns>
        /// <exception cref="ArgumentException">The verifier is invalid</exception>
        /// <exception cref="SysWeaver.Net.HttpResponseException">403: the caller isn't a stored user, the proof is wrong or has expired, or a user without
        /// a password didn't use a passkey</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAuth]
        [WebApiAudit(StoredUserAuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_SetOwnPassword))]
        [WebApiServiceRateLimit(20, 60, 5, 5)]
        public Task<bool> SetOwnPassword(SetOwnPasswordRequest request, IAuthorizedRequest context = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            var e = RequireOwnStoredUser(context);
            var v = ScramVerifier.TryParse(request.Verifier?.Trim());
            if (v == null)
                throw new ArgumentException("Invalid password verifier, expected \"" + ScramVerifier.Prefix + "...\"", nameof(request.Verifier));
            CheckOwnProof(e, request);
            return SetOwnVerifier(context, e, v.ToString(), e.NoPassword ? "added a password" : "changed the password");
        }

        /// <summary>
        /// Remove the password of the signed in stored user: it signs in with its passkeys only (it must have one).
        /// The other sessions of the user are signed out, the calling session stays signed in.
        /// </summary>
        /// <param name="proof">Who the caller is: a passkey proof or the proof of the current password (see <see cref="SetOwnPassword"/>)</param>
        /// <param name="context">The caller (handled internally by the web api)</param>
        /// <returns>True when the password was removed</returns>
        /// <exception cref="SysWeaver.Net.HttpResponseException">403: the caller isn't a stored user, or the proof is wrong or has expired; 409: the user has no password or no passkey</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAuth]
        [WebApiAudit(StoredUserAuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_RemoveOwnPassword))]
        [WebApiServiceRateLimit(20, 60, 5, 5)]
        public Task<bool> RemoveOwnPassword(OwnPasswordProof proof, IAuthorizedRequest context = null)
        {
            var e = RequireOwnStoredUser(context);
            if (e.NoPassword)
                throw SysWeaver.Net.HttpResponseException.AlreadyDone("You have no password");
            if (PassKeyCountOf(e.Auth.Guid) <= 0)
                throw SysWeaver.Net.HttpResponseException.Refused("Add a passkey first: without a password and a passkey you can't sign in");
            CheckOwnProof(e, proof);
            return SetOwnVerifier(context, e, "", "removed the password (signs in with passkeys)");
        }

        #endregion//Own password
    }

    /// <summary>
    /// The password of the signed in stored user (see <see cref="SimpleAuthorizer.GetOwnPassword"/>)
    /// </summary>
    public sealed class OwnPasswordInfo
    {
        /// <summary>
        /// The user name
        /// </summary>
        public String Name { get; set; }

        /// <summary>
        /// True if the user has a password (false: it signs in with passkeys only)
        /// </summary>
        public bool HasPassword { get; set; }

        /// <summary>
        /// The number of passkeys of the user
        /// </summary>
        public int PassKeys { get; set; }

        /// <summary>
        /// The salt of the simple hash of the password (password + "|" + AuthSalt)
        /// </summary>
        public String AuthSalt { get; set; }

        /// <summary>
        /// The base64 salt of the current verifier, null without a password
        /// </summary>
        public String Salt { get; set; }

        /// <summary>
        /// The PBKDF2 iteration count of the current verifier, 0 without a password
        /// </summary>
        public int CurrentIterations { get; set; }

        /// <summary>
        /// The PBKDF2 iteration count of a new verifier
        /// </summary>
        public int Iterations { get; set; }

        /// <summary>
        /// The binding string of the verifiers
        /// </summary>
        public String Binding { get; set; }

        /// <summary>
        /// The password policy
        /// </summary>
        public PasswordPolicy PasswordPolicy { get; set; }
    }

    /// <summary>
    /// How the signed in stored user proves who it is before it changes or removes its password (<see cref="SimpleAuthorizer.SetOwnPassword"/>,
    /// <see cref="SimpleAuthorizer.RemoveOwnPassword"/>): one of the two
    /// </summary>
    public class OwnPasswordProof
    {
        /// <summary>
        /// The proof of the current password (the base64 SCRAM stored key of it)
        /// </summary>
        public String Current { get; set; }

        /// <summary>
        /// A passkey proof: the result of the passkey service's verify ceremony (auth/passkey/Verify), single use, 2 minutes
        /// </summary>
        public String PassKeyProof { get; set; }
    }

    /// <summary>
    /// The parameters of <see cref="SimpleAuthorizer.SetOwnPassword"/>
    /// </summary>
    public sealed class SetOwnPasswordRequest : OwnPasswordProof
    {
        /// <summary>
        /// The SCRAM verifier of the new password ("$s1$...")
        /// </summary>
        public String Verifier { get; set; }
    }
}
