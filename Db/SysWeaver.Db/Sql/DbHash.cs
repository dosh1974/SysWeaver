using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// Hashing for statement shapes and texts: GxHash for spans (SysWeaver.Common), a multiply / rotate combiner for streamed shape parts.
    /// Hashes are process local (never persisted): statement ids derived from them are stable within and across runs of the same build.
    /// </summary>
    internal static class DbHash
    {
        static readonly UInt128 Seed = new UInt128(0x5157_4442_5f53_4841UL, 0x9E37_79B9_7F4A_7C15UL);

        static readonly bool Gx = System.Runtime.Intrinsics.X86.Aes.IsSupported || System.Runtime.Intrinsics.Arm.Aes.IsSupported;

        /// <summary>
        /// Hash a text (the chars, ordinal)
        /// </summary>
        public static UInt64 Text(ReadOnlySpan<char> text)
        {
            var bytes = MemoryMarshal.AsBytes(text);
            if (Gx)
                return GxHash.HashU64(bytes, Seed);
            var h = 0xCBF29CE484222325UL;
            foreach (var b in bytes)
                h = (h ^ b) * 0x100000001B3UL;
            return h;
        }

        /// <summary>
        /// Combine a running hash with a value
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static UInt64 Mix(UInt64 h, UInt64 v)
        {
            h ^= v * 0x9E3779B97F4A7C15UL;
            h = (h << 27) | (h >> 37);
            return h * 0xC2B2AE3D27D4EB4FUL + 0x165667B19E3779F9UL;
        }

        /// <summary>
        /// A per process hash of a reference (types, members: their identity is stable for the process)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static UInt64 Of(Object o) => o == null ? 0x1234_5678UL : (UInt64)(uint)RuntimeHelpers.GetHashCode(o) | ((UInt64)(uint)o.GetHashCode() << 32);
    }
}
