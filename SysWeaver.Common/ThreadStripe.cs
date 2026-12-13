using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// A per thread number for striped counters (pick a slot with <c>Get() &amp; (slots - 1)</c>): every thread gets the next number the first time it asks,
    /// so threads that run at the same time (ex: the thread pool threads serving requests) use different slots, without an OS call
    /// (<see cref="Thread.GetCurrentProcessorId"/> calls the OS now and then, and was 2-3 % of a request under load).
    /// </summary>
    static class ThreadStripe
    {
        [ThreadStatic]
        static int Index;

        static int Next;

        /// <summary>
        /// The number of the current thread (never 0)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int Get()
        {
            var i = Index;
            if (i != 0)
                return i;
            return Assign();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int Assign()
        {
            var i = Interlocked.Increment(ref Next);
            if (i == 0)
                i = Interlocked.Increment(ref Next);
            Index = i;
            return i;
        }

        #region Owned

        /// <summary>
        /// The max number of owned indices (see <see cref="Owned"/>)
        /// </summary>
        public const int MaxOwned = 1024;

        /// <summary>
        /// An index in [0, <see cref="MaxOwned"/>) that no other live thread has (the lowest free one when the thread first asks), or -1 if all are taken.
        /// A slot picked with it is written by this thread only (no locked instruction needed, in a 64 bit process).
        /// The index is given back when the thread ends (when the thread's holder is finalized), so threads that come and go (the thread pool) don't use them up.
        /// </summary>
        public static int Owned
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var h = OwnedHolder;
                return h != null ? h.Index : AssignOwned();
            }
        }

        /// <summary>
        /// Keeps the owned index of a thread (only referenced by the thread static field): finalized after the thread ended, the index is then free again
        /// </summary>
        sealed class Holder
        {
            public Holder(int index)
            {
                Index = index;
            }

            public readonly int Index;

            ~Holder()
            {
                if (Index >= 0)
                    ReleaseOwned(Index);
            }
        }

        [ThreadStatic]
        static Holder OwnedHolder;

        static readonly bool[] OwnedTaken = new bool[MaxOwned];

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int AssignOwned()
        {
            int index = -1;
            var taken = OwnedTaken;
            lock (taken)
            {
                for (int i = 0; i < taken.Length; ++i)
                {
                    if (taken[i])
                        continue;
                    taken[i] = true;
                    index = i;
                    break;
                }
            }
            //  (a thread that got none keeps -1, it doesn't look again)
            OwnedHolder = new Holder(index);
            return index;
        }

        static void ReleaseOwned(int index)
        {
            var taken = OwnedTaken;
            lock (taken)
                taken[index] = false;
        }

        #endregion//Owned
    }
}
