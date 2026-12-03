using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;

namespace SysWeaver.Auth
{
    /// <summary>
    /// Invitations: a user manager (<see cref="Roles.Admin"/>) creates a random token (the link "auth/accept.html?t=token"), the invited person opens the
    /// link, chooses a name (unless it's forced) and a password, and becomes a stored user (with the tokens and the domain of the invitation), signed in.
    /// The invitations are kept in memory only (a restart ends them all), keyed by the SHA256 of the token: the token itself is never stored, logged or listed.
    /// Enabled by <see cref="SimpleAuthorizerParams.AllowStoredUsers"/> and <see cref="SimpleAuthorizerParams.InviteExpirationMinutes"/>.
    /// </summary>
    public sealed partial class SimpleAuthorizer
    {
        const String InviteAuditGroup = "user-invite";

        /// <summary>
        /// An active invitation
        /// </summary>
        sealed class InviteData
        {
            /// <summary>
            /// The hash of the token (<see cref="InviteTokenHash"/>)
            /// </summary>
            public String Id;
            /// <summary>
            /// The name the new user must have, null if the invited person chooses it
            /// </summary>
            public String ForcedName;
            /// <summary>
            /// The tokens of the new user (normalized, may be empty)
            /// </summary>
            public String Tokens;
            /// <summary>
            /// The domain of the new user (may be empty)
            /// </summary>
            public String Domain;
            /// <summary>
            /// The name of the user that created the invitation
            /// </summary>
            public String CreatedBy;
            /// <summary>
            /// The guid of the user that created the invitation
            /// </summary>
            public String CreatedByGuid;
            /// <summary>
            /// The client address of the user that created the invitation, null if unknown
            /// </summary>
            public String CreatedByIp;
            /// <summary>
            /// When the invitation was created (UTC)
            /// </summary>
            public DateTime Created;
            /// <summary>
            /// When the invitation expires (UTC)
            /// </summary>
            public DateTime Expires;
        }

        /// <summary>
        /// The active invitations, keyed by <see cref="InviteTokenHash"/>, they expire at <see cref="InviteData.Expires"/>
        /// </summary>
        readonly FastMemCache<String, InviteData> Invites;

        bool InvitesEnabled => Params.AllowStoredUsers && (Params.InviteExpirationMinutes > 0);

        /// <summary>
        /// The id of an invitation: the SHA256 of the token (64 lower case hex chars), the token itself is never stored
        /// </summary>
        static String InviteTokenHash(String token)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? "")));

        /// <summary>
        /// A new random invitation token: 24 url safe chars (144 bits from a secure RNG)
        /// </summary>
        static String NewInviteToken()
            => SecureRng.GetHashGuid24().Replace('+', '-').Replace('/', '_');

        /// <summary>
        /// The hash (for the audit log and messages) of a token, null stays null
        /// </summary>
        static String MaskInviteToken(String token)
            => token == null ? null : "sha:" + InviteTokenHash(token);

        static Object AuditFilter_InviteToken(long id, Object obj)
            => obj is String s ? MaskInviteToken(s) : obj;

        static Object AuditInputFilter_AcceptInvite(long id, Object obj)
        {
            if (obj is not AcceptInviteRequest r)
                return obj;
            return new AcceptInviteRequest
            {
                Token = MaskInviteToken(r.Token),
                Name = r.Name,
                Verifier = String.IsNullOrEmpty(r.Verifier) ? r.Verifier : "*****",
            };
        }

        #region API

        /// <summary>
        /// Check if invitations can be created (<see cref="SimpleAuthorizerParams.AllowStoredUsers"/> and <see cref="SimpleAuthorizerParams.InviteExpirationMinutes"/>).
        /// Requires the "admin" or "debug" token.
        /// </summary>
        /// <returns>The number of minutes an invitation can be used</returns>
        [WebApi(ApiKeyPath)]
        [WebApiAuth(ManagementAuthDisabled)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public int InvitesSupported() => InvitesEnabled ? Params.InviteExpirationMinutes : 0;

        /// <summary>
        /// Create an invitation, the link to send is "auth/accept.html?t=" followed by the returned token.
        /// The invited person chooses a password (and a name, unless it's forced) and becomes a stored user with the tokens and the domain of the invitation.
        /// Requires the "admin" or "debug" token, only the tokens the caller has itself may be given.
        /// The invitation expires after <see cref="SimpleAuthorizerParams.InviteExpirationMinutes"/> minutes, can be used once and is kept in memory only.
        /// </summary>
        /// <param name="request">The forced name (optional), the tokens (comma separated, may be empty) and the domain (may be empty)</param>
        /// <param name="context">The caller (handled internally by the web api), stored as the creator of the invitation</param>
        /// <returns>The random token (the audit log only has its hash)</returns>
        /// <exception cref="ArgumentException">The name, the tokens or the domain are invalid</exception>
        /// <exception cref="SysWeaver.Net.HttpResponseException">409 with the reason: invitations are disabled, or a user with the forced name exists; 403: a token the caller doesn't have</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAuth(ManagementAuthDisabled)]
        [WebApiAudit(InviteAuditGroup)]
        [WebApiAuditFilterReturn(nameof(AuditFilter_InviteToken))]
        [WebApiServiceRateLimit(10, 60, 5, 5)]
        public String CreateInvite(CreateInviteRequest request, IAuthorizedRequest context = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!InvitesEnabled)
                throw SysWeaver.Net.HttpResponseException.Refused("Invitations are disabled for this service");
            var forced = String.IsNullOrWhiteSpace(request.ForcedName) ? null : ValidateName(request.ForcedName, nameof(request.ForcedName));
            var tokens = NormalizeUserTokens(request.Tokens);
            var domain = ValidateDomain(request.Domain, nameof(request.Domain));
            RefuseNotHeld(NotHeld(context, tokens), "Can't create the invitation");
            if (forced != null)
            {
                lock (ApiKeyLock)
                    RefuseExistingUser(ReadStoredUserRecords(), forced, "Can't invite " + forced.ToQuoted());
            }
            var caller = context?.CallerAuth;
            var creation = CreationInfo.Now(context);
            var now = creation.Time.Value;
            for (; ; )
            {
                var token = NewInviteToken();
                var data = new InviteData
                {
                    Id = InviteTokenHash(token),
                    ForcedName = forced,
                    Tokens = tokens,
                    Domain = domain,
                    CreatedBy = caller?.Username,
                    CreatedByGuid = caller?.Guid,
                    CreatedByIp = creation.ByIp,
                    Created = now,
                    Expires = now.AddMinutes(Params.InviteExpirationMinutes),
                };
                //  (a collision of 144 random bits never happens, but a token must never point to another invitation)
                if (!Invites.TryAdd(data.Id, data))
                    continue;
                Msg?.AddMessage(MessageLevels.Info, $"{LogPrefix}The invitation {data.Id.Substring(0, 12).ToQuoted()} ({(forced == null ? "any name" : "the name " + forced.ToQuoted())}, the tokens {tokens.ToQuoted()}{(domain.Length == 0 ? "" : ", the domain " + domain.ToQuoted())}) was created by {CallerName(context)}{CallerIpText(context)}");
                return token;
            }
        }

        /// <summary>
        /// Get what an invitation gives (for the accept invitation page), and the password policy.
        /// An unknown, used or expired token gets a made up answer of the same shape (no forced name, no tokens and no domain): it can't be told
        /// from a real invitation, only accepting it fails.
        /// </summary>
        /// <param name="token">The token of the invitation link</param>
        /// <returns>The invitation</returns>
        [WebApi(ApiKeyPath)]
        [WebApiAudit(InviteAuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditFilter_InviteToken))]
        [WebApiServiceRateLimit(20, 60, 10, 5)]
        public InviteInfo GetInviteInfo(String token)
        {
            InviteData data = null;
            if (InvitesEnabled && !String.IsNullOrEmpty(token) && (token.Length <= 64))
                Invites.TryGet(InviteTokenHash(token), out data);
            return new InviteInfo
            {
                ForcedName = data?.ForcedName,
                Domain = data?.Domain ?? "",
                Tokens = data?.Tokens ?? "",
                PasswordPolicy = PasswordPolicy,
                Iterations = InternalScramDefaults.Iterations,
                Binding = AppHashString,
                Passkeys = Params.AllowPasskeys,
            };
        }

        /// <summary>
        /// Check an invitation and the chosen name before the invited person creates a passkey for the new user (the passkey ceremony can't say why it
        /// failed). The passkey token of the invitation is the token, followed by ':' and the name unless the invitation forces a name
        /// (see <see cref="CreateUserWithPassKey"/>). Nothing is used up.
        /// </summary>
        /// <param name="request">The token and the name (ignored when the invitation forces a name), the verifier isn't used</param>
        /// <param name="context">The request (handled internally by the web api)</param>
        /// <returns>The name of the new user</returns>
        /// <exception cref="ArgumentException">The name is invalid</exception>
        /// <exception cref="SysWeaver.Net.HttpResponseException">410: the invitation is unknown, used, removed or expired; 409 with the reason: passkeys are disabled,
        /// someone is signed in, or a user with the name exists</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAudit(InviteAuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_AcceptInvite))]
        [WebApiServiceRateLimit(20, 60, 10, 5)]
        public async Task<String> CheckInvite(AcceptInviteRequest request, IAuthorizedRequest context = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!Params.AllowPasskeys)
                throw SysWeaver.Net.HttpResponseException.Refused("Passkeys are disabled for this service, choose a password");
            if (context?.CallerAuth != null)
                throw SysWeaver.Net.HttpResponseException.Refused("You are signed in, sign out first to accept the invitation");
            var token = request.Token ?? "";
            InviteData data = null;
            if (!InvitesEnabled || (token.Length <= 0) || (token.Length > 64) || !Invites.TryGet(InviteTokenHash(token), out data) || (data == null) || (data.Expires <= DateTime.UtcNow))
            {
                await TaskExt.RandomDelay().ConfigureAwait(false);
                throw SysWeaver.Net.HttpResponseException.Gone("The invitation is no longer valid (it was used, removed or has expired), ask for a new one");
            }
            var name = data.ForcedName ?? ValidateName(request.Name, nameof(request.Name));
            lock (ApiKeyLock)
                RefuseExistingUser(ReadStoredUserRecords(), name, "Can't create the user " + name.ToQuoted());
            return name;
        }

        /// <summary>
        /// Accept an invitation: the invitation is used up (removed), the stored user is added (with the tokens and the domain of the invitation) and signed in on the calling session.
        /// The password is never sent, only its SCRAM verifier ("$s1$...", computed in the page as on the "Generate password hash" page, using <see cref="GetAuthSalt"/>
        /// of the name and the <see cref="InviteInfo.Iterations"/> and <see cref="InviteInfo.Binding"/> of <see cref="GetInviteInfo"/>).
        /// </summary>
        /// <param name="request">The token, the name (ignored when the invitation forces a name) and the password verifier</param>
        /// <param name="context">The request (handled internally by the web api), the new user is signed in on its session</param>
        /// <returns>True when the user was added and signed in (false: added but the sign in failed, the user can sign in with the password)</returns>
        /// <exception cref="ArgumentException">The name or the verifier is invalid</exception>
        /// <exception cref="SysWeaver.Net.HttpResponseException">410: the invitation is unknown, used, removed or expired; 409 with the reason: someone is signed in, or a user with the name exists</exception>
        [WebApi(ApiKeyPath)]
        [WebApiAudit(InviteAuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_AcceptInvite))]
        [WebApiServiceRateLimit(20, 60, 10, 5)]
        public async Task<bool> AcceptInvite(AcceptInviteRequest request, IAuthorizedRequest context = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (context == null)
                throw SysWeaver.Net.HttpResponseException.Refused("Can't accept an invitation without a session");
            if (context.CallerAuth != null)
                throw SysWeaver.Net.HttpResponseException.Refused("You are signed in, sign out first to accept the invitation");
            var token = request.Token ?? "";
            var id = InviteTokenHash(token);
            InviteData data = null;
            if (!InvitesEnabled || (token.Length <= 0) || (token.Length > 64) || !Invites.TryGet(id, out data) || (data == null))
            {
                await TaskExt.RandomDelay().ConfigureAwait(false);
                throw SysWeaver.Net.HttpResponseException.Gone("The invitation is no longer valid (it was used, removed or has expired), ask for a new one");
            }
            var name = data.ForcedName ?? ValidateName(request.Name, nameof(request.Name));
            var v = ScramVerifier.TryParse(request.Verifier?.Trim());
            if (v == null)
                throw new ArgumentException("Invalid password verifier, expected \"" + ScramVerifier.Prefix + "...\"", nameof(request.Verifier));
            Authorization auth;
            lock (ApiKeyLock)
            {
                var r = ReadStoredUserRecords();
                //  Checked before the invitation is used up, so a taken name doesn't burn it
                RefuseExistingUser(r, name, "Can't create the user " + name.ToQuoted());
                //  Only one caller can use an invitation (Remove also removes an expired, not yet pruned, invitation: it may have expired since TryGet)
                if (!Invites.Remove(id) || (data.Expires <= DateTime.UtcNow))
                    throw SysWeaver.Net.HttpResponseException.Gone("The invitation is no longer valid (it was used, removed or has expired), ask for a new one");
                AddStoredUserLocked(r, name, v.ToString(), data.Tokens, data.Domain, CreationInfo.Invited(data.CreatedBy, data.CreatedByIp, context),
                    "using the invitation " + id.Substring(0, 12).ToQuoted() + " of " + (data.CreatedBy ?? "an unknown caller").ToQuoted() + CallerIpText(context));
                auth = Auths.TryGetValue(name.FastToLower(), out var e) ? e.Auth : null;
            }
            if (auth == null)
                return false;
            return await context.SignIn(auth).ConfigureAwait(false);
        }

        /// <summary>
        /// A row of the invitations table
        /// </summary>
        [TableDataCard("+invite@auth/cards")]
        [TableDataPrimaryKey(nameof(Id))]
        sealed class InviteRow
        {
            /// <summary>
            /// The id of the invitation: the SHA256 of the token (the token itself is never stored)
            /// </summary>
            public readonly String Id;

            /// <summary>
            /// The user that created the invitation
            /// </summary>
            [TableDataUserIcon]
            public readonly String Icon;

            /// <summary>
            /// The name of the user that created the invitation
            /// </summary>
            public readonly String CreatedBy;

            /// <summary>
            /// The client address of the user that created the invitation
            /// </summary>
            [TableDataIp]
            public readonly String CreatedByIp;

            /// <summary>
            /// When the invitation was created
            /// </summary>
            public readonly DateTime Created;

            /// <summary>
            /// The name the new user will have, empty if the invited person chooses it
            /// </summary>
            public readonly String ForcedName;

            /// <summary>
            /// The tokens the new user will have
            /// </summary>
            [TableDataTags]
            public readonly String Auth;

            /// <summary>
            /// The domain the new user will have
            /// </summary>
            public readonly String Domain;

            /// <summary>
            /// When the invitation expires (it can't be used after this time)
            /// </summary>
            public readonly DateTime Expires;

            /// <summary>
            /// Actions on the invitation
            /// </summary>
            //  The value is the id ({0}). Remove is final: the web table keeps the row muted without actions until the user refreshes.
            [TableDataActionsFull(new[] { TableDataActionFlags.Final },
                "Remove",
                "Remove the invitation: the link stops working at once",
                "../Api/debug/simpleAuth/RemoveInvite?\"{0}\"",
                "../icons/trash.svg",
                "Remove the invitation?\nThe invitation link stops working at once, and a removed invitation can't be restored.",
                "{0}",
                "The invitation was removed")]
            [TableDataOrder(100)]
            public readonly String Actions;

            public InviteRow(InviteData d)
            {
                Id = d.Id;
                Icon = d.CreatedByGuid?.ToHex();
                CreatedBy = d.CreatedBy;
                CreatedByIp = d.CreatedByIp;
                Created = d.Created;
                ForcedName = d.ForcedName;
                Auth = String.IsNullOrEmpty(d.Tokens) ? null : d.Tokens;
                Domain = d.Domain;
                Expires = d.Expires;
                Actions = d.Id;
            }
        }

        /// <summary>
        /// The active invitations (not used, removed or expired) of the simple authorizer, shown on the "Invitations" tab of the "Accounts" page
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>The invitations</returns>
        [WebApi("debug/simpleAuth/{0}")]
        [WebApiAuth(Roles.Admin)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        public TableData InvitesTable(TableDataRequest r)
        {
            var now = DateTime.UtcNow;
            return TableDataTools.Get(r, 5000, Invites.Select(x => x.Item3).Where(x => (x != null) && (x.Expires > now)).Select(x => new InviteRow(x)));
        }

        /// <summary>
        /// Remove an invitation (from the invitations table), the link stops working at once.
        /// </summary>
        /// <param name="id">The id of the invitation (the hash of the token, see <see cref="InvitesTable"/>)</param>
        /// <param name="context">The caller (handled internally by the web api), named in the log line, may be null</param>
        /// <returns>True when removed (never false: an invitation that doesn't exist is a 410 with the reason)</returns>
        /// <exception cref="SysWeaver.Net.HttpResponseException">410: the invitation doesn't exist (it was used, removed or has expired)</exception>
        [WebApi("debug/simpleAuth/{0}")]
        [WebApiAuth(Roles.Admin)]
        [WebApiAudit(InviteAuditGroup)]
        public bool RemoveInvite(String id, IAuthorizedRequest context = null)
        {
            id = id?.Trim() ?? "";
            if ((id.Length <= 0) || (id.Length > 64) || !Invites.Remove(id))
                throw SysWeaver.Net.HttpResponseException.Gone("The invitation doesn't exist (it was used, removed or has expired), refresh the list");
            Msg?.AddMessage(MessageLevels.Info, $"{LogPrefix}The invitation {id.Substring(0, Math.Min(12, id.Length)).ToQuoted()} was removed by {CallerName(context)}");
            return true;
        }

        #endregion//API
    }

    /// <summary>
    /// The parameters of <see cref="SimpleAuthorizer.CreateInvite"/>
    /// </summary>
    public sealed class CreateInviteRequest
    {
        /// <summary>
        /// The name the new user must have, null or empty to let the invited person choose it
        /// </summary>
        public String ForcedName { get; set; }

        /// <summary>
        /// The tokens of the new user (comma separated), null or empty for none
        /// </summary>
        public String Tokens { get; set; }

        /// <summary>
        /// The (application specific) domain of the new user, null or empty for none
        /// </summary>
        public String Domain { get; set; }
    }

    /// <summary>
    /// What an invitation gives (see <see cref="SimpleAuthorizer.GetInviteInfo"/>)
    /// </summary>
    public sealed class InviteInfo
    {
        /// <summary>
        /// The name the new user must have, null if the invited person chooses it
        /// </summary>
        public String ForcedName { get; set; }

        /// <summary>
        /// The (application specific) domain of the new user, empty for none
        /// </summary>
        public String Domain { get; set; }

        /// <summary>
        /// The tokens of the new user (comma separated), empty for none
        /// </summary>
        public String Tokens { get; set; }

        /// <summary>
        /// The password policy
        /// </summary>
        public PasswordPolicy PasswordPolicy { get; set; }

        /// <summary>
        /// The PBKDF2 iteration count of the password verifier
        /// </summary>
        public int Iterations { get; set; }

        /// <summary>
        /// The binding string of the password verifier
        /// </summary>
        public String Binding { get; set; }

        /// <summary>
        /// True if the invited person may create a passkey instead of choosing a password (<see cref="SimpleAuthorizer.CheckInvite"/>, then the
        /// passkey service creates the user)
        /// </summary>
        public bool Passkeys { get; set; }
    }

    /// <summary>
    /// The parameters of <see cref="SimpleAuthorizer.AcceptInvite"/>
    /// </summary>
    public sealed class AcceptInviteRequest
    {
        /// <summary>
        /// The token of the invitation link
        /// </summary>
        public String Token { get; set; }

        /// <summary>
        /// The name of the new user (ignored when the invitation forces a name)
        /// </summary>
        public String Name { get; set; }

        /// <summary>
        /// The SCRAM verifier of the password ("$s1$iterations$salt$storedKey")
        /// </summary>
        public String Verifier { get; set; }
    }
}
