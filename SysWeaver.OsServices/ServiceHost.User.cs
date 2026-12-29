using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SysWeaver.MicroService;

namespace SysWeaver.OsServices
{
    public static partial class ServiceHost
    {

        /// <summary>
        /// The main function of a user process (the "user" verb), see <see cref="ServiceParams.UserProcess"/>.
        /// </summary>
        /// <param name="p">The service parameters</param>
        /// <param name="pipe">The pipe name argument, null if started manually (runs until 'Esc' is pressed)</param>
        /// <returns>The exit code</returns>
        static int RunUser(ServiceParams p, String pipe)
        {
            var u = p.UserProcess;
            if (u == null)
            {
                WriteError("This service has no user process (" + nameof(ServiceParams) + "." + nameof(ServiceParams.UserProcess) + ")");
                return ServiceResponse.NotSupported.ToExitCode(ServiceVerbs.User);
            }
            if ((pipe != null) && (pipe != UserProcessSupervisor.NoPipe))
                IpcPipe.ProcessPipeName = pipe;
            ServiceManager.ManifestVariant = "User";
            //  Not disposed: used by background threads until the process exits
            var stop = new CancellationTokenSource();
            var main = u.Run;
            if (main != null)
            {
                StartUserControl(pipe != null, stop, null);
                stop.Token.Register(() =>
                {
                    //  The function may not be able to stop (ex: it shows a window)
                    var t = new Thread(() =>
                    {
                        Thread.Sleep(5000);
                        Environment.Exit(ServiceResponseHelper.ExitSuccess);
                    })
                    {
                        IsBackground = true
                    };
                    t.Start();
                });
                return main(stop.Token);
            }
            int exitCode = ServiceResponseHelper.ExitSuccess;
            using var manager = new ServiceManager(true, null, m =>
            {
                exitCode = UserProcessSupervisor.ExitCodeRestart;
                stop.Cancel();
            });
            if (manager.ManifestFileName == null)
                manager.AddMessage(MessageLevels.Warning, $"No user manifest found, expected \"{EnvInfo.ExecutableBase}.User.Services.json\"");
            u.OnStart?.Invoke(manager);
            ConsoleTools.SetProgress(ConsoleProgressDisplays.Disabled, 0);
            StartUserControl(pipe != null, stop, manager);
            Action<PosixSignalContext> onSignal = c =>
            {
                c.Cancel = true;
                stop.Cancel();
            };
            using (PosixSignalRegistration.Create(PosixSignal.SIGINT, onSignal))
            using (PosixSignalRegistration.Create(PosixSignal.SIGHUP, onSignal))
            using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, onSignal))
                stop.Token.WaitHandle.WaitOne();
            return exitCode;
        }

        /// <summary>
        /// Start a thread that receives the commands of the service (or key presses).
        /// </summary>
        /// <param name="supervised">True if started by a service, then the process stops when the standard input is closed</param>
        /// <param name="stop">Cancelled when the process should exit</param>
        /// <param name="manager">Paused and resumed, may be null</param>
        static void StartUserControl(bool supervised, CancellationTokenSource stop, ServiceManager manager)
        {
            var t = new Thread(() =>
            {
                try
                {
                    if (!supervised)
                    {
                        if (ConsoleTools.IsConsoleAvailable && !Console.IsInputRedirected)
                        {
                            while (Console.ReadKey(true).Key != ConsoleKey.Escape)
                            {
                            }
                            stop.Cancel();
                        }
                        return;
                    }
                    using var s = Console.OpenStandardInput();
                    for (; ; )
                    {
                        var c = s.ReadByte();
                        if ((c < 0) || (c == UserProcessSupervisor.CommandStop))
                            break;
                        if (c == UserProcessSupervisor.CommandPause)
                            manager?.Pause();
                        if (c == UserProcessSupervisor.CommandResume)
                            manager?.Resume();
                    }
                }
                catch (Exception ex)
                {
                    WriteError("Failed to read the commands of the service", ex);
                }
                stop.Cancel();
            })
            {
                IsBackground = true,
                Name = "User process control",
            };
            t.Start();
        }

        /// <summary>
        /// Get the error file, the folder of the executable is typically read only for a user process
        /// </summary>
        static String GetErrorFile()
        {
            if (ServiceManager.ManifestVariant == null)
                return EnvInfo.ExecutableBase + ".err";
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), EnvInfo.AppName);
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, Path.GetFileName(EnvInfo.ExecutableBase) + ".User.err");
        }

    }
}
