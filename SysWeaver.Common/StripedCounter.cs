using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// A counter that many threads change at once (ex: once per http request): one padded cell per processor, picked per thread (see <see cref="ThreadStripe"/>),
    /// so that concurrent changes on different cores don't write the same cache line. The value is the sum of the cells.
    /// </summary>
    /// <remarks>
    /// Thread safe. Reading <see cref="Value"/> while the counter changes isn't an atomic snapshot of all cells, but every change that ended before the read started is included
    /// (ex: with only decrements going on, the value read is never less than the true value when the read ends).
    /// </remarks>
    public sealed class StripedCounter
    {
        [StructLayout(LayoutKind.Explicit, Size = 128)]
        struct Cell
        {
            [FieldOffset(0)] public long Value;
        }

        readonly Cell[] Cells;

        /// <summary>
        /// Create a counter with one cell per processor (a power of two), at most <paramref name="maxCells"/> (128 bytes per cell: use fewer for counters that exist in many instances)
        /// </summary>
        /// <param name="maxCells">The max number of cells (rounded down to a power of two, at least 1)</param>
        public StripedCounter(int maxCells = 64)
        {
            var max = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, maxCells));
            if (max > maxCells)
                max >>= 1;
            Cells = new Cell[Math.Max(1, Math.Min(max, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Environment.ProcessorCount))))];
        }

        /// <summary>
        /// Add one
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Increment()
        {
            var c = Cells;
            Interlocked.Increment(ref c[ThreadStripe.Get() & (c.Length - 1)].Value);
        }

        /// <summary>
        /// Subtract one
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Decrement()
        {
            var c = Cells;
            Interlocked.Decrement(ref c[ThreadStripe.Get() & (c.Length - 1)].Value);
        }

        /// <summary>
        /// Add a value
        /// </summary>
        /// <param name="value">The value to add (may be negative)</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(long value)
        {
            var c = Cells;
            Interlocked.Add(ref c[ThreadStripe.Get() & (c.Length - 1)].Value, value);
        }

        /// <summary>
        /// Set the value to zero (an increment made while resetting may be kept or lost, the same as with one counter)
        /// </summary>
        public void Reset()
        {
            var c = Cells;
            for (int i = 0; i < c.Length; ++i)
                Interlocked.Exchange(ref c[i].Value, 0);
        }

        /// <summary>
        /// The value (the sum of the cells)
        /// </summary>
        public long Value
        {
            get
            {
                long v = 0;
                var c = Cells;
                for (int i = 0; i < c.Length; ++i)
                    v += Interlocked.Read(ref c[i].Value);
                return v;
            }
        }
    }
}
