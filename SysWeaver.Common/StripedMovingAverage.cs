using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// A <see cref="MovingAverage"/> for values that are added by many threads at once (ex: one value per http request): one moving average per processor (at most 16, picked per thread),
    /// summed when read, so that concurrent adds on different cores don't wait for the same lock (or write the same cache line).
    /// </summary>
    /// <remarks>
    /// The stats are the same as the stats of one <see cref="MovingAverage"/> that got all the values (sum, count and time window are added up / shared),
    /// up to the time resolution of the parts. Thread safe.
    /// </remarks>
    public sealed class StripedMovingAverage
    {
        /// <summary>
        /// Create a moving average
        /// </summary>
        /// <param name="averageOverDuration">The duration of the time window, must be positive</param>
        public StripedMovingAverage(TimeSpan averageOverDuration)
        {
            var n = (int)Math.Min(16, BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, Environment.ProcessorCount)));
            var p = new MovingAverage[n];
            //  Spacers between the parts (and before the first and after the last): parts allocated one after the other share cache lines (false sharing),
            //  16 threads, one Add each: 55 ns -> 15 ns per Add (the same as a private instance per thread). The GC keeps the order of live objects, so they stay apart.
            var pad = new Object[n + 1];
            for (int i = 0; i < n; ++i)
            {
                pad[i] = new Byte[CacheLinePad];
                p[i] = new MovingAverage(averageOverDuration, MilliSecondClock.Instance);
            }
            pad[n] = new Byte[CacheLinePad];
            Parts = p;
            Pad = pad;
        }

        readonly MovingAverage[] Parts;
        /// <summary>
        /// Keeps the spacer arrays alive (see the constructor)
        /// </summary>
        readonly Object[] Pad;

        /// <summary>
        /// The size of a spacer array, two 64 byte cache lines plus the array header (the adjacent line prefetcher fetches pairs of lines)
        /// </summary>
        const int CacheLinePad = 128 + 32;

        /// <summary>
        /// The time stamps of the parts: <see cref="Environment.TickCount64"/> (ms, a cheap read) instead of the stop watch (a QueryPerformanceCounter per add).
        /// Enough for a moving average: the values are merged in <see cref="MovingAverage.Resolution"/> steps per window (ex: 15 ms for 15 s).
        /// </summary>
        sealed class MilliSecondClock : TimeProvider
        {
            public static readonly MilliSecondClock Instance = new MilliSecondClock();
            public override long TimestampFrequency => 1000;
            public override long GetTimestamp() => Environment.TickCount64;
        }

        /// <summary>
        /// The duration of the time window
        /// </summary>
        public TimeSpan Duration => Parts[0].Duration;

        /// <summary>
        /// Add a value (to the part of the current thread, see <see cref="ThreadStripe"/>)
        /// </summary>
        /// <param name="value">The value</param>
        public void Add(decimal value)
        {
            var p = Parts;
            p[ThreadStripe.Get() & (p.Length - 1)].Add(value);
        }

        /// <summary>
        /// Get the sum and count of the values in the time window, and the duration of the window in ticks (shorter than the duration right after the creation)
        /// </summary>
        public void GetData(out decimal sum, out int count, out long dt)
        {
            sum = 0;
            count = 0;
            dt = 0;
            foreach (var x in Parts)
            {
                x.GetData(out var s, out var c, out var d);
                sum += s;
                count += c;
                //  (the parts were created at the same time: the same window)
                if (d > dt)
                    dt = d;
            }
        }

        /// <summary>
        /// Get stats, the same as <see cref="MovingAverage.GetStats(string, string, string, string, string, string, string, string)"/>
        /// </summary>
        /// <param name="system">Name of the system</param>
        /// <param name="prefix">Optional prefix for this moving average</param>
        /// <param name="countName">Name of the values per second stats, null = use default, set to "" to exclude count stats</param>
        /// <param name="avgName">Name of the average value stats, null = use default, set to "" to exclude average value stats</param>
        /// <param name="volumeName">Name of the volume stats, null = use default, set to "" to exclude volume stats</param>
        /// <param name="countDesc">Description of the values per second stats, null = use default, set to "" to exclude count stats</param>
        /// <param name="valueDesc">Description of the average value stats, null = use default, set to "" to exclude average value stats</param>
        /// <param name="volumeDesc">Description of the volume stats, null = use default, set to "" to exclude volume stats</param>
        /// <returns>The stats</returns>
        public IEnumerable<Stats> GetStats(String system, String prefix = null, String countName = null, String avgName = null, String volumeName = null, String countDesc = null, String valueDesc = null, String volumeDesc = null)
        {
            GetData(out var sum, out var count, out var dt);
            return Parts[0].GetStats(sum, count, dt, system, prefix, countName, avgName, volumeName, countDesc, valueDesc, volumeDesc);
        }
    }
}
