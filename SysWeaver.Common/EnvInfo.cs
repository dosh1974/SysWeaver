using SysWeaver.Data;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Runtime.InteropServices;

// https://github.com/SimpleStack/simplestack.orm



namespace SysWeaver
{

    /// <summary>
    /// Additional information about the runtime environment: executable paths, OS / platform, application name and description,
    /// and text variables that can be used in templates (ex: "$(AppName)").
    /// </summary>
    /// <remarks>
    /// Most values are computed once when the class is first accessed.
    /// <see cref="AppName"/>, <see cref="AppDisplayName"/>, <see cref="AppDescription"/>, <see cref="AppSeed"/> and <see cref="AppLanguage"/>
    /// can only be changed internally, typically by <see cref="AppInfo"/> at startup.
    /// </remarks>
    public static class EnvInfo
    {

        static String GetHostExecutable()
        {
            var t = Process.GetCurrentProcess()?.MainModule?.FileName;
            if (!String.IsNullOrEmpty(t))
                return t;
            return Environment.GetCommandLineArgs()[0];
        }

        static String GetExecutable()
        {
            var t = Assembly.GetEntryAssembly()?.Location;
            if (!String.IsNullOrEmpty(t))
                return t;
            return GetHostExecutable();
        }

        /// <summary>
        /// Get the file name of a program without the ".exe" or ".dll" extension (any other text after a dot is a part of the name, ex: "My.Service").
        /// </summary>
        /// <param name="path">The path, ex: ".\My.Service.exe"</param>
        /// <returns>The name, ex: "My.Service"</returns>
        static String GetProgramName(String path)
        {
            var n = Path.GetFileName(path);
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                n = n.Substring(0, n.Length - 4);
            return n;
        }

        /// <summary>
        /// Split the process command line into the command to run this application again and the arguments.
        /// The first token of <see cref="Environment.CommandLine"/> depends on the runtime and how the process was started: the full path of the entry assembly (.NET 10, or "dotnet MyService.dll"),
        /// or what the user typed (.NET 11 app host, ex: ".\MyService.exe" or "MyService"),
        /// so it's compared with the host executable by program name (an app host has the same name as the entry assembly).
        /// If it's the host itself, the command is the full host path, else (ex: "dotnet MyService.dll") it's the host followed by the full path of the first token.
        /// </summary>
        /// <param name="args">The arguments (empty if none)</param>
        /// <returns>The command, paths containing spaces are quoted</returns>
        static String GetCommandAndArgs(out String args)
        {
            var t = SystemHelper.GetCommandAndArgs(out args, Environment.CommandLine);
            var e = HostExecutable;
            var isHost = String.Equals(t, e, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(GetProgramName(t), GetProgramName(e), StringComparison.OrdinalIgnoreCase);
            if (e.Contains(' '))
                e = e.ToQuoted();
            if (isHost)
                return e;
            try
            {
                t = Path.GetFullPath(t);
            }
            catch
            {
            }
            if (t.Contains(' '))
                t = t.ToQuoted();
            return String.Join(' ', e, t);
        }

        static String GetExecCommand() => GetCommandAndArgs(out _);

        static String GetCommandLine()
        {
            var c = GetCommandAndArgs(out var args);
            return String.IsNullOrEmpty(args) ? c : String.Join(' ', c, args);
        }



        /// <summary>
        /// The processor architecture of the current process (lower cased <see cref="RuntimeInformation.ProcessArchitecture"/>), ex:
        /// "x86"
        /// "x64"
        /// "arm"
        /// "arm64"
        /// </summary>
        public static readonly String ProcessorArchitecture = RuntimeInformation.ProcessArchitecture.ToString().FastToLower();


        static String GetOS()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return "windows";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                return "linux";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return "osx";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.FreeBSD))
                return "freebsd";
            return "unknown";
        }

        /// <summary>
        /// The operative system platform:
        /// "freebsd"
        /// "linux"
        /// "osx"
        /// "windows"
        /// "unknown"
        /// </summary>
        public static readonly String OsPlatform = GetOS();

        /// <summary>
        /// The friendly OS name, as reported by <see cref="PlatformTools.Current"/>
        /// </summary>
        public static String OsName => PlatformTools.Current.OsFriendlyName;

        /// <summary>
        /// Version string of OS, ex: "Microsoft Windows NT 10.0.19045.0"
        /// </summary>
        public static readonly String OsVersion = Environment.OSVersion.ToString();

        /// <summary>
        /// Full path to the actual (host) executable of the process, ex: "C:\Program Files\dotnet\dotnet.exe" when started using "dotnet MyApp.dll"
        /// </summary>
        public static readonly String HostExecutable = GetHostExecutable();

        /// <summary>
        /// The executable command, i.e. what to run to start this application again ("host.exe" or "host.exe asm.dll"), paths containing spaces are quoted
        /// </summary>
        public static readonly String ExecCommand = GetExecCommand();

        /// <summary>
        /// The command line (including host and arguments)
        /// </summary>
        public static readonly String CommandLine = GetCommandLine();

        /// <summary>
        /// Full path to the executable (the entry assembly location, or the host executable if not available, ex: single file apps)
        /// </summary>
        public static readonly String Executable = GetExecutable();

        /// <summary>
        /// Full path to the folder where the application is
        /// </summary>
        public static readonly String ExecutableDir = Path.GetDirectoryName(Executable);

        /// <summary>
        /// Full path to the executable without the extension (append for log's etc)
        /// </summary>
        public static readonly String ExecutableBase = Path.Combine(ExecutableDir, Path.GetFileNameWithoutExtension(Executable));

        /// <summary>
        /// The "folder" to use when loading native dependencies.
        /// ExecutableDir + "\runtimes\" + OsPlatform + "_" + ProcessorArchitecture.
        /// Note: this differs from the .NET runtime identifier layout used by <see cref="RuntimeFolder"/>.
        /// Ex:
        /// "D:\MyApp\runtimes\linux_x64"
        /// "D:\MyApp\runtimes\windows_arm64"
        /// </summary>
        public static readonly String NativePath = Path.Combine(ExecutableDir, "runtimes", String.Join('_', OsPlatform, ProcessorArchitecture));


        static readonly String ExeAppName = Path.GetFileNameWithoutExtension(Executable);
        static readonly String ExeAppDisplayName = StringTools.RemoveCamelCase(ExeAppName, ' ', true).Replace(".", "").Replace("  ", " ");
        static readonly String ExeAppDescription = "This is the " + ExeAppDisplayName + " application.";

        /// <summary>
        /// Application name, defaults to the executable name without extension (can be changed using <see cref="AppInfoParams.AppName"/>).
        /// Setting null or empty restores the default.
        /// </summary>
        public static String AppName
        {
            get => InternalAppName;
            internal set
            {
                InternalAppName = String.IsNullOrEmpty(value) ? ExeAppName : value;
                InternalTextVarsCaseInsensitive = null;
                InternalTextVars = null;
                StaticCache.Clear();
                StaticCachInSens.Clear();
            }
        }
        static String InternalAppName = ExeAppName;

        /// <summary>
        /// Application display name, defaults to the executable name with camel case split into words (can be changed using <see cref="AppInfoParams.AppDisplayName"/>).
        /// Setting null or empty restores the default.
        /// </summary>
        public static String AppDisplayName
        {
            get => InternalAppDisplayName;
            internal set
            {
                InternalAppDisplayName = String.IsNullOrEmpty(value) ? ExeAppDisplayName : value;
                InternalTextVarsCaseInsensitive = null;
                InternalTextVars = null;
                StaticCache.Clear();
                StaticCachInSens.Clear();
            }
        }
        static String InternalAppDisplayName = ExeAppDisplayName;

        /// <summary>
        /// Application description, defaults to "This is the [display name] application." (can be changed using <see cref="AppInfoParams.AppDescription"/>).
        /// Setting null or empty restores the default.
        /// </summary>
        public static String AppDescription
        {
            get => InternalAppDescription;
            internal set
            {
                InternalAppDescription = String.IsNullOrEmpty(value) ? ExeAppDescription : value;
                InternalTextVarsCaseInsensitive = null;
                InternalTextVars = null;
                StaticCache.Clear();
                StaticCachInSens.Clear();
            }
        }
        static String InternalAppDescription = ExeAppDescription;

        /// <summary>
        /// The default application version: the informational version of the entry assembly (ex: "1.2.3" or "1.2.3+3f2c1a9" with a source revision),
        /// else its file version, else its assembly version, else "0.0.0".
        /// </summary>
        public static readonly String ExeAppVersion = GetExeAppVersion();

        static String GetExeAppVersion()
        {
            try
            {
                var asm = Assembly.GetEntryAssembly();
                if (asm == null)
                    return "0.0.0";
                var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (String.IsNullOrEmpty(v))
                    v = asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
                if (String.IsNullOrEmpty(v))
                    v = asm.GetName()?.Version?.ToString();
                return String.IsNullOrEmpty(v) ? "0.0.0" : v;
            }
            catch
            {
                return "0.0.0";
            }
        }

        /// <summary>
        /// The time (UTC) the application executable was built (the last write time of the entry assembly file), formatted using "yyyy-MM-dd HH:mm:ss".
        /// Empty if unknown (ex: single file apps).
        /// </summary>
        public static readonly String AppBuildTime = GetAppBuildTime();

        static String GetAppBuildTime()
        {
            try
            {
                var loc = Assembly.GetEntryAssembly()?.Location;
                if (String.IsNullOrEmpty(loc) || !File.Exists(loc))
                    return "";
                return File.GetLastWriteTimeUtc(loc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// Application (build / deployment) version, defaults to <see cref="ExeAppVersion"/> (can be changed using <see cref="AppInfoParams.AppVersion"/>).
        /// Shown to users (ex: on the home page) so that ops can tell which build is running.
        /// Setting null or empty restores the default.
        /// </summary>
        public static String AppVersion
        {
            get => InternalAppVersion;
            internal set
            {
                InternalAppVersion = String.IsNullOrEmpty(value) ? ExeAppVersion : value;
                InternalTextVarsCaseInsensitive = null;
                InternalTextVars = null;
                StaticCache.Clear();
                StaticCachInSens.Clear();
            }
        }
        static String InternalAppVersion = ExeAppVersion;

        /// <summary>
        /// The current process Id
        /// </summary>
        public static readonly int ProcessId = Process.GetCurrentProcess().Id;


        /// <summary>
        /// Application start time (UTC), actually the time when this class was first accessed
        /// </summary>
        public static readonly DateTime AppStart = DateTime.UtcNow;

        /// <summary>
        /// The number of ticks (100 ns) between 2023-11-01 and <see cref="AppStart"/>, used as a "unique" instance number
        /// </summary>
        public static readonly long Cc = AppStart.Ticks - new DateTime(2023, 11, 1).Ticks;

        /// <summary>
        /// "Unique" instance id as a string (<see cref="Cc"/> in hex), changes every time the application is started
        /// </summary>
        public static readonly String AppInstance = Cc.ToString("x");

        /// <summary>
        /// Assembly name of the entry assembly, should stay the same independent of filename (falls back to <see cref="AppName"/>)
        /// </summary>
        public static readonly String AppAssemblyName = Assembly.GetEntryAssembly()?.GetName()?.Name ?? AppName;

        /// <summary>
        /// A guid (as a string, "{...}" format), based on AppAssemblyName, stable between runs and machines
        /// </summary>
        public static readonly String AppGuid = CreateHashGuid(AppAssemblyName);

        /// <summary>
        /// Create a deterministic guid from a text (MD5 hash of the UTF-16 bytes), not intended for security purposes.
        /// </summary>
        /// <param name="text">The text to hash (may not be null).</param>
        /// <returns>The guid in the "B" format, ex: "{cfbedd92-341e-4edb-96eb-c8305974ee29}".</returns>
        /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
        public static String CreateHashGuid(String text)
        {
            var hash = MD5.HashData(Encoding.Unicode.GetBytes(text));
            return new Guid(hash).ToString("B");
        }


        /// <summary>
        /// Contains text variables, ex:
        ///             "AppName" = Application name.
        ///             "AppDisplayName" = Application display name.
        ///             "AppDescription" = Application description name.
        ///             "AppVersion" = Application version (see <see cref="AppVersion"/>).
        ///             "AppBuildTime" = build time (UTC) of the executable.
        ///             "AppStart" = Application start time (UTC) formatted using "yyyy-MM-dd HH:mm:ss".
        ///             "AppAssemblyName" = Application assembly name (typically the exe name), "ExchangeRateService".
        ///             "AppGuid" = A unique guid for this application, ex: "{CFBEDD92-341E-4EDB-96EB-C8305974EE29}".
        ///             "UserName" = The environment user name, ex: "John Doe".
        ///             "Is64BitProcess" = "True" if the process is running as a 64-bit process, else "False".
        ///             "OSVersion" = The version of the OS.
        ///             "Platform" = The platform, ex "WinNT", "Unix".
        ///             "MachineName" = The computer name.
        ///             "MachineNameCased" = The computer name, lower cased with the first letter upper cased.
        ///             "ExeAppName", "Executable", "ExecutableDir", "ExecutableBase" = See the members with the same names.
        ///             "KeyFolder" = The folder where keys are stored (<see cref="Folders.KeyFolder"/>).
        /// Keys are case sensitive. The dictionary is rebuilt (lazily) when the app name, display name or description changes.
        /// </summary>
        public static IReadOnlyDictionary<String, String> TextVars
        {
            get
            {
                var v = InternalTextVars;
                if (v != null)
                    return v;
                v = new Dictionary<String, String>(StringComparer.Ordinal)
                {
                    { nameof(AppName), AppName },
                    { nameof(AppDisplayName), AppDisplayName },
                    { nameof(AppDescription), AppDescription },
                    { nameof(AppVersion), AppVersion },
                    { nameof(AppBuildTime), AppBuildTime },
                    { nameof(AppStart), AppStart.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                    { nameof(AppAssemblyName), AppAssemblyName },
                    { nameof(AppGuid), AppGuid },
                    { nameof(Environment.UserName), Environment.UserName },
                    { nameof(Environment.Is64BitProcess), Environment.Is64BitProcess.ToString() },
                    { nameof(Environment.OSVersion), Environment.OSVersion.ToString() },
                    { nameof(Environment.OSVersion.Platform), Environment.OSVersion.Platform.ToString() },
                    { nameof(Environment.MachineName), Environment.MachineName },
                    { (nameof(Environment.MachineName) + "Cased"), Environment.MachineName.FastToLower().MakeFirstUppercase() },
                    { nameof(ExeAppName), ExeAppName },
                    { nameof(Executable), Executable },
                    { nameof(ExecutableDir), ExecutableDir },
                    { nameof(ExecutableBase), ExecutableBase },
                    { nameof(Folders.KeyFolder), Folders.KeyFolder},
                }.Freeze();
                InternalTextVars = v;
                return v;
            }
        }

        static IReadOnlyDictionary<String, String> InternalTextVars;


        /// <summary>
        /// Contains text variables in a case insensitive dictionary where all keys are lowercased, ex:
        ///             "appname" = Application name.
        ///             "appdisplayname" = Application display name.
        ///             "appdescription" = Application description name.
        ///             "appversion" = Application version, "appbuildtime" = build time (UTC) of the executable.
        ///             "appstart" = Application start time (UTC) formatted using "yyyy-MM-dd HH:mm:ss".
        ///             "appassemblyname" = Application assembly name (typically the exe name), "ExchangeRateService".
        ///             "appguid" = A unique guid for this application, ex: "{CFBEDD92-341E-4EDB-96EB-C8305974EE29}".
        ///             "username" = The environment user name, ex: "John Doe".
        ///             "is64bitprocess" = "True" if the process is running as a 64-bit process, else "False".
        ///             "osversion" = The version of the OS.
        ///             "platform" = The platform, ex "WinNT", "Unix".
        ///             "machinename" = The computer name.
        ///             "keyfolder" = The folder where keys are stored.
        ///             "machinenamecased", "exeappname", "executable", "executabledir", "executablebase" = See <see cref="TextVars"/>.
        /// The dictionary uses a case insensitive comparer, so any casing of the keys can be used for lookups.
        /// </summary>
        public static IReadOnlyDictionary<String, String> TextVarsCaseInsensitive
        {
            get
            {
                var v = InternalTextVarsCaseInsensitive;
                if (v != null)
                    return v;
                v = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase)
                {
                    { nameof(AppName).FastToLower(), AppName },
                    { nameof(AppDisplayName).FastToLower(), AppDisplayName },
                    { nameof(AppDescription).FastToLower(), AppDescription },
                    { nameof(AppVersion).FastToLower(), AppVersion },
                    { nameof(AppBuildTime).FastToLower(), AppBuildTime },
                    { nameof(AppStart).FastToLower(), AppStart.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                    { nameof(AppAssemblyName).FastToLower(), AppAssemblyName },
                    { nameof(AppGuid).FastToLower(), AppGuid },
                    { nameof(Environment.UserName).FastToLower(), Environment.UserName },
                    { nameof(Environment.Is64BitProcess).FastToLower(), Environment.Is64BitProcess.ToString() },
                    { nameof(Environment.OSVersion).FastToLower(), Environment.OSVersion.ToString() },
                    { nameof(Environment.OSVersion.Platform).FastToLower(), Environment.OSVersion.Platform.ToString() },
                    { nameof(Environment.MachineName).FastToLower(), Environment.MachineName },
                    { (nameof(Environment.MachineName) + "Cased").FastToLower(), Environment.MachineName.FastToLower().MakeFirstUppercase() },
                    { nameof(ExeAppName).FastToLower(), ExeAppName },
                    { nameof(Executable).FastToLower(), Executable },
                    { nameof(ExecutableDir).FastToLower(), ExecutableDir },
                    { nameof(ExecutableBase).FastToLower(), ExecutableBase },
                    { nameof(Folders.KeyFolder).FastToLower(), Folders.KeyFolder},

                }.Freeze();
                InternalTextVarsCaseInsensitive = v;
                return v;
            }
        }

        static IReadOnlyDictionary<String, String> InternalTextVarsCaseInsensitive;


        /// <summary>
        /// Resolve a text template that may contain env info variables, ex: "$(AppName)".
        ///             $(AppName) = Application name.
        ///             $(AppDisplayName) = Application display name.
        ///             $(AppDescription) = Application description name.
        ///             $(AppVersion) = Application version, $(AppBuildTime) = build time (UTC) of the executable.
        ///             $(AppStart) = Application start time (UTC) formatted using "yyyy-MM-dd HH:mm:ss".
        ///             $(AppAssemblyName) = Application assembly name (typically the exe name), "ExchangeRateService".
        ///             $(AppGuid) = A unique guid for this application, ex: "{CFBEDD92-341E-4EDB-96EB-C8305974EE29}".
        ///             $(UserName) = The environment user name, ex: "John Doe".
        ///             $(Is64BitProcess) = "True" if the process is running as a 64-bit process, else "False".
        ///             $(OSVersion) = The version of the OS.
        ///             $(Platform) = The platform, ex "WinNT", "Unix".
        ///             $(MachineName) = The computer name.
        ///             $(KeyFolder) = The folder where keys are stored.
        /// </summary>
        /// <param name="template">The template, variables start with "$(" and ends with ")".
        ///             $(AppName) = Application name.
        ///             $(AppDisplayName) = Application display name.
        ///             $(AppDescription) = Application description name.
        ///             $(AppVersion) = Application version, $(AppBuildTime) = build time (UTC) of the executable.
        ///             $(AppStart) = Application start time (UTC) formatted using "yyyy-MM-dd HH:mm:ss".
        ///             $(AppAssemblyName) = Application assembly name (typically the exe name), "ExchangeRateService".
        ///             $(AppGuid) = A unique guid for this application, ex: "{CFBEDD92-341E-4EDB-96EB-C8305974EE29}".
        ///             $(UserName) = The environment user name, ex: "John Doe".
        ///             $(Is64BitProcess) = "True" if the process is running as a 64-bit process, else "False".
        ///             $(OSVersion) = The version of the OS.
        ///             $(Platform) = The platform, ex "WinNT", "Unix".
        ///             $(MachineName) = The computer name.
        ///             $(KeyFolder) = The folder where keys are stored.
        /// </param>
        /// <param name="caseInSensitive">If true the variable names is case in-sensitive</param>
        /// <param name="extra">Optional extra variables, used for names not found in <see cref="TextVars"/> (env info variables take precedence).
        /// When case insensitive, the lookup in <paramref name="extra"/> uses its own comparer.</param>
        /// <returns>The resolved text (null or empty if <paramref name="template"/> is null or empty)</returns>
        /// <remarks>
        /// Thread safe. When no <paramref name="extra"/> variables are given, the resolved result is cached per template
        /// (the cache is cleared when <see cref="AppName"/>, <see cref="AppDisplayName"/> or <see cref="AppDescription"/> changes).
        /// Caches are unbounded, so don't use with an unbounded set of templates.
        /// </remarks>
        public static String ResolveText(String template, bool caseInSensitive = true, IReadOnlyDictionary<String, String> extra = null)
        {
            if (String.IsNullOrEmpty(template))
                return template;
            if ((extra == null) || (extra.Count <= 0))
            {
                var cache = caseInSensitive ? StaticCachInSens : StaticCache;
                if (cache.TryGetValue(template, out var t))
                    return t;
                var x = caseInSensitive ? TextVarsCaseInsensitive : TextVars;
                t = new TextTemplate(template, "$(", ")", caseInSensitive, false).Get(x);
                cache[template] = t;
                return t;
            }
            else
            {
                var cache = caseInSensitive ? CachInSens : Cache;
                if (!cache.TryGetValue(template, out var t))
                {
                    t = new TextTemplate(template, "$(", ")", caseInSensitive, false);
                    cache[template] = t;
                }
                var x = caseInSensitive ? TextVarsCaseInsensitive : TextVars;
                return t.Get((Vars: x, Extra: extra), static (s, v) =>
                {
                    if (s.Vars.TryGetValue(v, out var value))
                        return value;
                    s.Extra.TryGetValue(v, out value);
                    return value;
                });
            }
        }

        static readonly ConcurrentDictionary<String, String> StaticCache = new ConcurrentDictionary<String, String>(StringComparer.Ordinal);
        static readonly ConcurrentDictionary<String, String> StaticCachInSens = new ConcurrentDictionary<String, String>(StringComparer.Ordinal);


        static readonly ConcurrentDictionary<String, TextTemplate> Cache = new ConcurrentDictionary<String, TextTemplate>(StringComparer.Ordinal);
        static readonly ConcurrentDictionary<String, TextTemplate> CachInSens = new ConcurrentDictionary<String, TextTemplate>(StringComparer.Ordinal);


        /// <summary>
        /// Make an absolute path from a relative path (not using current directory, but rather the executable directory).
        /// If the path already is absolute (rooted), or is an url (contains "://"), nothing will be changed (except for directory separators).
        /// </summary>
        /// <param name="path">Relative or absolute path (alt directory separators are replaced with the platform directory separator)</param>
        /// <param name="useCurrentDir">Make relative to the current path instead of the executable path</param>
        /// <returns>An absolute path, or null if <paramref name="path"/> is null</returns>
        /// <remarks>The result is not normalized, ".." segments are kept as is (no protection against path traversal).</remarks>
        public static String MakeAbsoulte(String path, bool useCurrentDir = false)
        {
            if (path == null)
                return path;
            if (path.FastIndexOf("://") >= 0)
                return path;
            var alt = Path.AltDirectorySeparatorChar;
            var sep = Path.DirectorySeparatorChar;
            //  No alt separators to replace (always so when the platform has one separator)
            if ((alt == sep) || !path.Contains(alt))
            {
                if (Path.IsPathRooted(path))
                    return path;
                return Path.Combine(useCurrentDir ? Environment.CurrentDirectory : ExecutableDir, path);
            }
            //  Rooted (both separators count, so it's the same before and after they are replaced)
            if (Path.IsPathRooted(path))
                return path.Replace(alt, sep);
            //  A relative path with alt separators: the folder and the path with replaced separators are put together in one string (the same text as Path.Combine of the replaced path)
            var dir = useCurrentDir ? Environment.CurrentDirectory : ExecutableDir;
            var dl = dir.Length;
            if (dl <= 0)
                return path.Replace(alt, sep);
            var last = dir[dl - 1];
            var addSep = (last != sep) && (last != alt);
            return String.Create(dl + (addSep ? 1 : 0) + path.Length, (Dir: dir, Path: path, AddSep: addSep), static (dest, s) =>
            {
                s.Dir.CopyTo(dest);
                dest = dest.Slice(s.Dir.Length);
                if (s.AddSep)
                {
                    dest[0] = Path.DirectorySeparatorChar;
                    dest = dest.Slice(1);
                }
                s.Path.AsSpan().Replace(dest, Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            });
        }



        const String StatsSystem = nameof(EnvInfo);
        static readonly Stats[] StaticStats =
        [
            new Stats(StatsSystem , nameof(Executable), Path.GetFileName(Executable), "Name of the executable " + Executable.ToQuoted()),
            new Stats(StatsSystem , nameof(AppStart), AppStart, "When the application (process) started executing"),
            new Stats(StatsSystem , nameof(Environment.Is64BitProcess), Environment.Is64BitProcess, "True if the process runs as a 64-bit process"),
            new Stats(StatsSystem , nameof(Environment.MachineName), Environment.MachineName, "The computer name"),
            new Stats(StatsSystem , nameof(OsVersion), OsVersion, "The operation system"),
            new Stats(StatsSystem , nameof(Environment.OSVersion.Platform), Environment.OSVersion.Platform.ToString(), "The OS platform"),
            new Stats(StatsSystem , nameof(ProcessorArchitecture), ProcessorArchitecture, "The CPU in the machine"),
            new Stats(StatsSystem , nameof(OsPlatform), OsPlatform, "The general OS type"),
        ];

        /// <summary>
        /// Get statistics about the environment (executable, OS, machine, app name and current working set).
        /// </summary>
        /// <returns>The statistics.</returns>
        public static IEnumerable<Stats> GetStats()
        {
            foreach (var x in StaticStats)
                yield return x;
            yield return new Stats(StatsSystem, nameof(AppName), AppName, "The name of the application");
            yield return new Stats(StatsSystem, nameof(AppDisplayName), AppDisplayName, "The display name of the application");
            yield return new Stats(StatsSystem, nameof(Environment.WorkingSet), Environment.WorkingSet, "Amount of memory mapped to the physical process", TableDataByteSizeAttribute.Instance);
        }



        /// <summary>
        /// Get the two letter ISO 3166 region code of the current culture, ex: "US" (cached culture data is cleared first so OS changes are picked up).
        /// </summary>
        /// <returns>The two letter region code.</returns>
        public static String GetCurrentRegion()
        {
            CultureInfo.CurrentCulture.ClearCachedData();
            return RegionInfo.CurrentRegion.TwoLetterISORegionName;
        }


        static string OSIdentifier
        {
            get
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "win";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return "linux";
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "osx";
                return "unknown";
            }
        }

        /// <summary>
        /// The .NET runtime identifier (RID) style name of the current platform, ex: "win-x64", "linux-arm64" (FreeBSD reports "unknown-..").
        /// </summary>
        public static readonly string RumtimeID = $"{OSIdentifier}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        /// <summary>
        /// The RID specific runtime folder, ExecutableDir + "/runtimes/" + <see cref="RumtimeID"/>, ex: "C:\MyApp\runtimes\win-x64".
        /// </summary>
        public static readonly string RuntimeFolder = Path.Combine(ExecutableDir, "runtimes", RumtimeID);
        /// <summary>
        /// The folder for native libraries, <see cref="RuntimeFolder"/> + "/native".
        /// </summary>
        public static readonly string RuntimeFolderNative = Path.Combine(RuntimeFolder, "native");
        /// <summary>
        /// The folder for RID specific managed libraries, <see cref="RuntimeFolder"/> + "/lib".
        /// </summary>
        public static readonly string RuntimeFolderLib = Path.Combine(RuntimeFolder, "lib");


        /// <summary>
        /// Seed to use for generating data (app specific, ex: the generated logo), set from <see cref="AppInfoParams.AppSeed"/>
        /// </summary>
        public static int AppSeed { get; internal set; }

        /// <summary>
        /// The default language to use, system should try to localize according to this.
        /// The two letter ISO 639-1 language code of the language, ex: "en", "es", "de".
        /// Can optionally have an ISO 3166 Alpha 2 country code appended, ex: "en-GB", "en-US", "es-MX", "es-ES".
        /// </summary>
        public static string AppLanguage { get; internal set; } = "en-US";

    }


}
