using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// A live stream: something inserts data (<see cref="SetInit"/> and <see cref="Push"/>), any number of clients read it (<see cref="Download"/>, <see cref="Wait"/>).
    /// Keeps the most recent data (limited by time and size), a client that falls too far behind continues at the latest key frame. Never blocks the pusher.
    /// Thread safe (one pusher at a time).
    /// </summary>
    public sealed class MediaStream : IDisposable
    {
        /// <summary>
        /// Create a stream (streams that should be served are created using <see cref="MediaStreamService.AddStream"/>)
        /// </summary>
        /// <param name="config">The definition of the stream</param>
        public MediaStream(MediaStreamConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (!Guid.TryParse(config.Id, out var id) || (id == Guid.Empty))
                throw new ArgumentException("The id of a media stream must be a guid, found " + (config.Id ?? "null").ToQuoted(), nameof(config));
            Id = id;
            Name = String.IsNullOrWhiteSpace(config.Name) ? id.ToString("D") : config.Name.Trim();
            Auth = config.Auth == null ? null : Authorization.GetRequiredTokens(config.Auth);
            MaxBytes = Math.Max(1, config.BufferMb) * (1L << 20);
            MaxAgeMs = Math.Max(1, config.BufferSeconds) * 1000;
            MaxLagMs = Math.Max(0.5, config.MaxLagSeconds) * 1000;
            Config = config;
        }

        internal readonly MediaStreamConfig Config;

        /// <summary>
        /// The id
        /// </summary>
        public readonly Guid Id;

        /// <summary>
        /// The display name
        /// </summary>
        public readonly String Name;

        /// <summary>
        /// The tokens required to view the stream (null = public, empty = any signed in user, else any of the tokens)
        /// </summary>
        public readonly IReadOnlyList<String> Auth;

        /// <summary>
        /// Identifies this instance of the stream: chunk ids are only valid together with it (they start over when the server restarts)
        /// </summary>
        public readonly String Epoch = Guid.NewGuid().ToString("N").Substring(0, 12);

        readonly long MaxBytes;
        readonly double MaxAgeMs;
        readonly double MaxLagMs;

        static readonly double StartMs = (DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds;
        static readonly long StartStamp = Stopwatch.GetTimestamp();

        /// <summary>
        /// The clock of the streams: milliseconds since 1970-01-01 UTC, never goes backwards (not changed when the system time is)
        /// </summary>
        public static double Now => StartMs + Stopwatch.GetElapsedTime(StartStamp).TotalMilliseconds;

        #region State

        readonly Object Lock = new Object();

        //  The chunks as a ring buffer: ids [FirstId, FirstId + Count)
        MediaStreamChunk[] Ring = new MediaStreamChunk[256];
        int Head;
        int Count;
        long FirstId = 1;
        long Bytes;
        //  The latest key frame, 0 if there is none in the buffer
        long KeyId;

        MediaStreamInit CurrentInit;
        double InternalEndTime;
        long TotalBytes;
        long TotalChunks;
        double LastPush;

        TaskCompletionSource Changed = NewSignal();

        static TaskCompletionSource NewSignal() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        MediaStreamChunk At(long id) => Ring[(int)((Head + (id - FirstId)) & (Ring.Length - 1))];

        long LastIdLocked => FirstId + Count - 1;

        /// <summary>
        /// New viewers don't get data when nothing was pushed for this long: something old would look like a live picture
        /// </summary>
        const double StaleMs = 5000;

        /// <summary>
        /// Where a new viewer starts, 0 = has to wait
        /// </summary>
        long StartIdLocked => (KeyId != 0) && ((Now - LastPush) < StaleMs) ? KeyId : 0;

        /// <summary>
        /// What the stream is doing
        /// </summary>
        public MediaStreamStates State { get; private set; }

        /// <summary>
        /// A text for the viewers that explains the state (null for none)
        /// </summary>
        public String StateText { get; private set; }

        /// <summary>
        /// Increased when the state changes
        /// </summary>
        public int StateVersion => Volatile.Read(ref InternalStateVersion);

        int InternalStateVersion;

        /// <summary>
        /// True when the stream has been removed (or the service is stopping)
        /// </summary>
        public bool IsClosed => Volatile.Read(ref Closed);

        bool Closed;

        /// <summary>
        /// The description of the current media (null if there is none yet)
        /// </summary>
        public MediaStreamInit Init => Volatile.Read(ref CurrentInit);

        /// <summary>
        /// The end of the time line in seconds (where the next pushed media should begin)
        /// </summary>
        public double EndTime
        {
            get
            {
                lock (Lock)
                    return InternalEndTime;
            }
        }

        /// <summary>
        /// The id of the latest chunk (0 if nothing has been pushed)
        /// </summary>
        public long LastId
        {
            get
            {
                lock (Lock)
                    return LastIdLocked;
            }
        }

        /// <summary>
        /// Number of chunks, bytes and seconds in the buffer and the total number of bytes and chunks pushed
        /// </summary>
        public (int Chunks, long Bytes, double Seconds, long TotalBytes, long TotalChunks, double LastPush) GetBufferInfo()
        {
            lock (Lock)
            {
                var c = Count;
                return (c, Bytes, c <= 0 ? 0 : InternalEndTime - At(FirstId).MediaTime, TotalBytes, TotalChunks, LastPush);
            }
        }

        #endregion//State

        #region Insert

        void Signal()
        {
            var s = Changed;
            Changed = NewSignal();
            s.TrySetResult();
        }

        /// <summary>
        /// Set what the stream is doing (sent to the viewers)
        /// </summary>
        /// <param name="state">The state</param>
        /// <param name="text">A text for the viewers (must not contain secrets, ex: the address of a camera)</param>
        public void SetState(MediaStreamStates state, String text = null)
        {
            lock (Lock)
            {
                if ((State == state) && String.Equals(StateText, text, StringComparison.Ordinal))
                    return;
                State = state;
                StateText = text;
                Interlocked.Increment(ref InternalStateVersion);
                Signal();
            }
        }

        /// <summary>
        /// Set the description of the media that is pushed after this. Nothing changes if it's the same as the current.
        /// </summary>
        /// <param name="mime">The mime type with codecs, ex: "video/mp4; codecs=\"avc1.64001F\""</param>
        /// <param name="data">The initialization segment (fragmented mp4: ftyp + moov), must not be modified after the call</param>
        public void SetInit(String mime, ReadOnlyMemory<Byte> data)
        {
            ArgumentException.ThrowIfNullOrEmpty(mime);
            if (data.IsEmpty)
                throw new ArgumentException("No data", nameof(data));
            lock (Lock)
            {
                var c = CurrentInit;
                if ((c != null) && String.Equals(c.Mime, mime, StringComparison.Ordinal) && c.Data.Span.SequenceEqual(data.Span))
                    return;
                Volatile.Write(ref CurrentInit, new MediaStreamInit { Index = (c?.Index ?? 0) + 1, Mime = mime, Data = data });
                //  New viewers can't start before the next key frame (the first with the new description)
                KeyId = 0;
            }
        }

        /// <summary>
        /// Insert media data at the end of the stream
        /// </summary>
        /// <param name="data">The media segment (mp4 fragments: moof + mdat), must not be modified after the call</param>
        /// <param name="isKey">True if a decoder can start here (the video begins with a key frame)</param>
        /// <param name="mediaTime">The time of the first frame on the time line of the stream (<see cref="EndTime"/> to continue without a gap)</param>
        /// <param name="duration">The duration in seconds</param>
        /// <param name="isHeld">True if the duration is the longest possible and the next data may begin earlier, see <see cref="MediaStreamChunk.IsHeld"/></param>
        /// <returns>The id of the data, 0 if it was ignored (the stream is closed)</returns>
        public long Push(ReadOnlyMemory<Byte> data, bool isKey, double mediaTime, double duration, bool isHeld = false)
        {
            var len = data.Length;
            if (len <= 0)
                throw new ArgumentException("No data", nameof(data));
            var now = Now;
            lock (Lock)
            {
                var init = CurrentInit ?? throw new InvalidOperationException("SetInit must be called before any media is pushed");
                if (Closed)
                    return 0;
                var ring = Ring;
                if (Count == ring.Length)
                {
                    var n = new MediaStreamChunk[Count << 1];
                    for (int i = 0; i < Count; ++i)
                        n[i] = ring[(Head + i) & (ring.Length - 1)];
                    Ring = ring = n;
                    Head = 0;
                }
                var id = FirstId + Count;
                ring[(Head + Count) & (ring.Length - 1)] = new MediaStreamChunk
                {
                    Id = id,
                    Data = data,
                    Init = init,
                    IsKey = isKey,
                    MediaTime = mediaTime,
                    Duration = duration,
                    IsHeld = isHeld,
                    PushTime = now,
                };
                ++Count;
                Bytes += len;
                TotalBytes += len;
                ++TotalChunks;
                LastPush = now;
                if (isKey)
                    KeyId = id;
                var end = mediaTime + duration;
                if (end > InternalEndTime)
                    InternalEndTime = end;
                Trim(now);
                Signal();
                return id;
            }
        }

        /// <summary>
        /// Remove all data (the ids and the time line go on), ex: when a source is started again
        /// </summary>
        public void Clear()
        {
            lock (Lock)
            {
                FirstId += Count;
                Array.Clear(Ring);
                Head = 0;
                Count = 0;
                Bytes = 0;
                KeyId = 0;
            }
        }

        /// <summary>
        /// Remove old data: older than the limit (but never from the latest key frame on, new viewers start there), or whatever is needed for the size limit
        /// </summary>
        void Trim(double now)
        {
            while (Count > 1)
            {
                var c = Ring[Head];
                var tooBig = Bytes > MaxBytes;
                if (!tooBig)
                {
                    if ((now - c.PushTime) <= MaxAgeMs)
                        return;
                    if ((KeyId != 0) && (c.Id >= KeyId))
                        return;
                }
                Ring[Head] = null;
                Head = (Head + 1) & (Ring.Length - 1);
                --Count;
                ++FirstId;
                Bytes -= c.Data.Length;
                if (c.Id == KeyId)
                    KeyId = 0;
            }
        }

        #endregion//Insert

        #region Read

        /// <summary>
        /// Get the data after an id.
        /// </summary>
        /// <param name="lastId">The last id that the client has (0 to start: at the latest key frame)</param>
        /// <param name="epoch">The <see cref="Epoch"/> that the id is from, null if it's known to be from this instance. Another epoch is the same as starting</param>
        /// <param name="maxBytes">Stop after this many bytes (at least one chunk is returned if there is any)</param>
        /// <returns>The data, <see cref="MediaStreamDownload.LastId"/> is the id to use the next time</returns>
        public MediaStreamDownload Download(long lastId, String epoch = null, int maxBytes = 1 << 20)
        {
            if ((epoch != null) && !String.Equals(epoch, Epoch, StringComparison.Ordinal))
                lastId = 0;
            lock (Lock)
            {
                var last = LastIdLocked;
                bool jump = false;
                var next = lastId + 1;
                if ((lastId <= 0) || (next < FirstId) || (lastId > last))
                {
                    next = StartIdLocked;
                    if (next == 0)
                        return new MediaStreamDownload([], 0, false);
                    jump = true;
                }
                else
                {
                    if (next > last)
                        return new MediaStreamDownload([], lastId, false);
                    //  Too far behind: continue at the latest key frame (if that is ahead)
                    if ((KeyId > next) && ((Now - At(next).PushTime) > MaxLagMs))
                    {
                        next = KeyId;
                        jump = true;
                    }
                }
                int count = 0;
                long size = 0;
                for (var i = next; i <= last; ++i)
                {
                    size += At(i).Data.Length;
                    if ((count > 0) && (size > maxBytes))
                        break;
                    ++count;
                }
                var r = new MediaStreamChunk[count];
                for (int i = 0; i < count; ++i)
                    r[i] = At(next + i);
                return new MediaStreamDownload(r, next + count - 1, jump);
            }
        }

        /// <summary>
        /// True if there is something to get with <see cref="Download"/>
        /// </summary>
        bool HaveDataLocked(long lastId)
        {
            var last = LastIdLocked;
            if ((lastId <= 0) || ((lastId + 1) < FirstId) || (lastId > last))
                return StartIdLocked != 0;
            return lastId < last;
        }

        /// <summary>
        /// Wait for something new: data after an id, a new state or that the stream is closed
        /// </summary>
        /// <param name="lastId">The last id that the client has</param>
        /// <param name="stateVersion">The <see cref="StateVersion"/> that the client knows</param>
        /// <param name="timeoutMs">The maximum time to wait</param>
        /// <param name="cancel">Cancels the wait (returns false)</param>
        /// <returns>True if there is something new</returns>
        public async Task<bool> Wait(long lastId, int stateVersion, int timeoutMs, CancellationToken cancel = default)
        {
            var end = Now + timeoutMs;
            for (; ; )
            {
                Task t;
                lock (Lock)
                {
                    if (Closed || (InternalStateVersion != stateVersion) || HaveDataLocked(lastId))
                        return true;
                    t = Changed.Task;
                }
                var left = end - Now;
                if ((left <= 0) || cancel.IsCancellationRequested)
                    return false;
                try
                {
                    await t.WaitAsync(TimeSpan.FromMilliseconds(left), cancel).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return false;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }

        #endregion//Read

        #region Viewers

        internal sealed class Viewer
        {
            public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
            public double LastSeen;
            public bool Active;
        }

        readonly ConcurrentDictionary<String, Viewer> Viewers = new(StringComparer.Ordinal);

        /// <summary>
        /// The time (see <see cref="Now"/>) that there was a viewer
        /// </summary>
        internal double LastViewed => Volatile.Read(ref InternalLastViewed);

        double InternalLastViewed = -1e12;

        /// <summary>
        /// A viewer is forgotten this long after its last request
        /// </summary>
        const double ViewerTimeoutMs = 5000;

        /// <summary>
        /// The number of viewers
        /// </summary>
        public int ViewerCount
        {
            get
            {
                int c = 0;
                var old = Now - ViewerTimeoutMs;
                foreach (var x in Viewers)
                    if (x.Value.Active || (x.Value.LastSeen > old))
                        ++c;
                return c;
            }
        }

        /// <summary>
        /// A viewer starts a request, an earlier request of the same viewer is ended (its connection is dead or abandoned)
        /// </summary>
        internal Viewer EnterViewer(String key)
        {
            var v = new Viewer { Active = true, LastSeen = Now };
            Viewer old = null;
            Viewers.AddOrUpdate(key, v, (_, o) =>
            {
                old = o;
                return v;
            });
            if ((old != null) && old.Active)
                old.Cancel.Cancel();
            Volatile.Write(ref InternalLastViewed, Now);
            return v;
        }

        /// <summary>
        /// A viewer says that it's gone
        /// </summary>
        internal void RemoveViewer(String key)
        {
            if (Viewers.TryRemove(key, out var v))
                v.Cancel.Cancel();
        }

        internal void LeaveViewer(Viewer v)
        {
            var now = Now;
            v.LastSeen = now;
            v.Active = false;
            Volatile.Write(ref InternalLastViewed, now);
        }

        /// <summary>
        /// Forget viewers that are gone, call it now and then
        /// </summary>
        /// <returns>True if there are viewers</returns>
        internal bool PruneViewers()
        {
            var old = Now - ViewerTimeoutMs;
            bool any = false;
            foreach (var x in Viewers)
            {
                if (x.Value.Active || (x.Value.LastSeen > old))
                    any = true;
                else
                    Viewers.TryRemove(x);
            }
            if (any)
                Volatile.Write(ref InternalLastViewed, Now);
            return any;
        }

        #endregion//Viewers

        /// <inheritdoc/>
        public override string ToString() => String.Concat(Name.ToQuoted(), " [", Id.ToString("D"), "] ", State.ToString());

        /// <summary>
        /// Close the stream, all viewers are told that it ended
        /// </summary>
        public void Dispose()
        {
            lock (Lock)
            {
                if (Closed)
                    return;
                Volatile.Write(ref Closed, true);
                State = MediaStreamStates.Ended;
                Interlocked.Increment(ref InternalStateVersion);
                Signal();
            }
        }
    }
}
