using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Compression;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Handles the requests for a stream ("streams/[guid]"), the http server checks <see cref="Auth"/> before any data is requested.
    /// </summary>
    sealed class MediaStreamHandler : IHttpRequestHandler, IHttpServerEndPoint
    {
        public MediaStreamHandler(MediaStreamService service, MediaStream stream)
        {
            Service = service;
            Stream = stream;
            Uri = MediaStreamService.Prefix + stream.Id.ToString("D");
        }

        readonly MediaStreamService Service;
        internal readonly MediaStream Stream;

        public HttpServerRequest Redirected { get; set; }

        String IHttpRequestHandler.Name => nameof(MediaStreamHandler);

        public int ClientCacheDuration => 0;
        public int RequestCacheDuration => 0;
        public HttpCompressionPriority Compression => null;
        public ICompDecoder Decoder => null;
        public IReadOnlyList<String> Auth => Stream.Auth;
        public ValueTask<String> GetCacheKey(HttpServerRequest request) => TaskExt.NullStringValueTask;

        public String GetEtag(out bool useAsync, HttpServerRequest request)
        {
            useAsync = false;
            request.SetResMime(MediaStreamProtocol.Mime);
            //  Tell nginx like proxies not to buffer the response
            request.SetResHeader("X-Accel-Buffering", "no");
            return null;
        }

        /// <summary>
        /// Query parameters (all optional): e = the epoch and l = the last id that the client has (continues after it), i = the index of the init that the client has,
        /// v = an id of the viewer (a new request replaces an older with the same id), m = "poll" to end the response when some data has been sent,
        /// or "leave" to say that the viewer is gone.
        /// </summary>
        public HttpRequestData Get(HttpServerRequest request)
        {
            if (request.IsHead)
                return new HttpRequestData();
            var q = request.QueryParameters;
            var session = request.Session;
            var viewer = q["v"];
            //  The id is chosen by the client, so it's only valid within a session
            var key = String.Concat(session?.TokenHash, "|", String.IsNullOrEmpty(viewer) ? Guid.NewGuid().ToString("N") : viewer.Length > 64 ? viewer.Substring(0, 64) : viewer);
            var mode = q["m"];
            if (String.Equals(mode, "leave", StringComparison.Ordinal))
            {
                Stream.RemoveViewer(key);
                return new HttpRequestData();
            }
            if (!Service.CanView())
                throw new HttpResponseException(503, "Too many viewers");
            var epoch = q["e"];
            var stream = Stream;
            long last = 0;
            int init = 0;
            if (String.Equals(epoch, stream.Epoch, StringComparison.Ordinal))
            {
                if (!long.TryParse(q["l"], out last) || (last < 0))
                    last = 0;
                if (!int.TryParse(q["i"], out init) || (init < 0))
                    init = 0;
            }
            var follower = new MediaStreamFollower(Service, stream, session, key, last, init, String.Equals(mode, "poll", StringComparison.Ordinal));
            return new HttpRequestData(follower);
        }

        public ValueTask<HttpRequestData> GetAsync(HttpServerRequest request) => throw new NotSupportedException();


        #region End point

        public String Uri { get; }
        public String Method => "GET";
        public HttpServerEndpointTypes Type => HttpServerEndpointTypes.File;
        public String CompPreference => null;
        public String PreCompressed => null;
        public String Location => "[Media stream] " + Stream.Name;
        public long? Size => null;
        public DateTime LastModified => HttpServerTools.StartedTime;
        public String ETag => null;
        public String Mime => MediaStreamProtocol.Mime;

        #endregion//End point
    }

    /// <summary>
    /// The response of a stream request: the server copies this "stream" to the client, the copy follows the live stream and sends new data as soon as it's pushed.
    /// </summary>
    sealed class MediaStreamFollower : Stream
    {
        public MediaStreamFollower(MediaStreamService service, MediaStream stream, HttpSession session, String viewerKey, long lastId, int initIndex, bool poll)
        {
            Service = service;
            Source = stream;
            Session = session;
            ViewerKey = viewerKey;
            LastId = lastId;
            InitIndex = initIndex;
            Poll = poll;
        }

        readonly MediaStreamService Service;
        readonly MediaStream Source;
        readonly HttpSession Session;
        readonly String ViewerKey;
        readonly bool Poll;
        long LastId;
        int InitIndex;

        /// <summary>
        /// The time between pings when there is nothing else to send (the client assumes that a connection that is silent for a few of these is dead)
        /// </summary>
        const int PingMs = 1000;

        /// <summary>
        /// How long a poll waits for data
        /// </summary>
        const int PollMs = 5000;

        /// <summary>
        /// Collected data is written when it's at least this size. The HttpListener server makes writes over 64 kb asynchronous, smaller are copied by the os.
        /// </summary>
        const int WriteSize = 60 << 10;

        /// <summary>
        /// Collects records, so that the data that is available is sent with few writes
        /// </summary>
        sealed class Writer
        {
            public Writer(Stream to, CancellationToken cancel)
            {
                To = to;
                Cancel = cancel;
            }

            readonly Stream To;
            readonly CancellationToken Cancel;
            Byte[] Buf = new Byte[16 << 10];
            int Pos;

            public async Task Add(MediaStreamRecords type, ReadOnlyMemory<Byte> payload, double id = 0, double? time = null, double mediaTime = 0, double duration = 0, Byte flags = 0)
            {
                const int head = MediaStreamProtocol.HeaderSize;
                var size = payload.Length;
                var need = head + size;
                if ((Pos > 0) && ((Pos + need) > WriteSize))
                    await Flush().ConfigureAwait(false);
                if ((Pos + need) > Buf.Length)
                {
                    var n = new Byte[Math.Max(Pos + need, Math.Min(Buf.Length << 1, WriteSize))];
                    Buf.AsSpan(0, Pos).CopyTo(n);
                    Buf = n;
                }
                var to = Buf.AsSpan(Pos);
                MediaStreamProtocol.WriteHeader(to, type, flags, size, id, time ?? MediaStream.Now, mediaTime, duration);
                payload.Span.CopyTo(to.Slice(head));
                Pos += need;
            }

            public async Task Flush()
            {
                var l = Pos;
                if (l <= 0)
                    return;
                Pos = 0;
                await To.WriteAsync(Buf.AsMemory(0, l), Cancel).ConfigureAwait(false);
                await To.FlushAsync(Cancel).ConfigureAwait(false);
            }
        }

        static ReadOnlyMemory<Byte> Text(String s) => String.IsNullOrEmpty(s) ? default : Encoding.UTF8.GetBytes(s);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            var s = Source;
            var viewer = s.EnterViewer(ViewerKey);
            Service.OnEnter(s);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, viewer.Cancel.Token);
                var cancel = cts.Token;
                try
                {
                    await Follow(new Writer(destination, cancel), cancel, viewer.Cancel.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (viewer.Cancel.IsCancellationRequested)
                {
                    //  Replaced while writing: the client has abandoned this connection
                }
            }
            finally
            {
                Service.OnLeave();
                s.LeaveViewer(viewer);
            }
        }

        async Task Follow(Writer w, CancellationToken cancel, CancellationToken replaced)
        {
            var s = Source;
            var auth = s.Auth;
            var session = Session;
            var start = MediaStream.Now;
            var end = start + (Poll ? PollMs : Service.MaxResponseMs);
            int stateVersion = -1;
            var haveAuth = auth != null;
            await w.Add(MediaStreamRecords.Hello, Text(s.Epoch + "\n" + s.Name)).ConfigureAwait(false);
            for (; ; )
            {
                if (replaced.IsCancellationRequested)
                {
                    //  (not using the cancelled token: a graceful end for a client that still reads)
                    return;
                }
                //  The user may sign out (or lose a role) while watching
                if (haveAuth && !(session?.IsValid(auth) ?? false))
                {
                    await w.Add(MediaStreamRecords.End, Text("auth")).ConfigureAwait(false);
                    await w.Flush().ConfigureAwait(false);
                    return;
                }
                var sv = s.StateVersion;
                if (sv != stateVersion)
                {
                    stateVersion = sv;
                    await w.Add(MediaStreamRecords.State, Text(s.StateText), (int)s.State).ConfigureAwait(false);
                }
                if (s.IsClosed)
                {
                    await w.Add(MediaStreamRecords.End, Text("closed")).ConfigureAwait(false);
                    await w.Flush().ConfigureAwait(false);
                    return;
                }
                var d = s.Download(LastId, null, 256 << 10);
                LastId = d.LastId;
                var jump = d.IsJump;
                foreach (var c in d.Chunks)
                {
                    var init = c.Init;
                    if (init.Index != InitIndex)
                    {
                        InitIndex = init.Index;
                        await w.Add(MediaStreamRecords.Init, MediaStreamProtocol.GetInitPayload(init), init.Index).ConfigureAwait(false);
                    }
                    var flags = (Byte)((c.IsKey ? MediaStreamProtocol.FlagKey : 0) | (jump ? MediaStreamProtocol.FlagJump : 0) | (c.IsHeld ? MediaStreamProtocol.FlagHeld : 0));
                    jump = false;
                    await w.Add(MediaStreamRecords.Media, c.Data, c.Id, c.PushTime, c.MediaTime, c.Duration, flags).ConfigureAwait(false);
                }
                var sent = d.Chunks.Length > 0;
                if (sent)
                    Service.OnSent(d.Chunks);
                var now = MediaStream.Now;
                if ((Poll && sent) || (now >= end))
                {
                    await w.Add(MediaStreamRecords.End, Text("next")).ConfigureAwait(false);
                    await w.Flush().ConfigureAwait(false);
                    return;
                }
                await w.Flush().ConfigureAwait(false);
                if (!await s.Wait(LastId, stateVersion, (int)Math.Max(1, Math.Min(PingMs, end - now)), cancel).ConfigureAwait(false))
                    await w.Add(MediaStreamRecords.Ping, default).ConfigureAwait(false);
            }
        }

        #region Not used (the server only copies the stream)

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(Byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(Byte[] buffer, int offset, int count) => throw new NotSupportedException();

        #endregion//Not used
    }
}
