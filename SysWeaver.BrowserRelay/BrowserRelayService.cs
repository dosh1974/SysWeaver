using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.BrowserRelay
{
    /// <summary>
    /// Makes http requests through a browser page of a user: the server reaches what the user's browser can reach (a local LLM on the user's
    /// computer, a server on the user's network) without exposing it to the internet.
    /// <para>Server side: <see cref="CreateHttpClient"/> (or <see cref="CreateHandler"/>) gives an <see cref="HttpClient"/> whose requests are
    /// made by a page of the user (give it to an SDK that accepts an HttpClient, ex: the SysWeaver AI services). Page side: relay/relay.js
    /// (Sw.Relay.Start) asks for work (<see cref="Work"/>, a long poll), fetches the url and sends the response back in parts
    /// (<see cref="Respond"/>), so streamed responses (server sent events) stream.</para>
    /// <para>Only logged in users relay, a user's requests only go to that user's pages, and a page only fetches the urls it allows (opt in,
    /// Sw.Relay.Start's Allow).</para>
    /// </summary>
    [IsMicroService]
    [WebApiUrl("relay")]
    public sealed class BrowserRelayService : IDisposable
    {
        /// <inheritdoc />
        public override string ToString() => "Browser relay (" + Owners.Count + " users, " + Interlocked.Read(ref TotalRequests) + " requests)";

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="p">The parameters, null for the defaults</param>
        public BrowserRelayService(BrowserRelayParams p = null)
        {
            p ??= new BrowserRelayParams();
            PageTimeout = TimeSpan.FromSeconds(Math.Max(10, p.PageTimeoutSeconds)).Ticks;
            PickupTimeout = TimeSpan.FromSeconds(Math.Max(2, p.PickupTimeoutSeconds)).Ticks;
            MaxRequestBytes = Math.Max(0, p.MaxRequestBytes);
            MaxRequests = Math.Max(1, p.MaxRequestsPerUser);
            var exact = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var prefixes = new List<String>();
            foreach (var h in p.ForwardHeaders ?? [])
            {
                var x = h?.Trim();
                if (String.IsNullOrEmpty(x))
                    continue;
                if (x == "*")
                    AllHeaders = true;
                else if (x.EndsWith('*'))
                    prefixes.Add(x.TrimEnd('*'));
                else
                    exact.Add(x);
            }
            ForwardExact = exact;
            ForwardPrefixes = prefixes.ToArray();
            Watchdog = new Timer(_ => Check(), null, 2000, 2000);
        }

        #region Public api

        /// <summary>
        /// The owner (relay user) of a request: the logged in user's guid, null if not logged in
        /// </summary>
        /// <param name="context">A request</param>
        /// <returns>The owner or null</returns>
        public static String OwnerOf(HttpServerRequest context) => context?.Session?.Auth?.Guid;

        /// <summary>
        /// An http client whose requests are made by a page of the user (no time out of its own: the caller's time outs apply).
        /// Dispose it when done (an SDK that owns it does).
        /// </summary>
        /// <param name="owner">The user (see <see cref="OwnerOf"/>)</param>
        /// <returns>The http client</returns>
        public HttpClient CreateHttpClient(String owner) => new HttpClient(CreateHandler(owner), true) { Timeout = Timeout.InfiniteTimeSpan };

        /// <summary>
        /// An http message handler whose requests are made by a page of the user
        /// </summary>
        /// <param name="owner">The user (see <see cref="OwnerOf"/>)</param>
        /// <returns>The handler</returns>
        public HttpMessageHandler CreateHandler(String owner)
        {
            if (String.IsNullOrEmpty(owner))
                throw new ArgumentException("The browser relay needs a logged in user", nameof(owner));
            return new Handler(this, owner);
        }

        /// <summary>
        /// True if a page of the user relays requests right now
        /// </summary>
        /// <param name="owner">The user (see <see cref="OwnerOf"/>)</param>
        /// <returns>True if a page relays</returns>
        public bool IsConnected(String owner) => owner != null && Owners.TryGetValue(owner, out var o) && o.Alive(DateTime.UtcNow.Ticks, PageTimeout);

        #endregion//Public api

        #region Web api (relay.js)

        /// <summary>
        /// A page asks for work (long poll): the requests to make and the requests to abort. Called at least every 25 s while the page relays
        /// (a page that stops asking is gone).
        /// </summary>
        /// <param name="w">The page and its active requests</param>
        /// <param name="context">The request</param>
        /// <returns>The work</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<BrowserRelayWork> Work(BrowserRelayWorkRequest w, HttpServerRequest context)
        {
            var page = w?.Page;
            if (String.IsNullOrEmpty(page) || page.Length > 64)
                throw new ArgumentException("A page id is required");
            var o = GetOwner(OwnerOf(context) ?? throw new HttpResponseException(401));
            Interlocked.Increment(ref o.Polls);
            try
            {
                var start = DateTime.UtcNow;
                o.Touch(start.Ticks);
                //  Requests the page no longer has (it was reloaded): fail (a grace period for the requests sent in the previous answer)
                var active = new HashSet<String>(w.Active ?? [], StringComparer.Ordinal);
                foreach (var p in o.Requests.Values)
                    if (p.Page == page && start.Ticks - Interlocked.Read(ref p.Leased) > DroppedGrace && !active.Contains(p.Id))
                        Fail(p, new HttpRequestException("The browser page dropped the request"));
                var end = start.AddMilliseconds(Math.Clamp(w.WaitMs, 0, 25000));
                long cc = 0;
                for (; ; )
                {
                    var now = DateTime.UtcNow.Ticks;
                    o.Touch(now);
                    List<String> cancel = null;
                    foreach (var kv in o.Cancelled)
                        if (kv.Value == page && o.Cancelled.TryRemove(kv.Key, out _))
                            (cancel ??= []).Add(kv.Key);
                    List<BrowserRelayRequest> requests = null;
                    while ((requests?.Count ?? 0) < 8 && o.Queue.TryDequeue(out var p))
                    {
                        if (Volatile.Read(ref p.Done) != 0)
                            continue;
                        p.Page = page;
                        Interlocked.Exchange(ref p.Leased, now);
                        (requests ??= []).Add(p.Request);
                    }
                    if (requests != null || cancel != null)
                        return new BrowserRelayWork { Requests = requests?.ToArray(), Cancel = cancel?.ToArray() };
                    var left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || context.IsDead())
                        return new BrowserRelayWork();
                    cc = await o.Waiter.WaitForChange(cc, Math.Min(left, 1000)).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref o.Polls);
                o.Touch(DateTime.UtcNow.Ticks);
            }
        }

        /// <summary>
        /// A page sends a part of a response (in order: Seq 0 has the status and the headers, the last part has End or an Error)
        /// </summary>
        /// <param name="r">The part</param>
        /// <param name="context">The request</param>
        /// <returns>Stop if the response isn't wanted anymore</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<BrowserRelayResponseResult> Respond(BrowserRelayResponse r, HttpServerRequest context)
        {
            var owner = OwnerOf(context);
            if (owner == null || r?.Id == null || !Owners.TryGetValue(owner, out var o) || !o.Requests.TryGetValue(r.Id, out var p) || p.Page != r.Page)
                return Stop;
            await p.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref p.Done) != 0 || p.WriterDone)
                    return Stop;
                if (r.Seq != p.NextSeq)
                {
                    Fail(p, new HttpRequestException("The browser relay lost a part of the response"));
                    return Stop;
                }
                ++p.NextSeq;
                if (r.Seq == 0)
                {
                    if (r.Error != null)
                    {
                        Fail(p, new HttpRequestException(r.Error));
                        return Stop;
                    }
                    var res = MakeResponse(p, r);
                    if (!p.Head.TrySetResult(res))
                    {
                        res.Dispose();
                        return Stop;
                    }
                }
                else if (r.Error != null)
                {
                    p.WriterDone = true;
                    p.Body.Writer.Complete(new IOException(r.Error));
                    Ended(p);
                    return Stop;
                }
                var data = r.Data;
                if ((data?.Length ?? 0) > 0)
                {
                    var f = await p.Body.Writer.WriteAsync(data, p.Abort.Token).ConfigureAwait(false);
                    if (f.IsCompleted || f.IsCanceled)
                    {
                        Fail(p, new OperationCanceledException("The response isn't read"));
                        return Stop;
                    }
                }
                if (r.End)
                {
                    p.WriterDone = true;
                    await p.Body.Writer.CompleteAsync().ConfigureAwait(false);
                    Ended(p);
                }
                return Continue;
            }
            catch (OperationCanceledException)
            {
                return Stop;
            }
            finally
            {
                p.Lock.Release();
            }
        }

        #endregion//Web api (relay.js)

        #region Requests

        static readonly BrowserRelayResponseResult Stop = new BrowserRelayResponseResult { Stop = true };
        static readonly BrowserRelayResponseResult Continue = new BrowserRelayResponseResult();

        const String NoPage = "No browser page relays your requests (open the page that uses this server, logged in, and keep it open)";

        /// <summary>How long a request waits for a page of its user that isn't relaying yet</summary>
        const int StartWaitSeconds = 5;
        static readonly long DroppedGrace = TimeSpan.FromSeconds(10).Ticks;
        static readonly long OwnerIdle = TimeSpan.FromMinutes(10).Ticks;

        readonly long PageTimeout;
        readonly long PickupTimeout;
        readonly int MaxRequestBytes;
        readonly int MaxRequests;
        readonly bool AllHeaders;
        readonly HashSet<String> ForwardExact;
        readonly String[] ForwardPrefixes;
        readonly Timer Watchdog;
        readonly ConcurrentDictionary<String, Owner> Owners = new(StringComparer.Ordinal);
        long TotalRequests;
        volatile bool Disposed;

        /// <summary>A user that relays: the queue, the requests in progress, the pages' polls</summary>
        sealed class Owner
        {
            public Owner(String id) => Id = id;
            public readonly String Id;
            public readonly ConcurrentQueue<Pending> Queue = new();
            public readonly ConcurrentDictionary<String, Pending> Requests = new(StringComparer.Ordinal);
            /// <summary>Cancelled requests that a page works on: id → page</summary>
            public readonly ConcurrentDictionary<String, String> Cancelled = new(StringComparer.Ordinal);
            public readonly BlockUntilChange Waiter = new();
            /// <summary>When a page last asked for work (0: never)</summary>
            public long LastPoll;
            public int Polls;
            public void Touch(long now) => Interlocked.Exchange(ref LastPoll, now);
            public bool Alive(long now, long timeout) => Volatile.Read(ref Polls) > 0 || now - Interlocked.Read(ref LastPoll) < timeout;
        }

        /// <summary>A relayed request</summary>
        sealed class Pending
        {
            public String Id;
            public Owner Owner;
            public BrowserRelayRequest Request;
            public HttpRequestMessage Source;
            public long Created;
            /// <summary>The page working on it, null until picked up</summary>
            public volatile String Page;
            public long Leased;
            /// <summary>1: finished (ended or failed)</summary>
            public int Done;
            public readonly TaskCompletionSource<HttpResponseMessage> Head = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly Pipe Body = new(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
            /// <summary>Serializes the parts and the completion of the body writer</summary>
            public readonly SemaphoreSlim Lock = new(1, 1);
            public readonly CancellationTokenSource Abort = new();
            public int NextSeq;
            public bool WriterDone;
        }

        Owner GetOwner(String owner) => Owners.GetOrAdd(owner, x => new Owner(x));

        static String NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

        async Task<HttpResponseMessage> Send(String owner, HttpRequestMessage request, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            var url = request.RequestUri;
            if (url == null || !BrowserRelayUrl.TryGetTarget(url.AbsoluteUri, out _))
                throw new HttpRequestException("Only http(s) urls can be relayed through a browser");
            var o = GetOwner(owner);
            if (!o.Alive(DateTime.UtcNow.Ticks, PageTimeout))
            {
                //  A page that just started relaying: its first request for work is on the way
                var until = DateTime.UtcNow.AddSeconds(StartWaitSeconds);
                do
                {
                    if (DateTime.UtcNow >= until)
                        throw new HttpRequestException(NoPage);
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                while (!o.Alive(DateTime.UtcNow.Ticks, PageTimeout));
            }
            var now = DateTime.UtcNow.Ticks;
            if (o.Requests.Count >= MaxRequests)
                throw new HttpRequestException("Too many requests are relayed through your browser, try again in a moment");
            Byte[] body = null;
            if (request.Content != null)
            {
                body = await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (body.Length > MaxRequestBytes)
                    throw new HttpRequestException("The request is too large to be relayed through a browser (" + body.Length + " bytes, at most " + MaxRequestBytes + ")");
                if (body.Length == 0)
                    body = null;
            }
            var id = NewId();
            var p = new Pending
            {
                Id = id,
                Owner = o,
                Source = request,
                Created = now,
                Request = new BrowserRelayRequest
                {
                    Id = id,
                    Method = request.Method.Method,
                    Url = url.AbsoluteUri,
                    Headers = HeadersOf(request),
                    Body = body,
                },
            };
            o.Requests[id] = p;
            o.Queue.Enqueue(p);
            o.Waiter.Change();
            Interlocked.Increment(ref TotalRequests);
            using var reg = ct.CanBeCanceled ? ct.Register(() => Fail(p, new TaskCanceledException("The request was cancelled", null, ct))) : default;
            return await p.Head.Task.ConfigureAwait(false);
        }

        /// <summary>The headers to relay (see <see cref="BrowserRelayParams.ForwardHeaders"/>), as alternating names and values</summary>
        String[] HeadersOf(HttpRequestMessage request)
        {
            var res = new List<String>();
            void Add(System.Net.Http.Headers.HttpHeaders hs)
            {
                if (hs == null)
                    return;
                foreach (var h in hs)
                {
                    var n = h.Key;
                    if (IsForbidden(n) || !Forwarded(n))
                        continue;
                    res.Add(n);
                    res.Add(String.Join(", ", h.Value));
                }
            }
            Add(request.Headers);
            Add(request.Content?.Headers);
            return res.ToArray();
        }

        bool Forwarded(String name)
        {
            if (AllHeaders || ForwardExact.Contains(name))
                return true;
            foreach (var p in ForwardPrefixes)
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>The headers a browser doesn't let a page set (fetch's forbidden request headers)</summary>
        static readonly HashSet<String> Forbidden = new(StringComparer.OrdinalIgnoreCase)
        {
            "Accept-Charset", "Accept-Encoding", "Access-Control-Request-Headers", "Access-Control-Request-Method", "Connection", "Content-Length",
            "Cookie", "Cookie2", "Date", "DNT", "Expect", "Host", "Keep-Alive", "Origin", "Referer", "Set-Cookie", "TE", "Trailer",
            "Transfer-Encoding", "Upgrade", "Via",
        };

        static bool IsForbidden(String name) =>
            Forbidden.Contains(name) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase);

        /// <summary>The headers the browser already applied (it decompresses the body, the length isn't the received one)</summary>
        static readonly HashSet<String> DroppedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Content-Encoding", "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
        };

        HttpResponseMessage MakeResponse(Pending p, BrowserRelayResponse r)
        {
            var res = new HttpResponseMessage((HttpStatusCode)r.Status)
            {
                RequestMessage = p.Source,
                Content = new StreamContent(new BodyStream(this, p)),
            };
            var hs = r.Headers;
            if (hs != null)
            {
                for (int i = 0; i + 1 < hs.Length; i += 2)
                {
                    var n = hs[i];
                    if (String.IsNullOrEmpty(n) || DroppedResponseHeaders.Contains(n))
                        continue;
                    if (!res.Headers.TryAddWithoutValidation(n, hs[i + 1]))
                        res.Content.Headers.TryAddWithoutValidation(n, hs[i + 1]);
                }
            }
            return res;
        }

        /// <summary>The request ended normally (the body is complete)</summary>
        static void Ended(Pending p)
        {
            if (Interlocked.Exchange(ref p.Done, 1) != 0)
                return;
            p.Owner.Requests.TryRemove(p.Id, out _);
        }

        /// <summary>The request failed or was cancelled: the caller gets the error, the page aborts the fetch</summary>
        void Fail(Pending p, Exception ex)
        {
            if (Interlocked.Exchange(ref p.Done, 1) != 0)
                return;
            var o = p.Owner;
            o.Requests.TryRemove(p.Id, out _);
            var page = p.Page;
            if (page != null)
            {
                o.Cancelled[p.Id] = page;
                o.Waiter.Change();
            }
            if (p.Head.TrySetException(ex))
                return;
            //  The response was returned: end its body with the error (a part being written stops first)
            try
            {
                p.Abort.Cancel();
            }
            catch
            {
            }
            _ = CompleteBody(p, ex);
        }

        static async Task CompleteBody(Pending p, Exception ex)
        {
            await p.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (p.WriterDone)
                    return;
                p.WriterDone = true;
                p.Body.Writer.Complete(ex);
            }
            catch
            {
            }
            finally
            {
                p.Lock.Release();
            }
        }

        /// <summary>Fail the requests of pages that are gone, and those that no page picked up; forget idle users</summary>
        void Check()
        {
            try
            {
                var now = DateTime.UtcNow.Ticks;
                foreach (var o in Owners.Values)
                {
                    var alive = o.Alive(now, PageTimeout);
                    foreach (var p in o.Requests.Values)
                    {
                        if (!alive)
                            Fail(p, new HttpRequestException("The browser page that relayed the request is gone"));
                        else if (p.Page == null && now - p.Created > PickupTimeout)
                            Fail(p, new HttpRequestException("No browser page picked up the request"));
                    }
                    if (alive)
                        continue;
                    o.Cancelled.Clear();
                    while (o.Queue.TryDequeue(out _))
                    {
                    }
                    if (o.Requests.IsEmpty && now - Interlocked.Read(ref o.LastPoll) > OwnerIdle)
                        Owners.TryRemove(o.Id, out _);
                }
            }
            catch
            {
            }
        }

        /// <summary>The body of a response: disposing it before the end cancels the request (the page aborts the fetch)</summary>
        sealed class BodyStream : Stream
        {
            public BodyStream(BrowserRelayService s, Pending p)
            {
                S = s;
                P = p;
                Inner = p.Body.Reader.AsStream();
            }

            readonly BrowserRelayService S;
            readonly Pending P;
            readonly Stream Inner;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => Inner.Read(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Inner.ReadAsync(buffer, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (Volatile.Read(ref P.Done) == 0)
                        S.Fail(P, new OperationCanceledException("The response wasn't read to the end"));
                    Inner.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        /// <summary>The http message handler of <see cref="CreateHandler"/></summary>
        sealed class Handler : HttpMessageHandler
        {
            public Handler(BrowserRelayService s, String owner)
            {
                S = s;
                Owner = owner;
            }

            readonly BrowserRelayService S;
            readonly String Owner;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => S.Send(Owner, request, cancellationToken);
        }

        #endregion//Requests

        /// <inheritdoc />
        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            Watchdog.Dispose();
            foreach (var o in Owners.Values)
                foreach (var p in o.Requests.Values)
                    Fail(p, new ObjectDisposedException(nameof(BrowserRelayService)));
        }
    }
}
