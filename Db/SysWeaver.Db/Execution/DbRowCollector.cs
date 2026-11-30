using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// Rows of an unknown count collected into a list of the exact size: pooled segments (ArrayPool) that are never copied while the rows arrive,
    /// and one copy into the list at the end. A List growing by doubling allocates about twice the final array in its steps (1.6 MB more for 100k
    /// rows), a doubling pooled buffer copies every row about twice. Segments of at most <see cref="MaxSegment"/> rows: the shared pool keeps them.
    /// A mutable struct: keep it in a local, call <see cref="Release"/> in a finally (ToList does not release).
    /// </summary>
    internal struct DbRowCollector<T>
    {
        /// <summary>
        /// Rows per segment at most
        /// </summary>
        public const int MaxSegment = 1 << 13;

        const int FirstSegment = 128;

        /// <summary>
        /// Rows of a pooled work array at most (bulk writes)
        /// </summary>
        public const int MaxBuffer = 1 << 14;

        T[] Buf;
        int N;
        T[][] Full;
        int FullCount;
        int Total;

        /// <summary>
        /// Rows so far
        /// </summary>
        public readonly int Count => Total;

        /// <summary>
        /// Start with a segment for this many rows (a hint)
        /// </summary>
        public void Expect(int rows) => Buf ??= ArrayPool<T>.Shared.Rent(Math.Clamp(rows, FirstSegment, 256));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(T row)
        {
            var buf = Buf;
            var n = N;
            if (buf == null || n == buf.Length)
            {
                Grow();
                buf = Buf;
                n = 0;
            }
            buf[n] = row;
            N = n + 1;
            ++Total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Grow()
        {
            var buf = Buf;
            if (buf == null)
            {
                Buf = ArrayPool<T>.Shared.Rent(FirstSegment);
                return;
            }
            var f = Full;
            if (f == null || FullCount == f.Length)
                Array.Resize(ref Full, f == null ? 8 : f.Length * 2);
            Full[FullCount++] = buf;
            N = 0;
            Buf = ArrayPool<T>.Shared.Rent(Math.Min(buf.Length * 2, MaxSegment));
        }

        /// <summary>
        /// The rows as a list of the exact size
        /// </summary>
        public readonly List<T> ToList()
        {
            var l = new List<T>(Total);
            CopyTo(l);
            return l;
        }

        /// <summary>
        /// The rows into an empty list (its array is only replaced when it is too small)
        /// </summary>
        public readonly void CopyTo(List<T> l)
        {
            var total = Total;
            if (total == 0)
                return;
            if (l.Capacity < total)
                l.Capacity = total;
            CollectionsMarshal.SetCount(l, total);
            var to = CollectionsMarshal.AsSpan(l);
            for (var i = 0; i < FullCount; ++i)
            {
                var f = Full[i];
                f.AsSpan().CopyTo(to);
                to = to.Slice(f.Length);
            }
            Buf.AsSpan(0, N).CopyTo(to);
        }

        /// <summary>
        /// Return the pooled segments (idempotent)
        /// </summary>
        public void Release()
        {
            var clear = RuntimeHelpers.IsReferenceOrContainsReferences<T>();
            for (var i = 0; i < FullCount; ++i)
            {
                ArrayPool<T>.Shared.Return(Full[i], clear);
                Full[i] = null;
            }
            FullCount = 0;
            var b = Buf;
            if (b == null)
                return;
            Buf = null;
            // only the used part holds references
            if (clear)
                b.AsSpan(0, N).Clear();
            N = 0;
            ArrayPool<T>.Shared.Return(b);
        }
    }

    /// <summary>
    /// The array of a List as memory (no copy): valid while the list isn't changed, like the span of CollectionsMarshal.AsSpan
    /// </summary>
    internal static class DbListArray<T>
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
        static extern ref T[] Items(List<T> list);

        public static ReadOnlyMemory<T> Of(List<T> list) => new ReadOnlyMemory<T>(Items(list), 0, list.Count);
    }
}
