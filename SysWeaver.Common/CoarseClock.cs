using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// A cheap UTC clock for times that don't need a high resolution (expiry times, last activity): about 1 ns per read instead of about 18 ns for <see cref="DateTime.UtcNow"/>.
    /// </summary>
    /// <remarks>
    /// The time is <see cref="DateTime.UtcNow"/> read at most once per <see cref="RebaseMs"/> plus the <see cref="Environment.TickCount64"/> time since then.
    /// The value is at most the tick count resolution (about 16 ms on Windows) behind <see cref="DateTime.UtcNow"/>, and a change of the system clock is seen within <see cref="RebaseMs"/>.
    /// Thread safe.
    /// </remarks>
    public static class CoarseClock
    {
        /// <summary>
        /// The real clock is read again after this many milliseconds
        /// </summary>
        public const long RebaseMs = 1000;

        sealed class Base
        {
            public Base(long utc, long tick)
            {
                Utc = utc;
                Tick = tick;
            }
            public readonly long Utc;
            public readonly long Tick;
        }

        static Base B = new Base(DateTime.UtcNow.Ticks, Environment.TickCount64);

        /// <summary>
        /// The current UTC time in ticks (same as <c>DateTime.UtcNow.Ticks</c> with a lower resolution)
        /// </summary>
        public static long UtcNowTicks
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var t = Environment.TickCount64;
                var b = Volatile.Read(ref B);
                var d = t - b.Tick;
                if ((ulong)d >= RebaseMs)
                    return Rebase(t);
                return b.Utc + d * TimeSpan.TicksPerMillisecond;
            }
        }

        /// <summary>
        /// The current UTC time (same as <see cref="DateTime.UtcNow"/> with a lower resolution)
        /// </summary>
        public static DateTime UtcNow => new DateTime(UtcNowTicks, DateTimeKind.Utc);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static long Rebase(long tick)
        {
            var u = DateTime.UtcNow.Ticks;
            Volatile.Write(ref B, new Base(u, tick));
            return u;
        }
    }
}
