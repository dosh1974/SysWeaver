using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;

namespace SysWeaver.OsServices
{
    /// <summary>
    /// Describes a process that the service runs as every logged in user, so that it can interact with the user (a service can't).
    /// The process is this application again, using the "user" verb, see <see cref="ServiceParams.UserProcess"/>.
    /// </summary>
    /// <remarks>
    /// The services of the user process are loaded from the manifest "ExecutableFile.User.Services.json" (or "ExecutableFile.User.Services.[OS].json").
    /// If the service has an <see cref="IIpcServer"/> (IpcService in SysWeaver.MicroService.Ipc), every user process gets it's own pipe (<see cref="IpcPipe.ProcessPipeName"/>)
    /// that only that user can connect to, an IpcConnection without a pipe name uses it.
    /// Only Windows services start user processes, but the console mode ("debug" and "execute") starts one as the current user on any OS.
    /// </remarks>
    public sealed class UserProcessParams
    {
        /// <summary>
        /// False to run a process for every logged in user (including remote desktop users and users that are switched out).
        /// True to only run a process for the user that is using the physical screen and keyboard, the process is stopped when that changes.
        /// </summary>
        public bool PhysicalUsersOnly;

        /// <summary>
        /// Start the process again if it exits (while the user is logged in), the delay increases from 1 second to 1 minute if it exits quickly
        /// </summary>
        public bool KeepAlive = true;

        /// <summary>
        /// Number of seconds that the process has to exit when it's asked to, before it's killed
        /// </summary>
        public int StopTimeoutSeconds = 10;

        /// <summary>
        /// Optional callback executed in the user process, after all services in the user manifest have been created
        /// </summary>
        public Action<ServiceManager> OnStart;

        /// <summary>
        /// Optional main function of the user process, replaces the default (that creates the services of the user manifest and runs until stopped).
        /// Use it to show a window, ex: <c>_ => AppHost.Run(...)</c> (SysWeaver.OsApplication, also uses the user manifest).
        /// The token is cancelled when the process should exit, if the function hasn't returned after 5 seconds the process is exited anyway.
        /// The returned value is the exit code.
        /// </summary>
        public Func<CancellationToken, int> Run;
    }


    /// <summary>
    /// Finds the user sessions and starts processes in them (OS specific), used by <see cref="UserProcessSupervisor"/>.
    /// </summary>
    public interface IUserProcessLauncher
    {
        /// <summary>
        /// Get the ids of all sessions that should have a user process
        /// </summary>
        IReadOnlyCollection<int> GetSessions();

        /// <summary>
        /// Start the process in a session
        /// </summary>
        /// <param name="sessionId">The id of the session</param>
        /// <param name="getArgs">Get the arguments of the process for a user id (Windows: the SID, null for the current user)</param>
        /// <returns>The process</returns>
        /// <exception cref="Exception">The process can't be started (retried later)</exception>
        UserProcess Start(int sessionId, Func<String, String> getArgs);
    }


    /// <summary>
    /// A running user process.
    /// </summary>
    public sealed class UserProcess : IDisposable
    {
        /// <summary>
        /// Wrap a started process
        /// </summary>
        /// <param name="process">The process</param>
        /// <param name="user">The name of the user</param>
        /// <param name="stdIn">The standard input of the process, used to control it. When it's closed (ex: this process crashed) the process exits</param>
        public UserProcess(Process process, String user, Stream stdIn)
        {
            P = process;
            User = user;
            StdIn = stdIn;
            Id = process.Id;
        }

        readonly Process P;
        readonly Stream StdIn;

        /// <summary>
        /// The process id
        /// </summary>
        public readonly int Id;

        /// <summary>
        /// The name of the user
        /// </summary>
        public readonly String User;

        /// <summary>
        /// Wait for the process to exit
        /// </summary>
        /// <returns>The exit code</returns>
        public async Task<int> WaitForExit(CancellationToken cancel = default)
        {
            await P.WaitForExitAsync(cancel).ConfigureAwait(false);
            return P.ExitCode;
        }

        /// <summary>
        /// Send a command, see the constants of <see cref="UserProcessSupervisor"/>. Ignored if the process has exited
        /// </summary>
        public void Send(Byte command)
        {
            try
            {
                lock (StdIn)
                {
                    StdIn.WriteByte(command);
                    StdIn.Flush();
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Kill the process
        /// </summary>
        public void Kill()
        {
            try
            {
                P.Kill();
            }
            catch
            {
            }
        }

        /// <summary>
        /// Release the resources, the process will exit if it's still running
        /// </summary>
        public void Dispose()
        {
            try
            {
                StdIn.Dispose();
            }
            catch
            {
            }
            P.Dispose();
        }
    }


    /// <summary>
    /// Keeps a process running in every user session, registered as a service (so that it's paused, resumed and disposed with the other services).
    /// </summary>
    [IsMicroService]
    public sealed class UserProcessSupervisor : IServicePausable, IDisposable
    {
        /// <summary>
        /// Sent to the user process to ask it to exit (Esc)
        /// </summary>
        internal const Byte CommandStop = 27;
        /// <summary>
        /// Sent to the user process when the service is paused
        /// </summary>
        internal const Byte CommandPause = (Byte)'P';
        /// <summary>
        /// Sent to the user process when the service is resumed
        /// </summary>
        internal const Byte CommandResume = (Byte)'R';

        /// <summary>
        /// The exit code of a user process that wants to be started again
        /// </summary>
        internal const int ExitCodeRestart = 200;

        /// <summary>
        /// The pipe name argument when there is no pipe
        /// </summary>
        internal const String NoPipe = "-";

        const String Prefix = "[UserProcess] ";

        public override string ToString()
        {
            lock (Sessions)
                return "[Service] User sessions: " + Sessions.Count;
        }

        /// <summary>
        /// Create a supervisor and register it, call <see cref="Refresh"/> to start the processes
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">The parameters</param>
        /// <param name="launcher">Starts the processes</param>
        /// <returns>The supervisor, owned by the service manager</returns>
        public static UserProcessSupervisor Create(ServiceManager manager, UserProcessParams p, IUserProcessLauncher launcher)
        {
            var s = new UserProcessSupervisor(manager, p, launcher);
            manager.Register(s);
            return s;
        }

        UserProcessSupervisor(ServiceManager manager, UserProcessParams p, IUserProcessLauncher launcher)
        {
            Manager = manager;
            P = p;
            Launcher = launcher;
        }

        readonly ServiceManager Manager;
        readonly UserProcessParams P;
        readonly IUserProcessLauncher Launcher;

        sealed class Session
        {
            public int Id;
            public readonly CancellationTokenSource Stop = new();
            public Task Task;
            public volatile UserProcess Process;
        }

        //  Also the lock
        readonly Dictionary<int, Session> Sessions = new();
        //  Sessions that are stopping and their id (the same session id may be used again)
        readonly Dictionary<Task, int> Stopping = new();
        volatile bool Paused;
        bool IsDisposed;

        /// <summary>
        /// Start and stop processes to match the current user sessions, call when a user logs in or out. Doesn't wait for anything. Never throws.
        /// </summary>
        public void Refresh()
        {
            try
            {
                lock (Sessions)
                {
                    if (IsDisposed)
                        return;
                    var want = new HashSet<int>(Launcher.GetSessions());
                    foreach (var id in new List<int>(Sessions.Keys))
                        if (!want.Remove(id))
                            StopSession(Sessions[id]);
                    //  Only new sessions are left
                    foreach (var id in want)
                    {
                        var s = new Session { Id = id };
                        var after = Task.WhenAll(Stopping.Where(x => x.Value == id).Select(x => x.Key));
                        Sessions.Add(id, s);
                        s.Task = Task.Run(() => RunSession(s, after));
                    }
                }
            }
            catch (Exception ex)
            {
                Manager.AddMessage(MessageLevels.Error, $"{Prefix}Failed to update the user sessions", ex);
            }
        }

        Task StopSession(Session s)
        {
            Sessions.Remove(s.Id);
            var t = s.Task;
            Stopping[t] = s.Id;
            t.ContinueWith(x =>
            {
                lock (Sessions)
                    Stopping.Remove(x);
            }, TaskScheduler.Default);
            _ = s.Stop.CancelAsync();
            return t;
        }

        async Task RunSession(Session s, Task after)
        {
            var stop = s.Stop.Token;
            try
            {
                await after.ConfigureAwait(false);
                int delay = 1;
                for (; ; )
                {
                    while (Paused)
                        await Task.Delay(250, stop).ConfigureAwait(false);
                    stop.ThrowIfCancellationRequested();
                    var start = Stopwatch.GetTimestamp();
                    int? exitCode = null;
                    try
                    {
                        exitCode = await RunProcess(s, stop).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        Manager.AddMessage(MessageLevels.Warning, $"{Prefix}Failed to run the user process in session {s.Id}", ex);
                    }
                    stop.ThrowIfCancellationRequested();
                    if (exitCode == ExitCodeRestart)
                        delay = 1;
                    else if ((exitCode != null) && !P.KeepAlive)
                        return;
                    if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromMinutes(1))
                        delay = 1;
                    await Task.Delay(delay * 1000, stop).ConfigureAwait(false);
                    delay = Math.Min(60, delay * 2);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task<int> RunProcess(Session s, CancellationToken stop)
        {
            IIpcServer ipc = null;
            String pipe = null;
            try
            {
                using var p = Launcher.Start(s.Id, user =>
                {
                    var i = Manager.TryGet<IIpcServer>();
                    if (i != null)
                    {
                        var name = Guid.NewGuid().ToString("N");
                        i.OpenPipe(name, user);
                        pipe = name;
                        ipc = i;
                    }
                    return String.Join(' ', "user", pipe ?? NoPipe);
                });
                Manager.AddMessage(MessageLevels.Info, $"{Prefix}Started process {p.Id} as user {p.User.ToQuoted()} in session {s.Id}");
                s.Process = p;
                if (Paused)
                    p.Send(CommandPause);
                try
                {
                    int code;
                    try
                    {
                        code = await p.WaitForExit(stop).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        code = await StopProcess(p).ConfigureAwait(false);
                    }
                    Manager.AddMessage(MessageLevels.Info, $"{Prefix}Process {p.Id} of user {p.User.ToQuoted()} in session {s.Id} exited with code {code}");
                    return code;
                }
                finally
                {
                    s.Process = null;
                }
            }
            finally
            {
                if (pipe != null)
                    ipc.ClosePipe(pipe);
            }
        }

        async Task<int> StopProcess(UserProcess p)
        {
            p.Send(CommandStop);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(0, P.StopTimeoutSeconds)));
            try
            {
                return await p.WaitForExit(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            Manager.AddMessage(MessageLevels.Warning, $"{Prefix}Process {p.Id} of user {p.User.ToQuoted()} didn't exit in time, killing it");
            p.Kill();
            using var killed = new CancellationTokenSource(5000);
            return await p.WaitForExit(killed.Token).ConfigureAwait(false);
        }

        void SendAll(Byte command)
        {
            lock (Sessions)
                foreach (var s in Sessions.Values)
                    s.Process?.Send(command);
        }

        /// <summary>
        /// Pause the services of the user processes
        /// </summary>
        public void Pause()
        {
            Paused = true;
            SendAll(CommandPause);
        }

        /// <summary>
        /// Resume the services of the user processes
        /// </summary>
        public void Continue()
        {
            Paused = false;
            SendAll(CommandResume);
        }

        /// <summary>
        /// Stop all user processes and wait for them to exit
        /// </summary>
        public void Dispose()
        {
            Task[] tasks;
            lock (Sessions)
            {
                IsDisposed = true;
                foreach (var s in new List<Session>(Sessions.Values))
                    StopSession(s);
                tasks = [.. Stopping.Keys];
            }
            try
            {
                Task.WaitAll(tasks);
            }
            catch
            {
            }
        }
    }


    /// <summary>
    /// Starts a single user process as the current user, used by the console mode ("debug" and "execute").
    /// </summary>
    sealed class ConsoleUserProcessLauncher : IUserProcessLauncher
    {
        public IReadOnlyCollection<int> GetSessions() => [0];

        public UserProcess Start(int sessionId, Func<String, String> getArgs)
        {
            var exe = SystemHelper.GetCommandAndArgs(out var args, ServiceHost.GetCommand(getArgs(null)));
            var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                WorkingDirectory = EnvInfo.ExecutableDir,
            });
            return new UserProcess(p, Environment.UserName, p.StandardInput.BaseStream);
        }
    }

}
