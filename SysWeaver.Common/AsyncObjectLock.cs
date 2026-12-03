using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{

    /// <summary>
    /// Lock access per object (key), only one holder can have the lock for a given key at a time, different keys are independent.
    /// </summary>
    /// <typeparam name="T">The type of the objects (keys) to lock on</typeparam>
    /// <remarks>
    /// The lock is not re-entrant, locking the same key again while holding it will wait forever.
    /// A waiter spins shortly and then waits to be woken when the lock of the key is released (all waiters of the key are woken and try to take it),
    /// so the lock is not fair and is intended for low contention scenarios. Taking a free lock doesn't allocate.
    /// </remarks>
    public sealed class AsyncObjectLock<T>
    {
        readonly LowAllocConcurrentDictionary<T, long> Locks;

        /// <summary>
        /// Used to create a unique value for every lock taken, so that a handle can only release the lock that it took
        /// </summary>
        long Counter;

        /// <summary>
        /// Create a new object lock
        /// </summary>
        /// <param name="comparer">The comparer to use for the objects (keys), null to use the default equality comparer</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public AsyncObjectLock(IEqualityComparer<T> comparer = null)
        {
            comparer = comparer ?? EqualityComparer<T>.Default;
            Locks = new LowAllocConcurrentDictionary<T, long>(comparer);
            Waiters = new Dictionary<T, List<TaskCompletionSource>>(comparer);
        }

        /// <summary>
        /// The waiters per key (locked on itself), woken when the lock of the key is released
        /// </summary>
        readonly Dictionary<T, List<TaskCompletionSource>> Waiters;

        /// <summary>
        /// The number of waiters (of all keys), so that a release doesn't have to take the waiter lock when no one is waiting
        /// </summary>
        int WaiterCount;

        /// <summary>
        /// Release a lock (only if it's still owned by the handle), and wake anyone waiting for it
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Free(T obj, long token)
        {
            if (!Locks.Remove(new KeyValuePair<T, long>(obj, token)))
                return;
            //  The removal must be visible before the waiter count is read (a waiter registers before it tries to take the lock)
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref WaiterCount) != 0)
                WakeWaiters(obj);
        }

        /// <summary>
        /// Wake all waiters of a key (they try to take the lock, the ones that fail wait again)
        /// </summary>
        void WakeWaiters(T obj)
        {
            List<TaskCompletionSource> l;
            var w = Waiters;
            lock (w)
            {
                if (!w.Remove(obj, out l))
                    return;
                Interlocked.Add(ref WaiterCount, -l.Count);
            }
            foreach (var x in l)
                x.TrySetResult();
        }

        /// <summary>
        /// Register a waiter for a key
        /// </summary>
        TaskCompletionSource AddWaiter(T obj)
        {
            var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var w = Waiters;
            lock (w)
            {
                if (!w.TryGetValue(obj, out var l))
                    w.Add(obj, l = new List<TaskCompletionSource>(2));
                l.Add(t);
                Interlocked.Increment(ref WaiterCount);
            }
            return t;
        }

        /// <summary>
        /// Remove a waiter that got the lock without being woken (if it's still registered)
        /// </summary>
        void RemoveWaiter(T obj, TaskCompletionSource t)
        {
            var w = Waiters;
            lock (w)
            {
                if (!w.TryGetValue(obj, out var l))
                    return;
                if (!l.Remove(t))
                    return;
                Interlocked.Decrement(ref WaiterCount);
                if (l.Count == 0)
                    w.Remove(obj);
            }
        }

        /// <summary>
        /// Wait for the lock of an object to be taken
        /// </summary>
        /// <param name="obj">The object (key) to lock on</param>
        /// <returns>A handle that must be disposed to release the lock</returns>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null</exception>
        /// <remarks>If the lock is free, the returned value task is already completed and no memory is allocated</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask<AsyncObjectLockHandle<T>> LockAsync(T obj)
        {
            var token = Interlocked.Increment(ref Counter);
            return Locks.TryAdd(obj, token) ? ValueTask.FromResult(new AsyncObjectLockHandle<T>(obj, this, token)) : InternalLockAsync(obj, token);
        }

        async ValueTask<AsyncObjectLockHandle<T>> InternalLockAsync(T obj, long token)
        {
            var l = Locks;
            await Task.Yield();
            if (l.TryAdd(obj, token))
                return new AsyncObjectLockHandle<T>(obj, this, token);
            var sw = new SpinWait();
            for (int i = 0; i < 32; ++ i)
            {
                sw.SpinOnce();
                if (l.TryAdd(obj, token))
                    return new AsyncObjectLockHandle<T>(obj, this, token);
            }
            //  Wait to be woken by a release: register first and then try again, so that a release in between is never missed
            while (true)
            {
                var t = AddWaiter(obj);
                if (l.TryAdd(obj, token))
                {
                    RemoveWaiter(obj, t);
                    return new AsyncObjectLockHandle<T>(obj, this, token);
                }
                await t.Task.ConfigureAwait(false);
                if (l.TryAdd(obj, token))
                    return new AsyncObjectLockHandle<T>(obj, this, token);
            }
        }


        /// <summary>
        /// Try to take the lock of an object, without waiting
        /// </summary>
        /// <param name="obj">The object (key) to lock on</param>
        /// <param name="handle">If successful, a handle that must be disposed to release the lock, else a default handle (that does nothing when disposed)</param>
        /// <returns>True if the lock was taken</returns>
        /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryLock(T obj, out AsyncObjectLockHandle<T> handle)
        {
            var token = Interlocked.Increment(ref Counter);
            var r = Locks.TryAdd(obj, token);
            handle = r ? new AsyncObjectLockHandle<T>(obj, this, token) : default;
            return r;
        }


    }

    /// <summary>
    /// A handle to a lock taken by <see cref="AsyncObjectLock{T}"/>, dispose it to release the lock.
    /// </summary>
    /// <typeparam name="T">The type of the objects (keys) to lock on</typeparam>
    /// <remarks>
    /// Disposing a handle more than once (or disposing a copy of it) is safe, only the first dispose releases the lock (a lock taken later by someone else is never released).
    /// Disposing a default handle does nothing.
    /// </remarks>
    public readonly struct AsyncObjectLockHandle<T> : IDisposable
    {
#if DEBUG
        /// <summary>
        /// Debug builds only: describes the locked value.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => "Lock for " + V;
#endif//DEBUG

        /// <summary>
        /// Create an empty handle (disposing it does nothing)
        /// </summary>
        public AsyncObjectLockHandle()
        {
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal AsyncObjectLockHandle(T t, AsyncObjectLock<T> owner, long token)
        {
            V = t;
            Owner = owner;
            Token = token;
        }

        readonly T V;
        readonly AsyncObjectLock<T> Owner;
        readonly long Token;

        /// <summary>
        /// Release the lock (if this handle still owns it)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
            => Owner?.Free(V, Token);


    }



}
