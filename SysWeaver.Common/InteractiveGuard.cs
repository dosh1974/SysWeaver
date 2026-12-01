using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

#pragma warning disable CA1416

namespace SysWeaver
{
    /// <summary>
    /// Modest protection against running sensitive operations (ex: unseal, backup_tpm, restore_tpm) from scripts or other automation.
    /// </summary>
    /// <remarks>
    /// This is NOT a security boundary (an administrator / root can always read the machine key), the goal is to make automated (and repeated trial and error) use hard:
    /// - stdin, stdout and stderr must be a real console / terminal (not redirected), so output can't be captured by a pipe.
    /// - The session must be interactive and no CI environment variables may be present.
    /// - No ancestor process may be a script host or automation tool (ex: wscript, python, node, cron), or a shell running a script / command (ex: "bash -c", "cmd /c", "powershell -File").
    /// - A random code must be typed by the user (read key by key from the console, any type-ahead input is discarded first).
    /// </remarks>
    public static class InteractiveGuard
    {
        static readonly IReadOnlySet<String> BlockedProcesses = ReadOnlyData.Set(StringComparer.OrdinalIgnoreCase,
            //  Script hosts and interpreters
            "wscript", "cscript", "mshta", "py", "pyw", "node", "nodejs", "deno", "bun", "java", "javaw", "ruby", "perl", "php", "lua", "tclsh", "osascript",
            //  Windows automation / remote execution
            "rundll32", "regsvr32", "msbuild", "installutil", "schtasks", "taskeng", "taskhostw", "wmiprvse", "wsmprovhost", "winrshost", "psexesvc", "paexec", "csexec", "remcomsvc",
            //  Unix automation / terminal faking
            "cron", "crond", "atd", "anacron", "expect", "unbuffer", "script", "empty", "salt-minion", "puppet", "chef-client"
        );

        static readonly IReadOnlySet<String> UnixShells = ReadOnlyData.Set(StringComparer.Ordinal, "sh", "bash", "dash", "zsh", "ksh", "mksh", "fish", "ash", "csh", "tcsh", "busybox");

        static readonly String[] CiVariables = ["CI", "TF_BUILD", "GITHUB_ACTIONS", "GITLAB_CI", "JENKINS_URL", "BUILDKITE", "TEAMCITY_VERSION", "CIRCLECI", "TRAVIS", "BITBUCKET_BUILD_NUMBER"];

        /// <summary>
        /// Check if the process appears to be run by a human from an interactive console.
        /// </summary>
        /// <returns>null if ok, else the reason why not</returns>
        public static String Check()
        {
            if (Console.IsInputRedirected)
                return "Input is redirected";
            if (Console.IsOutputRedirected || Console.IsErrorRedirected)
                return "Output is redirected";
            if (!Environment.UserInteractive)
                return "Not an interactive session";
            foreach (var v in CiVariables)
                if (!String.IsNullOrEmpty(Environment.GetEnvironmentVariable(v)))
                    return "Running in a CI environment (" + v + " is set)";
            if (OperatingSystem.IsWindows() && (GetConsoleWindow() == IntPtr.Zero))
                return "No console window";
            List<(String Name, String[] Args)> chain;
            try
            {
                chain = GetAncestors(16);
            }
            catch (Exception ex)
            {
                return "Failed to inspect the parent processes: " + ex.Message;
            }
            foreach (var (name, args) in chain)
            {
                var r = CheckProcess(name, args);
                if (r != null)
                    return r;
            }
            return null;
        }

        static String CheckProcess(String name, String[] args)
        {
            if (BlockedProcesses.Contains(name) || name.StartsWith("python", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ansible", StringComparison.OrdinalIgnoreCase))
                return "Started by " + name.ToQuoted();
            var n = name.ToLowerInvariant();
            if (OperatingSystem.IsWindows())
            {
                if (n == "cmd")
                {
                    foreach (var a in Skip1(args))
                    {
                        var l = a.ToLowerInvariant();
                        if (l.StartsWith("/c") || l.StartsWith("/r"))
                            return "Started by a non-interactive " + name.ToQuoted() + " (" + a + ")";
                    }
                }
                if ((n == "powershell") || (n == "pwsh") || (n == "powershell_ise"))
                {
                    bool noExit = false;
                    String cmd = null;
                    foreach (var a in Skip1(args))
                    {
                        if ((a.Length < 2) || ((a[0] != '-') && (a[0] != '/')))
                            continue;
                        var o = a.Substring(1).ToLowerInvariant();
                        if ((o.Length >= 3) && "noexit".StartsWith(o))
                            noExit = true;
                        else if ((o.Length >= 4) && "noninteractive".StartsWith(o))
                            return "Started by a non-interactive " + name.ToQuoted();
                        else if ((o == "c") || (o == "f") || (o == "e") || (o == "ec") || (o == "cwa") ||
                            ((o.Length >= 3) && ("command".StartsWith(o) || "commandwithargs".StartsWith(o) || "encodedcommand".StartsWith(o))) ||
                            ((o.Length >= 2) && "file".StartsWith(o)))
                            cmd = a;
                    }
                    if ((cmd != null) && !noExit)
                        return "Started by a non-interactive " + name.ToQuoted() + " (" + cmd + ")";
                }
                return null;
            }
            if (n.StartsWith('-'))
                n = n.Substring(1);
            if (UnixShells.Contains(n))
            {
                bool skipNext = false;
                foreach (var a in Skip1(args))
                {
                    if (skipNext)
                    {
                        skipNext = false;
                        continue;
                    }
                    if (a.StartsWith("--"))
                    {
                        skipNext = (a == "--rcfile") || (a == "--init-file");
                        continue;
                    }
                    if ((a.Length > 1) && ((a[0] == '-') || (a[0] == '+')))
                    {
                        if (a.Contains('c'))
                            return "Started by a non-interactive shell " + name.ToQuoted() + " (" + a + ")";
                        skipNext = a.EndsWith('o') || a.EndsWith('O');
                        continue;
                    }
                    return "Started by a shell script (" + name + " " + a + ")";
                }
                return null;
            }
            if (n == "su")
            {
                foreach (var a in Skip1(args))
                    if ((a == "-c") || (a == "--command") || a.StartsWith("--command=") || (a == "--session-command"))
                        return "Started by a non-interactive " + name.ToQuoted();
            }
            if (n == "sudo")
            {
                foreach (var a in Skip1(args))
                {
                    if ((a == "--") || ((a.Length > 0) && (a[0] != '-')))
                        break;
                    if ((a == "--stdin") || (a == "--askpass") || (a == "--non-interactive") || ((a.Length > 1) && (a[1] != '-') && (a.Contains('S') || a.Contains('A') || a.Contains('n'))))
                        return "Started by a non-interactive " + name.ToQuoted() + " (" + a + ")";
                }
            }
            return null;
        }

        static IEnumerable<String> Skip1(String[] args)
        {
            for (int i = 1; i < args.Length; ++i)
                yield return args[i];
        }

        /// <summary>
        /// Ask the user to type a random code.
        /// </summary>
        /// <param name="what">What is about to happen, ex: "export the machine key"</param>
        /// <returns>True if the correct code was typed</returns>
        public static bool Challenge(String what)
        {
            const String alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var code = new String(RandomNumberGenerator.GetItems<char>(alphabet, 6));
            //  Discard any type-ahead (or injected) input
            while (Console.KeyAvailable)
                Console.ReadKey(true);
            Console.WriteLine();
            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("You are about to " + what + ".");
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.Write("To confirm, type the code ");
            ConsoleTools.ForegroundColor = ConsoleColor.White;
            Console.Write(code);
            ConsoleTools.ForegroundColor = ConsoleColor.Gray;
            Console.Write(" and press Enter (Esc to cancel): ");
            ConsoleTools.ResetColor();
            var sb = new StringBuilder();
            for (; ; )
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Escape)
                {
                    Console.WriteLine();
                    return false;
                }
                if (k.Key == ConsoleKey.Enter)
                    break;
                if (k.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                    {
                        sb.Length--;
                        Console.Write("\b \b");
                    }
                    continue;
                }
                var c = Char.ToUpperInvariant(k.KeyChar);
                if ((c > ' ') && (sb.Length < 32))
                {
                    sb.Append(c);
                    Console.Write(c);
                }
            }
            Console.WriteLine();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sb.ToString()), Encoding.ASCII.GetBytes(code));
        }

        /// <summary>
        /// Read a password from the console, typed by the user (not echoed, a '*' is shown per char), any type-ahead input is discarded first.
        /// </summary>
        /// <param name="prompt">The prompt, ex: "Password: "</param>
        /// <returns>The password, null if cancelled (Esc)</returns>
        public static String ReadPassword(String prompt)
        {
            while (Console.KeyAvailable)
                Console.ReadKey(true);
            Console.Write(prompt);
            var sb = new StringBuilder();
            for (; ; )
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Escape)
                {
                    Console.WriteLine();
                    return null;
                }
                if (k.Key == ConsoleKey.Enter)
                    break;
                if (k.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                    {
                        sb.Length--;
                        Console.Write("\b \b");
                    }
                    continue;
                }
                var c = k.KeyChar;
                if ((c >= ' ') && (sb.Length < 1024))
                {
                    sb.Append(c);
                    Console.Write('*');
                }
            }
            Console.WriteLine();
            return sb.ToString();
        }

        /// <summary>
        /// Run the current executable elevated (UAC prompt on Windows, sudo on Linux / macOS) with some arguments and wait for it to exit.
        /// On Windows the elevated process gets it's own console window (see <see cref="OwnsConsole"/>), relative paths in the arguments should be made absolute by the caller.
        /// </summary>
        /// <param name="args">The arguments</param>
        /// <returns>The exit code of the elevated process</returns>
        /// <exception cref="System.ComponentModel.Win32Exception">The process couldn't be started (ex: the UAC prompt was declined, or sudo isn't available)</exception>
        public static int RunElevated(IReadOnlyList<String> args)
        {
            var exe = Environment.ProcessPath;
            var a = new List<String>();
            //  Started using "dotnet app.dll"
            if (String.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
                a.Add(System.Reflection.Assembly.GetEntryAssembly().Location);
            a.AddRange(args);
            ProcessStartInfo si;
            if (OperatingSystem.IsWindows())
            {
                si = new ProcessStartInfo(exe)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Environment.CurrentDirectory,
                };
            }
            else
            {
                //  sudo shares this terminal
                si = new ProcessStartInfo("sudo")
                {
                    UseShellExecute = false,
                };
                si.ArgumentList.Add("--");
                si.ArgumentList.Add(exe);
            }
            foreach (var x in a)
                si.ArgumentList.Add(x);
            using var proc = Process.Start(si);
            proc.WaitForExit();
            return proc.ExitCode;
        }

        /// <summary>
        /// Ask the user to type "YES".
        /// </summary>
        /// <param name="question">The question</param>
        /// <returns>True if "YES" was typed</returns>
        public static bool ConfirmYes(String question)
        {
            while (Console.KeyAvailable)
                Console.ReadKey(true);
            ConsoleTools.ForegroundColor = ConsoleColor.Yellow;
            Console.Write(question + " Type YES to continue: ");
            ConsoleTools.ResetColor();
            var l = Console.ReadLine();
            return String.Equals(l?.Trim(), "YES", StringComparison.Ordinal);
        }

        /// <summary>
        /// True if this process is the only process attached to the console (Windows), i.e. the console window closes when the process exits (ex: an elevated process).
        /// </summary>
        public static bool OwnsConsole
        {
            get
            {
                if (!OperatingSystem.IsWindows() || Console.IsInputRedirected)
                    return false;
                try
                {
                    var list = new uint[4];
                    return GetConsoleProcessList(list, (uint)list.Length) == 1;
                }
                catch
                {
                    return false;
                }
            }
        }

        #region Process chain

        static List<(String Name, String[] Args)> GetAncestors(int maxCount)
        {
            var res = new List<(String, String[])>();
            var seen = new HashSet<int>();
            int pid = Environment.ProcessId;
            if (OperatingSystem.IsWindows())
            {
                var parents = GetWindowsProcesses();
                while ((res.Count < maxCount) && parents.TryGetValue(pid, out var cur) && seen.Add(pid))
                {
                    pid = cur.Parent;
                    if ((pid <= 4) || !parents.TryGetValue(pid, out var p))
                        break;
                    res.Add((Path.GetFileNameWithoutExtension(p.Name), GetWindowsArgs(pid)));
                }
                return res;
            }
            while ((res.Count < maxCount) && seen.Add(pid))
            {
                pid = GetUnixParent(pid);
                if (pid <= 1)
                    break;
                String[] args;
                String name;
                try
                {
                    name = File.ReadAllText("/proc/" + pid + "/comm").Trim();
                    args = File.ReadAllText("/proc/" + pid + "/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
                }
                catch
                {
                    break;
                }
                if (args.Length <= 0)
                    args = [name];
                //  Shells started as login shells have argv[0] = "-bash"
                var argName = Path.GetFileName(args[0]);
                if (argName.StartsWith('-'))
                    argName = argName.Substring(1);
                res.Add((UnixShells.Contains(argName) ? argName : name, args));
            }
            return res;
        }

        static int GetUnixParent(int pid)
        {
            try
            {
                var s = File.ReadAllText("/proc/" + pid + "/stat");
                //  "pid (comm) state ppid ...", comm may contain spaces and parenthesis
                var e = s.LastIndexOf(')');
                var parts = s.Substring(e + 2).Split(' ');
                return int.Parse(parts[1]);
            }
            catch
            {
                return 0;
            }
        }

        static Dictionary<int, (int Parent, String Name)> GetWindowsProcesses()
        {
            var res = new Dictionary<int, (int, String)>();
            var snap = CreateToolhelp32Snapshot(2, 0);
            if ((snap == IntPtr.Zero) || (snap == new IntPtr(-1)))
                throw new System.ComponentModel.Win32Exception();
            try
            {
                var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snap, ref e))
                    return res;
                do
                {
                    res[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile);
                }
                while (Process32NextW(snap, ref e));
            }
            finally
            {
                CloseHandle(snap);
            }
            return res;
        }

        static String[] GetWindowsArgs(int pid)
        {
            var h = OpenProcess(0x1000, false, (uint)pid);
            if (h == IntPtr.Zero)
                return [];
            var mem = IntPtr.Zero;
            try
            {
                int len = 4096;
                for (int attempt = 0; attempt < 3; ++attempt)
                {
                    mem = Marshal.AllocHGlobal(len);
                    var status = NtQueryInformationProcess(h, 60, mem, len, out var needed);
                    if (status == 0)
                    {
                        var strLen = (ushort)Marshal.ReadInt16(mem);
                        var buf = Marshal.ReadIntPtr(mem, IntPtr.Size);
                        var cmdLine = Marshal.PtrToStringUni(buf, strLen / 2);
                        return SplitWindowsCommandLine(cmdLine);
                    }
                    Marshal.FreeHGlobal(mem);
                    mem = IntPtr.Zero;
                    if (needed <= len)
                        break;
                    len = needed;
                }
                return [];
            }
            finally
            {
                if (mem != IntPtr.Zero)
                    Marshal.FreeHGlobal(mem);
                CloseHandle(h);
            }
        }

        static String[] SplitWindowsCommandLine(String cmdLine)
        {
            if (String.IsNullOrEmpty(cmdLine))
                return [];
            var p = CommandLineToArgvW(cmdLine, out var count);
            if (p == IntPtr.Zero)
                return [];
            try
            {
                var res = new String[count];
                for (int i = 0; i < count; ++i)
                    res[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size));
                return res;
            }
            finally
            {
                LocalFree(p);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public String szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int infoLength, out int returnLength);

        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CommandLineToArgvW(String cmdLine, out int numArgs);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr mem);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        #endregion//Process chain

    }
}
