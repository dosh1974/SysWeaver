using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// A synchronization context that runs work on the GTK (GLib main loop) thread: posted work is queued and run from an idle source (g_idle_add is thread safe).
    /// Awaits on the UI thread continue on the UI thread.
    /// </summary>
    sealed unsafe class GLibContext : SynchronizationContext
    {
        public GLibContext(Action<Exception> onError)
        {
            OnError = onError;
            UiThreadId = Environment.CurrentManagedThreadId;
            Instance = this;
        }

        readonly Action<Exception> OnError;
        readonly int UiThreadId;
        readonly ConcurrentQueue<(SendOrPostCallback Fn, Object State)> Queue = new ConcurrentQueue<(SendOrPostCallback, Object)>();
        int Scheduled;
        static GLibContext Instance;

        /// <summary>
        /// True when called on the UI thread
        /// </summary>
        public bool IsUiThread => Environment.CurrentManagedThreadId == UiThreadId;

        /// <summary>
        /// Run an action on the UI thread (later, also when called on the UI thread)
        /// </summary>
        public void Post(Action a) => Post(_ => a(), null);

        public override void Post(SendOrPostCallback d, Object state)
        {
            Queue.Enqueue((d, state));
            if (Interlocked.Exchange(ref Scheduled, 1) == 0)
                Native.g_idle_add_full(0 /* G_PRIORITY_DEFAULT */, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&RunQueued, IntPtr.Zero, IntPtr.Zero);
        }

        public override void Send(SendOrPostCallback d, Object state)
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
                finally
                {
                    done.Set();
                }
            }, null);
            done.Wait();
            if (error != null)
                throw error;
        }

        public override SynchronizationContext CreateCopy() => this;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static int RunQueued(IntPtr data)
        {
            var c = Instance;
            if (c == null)
                return 0;
            //  Clear the flag first: work posted while running schedules a new idle call
            Interlocked.Exchange(ref c.Scheduled, 0);
            //  Run what is queued now (work queued by the work itself runs on the next idle call, so the main loop keeps processing events)
            var n = c.Queue.Count;
            for (int i = 0; (i < n) && c.Queue.TryDequeue(out var w); ++i)
            {
                try
                {
                    w.Fn(w.State);
                }
                catch (Exception ex)
                {
                    try
                    {
                        c.OnError?.Invoke(ex);
                    }
                    catch
                    {
                    }
                }
            }
            return 0; // G_SOURCE_REMOVE
        }
    }
}
