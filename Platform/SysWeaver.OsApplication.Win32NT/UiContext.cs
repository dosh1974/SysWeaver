using System;
using System.Collections.Concurrent;
using System.Threading;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The synchronization context of the UI thread: work posted from any thread runs on the UI thread, from the message loop
    /// (a message to a message-only window wakes it up). WebView2 must be used on this thread, and awaits on it continue on it.
    /// </summary>
    sealed class UiContext : SynchronizationContext
    {
        /// <summary>
        /// Create the context (on the UI thread)
        /// </summary>
        /// <param name="hwnd">The window that gets <see cref="RunMessage"/> when there is work</param>
        /// <param name="onError">Called with any exception thrown by the work</param>
        public UiContext(IntPtr hwnd, Action<Exception> onError)
        {
            Hwnd = hwnd;
            OnError = onError;
            ThreadId = Environment.CurrentManagedThreadId;
        }

        /// <summary>
        /// The message that runs the queued work
        /// </summary>
        public const uint RunMessage = Win32.WM_APP + 1;

        readonly IntPtr Hwnd;
        readonly Action<Exception> OnError;
        readonly int ThreadId;
        readonly ConcurrentQueue<(SendOrPostCallback, Object)> Work = new ConcurrentQueue<(SendOrPostCallback, object)>();
        int Pending;

        /// <summary>
        /// True if the caller runs on the UI thread
        /// </summary>
        public bool IsUiThread => Environment.CurrentManagedThreadId == ThreadId;

        public override SynchronizationContext CreateCopy() => this;

        public override void Post(SendOrPostCallback d, object state)
        {
            Work.Enqueue((d, state));
            if (Interlocked.Exchange(ref Pending, 1) == 0)
                Win32.PostMessageW(Hwnd, RunMessage, IntPtr.Zero, IntPtr.Zero);
        }

        public override void Send(SendOrPostCallback d, object state)
        {
            if (IsUiThread)
            {
                d(state);
                return;
            }
            using var done = new ManualResetEventSlim();
            Exception error = null;
            Post(_ =>
            {
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                done.Set();
            }, null);
            done.Wait();
            if (error != null)
                throw new AggregateException(error);
        }

        /// <summary>
        /// Post an action
        /// </summary>
        public void Post(Action a) => Post(static s => ((Action)s)(), a);

        /// <summary>
        /// Run the queued work (on the UI thread, when <see cref="RunMessage"/> is received)
        /// </summary>
        public void RunQueued()
        {
            Interlocked.Exchange(ref Pending, 0);
            while (Work.TryDequeue(out var w))
            {
                try
                {
                    w.Item1(w.Item2);
                }
                catch (Exception ex)
                {
                    OnError(ex);
                }
            }
        }
    }
}
