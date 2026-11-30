using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;

namespace SysWeaver.Db
{
    /// <summary>
    /// The string cache of one text column of a compiled row reader: values that repeat (countries, statuses, categories, names of enums stored as text)
    /// are read through SysWeaver's <see cref="SpanStringCache"/> straight from the connector's UTF-8 row bytes, so a repeating value allocates no string per row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Adaptive per column: the first <see cref="SampleSize"/> values of a column are looked up in the cache and the hits counted (a hit returns a string
    /// instance seen before in the sample). A column with fewer than <see cref="MinHits"/> hits (ids, tokens, free text) is read without the cache
    /// (a plain UTF-8 decode, what the connector does) and sampled again after <see cref="RetryAfter"/> values. Memory: the shared, bounded tables of
    /// <see cref="SpanStringCache"/> (strings of at most 32 chars) plus one small sample array per column while sampling.
    /// </para>
    /// <para>
    /// Shared by the sessions that run the statement: the counters are racy on purpose (an approximate count only moves the on / off decision),
    /// a returned string is always the column's content (the cache compares the content on every hit).
    /// </para>
    /// <para>
    /// Off when <see cref="SpanStringCache.Enabled"/> is false (values that must not stay reachable after the result is gone).
    /// </para>
    /// </remarks>
    internal sealed class DbTextCache
    {
        /// <summary>
        /// Values per sample
        /// </summary>
        internal const int SampleSize = 128;

        /// <summary>
        /// Hits in a sample to keep the cache on (a value is admitted to the cache on its second miss, so a set of n values costs about 2n misses first)
        /// </summary>
        internal const int MinHits = SampleSize / 4;

        /// <summary>
        /// Values read without the cache before an off column is sampled again
        /// </summary>
        internal const int RetryAfter = 1 << 16;

        /// <summary>
        /// UTF-8 bytes of the longest value looked up (32 chars of at most 4 bytes; longer values are never cached)
        /// </summary>
        const int MaxBytes = SpanStringCache.MaxLength * 4;

        const int RingMask = 31;

        /// <summary>
        /// Values seen in the current phase (sample or off)
        /// </summary>
        int Count;

        int Hits;

        bool Off;

        /// <summary>
        /// The last returned strings of the sample (reference equality with one of them = a cache hit)
        /// </summary>
        String[] Ring = new String[RingMask + 1];

        /// <summary>
        /// True while the column reads through the cache (tests / diagnostics)
        /// </summary>
        internal bool IsOn => !Off;

        /// <summary>
        /// The string of a non NULL text value
        /// </summary>
        /// <param name="utf8">The value's UTF-8 bytes</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public String Get(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length == 0)
                return String.Empty;
            if (Off || utf8.Length > MaxBytes || !SpanStringCache.Enabled)
                return Plain(utf8);
            var s = Lookup(utf8);
            var ring = Ring;
            if (ring != null)
                Sample(ring, s);
            return s;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        String Plain(ReadOnlySpan<byte> utf8)
        {
            if (Off && ++Count >= RetryAfter)
            {
                Count = 0;
                Hits = 0;
                Ring = new String[RingMask + 1];
                Off = false;
            }
            return Encoding.UTF8.GetString(utf8);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Sample(String[] ring, String s)
        {
            foreach (var x in ring)
                if (ReferenceEquals(x, s))
                {
                    ++Hits;
                    break;
                }
            var n = Count++;
            ring[n & RingMask] = s;
            if (n + 1 < SampleSize)
                return;
            Ring = null;
            Count = 0;
            Off = Hits < MinHits;
        }

        /// <summary>
        /// The value from the cache (ASCII directly from the bytes, other text decoded on the stack first)
        /// </summary>
        static String Lookup(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length <= SpanStringCache.MaxLength && Ascii.IsValid(utf8))
                return SpanStringCache.GetAscii(utf8);
            Span<char> chars = stackalloc char[SpanStringCache.MaxLength];
            if (Utf8.ToUtf16(utf8, chars, out _, out var n) == OperationStatus.Done)
                return SpanStringCache.Get(chars.Slice(0, n));
            return Encoding.UTF8.GetString(utf8);
        }
    }
}
