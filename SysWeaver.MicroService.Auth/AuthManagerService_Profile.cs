using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The signed in user, for the profile page (<see cref="AuthManagerService.GetProfile"/>)
    /// </summary>
    public sealed class ProfileInfo
    {
        /// <summary>The user name</summary>
        public String UserName;
        /// <summary>The nick name (the user name when there is none)</summary>
        public String NickName;
        /// <summary>The e-mail address, null for none</summary>
        public String Email;
        /// <summary>The phone number, null for none (or not known by the authorizer)</summary>
        public String Phone;
        /// <summary>The user guid</summary>
        public String Guid;
        /// <summary>The security tokens (roles), lower case</summary>
        public String[] Tokens;
        /// <summary>The kind of account in English (ex: "Built-in user", "User account"), null if the authorizer doesn't say</summary>
        public String Kind;
        /// <summary>When the account was created (UTC), null if not known</summary>
        public DateTime? Created;
        /// <summary>The preferred language, null for none</summary>
        public String Language;
        /// <summary>True if the user may change the nick name (<see cref="AuthManagerService.ChangeNickName"/>)</summary>
        public bool CanChangeNickName;
        /// <summary>True if the user may upload a picture (a user image handler is registered, ex: CustomUserImageService)</summary>
        public bool CanUploadPicture;
        /// <summary>True if this session signed in with a passkey</summary>
        public bool PassKeySignIn;
        /// <summary>The roles of the user that this session doesn't get because it didn't sign in with a passkey (HttpServerBaseParams.PassKeyRoles), null for none</summary>
        public String[] WithheldRoles;
        /// <summary>True if a user storage service is running (IUserStorageService, ex: UserStorageService): the profile page shows the storage card (Api/UserStorage/GetMyStorageStats)</summary>
        public bool HasUserStorage;
    }

    /// <summary>
    /// A session of the signed in user (<see cref="AuthManagerService.GetMySessions"/>)
    /// </summary>
    public sealed class MySessionInfo
    {
        /// <summary>The id of the session for <see cref="AuthManagerService.EndMySession"/> (can't be guessed, not the session token)</summary>
        public String Id;
        /// <summary>True for the session of this request</summary>
        public bool Current;
        /// <summary>True if the session is in this browser (the same device cookie)</summary>
        public bool ThisDevice;
        /// <summary>True if the session signed in with a passkey</summary>
        public bool PassKey;
        /// <summary>The user agent of the browser</summary>
        public String UserAgent;
        /// <summary>The client address</summary>
        public String Address;
        /// <summary>When the session started (UTC)</summary>
        public DateTime Started;
        /// <summary>The last request (UTC)</summary>
        public DateTime LastActivity;
    }

    /// <summary>
    /// A browser (device) that the signed in user signed in from (<see cref="AuthManagerService.GetMyDevices"/>)
    /// </summary>
    public sealed class MyDeviceInfo
    {
        /// <summary>The id of the device for <see cref="AuthManagerService.ForgetMyDevice"/> (a keyed hash of the device cookie, not the cookie)</summary>
        public String Id;
        /// <summary>True for the browser of this request</summary>
        public bool ThisDevice;
        /// <summary>True if the user is signed in on the device now</summary>
        public bool SignedIn;
        /// <summary>True if the last sign in on the device was with a passkey</summary>
        public bool PassKey;
        /// <summary>The user agent of the last sign in</summary>
        public String UserAgent;
        /// <summary>The client address of the last sign in</summary>
        public String Address;
        /// <summary>The first sign in (UTC)</summary>
        public DateTime FirstSeen;
        /// <summary>The last sign in (UTC)</summary>
        public DateTime LastSeen;
        /// <summary>The number of sign ins</summary>
        public int SignIns;
    }

    /// <summary>
    /// A device of a user as stored (see <see cref="AuthManagerService"/> "Recent devices")
    /// </summary>
    public sealed class StoredUserDevice
    {
        /// <summary>The id (a keyed hash of the device cookie)</summary>
        public String Key { get; set; }
        /// <summary>The user agent of the last sign in</summary>
        public String UserAgent { get; set; }
        /// <summary>The client address of the last sign in</summary>
        public String Address { get; set; }
        /// <summary>The first sign in (UTC)</summary>
        public DateTime First { get; set; }
        /// <summary>The last sign in (UTC)</summary>
        public DateTime Last { get; set; }
        /// <summary>The number of sign ins</summary>
        public int Count { get; set; }
        /// <summary>True if the last sign in was with a passkey</summary>
        public bool PassKey { get; set; }
    }

    public sealed partial class AuthManagerService
    {
        #region Profile

        /// <summary>
        /// The signed in user (not an API key) of a request
        /// </summary>
        static Authorization ProfileUser(HttpServerRequest context)
        {
            var a = context?.Session?.Auth;
            if ((a == null) || a.IsApiKey)
                throw new HttpResponseException(401, "Sign in to see your profile");
            return a;
        }

        /// <summary>
        /// The signed in user: names, contact, roles, what kind of account it is and what may be changed (the profile page, auth/Profile.html).
        /// Works with every authorizer, each tells what it knows (<see cref="AuthorizerBase.GetProfileFactsAsync"/>).
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The profile</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<ProfileInfo> GetProfile(HttpServerRequest context)
        {
            var a = ProfileUser(context);
            var author = a.Auth;
            UserProfileFacts facts = null;
            try
            {
                facts = author == null ? null : await author.GetProfileFactsAsync(a).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Manager.AddMessage(MessageLevels.Warning, $"The profile facts of \"{a.Username}\" failed", ex);
            }
            var tokens = a.Tokens?.OrderBy(x => x, StringComparer.Ordinal).ToArray() ?? [];
            return new ProfileInfo
            {
                UserName = a.Username,
                NickName = a.NickName ?? a.Username,
                Email = a.Email,
                Phone = facts?.Phone,
                Guid = a.Guid,
                Tokens = tokens,
                Kind = facts?.Kind,
                Created = facts?.Created,
                Language = a.Language,
                CanChangeNickName = author?.CanChangeNickName(a) ?? false,
                CanUploadPicture = UserImageHandler != null,
                PassKeySignIn = context.Session.SignInPassKey != null,
                WithheldRoles = context.Session.WithheldTokens?.ToArray(),
                HasUserStorage = Manager?.TryGet<IUserStorageService>() != null,
            };
        }

        /// <summary>
        /// Change the nick name of the signed in user (only when <see cref="ProfileInfo.CanChangeNickName"/>, ex: a user of the user manager).
        /// The sessions of the user get the new name.
        /// </summary>
        /// <param name="nickName">The new nick name</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The nick name the user has now</returns>
        /// <exception cref="HttpResponseException">400: no name; 403: the nick name of this user can't be changed</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuthTools.AuditGroup)]
        [WebApiIpRateLimit(30, 60, 10, 5)]
        public async Task<String> ChangeNickName(String nickName, HttpServerRequest context)
        {
            var a = ProfileUser(context);
            nickName = nickName?.Trim();
            if (String.IsNullOrEmpty(nickName))
                throw new HttpResponseException(400, "Enter a nick name");
            var author = a.Auth;
            if ((author == null) || !author.CanChangeNickName(a))
                throw HttpResponseException.Refused("Your nick name can't be changed on this site", 403);
            var n = await author.ChangeNickNameAsync(a, nickName).ConfigureAwait(false);
            InvalidateUserImageCache(context);
            return n;
        }

        #endregion//Profile

        #region Sessions

        /// <summary>
        /// The sessions that the signed in user is signed in to now (in every browser), the current one first.
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The sessions</returns>
        [WebApi]
        [WebApiAuth]
        public MySessionInfo[] GetMySessions(HttpServerRequest context)
        {
            var a = ProfileUser(context);
            var cur = context.Session;
            var server = context.Server;
            return server.GetUserSessions(a.Guid)
                .Where(s => !(s.Auth?.IsApiKey ?? true))
                .Select(s => new MySessionInfo
                {
                    Id = HttpServerBase.GetSessionEndToken(s),
                    Current = s == cur,
                    ThisDevice = (s.DeviceId != null) && String.Equals(s.DeviceId, cur.DeviceId, StringComparison.Ordinal),
                    PassKey = s.SignInPassKey != null,
                    UserAgent = s.UserAgent,
                    Address = s.Address,
                    Started = new DateTime(s.Start, DateTimeKind.Utc),
                    LastActivity = new DateTime(s.LastActivity, DateTimeKind.Utc),
                })
                .OrderByDescending(x => x.Current).ThenByDescending(x => x.LastActivity)
                .ToArray();
        }

        /// <summary>
        /// The reason shown to a session that the user signed out from another session
        /// </summary>
        const String SignedOutElsewhere = "You were signed out from another session";

        /// <summary>
        /// Sign out one of the other sessions of the signed in user (ex: a browser left signed in on another computer).
        /// </summary>
        /// <param name="id">The id of the session (<see cref="MySessionInfo.Id"/>)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the session was signed out</returns>
        /// <exception cref="HttpResponseException">400: no id; 409: it is this session (sign out instead), or it has already ended</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuthTools.AuditGroup)]
        public bool EndMySession(String id, HttpServerRequest context)
        {
            var a = ProfileUser(context);
            if (String.IsNullOrEmpty(id) || (id.Length > 64))
                throw new HttpResponseException(400, "A session id is required");
            var server = context.Server;
            var found = server.GetUserSessions(a.Guid).FirstOrDefault(s => String.Equals(HttpServerBase.GetSessionEndToken(s), id, StringComparison.Ordinal));
            if (found == null)
                throw HttpResponseException.AlreadyDone("The session has already ended (it expired or was signed out)");
            if (found == context.Session)
                throw HttpResponseException.Refused("This is the session you use now: sign out instead");
            if (!server.CloseSession(found, SignedOutElsewhere))
                throw HttpResponseException.AlreadyDone("The session has already ended (it expired or was signed out)");
            Manager.AddMessage($"\"{a.Username}\" signed out a session from {found.Address}", MessageLevels.Info);
            return true;
        }

        /// <summary>
        /// Sign out every other session of the signed in user (this one stays signed in), ex: after the password may have leaked.
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The number of sessions that were signed out</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuthTools.AuditGroup)]
        public int EndMyOtherSessions(HttpServerRequest context)
        {
            var a = ProfileUser(context);
            var n = context.Server.CloseUserSessions(a.Guid, SignedOutElsewhere, context.Session);
            if (n > 0)
                Manager.AddMessage($"\"{a.Username}\" signed out {n} other session(s)", MessageLevels.Info);
            return n;
        }

        #endregion//Sessions

        #region Recent devices

        /// <summary>
        /// At most this many devices are remembered per user (the oldest are forgotten)
        /// </summary>
        const int MaxUserDevices = 12;

        /// <summary>
        /// The id of a device cookie (a keyed hash: the cookie itself never leaves the server)
        /// </summary>
        static String DeviceKey(String deviceId)
            => Convert.ToHexString(AuthManager.FakeAnswerHash("device", deviceId ?? ""), 0, 12);

        /// <summary>
        /// The key value store key of the devices of a user (a keyed hash of the guid, a valid file name)
        /// </summary>
        static String DevicesStoreKey(String userGuid)
            => "AuthDevices." + Convert.ToHexString(AuthManager.FakeAnswerHash("devices", userGuid ?? ""), 0, 16);

        readonly Object DevicesLock = new Object();

        /// <summary>
        /// When the device of a session first signed in to the session's user, as remembered by the recent devices (a keyed hash of the
        /// device cookie, which never leaves the server). Lets a service trust a device the account already used long before an event (ex:
        /// the user manager's "keep e-mail change": someone who only knows the password signs in from a new device).
        /// </summary>
        /// <param name="session">The session</param>
        /// <returns>The first sign in of this device to this user (UTC), null if the device isn't remembered (or no user signed in with a
        /// method that counts: API keys and weak methods don't)</returns>
        public DateTime? DeviceFirstSignIn(HttpSession session)
        {
            var a = session?.Auth;
            if ((a == null) || a.IsApiKey || a.WeakMethod || (a.Guid == null) || (session.DeviceId == null))
                return null;
            var key = DeviceKey(session.DeviceId);
            var sk = DevicesStoreKey(a.Guid);
            lock (DevicesLock)
            {
                var d = (KeyValueStore.AllApp.TryGet<StoredUserDevice[]>(sk) ?? []).FirstOrDefault(x => x.Key == key);
                return d?.First;
            }
        }

        HttpServerBase DeviceServer;

        /// <summary>
        /// Remember the devices that users sign in from (<see cref="HttpServerBase.OnLogin"/>)
        /// </summary>
        void HookDeviceServer(HttpServerBase server)
        {
            if ((server == null) || (DeviceServer != null))
                return;
            DeviceServer = server;
            server.OnLogin += Server_OnLogin;
        }

        void UnhookDeviceServer()
        {
            var s = DeviceServer;
            DeviceServer = null;
            if (s != null)
                s.OnLogin -= Server_OnLogin;
        }

        void Server_OnLogin(HttpSession session)
        {
            var a = session?.Auth;
            if ((a == null) || a.IsApiKey || a.WeakMethod || (a.Guid == null) || (session.DeviceId == null))
                return;
            var key = DeviceKey(session.DeviceId);
            var ua = session.UserAgent;
            if (ua?.Length > 512)
                ua = ua.Substring(0, 512);
            var addr = session.Address;
            var passKey = session.SignInPassKey != null;
            var guid = a.Guid;
            //  Off the sign in request (the store writes files)
            Task.Run(() =>
            {
                try
                {
                    var sk = DevicesStoreKey(guid);
                    lock (DevicesLock)
                    {
                        var list = (KeyValueStore.AllApp.TryGet<StoredUserDevice[]>(sk) ?? []).ToList();
                        var now = DateTime.UtcNow;
                        var d = list.FirstOrDefault(x => x.Key == key);
                        if (d == null)
                        {
                            d = new StoredUserDevice { Key = key, First = now };
                            list.Add(d);
                        }
                        d.UserAgent = ua;
                        d.Address = addr;
                        d.Last = now;
                        d.PassKey = passKey;
                        ++d.Count;
                        var keep = list.OrderByDescending(x => x.Last).Take(MaxUserDevices).ToArray();
                        KeyValueStore.AllApp.Set(sk, keep);
                    }
                }
                catch (Exception ex)
                {
                    Manager.AddMessage("Failed to remember the device of a sign in", ex, MessageLevels.Warning);
                }
            });
        }

        /// <summary>
        /// The browsers (devices) that the signed in user signed in from, the most recent first (at most 12, remembered by the server).
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The devices</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<MyDeviceInfo[]> GetMyDevices(HttpServerRequest context)
        {
            var a = ProfileUser(context);
            var list = await KeyValueStore.AllApp.TryGetAsync<StoredUserDevice[]>(DevicesStoreKey(a.Guid)).ConfigureAwait(false) ?? [];
            var cur = context.Session.DeviceId == null ? null : DeviceKey(context.Session.DeviceId);
            var signedIn = new HashSet<String>(context.Server.GetUserSessions(a.Guid).Where(s => s.DeviceId != null).Select(s => DeviceKey(s.DeviceId)), StringComparer.Ordinal);
            return list.Where(x => x != null).OrderByDescending(x => String.Equals(x.Key, cur, StringComparison.Ordinal)).ThenByDescending(x => x.Last).Select(x => new MyDeviceInfo
            {
                Id = x.Key,
                ThisDevice = String.Equals(x.Key, cur, StringComparison.Ordinal),
                SignedIn = signedIn.Contains(x.Key),
                PassKey = x.PassKey,
                UserAgent = x.UserAgent,
                Address = x.Address,
                FirstSeen = x.First,
                LastSeen = x.Last,
                SignIns = x.Count,
            }).ToArray();
        }

        /// <summary>
        /// Forget a device of the signed in user (remove it from the recent devices) and sign out its sessions.
        /// </summary>
        /// <param name="id">The id of the device (<see cref="MyDeviceInfo.Id"/>)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the device was forgotten</returns>
        /// <exception cref="HttpResponseException">400: no id; 409: it is this browser (sign out instead), or it is not in the list</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuthTools.AuditGroup)]
        public bool ForgetMyDevice(String id, HttpServerRequest context)
        {
            var a = ProfileUser(context);
            if (String.IsNullOrEmpty(id) || (id.Length > 64))
                throw new HttpResponseException(400, "A device id is required");
            if ((context.Session.DeviceId != null) && String.Equals(DeviceKey(context.Session.DeviceId), id, StringComparison.Ordinal))
                throw HttpResponseException.Refused("This is the browser you use now: sign out instead");
            var sk = DevicesStoreKey(a.Guid);
            lock (DevicesLock)
            {
                var list = KeyValueStore.AllApp.TryGet<StoredUserDevice[]>(sk) ?? [];
                var keep = list.Where(x => (x != null) && !String.Equals(x.Key, id, StringComparison.Ordinal)).ToArray();
                if (keep.Length == list.Length)
                    throw HttpResponseException.AlreadyDone("The device is not in the list (it was already forgotten)");
                KeyValueStore.AllApp.Set(sk, keep);
            }
            context.Server.CloseUserSessions(a.Guid, SignedOutElsewhere, context.Session, s => (s.DeviceId != null) && String.Equals(DeviceKey(s.DeviceId), id, StringComparison.Ordinal));
            Manager.AddMessage($"\"{a.Username}\" forgot a device", MessageLevels.Info);
            return true;
        }

        #endregion//Recent devices
    }
}
