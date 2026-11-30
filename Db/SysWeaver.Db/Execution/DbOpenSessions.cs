using System;
using System.Collections.Generic;
using System.Threading;

namespace SysWeaver.Db
{
    /// <summary>
    /// The open sessions of a Database (diagnostics Active, the open count, dispose waits for them): intrusive doubly linked lists through
    /// <see cref="DbSession.OpenPrev"/> / <see cref="DbSession.OpenNext"/>, striped by the session id with one lock per stripe.
    /// Add / remove allocate nothing (a ConcurrentDictionary allocated a node per open).
    /// </summary>
    internal sealed class DbOpenSessions
    {
        const int Stripes = 16;

        readonly Lock[] Locks = CreateLocks();
        readonly DbSession[] Heads = new DbSession[Stripes];
        int TheCount;

        static Lock[] CreateLocks()
        {
            var l = new Lock[Stripes];
            for (var i = 0; i < l.Length; ++i)
                l[i] = new Lock();
            return l;
        }

        static int StripeOf(DbSession s) => (int)(s.SessionId & (Stripes - 1));

        /// <summary>
        /// Number of open sessions
        /// </summary>
        public int Count => Volatile.Read(ref TheCount);

        /// <summary>
        /// True when no session is open
        /// </summary>
        public bool IsEmpty => Count == 0;

        /// <summary>
        /// Add an opened session (its SessionId is set)
        /// </summary>
        public void Add(DbSession s)
        {
            var i = StripeOf(s);
            lock (Locks[i])
            {
                var h = Heads[i];
                s.OpenPrev = null;
                s.OpenNext = h;
                if (h != null)
                    h.OpenPrev = s;
                Heads[i] = s;
            }
            Interlocked.Increment(ref TheCount);
        }

        /// <summary>
        /// Remove a closing session (a session that isn't in the list is ignored)
        /// </summary>
        public void Remove(DbSession s)
        {
            var i = StripeOf(s);
            lock (Locks[i])
            {
                var p = s.OpenPrev;
                var n = s.OpenNext;
                if (p == null)
                {
                    if (!ReferenceEquals(Heads[i], s))
                        return;
                    Heads[i] = n;
                }
                else
                    p.OpenNext = n;
                if (n != null)
                    n.OpenPrev = p;
                s.OpenPrev = null;
                s.OpenNext = null;
            }
            Interlocked.Decrement(ref TheCount);
        }

        /// <summary>
        /// A copy of the open sessions
        /// </summary>
        public List<DbSession> Snapshot()
        {
            var l = new List<DbSession>(Count);
            for (var i = 0; i < Stripes; ++i)
                lock (Locks[i])
                {
                    for (var s = Heads[i]; s != null; s = s.OpenNext)
                        l.Add(s);
                }
            return l;
        }
    }
}
