using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using SysWeaver.Compression;

namespace SysWeaver.Net
{
    /// <summary>
    /// Reuses the compressed bytes of an uncached response that is byte for byte the same as a recent response to the same session,
    /// compressed by the same encoder at the same level (ex: a dynamic page that is loaded again, an api that is polled and returns the same data).
    /// - A response is only compressed again when the data is different, a hit costs a hash and a compare of the uncompressed data.
    /// - Entries are per session (the session's <see cref="HttpSession.Uid"/> is part of the key): no timing difference tells a client what another session received.
    /// - A response is added the second time it's seen (responses that are always different only cost the hash, no allocations).
    /// - Fixed size: <see cref="Slots"/> entries of up to <see cref="MaxLength"/> bytes each (at most ~4 MB).
    /// </summary>
    sealed class CompressedOutputCache
    {
        /// <summary>
        /// The max length of the uncompressed data of a response that is cached
        /// </summary>
        public const int MaxLength = 16 << 10;

        /// <summary>
        /// The number of entries (a power of 2)
        /// </summary>
        const int Slots = 128;

        const int SlotShift = 64 - 7;

        sealed class Entry
        {
            public Entry(ulong key, long session, ICompEncoder encoder, CompEncoderLevels level, Byte[] data, Byte[] compressed)
            {
                Key = key;
                Session = session;
                Encoder = encoder;
                Level = level;
                Data = data;
                Compressed = compressed;
            }
            public readonly ulong Key;
            public readonly long Session;
            public readonly ICompEncoder Encoder;
            public readonly CompEncoderLevels Level;
            public readonly Byte[] Data;
            public readonly Byte[] Compressed;
        }

        readonly Entry[] Entries = new Entry[Slots];

        /// <summary>
        /// The key that was last seen (and not added) per slot
        /// </summary>
        readonly ulong[] Seen = new ulong[Slots];

        /// <summary>
        /// Get the key of some data (the hash of the data, session, encoder and level)
        /// </summary>
        /// <param name="data">The uncompressed data</param>
        /// <param name="session">The <see cref="HttpSession.Uid"/> of the session</param>
        /// <param name="encoder">The encoder</param>
        /// <param name="level">The compression level</param>
        /// <returns>The key, use with <see cref="TryGet"/> and <see cref="Add"/></returns>
        public static ulong GetKey(ReadOnlySpan<Byte> data, long session, ICompEncoder encoder, CompEncoderLevels level)
        {
            var h = Hash(data);
            h ^= (ulong)session * 0x9E3779B97F4A7C15UL;
            h ^= ((ulong)(uint)RuntimeHelpers.GetHashCode(encoder) << 8) ^ (ulong)level;
            return h * 0xD6E8FEB86659FD93UL;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int GetSlot(ulong key) => (int)(key >> SlotShift);

        const ulong S0 = 0xA0761D6478BD642FUL;
        const ulong S1 = 0xE7037ED1A0B428DBUL;
        const ulong S2 = 0x8EBC6AF09C88C6E3UL;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Mum(ulong a, ulong b)
        {
            var hi = Math.BigMul(a, b, out var lo);
            return hi ^ lo;
        }

        /// <summary>
        /// A 64 bit hash of all bytes (two independent lanes of 16 bytes, a 128 bit multiply per lane and step)
        /// </summary>
        static ulong Hash(ReadOnlySpan<Byte> data)
        {
            var len = data.Length;
            ref var p = ref MemoryMarshal.GetReference(data);
            ulong h = S0 ^ (ulong)len;
            if (len < 16)
            {
                ulong a = 0, b = 0;
                if (len >= 8)
                {
                    a = Unsafe.ReadUnaligned<ulong>(ref p);
                    b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, len - 8));
                }
                else if (len >= 4)
                {
                    a = Unsafe.ReadUnaligned<uint>(ref p);
                    b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, len - 4));
                }
                else if (len > 0)
                {
                    a = ((ulong)p << 16) | ((ulong)Unsafe.Add(ref p, len >> 1) << 8) | Unsafe.Add(ref p, len - 1);
                }
                return Mum(S2 ^ (ulong)len, Mum(a ^ S1, b ^ h));
            }
            int i = 0;
            ulong h2 = h ^ S2;
            while (len - i > 32)
            {
                h = Mum(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)) ^ S1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 8)) ^ h);
                h2 = Mum(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 16)) ^ S2, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 24)) ^ h2);
                i += 32;
            }
            if (len - i > 16)
                h = Mum(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)) ^ S1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 8)) ^ h);
            //  The last 16 bytes (may overlap with bytes already used)
            var x = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, len - 16));
            var y = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, len - 8));
            return Mum(S2 ^ (ulong)len, Mum(x ^ S1, y ^ h ^ h2));
        }

        /// <summary>
        /// Get the compressed bytes of some data, if they are in the cache
        /// </summary>
        /// <param name="key">The key from <see cref="GetKey"/></param>
        /// <param name="data">The uncompressed data</param>
        /// <param name="session">The <see cref="HttpSession.Uid"/> of the session</param>
        /// <param name="encoder">The encoder</param>
        /// <param name="level">The compression level</param>
        /// <returns>The compressed bytes (don't change them) or null</returns>
        public Byte[] TryGet(ulong key, ReadOnlySpan<Byte> data, long session, ICompEncoder encoder, CompEncoderLevels level)
        {
            var e = Volatile.Read(ref Entries[GetSlot(key)]);
            if ((e == null) || (e.Key != key) || (e.Session != session) || !ReferenceEquals(e.Encoder, encoder) || (e.Level != level))
                return null;
            return data.SequenceEqual(e.Data) ? e.Compressed : null;
        }

        /// <summary>
        /// Called when data was compressed (after a miss): adds it the second time the same key is seen in a row for the slot
        /// </summary>
        /// <param name="key">The key from <see cref="GetKey"/></param>
        /// <param name="data">The uncompressed data</param>
        /// <param name="compressed">The compressed data</param>
        /// <param name="session">The <see cref="HttpSession.Uid"/> of the session</param>
        /// <param name="encoder">The encoder</param>
        /// <param name="level">The compression level</param>
        public void Add(ulong key, ReadOnlySpan<Byte> data, ReadOnlySpan<Byte> compressed, long session, ICompEncoder encoder, CompEncoderLevels level)
        {
            var slot = GetSlot(key);
            ref var seen = ref Seen[slot];
            if (Volatile.Read(ref seen) != key)
            {
                Volatile.Write(ref seen, key);
                return;
            }
            Volatile.Write(ref Entries[slot], new Entry(key, session, encoder, level, data.ToArray(), compressed.ToArray()));
        }
    }
}
