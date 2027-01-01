using System;
using System.Threading;

namespace SysWeaver.MicroService.MediaStreamSource
{
    /// <summary>
    /// A source that runs on a thread of its own and connects again (with increasing delays) when it fails
    /// </summary>
    public abstract class MediaStreamThreadSource : IMediaStreamSource
    {
        /// <summary>
        /// Create the source
        /// </summary>
        /// <param name="stream">The stream to push data to</param>
        /// <param name="msg">For log messages, can be null</param>
        /// <param name="maxRetrySeconds">The longest wait between two attempts to connect (the first is after half a second, then doubled)</param>
        protected MediaStreamThreadSource(MediaStream stream, IMessageHost msg, double maxRetrySeconds)
        {
            Stream = stream;
            Msg = msg;
            MaxRetrySeconds = Math.Max(0.5, maxRetrySeconds);
        }

        /// <summary>
        /// Connect and push data until it ends, fails (an exception) or is cancelled. Called on the thread of the source.
        /// </summary>
        /// <param name="failed">True if the previous attempt failed</param>
        /// <param name="onConnected">Call it when connected, with a description of the media</param>
        /// <param name="onLive">Call it when the first data has been pushed</param>
        /// <param name="cancel">Cancelled when the source is stopped</param>
        /// <returns>True if the media ended for good, false to connect again</returns>
        protected abstract bool Connect(bool failed, Action<String> onConnected, Action onLive, CancellationToken cancel);

        /// <summary>
        /// The stream to push data to
        /// </summary>
        protected readonly MediaStream Stream;

        readonly double MaxRetrySeconds;
        readonly IMessageHost Msg;
        readonly Object Lock = new Object();
        CancellationTokenSource Cancel;
        bool Disposed;

        /// <inheritdoc/>
        public bool IsRunning
        {
            get
            {
                lock (Lock)
                    return Cancel != null;
            }
        }

        /// <inheritdoc/>
        public String Info { get; private set; }

        /// <inheritdoc/>
        public long Connects { get; private set; }

        /// <inheritdoc/>
        public String LastError { get; private set; }

        Thread Previous;

        /// <inheritdoc/>
        public void Start()
        {
            lock (Lock)
            {
                if (Disposed || (Cancel != null))
                    return;
                var c = new CancellationTokenSource();
                Cancel = c;
                var prev = Previous;
                var t = new Thread(() =>
                {
                    //  Never two threads that push to the stream
                    prev?.Join();
                    try
                    {
                        Run(c);
                    }
                    catch (Exception ex)
                    {
                        //  Nothing may end the process, the service starts it again when there are viewers
                        LastError = ex.Message;
                        lock (Lock)
                        {
                            if (Cancel == c)
                                Cancel = null;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "MediaStream " + Stream.Name,
                };
                Previous = t;
                t.Start();
            }
        }

        /// <inheritdoc/>
        public void Stop()
        {
            CancellationTokenSource c;
            lock (Lock)
            {
                c = Cancel;
                Cancel = null;
            }
            c?.Cancel();
        }

        void Run(CancellationTokenSource cts)
        {
            var cancel = cts.Token;
            var s = Stream;
            var ended = false;
            double delay = 0.5;
            String logged = null;
            var failed = false;
            //  (what's left from before it was stopped)
            s.Clear();
            while (!cancel.IsCancellationRequested)
            {
                //  (keeps "Offline" and its reason during new attempts)
                if (s.State != MediaStreamStates.Offline)
                    s.SetState(MediaStreamStates.Connecting);
                String error;
                String viewerText;
                var started = MediaStream.Now;
                bool live = false;
                try
                {
                    ended = Connect(failed, info =>
                    {
                        Info = info;
                        ++Connects;
                    }, () =>
                    {
                        live = true;
                        failed = false;
                        LastError = null;
                        if (logged != null)
                            Msg?.AddMessage("[MediaStream] " + s.Name.ToQuoted() + " is live again (" + Info + ")");
                        logged = null;
                        s.SetState(MediaStreamStates.Live);
                    }, cancel);
                    if (ended)
                        break;
                    error = "The source ended";
                    viewerText = null;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (MediaStreamSourceException ex)
                {
                    error = ex.Message;
                    viewerText = ex.ViewerText;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    viewerText = null;
                }
                if (cancel.IsCancellationRequested)
                    break;
                failed = true;
                LastError = error;
                s.SetState(MediaStreamStates.Offline, viewerText);
                //  The same problem is only logged once
                if (logged != error)
                {
                    logged = error;
                    Msg?.AddMessage("[MediaStream] " + s.Name.ToQuoted() + " failed, will try again: " + error, MessageLevels.Warning);
                }
                if (live && ((MediaStream.Now - started) > 5000))
                    delay = 0.5;
                cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(delay));
                delay = Math.Min(delay * 2, MaxRetrySeconds);
            }
            bool current;
            lock (Lock)
            {
                current = Cancel == cts;
                if (current && ended)
                    Cancel = null;
                //  Not when a new thread is waiting for this one
                if (Previous == Thread.CurrentThread)
                    s.SetState(ended ? MediaStreamStates.Ended : MediaStreamStates.Idle);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Thread t;
            lock (Lock)
            {
                Disposed = true;
                t = Previous;
            }
            Stop();
            //  Native code: wait for it to finish (a blocking call is interrupted)
            t?.Join(5000);
        }

        /// <inheritdoc/>
        public override string ToString() => String.Concat(GetType().Name, " ", Info ?? "(not connected)");
    }

    /// <summary>
    /// A problem with a source
    /// </summary>
    public sealed class MediaStreamSourceException : Exception
    {
        /// <summary>
        /// Create the exception
        /// </summary>
        /// <param name="message">The problem, it's logged: must not contain secrets</param>
        /// <param name="viewerText">What the viewers are told (null for nothing)</param>
        public MediaStreamSourceException(String message, String viewerText = null) : base(message)
        {
            ViewerText = viewerText;
        }

        /// <summary>
        /// What the viewers are told (null for nothing)
        /// </summary>
        public readonly String ViewerText;
    }
}
