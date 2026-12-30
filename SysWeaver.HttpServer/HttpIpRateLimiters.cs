using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace SysWeaver.Net
{
    /// <summary>
    /// One rate limiter per client IP address (IPv6 addresses are grouped by their /64 prefix, a single client usually has a whole /64).
    /// The client address is <see cref="HttpServerRequest.GetIpAddress"/>, forwarded addresses are only used from trusted proxies.
    /// At most <see cref="MaxAddresses"/> addresses are tracked, idle limiters are removed.
    /// </summary>
    /// <remarks>
    /// Per address limits slow down a single attacker, not a distributed one (tor, bot nets), combine with a (permissive) service limit.
    /// Thread safe.
    /// </remarks>
    public sealed class HttpIpRateLimiters
    {
        /// <summary>
        /// Create per address limiters
        /// </summary>
        /// <param name="p">The parameters of every per address limiter</param>
        public HttpIpRateLimiters(HttpRateLimiterParams p)
        {
            ArgumentNullException.ThrowIfNull(p);
            p.Validate();
            P = p;
            IdleMs = Math.Max(60_000L, p.Duration * 2_000L + p.MaxDelay * 1_000L);
        }

        readonly HttpRateLimiterParams P;

        /// <summary>
        /// The maximum number of tracked addresses (when exceeded, idle limiters are removed, and if that isn't enough the oldest half)
        /// </summary>
        public int MaxAddresses = 50_000;

        readonly long IdleMs;

        sealed class Entry
        {
            //  (used now: a prune between the add and the first use must not remove it)
            public Entry(HttpRateLimiter l)
            {
                Limiter = l;
                LastUsed = Environment.TickCount64;
            }
            public readonly HttpRateLimiter Limiter;
            public long LastUsed;
        }

        readonly ConcurrentDictionary<String, Entry> Limiters = new(StringComparer.Ordinal);

        long NextPrune;

        /// <summary>
        /// Get the key of an address: the address itself, or the /64 prefix of an IPv6 address
        /// </summary>
        /// <param name="address">The address as text</param>
        /// <returns>The key</returns>
        public static String GetKey(String address)
        {
            if (String.IsNullOrEmpty(address))
                return "?";
            if ((address.IndexOf(':') < 0) || !IPAddress.TryParse(address, out var ip))
                return address;
            if (ip.IsIPv4MappedToIPv6)
                return ip.MapToIPv4().ToString();
            Span<Byte> b = stackalloc Byte[16];
            if (!ip.TryWriteBytes(b, out var w) || (w != 16))
                return address;
            b.Slice(8).Clear();
            return new IPAddress(b).ToString() + "/64";
        }

        /// <summary>
        /// The key of a recent IPv6 address (never changed once created)
        /// </summary>
        sealed class CachedKey
        {
            public CachedKey(String address, String key)
            {
                Address = address;
                Key = key;
            }
            public readonly String Address;
            public readonly String Key;
        }

        /// <summary>
        /// The keys of recent IPv6 addresses, by the hash of the address text (a slot is replaced when another address has the same slot):
        /// the key of a client that makes many requests is computed once instead of per request (parse, two address objects and two strings).
        /// </summary>
        static readonly CachedKey[] KeyCache = new CachedKey[KeyCacheSize];

        /// <summary>
        /// The number of slots in <see cref="KeyCache"/>, a power of two (at most this many keys are kept, 32 KB of slots).
        /// Sized for thousands of IPv6 clients at the same time: with 5 000 clients in random order the key is found for more than half of the requests (5 % with 256 slots),
        /// and for more than 9 of 10 when a client makes several requests in a row. With far more clients than slots the key is built per request, as before the table.
        /// </summary>
        const int KeyCacheSize = 4096;

        /// <summary>
        /// The same as <see cref="GetKey(string)"/>, without any allocation for an IPv4 address (the key is the address) and for an IPv6 address seen recently.
        /// </summary>
        /// <param name="address">The address as text</param>
        /// <returns>The key</returns>
        internal static String GetKeyCached(String address)
        {
            if (String.IsNullOrEmpty(address))
                return "?";
            if (address.IndexOf(':') < 0)
                return address;
            var cache = KeyCache;
            var slot = address.GetHashCode() & (KeyCacheSize - 1);
            var c = Volatile.Read(ref cache[slot]);
            if ((c != null) && String.Equals(c.Address, address))
                return c.Key;
            var key = GetKey(address);
            Volatile.Write(ref cache[slot], new CachedKey(address, key));
            return key;
        }

        /// <summary>
        /// Get the limiter of the client of a request
        /// </summary>
        /// <param name="request">The request</param>
        /// <returns>The limiter</returns>
        public HttpRateLimiter Get(HttpServerRequest request)
        {
            var key = request?.ClientKey ?? GetKey(null);
            var now = Environment.TickCount64;
            var l = Limiters;
            if (!l.TryGetValue(key, out var e))
            {
                //  (an approximate count: ConcurrentDictionary.Count takes every lock, and a new address is the normal case of a scan)
                if (Volatile.Read(ref ApproxCount) >= MaxAddresses)
                    Prune(now);
                var n = new Entry(new HttpRateLimiter(P));
                while (!l.TryGetValue(key, out e))
                {
                    if (l.TryAdd(key, n))
                    {
                        Interlocked.Increment(ref ApproxCount);
                        e = n;
                        break;
                    }
                }
            }
            //  The ms clock changes every ~16 ms: only a changed time is written (parallel requests of a client don't take the cache line of the entry)
            if (Volatile.Read(ref e.LastUsed) != now)
                Volatile.Write(ref e.LastUsed, now);
            if (now >= Volatile.Read(ref NextPrune))
            {
                Interlocked.Exchange(ref NextPrune, now + IdleMs);
                Prune(now);
            }
            return e.Limiter;
        }

        /// <summary>
        /// The number of tracked addresses
        /// </summary>
        public int Count => Limiters.Count;

        /// <summary>
        /// The number of addresses in <see cref="Limiters"/>, kept by the adds and removes (may be off briefly while they run)
        /// </summary>
        int ApproxCount;

        void Remove(KeyValuePair<String, Entry> x)
        {
            if (Limiters.TryRemove(x))
                Interlocked.Decrement(ref ApproxCount);
        }

        void Prune(long now)
        {
            var l = Limiters;
            var limit = now - IdleMs;
            foreach (var x in l)
            {
                var e = x.Value;
                if ((Volatile.Read(ref e.LastUsed) < limit) && (e.Limiter.Waiting <= 0))
                    Remove(x);
            }
            if (Volatile.Read(ref ApproxCount) < MaxAddresses)
                return;
            //  Still too many (a large distributed attack): drop the least recently used half
            var all = l.ToArray();
            Array.Sort(all, (a, b) => Volatile.Read(ref a.Value.LastUsed).CompareTo(Volatile.Read(ref b.Value.LastUsed)));
            for (int i = 0; i < all.Length / 2; ++i)
                Remove(all[i]);
        }
    }
}
