using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.MicroService.MediaStreamSource;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Live media streams for browsers, ex: security cameras. Every stream has a guid and is served at "streams/[guid]" to the viewers that it allows,
    /// the player is "mediaStream/StreamView.html?id=[guid]" (or mediaStream/stream_player.js in any page).
    /// </summary>
    [IsMicroService]
    [WebApiUrl("../mediaStream")]
    [WebMenuEmbedded(null, "MediaStreams", "Live streams", "mediaStream/Streams.html", "Watch the live streams (cameras) that you have access to", "../icons/display.svg", 50, null, false, nameof(HaveStreams))]
    public sealed class MediaStreamService : IHttpServerModule, IHaveStats, IDisposable
    {
        /// <summary>
        /// The streams are served below this url
        /// </summary>
        public const String Prefix = "streams/";

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">Gets the messages (may be null)</param>
        /// <param name="p">The parameters, null = no streams</param>
        public MediaStreamService(ServiceManager manager, MediaStreamParams p = null)
        {
            p = p ?? new MediaStreamParams();
            Msg = manager;
            MaxViewers = Math.Max(1, p.MaxViewers);
            MaxResponseMs = Math.Max(5, p.MaxResponseSeconds) * 1000;
            try
            {
                foreach (var x in p.Streams.Nullable())
                    AddStream(x);
            }
            catch
            {
                Dispose();
                throw;
            }
            Maintenance = new PeriodicTask(Maintain, 1000);
        }

        readonly IMessageHost Msg;
        readonly int MaxViewers;
        internal readonly int MaxResponseMs;
        readonly PeriodicTask Maintenance;

        sealed class Entry
        {
            public MediaStream Stream;
            public MediaStreamHandler Handler;
            public IMediaStreamSource Source;
        }

        readonly ConcurrentDictionary<Guid, Entry> Streams = new();

        /// <inheritdoc/>
        public override string ToString()
        {
            var c = Streams.Count;
            return String.Concat(c, c == 1 ? " stream: " : " streams: ", String.Join(", ", Streams.Values.Select(x => x.Stream.Name.ToQuoted())));
        }

        #region Streams

        /// <summary>
        /// Add a stream
        /// </summary>
        /// <param name="config">The definition. Without a <see cref="MediaStreamConfig.Source"/> the caller pushes the data to the returned stream</param>
        /// <param name="createSource">Optionally creates a custom source for the stream (used instead of <see cref="MediaStreamConfig.Source"/>)</param>
        /// <returns>The stream</returns>
        public MediaStream AddStream(MediaStreamConfig config, Func<MediaStream, IMediaStreamSource> createSource = null)
        {
            var s = new MediaStream(config);
            var e = new Entry
            {
                Stream = s,
                Handler = new MediaStreamHandler(this, s),
                Source = createSource != null ? createSource(s) : config.Source == null ? null : config.Source.CreateSource(s, Msg),
            };
            if (Volatile.Read(ref Disposed) || !Streams.TryAdd(s.Id, e))
            {
                e.Source?.Dispose();
                s.Dispose();
                ObjectDisposedException.ThrowIf(Volatile.Read(ref Disposed), this);
                throw new ArgumentException("There is already a media stream with the id " + s.Id.ToString("D"), nameof(config));
            }
            if (config.AlwaysOn)
                e.Source?.Start();
            //  Disposed at the same time: it may have missed this stream
            if (Volatile.Read(ref Disposed))
            {
                RemoveStream(s.Id);
                throw new ObjectDisposedException(nameof(MediaStreamService));
            }
            return s;
        }

        /// <summary>
        /// Remove a stream, the viewers are told that it ended
        /// </summary>
        /// <param name="id">The id</param>
        /// <returns>True if it was removed, false if there is no such stream</returns>
        public bool RemoveStream(Guid id)
        {
            if (!Streams.TryRemove(id, out var e))
                return false;
            e.Stream.Dispose();
            e.Source?.Dispose();
            return true;
        }

        /// <summary>
        /// Get a stream
        /// </summary>
        /// <param name="id">The id</param>
        /// <returns>The stream, null if not found</returns>
        public MediaStream GetStream(Guid id) => Streams.TryGetValue(id, out var e) ? e.Stream : null;

        /// <summary>
        /// Start and stop the sources depending on the viewers
        /// </summary>
        bool Maintain()
        {
            var now = MediaStream.Now;
            foreach (var x in Streams)
            {
                var e = x.Value;
                var s = e.Stream;
                var viewers = s.PruneViewers();
                var src = e.Source;
                if (src == null)
                    continue;
                if (viewers || s.Config.AlwaysOn)
                {
                    //  (a file that ended isn't restarted)
                    if (s.State != MediaStreamStates.Ended)
                        src.Start();
                    continue;
                }
                if (src.IsRunning && ((now - s.LastViewed) > Math.Max(0, s.Config.IdleSeconds) * 1000.0))
                    src.Stop();
            }
            return true;
        }

        #endregion//Streams

        #region Viewers

        int Viewers;
        long SentBytes;
        long SentChunks;
        long TotalRequests;
        long Refused;

        internal bool CanView()
        {
            if (Volatile.Read(ref Viewers) < MaxViewers)
                return true;
            Interlocked.Increment(ref Refused);
            return false;
        }

        internal void OnEnter(MediaStream s)
        {
            Interlocked.Increment(ref Viewers);
            Interlocked.Increment(ref TotalRequests);
            if (Streams.TryGetValue(s.Id, out var e) && (s.State != MediaStreamStates.Ended))
                e.Source?.Start();
        }

        internal void OnLeave() => Interlocked.Decrement(ref Viewers);

        internal void OnSent(MediaStreamChunk[] chunks)
        {
            long b = 0;
            foreach (var x in chunks)
                b += x.Data.Length;
            Interlocked.Add(ref SentBytes, b);
            Interlocked.Add(ref SentChunks, chunks.Length);
        }

        /// <inheritdoc/>
        public IEnumerable<Stats> GetStats()
        {
            const String sys = nameof(MediaStreamService);
            yield return new Stats(sys, "Streams", Streams.Count, "The number of media streams");
            yield return new Stats(sys, "Running", Streams.Count(x => x.Value.Source?.IsRunning ?? false), "The number of media streams with a running source");
            yield return new Stats(sys, "Viewers", Volatile.Read(ref Viewers), "The number of open viewer connections");
            yield return new Stats(sys, "Requests", Interlocked.Read(ref TotalRequests), "The number of stream requests");
            yield return new Stats(sys, "Refused", Interlocked.Read(ref Refused), "The number of stream requests that were refused because of the maximum number of viewers");
            yield return new Stats(sys, "Sent", Interlocked.Read(ref SentBytes), "The amount of media data sent to viewers", new TableDataByteSizeAttribute());
        }

        #endregion//Viewers

        #region Http

        /// <inheritdoc/>
        public String[] OnlyForPrefixes => [Prefix];

        /// <inheritdoc/>
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            var u = context.LocalUrl.AsSpan();
            if (!u.StartsWith(Prefix, StringComparison.Ordinal))
                return null;
            if (!Guid.TryParse(u.Slice(Prefix.Length), out var id))
                return null;
            return Streams.TryGetValue(id, out var e) ? e.Handler : null;
        }

        /// <inheritdoc/>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(String root = null)
        {
            if (root == "")
                return [new HttpServerEndPoint(Prefix.TrimEnd('/'), "[Implicit Folder] from " + nameof(MediaStreamService), HttpServerTools.StartedTime, HttpServerTools.StartedETag)];
            if ((root == null) || (root == Prefix))
                return Streams.Values.Select(x => x.Handler);
            return HttpServerTools.NoEndPoints;
        }

        #endregion//Http

        #region Api

        /// <summary>
        /// A stream that a user can watch
        /// </summary>
        public sealed class StreamInfo
        {
            /// <summary>
            /// The id (a guid), the data is at "streams/[Id]"
            /// </summary>
            public String Id;

            /// <summary>
            /// The display name
            /// </summary>
            public String Name;

            /// <summary>
            /// What it's doing: "Idle" (starts when someone watches it), "Connecting", "Live", "Offline" or "Ended"
            /// </summary>
            public String State;
        }

        static bool CanWatch(HttpServerRequest request, MediaStream s) => (s.Auth == null) || (request?.Session?.IsValid(s.Auth) ?? false);

        /// <summary>
        /// Get the streams that the caller can watch
        /// </summary>
        /// <param name="request">The request</param>
        /// <returns>The streams, sorted by name</returns>
        [WebApi]
        public StreamInfo[] GetStreams(HttpServerRequest request)
            => Streams.Values.Select(x => x.Stream).Where(x => CanWatch(request, x)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(x => new StreamInfo
            {
                Id = x.Id.ToString("D"),
                Name = x.Name,
                State = x.State.ToString(),
            }).ToArray();

        /// <summary>
        /// Does nothing but requires a signed in user: a page that calls it is sent to the sign in page (and back) when nobody is signed in
        /// </summary>
        /// <returns>Always true</returns>
        [WebApi]
        [WebApiAuth]
        public bool SignIn() => true;

        /// <summary>
        /// The menu item is only shown to those that can watch something
        /// </summary>
        System.Threading.Tasks.Task<bool> HaveStreams(HttpServerRequest request)
            => System.Threading.Tasks.Task.FromResult(Streams.Values.Any(x => CanWatch(request, x.Stream)));

        /// <summary>
        /// A row of the <see cref="MediaStreamTable"/>
        /// </summary>
        public sealed class StreamRow
        {
            /// <summary>
            /// The name of the stream
            /// </summary>
            [TableDataUrl("{0}", "*../mediaStream/StreamView.html?id={1}", "Watch the stream {0}")]
            public String Name;

            /// <summary>
            /// The id of the stream
            /// </summary>
            public String Id;

            /// <summary>
            /// What the stream is doing
            /// </summary>
            public String State;

            /// <summary>
            /// The number of viewers
            /// </summary>
            public int Viewers;

            /// <summary>
            /// The media of the source
            /// </summary>
            public String Media;

            /// <summary>
            /// The number of times that the source was connected
            /// </summary>
            public long Connects;

            /// <summary>
            /// The last problem with the source
            /// </summary>
            public String Error;

            /// <summary>
            /// The number of seconds of media in the buffer
            /// </summary>
            public double BufferSeconds;

            /// <summary>
            /// The amount of data in the buffer
            /// </summary>
            [TableDataByteSize]
            public long BufferSize;

            /// <summary>
            /// The amount of data received from the source
            /// </summary>
            [TableDataByteSize]
            public long Received;

            /// <summary>
            /// The tokens that are required to watch the stream
            /// </summary>
            public String Auth;
        }

        /// <summary>
        /// All media streams with their state
        /// </summary>
        /// <param name="r">The table request</param>
        /// <returns>The table</returns>
        [WebApi]
        [WebApiAuth(Roles.Ops)]
        [WebMenuTable(null, "Monitoring/{0}", "Media streams", "All media streams (cameras) with their state, viewers and buffers", "IconTable", 50)]
        public TableData MediaStreamTable(TableDataRequest r)
            => TableDataTools.Get(r, 2000, Streams.Values.Select(x =>
            {
                var s = x.Stream;
                var b = s.GetBufferInfo();
                return new StreamRow
                {
                    Name = s.Name,
                    Id = s.Id.ToString("D"),
                    State = s.State.ToString(),
                    Viewers = s.ViewerCount,
                    Media = x.Source?.Info,
                    Connects = x.Source?.Connects ?? 0,
                    Error = x.Source?.LastError,
                    BufferSeconds = Math.Round(b.Seconds, 1),
                    BufferSize = b.Bytes,
                    Received = b.TotalBytes,
                    Auth = s.Auth == null ? "(public)" : s.Auth.Count <= 0 ? "(any user)" : String.Join(", ", s.Auth),
                };
            }), "Media streams");

        #endregion//Api

        bool Disposed;

        /// <summary>
        /// Stop all sources and end all viewers
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref Disposed, true))
                return;
            Maintenance?.Dispose();
            var all = Streams.Values.ToArray();
            //  Tell all to stop first, then wait for them
            foreach (var x in all)
            {
                x.Stream.Dispose();
                x.Source?.Stop();
            }
            foreach (var x in all)
                RemoveStream(x.Stream.Id);
        }
    }

}
