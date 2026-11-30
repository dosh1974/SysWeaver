using System;
using System.Numerics;
using System.Threading;

namespace SysWeaver.Db
{
    /// <summary>
    /// A bounded, lock free pool of reusable instances that allocates nothing per rent / return (unlike <c>ObjectPool</c>, whose ConcurrentStack
    /// allocates a node per return: 32 - 64 bytes per pooled session / parameter set per operation).
    /// </summary>
    /// <remarks>
    /// A fixed array of slots: a rent takes an instance out of a slot with a compare exchange, a return puts it into an empty slot.
    /// The scan starts at a slot picked by the managed thread id, so threads mostly touch different slots. When every slot is empty a rent
    /// returns null (the caller creates an instance), when every slot is full a return drops the instance (the GC collects it): the memory kept
    /// is bounded by the slot count.
    /// Stack mode (big pools that are drained and refilled in bursts, ex: the parameter sets of a pipelined window of one statement per row):
    /// the scan starts at a shared top hint instead (rent below it, return at it), so draining / refilling n instances costs O(n) slot reads
    /// instead of O(n^2), and an approximate count makes a rent of an empty pool / a return to a full one O(1). The hint and the count are
    /// racy on purpose: the slots' compare exchange decides, the hint only picks where to look first.
    /// </remarks>
    internal sealed class DbFreeList<T> where T : class
    {
        /// <summary>
        /// Create a pool
        /// </summary>
        /// <param name="slots">Max number of pooled instances (rounded up to a power of two, at least 8)</param>
        /// <param name="stack">Stack mode (see the remarks)</param>
        public DbFreeList(int slots, bool stack = false)
        {
            var n = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(8, slots));
            Items = new T[n];
            Mask = n - 1;
            Stack = stack;
        }

        readonly T[] Items;
        readonly int Mask;
        readonly bool Stack;

        /// <summary>
        /// Stack mode: the approximate number of pooled instances (also the slot a return tries first)
        /// </summary>
        int Top;

        /// <summary>
        /// Take a pooled instance (null = none pooled, create one)
        /// </summary>
        public T Rent()
        {
            var items = Items;
            int start;
            if (Stack)
            {
                var top = Volatile.Read(ref Top);
                if (top <= 0)
                    return null;
                // downwards from the top: the most recently returned first
                for (var i = 0; i < items.Length; ++i)
                {
                    ref var slot = ref items[(top - 1 - i) & Mask];
                    var v = Volatile.Read(ref slot);
                    if (v != null && ReferenceEquals(Interlocked.CompareExchange(ref slot, null, v), v))
                    {
                        Interlocked.Decrement(ref Top);
                        return v;
                    }
                }
                return null;
            }
            start = Environment.CurrentManagedThreadId;
            for (var i = 0; i < items.Length; ++i)
            {
                ref var slot = ref items[(start + i) & Mask];
                var v = Volatile.Read(ref slot);
                if (v != null && ReferenceEquals(Interlocked.CompareExchange(ref slot, null, v), v))
                    return v;
            }
            return null;
        }

        /// <summary>
        /// Pool an instance (false = the pool is full, the instance is dropped)
        /// </summary>
        public bool Return(T v)
        {
            var items = Items;
            int start;
            if (Stack)
            {
                start = Volatile.Read(ref Top);
                if (start >= items.Length)
                    return false;
                if (start < 0)
                    start = 0;
                for (var i = 0; i < items.Length; ++i)
                {
                    ref var slot = ref items[(start + i) & Mask];
                    if (Volatile.Read(ref slot) == null && Interlocked.CompareExchange(ref slot, v, null) == null)
                    {
                        Interlocked.Increment(ref Top);
                        return true;
                    }
                }
                return false;
            }
            start = Environment.CurrentManagedThreadId;
            for (var i = 0; i < items.Length; ++i)
            {
                ref var slot = ref items[(start + i) & Mask];
                if (Volatile.Read(ref slot) == null && Interlocked.CompareExchange(ref slot, v, null) == null)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The slot count (for <see cref="Peek"/>)
        /// </summary>
        public int Capacity => Items.Length;

        /// <summary>
        /// The instance in slot i without taking it (null = empty; it may be rented right after: the caller synchronizes with it itself)
        /// </summary>
        public T Peek(int i) => Volatile.Read(ref Items[i]);

        /// <summary>
        /// Take every pooled instance out (dispose of a Database)
        /// </summary>
        public void Clear()
        {
            var items = Items;
            for (var i = 0; i < items.Length; ++i)
                if (Interlocked.Exchange(ref items[i], null) != null && Stack)
                    Interlocked.Decrement(ref Top);
        }
    }
}
