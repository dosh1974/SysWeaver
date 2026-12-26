using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Makes an application the only instance for this user: the first instance listens on a Unix domain socket (in the user's runtime folder),
    /// another instance connects to it to bring the running window to the front, and exits.
    /// </summary>
    sealed class InstanceLock : IDisposable
    {
        InstanceLock(Socket listener, String path)
        {
            Listener = listener;
            SocketPath = path;
            Task.Run(AcceptLoop);
        }

        readonly Socket Listener;
        readonly String SocketPath;
        volatile bool Disposed;

        /// <summary>
        /// Raised (on a background thread) when another instance asks this one to come to the front
        /// </summary>
        public event Action Activate;

        /// <summary>
        /// Become the only instance
        /// </summary>
        /// <param name="executable">The executable (the key of the instance)</param>
        /// <param name="isRestart">True for a restarted process: waits for the previous process to exit (instead of activating it)</param>
        /// <param name="activated">True if a running instance was brought to the front</param>
        /// <returns>The lock (dispose when the application exits), or null if another instance runs</returns>
        public static InstanceLock Acquire(String executable, bool isRestart, out bool activated)
        {
            activated = false;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable)), 0, 12);
            var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                dir = Path.GetTempPath();
            var path = Path.Combine(dir, "sysweaver-app-" + key + "-" + Environment.UserName + ".sock");
            var giveUpAt = DateTime.UtcNow.AddSeconds(90);
            for (; ; )
            {
                //  A running instance answers
                if (TryActivate(path, isRestart))
                {
                    if (!isRestart)
                    {
                        activated = true;
                        return null;
                    }
                }
                else
                {
                    var l = TryListen(path);
                    if (l != null)
                        return new InstanceLock(l, path);
                }
                if (DateTime.UtcNow > giveUpAt)
                    return null;
                Thread.Sleep(250);
            }
        }

        /// <summary>
        /// Connect to a running instance (and ask it to come to the front unless only checking)
        /// </summary>
        static bool TryActivate(String path, bool checkOnly)
        {
            if (!File.Exists(path))
                return false;
            try
            {
                using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                s.Connect(new UnixDomainSocketEndPoint(path));
                s.Send(Encoding.ASCII.GetBytes(checkOnly ? "ping\n" : "activate\n"));
                s.ReceiveTimeout = 5000;
                var b = new byte[16];
                return s.Receive(b) > 0;
            }
            catch
            {
                return false;
            }
        }

        static Socket TryListen(String path)
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                //  Nobody answers: a stale socket of a process that ended
                if (File.Exists(path))
                    File.Delete(path);
                s.Bind(new UnixDomainSocketEndPoint(path));
                s.Listen(8);
                return s;
            }
            catch
            {
                s.Dispose();
                return null;
            }
        }

        async Task AcceptLoop()
        {
            while (!Disposed)
            {
                try
                {
                    using var c = await Listener.AcceptAsync().ConfigureAwait(false);
                    var b = new byte[64];
                    var n = await c.ReceiveAsync(b).ConfigureAwait(false);
                    var msg = Encoding.ASCII.GetString(b, 0, n).Trim();
                    if (msg == "activate")
                        Activate?.Invoke();
                    await c.SendAsync(Encoding.ASCII.GetBytes("ok\n")).ConfigureAwait(false);
                }
                catch
                {
                    if (Disposed)
                        return;
                }
            }
        }

        public void Dispose()
        {
            if (Disposed)
                return;
            Disposed = true;
            try
            {
                Listener.Dispose();
            }
            catch
            {
            }
            try
            {
                File.Delete(SocketPath);
            }
            catch
            {
            }
        }
    }
}
