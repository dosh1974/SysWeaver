using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SysWeaver.Security
{
    /// <summary>
    /// Tokens that belong to a subject (ex: a user) and a purpose (ex: "reset password"), so that only ONE token per subject and purpose is live:
    /// issuing a new one revokes the older ones, and an event (ex: a password change) can revoke every token of a subject.
    /// <para>Use it for every link or code that is sent to a person or handed to a client (reset links, invitations, confirmation tokens),
    /// so that an older, unused link can't be used after a newer one was sent or after the account changed.</para>
    /// <para>Two flavours:
    /// <list type="bullet">
    /// <item><see cref="Create"/> / <see cref="Tag"/>: for tokens kept in a database: the token starts with a tag (16 hex characters) made from the purpose and the subject,
    /// so the older tokens of a subject and purpose can be found with a "starts with" query (ex: <c>DELETE ... WHERE Type = purpose AND Token LIKE 'TAG%'</c>).</item>
    /// <item><see cref="OneTimeTokens{T}"/>: an in-memory store that does all of it (one live per subject and purpose, one use, expiry).</item>
    /// </list></para>
    /// </summary>
    public static class SubjectTokens
    {
        /// <summary>
        /// The number of characters of the tag at the start of a token from <see cref="Create"/> (upper case hex).
        /// </summary>
        public const int TagLength = 16;

        /// <summary>
        /// The tag of a subject and purpose: the first 64 bits of a SHA256 of the purpose and the subject, as 16 upper case hex characters
        /// (no characters that are special in a SQL LIKE pattern, and the same in any letter case comparison).
        /// </summary>
        /// <param name="purpose">The purpose, ex: "RstPwd" (case sensitive)</param>
        /// <param name="subject">The subject, ex: "user:42" (case sensitive, normalize it first, ex: lower case an email address)</param>
        /// <returns>The tag</returns>
        /// <exception cref="ArgumentException">The purpose or the subject is null or empty</exception>
        public static String Tag(String purpose, String subject)
        {
            Check(purpose, subject);
            Span<Byte> tag = stackalloc Byte[TagLength / 2];
            GetTagBytes(purpose, subject, tag);
            return Convert.ToHexString(tag);
        }

        static void Check(String purpose, String subject)
        {
            if (String.IsNullOrEmpty(purpose))
                throw new ArgumentException("A purpose is required", nameof(purpose));
            if (String.IsNullOrEmpty(subject))
                throw new ArgumentException("A subject is required", nameof(subject));
        }

        /// <summary>
        /// The bytes of a tag: the first 64 bits of the SHA256 of the UTF-8 text "SwTok1|purpose|subject"
        /// </summary>
        /// <param name="purpose">The purpose (not null)</param>
        /// <param name="subject">The subject (not null)</param>
        /// <param name="tag">Receives the bytes (<see cref="TagLength"/> / 2)</param>
        [SkipLocalsInit]
        static void GetTagBytes(String purpose, String subject, Span<Byte> tag)
        {
            var prefix = "SwTok1|"u8;
            var utf8 = Encoding.UTF8;
            var max = prefix.Length + 1 + utf8.GetMaxByteCount(purpose.Length) + utf8.GetMaxByteCount(subject.Length);
            Byte[] rented = null;
            Span<Byte> text = max <= 512 ? stackalloc Byte[512] : (rented = ArrayPool<Byte>.Shared.Rent(max));
            prefix.CopyTo(text);
            var l = prefix.Length;
            //  The '|' between the texts makes this the same bytes as the encoded concatenated text (also for unpaired surrogates)
            l += utf8.GetBytes(purpose, text.Slice(l));
            text[l++] = (Byte)'|';
            l += utf8.GetBytes(subject, text.Slice(l));
            Span<Byte> hash = stackalloc Byte[SHA256.HashSizeInBytes];
            SHA256.HashData(text.Slice(0, l), hash);
            hash.Slice(0, tag.Length).CopyTo(tag);
            if (rented != null)
                ArrayPool<Byte>.Shared.Return(rented);
        }

        /// <summary>
        /// Create a new random token for a subject and purpose: the <see cref="Tag"/> followed by random base64 characters ([A-Za-z0-9+/]).
        /// </summary>
        /// <param name="purpose">The purpose, ex: "RstPwd"</param>
        /// <param name="subject">The subject, ex: "user:42"</param>
        /// <param name="length">The total length of the token (at least 40, 32+ random characters = 192+ bits), the default 48 fits a 48 character column</param>
        /// <returns>The token</returns>
        /// <exception cref="ArgumentException">The purpose or the subject is null or empty, or the length is below 40</exception>
        public static String Create(String purpose, String subject, int length = 48)
        {
            if (length < 40)
                throw new ArgumentException("A token must be at least 40 characters long", nameof(length));
            Check(purpose, subject);
            return String.Create(length, (purpose, subject), FillToken);
        }

        /// <summary>
        /// Writes a token: the tag followed by random base64 characters (6 random bits each)
        /// </summary>
        static readonly SpanAction<Char, ValueTuple<String, String>> FillToken = static (token, s) =>
        {
            Span<Byte> tag = stackalloc Byte[TagLength / 2];
            GetTagBytes(s.Item1, s.Item2, tag);
            Convert.TryToHexString(tag, token, out _);
            token = token.Slice(TagLength);
            //  3 random bytes give 4 characters, never any padding
            Span<Byte> bytes = stackalloc Byte[48];
            Span<Char> chars = stackalloc Char[64];
            while (token.Length > 0)
            {
                RandomNumberGenerator.Fill(bytes);
                Convert.TryToBase64Chars(bytes, chars, out _);
                var l = Math.Min(token.Length, chars.Length);
                chars.Slice(0, l).CopyTo(token);
                token = token.Slice(l);
            }
            bytes.Clear();
            chars.Clear();
        };

        /// <summary>
        /// True if a token was created for this subject and purpose (with <see cref="Create"/>).
        /// </summary>
        /// <param name="token">The token</param>
        /// <param name="purpose">The purpose</param>
        /// <param name="subject">The subject</param>
        /// <returns>True if the token starts with the tag of the subject and purpose</returns>
        public static bool HasTag(String token, String purpose, String subject)
        {
            if (String.IsNullOrEmpty(token) || (token.Length < TagLength) || String.IsNullOrEmpty(purpose) || String.IsNullOrEmpty(subject))
                return false;
            Span<Byte> tag = stackalloc Byte[TagLength / 2];
            GetTagBytes(purpose, subject, tag);
            Span<Char> hex = stackalloc Char[TagLength];
            Convert.TryToHexString(tag, hex, out _);
            return token.AsSpan().StartsWith(hex, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// A random token without a subject (22 characters, url safe: [A-Za-z0-9_-], 128 bits).
        /// </summary>
        /// <returns>The token</returns>
        public static String Random()
        {
            Span<Byte> bytes = stackalloc Byte[16];
            RandomNumberGenerator.Fill(bytes);
            return System.Buffers.Text.Base64Url.EncodeToString(bytes);
        }
    }


    /// <summary>
    /// An in-memory store of one time tokens with ONE live token per subject and purpose (see <see cref="SubjectTokens"/>):
    /// <see cref="Issue"/> revokes the older token of the same subject and purpose, <see cref="TryUse"/> consumes a token (once),
    /// <see cref="Revoke"/> / <see cref="RevokeSubject"/> revoke tokens when something changed (ex: the password), and tokens expire.
    /// <para>Ex: a confirmation token for a dangerous action, bound to the session: <c>var t = Tokens.Issue("delete-log", session.TokenHash, info, out var expires);</c>
    /// then <c>if (!Tokens.TryUse(r.Token, "delete-log", session.TokenHash, out var info)) throw new HttpResponseException(409, "...");</c></para>
    /// </summary>
    /// <typeparam name="T">The data kept with a token</typeparam>
    /// <remarks>Thread safe. Tokens never survive a restart of the process.</remarks>
    public sealed class OneTimeTokens<T>
    {
        /// <summary>
        /// Create a token store.
        /// </summary>
        /// <param name="lifetime">How long a token is valid (at least 1 second)</param>
        public OneTimeTokens(TimeSpan lifetime)
        {
            Lifetime = lifetime < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : lifetime;
        }

        /// <summary>
        /// Create a token store whose purposes are declared in groups: <see cref="RevokeOn"/> revokes, for an event (ex: "the password changed"),
        /// every live token of a subject whose purpose belongs to a group that the event revokes.
        /// </summary>
        /// <param name="lifetime">How long a token is valid (at least 1 second)</param>
        /// <param name="groups">The declared purposes and groups (see <see cref="TokenGroups"/>); <see cref="Issue"/> refuses an undeclared purpose</param>
        /// <exception cref="ArgumentNullException">The groups are null</exception>
        public OneTimeTokens(TimeSpan lifetime, TokenGroups groups) : this(lifetime)
        {
            Groups = groups ?? throw new ArgumentNullException(nameof(groups));
        }

        /// <summary>
        /// The declared purposes and groups, null if the store has none (then only <see cref="Revoke"/> / <see cref="RevokeSubject"/> revoke).
        /// </summary>
        public readonly TokenGroups Groups;

        /// <summary>
        /// How long a token is valid after it was issued.
        /// </summary>
        public readonly TimeSpan Lifetime;

        sealed class Entry
        {
            public String Purpose;
            public String Subject;
            public T Data;
            public DateTime Expires;
        }

        readonly Dictionary<String, Entry> Tokens = new Dictionary<string, Entry>(StringComparer.Ordinal);

        /// <summary>
        /// The live token of a purpose and subject, the key is "purpose\nsubject" (see <see cref="LiveKey"/>).
        /// Every token in here is in <see cref="Tokens"/>.
        /// </summary>
        readonly Dictionary<String, String> Live = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// The tokens by the time they expire (ticks), to find the expired ones without looking at every token.
        /// Every token in <see cref="Tokens"/> is in here, tokens that were used or revoked stay until they expire (or until the queue is rebuilt).
        /// </summary>
        readonly PriorityQueue<String, long> Expiry = new PriorityQueue<string, long>();

        /// <summary>
        /// Keys up to this length are built on the stack
        /// </summary>
        const int StackKeyLength = 256;

        /// <summary>
        /// Write the key of a purpose and subject in <see cref="Live"/>: "purpose\nsubject" (null is the same as empty).
        /// </summary>
        /// <param name="purpose">The purpose</param>
        /// <param name="subject">The subject</param>
        /// <param name="key">Where to write the key, at least the length of the purpose and the subject + 1</param>
        /// <returns>The key</returns>
        static ReadOnlySpan<Char> LiveKey(String purpose, String subject, Span<Char> key)
        {
            var p = purpose.AsSpan();
            var s = subject.AsSpan();
            p.CopyTo(key);
            key[p.Length] = '\n';
            s.CopyTo(key.Slice(p.Length + 1));
            return key.Slice(0, p.Length + 1 + s.Length);
        }

        static int LiveKeyLength(String purpose, String subject) => (purpose?.Length ?? 0) + 1 + (subject?.Length ?? 0);

        /// <summary>
        /// Remove the tokens that have expired
        /// </summary>
        void PruneLocked(DateTime now)
        {
            var q = Expiry;
            var ticks = now.Ticks;
            while (q.TryPeek(out var token, out var expires) && (expires <= ticks))
            {
                q.Dequeue();
                RemoveLocked(token);
            }
            //  Most of the queue is tokens that are gone (used or revoked): keep only the ones that are left
            var tokens = Tokens;
            if (q.Count > (tokens.Count * 2 + 64))
            {
                q.Clear();
                foreach (var x in tokens)
                    q.Enqueue(x.Key, x.Value.Expires.Ticks);
            }
        }

        void RemoveLocked(String token)
        {
            if (Tokens.Remove(token, out var e))
                RemoveLiveLocked(token, e);
        }

        /// <summary>
        /// A token was removed: if it's the live token of its purpose and subject, there is no live one any more
        /// </summary>
        [SkipLocalsInit]
        void RemoveLiveLocked(String token, Entry e)
        {
            var l = LiveKeyLength(e.Purpose, e.Subject);
            var live = Live.GetAlternateLookup<ReadOnlySpan<Char>>();
            var k = LiveKey(e.Purpose, e.Subject, l <= StackKeyLength ? stackalloc Char[StackKeyLength] : new Char[l]);
            if (live.TryGetValue(k, out var t) && String.Equals(t, token, StringComparison.Ordinal))
                live.Remove(k);
        }

        /// <summary>
        /// Issue a new token for a subject and purpose, the older live token of the same subject and purpose is revoked.
        /// </summary>
        /// <param name="purpose">The purpose, ex: "delete-log"</param>
        /// <param name="subject">The subject, ex: a session token or "user:42"</param>
        /// <param name="data">The data kept with the token (returned by <see cref="TryUse"/>)</param>
        /// <param name="expires">When the token expires (UTC)</param>
        /// <returns>The token (url safe, 128 random bits)</returns>
        /// <exception cref="ArgumentException">The purpose or the subject is null or empty</exception>
        [SkipLocalsInit]
        public String Issue(String purpose, String subject, T data, out DateTime expires)
        {
            if (String.IsNullOrEmpty(purpose))
                throw new ArgumentException("A purpose is required", nameof(purpose));
            if (String.IsNullOrEmpty(subject))
                throw new ArgumentException("A subject is required", nameof(subject));
            if ((Groups != null) && !Groups.IsDeclared(purpose))
                throw new ArgumentException("The purpose " + purpose + " is not declared in the token groups of this store", nameof(purpose));
            var now = DateTime.UtcNow;
            expires = now + Lifetime;
            var token = SubjectTokens.Random();
            var l = LiveKeyLength(purpose, subject);
            var k = LiveKey(purpose, subject, l <= StackKeyLength ? stackalloc Char[StackKeyLength] : new Char[l]);
            var e = new Entry
            {
                Purpose = purpose,
                Subject = subject,
                Data = data,
                Expires = expires,
            };
            lock (Tokens)
            {
                PruneLocked(now);
                //  The new token replaces the older live token of the purpose and subject (the key string is only created for a new purpose and subject)
                ref var live = ref CollectionsMarshal.GetValueRefOrAddDefault(Live.GetAlternateLookup<ReadOnlySpan<Char>>(), k, out var exists);
                if (exists)
                    Tokens.Remove(live);
                live = token;
                Tokens[token] = e;
                Expiry.Enqueue(token, expires.Ticks);
            }
            return token;
        }

        /// <summary>
        /// Use (consume) a token: it is removed, whether it matches or not, so it can be tried once.
        /// </summary>
        /// <param name="token">The token</param>
        /// <param name="purpose">The purpose it must have</param>
        /// <param name="subject">The subject it must belong to, null for any subject</param>
        /// <param name="data">The data kept with the token</param>
        /// <returns>True if the token was live, for this purpose (and subject)</returns>
        public bool TryUse(String token, String purpose, String subject, out T data)
        {
            data = default;
            if (String.IsNullOrEmpty(token))
                return false;
            var now = DateTime.UtcNow;
            Entry e;
            lock (Tokens)
            {
                if (!Tokens.Remove(token, out e))
                    return false;
                RemoveLiveLocked(token, e);
            }
            if ((e.Expires <= now) || !String.Equals(e.Purpose, purpose, StringComparison.Ordinal))
                return false;
            if ((subject != null) && !String.Equals(e.Subject, subject, StringComparison.Ordinal))
                return false;
            data = e.Data;
            return true;
        }

        /// <summary>
        /// Revoke the live token of a subject and purpose.
        /// </summary>
        /// <param name="purpose">The purpose</param>
        /// <param name="subject">The subject</param>
        /// <returns>True if a token was revoked</returns>
        [SkipLocalsInit]
        public bool Revoke(String purpose, String subject)
        {
            var l = LiveKeyLength(purpose, subject);
            var k = LiveKey(purpose, subject, l <= StackKeyLength ? stackalloc Char[StackKeyLength] : new Char[l]);
            lock (Tokens)
            {
                //  The live token of a key is always a token of that purpose and subject
                if (!Live.GetAlternateLookup<ReadOnlySpan<Char>>().Remove(k, out _, out var t))
                    return false;
                Tokens.Remove(t);
                return true;
            }
        }

        /// <summary>
        /// Revoke every token of a subject (all purposes), ex: when the user's password changed or the session ended.
        /// </summary>
        /// <param name="subject">The subject</param>
        /// <returns>The number of tokens revoked</returns>
        public int RevokeSubject(String subject)
        {
            //  (no token has an empty subject)
            if (String.IsNullOrEmpty(subject))
                return 0;
            lock (Tokens)
            {
                var declared = Groups?.DeclaredPurposes;
                if (UseDeclaredLocked(declared))
                    return RevokeDeclaredLocked(declared, null, subject, null);
                List<String> l = null;
                foreach (var x in Tokens)
                    if (String.Equals(x.Value.Subject, subject, StringComparison.Ordinal))
                        (l ??= new List<string>()).Add(x.Key);
                if (l == null)
                    return 0;
                foreach (var x in l)
                    RemoveLocked(x);
                return l.Count;
            }
        }

        /// <summary>
        /// The store has this many tokens per declared purpose before the tokens of a subject are looked up by purpose (and not by looking at every token)
        /// </summary>
        const int TokensPerDeclaredPurpose = 8;

        /// <summary>
        /// True if the tokens of a subject are found faster by looking up the live token of each declared purpose than by looking at every token
        /// (both ways find the same tokens: a store with groups only has tokens of declared purposes, at most one per purpose and subject).
        /// </summary>
        /// <param name="declared">The declared purposes, null if the store has no groups</param>
        bool UseDeclaredLocked(List<String> declared)
            => (declared != null) && (Tokens.Count > ((long)declared.Count * TokensPerDeclaredPurpose));

        /// <summary>
        /// Revoke the tokens of a subject by looking up the live token of each declared purpose (no look at every token of the store).
        /// </summary>
        /// <param name="declared">The declared purposes (every token of the store has one of them)</param>
        /// <param name="only">Only the tokens of these purposes are revoked, null for all</param>
        /// <param name="subject">The subject (not empty)</param>
        /// <param name="keep">A token to keep, null for none</param>
        /// <returns>The number of tokens revoked</returns>
        [SkipLocalsInit]
        int RevokeDeclaredLocked(List<String> declared, IReadOnlySet<String> only, String subject, String keep)
        {
            var tokens = Tokens;
            var live = Live.GetAlternateLookup<ReadOnlySpan<Char>>();
            Span<Char> stack = stackalloc Char[StackKeyLength];
            var count = 0;
            //  By index: the list is never enumerated (as before, the groups are only asked "is this purpose revoked")
            var n = declared.Count;
            for (int i = 0; i < n; ++i)
            {
                var purpose = declared[i];
                if ((only != null) && !only.Contains(purpose))
                    continue;
                var l = LiveKeyLength(purpose, subject);
                var k = LiveKey(purpose, subject, l <= StackKeyLength ? stack : new Char[l]);
                if (!live.TryGetValue(k, out var token))
                    continue;
                //  Two pairs can have the same key (a line break in a purpose or subject): the token is only revoked if it is one of exactly this purpose and subject
                if (!tokens.TryGetValue(token, out var e))
                    continue;
                if (!String.Equals(e.Subject, subject, StringComparison.Ordinal) || !String.Equals(e.Purpose, purpose, StringComparison.Ordinal))
                    continue;
                if (String.Equals(token, keep, StringComparison.Ordinal))
                    continue;
                live.Remove(k);
                tokens.Remove(token);
                ++count;
            }
            return count;
        }

        /// <summary>
        /// Something happened to a subject (ex: its password changed): revoke every live token of the subject whose purpose is in a group that the event revokes
        /// (see <see cref="TokenGroups"/>).
        /// </summary>
        /// <param name="evt">The event, ex: "PasswordChanged" (an event that no group declares revokes nothing)</param>
        /// <param name="subject">The subject</param>
        /// <param name="keep">A token to keep (ex: the one just issued because of the event), null for none</param>
        /// <returns>The number of tokens revoked</returns>
        /// <exception cref="InvalidOperationException">The store was created without groups</exception>
        public int RevokeOn(String evt, String subject, String keep = null)
        {
            var g = Groups ?? throw new InvalidOperationException("This token store has no token groups, create it with OneTimeTokens(lifetime, groups)");
            var purposes = g.RevokedBy(evt);
            if (purposes.Count <= 0)
                return 0;
            //  (no token has an empty subject)
            if (String.IsNullOrEmpty(subject))
                return 0;
            lock (Tokens)
            {
                var declared = g.DeclaredPurposes;
                if (UseDeclaredLocked(declared))
                    return RevokeDeclaredLocked(declared, purposes, subject, keep);
                List<String> l = null;
                foreach (var x in Tokens)
                {
                    var e = x.Value;
                    if (String.Equals(e.Subject, subject, StringComparison.Ordinal) && purposes.Contains(e.Purpose) && !String.Equals(x.Key, keep, StringComparison.Ordinal))
                        (l ??= new List<string>()).Add(x.Key);
                }
                if (l == null)
                    return 0;
                foreach (var x in l)
                    RemoveLocked(x);
                return l.Count;
            }
        }

        /// <summary>
        /// The number of live (not used, not revoked; maybe expired but not pruned yet) tokens.
        /// </summary>
        public int Count
        {
            get
            {
                lock (Tokens)
                {
                    PruneLocked(DateTime.UtcNow);
                    return Tokens.Count;
                }
            }
        }
    }
}
