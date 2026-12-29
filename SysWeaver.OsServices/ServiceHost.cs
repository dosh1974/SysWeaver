
using System;
using System.Collections.Generic;
using System.IO;
using SysWeaver.Serialization;
using SysWeaver.MicroService;
using System.Runtime.InteropServices;
using System.Threading;
using SysWeaver.Auth;
using System.Diagnostics;
using System.Reflection;

namespace SysWeaver.OsServices
{



    /// <summary>
    /// Entry point for running an application as an OS service (Windows service, systemd or SysVinit), see <see cref="Run"/>.
    /// Also contains helpers for backing up and recognizing backed up manifest (configuration) files.
    /// </summary>
    public static partial class ServiceHost
    {

        /// <summary>
        /// Get the command line used to start this executable (<see cref="EnvInfo.ExecCommand"/>), optionally with arguments appended.
        /// Used by the OS specific hosts when registering the service.
        /// </summary>
        /// <param name="args">Optional arguments to append (separated by a space), ex: "daemon".</param>
        /// <returns>The command line.</returns>
        public static String GetCommand(String args = null)
        {
            var cmd = EnvInfo.ExecCommand;
            if (!String.IsNullOrEmpty(args))
                cmd = String.Join(' ', cmd, args);
            return cmd;
        }



        static readonly IReadOnlySet<ServiceVerbs> RequireServiceHost = ReadOnlyData.Set(
            ServiceVerbs.Status,
            ServiceVerbs.Install,
            ServiceVerbs.Uninstall,
            ServiceVerbs.Reinstall,
            ServiceVerbs.Start,
            ServiceVerbs.Stop,
            ServiceVerbs.Pause,
            ServiceVerbs.Continue,
            ServiceVerbs.Restart,
            ServiceVerbs.Daemon,
            ServiceVerbs.Hash,
            ServiceVerbs.Seal,
            ServiceVerbs.Unseal,
            ServiceVerbs.BackupTpm,
            ServiceVerbs.RestoreTpm
        );

        static readonly IReadOnlyDictionary<ServiceVerbs, int> ArgCounts = new Dictionary<ServiceVerbs, int>()
        {
            { ServiceVerbs.Hash, 2 },
            { ServiceVerbs.Seal, 1 },
            { ServiceVerbs.Unseal, 1 },
            { ServiceVerbs.BackupTpm, 2 },
            { ServiceVerbs.RestoreTpm, 2 },
        }.Freeze();

        static readonly IReadOnlyDictionary<String, ServiceVerbs> Verbs = new Dictionary<string, ServiceVerbs>(StringComparer.Ordinal)
        {
            { "-h", ServiceVerbs.Help },
            { "/h", ServiceVerbs.Help },
            { "-help", ServiceVerbs.Help },
            { "/help", ServiceVerbs.Help },
            { "-?", ServiceVerbs.Help },
            { "/?", ServiceVerbs.Help },
            { "?", ServiceVerbs.Help },
            { "help", ServiceVerbs.Help },
            { "status", ServiceVerbs.Status },
            { "install", ServiceVerbs.Install },
            { "uninstall", ServiceVerbs.Uninstall },
            { "reinstall", ServiceVerbs.Reinstall },
            { "start", ServiceVerbs.Start },
            { "stop", ServiceVerbs.Stop },
            { "pause", ServiceVerbs.Pause },
            { "continue", ServiceVerbs.Continue },
            { "restart", ServiceVerbs.Restart },
            { "debug", ServiceVerbs.Debug },
            { "execute", ServiceVerbs.Execute },
            { "daemon", ServiceVerbs.Daemon },
            { "hash", ServiceVerbs.Hash },
            { "seal", ServiceVerbs.Seal },
            { "unseal", ServiceVerbs.Unseal },
            { "backup_tpm", ServiceVerbs.BackupTpm },
            { "restore_tpm", ServiceVerbs.RestoreTpm },
            { "user", ServiceVerbs.User },
        }.Freeze();




        static void Header(ServiceParams p, IServiceHost serviceHost)
        {
            Console.WriteLine();
            var logo = p.AsciiLogo;
            if (logo == null)
                SysWeaverLogo.Draw();
            else
                SysWeaverLogo.Draw(ConsoleColor.Blue, ConsoleColor.DarkBlue, ConsoleColor.Green);
            Console.WriteLine();
            if (p.Name == p.DisplayName)
            {
                Console.Write("This is the ");
                ConsoleTools.ForegroundColor = ConsoleColor.White;
                Console.Write(p.Name);
                ConsoleTools.ResetColor();
                Console.Write(" service");
            }else
            {
                ConsoleTools.ForegroundColor = ConsoleColor.Magenta;
                Console.Write(p.DisplayName);
                ConsoleTools.ResetColor();
                Console.Write(" [");
                ConsoleTools.ForegroundColor = ConsoleColor.White;
                Console.Write(p.Name);
                ConsoleTools.ResetColor();
                Console.Write(" service]");
            }
            var desc = p.Description;
            if (!String.IsNullOrEmpty(desc))
            {
                Console.WriteLine(":");
                ConsoleTools.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine(desc);
                ConsoleTools.ResetColor();
            }
            else
            {
                Console.WriteLine(".");
                ConsoleTools.ResetColor();
            }
            if (serviceHost != null)
            {
                Console.WriteLine();
                Console.WriteLine("Service System: " + serviceHost.Name);
            }
            if (logo != null)
            {
                Console.WriteLine();
                AsciiTools.RenderColor(logo, AsciiTools.ConsolePalette);
            }
        }

        static bool WriteAction(ServiceParams p, IServiceHost serviceHost, ServiceVerbs verb)
        {
            var action = verb.Action();
            if (action == null)
                return false;
            Header(p, serviceHost);
            Console.WriteLine();
            ConsoleTools.ForegroundColor = ConsoleColor.Cyan;
            Console.Write(action);
            ConsoleTools.ResetColor();
            return true;
        }

        static int Usage(ServiceParams p, ServiceResponse i, IServiceHost sm)
        {
            Header(p, sm);
            Console.WriteLine();
            if (sm != null)
            {
                if (sm.IsElevated || (!sm.NeedElevation(ServiceVerbs.Status)))
                {
                    Console.Write("Status: ");
                    var c = (int)sm.Status();
                    WriteStatus(c);
                }
            }
            Console.WriteLine();
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.Write("Use: ");
            ConsoleTools.ForegroundColor = ConsoleColor.White;
            Console.Write(Path.GetFileName(EnvInfo.Executable).ToQuoted());
            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine(" [Command]");
            Console.Write("[Command]");
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine(" is one of the following:");
            void item(string cmd, string text)
            {
                ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                Console.Write("  " + cmd);
                var space = new String(' ', Math.Max(0, 12 - cmd.Length));
                Console.Write(space);
                ConsoleTools.ForegroundColor = ConsoleColor.Gray;
                Console.Write(" = ");
                ConsoleTools.ForegroundColor = ConsoleColor.White;
                Console.WriteLine(text);
            }
            item("help", "this text.");
            item("status", "display current status.");
            item("install", "install the service (not start).");
            item("uninstall", "stop (if running) and uninstall the service.");
            item("reinstall", "uninstall and install or start if the service is running.");
            item("start", "install (if not installed) and start the service.");
            item("stop", "stop the service.");
            item("pause", "pause the service.");
            item("continue", "resumes the service when paused.");
            item("restart", "restart the service process.");
            item("execute", "run as a command line program.");
            item("debug", "run as a command line program with more verbose output.");
            if (p.UserProcess != null)
                item("user", "run only the user process (to debug it), it's normally started by the service.");
            item("hash [user] [password]", "compute and display a users file line with a password verifier (\"$s1$...\", for the simple authorizer of this service).");
            item("seal [file|base64]", "seal (machine bound encryption, TPM if available) the key or password in a credentials file in place, or Base64 data (output as Base64).");
            item("unseal [file|base64]", "unseal a credentials file in place, or Base64 data (output as Base64). Interactive only, elevated.");
            item("backup_tpm [zip] [password]", "backup the machine key to a new password protected zip file. Interactive only, elevated.");
            item("restore_tpm [zip] [password]", "restore the machine key from a backup. Interactive only, elevated.");
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine("  Backup passwords: " + BackupPasswordPolicy.Describe());
            ConsoleTools.ResetColor();
            var ci = i.ToExitCode(ServiceVerbs.Help);
            Environment.Exit(ci);
            return ci;
        }

        /// <summary>
        /// Get the binding (<see cref="SimpleAuthorizerParams.AppHashString"/>) and iteration count (<see cref="SimpleAuthorizerParams.ScramIterations"/>)
        /// of the <see cref="SimpleAuthorizer"/> in the service manifest of this executable, the defaults (entry assembly name, default iterations) if there is none.
        /// </summary>
        /// <returns>The binding, the iterations (0 is the default) and a warning (null if none)</returns>
        static (String Binding, int Iterations, String Warning) GetSimpleAuthorizerBinding()
        {
            var binding = EnvInfo.AppAssemblyName;
            int iterations = 0;
            String warning = null;
            var fn = ServiceManager.GetManifestFileName();
            if (fn == null)
                return (binding, iterations, null);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fn), new System.Text.Json.JsonDocumentOptions
                {
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                    return (binding, iterations, null);
                bool found = false;
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    if ((e.ValueKind != System.Text.Json.JsonValueKind.Object) || !e.TryGetProperty("Type", out var t) || (t.ValueKind != System.Text.Json.JsonValueKind.String))
                        continue;
                    var tn = t.GetString() ?? "";
                    if (!tn.StartsWith(typeof(SimpleAuthorizer).FullName + ",", StringComparison.Ordinal))
                        continue;
                    var b = EnvInfo.AppAssemblyName;
                    int it = 0;
                    if (e.TryGetProperty("Params", out var p) && (p.ValueKind == System.Text.Json.JsonValueKind.Object))
                    {
                        if (p.TryGetProperty(nameof(SimpleAuthorizerParams.AppHashString), out var a) && (a.ValueKind == System.Text.Json.JsonValueKind.String) && !String.IsNullOrEmpty(a.GetString()))
                            b = a.GetString();
                        if (p.TryGetProperty(nameof(SimpleAuthorizerParams.ScramIterations), out var i) && (i.ValueKind == System.Text.Json.JsonValueKind.Number))
                            it = i.GetInt32();
                    }
                    if (found && ((b != binding) || (it != iterations)))
                        warning = "The manifest has several simple authorizers with different settings, the first one is used";
                    if (!found)
                    {
                        binding = b;
                        iterations = it;
                        found = true;
                    }
                }
            }
            catch (Exception ex)
            {
                warning = "Failed to read the manifest " + fn.ToQuoted() + " (the defaults are used): " + ex.Message;
            }
            return (binding, iterations, warning);
        }

        static int Hash(ServiceParams p, IServiceHost sm, String user, String password)
        {
            Header(p, sm);
            Console.WriteLine();
            user = user?.Trim();
            password = password?.Trim();
            if (String.IsNullOrEmpty(user))
            {
                ConsoleTools.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Invalid user name!");
                Console.WriteLine("Must be atleast one character!");
                ConsoleTools.ResetColor();
                ConsoleTools.SetProgress(ConsoleProgressDisplays.Error, 100);
                Environment.Exit(ServiceResponseHelper.ExitInvalidArguments);
                return ServiceResponseHelper.ExitInvalidArguments;
            }
            var pe = AuthTools.ValidatePassword(password);
            if (pe != null)
            {
                ConsoleTools.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Invalid password!");
                Console.WriteLine(pe);
                Console.WriteLine(AuthTools.PasswordRules);
                ConsoleTools.ResetColor();
                ConsoleTools.SetProgress(ConsoleProgressDisplays.Error, 100);
                Environment.Exit(ServiceResponseHelper.ExitInvalidArguments);
                return ServiceResponseHelper.ExitInvalidArguments;
            }
            var (binding, iterations, warning) = GetSimpleAuthorizerBinding();
            if (warning != null)
            {
                ConsoleTools.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine(warning);
            }
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.WriteLine("Binding: " + binding + ", iterations: " + ScramTools.ClampIterations(iterations));
            Console.Write("User line: ");
            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
            Console.Write(user);
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.Write(":");
            ConsoleTools.ForegroundColor = ConsoleColor.White;
            Console.WriteLine(AuthTools.ComputeSimpleVerifier(user, password, binding, iterations));
            ConsoleTools.ResetColor();
            ConsoleTools.SetProgress(ConsoleProgressDisplays.Disabled, 0);
            Environment.Exit(ServiceResponseHelper.ExitSuccess);
            return ServiceResponseHelper.ExitSuccess;
        }

        static void WriteCode(int code)
        {
            ServiceResponse r = (ServiceResponse)code;
            if (r <= 0)
                ConsoleTools.ForegroundColor = ConsoleColor.Red;
            else
                ConsoleTools.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(r.Text());
            ConsoleTools.ResetColor();
        }

        static void WriteStatus(int code)
        {
            ServiceStatus r = (ServiceStatus)code;
            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine(r.Text());
            ConsoleTools.ResetColor();
        }

        static int Reinstall(IServiceHost serviceManager)
        {
            var status = serviceManager.Status();
            var ret = serviceManager.Uninstall();
            switch (ret)
            {
                case ServiceResponse.Ok:
                case ServiceResponse.NotInstalled:
                    break;
                default:
                    return (int)ret;
            }
            switch (status)
            {
                case ServiceStatus.Running:
                case ServiceStatus.StartPending:
                case ServiceStatus.PausePending:
                case ServiceStatus.ContinuePending:
                case ServiceStatus.Paused:
                    return (int)serviceManager.Start();
            }
            return (int)serviceManager.Install();
        }

        static int Restart(IServiceHost serviceManager)
        {
            var ret = serviceManager.Stop();
            switch (ret)
            {
                case ServiceResponse.Ok:
                case ServiceResponse.AlreadyStopping:
                case ServiceResponse.NotRunning:
                    break;
                default:
                    return (int)ret;
            }
            return (int)serviceManager.Start();
        }

        /// <summary>
        /// Get the program and arguments to run this application with a verb: the command of <see cref="GetCommand"/> ("host" or "host asm.dll") followed by the verb.
        /// </summary>
        /// <param name="verb">The verb.</param>
        /// <param name="args">The arguments, ex: "/opt/app/MyService.dll" restart (the path is quoted if it contains spaces).</param>
        /// <returns>The program, ex: "/usr/bin/dotnet" or "/opt/app/MyService".</returns>
        internal static String GetVerbCommand(ServiceVerbs verb, out String args) => SystemHelper.GetCommandAndArgs(out args, GetCommand(verb.ToString().FastToLower()));

        static void StartSelf(ServiceVerbs verb, String what, ServiceManager man, bool hidden)
        {
            var cmd = GetVerbCommand(verb, out var args);
            var msg = what + " service using command: " + cmd.ToQuoted() + " " + args;
            if (man == null)
                Console.WriteLine(msg);
            else
                man.AddMessage(msg);
            ProcessStartInfo p = new ProcessStartInfo();
            p.Arguments = args;
            if (hidden)
            {
                p.WindowStyle = ProcessWindowStyle.Hidden;
                p.CreateNoWindow = true;
            }
            p.FileName = cmd;
            Process.Start(p);
        }

        /// <summary>
        /// Never call directly, used internally by OS specific hosts as the restart callback of the <see cref="ServiceManager"/> (the default <see cref="IServiceHost.RequestRestart"/>).
        /// Starts a new hidden process of this application (<see cref="GetCommand"/>, ex: "dotnet MyService.dll") with the "restart" verb (that stops and starts the service using the OS service system).
        /// Not used under systemd: that process would be killed when the unit is stopped, systemd restarts the service itself.
        /// </summary>
        /// <param name="man">The service manager used to log the restart, or null to write to the console.</param>
        public static void RestartService(ServiceManager man) => StartSelf(ServiceVerbs.Restart, "Restarting", man, true);

        /// <summary>
        /// Start a new hidden process of this application with the "start" verb, the default <see cref="IServiceHost.RequestRestart"/> of the auto recovery.
        /// </summary>
        internal static void StartService() => StartSelf(ServiceVerbs.Start, "Starting", null, true);


        static void DoRestart(ServiceVerbs verb) => StartSelf(verb, "Restarting", null, false);

        /// <summary>
        /// Get the exit code to return for the result of <see cref="IServiceHost.RunElevated"/>: the exit code of the elevated process, but a value outside 0-255
        /// (ex: -1 when the elevation program couldn't be started) becomes <see cref="ServiceResponseHelper.ExitGenericError"/> (1), all exit codes stay in 0-255.
        /// </summary>
        /// <param name="exitCode">The result of <see cref="IServiceHost.RunElevated"/>.</param>
        /// <returns>The exit code, 0-255.</returns>
        internal static int ToElevatedExitCode(int exitCode) => ((exitCode < 0) || (exitCode > 255)) ? ServiceResponseHelper.ExitGenericError : exitCode;

        /// <summary>
        /// Kept alive (and owned) for the lifetime of a console mode ("debug" / "execute") process, so that a new console mode instance of the same application
        /// (ex: started by a restart) waits for this one to exit. Released by the OS when the process exits.
        /// </summary>
        static Mutex ConsoleInstanceLock;

        /// <summary>
        /// Get the name of the named mutex that identifies the console mode instances of an application.
        /// </summary>
        /// <param name="executable">The executable (or entry assembly) path, ex: <see cref="EnvInfo.Executable"/>, compared case insensitive.</param>
        /// <returns>"Global\SysWeaver.OsServices.Console." followed by 32 hex digits (a hash of the path), global so that instances in other sessions are found too.</returns>
        static String GetConsoleInstanceLockName(String executable)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(executable.ToUpperInvariant()));
            return "Global\\SysWeaver.OsServices.Console." + Convert.ToHexString(hash, 0, 16);
        }

        /// <summary>
        /// Acquire a named mutex, waiting for another owner (another console mode instance of the same application) to release it (or exit).
        /// </summary>
        /// <param name="name">The mutex name.</param>
        /// <param name="timeOut">The maximum time to wait.</param>
        /// <param name="isCancelled">Called while waiting (every 10 ms), return true to stop waiting.</param>
        /// <param name="onWait">Called once if the mutex is owned by someone else (i.e. before waiting).</param>
        /// <param name="result">1 = acquired (also if the other owner exited without releasing it), 0 = timed out (or the mutex couldn't be created), -1 = cancelled.</param>
        /// <returns>The acquired mutex (owned by the calling thread), null if not acquired.</returns>
        static Mutex AcquireInstanceLock(String name, TimeSpan timeOut, Func<bool> isCancelled, Action onWait, out int result)
        {
            Mutex m;
            try
            {
                m = new Mutex(false, name);
            }
            catch
            {
                result = 0;
                return null;
            }
            var giveUpAt = DateTime.UtcNow + timeOut;
            for (int i = 0; ; ++i)
            {
                try
                {
                    if (m.WaitOne(i == 0 ? 0 : 10))
                    {
                        result = 1;
                        return m;
                    }
                }
                catch (AbandonedMutexException)
                {
                    result = 1;
                    return m;
                }
                if (i == 0)
                    onWait?.Invoke();
                if (DateTime.UtcNow > giveUpAt)
                {
                    m.Dispose();
                    result = 0;
                    return null;
                }
                if (isCancelled?.Invoke() ?? false)
                {
                    m.Dispose();
                    result = -1;
                    return null;
                }
            }
        }

        static readonly IReadOnlyDictionary<int, char> BackLocs = new Dictionary<int, char>
        {
            { 4, '-' },
            { 7, '-' },
            { 10, '_' },
            { 13, '_' },
            { 16, '_' },
        }.Freeze();

        static bool LegacyIsConfigBackupName(String filename, out string orgName)
        {
            orgName = null;
            var e = filename.LastIndexOf('.');
            if (e < 0)
                return false;
            var ext = filename.Substring(e);
            filename = filename.Substring(0, e);
            e = filename.LastIndexOf('.');
            if (e < 0)
                return false;
            orgName = filename.Substring(0, e) + ext;
            filename = filename.Substring(e + 1);
            if (filename.FastEquals("LastGood"))
                return true;
            var len = filename.Length;
            if (len < 19)
                return false;
            var bl = BackLocs;
            for (int i = 0; i < 19; ++i)
            {
                var c = filename[i];
                if (bl.TryGetValue(i, out var m))
                {
                    if (m == c)
                        continue;
                    return false;
                }
                if (c < '0')
                    return false;
                if (c > '9')
                    return false;
            }
            if (len == 19)
                return true;
            if ((filename[19] != '_') || (len == 20))
                return false;
            for (int i = 20; i < len; ++ i)
            {
                var c = filename[i];
                if (c < '0')
                    return false;
                if (c > '9')
                    return false;
            }
            return true;
        }

        static readonly IReadOnlyDictionary<int, char> NewBackLocs = new Dictionary<int, char>
        {
            { 8, '-' },
            { 11, '-' },
            { 14, '_' },
            { 17, '_' },
            { 20, '_' },
            { 23, '_' },
            { 28, '-' },
            { 31, '-' },
            { 34, '_' },
            { 37, '_' },
            { 40, '_' },
        }.Freeze();
        static bool NewIsConfigBackupName(String filename, out string orgName)
        {
            //"Bak_2012-12-01_09_40_20_2012-12-01_09_40_20.File.json"
            //"Bak_2012-12-01_09_40_20_2012-12-01_09_40_20_1212.File.json"
            orgName = null;
            if (!filename.FastStartsWith("Bak_"))
                return false;
            var bak = filename.SplitFirst('.', out orgName);
            if (String.IsNullOrEmpty(orgName))
                return false;
            var len = bak.Length;
            if (len < 43)
                return false;
            var bl = NewBackLocs;
            for (int i = 4; i < 43; ++ i)
            {
                var c = filename[i];
                if (bl.TryGetValue(i, out var m))
                {
                    if (m == c)
                        continue;
                    return false;
                }
                if (c < '0')
                    return false;
                if (c > '9')
                    return false;
            }
            if (len == 43)
                return true;
            if ((filename[43] != '_') || (len == 44))
                return false;
            for (int i = 44; i < len; ++i)
            {
                var c = filename[i];
                if (c < '0')
                    return false;
                if (c > '9')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Check if a file name is a backup name created by <see cref="GetConfigBackupName"/> ("Bak_[yyyy-MM-dd_HH_mm_ss]_[yyyy-MM-dd_HH_mm_ss]{_N}.Name.ext"),
        /// or a legacy backup name ("Name.[yyyy-MM-dd_HH_mm_ss]{_N}.ext" or "Name.LastGood.ext").
        /// The comparison is case sensitive and the date parts must be digits with the exact separators (the dates are not validated further, ex: month 13 is accepted).
        /// </summary>
        /// <param name="filename">The file name (no directory).</param>
        /// <param name="orgName">If a backup name, the original file name, else undefined (may be non-null).</param>
        /// <returns>True if the name is a backup name.</returns>
        public static bool IsConfigBackupName(String filename, out string orgName)
        {
            if (NewIsConfigBackupName(filename, out orgName))
                return true;
            return LegacyIsConfigBackupName(filename, out orgName);
        }

        static String GetDateTimeFn(DateTime dt)
        {
            var fi = dt.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
            fi = fi.Replace(':', '_');
            fi = fi.Replace('T', '_');
            return fi;
        }

        /// <summary>
        /// Create a non-existing backup file name: "Bak_[Now]_[lastWrite]{_N}.filename" in the given folder, using local time formatted as yyyy-MM-dd_HH_mm_ss.
        /// </summary>
        /// <param name="path">The folder.</param>
        /// <param name="filename">The original file name (no directory).</param>
        /// <param name="lastWrite">The last write time of the file being backed up.</param>
        /// <returns>The full path of a file that didn't exist when checked (not reserved, so racy with concurrent callers).
        /// If the first candidate exists, "_0", "_1", ... is appended to the dates.</returns>
        public static String AppendDateAndMakeUnique(String path, String filename, DateTime lastWrite)
        {
            String unique = "";
            for (long i = 0; ; ++i)
            {
                var fn = Path.Combine(path, String.Concat(
                "Bak_",
                GetDateTimeFn(DateTime.Now),
                '_',
                GetDateTimeFn(lastWrite),
                unique,
                '.',
                filename));
                if (!File.Exists(fn))
                    return fn;
                unique = "_" + i;
            }
        }

        /// <summary>
        /// Get a unique backup file name (in the same folder) for a file, if the file already is a backup the original name is used as the base.
        /// </summary>
        /// <param name="t">The file to backup.</param>
        /// <returns>The full path of the backup file.</returns>
        public static String GetConfigBackupName(FileInfo t)
        {
            var name = t.Name;
            if (IsConfigBackupName(t.Name, out var org))
                name = org;
            return AppendDateAndMakeUnique(t.DirectoryName, name, t.LastWriteTime);
        }

        /// <summary>
        /// Copy a file to a new backup file (see <see cref="GetConfigBackupName"/>) in the same folder.
        /// A new backup is made on every call, even if an existing backup has identical content.
        /// </summary>
        /// <param name="filename">The file to backup.</param>
        /// <param name="log">Optional message host for logging, if null messages are written to the console.</param>
        /// <returns>True if the file was backed up or doesn't exist, false if the copy failed.</returns>
        public static bool BackupConfig(String filename, IMessageHost log = null)
        {
            var t = new FileInfo(filename);
            if (!t.Exists)
                return true;
            //  The backup name is always a new (non-existing) file, so a new backup is always made (callers such as the server manager's
            //  ActivateConfig rely on this, since they move an existing backup over the original afterwards).
            var fn = GetConfigBackupName(t);
            var ex = PathExt.TryCopyFile(filename, fn);
            if (ex != null)
            {
                if (log == null)
                {
                    Console.WriteLine("Failed to back up file " + filename.ToQuoted() + " to " + fn.ToQuoted());
                    Console.WriteLine("Exception: " + ex);
                }
                else
                    log.AddMessage(MessageLevels.Warning, $"Failed to back up file {filename.ToQuoted()} to {fn.ToQuoted()}", ex);
                return false;
            }
            if (log == null)
                Console.WriteLine("Backed up file " + filename.ToQuoted() + " to " + fn.ToQuoted());
            else
                log.AddMessage(MessageLevels.Info, $"Backed up file {filename.ToQuoted()} to {fn.ToQuoted()}");
            return true;
        }

        static void SaveWorkingManifest(ServiceManager man)
        {
            AppDomain.CurrentDomain.UnhandledException -= ReplaceFaultyManifestAndRestart;
            var current = man.ManifestFileName;
            if (current == null)
                return;
            var baseName = Path.Combine(Path.GetDirectoryName(current), Path.GetFileNameWithoutExtension(current));
            var lastGood = baseName + ".LastGood" + Path.GetExtension(current);
            if (FileHash.FilesAreEqual(current, lastGood))
                return;
            BackupConfig(lastGood, man);
            try
            {
                File.Copy(current, lastGood, true);
                man.AddMessage(MessageLevels.Info, $"Saved the current configuration, as the last good configuration: {lastGood.ToQuoted()}");
            }
            catch (Exception ex)
            {
                man.AddMessage(MessageLevels.Warning, $"Failed to save the current configuration, as the last good configuration: {lastGood.ToQuoted()}", ex);
            }
        }

        static void WatchFaultyManifest(Action doRestart)
        {
            RestartAfterFault = doRestart;
            AppDomain.CurrentDomain.UnhandledException += ReplaceFaultyManifestAndRestart;
        }
        static Action RestartAfterFault;

        static void ReplaceFaultyManifestAndRestart(object sender, UnhandledExceptionEventArgs e)
        {
            var current = ServiceManager.GetManifestFileName();
            var baseName = Path.Combine(Path.GetDirectoryName(current), Path.GetFileNameWithoutExtension(current));
            var baseExt = Path.GetExtension(current);
            var lastGood = baseName + ".LastGood" + baseExt;
            if (!File.Exists(lastGood))
            {
                Console.WriteLine("No last good configuration file " + lastGood.ToQuoted() + " found, won't restart the service.");
                return;
            }
            if (FileHash.FilesAreEqual(current, lastGood))
            {
                Console.WriteLine("The last good configuration file " + lastGood.ToQuoted() + " is identical to the current config, won't restart the service.");
                return;
            }
            if (Debugger.IsAttached)
            {
                Console.WriteLine("Will not restore last known good configuration when debugging");
                return;
            }
            var replaced = baseName + ".Replace" + baseExt;
            try
            {
                File.Copy(current, replaced, true);
                Console.WriteLine("Saved the current configuration, as the replaced configuration: " + replaced.ToQuoted());
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to save the current configuration, as the replaced configuration: " + replaced.ToQuoted());
                Console.WriteLine("Exception: " + ex);
                Console.WriteLine("Won't replace the current configuration since we couldn't back it up hence won't restart the service.");
                return;
            }
            BackupConfig(current, null);
            try
            {
                File.Copy(lastGood, current, true);
                Console.WriteLine("Saved the last good configuration, as the current configuration: " + current.ToQuoted());
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to save the last good configuration, as the current configuration: " + current.ToQuoted());
                Console.WriteLine("Exception: " + ex);
                try
                {
                    File.Copy(replaced, current, true);
                    Console.WriteLine("Restored the current configuration from the replaced configuration: " + current.ToQuoted());
                }
                catch (Exception ex2)
                {
                    Console.WriteLine("Failed to restore the current configuration from the replaced configuration: " + current.ToQuoted());
                    Console.WriteLine("Exception: " + ex2);
                }
                Console.WriteLine("Won't restart the service.");
                return;
            }
            var f = RestartAfterFault;
            if (f == null)
            {
                Console.WriteLine("Can't restart, no restart function have been registered");
                return;
            }
            Console.WriteLine("Restarting process");
            f();
        }

        /// <summary>
        /// The maximum size of the error file, when exceeded the next error replaces the content (a service that fails is typically restarted over and over).
        /// </summary>
        const long MaxErrorFileSize = 2 << 20;

        /// <summary>
        /// Append an exception to the error file: "[<see cref="EnvInfo.ExecutableBase"/>].err", i.e. next to the default log file, ex: "MyService.err".
        /// A process started by the OS has no console, and the exception may happen before there is a log (ex: an assembly that can't be loaded).
        /// Never throws (the folder may not be writable).
        /// </summary>
        /// <param name="what">What failed.</param>
        /// <param name="ex">The exception.</param>
        static void WriteError(String what, Exception ex)
            => WriteError(what + ":" + Environment.NewLine + ex.ToString());

        /// <summary>
        /// Append an error line to the error file: "[<see cref="EnvInfo.ExecutableBase"/>].err", see <see cref="WriteError(string, Exception)"/>.
        /// Never throws (the folder may not be writable).
        /// </summary>
        /// <param name="text">The error text.</param>
        static void WriteError(String text)
        {
            try
            {
                var fn = GetErrorFile();
                //  Only the verb, the other arguments may be secret (the password of "hash")
                var args = Environment.GetCommandLineArgs();
                text = String.Concat(
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture),
                    " [", args.Length > 1 ? args[1] : "", "] ",
                    text, Environment.NewLine, Environment.NewLine);
                var fi = new FileInfo(fn);
                if (fi.Exists && (fi.Length > MaxErrorFileSize))
                    File.WriteAllText(fn, text);
                else
                    File.AppendAllText(fn, text);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Run this from the main entrypoint of a command line program to run as a service.
        /// The first command line argument is the verb (see <see cref="ServiceVerbs"/>), ex: "install", "start", "debug" or "daemon" (used by the OS).
        /// Services will be loaded and created from service manifest file named: "ExecutableFile.Services.json".
        /// You can have different manifest files depending on the OS, using the syntax "ExecutableFile.Services.[OS].json", which is used instead when it exists.
        /// OS is <see cref="EnvInfo.OsPlatform"/> with the first letter in upper case (see ServiceManager.GetManifestFileName), one of the following:
        /// * Windows (ex: "MyService.Services.Windows.json").
        /// * Linux (ex: "MyService.Services.Linux.json", the case matters on Linux).
        /// * Osx, Freebsd or Unknown (no service host is implemented for these).
        /// </summary>
        /// <param name="p">Optional params, if null defaults are used. Name and display name are resolved and written back.</param>
        /// <param name="onStart">Optional callback to execute after all services in the manifest file have been created</param>
        /// <returns>The process exit code: 0 = success, non-zero = failure (all codes are in 0-255).
        /// The result of a service verb is mapped using <see cref="ServiceResponseHelper.ToExitCode"/> (ex: "start" of a running service and "stop" of a stopped service are a success),
        /// "status" uses <see cref="ServiceStatusHelper.ToExitCode"/> (0 = running, 3 = stopped, 4 = unknown, 150 + status for the others, ex: 151 = not installed).
        /// "help" exits with 0, "hash" with 0 on success and 2 on invalid input, an unknown verb or a wrong argument count with 2, a missing service system for this OS with 3,
        /// "debug" / "execute" with 0 and "daemon" with the exit code of <see cref="IServiceHost.Run"/> (0).
        /// A verb that was re-run elevated returns the exit code of the elevated process (1 if the elevation failed, ex: "sudo" isn't installed; a code outside 0-255 becomes 1).
        /// NOTE: the "help", "hash" and invalid command paths call <see cref="Environment.Exit"/> directly.</returns>
        /// <remarks>
        /// The OS specific <see cref="IServiceHost"/> is created by the <see cref="IServiceHostFactory"/> named "SysWeaver.OsServices.ServiceHostFactory[Platform]".
        /// Verbs that need elevation are re-run elevated using <see cref="IServiceHost.RunElevated"/> when the process isn't elevated.
        /// In console mode ("debug"/"execute") 'Esc' (or SIGINT/SIGTERM/SIGHUP/SIGQUIT) shuts down and 'Space' toggles pause; the process first waits up to 15 seconds for
        /// another console mode instance of the same application (same <see cref="EnvInfo.Executable"/>, compared case insensitive, using a global named mutex) to exit.
        /// Exceptions are caught and reported as exit code 1 (<see cref="ServiceResponse.GenericError"/>), and appended to the file "[<see cref="EnvInfo.ExecutableBase"/>].err"
        /// (next to the default log file, ex: "MyService.err"), as are invalid commands (unknown verb or wrong argument count, only the verb is written) and a missing service system.
        /// </remarks>
        public static int Run(ServiceParams p = null, Action<ServiceManager> onStart = null)
        {
            var setProgress = ConsoleTools.SetProgress;
            try
            {
                setProgress(ConsoleProgressDisplays.Indeterminate, 0);
                p = p ?? new ServiceParams();
                var name = p.Name;
                if (String.IsNullOrEmpty(name))
                    name = EnvInfo.AppName;
                p.Name = name;
                var fname = p.DisplayName ?? name;
                p.DisplayName = fname;
                if (p.AutoRecover)
                {
                    var ss = onStart;
                    onStart = man =>
                    {
                        ss?.Invoke(man);
                        SaveWorkingManifest(man);
                    };
                }
                IServiceHost serviceManager = null;
                String dname = String.Concat(typeof(ServiceHost).Namespace, '.', nameof(ServiceHost), "Factory", Environment.OSVersion.Platform);
                try
                {
                    var dtype = TypeFinder.Get(dname);
                    if (dtype == null)
                    {
                        var asmName = String.Concat(dname, ", ", dname);
                        dtype = TypeFinder.Get(asmName);
                    }
                    if (dtype == null)
                    {
                        var dllName = Path.Combine(EnvInfo.ExecutableDir, dname + ".dll");
                        var asm = Assembly.LoadFile(dllName);
                        dtype = asm.GetType(dname);
                        if (dtype == null)
                            dtype = TypeFinder.Get(dname);
                    }
                    if (dtype != null)
                    {
                        if (typeof(IServiceHostFactory).IsAssignableFrom(dtype))
                        {
                            try
                            {
                                serviceManager = (Activator.CreateInstance(dtype) as IServiceHostFactory).Create(p);
                            }
                            catch (Exception ex)
                            {
                                WriteError("Failed to create service manager instance for type: " + dtype.FullName.ToQuoted(), ex);
                                setProgress(ConsoleProgressDisplays.Error, 100);
                                ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                Console.WriteLine("Failed to create service manager instance for type: \"" + dtype.FullName + "\", exception: " + ex);
                                ConsoleTools.ResetColor();
                            }
                        }
                        else
                        {
                            setProgress(ConsoleProgressDisplays.Error, 100);
                            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                            Console.WriteLine("Service manager type \"" + dtype.FullName + "\" doesn't implement the expected \"" + typeof(IServiceHostFactory).FullName + "\" interface!");
                            ConsoleTools.ResetColor();
                        }
                    }else
                    {
                        setProgress(ConsoleProgressDisplays.Error, 100);
                        ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine("The type: \"" + dname + "\" can't be found!");
                        ConsoleTools.ResetColor();
                    }
                }
                catch (Exception ex)
                {
                    WriteError("Failed to load service manager type: " + dname.ToQuoted(), ex);
                    setProgress(ConsoleProgressDisplays.Error, 100);
                    ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Failed to load service manager type: \"" + dname + "\", exception: " + ex);
                    ConsoleTools.ResetColor();
                }

                ServiceVerbs verb = ServiceVerbs.None;
                var args = Environment.GetCommandLineArgs();
                var al = args.Length;
                if (al <= 1)
                {
                    if (ConsoleTools.IsConsoleAvailable)
                        verb = ServiceVerbs.Help;
                    else
                        verb = ServiceVerbs.Start;
                }
                else
                {
                    if (!Verbs.TryGetValue(args[1].FastToLower(), out verb))
                    {
                        //  The OS starts a service without a console, so the console output is lost: the file says why (the verb is in the line prefix)
                        WriteError("Invalid command, unknown verb (" + (al - 1) + " arguments), the executable is: " + EnvInfo.HostExecutable.ToQuoted());
                        setProgress(ConsoleProgressDisplays.Error, 100);
                        Console.WriteLine("Invalid command: " + Environment.CommandLine.ToQuoted());
                        return Usage(p, ServiceResponse.InvalidCommad, serviceManager);
                    }
                    ArgCounts.TryGetValue(verb, out var expectedCount);
                    expectedCount += 2;
                    //  The pipe name is optional
                    if ((verb == ServiceVerbs.User) && (al == 3))
                        expectedCount = 3;
                    if (al != expectedCount)
                    {
                        //  Only the counts, the arguments may be secret (ex: the password of "hash")
                        WriteError("Invalid command, expected " + (expectedCount - 1) + " arguments but got " + (al - 1));
                        setProgress(ConsoleProgressDisplays.Error, 100);
                        Console.WriteLine("Invalid command: " + Environment.CommandLine.ToQuoted());
                        return Usage(p, ServiceResponse.ToManyArgs, serviceManager);
                    }
                }
                if (serviceManager == null)
                {
                    if (RequireServiceHost.Contains(verb))
                    {
                        WriteError("Couldn't find a service system for this OS (" + Environment.OSVersion.Platform + "), expected a " + nameof(IServiceHostFactory).ToQuoted() + " type implementation named " + dname.ToQuoted());
                        setProgress(ConsoleProgressDisplays.Error, 100);
                        Header(p, serviceManager);
                        ConsoleTools.ForegroundColor = ConsoleColor.Red;
                        Console.WriteLine();
                        Console.WriteLine("Couldn't find a service system for this OS (" + Environment.OSVersion.Platform + ").");
                        Console.WriteLine("Expected a " + nameof(IServiceHostFactory).ToQuoted() + " type implementation named " + dname.ToQuoted());
                        ConsoleTools.ResetColor();
                        return ServiceResponse.UnhandledOs.ToExitCode(verb);
                    }
                }

                Action header = () => WriteAction(p, serviceManager, verb);
                //  Returns a ServiceResponse (or ServiceStatus for "status") value, or an exit code for the terminal verbs (toExitCode = null)
                Func<int> doIt = null;
                Action<int> onResponse = WriteCode;
                Func<int, int> toExitCode = r => ((ServiceResponse)r).ToExitCode(verb);
                Func<int, int> fromExitCode = c => (int)ServiceResponseHelper.FromExitCode(c);
                bool terminal = false;
                bool forceElevation = false;
                switch (verb)
                {
                    case ServiceVerbs.Daemon:
                        header = null;
                        onResponse = null;
                        toExitCode = null;
                        doIt = () =>
                        {
                            if (p.AutoRecover)
                                WatchFaultyManifest(() => serviceManager.RequestRestart(null, true));
                            if ((p.UserProcess != null) && !OperatingSystem.IsWindows())
                            {
                                var ss = onStart;
                                onStart = man =>
                                {
                                    ss?.Invoke(man);
                                    man.AddMessage("User processes are only supported by Windows services", MessageLevels.Warning);
                                };
                            }
                            return serviceManager.Run(onStart);
                        };
                        forceElevation = p.NeedToRunElevated;
                        terminal = true;
                        break;
                    case ServiceVerbs.User:
                        //  Never elevated, runs as the user
                        return RunUser(p, al > 2 ? args[2] : null);
                    case ServiceVerbs.Hash:
                        var hashResult = Hash(p, serviceManager, args[2], args[3]);
                        setProgress(ConsoleProgressDisplays.Disabled, 0);
                        return hashResult;
                    case ServiceVerbs.Seal:
                    case ServiceVerbs.Unseal:
                    case ServiceVerbs.BackupTpm:
                    case ServiceVerbs.RestoreTpm:
                        return RunSecretVerb(verb, p, serviceManager, args);
                    case ServiceVerbs.Help:
                        setProgress(ConsoleProgressDisplays.Disabled, 0);
                        return Usage(p, ServiceResponse.Ok, serviceManager);
                    case ServiceVerbs.Execute:
                    case ServiceVerbs.Debug:
                        {
                            //  Wait for another console mode instance of this application (same executable / entry assembly path) to exit, ex: when restarting
                            const int timeOutSeconds = 15;
                            bool waiting = false;
                            ConsoleInstanceLock = AcquireInstanceLock(GetConsoleInstanceLockName(EnvInfo.Executable), TimeSpan.FromSeconds(timeOutSeconds),
                                () => (!Console.IsInputRedirected) && Console.KeyAvailable && (Console.ReadKey(true).Key == ConsoleKey.Escape),
                                () =>
                                {
                                    waiting = true;
                                    ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                    Console.Write("Another instance of " + EnvInfo.Executable.ToQuoted() + " is running, waiting for it to close..");
                                    ConsoleTools.ResetColor();
                                }, out var lockResult);
                            if (lockResult < 0)
                            {
                                ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                Console.WriteLine("..cancelled!");
                                Console.WriteLine("'Esc' pressed, shutting down.");
                                ConsoleTools.ResetColor();
                                setProgress(ConsoleProgressDisplays.Disabled, 0);
                                return ServiceResponseHelper.ExitSuccess;
                            }
                            if (waiting)
                            {
                                if (lockResult > 0)
                                {
                                    ConsoleTools.ForegroundColor = ConsoleColor.Green;
                                    Console.WriteLine(".done!");
                                }
                                else
                                {
                                    ConsoleTools.ForegroundColor = ConsoleColor.Red;
                                    Console.WriteLine(".gave up after " + timeOutSeconds + " seconds!");
                                }
                                ConsoleTools.ResetColor();
                            }
                        }
                        header = null;
                        onResponse = null;
                        toExitCode = null;
                        forceElevation = p.NeedToRunElevated;
                        terminal = true;
                        doIt = () =>
                        {
                            Header(p, null);
                            Console.WriteLine();
                            Console.WriteLine("Running as a console program.");
                            bool restart = false;
                            //  Called from a signal / restart handler: must always end with Environment.Exit (an exception on that thread would abort the process)
                            void Shutdown(ServiceManager manager)
                            {
                                try
                                {
                                    manager.Dispose();
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine("Failed to dispose the services: " + ex);
                                }
                                ConsoleTools.ResetColor();
                                Console.WriteLine("All services disposed.");
                                Console.WriteLine();
                                SysWeaverLogo.RenderAvGradient();
                                setProgress(ConsoleProgressDisplays.Disabled, 0);
                                if (restart)
                                    DoRestart(verb);
                                Environment.Exit(ServiceResponseHelper.ExitSuccess);
                            }

                            int didAbort = 0;
                            void Restart(ServiceManager sm)
                            {
                                if (Interlocked.CompareExchange(ref didAbort, 1, 0) != 0)
                                    return;
                                ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                if (sm == null)
                                    Console.WriteLine("Restart process requested.");
                                else
                                    sm.AddMessage("Restart process requested.");
                                ConsoleTools.ResetColor();
                                restart = true;
                                Shutdown(sm);
                            }
                            if (p.AutoRecover)
                                WatchFaultyManifest(() => DoRestart(verb));
                            try
                            {
                                using (var manager = new ServiceManager(true, sm =>
                                {
                                    sm.AcceptMessageAbove = verb == ServiceVerbs.Debug ? MessageLevels.All : MessageLevels.Debug;
                                }, Restart))
                                {
                                    onStart?.Invoke(manager);
                                    if (p.UserProcess != null)
                                        UserProcessSupervisor.Create(manager, p.UserProcess, new ConsoleUserProcessLauncher()).Refresh();
                                    ConsoleTools.ForegroundColor = ConsoleColor.Cyan;
                                    manager.AddMessage("Press 'Esc' to exit.");
                                    setProgress(ConsoleProgressDisplays.Disabled, 0);
                                    ConsoleTools.ResetColor();
                                    //  Shuts down and exits the process (the main thread may stay blocked reading the console, nothing is written to stdin:
                                    //  that fails if stdin is redirected, ex: from a pipe)
                                    Action<PosixSignalContext> onAbort = c =>
                                    {
                                        if (Interlocked.CompareExchange(ref didAbort, 1, 0) != 0)
                                            return;
                                        c.Cancel = true;
                                        ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                        manager.AddMessage(MessageLevels.Info, $"Got {c.Signal}, shutting down.");
                                        ConsoleTools.ResetColor();
                                        Shutdown(manager);
                                    };


                                    void onPauseKey()
                                    {
                                        if (manager.IsPaused)
                                        {
                                            manager.AddMessage("'Space' pressed, resuming");
                                            manager.Resume();
                                        }
                                        else
                                        {
                                            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                            manager.AddMessage("'Space' pressed, pausing");
                                            ConsoleTools.ResetColor();
                                            manager.Pause();
                                            ConsoleTools.ForegroundColor = ConsoleColor.Cyan;
                                            manager.AddMessage("Press 'Space' to resume");
                                            ConsoleTools.ResetColor();
                                        }
                                    }

                                    Console.CancelKeyPress += (o, s) =>
                                    {
                                        onAbort(new PosixSignalContext(PosixSignal.SIGINT));
                                    };

                                    AppDomain.CurrentDomain.ProcessExit += (o, s) =>
                                    {
                                        onAbort(new PosixSignalContext(PosixSignal.SIGQUIT));
                                    };



                                    using (PosixSignalRegistration.Create(PosixSignal.SIGINT, onAbort))
                                    using (PosixSignalRegistration.Create(PosixSignal.SIGHUP, onAbort))
                                    using (PosixSignalRegistration.Create(PosixSignal.SIGQUIT, onAbort))
                                    using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, onAbort))
                                    {
                                        if (Console.IsInputRedirected)
                                        {
                                            for (; ; )
                                            {
                                                var c = Console.Read();
                                                if ((c == 27) || (c < 0))
                                                    break;
                                                if (c == 32)
                                                    onPauseKey();
                                            }
                                        }
                                        else
                                        {
                                            for (; ; )
                                            {
                                                var c = Console.ReadKey(true).Key;
                                                if (c == ConsoleKey.Escape)
                                                    break;
                                                if (c == ConsoleKey.Spacebar)
                                                    onPauseKey();
                                            }
                                        }
                                    }
                                    if (Interlocked.CompareExchange(ref didAbort, 1, 0) != 0)
                                        Thread.Sleep(60000);
                                    ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
                                    manager.AddMessage("'Esc' pressed, shutting down.");
                                    ConsoleTools.ResetColor();
                                }
                            }
                            finally
                            {
                                ConsoleTools.ResetColor();
                                Console.WriteLine("All services disposed.");
                                Console.WriteLine();
                                SysWeaverLogo.RenderAvGradient();
                                if (restart)
                                    DoRestart(verb);
                            }
                            return ServiceResponseHelper.ExitSuccess;
                        };
                        break;
                    case ServiceVerbs.Status:
                        doIt = () => (int)serviceManager.Status();
                        onResponse = WriteStatus;
                        toExitCode = s => ((ServiceStatus)s).ToExitCode();
                        fromExitCode = c => (int)ServiceStatusHelper.FromExitCode(c);
                        break;
                    case ServiceVerbs.Install:
                        doIt = () => (int)serviceManager.Install();
                        break;
                    case ServiceVerbs.Uninstall:
                        doIt = () => (int)serviceManager.Uninstall();
                        break;
                    case ServiceVerbs.Reinstall:
                        doIt = () => Reinstall(serviceManager);
                        break;
                    case ServiceVerbs.Start:
                        doIt = () => (int)serviceManager.Start();
                        break;
                    case ServiceVerbs.Stop:
                        doIt = () => (int)serviceManager.Stop();
                        break;
                    case ServiceVerbs.Pause:
                        doIt = () => (int)serviceManager.Pause();
                        break;
                    case ServiceVerbs.Continue:
                        doIt = () => (int)serviceManager.Continue();
                        break;
                    case ServiceVerbs.Restart:
                        doIt = () => Restart(serviceManager);
                        break;
                    default:
                        throw new NotImplementedException();
                }
                header?.Invoke();
                int c;
                if (serviceManager == null)
                {
                    c = doIt();
                }
                else
                {
                    if (serviceManager.IsElevated)
                    {
                        c = doIt();
                    }
                    else
                    {
                        if (forceElevation || serviceManager.NeedElevation(verb))
                        {
                            /*Console.WriteLine();
                            Console.WriteLine("Running elevated >>>" + EnvInfo.CommandLine + "<<<");
                            Console.WriteLine();*/
                            //  The elevated process returns an exit code, display the (most likely) result it represents
                            c = ToElevatedExitCode(serviceManager.RunElevated(EnvInfo.CommandLine, terminal, terminal));
                            onResponse?.Invoke(fromExitCode(c));
                            setProgress(ConsoleProgressDisplays.Disabled, 0);
                            return c;
                        }
                        else
                        {
                            c = doIt();
                        }
                    }
                }
                onResponse?.Invoke(c);
                setProgress(ConsoleProgressDisplays.Disabled, 0);
                return toExitCode == null ? c : toExitCode(c);
            }
            catch (Exception ex)
            {
                WriteError("Unhandled exception", ex);
                setProgress(ConsoleProgressDisplays.Error, 100);
                return ServiceResponseHelper.ExitGenericError;
            }
            finally
            {
                ConsoleTools.ResetColor();
            }
        }

    }
}
