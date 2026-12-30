using SysWeaver.Auth;
using System;
using System.IO;
using System.Linq;
using SysWeaver.Net;
using System.Collections.Generic;
using System.Threading.Tasks;
using SysWeaver.Media;
using System.Text;
using SysWeaver.Compression;
using System.Threading;

[assembly: SysWeaver.ResourceOrder(-100)]

namespace SysWeaver.MicroService
{



    /// <summary>
    /// The authentication service: creates the <see cref="AuthManager"/> from every <see cref="AuthorizerBase"/> service (and keeps it in sync when
    /// authorizers are added or removed), serves the user images under auth/UserImages/ and the auth web pages, and provides the user
    /// menu with "Sign out" (the last item) and the web api for the current user, address validation and one-time token sign in.
    /// </summary>
    [WebApiUrl("auth")]
    [WebMenuPath("User", "User", "User", "User management", "IconUser")]
    [WebMenuEmbedded("User", "User/Profile", "Profile", "auth/Profile.html", "Your account, sign in methods, sessions and devices", "IconUser", 0, "")]
    [WebMenuEmbedded("User", "User/Logout", "Sign out", "auth/Logout.html", "Click to sign out", "IconLogout", 1000, "")]
    [IsMicroService]
    [RequiredDep<AuthorizerBase>]
    [OptionalDep<IUserImageHandler>]
    public sealed partial class AuthManagerService : IHttpServerModule, IDisposable
    {
        public override string ToString() => "[Service] " + Auth;


const String ReadMeText = @"
This is the root folder for user images, the format is:

auth/UserImages/[Guid]/[Size]

[Guid] is the encoded user guid (as returned by most API's).
[Size] is one of the predefined sizes (depends on the image provider).

There is a special [Guid] named Current that returns the image of the currently signed in user:
auth/UserImages/Current/[Size]

There are two special [Size] values: large and small:
auth/UserImages/Current/small or auth/UserImages/Current/large

This server supports the following sizes:
";
        const String ImageRoot = "auth/UserImages/";

        /// <summary>
        /// Create the service, registers an <see cref="AuthManager"/> using all <see cref="AuthorizerBase"/> services found
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Optional parameters, null uses defaults</param>
        public AuthManagerService(ServiceManager manager, AuthManagerServiceParams p = null)
        {
            Manager = manager;
            AsyncHandler = GetAsyncHandler;
            p = p ?? new AuthManagerServiceParams();
            var auths = manager.GetAll<AuthorizerBase>(ServiceInstanceTypes.Any, ServiceInstanceOrders.Oldest).ToArray();
            var auth = new AuthManager(p, auths);
            Auth = auth;
            AllowEmailIps = p.AllowEmailIps;
            OpaqueUserImage = !p.TransparentUserImage;
            PublicUserImages = p.PublicUserImages;

            var siteName = p.SiteName ?? Path.GetFileNameWithoutExtension(EnvInfo.Executable);
            SiteName = siteName;

            manager.Register(auth, p.InstanceName, false, typeof(AuthManagerParams));
            manager.OnServiceAdded += Manager_OnServiceAdded;
            manager.OnServiceRemoved += Manager_OnServiceRemoved;

            var lwt1 = manager.ConfigLastWriteTimeUtc;
            var lwt2 = typeof(AuthManagerService).Assembly.GetLastWriteTimerUtc();
            Lwt = lwt1 > lwt2 ? lwt1 : lwt2;


            SetUserImageHandler(manager.TryGet<IUserImageHandler>());
            DefaultUserImageHandler = manager.TryGet<IDefaultUserImageHandler>();

            //ImageRoot = imageRoot;
            ImageRootLen = ImageRoot.Length;
            OnlyForPrefixes = [ImageRoot];

            AddReadMe(manager.TryGet<StaticDataHttpServerModule>());
            HookDeviceServer(manager.TryGet<HttpServerBase>());
        }

        readonly DateTime Lwt;
        
        void SetUserImageHandler(IUserImageHandler ui)
        {
            UserImageHandler = ui;
            var d = new Dictionary<String, int>(StringComparer.Ordinal);
            int min = 0;
            int max = 0;
            if (ui != null)
            {
                min = int.MaxValue;
                max = int.MinValue;
                foreach (var x in ui.Sizes)
                {
                    if (x < min)
                        min = x;
                    if (x > max)
                        max = x;
                    d[x.ToString()] = x;
                }
            }
            d["small"] = min;
            d["large"] = max;
            UserImageSizes = d.Freeze();
        }


        int ReadMeAdded;

        StaticDataHttpServerModule StaticMod;


        void AddReadMe(StaticDataHttpServerModule sm)
        {
            if (sm == null)
                return;
            if (Interlocked.CompareExchange(ref ReadMeAdded, 1, 0) != 0)
                return;
            StaticMod = sm;
            var t = ReadMeText;
            var sizes = UserImageSizes;
            foreach (var n in sizes.Keys.OrderBy(x => x))
            {
                var s = sizes[n];
                t +=
                    s <= 0
                    ?
                    String.Concat("- ", n, " ", ImageRoot, "[Guid]/", n, " (Generated SVG)\n")
                    :
                    String.Concat("- ", n, " ", ImageRoot, "[Guid]/", n, " (", s, 'x', s, ")\n");
            }
            sm.AddText(ImageRoot + "ReadMe.txt", "Embedded in " + GetType().Assembly, t, null, null, null, null, false, Lwt, null);
        }

        void RemoveReadMe()
        {
            if (Interlocked.CompareExchange(ref ReadMeAdded, 0, 1) != 1)
                return;
            StaticMod.Remove(ImageRoot + "ReadMe.txt");
        }

        void Manager_OnServiceRemoved(object service, ServiceInfo info)
        {
            var sa = service as AuthorizerBase;
            if (sa != null)
                Auth.RemoveAuth(sa);
            var sm = service as StaticDataHttpServerModule;
            if (sm != null)
                RemoveReadMe();
            var ui = service as IUserImageHandler;
            if (ui != null)
                SetUserImageHandler(null);
            var dui = service as IDefaultUserImageHandler;
            if (dui != null)
                DefaultUserImageHandler = null;
        }

        void Manager_OnServiceAdded(object service, ServiceInfo info)
        {
            var sa = service as AuthorizerBase;
            if (sa != null)
                Auth.AddAuth(sa);
            var sm = service as StaticDataHttpServerModule;
            if (sm != null)
                AddReadMe(sm);
            var ui = service as IUserImageHandler;
            if (ui != null)
                SetUserImageHandler(ui);
            var dui = service as IDefaultUserImageHandler;
            if (dui != null)
                DefaultUserImageHandler = dui;
            if (service is HttpServerBase hs)
                HookDeviceServer(hs);
        }

        readonly String SiteName;
        readonly ServiceManager Manager;
        IUserImageHandler UserImageHandler;
        IDefaultUserImageHandler DefaultUserImageHandler;
        IReadOnlyDictionary<String, int> UserImageSizes;

        /// <summary>
        /// If true, IP addresses are accepted as the domain part of e-mail addresses
        /// </summary>
        public readonly bool AllowEmailIps;

        /// <summary>
        /// If true, generated default user images are opaque
        /// </summary>
        public readonly bool OpaqueUserImage;

        /// <summary>
        /// The authentication manager used by this service
        /// </summary>
        public readonly AuthManager Auth;


        /// <summary>
        /// Validate an email address (throws if invalid)
        /// </summary>
        /// <param name="mail">The address to validate</param>
        /// <returns>True if the email address seems to be valid</returns>
        /// <exception cref="HttpResponseException">400 with the reason (for people) when the address isn't valid: a wrong or half typed address is
        /// a mistake of the input, not a server failure (it was a 500, logged and counted as a failing part on every key typed on a public page).</exception>
        [WebApi]
        public bool ValidateEmailAddress(String mail)
            => ValidateEmailAddress(mail, true);


        /// <summary>
        /// Validate an email address
        /// </summary>
        /// <param name="mail">The address to validate</param>
        /// <param name="exceptions">If true, an invalid address throws a <see cref="HttpResponseException"/> (400, the reason as the message)</param>
        /// <returns>True if the email address seems to be valid</returns>
        public bool ValidateEmailAddress(String mail, bool exceptions)
        {
            //  The common case of the callers that only ask (ex: is a sign in identifier an e-mail address?): no '@' is never an address, answered
            //  without the exception that the validation throws (the same result)
            if (!exceptions && ((mail == null) || (mail.IndexOf('@') < 0)))
                return false;
            try
            {
                switch (StringValidate.Email(mail?.Trim()))
                {
                    case DomainTypes.ComputerName:
                        throw new Exception("NetBIOS computer names are not allowed!");
                    case DomainTypes.IPv4:
                    case DomainTypes.IPv6:
                        if (!AllowEmailIps)
                            throw new Exception("IP-addresses are not allowed!");
                        break;
                }
                return true;
            }
            catch (Exception ex)
            {
                if (exceptions)
                    throw BadInput(ex);
            }
            return false;
        }

        /// <summary>
        /// A validation failure of user input (an e-mail address, a phone number) as a 400 refusal with the reason, never a 500 (S7a N55)
        /// </summary>
        /// <param name="ex">The validation exception</param>
        /// <returns>The exception to throw</returns>
        static Exception BadInput(Exception ex)
            => ex is HttpResponseException ? ex : new HttpResponseException(400, ex.Message);



        /// <summary>
        /// Validate an international phone number
        /// </summary>
        /// <param name="phoneNumber">The international phone number to validate (all non-digits are ignored)</param>
        /// <returns>True if the phone number seems to be valid</returns>
        [WebApi]
        public bool ValidatePhoneNumber(String phoneNumber)
            => ValidatePhoneNumber(ref phoneNumber, true);


        /// <summary>
        /// Validate an international phone number
        /// </summary>
        /// <param name="phoneNumber">The international phone number to validate (all non-digits are ignored)</param>
        /// <returns>True if the phone number seems to be valid</returns>
        public bool ValidatePhoneNumber(ref String phoneNumber)
            => ValidatePhoneNumber(ref phoneNumber, true);

        /// <summary>
        /// Validate an international phone number
        /// </summary>
        /// <param name="phoneNumber">The international phone number to validate (all non-digits are ignored)</param>
        /// <param name="exceptions">If true, exceptions are thrown</param>
        /// <returns>True if the phone number seems to be valid</returns>
        public bool ValidatePhoneNumber(ref String phoneNumber, bool exceptions)
        {
            try
            {
                PhonePrefix.GetValidatedPhoneNumber(out var n, out var c, out var a, out var b, phoneNumber);
                phoneNumber = String.Concat(a, ' ', b);
                return true;
            }
            catch (Exception ex)
            {
                if (exceptions)
                    throw BadInput(ex);
            }
            return false;
        }

        /// <summary>
        /// Get details about an international phone number
        /// </summary>
        /// <param name="phoneNumber">The international phone number to get information about</param>
        /// <returns>Information about the phone number</returns>
        /// <exception cref="HttpResponseException">400 with the reason (for people) when the number isn't valid (yet), ex: "A Sweden phone number must contain at least 9 digits"</exception>
        [WebApi]
        public PhoneNumberInfo GetPhoneNumberInfo(String phoneNumber)
        {
            IReadOnlyList<PhonePrefix> countries;
            String name, isoCountry, prefix, local;
            try
            {
                countries = PhonePrefix.GetValidatedPhoneNumber(out name, out isoCountry, out prefix, out local, phoneNumber);
            }
            catch (Exception ex)
            {
                throw BadInput(ex);
            }
            return new PhoneNumberInfo
            {
                Prefix = prefix,
                Local = local,
                Name = name,
                IsoCountry = isoCountry,
                Prefixes = countries.Select(x => new PhonePrefixInfo
                {
                    Name = x.Name,
                    IsoCountry = x.IsoCountry,
                    CountryCode = x.CountryCode,
                    RegionPrefixes = x.RegionPrefix,
                }).ToArray(),
            };
        }

        /// <summary>
        /// Get details about the phone number prefixes for a partial international phone number
        /// </summary>
        /// <param name="partialPhoneNumber">The partial international phone number to get phone number prefix information about</param>
        /// <returns>Phone number prefix information for the partial international phone number, empty when no prefix matches (yet), ex: "+" or ""</returns>
        [WebApi]
        public PhonePrefixInfo[] GetPhonePrefixInfo(String partialPhoneNumber)
        {
            var countries = PhonePrefix.Identify(partialPhoneNumber);
            //  (no digits, or digits that match no prefix: no matches, not a server failure, S7a N55)
            if (countries == null)
                return [];
            return countries.Select(x => new PhonePrefixInfo
            {
                Name = x.Name,
                IsoCountry = x.IsoCountry,
                CountryCode = x.CountryCode,
                RegionPrefixes = x.RegionPrefix,
            }).ToArray();
        }


        /// <summary>
        /// Get information about the currently logged in user
        /// </summary>
        /// <param name="context">Context, handled internally</param>
        /// <returns>User information</returns>
        [WebApi]
        [WebApiClientCache(10)]
        [WebApiRequestCache(9)]
        public AuthInfo GetUser(HttpServerRequest context)
        {
            var session = context.Session;
            var auth = session.Auth;
            var res = new AuthInfo();
            res.Language = session.Language;
            if (auth == null)
            {
                res.Guid = "none";
                return res;
            }
            res.Guid = auth.Guid.ToHex();
            res.NickName = auth.NickName;
            res.AutoNickName = auth.AutoNickName;
            res.Succeeded = true;
            res.Username = auth.Username;
            res.Domain = auth.Domain;
            res.Tokens = auth.Tokens.ToArray();
            var at = auth.IsApiKey ? 0 : session.ConfirmedTicks;
            if (at != 0)
                res.SessionSeconds = Math.Max(0, Math.Round((DateTime.UtcNow.Ticks - at) / (double)TimeSpan.TicksPerSecond, 1));
            return res;
        }


        /// <inheritdoc />
        public void Dispose()
        {
            var m = Manager;
            m.OnServiceAdded -= Manager_OnServiceAdded;
            m.OnServiceRemoved -= Manager_OnServiceRemoved;
            UnhookDeviceServer();
            m.Unregister(Auth);
            RemoveReadMe();
        }


        #region IHttpServerModule

        //readonly String ImageRoot;
        readonly int ImageRootLen;
        
        /// <inheritdoc />
        public String[] OnlyForPrefixes { get; init; }


        /// <summary>
        /// An optional async handler
        /// </summary>
        public Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> AsyncHandler { get; init; }

        /// <summary>
        /// Remove a user image from the cache, and make the sessions of the user reload the user image resources
        /// </summary>
        /// <param name="userGuid">The guid of the user, null only invalidates the "Current" images and dependencies</param>
        /// <param name="context">The current request</param>
        public void InvalidateUserImageCache(String userGuid, HttpServerRequest context)
        {
            var cr = ImageRoot + "Current/";
            var files = new HashSet<String>(StringComparer.Ordinal)
            {
                cr + "small",
                cr + "large",
            };
            if (userGuid != null)
            {
                var c = UserImageCache;
                foreach (var x in UserImageSizes)
                {
                    files.Add(cr + x.Key);
                    var key = String.Concat(userGuid, '\n', x.Value);
                    c.Remove(key);
                }
            }
            foreach (var x in UserImageDependencies.Keys)
                files.Add(x);
            var ss = context.Server;
            ss.InvalidateUserSessionCaches(userGuid, x =>
            {
                if (!files.Contains(x.SplitFirst('?')))
                    return false;
                Manager.AddMessage(MessageLevels.Info, $"Reloading {x.ToQuoted()}");
                return true;
            });
            ss.OnUserFilesChanged(userGuid, files.ToArray());
        }


        readonly SemiFrozenDictionary<String, int> UserImageDependencies = new SemiFrozenDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// Add a resource that depends on the user image (forces reloading etc)
        /// </summary>
        /// <param name="url">The url of the resource, relative from the site root, ex: "Data/Cards/MemberCard.svg"</param>
        /// <returns>True if the resource was added</returns>
        public bool AddUserImageDependency(String url)
            => UserImageDependencies.TryAdd(url, 0);

        /// <summary>
        /// Remove a resource from the user image dependencies
        /// </summary>
        /// <param name="url">The url of the resource, as given to <see cref="AddUserImageDependency"/></param>
        /// <returns>True if the resource was removed</returns>
        public bool RemoveUserImageDependency(String url)
            => UserImageDependencies.TryRemove(url, out var x);


        /// <summary>
        /// Remove the user image of the logged in user of the request from the cache
        /// </summary>
        /// <param name="context">The current request</param>
        public void InvalidateUserImageCache(HttpServerRequest context)
            => InvalidateUserImageCache(context.Session.Auth?.Guid, context);

        /// <summary>
        /// Determine if the request can be handled by this module
        /// </summary>
        /// <param name="context">The incoming request</param>
        /// <returns>A handler for the request or null if it can't be handled by this module</returns>
        async ValueTask<IHttpRequestHandler> GetAsyncHandler(HttpServerRequest context)
        {
            var local = context.LocalUrl;
            local = local.Substring(ImageRootLen);
            var next = local.IndexOf('/');
            if (next < 0)
                return null;
            var fname = local.Substring(next + 1);
            if (!UserImageSizes.TryGetValue(fname, out var size))
                return null;
            var cache = UserImageCache;
            var guid = local.Substring(0, next);
            bool isCurent = guid.FastEquals("Current");
            String key = null;
            if (isCurent)
            {
                guid = context.Session?.Auth?.Guid;
                key = String.Concat(guid, '\n', size);
            }
            else
            {
                //  Not signed in: the same image for every guid (the url tells nothing: which accounts exist, their initials or photos)
                if (!PublicUserImages && (context.Session?.Auth == null))
                    return await context.Server.InternalRedirect(this, context, context.Prefix + AnonymousUserImage).ConfigureAwait(false);
                try
                {
                    guid = guid.ToStringFromHex();
                    key = String.Concat(guid, '\n', size);
                }
                catch
                {
                    guid = null;
                }
            }
            if (guid != null)
            {
                var h = await cache.GetOrUpdateValueAsync(key, async __guid =>
                {
                    var img = UserImageHandler;
                    if (img != null)
                    {
                        var r = await img.Get(guid, size).ConfigureAwait(false);
                        if (r != null)
                            return r;
                    }
                    var def = DefaultUserImageHandler;
                    if (def != null)
                    {
                        var r = await def.Get(guid, size).ConfigureAwait(false);
                        if (r != null)
                            return r;
                    }
                    var dr = await DefaultImages.GetOrUpdateAsync(guid, GetDefaultImageFunc ??= GetDefaultImage).ConfigureAwait(false);
                    //  An unknown guid looks like an account without an image (made up initials), else the answer tells which accounts exist
                    return dr ?? GenSvgImage(FakeImageName(guid), guid);
                }).ConfigureAwait(false);
                if (h != null)
                {
                    //context.ClientCacheDuration = 30;
                    //context.RequestCacheDuration = 25;
                    return h;
                }
            }
            return await context.Server.InternalRedirect(this, context, context.Prefix + "auth/icons/user_not_found.svg").ConfigureAwait(false);
        }



        readonly FastMemCache<String, IHttpRequestHandler> UserImageCache = new (TimeSpan.FromSeconds(30), StringComparer.Ordinal);

        /// <inheritdoc />
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null)
        {
            if (root == null)
            {
                foreach (var x in UserImageSizes)
                    yield return new HttpServerEndPoint(ImageRoot + "Current/" + x.Key, "GET", 0, 0, null, null, null, HttpServerEndpointTypes.File, "Dynamic content", null, HttpServerTools.StartedTime, HttpServerTools.StartedETag, "image/*", null);
            }else
            {
                if (root.FastStartsWith(ImageRoot))
                {
                    var rest = root.Substring(ImageRootLen);
                    if (rest.Length == 0)
                    {
                        yield return new HttpServerEndPoint(ImageRoot + "Current", "Implicit folder", HttpServerTools.StartedTime, HttpServerTools.StartedETag);
                    }
                    else
                    {
                        if (rest.FastEquals("Current/"))
                        {
                            foreach (var x in UserImageSizes)
                                yield return new HttpServerEndPoint(ImageRoot + "Current/" + x.Key, "GET", 0, 0, null, null, null, HttpServerEndpointTypes.File, "Dynamic content", null, HttpServerTools.StartedTime, HttpServerTools.StartedETag, "image/*", null);
                        }
                    }
                }
            }
        }

        #endregion//IHttpServerModule

        static readonly HttpCompressionPriority SvgCompression = HttpCompressionPriority.GetSupportedEncoders();


        static readonly ICompType Comp = CompManager.GetFromHttp("br");

        /// <summary>
        /// Generate a default (SVG) user icon
        /// </summary>
        /// <param name="name">The name to show</param>
        /// <param name="guid">The guid of the user (used together with the name to select the look)</param>
        /// <returns>A handler serving the compressed SVG</returns>
        public StaticMemoryHttpRequestHandler GenSvgImage(String name, String guid)
        {
            var svgS = new SvgScene(256, 256);
            var hash = (int)QuickHash.Hash(name + guid);
            //svgS.AddFavIcon(name, null, null, hash, OpaqueUserImage);
            svgS.AddUserIcon(name, null, hash, OpaqueUserImage);
            var svgText = svgS.ToSvg();
            var enc = Encoding.UTF8;
            var svgData = enc.GetBytes(svgText);
            var cmp = Comp;
            var svgMem = cmp.GetCompressed(svgData.AsSpan(), CompEncoderLevels.Best);
            var svgHandler = new StaticMemoryHttpRequestHandler("icon.svg", "Generated", svgMem, MimeTypeMap.Svg, SvgCompression, 30, 15, Lwt, null, cmp);
            return svgHandler;
        }

        /// <summary>
        /// <see cref="GetDefaultImage"/> as a delegate, made once (a method group is a new delegate per call, it's used per user image request)
        /// </summary>
        Func<String, Task<StaticMemoryHttpRequestHandler>> GetDefaultImageFunc;

        async Task<StaticMemoryHttpRequestHandler> GetDefaultImage(String userGuid)
        {
            var ui = await Auth.FindUserFromGuid(userGuid).ConfigureAwait(false);
            if (ui == null)
                return null;
            var name = ui.NickName ?? ui.Username ?? ui.Email ?? ui.Guid;
            return GenSvgImage(name, ui.Guid);
        }

        readonly FastMemCache<String, StaticMemoryHttpRequestHandler> DefaultImages = new (TimeSpan.FromMinutes(5), StringComparer.Ordinal);

        /// <summary>
        /// The image every guid gets for a visitor that isn't signed in (unless <see cref="AuthManagerServiceParams.PublicUserImages"/>)
        /// </summary>
        internal const String AnonymousUserImage = "auth/icons/user_not_found.svg";

        /// <summary>
        /// If true visitors that aren't signed in get the user images, see <see cref="AuthManagerServiceParams.PublicUserImages"/>
        /// </summary>
        readonly bool PublicUserImages;

        /// <summary>
        /// The made up name of the image of an unknown guid: one or two capital initials from a keyed hash of the guid (stable, nobody can compute it,
        /// so it can't be told from the initials of a real account)
        /// </summary>
        /// <param name="guid">The (unknown) user guid</param>
        /// <returns>The name, ex: "K" or "M T"</returns>
        internal static String FakeImageName(String guid)
        {
            var h = AuthManager.FakeAnswerHash("image", guid ?? "");
            var a = (Char)('A' + (h[0] % 26));
            if ((h[2] & 3) == 0)
                return a.ToString();
            var b = (Char)('A' + (h[1] % 26));
            return String.Concat(a, ' ', b);
        }

        /// <summary>
        /// Try to login a user using a one time use token, typically used when integrating some other page.
        /// </summary>
        /// <param name="oneTimeToken">A one time use token, must have the format "AuthorizerName@onetimerandomtoken"</param>
        /// <param name="context">Context, handled internally</param>
        /// <returns>User information</returns>
        [WebApi]
        [WebApiAudit(AuthTools.AuditGroup)]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_TokenAuth))]
        //  The same limits as the "auth/redirect" end point (the other one time token sign in): 300 per minute for the process, 20 per minute per address
        [WebApiServiceRateLimit(300, 60, 20, 5)]
        [WebApiIpRateLimit(20, 60, 10, 10)]
        public async Task<AuthInfo> TokenAuth(String oneTimeToken, HttpServerRequest context)
        {
            var s = context?.Session;
            if (s == null)
                return AuthInfo.Failed;
            if (s.Auth != null)
                return AuthInfo.Failed;
            var am = this.Auth;
            var auth = await am.TokenAuth(oneTimeToken).ConfigureAwait(false);
            await TaskExt.RandomDelay().ConfigureAwait(false);
            if (auth == null)
                return AuthInfo.Failed;
            s.SetAuth(auth);
            await context.Server.RunOnLogin(s, context).ConfigureAwait(false);
            s.InvalidateCache();
            return GetUser(context);
        }

        static Object AuditInputFilter_TokenAuth(long id, HttpServerRequest request, Object obj)
            => (obj as String).SecureStart(8);

    }

}
