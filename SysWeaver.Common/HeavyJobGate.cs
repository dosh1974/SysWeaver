using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// One heavy job at a time on this machine: jobs that take most of the memory or the GPU (a Blender operation, a ComfyUI workflow) enter the gate
    /// before they start and leave it when they are done, all services and processes that use it wait for each other.
    /// </summary>
    /// <remarks>
    /// Jobs of one process enter in the order they asked. Between processes the gate is a file that is kept open without sharing, so a process that dies leaves it.
    /// Who waits for that file holds a second one, the turnstile: a process that left the gate can't enter it again before the one that waits, so a process with many jobs doesn't keep the others out.
    /// The gate isn't reentrant: a job that has entered it may not enter it again (it would wait for itself), so only hold it while the external work runs.
    /// </remarks>
    public static class HeavyJobGate
    {
        /// <summary>
        /// How often the file is tried while another process holds it
        /// </summary>
        const int PollMs = 200;

        static readonly SemaphoreSlim Local = new SemaphoreSlim(1, 1);

        /// <summary>
        /// The file that is held open by the process that runs a job
        /// </summary>
        public static readonly String LockFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SysWeaver", "HeavyJob.lock");

        /// <summary>
        /// The file that is held open by the process that is the next to enter
        /// </summary>
        static readonly String NextFile = LockFile + ".next";

        /// <summary>
        /// Wait until no other heavy job runs, dispose the result when the job is done
        /// </summary>
        /// <param name="timeout">The longest time to wait, null or negative to wait for as long as it takes</param>
        /// <param name="cancel">Stops the waiting</param>
        /// <returns>The entry to dispose, or null if the wait timed out</returns>
        /// <exception cref="OperationCanceledException">The wait was cancelled</exception>
        public static async Task<IDisposable> Enter(TimeSpan? timeout = null, CancellationToken cancel = default)
        {
            var limit = (timeout == null) || (timeout.Value < TimeSpan.Zero) ? -1L : (long)timeout.Value.TotalMilliseconds;
            var start = Environment.TickCount64;
            //  (a semaphore can't wait longer than an int of milliseconds)
            if (!await Local.WaitAsync(limit < 0 ? -1 : (int)Math.Min(limit, int.MaxValue), cancel).ConfigureAwait(false))
                return null;
            var entered = false;
            try
            {
                var (isNext, next) = await Open(NextFile, limit, start, cancel).ConfigureAwait(false);
                if (!isNext)
                    return null;
                using (next)
                {
                    (entered, var file) = await Open(LockFile, limit, start, cancel).ConfigureAwait(false);
                    return entered ? new Entry(file) : null;
                }
            }
            finally
            {
                if (!entered)
                    Local.Release();
            }
        }

        /// <summary>
        /// Wait until a lock file can be opened
        /// </summary>
        /// <param name="name">The file</param>
        /// <param name="limit">The longest time to wait in milliseconds, negative for as long as it takes</param>
        /// <param name="start">When the waiting started (<see cref="Environment.TickCount64"/>)</param>
        /// <param name="cancel">Stops the waiting</param>
        /// <returns>False if the wait timed out, and the open file (null if the file can't be used on this machine)</returns>
        static async Task<(bool Done, FileStream File)> Open(String name, long limit, long start, CancellationToken cancel)
        {
            for (; ; )
            {
                if (TryOpen(name, out var file))
                    return (true, file);
                if ((limit >= 0) && (Environment.TickCount64 - start >= limit))
                    return (false, null);
                await Task.Delay(PollMs, cancel).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Open a lock file
        /// </summary>
        /// <param name="name">The file</param>
        /// <param name="file">The open file, null if the file can't be used on this machine (then the gate only covers this process)</param>
        /// <returns>False if another process holds it</returns>
        static bool TryOpen(String name, out FileStream file)
        {
            file = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(name));
                //  Read access is enough to lock it, and works on a file that another user created
                file = new FileStream(name, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch (IOException ex)
            {
                //  Sharing violation or lock violation (Windows), EAGAIN / EWOULDBLOCK (Linux: 11, macOS: 35)
                var code = ex.HResult & 0xffff;
                return !((code == 32) || (code == 33) || (code == 11) || (code == 35));
            }
        }

        sealed class Entry : IDisposable
        {
            public Entry(FileStream file) => File = file;

            readonly FileStream File;
            int Left;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref Left, 1) != 0)
                    return;
                File?.Dispose();
                Local.Release();
            }
        }
    }
}
