using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Auth
{

    /// <summary>
    /// Validates users across any number of <see cref="AuthorizerBase"/> instances (asked in the order they were added), and caches successful HTTP Authorization header results.
    /// </summary>
    /// <remarks>
    /// Typically created by the AuthManagerService and used by the HTTP server for every request with an Authorization header, and for login requests.
    /// Cached header results expire after <see cref="AuthManagerParams.CacheDuration"/> seconds, at most <see cref="AuthManagerParams.MaxCachedHeaders"/> results are cached,
    /// and they are re-validated earlier when the owning authorizer's <see cref="AuthorizerBase.ChangeCounter"/> changes.
    /// Thread safe.
    /// </remarks>
    public sealed class AuthManager : IDisposable
    {

        /// <inheritdoc/>
        public override string ToString() => "Realm: " + Realm.ToQuoted();

        /// <summary>
        /// Create an auth manager.
        /// </summary>
        /// <param name="p">Parameters, null uses the defaults.</param>
        /// <param name="authorizers">The initial authorizers, in priority order (an instance that is passed more than once is only added once).</param>
        /// <exception cref="ArgumentException">Two different authorizers have the same <see cref="AuthorizerBase.GuidPrefix"/>.</exception>
        public AuthManager(AuthManagerParams p, params AuthorizerBase[] authorizers)
        {
            var a = Auths;
            var gp = GuidPrefixMap;
            foreach (var x in authorizers)
            {
                if (!a.TryAdd(x, Interlocked.Increment(ref AuthIndex)))
                    continue;
                if (!gp.TryAdd(x.GuidPrefix, x))
                    throw new ArgumentException("Authorizers must have unique guid prefixes, " + x.GuidPrefix.ToQuoted() + " is used by more than one authorizer", nameof(authorizers));
            }
            p = p ?? new AuthManagerParams();
            Realm = p.Realm ?? EnvInfo.AppAssemblyName;
            var cacheMs = Math.Max(1, p.CacheDuration) * 1000;
            CacheDurationMs = cacheMs;
            MaxCachedHeaders = p.MaxCachedHeaders;
            HttpCacheLookup = HttpCache.GetAlternateLookup<ReadOnlySpan<Byte>>();
            UpdateCommonPolicy();
            RetryAuth = new PeriodicTask(PruneCache, cacheMs);
        }


        /// <summary>
        /// Get information about a user (from it's guid).
        /// The authorizer is selected using the guid prefix (the text before the first ':').
        /// </summary>
        /// <param name="userGuid">The user guid, ex: "SI:abc..."</param>
        /// <returns>The user information or null if the guid is unknown</returns>
        public Task<AuthorizationInfo> FindUserFromGuid(String userGuid)
        {
            var t = userGuid.IndexOf(':');
            if (t < 0)
                return TaskExt<AuthorizationInfo>.NullTask;
            //  The prefix is looked up with a span (no substring)
            if (!GuidPrefixMap.TryGetValueSpan(userGuid.AsSpan(0, t), out var auth))
                return TaskExt<AuthorizationInfo>.NullTask;
            return auth.FindUserFromGuid(userGuid);
        }


        /// <summary>
        /// Get information about a user, asking all authorizers in order.
        /// </summary>
        /// <param name="userName">Name of the user</param>
        /// <returns>The user information from the first authorizer that knows the user, or null</returns>
        public async Task<AuthorizationInfo> FindUser(String userName)
        {
            foreach (var author in OrderdAuths)
            {
                var u = await author.FindUser(userName).ConfigureAwait(false);
                if (u != null)
                    return u;
            }
            return null;
        }

        static readonly Tuple<Authorization, bool> NoAuthBasic = Tuple.Create((Authorization)null, true);
        static readonly Tuple<Authorization, bool> NoAuth = Tuple.Create((Authorization)null, false);

        /// <summary>
        /// Get authorization from the Authorization HTTP header.
        /// Supports the "Basic" (user:password, UTF8 + base64 encoded) and "Bearer" / "*key" (token) schemes (scheme names are case insensitive).
        /// Basic credentials are first validated by the authorizer that knows the user (the one that returns a salt), then by all authorizers in order (using the same hash).
        /// Successful results are cached for <see cref="AuthManagerParams.CacheDuration"/> seconds (keyed by a SHA256 hash of the header value),
        /// failures are never cached (so unauthenticated requests can't grow the cache).
        /// </summary>
        /// <param name="authHeaderString">The Authorization header of the http request</param>
        /// <returns>Item1 is the authorization for the given user, null means unknown user, invalid password / token,
        /// an unsupported scheme, malformed basic credentials or a header longer than <see cref="MaxAuthHeaderLength"/> chars.
        /// Item2 is true if the basic scheme was used (so the caller can request basic credentials again).</returns>
        /// <exception cref="ArgumentNullException"><paramref name="authHeaderString"/> is null (DEBUG builds only).</exception>
        public Task<Tuple<Authorization, bool>> Http(String authHeaderString)
        {
            //  A null header fails in HttpAsync (the same exception, in the returned task)
            if (authHeaderString == null)
                return HttpAsync(null, null);
            var s = authHeaderString.Trim();
            //  A cache hit returns the completed task of the entry (no allocation)
            Byte[] cacheKey = null;
            if ((s.Length <= MaxAuthHeaderLength) && (MaxCachedHeaders > 0))
            {
                var cached = GetCached(s, out cacheKey);
                if (cached != null)
                    return cached.Result;
            }
            return HttpAsync(s, cacheKey);
        }

        /// <summary>
        /// The part of <see cref="Http"/> after the cache lookup
        /// </summary>
        /// <param name="s">The trimmed header value</param>
        /// <param name="cacheKey">The cache key, null if the cache is disabled or the header is too long</param>
        async Task<Tuple<Authorization, bool>> HttpAsync(String s, Byte[] cacheKey)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(s, "authHeaderString");
#endif//DEBUG
            //  The token is only allocated if it's needed (not for cached results)
            var isBasic = ParseScheme(s, out var isBearer, out var tokenStart);
            var fail = isBasic ? NoAuthBasic : NoAuth;
            if (s.Length > MaxAuthHeaderLength)
                return fail;
            var maxCached = MaxCachedHeaders;
            Authorization aa = null;
            var p = (isBasic || isBearer) ? GetToken(s, tokenStart) : null;
            if (isBasic)
            {
                //  Handling basic auth
                if (String.IsNullOrEmpty(p))
                    return fail;
                String userPwd;
                try
                {
                    userPwd = Encoding.UTF8.GetString(Convert.FromBase64String(p));
                }
                catch (FormatException)
                {
                    return fail;
                }
                var sp = userPwd.IndexOf(':');
                if (sp > 0)
                {
                    var username = userPwd.Substring(0, sp);
                    var t = await GetAuthorizerAndSalt(username).ConfigureAwait(false);
                    var a = t.Item1;
                    var hash = AuthTools.ComputeHash(userPwd.Substring(sp + 1), t.Item2);
                    if (a != null)
                        aa = await a.BasicAuth(username, hash).ConfigureAwait(false);
                    if (aa == null)
                        aa = await BasicAuth(username, hash).ConfigureAwait(false);
                }
            }
            else if (isBearer)
            {
                //  Handling Bearer auth
                aa = await BearerAuth(p).ConfigureAwait(false);
            }
            //  Failures are never cached
            if (aa == null)
            {
                if (cacheKey != null)
                    HttpCache.TryRemove(cacheKey, out _);
                return fail;
            }
            var auth = Tuple.Create(aa, isBasic);
            //  Cache the result (a refresh of an existing entry is always allowed, new entries only while below the limit)
            if (cacheKey != null)
            {
                var entry = new HttpCacheEntry(auth, Environment.TickCount64 + CacheDurationMs);
                var cache = HttpCache;
                if (cache.TryGetValue(cacheKey, out _) || (cache.Count < maxCached))
                    cache[cacheKey] = entry;
            }
            return auth;
        }

        /// <summary>
        /// Get a valid cached result for a (trimmed) header value.
        /// The SHA256 key is computed on the stack and looked up by span, so a cache hit doesn't allocate.
        /// </summary>
        /// <param name="s">The trimmed header value</param>
        /// <param name="cacheKey">The cache key: the stored key if there is an entry (valid or not), else a new array</param>
        /// <returns>The cache entry, null if there is no valid entry</returns>
        HttpCacheEntry GetCached(String s, out Byte[] cacheKey)
        {
            Span<Byte> hash = stackalloc Byte[SHA256.HashSizeInBytes];
            SHA256.HashData(MemoryMarshal.AsBytes(s.AsSpan()), hash);
            if (HttpCacheLookup.TryGetValue(hash, out cacheKey, out var e))
            {
                if (e.ExpiresAt > Environment.TickCount64)
                {
                    var c = e.Auth.Item1;
                    if (c.Cc == c.Auth.ChangeCounter)
                        return e;
                }
                return null;
            }
            cacheKey = hash.ToArray();
            return null;
        }

        /// <summary>
        /// Get the auth scheme of a (trimmed) header value, same as s.SplitFirst(' ', out var token, false, true) without any allocations.
        /// Auth schemes are case insensitive (RFC 9110).
        /// </summary>
        /// <param name="s">The trimmed header value</param>
        /// <param name="isBearer">True if the scheme is "Bearer" or "*key" (and not "Basic")</param>
        /// <param name="tokenStart">The start of the token (after the first space and any white space following it), or -1 if there is no space (no token)</param>
        /// <returns>True if the scheme is "Basic"</returns>
        static bool ParseScheme(String s, out bool isBearer, out int tokenStart)
        {
            var sp = s.IndexOf(' ');
            var schemeEnd = s.Length;
            tokenStart = -1;
            if (sp >= 0)
            {
                var rs = sp + 1;
                var l = s.Length;
                while ((rs < l) && Char.IsWhiteSpace(s[rs]))
                    ++rs;
                tokenStart = rs;
                schemeEnd = sp;
                while ((schemeEnd > 0) && Char.IsWhiteSpace(s[schemeEnd - 1]))
                    --schemeEnd;
            }
            var scheme = s.AsSpan(0, schemeEnd);
            var isBasic = scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase);
            isBearer = !isBasic && (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || scheme.Equals("*key", StringComparison.OrdinalIgnoreCase));
            return isBasic;
        }

        /// <summary>
        /// Get the token found by <see cref="ParseScheme"/> (same as the right part of SplitFirst)
        /// </summary>
        /// <param name="s">The trimmed header value</param>
        /// <param name="tokenStart">The start of the token, -1 if there is no token</param>
        /// <returns>The token, null if there was no space, empty if there is nothing after the space</returns>
        static String GetToken(String s, int tokenStart)
            => tokenStart < 0 ? null : (tokenStart < s.Length ? s.Substring(tokenStart) : String.Empty);

        /// <summary>
        /// Authorization headers longer than this (in chars) are rejected without any processing.
        /// </summary>
        public const int MaxAuthHeaderLength = 8192;

        /// <summary>
        /// A cached Authorization header result
        /// </summary>
        /// <param name="Auth">The successful result</param>
        /// <param name="ExpiresAt">When the entry expires (<see cref="Environment.TickCount64"/>)</param>
        sealed record HttpCacheEntry(Tuple<Authorization, bool> Auth, long ExpiresAt)
        {
            /// <summary>
            /// A completed task with the result (returned by cache hits, so they don't allocate)
            /// </summary>
            public readonly Task<Tuple<Authorization, bool>> Result = Task.FromResult(Auth);
        }



        /// <summary>
        /// The user name as used by the fake answers: trimmed and lower cased, as the authorizers look users up
        /// (else "Bob" and "bob", or "bob" and " bob", got different fake answers while a real user gets the same answer, telling them apart).
        /// </summary>
        /// <param name="username">The user name</param>
        /// <returns>The normalized name</returns>
        static String FakeName(String username) => (username ?? "").Trim().FastToLower();

        /// <summary>
        /// Get the authorizer that an unknown user is made to look like (its salt format, SCRAM parameters and password policy are used in the fake answers).
        /// The choice is deterministic per user name and application: an HMAC of the normalized user name (<see cref="FakeName(string)"/>) keyed with <see cref="FakeSaltKey"/>, the last 3 bytes
        /// as an integer, modulo the number of authorizers that have password users (<see cref="AuthorizerBase.HasPasswordLogins"/>; all authorizers if none has).
        /// Repeated questions get the same answer, and nobody can compute which authorizer an unknown
        /// user maps to (answers from one fixed authorizer would reveal the users of the other authorizers).
        /// </summary>
        /// <param name="username">The user name</param>
        /// <returns>The authorizer, null if there are no authorizers</returns>
        AuthorizerBase GetFakeAuthorizer(String username)
        {
            //  Only the authorizers with password users (a token only authorizer would give an answer that no real user gets)
            var a = PasswordAuths;
            if ((a == null) || (a.Length <= 0))
                a = OrderdAuths;
            if ((a == null) || (a.Length <= 0))
                return null;
            if (a.Length == 1)
                return a[0];
            var h = HMACSHA256.HashData(FakeSaltKey, Encoding.UTF8.GetBytes("auth|" + FakeName(username)));
            var l = h.Length;
            var v = (h[l - 3] << 16) | (h[l - 2] << 8) | h[l - 1];
            return a[v % a.Length];
        }

        /// <summary>
        /// Get a deterministic fake salt for an unknown user, in the format of the authorizer the user maps to (see <see cref="GetFakeAuthorizer(string)"/>).
        /// For a <see cref="SimpleAuthorizer"/> the salt is computed the same way as for a known user,
        /// else a 24 char salt is returned (the format used by random salts, <see cref="AuthTools.GetRandomSalt"/>), keyed with
        /// <see cref="FakeSaltKey"/> so that nobody can compute it (an unkeyed hash of the user name told who has an account: a salt that
        /// differs from the computed one is a real one). The key is persisted (see <see cref="FakeSaltKey"/>), so the fake salt is stable across restarts.
        /// </summary>
        /// <param name="username">The user name</param>
        /// <param name="fake">The authorizer the user maps to</param>
        /// <returns>A fake salt</returns>
        static String GetFakeSalt(String username, AuthorizerBase fake)
        {
            //  A different salt format would reveal what users exist
            if (fake is SimpleAuthorizer sa)
                return AuthTools.ComputeSimpleSalt(username ?? "", sa.AppHashString);
            return Convert.ToBase64String(HMACSHA256.HashData(FakeSaltKey, MemoryMarshal.Cast<Char, Byte>(FakeName(username).AsSpan())), 0, 18);
        }

        /// <summary>
        /// Get fake SCRAM parameters for an unknown user (same shape as a real answer), null if the authorizer the user maps to doesn't support SCRAM.
        /// The salt is keyed with <see cref="FakeSaltKey"/> (stable, nobody can compute it), the iteration count and binding are the defaults of that authorizer.
        /// </summary>
        /// <param name="username">The user name</param>
        /// <param name="fake">The authorizer the user maps to (see <see cref="GetFakeAuthorizer(string)"/>)</param>
        /// <returns>Fake SCRAM parameters or null</returns>
        static ScramInfo GetFakeScram(String username, AuthorizerBase fake)
        {
            var d = fake?.ScramDefaults;
            if (d == null)
                return null;
            var h = HMACSHA256.HashData(FakeSaltKey, Encoding.UTF8.GetBytes("scram|" + FakeName(username)));
            return new ScramInfo
            {
                Salt = Convert.ToBase64String(h, 0, ScramTools.SaltSize),
                Iterations = d.Iterations,
                Binding = d.Binding,
            };
        }

        /// <summary>
        /// The secret key of the fake salts, stored in <see cref="KeyValueStore.AllApp"/> so that fake salts are stable across restarts
        /// (real ones are, a salt that changes after a restart would reveal an unknown user).
        /// Falls back to a random key per process if it can't be stored.
        /// </summary>
        static readonly byte[] FakeSaltKey = GetFakeSaltKey();

        /// <summary>
        /// A keyed hash for the made up answers of other services about unknown users (ex: the user image of an unknown guid): stable across restarts
        /// and nobody can compute it (the same persisted key as the fake salts, see <see cref="FakeSaltKey"/>, with a separate input domain).
        /// </summary>
        /// <param name="purpose">What the hash is for (separates the uses), ex: "image"</param>
        /// <param name="value">The value, ex: a user guid</param>
        /// <returns>32 bytes</returns>
        public static byte[] FakeAnswerHash(String purpose, String value)
            => HMACSHA256.HashData(FakeSaltKey, Encoding.UTF8.GetBytes(String.Concat("answer|", purpose, "|", value)));

        static Byte[] GetFakeSaltKey()
        {
            const String key = "AuthManager.FakeSaltKey";
            try
            {
                var s = KeyValueStore.AllApp.TryGet<String>(key);
                if (!String.IsNullOrEmpty(s))
                {
                    var b = Convert.FromBase64String(s);
                    if (b.Length == 32)
                        return b;
                }
                var n = RandomNumberGenerator.GetBytes(32);
                KeyValueStore.AllApp.Set(key, Convert.ToBase64String(n));
                return n;
            }
            catch
            {
                return RandomNumberGenerator.GetBytes(32);
            }
        }


        /// <summary>
        /// Get the salt and the SCRAM parameters for a user (from the first authorizer that knows the user).
        /// For unknown users a deterministic fake salt (and fake SCRAM parameters if any authorizer supports SCRAM) is returned, and a random delay is always added, to make user enumeration harder.
        /// </summary>
        /// <param name="username">The user name to auth</param>
        /// <param name="only">If non-null, only this authorizer is asked, and an unknown user gets fake parameters shaped like a user of this authorizer
        /// (a signed in caller can't use it to tell what users of its own authorizer exist)</param>
        /// <returns>The salt and the SCRAM parameters (null if the user must use the legacy login)</returns>
        public async Task<Tuple<String, ScramInfo>> GetLoginParams(String username, AuthorizerBase only = null)
        {
            String salt = null;
            ScramInfo scram = null;
            foreach (var author in (only == null ? OrderdAuths : [only]))
            {
                salt = await author.GetSaltAsync(username).ConfigureAwait(false);
                if (salt != null)
                {
                    scram = await author.GetScramInfoAsync(username).ConfigureAwait(false);
                    break;
                }
            }
            if (salt == null)
            {
                var fake = only ?? GetFakeAuthorizer(username);
                salt = GetFakeSalt(username, fake);
                scram = GetFakeScram(username, fake);
            }
            await TaskExt.RandomDelay().ConfigureAwait(false);
            return Tuple.Create(salt, scram);
        }

        /// <summary>
        /// Get authorization from a SCRAM proof (the secure login method), asking all authorizers in order.
        /// </summary>
        /// <param name="username">The user name (as used when the one time pad was created)</param>
        /// <param name="oneTimePad">The one time pad (must already be validated and consumed by the caller)</param>
        /// <param name="clientNonce">The client nonce</param>
        /// <param name="clientProof">The base64 encoded client proof</param>
        /// <returns>The authorization or null</returns>
        public async Task<Authorization> ScramAuth(String username, String oneTimePad, String clientNonce, String clientProof)
        {
            var proof = ScramProof.TryCreate(username, oneTimePad, clientNonce, clientProof);
            if (proof == null)
                return null;
            foreach (var author in OrderdAuths)
            {
                var auth = await author.ScramAuth(proof).ConfigureAwait(false);
                if (auth != null)
                {
#if DEBUG
                    if (auth.Auth != author)
                        throw new Exception("Invalid auth!");
#endif//DEBUG
                    return auth;
                }
            }
            return null;
        }


        /// <summary>
        /// Get the salt for a user (from the first authorizer that knows the user).
        /// For unknown users a deterministic fake salt is returned, and a random delay is always added, to make user enumeration harder.
        /// </summary>
        /// <param name="username">The user name to auth</param>
        /// <returns>The salt string required to compute the password hash</returns>
        public async Task<String> GetSalt(String username)
        {
            String salt = null;
            foreach (var author in OrderdAuths)
            {
                salt = await author.GetSaltAsync(username).ConfigureAwait(false);
                if (salt != null)
                    break;
            }
            if (salt == null)
                salt = GetFakeSalt(username, GetFakeAuthorizer(username));
            await TaskExt.RandomDelay().ConfigureAwait(false);
            return salt;
        }


        /// <summary>
        /// Get the salt for a user and the authorizer that knows the user.
        /// For unknown users a deterministic fake salt is returned, and a random delay is always added, to make user enumeration harder.
        /// </summary>
        /// <param name="username">The user name to auth</param>
        /// <returns>The authorizer (null if no authorizer knows the user) and the salt string required to compute the password hash</returns>
        public async Task<Tuple<AuthorizerBase, String>> GetAuthorizerAndSalt(String username)
        {
            String salt = null;
            AuthorizerBase a = null;
            foreach (var author in OrderdAuths)
            {
                salt = await author.GetSaltAsync(username).ConfigureAwait(false);
                if (salt != null)
                {
                    a = author;
                    break;
                }
            }
            if (salt == null)
                salt = GetFakeSalt(username, GetFakeAuthorizer(username));
            await TaskExt.RandomDelay().ConfigureAwait(false);
            return Tuple.Create(a, salt);
        }


        /// <summary>
        /// Get authorization from a username and a one time password hash (the secure login method, prevents replay attacks), asking all authorizers in order.
        /// </summary>
        /// <param name="username">The user name to auth</param>
        /// <param name="hash">The base64 encoded one time hash, should be: 
        /// serverHash = Convert.ToBase64(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join('|', password, userSalt))));
        /// hash = Convert.ToBase64(SHA256.HashData(Encoding.UTF8.GetBytes(String.Join('|', serverHash, oneTimePad))));
        /// </param>
        /// <param name="oneTimePad">The one time pad used</param>
        /// <returns>The authorization information for the given user, null means unknown user or invalid password</returns>
        /// <exception cref="FormatException"><paramref name="hash"/> isn't valid base64.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="hash"/> is null.</exception>
        /// <remarks>The pad isn't validated here, the caller must make sure that it was issued by the server and is only used once (ex: the login service consumes it).</remarks>
        public Task<Authorization> UserHash(String username, String hash, String oneTimePad) => GetAuth(username, Convert.FromBase64String(hash), oneTimePad);

 
        /// <summary>
        /// The realm, used in the "WWW-Authenticate" response header for basic auth.
        /// Defaults to the entry assembly name if not set in the parameters.
        /// </summary>
        public readonly String Realm = "SysWeaver";


        /// <summary>
        /// Stop the periodic cache pruning.
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref RetryAuth, null)?.Dispose();
        }

        async Task<Authorization> BasicAuth(String username, Byte[] hash)
        {
            foreach (var author in OrderdAuths)
            {
                var auth = await author.BasicAuth(username, hash).ConfigureAwait(false);
                if (auth != null)
                {
#if DEBUG
                    if (auth.Auth != author)
                        throw new Exception("Invalid auth!");
#endif//DEBUG
                    return auth;
                }
            }
            return null;
        }

        async Task<Authorization> BearerAuth(String token)
        {
            foreach (var author in OrderdAuths)
            {
                var auth = await author.BearerAuth(token).ConfigureAwait(false);
                if (auth != null)
                {
#if DEBUG
                    if (auth.Auth != author)
                        throw new Exception("Invalid auth!");
#endif//DEBUG
                    return auth;
                }
            }
            return null;
        }

        /// <summary>
        /// Get authorization from a one time token (typically issued by some other site), asking all authorizers in order.
        /// </summary>
        /// <param name="oneTimeToken">The token</param>
        /// <returns>The authorization, or null if the token is null, empty or not accepted by any authorizer</returns>
        public async Task<Authorization> TokenAuth(String oneTimeToken)
        {
            if (String.IsNullOrEmpty(oneTimeToken))
                return null;
            foreach (var author in OrderdAuths)
            {
                var auth = await author.TokenAuth(oneTimeToken).ConfigureAwait(false);
                if (auth != null)
                {
#if DEBUG
                    if (auth.Auth != author)
                        throw new Exception("Invalid auth!");
#endif//DEBUG
                    return auth;
                }
            }
            return null;
        }


        async Task<Authorization> GetAuth(String username, Byte[] hash, String oneTimePad)
        {
            foreach (var author in OrderdAuths)
            {
                var auth = await author.SecureAuth(username, hash, oneTimePad).ConfigureAwait(false);
                if (auth != null)
                {
#if DEBUG
                    if (auth.Auth != author)
                        throw new Exception("Invalid auth!");
#endif//DEBUG
                    return auth;
                }
            }
            return null;
        }

        /// <summary>
        /// Remove cached Authorization header results that have expired or belong to an authorizer that has been removed.
        /// </summary>
        /// <returns>Always true (keeps the periodic task running)</returns>
        bool PruneCache()
        {
            var cache = HttpCache;
            if (cache.Count <= 0)
                return true;
            var now = Environment.TickCount64;
            var auths = Auths;
            foreach (var x in cache)
            {
                var v = x.Value;
                //  Only removed if the entry wasn't refreshed by another thread (atomic compare)
                if ((v.ExpiresAt <= now) || !auths.ContainsKey(v.Auth.Item1.Auth))
                    cache.Remove(x);
            }
            return true;
        }

        PeriodicTask RetryAuth;


        /// <summary>
        /// Add an authorizer (last in priority order).
        /// </summary>
        /// <param name="auth">The authorizer to add</param>
        /// <returns>True if added, false if it was already added</returns>
        /// <exception cref="ArgumentException">Another authorizer have the same <see cref="AuthorizerBase.GuidPrefix"/> (the authorizer is not added).</exception>
        public bool AddAuth(AuthorizerBase auth)
        {
            if (!Auths.TryAdd(auth, Interlocked.Increment(ref AuthIndex)))
                return false;
            if (!GuidPrefixMap.TryAdd(auth.GuidPrefix, auth))
            {
                Auths.TryRemove(auth, out _);
                throw new ArgumentException("Authorizers must have unique guid prefixes, " + auth.GuidPrefix.ToQuoted() + " is already used", nameof(auth));
            }
            UpdateCommonPolicy();
            return true;
        }

        /// <summary>
        /// Remove an authorizer.
        /// Cached Authorization header results of the authorizer are removed too.
        /// </summary>
        /// <param name="auth">The authorizer to remove</param>
        /// <returns>True if removed, false if it wasn't added</returns>
        public bool RemoveAuth(AuthorizerBase auth)
        {
            if (!Auths.TryRemove(auth, out var _))
                return false;
            GuidPrefixMap.TryRemove(auth.GuidPrefix, out var _);
            UpdateCommonPolicy();
            PruneCache();
            return true;
        }

        void UpdateCommonPolicy()
        {
            var a = Auths;
            lock (a)
            {
                OrderdAuths = a.OrderBy(x => x.Value).Select(x => x.Key).ToArray();
                PasswordAuths = OrderdAuths.Where(x => x.HasPasswordLogins).ToArray();
                Interlocked.Exchange(ref InternalCommonPasswordPolicy, PasswordPolicyExt.Min(a.Select(x => x.Key.PasswordPolicy)));
            }
        }

        /// <summary>
        /// All authorizers, in priority order
        /// </summary>
        public IEnumerable<AuthorizerBase> Authorizers => OrderdAuths;

        long AuthIndex;

        AuthorizerBase[] OrderdAuths;

        /// <summary>
        /// The authorizers with password users (<see cref="AuthorizerBase.HasPasswordLogins"/>), in priority order
        /// </summary>
        AuthorizerBase[] PasswordAuths;

        /// <summary>
        /// True if an authorizer with password users doesn't support SCRAM (<see cref="AuthorizerBase.ScramDefaults"/> is null): its users sign in with the
        /// legacy one time hash. When false the sign in page refuses a salt answer without SCRAM (an active man in the middle that strips the SCRAM fields
        /// would get a proof that is cheap to crack), see auth/Auth.js.
        /// </summary>
        public bool LegacyLogins
        {
            get
            {
                var a = PasswordAuths;
                if (a == null)
                    return false;
                foreach (var x in a)
                    if (x.ScramDefaults == null)
                        return true;
                return false;
            }
        }

        readonly ConcurrentDictionary<AuthorizerBase, long> Auths = new ConcurrentDictionary<AuthorizerBase, long>();

        readonly ConcurrentDictionary<String, AuthorizerBase> GuidPrefixMap = new ConcurrentDictionary<String, AuthorizerBase>(StringComparer.Ordinal);

        /// <summary>
        /// Successful Authorization header results, keyed by the SHA256 hash of the header value (so no credentials are kept in memory)
        /// </summary>
        readonly LowAllocConcurrentDictionary<Byte[], HttpCacheEntry> HttpCache = new (ByteArrayEqualityComparer.Instance);

        /// <summary>
        /// Span lookups of <see cref="HttpCache"/> (keys hashed on the stack)
        /// </summary>
        readonly LowAllocConcurrentDictionary<Byte[], HttpCacheEntry>.AlternateLookup<ReadOnlySpan<Byte>> HttpCacheLookup;

        /// <summary>
        /// How long a successful Authorization header result is cached, in ms
        /// </summary>
        readonly long CacheDurationMs;

        /// <summary>
        /// The maximum number of cached Authorization header results (0 or less disables the cache)
        /// </summary>
        readonly int MaxCachedHeaders;


        volatile PasswordPolicy InternalCommonPasswordPolicy = new PasswordPolicy();

        /// <summary>
        /// The least restrictive combination of the password policies of all authorizers (see <see cref="PasswordPolicyExt.Min(IEnumerable{PasswordPolicy})"/>).
        /// </summary>
        public PasswordPolicy CommonPasswordPolicy => InternalCommonPasswordPolicy;


        /// <summary>
        /// Get the password policy for a user: the policy of the authorizer of the user.
        /// An unknown user gets the policy of the authorizer it maps to (deterministic per user name, see <see cref="GetFakeAuthorizer(string)"/>),
        /// so the answer doesn't tell a known user from an unknown one (answering unknown users with one fixed policy did, when authorizers have different policies).
        /// An empty user name gets the common policy (<see cref="CommonPasswordPolicy"/>).
        /// </summary>
        /// <param name="username">The user name to get password policy for</param>
        /// <returns>The password policy</returns>
        public async Task<PasswordPolicy> GetPasswordPolicy(String username)
        {
            if (String.IsNullOrEmpty(username))
                return CommonPasswordPolicy;
            foreach (var author in OrderdAuths)
            {
                if (await author.GetSaltAsync(username).ConfigureAwait(false) != null)
                    return author.PasswordPolicy;
            }
            return GetFakeAuthorizer(username)?.PasswordPolicy ?? CommonPasswordPolicy;
        }


    }


}
