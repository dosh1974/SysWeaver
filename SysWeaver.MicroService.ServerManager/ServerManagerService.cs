using ExCSS;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.FolderSync;
using SysWeaver.Net;
using SysWeaver.OsServices;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Manages the server: shows server and process statistics, and manages (installs, updates, configures, starts and stops) SysWeaver services, folders, key files and text files.
    /// </summary>
    [RequiredDep<FolderSyncService>()]
    [WebApiUrl("../ServerManager")]
    [WebMenuEmbedded(null, "Server", "Server", "ServerManager/server.html", "View server stats", "icons/computer.svg", -9, Roles.AdminOps)]
    [WebMenuEmbedded(null, "Services", "Managed services", "ServerManager/services.html", "View all managed services", "icons/settings.svg", -7, "")]
    [WebMenuEmbedded(null, "Keys", "Key files", "ServerManager/keys.html", "Managed key files located in the key file folder", "icons/key.svg", -6, Roles.Admin)]
    public sealed partial class ServerManagerService : IDisposable, IHttpServerModule, IHaveStats, IPerfMonitored, IHaveTextFiles, IRunTimeWebApiAuth
    {

        /// <summary>
        /// The APIs that act on one managed service (the access is checked per service: <see cref="ManagedService.SyncAuth"/>, default <see cref="ServerManagerParams.SyncAuth"/>).
        /// They declare the roles of all managed services (see <see cref="MethodAuths"/>) so that users without any of them are refused (403) before the call,
        /// and user interfaces (Api/auth/CanCall) can tell that they can't use them.
        /// </summary>
        static readonly String[] PerServiceMethods =
        [
            nameof(GetServiceMemChart), nameof(GetServiceCpuChart), nameof(GetServiceMemHistoryChart), nameof(GetServiceCpuHistoryChart),
            nameof(GetServiceMemHistoryShortChart), nameof(GetServiceCpuHistoryShortChart), nameof(GetDetail),
            nameof(Restart), nameof(Pause), nameof(Continue), nameof(Stop), nameof(Start), nameof(Uninstall), nameof(Kill), nameof(SelectExe),
            nameof(GetVersion), nameof(VersionActivate), nameof(VersionTouch), nameof(VersionVerify), nameof(VersionExpand), nameof(VersionCompress), nameof(VersionDelete),
            nameof(UseMasterConfig), nameof(ActivateConfig), nameof(DeleteConfig), nameof(DeleteLog), nameof(UpdateConfig), nameof(DeleteConfigFile), nameof(DeleteLogFile),
        ];

        /// <summary>
        /// The auth of the per service APIs (<see cref="PerServiceMethods"/>): the union of the roles of the configured and saved managed services and <see cref="ServerManagerParams.SyncAuth"/>
        /// ("" if any service allows any signed in user).
        /// A service added later (<see cref="AddService"/>) with a role that isn't in this union can only be used by users that have one of these roles (until a restart).
        /// The per service check still applies (a user may only act on the services that its role allows, others are refused with 403).
        /// </summary>
        public IReadOnlyDictionary<String, String> MethodAuths { get; }

        /// <summary>
        /// The auth of a synced folder (a managed folder or the folder of a managed service): the given auth and the "service_sync" token (<see cref="Roles.ServiceSync"/>),
        /// so that sync clients (ex: SwSyncTool with an API key) can push new versions without getting access to the other server manager API's.
        /// null, "" (any signed in user) and "-" (no one) are kept as is (null makes the folder sync service use <see cref="Roles.ServiceSync"/>).
        /// </summary>
        /// <param name="auth">The auth (comma separated tokens)</param>
        /// <returns>The auth with the sync token</returns>
        static String WithSyncToken(String auth)
        {
            if (String.IsNullOrWhiteSpace(auth) || (auth.Trim() == "-"))
                return auth;
            return String.Concat(auth, ",", Roles.ServiceSync);
        }

        /// <summary>
        /// Get the union of the auth of some managed services.
        /// </summary>
        /// <param name="p">The params (default auth)</param>
        /// <param name="services">The services</param>
        /// <returns>The auth (comma separated tokens), "" if any signed in user is allowed for some service</returns>
        static String GetServicesAuth(ServerManagerParams p, IEnumerable<ManagedService> services)
        {
            var tokens = new List<String>();
            var seen = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in services.Select(x => x.SyncAuth).Append(p.SyncAuth))
            {
                var auth = a ?? p.SyncAuth ?? Roles.Debug;
                var req = Authorization.GetRequiredTokens(auth);
                if (req == null)
                    return null;
                if (req.Count <= 0)
                    return "";
                //  A disabled service ("-") adds no role
                if (req == AuthTools.NoAuth)
                    continue;
                foreach (var t in req)
                {
                    if (String.IsNullOrEmpty(t))
                        continue;
                    if (seen.Add(t))
                        tokens.Add(t);
                }
            }
            return tokens.Count > 0 ? String.Join(',', tokens) : Roles.Disabled;
        }

        static readonly IReadOnlySet<String> ValidConfigExt = ReadOnlyData.Set<String>(StringComparer.Ordinal,
              ".txt",
              ".json",
              ".config"
        );


        static readonly IReadOnlySet<String> InvalidConfigSuffixes = ReadOnlyData.Set<String>(StringComparer.Ordinal,
               "_foldersync.txt",
              ".deps.json",
              ".runtimeconfig.json"
        );

        static readonly IReadOnlySet<String> ValidKeyExt = ReadOnlyData.Set<String>(StringComparer.Ordinal,
            ".txt"
        );

        readonly IApiAuditService Audit;

        const String ServerManagerServicesKey = "ServerManagerServices";
        readonly FileHttpServerModuleFolder BakModuleFolder;
        readonly String BakFolder;
        readonly String BakKeysFolder;
        readonly String[] DestFolders;
        readonly ServerManagerParams P;
        readonly FileUploaderService FileUploader;
        readonly FileHttpServerModule FileModule;
        readonly IFileRepo KeyRepo;


        /// <summary>
        /// Says hello (can be used to test that the service is reachable)
        /// </summary>
        /// <param name="name">The name to greet, null or empty to greet the world</param>
        /// <returns>The greeting</returns>
        [WebApi]
        public ValueTask<String> Hello(String name)
        {
            if (String.IsNullOrEmpty(name))
                return ValueTask.FromResult("Hello world!");
            return ValueTask.FromResult("Hello " + name + "!");
        }

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager (the <see cref="FolderSyncService"/>, <see cref="FileUploaderService"/> and file http server module are required)</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public ServerManagerService(ServiceManager manager, ServerManagerParams p)
        {
            p = p ?? new ServerManagerParams();
            P = p;
            Audit = manager.TryGet<IApiAuditService>();
            var removeServiceBackupsDays = Math.Max(3, p.RemoveServiceBackupsDays);
            RemoveServiceBackupsDays = removeServiceBackupsDays;
            var s = manager.Get<FolderSyncService>();
            FileUploader = manager.Get<FileUploaderService>();
            FileModule = manager.Get<FileHttpServerModule>();

            Manager = manager;
            Syncer = s;
            foreach (var f in p.Folders.Nullable())
            {
                f.Auth = WithSyncToken(f.Auth ?? p.SyncAuth);
                s.AddManagedFolder(f).RunAsync();
            }

            var destFolders = PathTemplate.Resolve(String.IsNullOrEmpty(p.ServiceFolder) ? @"$(CommonApplicationData)/SysWeaver/ManagedServices" : p.ServiceFolder).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var f in destFolders)
                PathExt.CreateDataFolder(f);
            DestFolders = destFolders;
            var ss = Services;
            KeyRepo = new BackupFileRepo("Keys", Folders.KeyFolder, this, true);
            FileUploader.AddRepo(KeyRepo);

            var savedServices = KeyValueStore.AllApp.TryGet<ManagedService[]>(ServerManagerServicesKey);
            var servicesAuth = GetServicesAuth(p, p.Services.Nullable().Concat(savedServices.Nullable()));
            MethodAuths = PerServiceMethods.ToDictionary(x => x, x => servicesAuth, StringComparer.Ordinal).Freeze();
            foreach (var f in p.Services.Nullable().Concat(savedServices.Nullable()))
                InternalAddService(f).RunAsync();

            var tf = new Dictionary<string, InternalTextFile>(StringComparer.Ordinal);
            foreach (var f in p.TextFiles.Nullable())
            {
                var fn = PathTemplate.Resolve(f.Filename);
                f.Filename = fn;
                var name = Path.GetFileName(fn);
                if (!tf.TryAdd(name, new InternalTextFile(name, f)))
                    throw new Exception("A text file named \"" + name + "\" have already been added!");
            }

            if (p.AllowHosts)
            {
                var fn = GetHostsFile();
                if (!String.IsNullOrEmpty(fn))
                {
                    tf.TryAdd("hosts", new InternalTextFile("hosts", new SmTextFile
                    {
                        Auth = Roles.AdminOps,
                        Desc = "This is the hosts redirection file.",
                        Filename = fn,
                        ScrollToEnd = false,
                        AllowDelete = false,
                        AllowEdit = p.AllowHostsEdit,
                    }));
                }
            }

            TextFiles = tf.Freeze();
            var bakFolder = Path.GetFullPath(Path.Combine(EnvInfo.ExecutableDir, "..", "Bak"));
            manager.FileDeleter = async fn =>
            {
                try
                {
                    await DeleteFileWithBackup(fn, bakFolder).ConfigureAwait(false);
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            };

            var bak = new FileHttpServerModuleFolder
            {
                AssumePreCompressed = true,
                Auth = Roles.AdminOps,
                ClientCacheDuration = 5,
                DiscFolder = bakFolder,
                RequestCacheDuration = 4,
                WebFolder = "ServerManager/Bak/",
            };
            FileModule.AddFolder(bak);
            BakModuleFolder = bak;
            BakFolder = bakFolder;
            BakKeysFolder = bakFolder + "Keys";
            PathExt.EnsureFolderExist(bakFolder);
            PathExt.EnsureFolderExist(BakKeysFolder);

            FileUploader = manager.Get<FileUploaderService>();
            ReportSelfUpdates();
            try
            {
                InitAsync().RunAsync();
            }
            catch (Exception ex)
            {
                manager.AddMessage("Failed to init", ex, MessageLevels.Warning);
            }
            UpdateTask = new PeriodicTask(UpdateMetrics, 4000);
            UpdateStatsTask = new PeriodicTask(UpdateStats, 200);
            InitNetwork(p.Network);
        }




        Task<bool[]> InitAsync()
            => Task.WhenAll(UpdateStats(), UpdateMetrics());
        

        async Task InternalAddService(ManagedService f)
        {
            var p = P;
            var df = f.DiscFolder;
            if (String.IsNullOrEmpty(df))
            {
                df = Path.GetFullPath(Folders.SelectFolder(DestFolders, f.Name));
                df = Path.Combine(df, f.Name, "bin");
            }
            else
            {
                df = PathTemplate.Resolve(df);
            }
            PathExt.CreateDataFolder(df);
            var pf = Path.GetDirectoryName(df);
            PathExt.SetupDataFolder(pf);
            var v = new FsManagedFolder
            {
                Name = f.Name,
                DiscFolder = df,
                Compress = p.CompressServices,
                Auth = WithSyncToken(f.SyncAuth ?? p.SyncAuth),
                RemoveBackupsDays = RemoveServiceBackupsDays,
                OnNewFolderAsync = OnNewFolder,
                OnActivateAsync = OnServiceActivate,
                OnDeactivateAsync = OnServiceDeactivate,
                OnSwapAsync = OnServiceSwap,
            };
            var bak = new FileHttpServerModuleFolder
            {
                AssumePreCompressed = true,
                Auth = Roles.AdminOps,
                ClientCacheDuration = 5,
                DiscFolder = Path.Combine(pf, "bak"),
                RequestCacheDuration = 4,
                WebFolder = "ServerManager/ServiceBak/" + f.Name,
            };

            var folder = await Syncer.AddManagedFolder(v).ConfigureAwait(false);
            var currentRepo = new BackupFileRepo("Current_" + f.Name, folder, this);
            var masterRepo = f.MasterConfig ? new BackupFileRepo("Master_" + f.Name, Path.GetDirectoryName(folder), this) : null;
            if (!Services.TryAdd(f.Name.FastToLower(), new SmServiceInfo(f, v, p, currentRepo, masterRepo, bak)))
            {
                Syncer.RemoveManagedFolder(v);
                throw new Exception("Must have a unique name! " + f.Name);
            }
            FileModule.AddFolder(bak);
            FileUploader.AddRepo(currentRepo);
            FileUploader.AddRepo(masterRepo);
        }

        bool InternalRemoveService(String serviceName)
        {
            if (!Services.TryRemove(serviceName.FastToLower(), out var info))
                return false;
            Syncer.RemoveManagedFolder(info.Syncher);
            FileUploader.RemoveRepo(info.Master);
            FileUploader.RemoveRepo(info.Current);
            FileModule.RemoveFolder(info.Bak);
            return true;
        }


        /// <inheritdoc />
        public void Dispose()
        {
            DisposeNetwork();
            Interlocked.Exchange(ref UpdateStatsTask, null)?.Dispose();
            Interlocked.Exchange(ref UpdateTask, null)?.Dispose();
            var fu = FileUploader;
            var fm = FileModule;
            var sy = Syncer;
            var ss = Services;
            var d = ss.Keys.ToList();
            foreach (var k in d)
            {
                if (!ss.TryGetValue(k, out var s))
                    continue;
                fu.RemoveRepo(s.Master);
                fu.RemoveRepo(s.Current);
                sy.RemoveManagedFolder(s.Syncher);
                fm.RemoveFolder(s.Bak);
            }
            fm.RemoveFolder(BakModuleFolder);
            fu.RemoveRepo(KeyRepo);
        }

        readonly int RemoveServiceBackupsDays;


        #region IHttpServerModule

        /// <inheritdoc />
        public String[] OnlyForPrefixes { get; } =
        [
            "ServerManager/Data/"
        ];

        /// <inheritdoc />
        public PerfMonitor PerfMon { get; } = new PerfMonitor(nameof(ServerManagerService));

        /// <inheritdoc />
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            var lurl = context.LocalUrl.Split('/');
            if (lurl.Length != 4)
                return null;
            using var _ = PerfMon.Track(nameof(Handler));
            var serviceName = lurl[2];
            SmServiceInfo info;
            try
            {
                info = Validate(serviceName, context);
            }
            catch
            {
                return null;
            }
            //  Only a plain file name of the service folder (the url segment isn't decoded, but a raw '\' in it would be a folder separator on Windows)
            var name = lurl[3];
            if (!IsPlainFileName(name))
                return null;
            var folder = info.Syncher.DiscFolder;
            folder = Path.GetDirectoryName(folder);
            var file = new FileInfo(Path.Combine(folder, name));
            if (!file.Exists)
                return null;
            var ext = file.Extension.FastToLower();
            if (!OkExtensions.Contains(ext))
                return null;
            var mime = MimeTypeMap.GetMimeType(ext);
            return new FileHttpRequestHandler(mime, file, info.Options, true);
        }

        static readonly IReadOnlySet<String> OkExtensions = new HashSet<string>(StringComparer.Ordinal)
        {
            ".json", ".config",
        }.Freeze();

        #endregion//IHttpServerModule

        PeriodicTask UpdateTask;
        PeriodicTask UpdateStatsTask;

        readonly ConcurrentDictionary<String, SmServiceInfo> Services = new ConcurrentDictionary<string, SmServiceInfo>(StringComparer.Ordinal);
        readonly ServiceManager Manager;

        /// <summary>
        /// The chars that can't be in a file name (folder separators, drive / stream separators and the invalid chars of the platform)
        /// </summary>
        static readonly SearchValues<Char> InvalidNameChars = SearchValues.Create(new String(Path.GetInvalidFileNameChars()) + "/\\:");

        /// <summary>
        /// Test if a name is a plain file name (no folder part, not absolute, not "." or "..")
        /// </summary>
        static bool IsPlainFileName(String name)
            => !(String.IsNullOrEmpty(name) || (name.AsSpan().IndexOfAny(InvalidNameChars) >= 0) || name.FastEquals(".") || name.FastEquals(".."));

        static bool IsValidConfigName(String filename)
        {
            //  Only a file name, the callers combine it with a service folder (optpass-68: "..\\" names reached other folders)
            if (!IsPlainFileName(filename))
                return false;
            //  The same results as lower casing the extension and the name with FastToLower (the invariant culture), without creating strings
            if (!ValidConfigExt.ContainsLower(Path.GetExtension(filename.AsSpan())))
                return false;
            return !HasInvalidConfigSuffix(filename);
        }

        /// <summary>
        /// Test if a file name ends with one of the InvalidConfigSuffixes (case insensitive), the same result as testing name.FastToLower().FastEndsWith(suffix) for each suffix, without creating strings
        /// </summary>
        static bool HasInvalidConfigSuffix(ReadOnlySpan<Char> name)
        {
            //  The suffixes are lower case ASCII: only the end of the name is lower cased (the invariant culture maps a char to ASCII independent of its neighbours)
            var tail = name.Slice(Math.Max(name.Length - MaxInvalidConfigSuffixLength, 0));
            Span<Char> lowerBuffer = stackalloc Char[MaxInvalidConfigSuffixLength];
            ReadOnlySpan<Char> lower = lowerBuffer.Slice(0, tail.ToLowerInvariant(lowerBuffer));
            foreach (var x in InvalidConfigSuffixList)
                if (lower.EndsWith(x, StringComparison.Ordinal))
                    return true;
            return false;
        }

        /// <summary>
        /// The InvalidConfigSuffixes as an array (no enumerator)
        /// </summary>
        static readonly String[] InvalidConfigSuffixList = InvalidConfigSuffixes.ToArray();

        /// <summary>
        /// The length of the longest InvalidConfigSuffixes
        /// </summary>
        static readonly int MaxInvalidConfigSuffixLength = InvalidConfigSuffixList.Max(x => x.Length);

        static HashSet<String> GetConfigs(String path, String name)
        {
            var h = new HashSet<String>(StringComparer.Ordinal);
            foreach (var x in Directory.GetFiles(path))
            {
                var fn = Path.GetFileName(x);
                if (IsValidConfigName(fn))
                    h.Add(fn);
            }
            return h;
        }

        const String LogPrefix = "[ServerManager] ";

        async Task<Exception> OnNewFolder(String name, String path, Func<String, Task<int>> commandRunner)
        {
            if (!Services.TryGetValue(name.FastToLower(), out var si))
                return null;
            //  Uploaded files never have the execute permission on Linux (the upload format has no file mode)
            EnsureExecutables(path);
            var ss = si.Service;
            if (!ss.MasterConfig)
                return null;
            var exe = FindExeIn(si, path);
            if (exe == null)
                return null;
            var ename = Path.GetFileNameWithoutExtension(exe);
            var parent = Path.GetDirectoryName(path);
            var masterConfigs = GetConfigs(parent, ename);
            var m = Manager;
            Exception ex = null;
            foreach (var config in GetConfigs(path, ename).OrderBy(x => x).ToList())
            {
                if (ServiceHost.IsConfigBackupName(config, out var o))
                    continue;
                var master = Path.Combine(parent, config);
                var version = Path.Combine(path, config);
                if (masterConfigs.Remove(config))
                {
                    m.AddMessage(MessageLevels.Info, $"{LogPrefix}Replacing config \"{version}\" with master config");
                    ex = ex ?? await PathExt.TryCopyFileAsync(master, version).ConfigureAwait(false);
                }
                else
                {
                    m.AddMessage(MessageLevels.Info, $"{LogPrefix}Creating new master config from \"{version}\"");
                    ex = ex ?? await PathExt.TryCopyFileAsync(version, master).ConfigureAwait(false);
                }
            }
            foreach (var config in masterConfigs.OrderBy(x => x).ToList())
            {
                if (ServiceHost.IsConfigBackupName(config, out var o))
                    continue;
                var master = Path.Combine(parent, config);
                var version = Path.Combine(path, config);
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}Creating new config from master \"{version}\"");
                ex = ex ?? await PathExt.TryCopyFileAsync(master, version).ConfigureAwait(false);
            }
            return ex;
        }

        readonly ExceptionTracker StatusEx = new ExceptionTracker();

        async Task<int> RunCommand(String cmd, bool silent = false, Action<String> onStdOut = null)
        {
            if (silent)
            {
                try
                {
                    var exe = SystemHelper.GetCommandAndArgs(out var args, cmd);
                    return await ExternalProcess.RunAsync(exe, args).ConfigureAwait(false);
                }
                catch
                {
                }
                return -42;
            }
            var m = Manager;
            m.AddMessage(MessageLevels.Info, $"{LogPrefix}Executing: {cmd}");
            using var _ = m.Tab();
            try
            {
                var exe = SystemHelper.GetCommandAndArgs(out var args, cmd);
                return await ExternalProcess.RunAsync(exe, args, (text, err) =>
                {
                    m.AddMessage(err ? MessageLevels.Warning : MessageLevels.Info, $"{LogPrefix}{text}");
                    if (!err)
                        onStdOut?.Invoke(text);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m.AddMessage(LogPrefix + "Failed to run!", ex, MessageLevels.Warning);
            }
            return -42;
        }

        /// <summary>
        /// Run a service host verb on a managed service, returns the exit code (0 = success, 124 = timed out, -42 = couldn't run, -43 = no executable).
        /// The result printed by the service host is used if found (see ServiceResponseHelper.TryParseOutput), so that services built with an older
        /// SysWeaver.OsServices (that exited with the ServiceResponse value, 1 = Ok) are handled correctly.
        /// </summary>
        async Task<int> RunVerb(SmServiceInfo info, String verb, TimeSpan timeout)
        {
            var r = await RunServiceVerb(info, verb, timeout).ConfigureAwait(false);
            if (r == null)
                return -43;
            return SmServiceCli.GetExitCode(verb, r.Exited, r.TimedOut, r.ExitCode, r.Output);
        }

        async Task<Exception> OnServiceActivate(String name, String path, Func<String, Task<int>> commandRunner)
        {
            if (!Services.TryGetValue(name.FastToLower(), out var info))
                return null;
            //  The folder content changed (the persisted executable name is kept)
            InvalidateExe(info);
            //  Uploaded files never have the execute permission on Linux (versions uploaded before it was added on upload)
            EnsureExecutables(path);
            var res = await RunVerb(info, "start", VerbTimeout).ConfigureAwait(false);
            if (res == -43)
                return null;
            if (res != 0)
                return new Exception("Failed to start service \"" + name + "\", error: " + res);
            return null;
        }


        async Task<Exception> OnServiceDeactivate(String name, String path, Func<String, Task<int>> commandRunner)
        {
            if (!Services.TryGetValue(name.FastToLower(), out var info))
                return null;
            var timeout = SwapStopTimeout;
            var status = await CheckServiceStatus(info).ConfigureAwait(false);
            switch (status)
            {
                case ServiceStatus.StartPending:
                case ServiceStatus.Running:
                case ServiceStatus.ContinuePending:
                case ServiceStatus.PausePending:
                case ServiceStatus.Paused:
                    var r = await RunServiceVerb(info, "stop", timeout).ConfigureAwait(false);
                    if (r == null)
                        return null;
                    if (r.TimedOut)
                    {
                        //  A hanging service must not block the activation: kill it and continue (the swap retries the renames while the files are released)
                        Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}The uninstall of service \"{name}\" didn't finish within {timeout.TotalSeconds} seconds, killing the processes running from {path.ToQuoted()}");
                        await KillProcessesIn(path).ConfigureAwait(false);
                        return null;
                    }
                    var res = SmServiceCli.GetExitCode("stop", r.Exited, r.TimedOut, r.ExitCode, r.Output);
                    if (res != 0)
                        return new Exception("Failed to stop service \"" + name + "\", error: " + res);
                    break;
            }
            return null;
        }

        readonly FolderSyncService Syncer;

        readonly int MaxUpdateConcurrency = Math.Max(2, (Environment.ProcessorCount + 1) >> 1);
        
        
        async Task<bool> UpdateStats()
        {
            using var _ = PerfMon.Track(nameof(UpdateStats));
            try
            {
                var os = PlatformTools.Current;
                if (os.GetMemorySize(out var free, out var tot))
                {
                    double used = (double)((tot - free) * 100M / Math.Max(1M, tot));
                    MemInfo = new SmMemoryInfo
                    {
                        Free = (long)free,
                        Total = (long)tot,
                        Used = used
                    };
                    MemUsageHistory.Add(used);
                    MemUsageHistoryShort.Add(used);
                }else
                {
                    StatsExs.OnException(new Exception("Failed to get memory size!"));
                }
                if (os.GetCpuUsage(out var cpu))
                {
                    //  One sample (every 200 ms) is very noisy (often 0), report the moving average of the last seconds
                    var avg = CpuUsageAverage;
                    avg.Add((decimal)cpu);
                    CpuUsage = (float)avg.GetAverage(out var _, out var _, out var _);
                    CpuUsageHistory.Add(cpu);
                    CpuUsageHistoryShort.Add(cpu);
                }else
                {
                    StatsExs.OnException(new Exception("Failed to get cpu usage!"));
                }
            }
            catch (Exception ex)
            {
                StatsExs.OnException(ex);
            }
            return true;
        }

        readonly ExceptionTracker StatsExs = new ExceptionTracker();


        static T SafeRead<T>(Func<T> f, T def = default)
        {
            try
            {
                return f();
            }
            catch
            {
            }
            return def;
        }

        T SafeRead<T>(long id, Func<T> f, T def = default)
        {
            var pids = IgnorePids;
            if (pids.TryGetValue(id, out var _))
                return def;
            try
            {
                return f();
            }
            catch
            {
                pids[id] = 1;
            }
            return def;
        }

        readonly ConcurrentDictionary<long, SmProcess> Processes = new ();

        readonly ConcurrentDictionary<long, int> IgnorePids = new ();


        async Task<bool> UpdateMetrics()
        {
            using var _ = PerfMon.Track(nameof(UpdateMetrics));
            Dictionary<String, SmProcess> procExes = new Dictionary<string, SmProcess>(StringComparer.Ordinal);

            var ignorePids = IgnorePids;

            var pp = Processes;
            HashSet<long> current = new (pp.Keys);
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var id = (long)p.Id;
                    current.Remove(id);
                    if (!pp.TryGetValue(id, out var i))
                    {
                        i = new SmProcess(id,
                            SafeRead(id, () => p.ProcessName),
                            SafeRead(id, () => p.StartTime),
                            SafeRead(id, () => p.MainModule?.FileName)
                            );
                        pp.TryAdd(id, i);
                    }

                    var lastCpu = i.LastCpu;
                    var now = Stopwatch.GetTimestamp();
                    var time = SafeRead(id, () => p.TotalProcessorTime);
                    var m = new SmProcessMetrics(i)
                    {
                        HandleCount = SafeRead(id, () => p.HandleCount),

                        //  Memory values are 0 when the process can't be read (access denied), as before (shown as "0 bytes")
                        MemUsage = SafeRead(id, () => p.WorkingSet64),
                        PeakMemUsage = SafeRead(id, () => (long)p.PeakWorkingSet64),
                        MaxMemUsage = SafeRead(id, () => (long)p.MaxWorkingSet),

                        PriorityClass = SafeRead(id, () =>
                        {
                            var c = p.PriorityClass;
                            return String.Concat("0x", ((int)c).ToString("x").PadLeft(4, '0'), ": ", c.ToString());
                        }),
                        BasePriority = SafeRead(id, () => p.BasePriority),
                        PriorityBoost = SafeRead(id, () => p.PriorityBoostEnabled),

                        NonpagedSystemMemory = SafeRead(id, () => p.NonpagedSystemMemorySize64),
                        PagedSystemMemory = SafeRead(id, () => p.PagedSystemMemorySize64),

                        PagedMemory = SafeRead(id, () => p.PagedMemorySize64),
                        PeakPagedMemory = SafeRead(id, () => p.PeakPagedMemorySize64),

                        VirtualMemory = SafeRead(id, () => p.VirtualMemorySize64),
                        PeakVirtualMemory = SafeRead(id, () => p.PeakVirtualMemorySize64),

                        PrivateMemory = SafeRead(id, () => p.PrivateMemorySize64),

                        TotalCpuTime = time,
                        TotalSystemCpuTime = SafeRead(id, () => p.PrivilegedProcessorTime),
                        TotalUserCpuTime = SafeRead(id, () => p.UserProcessorTime),
                    };
                    if (lastCpu != 0)
                    {
                        var du = (Decimal)(time - i.LastTotCpu).TotalSeconds;
                        var dt = (Decimal)(now - lastCpu) / (Decimal)Stopwatch.Frequency;
                        if (dt > 0)
                            m.CpuUsage = Math.Max(0, Math.Min(100, (double)((du * 100) / (dt * Environment.ProcessorCount))));
                    }
                    i.LastCpu = now;
                    i.LastTotCpu = time;
                    var fn = i.MainFilename;
                    if (fn != null)
                    {
                        if (!procExes.TryAdd(fn, i))
                        {
                            if (p.StartTime < procExes[fn].StartTime)
                                procExes[fn] = i;
                        }
                    }
                    Interlocked.Exchange(ref i.Metrics, m);
                    var nd = new SmServiceData { MemUsage = m.MemUsage, CpuUsage = m.CpuUsage };
                    i.History.Add(nd);
                    i.HistoryShort.Add(nd);
                }
                catch
                {
                }
            }
            var pid = IgnorePids;
            foreach (var x in current)
            {
                pp.TryRemove(x, out var _);
                pid.TryRemove(x, out var __);
            }
            var s = Services.Values.ToList();
            var l = new AsyncLock(MaxUpdateConcurrency);
            var maxAge = DateTime.UtcNow - TimeSpan.FromHours(24);
            await s.ProcessAsyncValue(async i =>
            {
                using var _ = await l.Lock().ConfigureAwait(false);
                var exe = GetServiceExe(i);
                if (exe != null)
                {
                    var status = await CheckServiceStatus(i).ConfigureAwait(false);
                    //  The status may have switched to another executable
                    exe = GetServiceExe(i) ?? exe;
                    if (procExes.TryGetValue(exe, out var p))
                        Interlocked.Exchange(ref i.Process, p);
                    Interlocked.Exchange(ref i.Status, status);
                }
                else
                {
                    Interlocked.Exchange(ref i.Status, ServiceStatus.NotInstalled);
                }
            }).ConfigureAwait(false);

            try
            {
                var now = DateTime.UtcNow;
                var drives = DriveInfo.GetDrives();
                drives.Sort((a, b) => a.Name.CompareTo(b.Name));
                var du = DriveUsage;
                int driveIndex = -1;
                var dis = drives.Select(x =>
                {
                    try
                    {
                        var type = x.DriveType;
                        switch (type)
                        {
                            case DriveType.Fixed:
                                break;
                            default:
                                return null;
                        }
                        ++driveIndex;
                        var d = x.Name;
                        if (!du.TryGetValue(driveIndex, out var h))
                        {
                            lock (du)
                            {
                                if (!du.TryGetValue(driveIndex, out h))
                                {
                                    h = (d,
                                        new BucketValueHistory<double>(TimeSpan.FromHours(1), TimeSpan.FromDays(3), (a, b) => a + b),
                                        new BucketValueHistory<double>(TimeSpan.FromDays(1), TimeSpan.FromDays(90), (a, b) => a + b)
                                        );
                                    du.TryAdd(driveIndex, h);
                                }
                            }
                        }
                        long free = SafeRead(() => x.TotalFreeSpace);
                        long tot = SafeRead(() => x.TotalSize);
                        var used = (double)((tot - free) * 100M / Math.Max(1M, tot));
                        h.Item2.Add(used, now);
                        h.Item3.Add(used, now);
                        return new SmDriveInfo
                        {
                            Index = driveIndex,
                            Drive = d,
                            Label = SafeRead(() => x.VolumeLabel, "-"),
                            Format = SafeRead(() => x.DriveFormat, "-"),
                            Type = type.ToString(),
                            Free = free,
                            Total = tot,
                            Used = used
                        };
                    }
                    catch (Exception ex)
                    {
                        DriveEx.OnException(ex);
                        return null;
                    }
                }).Where(x => x != null).ToArray();
                DriveInfos = dis;
            }
            catch (Exception ex)
            {
                DriveEx.OnException(ex);
            }
            return true;
        }

        readonly ExceptionTracker DriveEx = new ExceptionTracker();

        readonly ConcurrentDictionary<int, ValueTuple<String, BucketValueHistory<double>, BucketValueHistory<double>>> DriveUsage = new ();


        SmServiceInfo Validate(String serviceName, HttpServerRequest context)
        {
            serviceName = serviceName.FastToLower();
            if (!Services.TryGetValue(serviceName, out var info))
                throw new HttpResponseException(404, "There is no such service (it may have been removed): refresh the list");
            //  The role of the user doesn't allow this service: forbidden (403), not a server error
            if (!context.Session.IsValid(info.Auth))
                throw new HttpResponseException(403, "Your role is not allowed to manage this service");
            return info;
        }

        const decimal GbSize = 1024M * 1024M * 1024M;

        static ReadOnlyMemory<Byte> GetHistoryChart<T>(BucketValueHistory<T> h, Func<T, double> getValue, String title, String label, String valueSuffix, TimeSpan duration, String[] colors, String timeFmt = "HH:mm:ss", double scale = 1, int precision = 1)
        {
            var min = DateTime.UtcNow - duration;
            List<String> labels = new (128);
            List<double> values = new (128);
            if (h != null)
            {
                foreach (var x in h)
                {
                    var t = x.Item3;
                    if (t < min)
                        continue;
                    var val = scale * getValue(x.Item5) / x.Item4;
                    labels.Add(x.Item1.ToString(timeFmt));
                    values.Add(val);
                }
            }
            return ChartJsService.ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 2000,
                Title = title,
                type = "bar",
                Precision = precision,
                ValidTypes = ["linev"],
                ValueSuffix = valueSuffix,
                ValueLabel = 4,
                data = new ChartJsData
                {
                    labels = labels.ToArray(),
                    datasets = [
                        new ChartJsDataSet
                        {
                            label = label,
                            categoryPercentage = 0.9,
                            barPercentage = 1,
                            data = values.ToArray(),
                            backgroundColor = colors,
                            borderRadius = new ChartJsCorner
                            {
                                bottomLeft = 0,
                                bottomRight = 0,
                                topLeft = 0,
                                topRight = 0,
                            }
                        }
                    ],

                },
                options = new ChartJsOptions
                {
                    barPercentage = 1,
                    scales = new ChartJsScalesOptions
                    {
                        y = new ChartJsScaleOptions
                        {
                            min = 0,
                            //max = 100,
                        }
                    },
                    plugins = new ChartJsPlugins
                    {
                        datalabels = new ChartJsDataLabels
                        {
                            display = false,
                        },
                        title = new ChartJsTitle
                        {
                            display = true,
                            text = [ title ],
                        }
                        ,
                        shadow = new ChartJsShadow
                        {
                            dx = 0.5,
                            dy = 1,
                            rad = 2,
                        }
                    }
                }
            });

        }

        static String[] DoughnutChartColor(String start, String end)
        {
            var s = HtmlColors.MakeTransparent(start, 0.2);
            var e = HtmlColors.MakeTransparent(end, 0.2);
            return [
                String.Concat("cone(0;", start, ";1;", end, ')'),
                String.Concat("cone(0;", s, ";1;", e, ')'),
            ];
        }


        static String[] BarChartColor(String start, String end)
        {
            return [
                String.Concat("up(0;", start, ";1;", end, ')'),
            ];
        }


        static readonly String[] DoughnutServiceColor = DoughnutChartColor("#966C90", "#DE8CFF");


        static readonly String[] DoughnutCpuColor = DoughnutChartColor("#CC4343", "#EDDD53");
        
        static readonly String[] BarCpuColor = BarChartColor("#CC4343", "#EDDD53");


        static readonly String[] DoughnutMemColor = DoughnutChartColor("#43CC8C", "#53DEED");

        static readonly String[] BarMemColor = BarChartColor("#43CC8C", "#53DEED");


        static readonly String[] DoughnutDriveColor = DoughnutChartColor("#435ACC", "#ED53BF");

        static readonly String[] BarDriveColor = BarChartColor("#435ACC", "#ED53BF");



        /// <summary>
        /// Reboot the computer.
        /// The reboot token is required, it's only sent with <see cref="GetServerInfo"/> (<see cref="SmServerInfo.RebootToken"/>),
        /// so a crafted link, a deep link scan or an image (a plain GET request) can't reboot the computer (see <see cref="SmProcessKillToken"/>).
        /// </summary>
        /// <param name="token">The reboot token (valid for at least 15 minutes)</param>
        /// <returns>True if the reboot was scheduled</returns>
        /// <exception cref="UnauthorizedAccessException">The token is missing, invalid or expired</exception>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiAudit(AuditGroup)]
        public bool RebootComputer(String token)
        {
            if (!SmProcessKillToken.IsValidReboot(token))
                throw new UnauthorizedAccessException("A valid reboot token is required to reboot the computer (get it from GetServerInfo)");
            Manager.AddMessage(LogPrefix + "Rebooting", MessageLevels.Warning);
            Scheduler.Add(DateTime.UtcNow.AddSeconds(2), 
                async () =>
                {
                    var a = Manager.TryGet<IApiAuditService>();
                    if (a != null)
                        await a.Flush().ConfigureAwait(false);
                    PlatformTools.Current.Reboot();
                });
            return true;
        }

        /// <summary>
        /// Unblock a user account that was locked (ex: after too many failed logins caused by RDP or SSH password spraying).
        /// Windows: clears the "disabled" and "locked out" flags of a local account (same as "net user NAME /active:yes").
        /// Linux: resets the failed login counters (pam_faillock / pam_tally2).
        /// </summary>
        /// <param name="user">The name of the user to unblock, null or empty for the built-in administrator account ("Administrator" on Windows, "root" on Linux)</param>
        /// <returns>The name of the user that was unblocked</returns>
        /// <exception cref="NotSupportedException">Unblocking users isn't supported on this platform</exception>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiAudit(AuditGroup)]
        public String UnblockUser(String user)
        {
            var tools = PlatformTools.Current;
            user = user?.Trim();
            if (String.IsNullOrEmpty(user))
                user = tools.AdminUserName ?? throw new NotSupportedException("Unblocking users is not supported on " + tools.Name);
            var ex = tools.UnblockUser(user);
            if (ex != null)
            {
                Manager.AddMessage(LogPrefix + "Failed to unblock user \"" + user + "\"", ex, MessageLevels.Warning);
                throw ex;
            }
            Manager.AddMessage(LogPrefix + "Unblocked user \"" + user + "\"", MessageLevels.Info);
            return user;
        }

        #region Process info

        /// <summary>
        /// Information about running processes
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <returns>Table data, one row per running process that has metrics</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebMenuTable(null, "ProcessInfo", "Process information", "Information about running processes", "icons/table_services.svg", -5)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        public TableData ProcessInfoTable(TableDataRequest r)
            => TableDataTools.Get(r, 5000, Processes.Values.Select(x => x.Metrics).Where(x => x != null));


        /// <summary>
        /// Kill a specific process (and its child processes).
        /// The kill token of the process is required, it's only sent with the process list (<see cref="ProcessInfoTable(TableDataRequest)"/>),
        /// so a crafted link, a deep link scan or an image (a plain GET request) can't kill a process (see <see cref="SmProcessKillToken"/>).
        /// The idle and system processes and the server manager itself can't be killed.
        /// </summary>
        /// <param name="token">The kill token of the process, "pid-expires-mac" (as sent in the "Actions" column of the process list, valid for at least 15 minutes, up to 20)</param>
        /// <param name="context">The request</param>
        /// <returns>True if the process was killed</returns>
        /// <exception cref="HttpResponseException">403 with the reason: the token is missing, invalid or expired, or the process may not be killed; 409 with the reason: the process has already ended, or its pid now belongs to another process (a clear outcome the client shows, never a bare false)</exception>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiAudit(AuditGroup)]
        public bool KillProcess(String token, HttpServerRequest context)
        {
            if (!SmProcessKillToken.TryGetPid(token, out var pid))
                throw new HttpResponseException(403, "A valid kill token is required to kill a process (get it from the process list)");
            if (!Processes.TryGetValue(pid, out var info))
                throw HttpResponseException.AlreadyDone(String.Concat("Process #", pid, " has already ended (it is no longer in the process list)"));
            if (!SmProcessKillToken.IsValid(token, pid, info.StartTime))
                throw new HttpResponseException(403, "The kill token is invalid or has expired, refresh the process list and try again");
            if (!SmProcessKillToken.CanKill(pid, info.Name))
                throw new HttpResponseException(403, String.Concat("Process #", pid, " can't be killed (a system process or the server manager itself)"));
            Process h = null;
            try
            {
                h = Process.GetProcessById((int)pid);
            }
            catch (ArgumentException)
            {
            }
            if (h == null)
                throw HttpResponseException.AlreadyDone(String.Concat("Process #", pid, " has already ended"));
            //  The pid may have been reused by another process since the list was sent
            if (SafeRead(() => h.StartTime) != info.StartTime)
                throw HttpResponseException.AlreadyDone(String.Concat("Process #", pid, " has already ended (its id now belongs to another process): refresh the process list"));
            Manager.AddMessage(String.Concat(LogPrefix, "Killing process #", pid, " (", info.Name, ")"), MessageLevels.Warning);
            h.Kill(true);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        SmProcess ValidateProcess(long processId)
        {
            if (!Processes.TryGetValue(processId, out var i))
                throw new Exception(String.Concat("Process #", processId, " not found!"));
            return i;
        }

        SmProcessMetrics ValidateProcessMetrics(long processId)
        {
            if (!Processes.TryGetValue(processId, out var i))
                throw new Exception(String.Concat("Process #", processId, " not found!"));
            var m = i.Metrics;
            if (m == null)
                throw new Exception(String.Concat("Can't get information about process #", processId));
            return m;
        }

        /// <summary>
        /// Get the current memory use graph for a process (a gauge of the memory the process uses of the system memory in use)
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json, or null if the memory use of the system isn't known yet</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessMemChart(long processId)
        {
            var info = ValidateProcessMetrics(processId);
            var mi = MemInfo;
            if (mi == null)
                return null;
            //var tot = mi.Total;
            var tot = mi.Total - mi.Free;
            var used = info.MemUsage;
            double usedP = (double)(used * 100M / Math.Max(1M, tot));
            return GetMemChart(Math.Max(0, tot - used), tot, usedP, String.Concat(processId, ": ", info.Name, " memory use"), "Allocated");
        }


        /// <summary>
        /// Get the current Cpu use graph for a process
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json (a gauge of the CPU use of the process)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessCpuChart(long processId)
        {
            var info = ValidateProcessMetrics(processId);
            return GetCpuChart(info.CpuUsage, String.Concat(processId, ": ", info.Name, " CPU use"));
        }

        /// <summary>
        /// Get a historical Memory use graph (the last 24 hours) for a process
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json (memory use of the process in MB)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessMemHistoryChart(long processId)
        {
            var info = ValidateProcess(processId);
            return GetHistoryChart(info.History, x => x.MemUsage, String.Concat(processId, ": ", info.Name, " memory use last 24 hours"), "Memory use", "MB", TimeSpan.FromHours(24), BarMemColor, "HH:mm", 1.0 / (1024 * 1024), 2);
        }


        /// <summary>
        /// Get a historical Cpu use graph (the last 24 hours) for a process
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json (CPU use of the process in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessCpuHistoryChart(long processId)
        {
            var info = ValidateProcess(processId);
            return GetHistoryChart(info.History, x => x.CpuUsage, String.Concat(processId, ": ", info.Name, " CPU use last 24 hours"), "CPU use", "%", TimeSpan.FromHours(24), BarCpuColor, "HH:mm");
        }

        /// <summary>
        /// Get a short historical Memory use graph (the last 3 minutes) for a process
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json (memory use of the process in MB)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessMemHistoryShortChart(long processId)
        {
            var info = ValidateProcess(processId);
            return GetHistoryChart(info.HistoryShort, x => x.MemUsage, String.Concat(processId, ": ", info.Name, " memory use last 3 minutes"), "Memory use", "MB", TimeSpan.FromMinutes(3), BarMemColor, "HH:mm:ss", 1.0 / (1024 * 1024), 2);
        }


        /// <summary>
        /// Get a short historical Cpu use graph (the last 3 minutes) for a process
        /// </summary>
        /// <param name="processId">Id of the process (as listed by <see cref="ProcessInfoTable"/>)</param>
        /// <returns>Graph data as json (CPU use of the process in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetProcessCpuHistoryShortChart(long processId)
        {
            var info = ValidateProcess(processId);
            return GetHistoryChart(info.HistoryShort, x => x.CpuUsage, String.Concat(processId, ": ", info.Name, " CPU use last 3 minutes"), "CPU use", "%", TimeSpan.FromMinutes(3), BarCpuColor, "HH:mm:ss");
        }



        #endregion//Process info

        #region CPU info

        /// <summary>
        /// The current cpu use, the moving average of <see cref="CpuUsageAverage"/>
        /// </summary>
        float CpuUsage;

        /// <summary>
        /// Smooths the raw cpu samples (taken every 200 ms) over the last 2 seconds
        /// </summary>
        readonly MovingAverage CpuUsageAverage = new(TimeSpan.FromSeconds(2));

        /// <summary>
        /// Get the current CPU use as a percentage
        /// </summary>
        /// <returns>[0, 100] current cpu use</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        public float GetCpuUsage() => CpuUsage;


        /// <summary>
        /// Current CPU use chart
        /// </summary>
        /// <returns>Graph data as json (a gauge of the current total CPU use of the server)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetCpuChart() => GetCpuChart(CpuUsage);
        
        ReadOnlyMemory<Byte> GetCpuChart(double used, String title = "CPU use")
        {
            double idle = 100.0 - used;
            var mem = String.Concat(used.ToString("0.00", CultureInfo.InvariantCulture), '%');
            return ChartJsService.ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 2000,
                Title = title,
                type = "doughnut",
                Precision = 2,
                ValidTypes = ["pie"],
                ValueSuffix = " %",
                ValueLabel = 1,
                data = new ChartJsData
                {
                    labels = ["Use", "Idle"],
                    datasets = [
                        new ChartJsDataSet
                        {
                            data = [ used, idle ],
                            backgroundColor = DoughnutCpuColor,
                            borderWidth = 0,
                        }
                    ]
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        datalabels = new ChartJsDataLabels
                        {
                            display = true,
                        },
                        legend = new ChartJsLegend
                        {
                            display = false,
                        },
                        title = new ChartJsTitle
                        {
                            text = [title, mem],
                            display = true,
                        },
                        shadow = new ChartJsShadow
                        {
                        }

                    }
                }

            });
        }

        /// <summary>
        /// Get a historical chart for the system CPU use (the last 24 hours)
        /// </summary>
        /// <returns>Graph data as json (CPU use of the server in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetCpuHistoryChart()
            => GetHistoryChart(CpuUsageHistory, x => x, "CPU use last 24 hours", "CPU use", "%", TimeSpan.FromHours(24), BarCpuColor, "HH:mm");


        /// <summary>
        /// Get a short historical chart for the system CPU use (the last 3 minutes)
        /// </summary>
        /// <returns>Graph data as json (CPU use of the server in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetCpuHistoryShortChart()
            => GetHistoryChart(CpuUsageHistoryShort, x => x, "CPU use last 3 minutes", "CPU use", "%", TimeSpan.FromMinutes(3), BarCpuColor, "HH:mm:ss");


        readonly BucketValueHistory<double> CpuUsageHistory = new(TimeSpan.FromMinutes(15), TimeSpan.FromHours(24), (a, b) => a + b);
        readonly BucketValueHistory<double> CpuUsageHistoryShort = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(3), (a, b) => a + b);


        #endregion//CPU info

        #region RAM info

        SmMemoryInfo MemInfo;

        /// <summary>
        /// Current system memory use and size
        /// </summary>
        /// <returns>The current memory information (total, used and free system memory)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        public SmMemoryInfo GetMemInfo() => MemInfo;

        /// <summary>
        /// Current system memory use chart
        /// </summary>
        /// <returns>Graph data as json</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetMemChart() => GetMemChart(MemInfo);
        
        ReadOnlyMemory<Byte> GetMemChart(SmMemoryInfo sm, String title = "Memory use")
        {
            if (sm == null)
                return null;
            return GetMemChart(sm.Free, sm.Total, sm.Used, title);
        }

        ReadOnlyMemory<Byte> GetMemChart(long freeBytes, long totalBytes, double usedPercentage, String title = "Memory use", String freeLabel = "Free")
        {
            var freeGb = (double)((Decimal)freeBytes / GbSize);
            var usedGb = (double)((Decimal)(totalBytes - freeBytes) / GbSize);
            var mem = String.Concat(usedPercentage.ToString("0.00", CultureInfo.InvariantCulture), "% of ",
                (totalBytes / GbSize).ToString("### ### ##0.00", CultureInfo.InvariantCulture).TrimStart() + " GB");
            return ChartJsService.ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 2000,
                Title = title,
                type = "doughnut",
                Precision = 2,
                ValidTypes = ["pie"],
                ValueSuffix = " GB",
                ValueLabel = 1,
                data = new ChartJsData
                {
                    labels = ["Used", freeLabel],
                    datasets = [
                        new ChartJsDataSet
                        {
                            data = [ usedGb, freeGb ],
                            backgroundColor = DoughnutMemColor,
                            borderWidth = 0,
                        }
                    ]
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        datalabels = new ChartJsDataLabels
                        {
                            display = true,
                        },
                        legend = new ChartJsLegend
                        {
                            display = false,
                        },
                        title = new ChartJsTitle
                        {
                            text = [title, mem],
                            display = true,
                        },
                        shadow = new ChartJsShadow
                        {
                        }

                    }
                }

            });
        }

        /// <summary>
        /// Get a historical chart for the system memory use (the last 24 hours)
        /// </summary>
        /// <returns>Graph data as json (memory use of the server in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetMemHistoryChart()
            => GetHistoryChart(MemUsageHistory, x => x, "Memory use last 24 hours", "Memory use", "%", TimeSpan.FromHours(24), BarMemColor, "HH:mm");


        /// <summary>
        /// Get a short historical chart for the system memory use (the last 3 minutes)
        /// </summary>
        /// <returns>Graph data as json (memory use of the server in %)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetMemHistoryShortChart()
            => GetHistoryChart(MemUsageHistoryShort, x => x, "Memory use last 3 minutes", "Memory use", "%", TimeSpan.FromMinutes(3), BarMemColor, "HH:mm:ss");

        readonly BucketValueHistory<double> MemUsageHistory = new(TimeSpan.FromMinutes(15), TimeSpan.FromHours(24), (a, b) => a + b);
        readonly BucketValueHistory<double> MemUsageHistoryShort = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(3), (a, b) => a + b);


        #endregion//RAM info

        #region Drive info

        SmDriveInfo[] DriveInfos;


        /// <summary>
        /// Information of the server drives
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <returns>Table data, one row per drive of the server</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebMenuTable(null, "DriveInfo", "Drive information", "Information of the server drives", "icons/ssd.svg", -4)]
        [WebApiClientCache(9)]
        [WebApiRequestCache(4)]
        public TableData DriveInfoTable(TableDataRequest r)
            => TableDataTools.Get(r, 10000, DriveInfos.Nullable());


        /// <summary>
        /// Get static server info
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Machine name, operating system, processor count, memory size, time zone and the current time (and a token that can be used to reboot the server)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        public SmServerInfo GetServerInfo(HttpServerRequest context)
        {
            var mi = MemInfo;
            var time = DateTime.UtcNow;
            var ltime = time.ToLocalTime();
            var t = TimeZoneInfo.Local;
            bool isDls = t.IsDaylightSavingTime(ltime);
            return new SmServerInfo
            {
                Machine = Environment.MachineName,
                Os = EnvInfo.OsName,
                OsBase = EnvInfo.OsPlatform,
                DriveCount = DriveInfos?.Length ?? 0,
                ProcessCount = Processes?.Count ?? 0,
                Memory = mi?.Total ?? 0,
                TzName = t.StandardName,
                // Stats
                ProcessorCount = Environment.ProcessorCount,
                Utc = time,
                Time = ltime.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                TzDayName = isDls ? t.DaylightName : t.StandardName,
                RebootToken = SmProcessKillToken.CreateReboot(),
                //  Only admins may unblock users (UnblockUser), and only if the platform supports it
                AdminUser = context.Session.IsValid(Auth.AuthTools.AdminAuth) ? PlatformTools.Current.AdminUserName : null,
            };
        }

        /// <summary>
        /// Get dynamic server stats
        /// </summary>
        /// <returns>The number of processes and the current time of the server (UTC and local, with the name of the time zone)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        public SmServerStats GetServerStats()
        {
            var time = DateTime.UtcNow;
            var ltime = time.ToLocalTime();
            var t = TimeZoneInfo.Local;
            bool isDls = t.IsDaylightSavingTime(ltime);
            return new SmServerStats
            {
                ProcessCount = Processes?.Count ?? 0,
                Utc = time,
                Time = ltime.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                TzDayName = isDls ? t.DaylightName : t.StandardName,
            };
        }


        /// <summary>
        /// Get a chart for a single drive, start at 0 and increase until null is returned
        /// </summary>
        /// <param name="chartIndex">The index of the drive (0 is the first drive, see <see cref="DriveInfoTable"/>)</param>
        /// <returns>Graph data as json, or null if there is no drive with that index</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(9)]
        [WebApiRequestCache(4)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetDriveChart(int chartIndex)
        {
            if (chartIndex < 0)
                return null;
            var t = DriveInfos;
            if (t == null)
                return null;
            if (chartIndex >= t.Length)
                return null;
            var drive = t[chartIndex];

            var f = drive.Free;
            var tot = drive.Total;
            var free = (double)((Decimal)f / GbSize);
            var used = (double)((Decimal)(tot - f) / GbSize);
            var title = drive.Drive.FastEquals(drive.Label) ? drive.Drive : String.Concat(drive.Drive, ' ', drive.Label);
            var mem = String.Concat(drive.Used.ToString("0.00", CultureInfo.InvariantCulture), "% of ",
                (tot / GbSize).ToString("### ### ##0.00", CultureInfo.InvariantCulture).TrimStart() + " GB");

            return ChartJsService.ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 10000,
                Title = title,
                type = "doughnut",
                Precision = 1,
                ValidTypes = ["pie"],
                ValueSuffix = " GB",
                ValueLabel = 1,
                data = new ChartJsData
                {
                    labels = ["Used", "Free" ],
                    datasets = [
                        new ChartJsDataSet
                        {
                            data = [ used, free ],
                            backgroundColor = DoughnutDriveColor,
                            borderWidth = 0,
                        }
                    ]
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        datalabels = new ChartJsDataLabels
                        {
                            display = true,
                        },
                        legend = new ChartJsLegend
                        {
                            display = false,
                        },
                        title = new ChartJsTitle
                        {
                            text = [title, mem],
                            display = true,
                        },
                        shadow = new ChartJsShadow
                        {
                        }

                    }
                }

            });

        }

        /// <summary>
        /// Get a historical chart for a single drive, start at 0 and increase until null is returned
        /// </summary>
        /// <param name="chartIndex">The index of the drive (0 is the first drive, see <see cref="DriveInfoTable"/>)</param>
        /// <returns>Graph data as json (disc use of the last 90 days), or null if there is no history for a drive with that index</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(9)]
        [WebApiRequestCache(4)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetDriveHistoryChart(int chartIndex)
        {
            if (!DriveUsage.TryGetValue(chartIndex, out var h))
                return null;
            return GetHistoryChart(h.Item3, x => x, h.Item1 + " disc use last 90 days", "Disc use", "%", TimeSpan.FromDays(90), BarDriveColor, "MM-dd");
        }


        /// <summary>
        /// Get a short historical chart (the last three days) for a single drive, start at 0 and increase until null is returned
        /// </summary>
        /// <param name="chartIndex">The index of the drive (0 is the first drive, see <see cref="DriveInfoTable"/>)</param>
        /// <returns>Graph data as json (disc use of the last three days), or null if there is no history for a drive with that index</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(9)]
        [WebApiRequestCache(4)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetDriveHistoryShortChart(int chartIndex)
        {
            if (!DriveUsage.TryGetValue(chartIndex, out var h))
                return null;
            return GetHistoryChart(h.Item2, x => x, h.Item1 + " disc use last three days", "Disc use", "%", TimeSpan.FromDays(3), BarDriveColor, "MM-dd HH:mm");
        }


        #endregion //Drive info

        #region Services

        /// <summary>
        /// Chart of how many of the managed services are running (the services the caller may see, see <see cref="GetServices"/>)
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (running versus stopped services)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServicesChart(HttpServerRequest context)
        {
            var d = GetServices(context);
            var running = d.Count(x => x.Status.FastEquals("Running"));
            var total = d.Length;
            var stopped = total - running;
            var title = "Running services";
            var stats = String.Concat(running, " / ", total);
            return ChartJsService.ChartSerialize(new ChartJsConfig
            {
                RefreshRate = 2000,
                Title = title,
                type = "doughnut",
                Precision = 1,
                ValidTypes = ["pie"],
                ValueLabel = 1,
                data = new ChartJsData
                {
                    labels = ["Running", "Stopped"],
                    datasets = [
                        new ChartJsDataSet
                        {
                            data = [ running, stopped ],
                            backgroundColor = DoughnutServiceColor,
                            borderWidth = 0,
                        }
                    ]
                },
                options = new ChartJsOptions
                {
                    plugins = new ChartJsPlugins
                    {
                        datalabels = new ChartJsDataLabels
                        {
                            display = true,
                        },
                        legend = new ChartJsLegend
                        {
                            display = false,
                        },
                        title = new ChartJsTitle
                        {
                            text = [title, stats],
                            display = true,
                        },
                        shadow = new ChartJsShadow
                        {
                        }

                    }
                }

            });
        }

        /// <summary>
        /// Get the current Memory use graph for a managed service (a gauge of the memory the service process uses of the system memory in use)
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json, or null if the memory use of the system isn't known yet</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceMemChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            var mi = MemInfo;
            if (mi == null)
                return null;
            var tot = mi.Total - mi.Free;
            var used = info.Process?.Metrics?.MemUsage ?? 0;
            return GetMemChart(Math.Max(0, tot - used), tot, GetMemUsagePercent(mi, used), serviceName + " memory use", "Allocated");
        }

        /// <summary>
        /// The memory use of a service in percent of the memory in use on the computer (total - free)
        /// </summary>
        /// <param name="mi">The memory of the computer, null if not known yet</param>
        /// <param name="used">The memory use of the service</param>
        /// <returns>The percentage, 0 if the memory of the computer isn't known</returns>
        static double GetMemUsagePercent(SmMemoryInfo mi, long used)
            => mi == null ? 0 : (double)(used * 100M / Math.Max(1M, mi.Total - mi.Free));


        /// <summary>
        /// Get the current Cpu use graph for a managed service
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (a gauge of the CPU use of the service process, 0 if it isn't running)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceCpuChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            return GetCpuChart(info.Process?.Metrics.CpuUsage ?? 0, serviceName + " CPU use");
        }


        /// <summary>
        /// Get a historical Memory use graph (the last 24 hours) for a managed service
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (memory use of the service process in MB)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceMemHistoryChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            return GetHistoryChart(info.Process?.History, x => x.MemUsage, serviceName + " memory use last 24 hours", "Memory use", "MB", TimeSpan.FromHours(24), BarMemColor, "HH:mm", 1.0 / (1024 * 1024), 2);
        }


        /// <summary>
        /// Get a historical Cpu use graph (the last 24 hours) for a managed service
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (CPU use of the service process in %)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceCpuHistoryChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            return GetHistoryChart(info.Process?.History, x => x.CpuUsage, serviceName + " CPU use last 24 hours", "CPU use", "%", TimeSpan.FromHours(24), BarCpuColor, "HH:mm");
        }

        /// <summary>
        /// Get a short historical Memory use graph (the last 3 minutes) for a managed service
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (memory use of the service process in MB)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceMemHistoryShortChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            return GetHistoryChart(info.Process?.HistoryShort, x => x.MemUsage, serviceName + " memory use last 3 minutes", "Memory use", "MB", TimeSpan.FromMinutes(3), BarMemColor, "HH:mm:ss", 1.0 / (1024 * 1024), 2);
        }


        /// <summary>
        /// Get a short historical Cpu use graph (the last 3 minutes) for a managed service
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Graph data as json (CPU use of the service process in %)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRaw(HttpServerTools.JsonMime)]
        public ReadOnlyMemory<Byte> GetServiceCpuHistoryShortChart(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            return GetHistoryChart(info.Process?.HistoryShort, x => x.CpuUsage, serviceName + " CPU use last 3 minutes", "CPU use", "%", TimeSpan.FromMinutes(3), BarCpuColor, "HH:mm:ss");
        }

        static SmFileInfo GetFileInfo(String fullname)
        {
            var fi = new FileInfo(fullname);
            if (!fi.Exists)
                return null;
            return new SmFileInfo
            {
                Name = fi.Name,
                LastModified = fi.LastWriteTimeUtc,
                Size = fi.Length,
            };
        }

        /// <summary>
        /// Get details of a managed service
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiRequestCache(4)]
        public SmServiceDetail GetDetail(String serviceName, HttpServerRequest context)
            => InternalGetDetail(Validate(serviceName, context));

        SmServiceDetail InternalGetDetail(SmServiceInfo info)
        {
            var data = Syncer.GetManagedFolders(info.Service.Name).ToList();
            var discFolder = info.Syncher.DiscFolder;
            var exe = GetServiceExe(info);
            var exeName = exe;
            SmFileInfo[] configs = GetConfigs(discFolder, "*").Select(x => GetFileInfo(Path.Combine(discFolder, x))).OrderByDescending(x => x.LastModified).ToArray();

            SmFileInfo logFile = null;
            if (exeName != null)
            {
                exeName = Path.GetFileName(exeName);
                var baseName = Path.GetFileNameWithoutExtension(exeName);
                logFile = GetFileInfo(Path.Combine(discFolder, baseName + ".log"));
            }
            var masterFolder = Path.GetDirectoryName(discFolder);
            SmFileInfo[] masterConfigs = null;
            if (info.Service.MasterConfig)
                masterConfigs = GetConfigs(masterFolder, "*").Select(x => GetFileInfo(Path.Combine(masterFolder, x))).OrderByDescending(x => x.LastModified).ToArray();
            var detail = new SmServiceDetail(info, data, exeName, logFile, configs, masterConfigs, GetExecutables(info, exe), info.Exe?.Manual ?? false);
            detail.MemUsagePercent = GetMemUsagePercent(MemInfo, detail.MemUsage);
            return detail;
        }

        /// <summary>
        /// Get a list of all services that is managed
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>List of services</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiRequestCache(4)]
        public SmServiceBrief[] GetServices(HttpServerRequest context)
        {
            var session = context.Session;
            var ss = Services;
            var l = Services.Count;
            List<SmServiceInfo> s = new List<SmServiceInfo>(l);
            foreach (var x in ss)
            {
                var i = x.Value;
                if (!session.IsValid(i.Auth))
                    continue;
                s.Add(i);
            }
            return s.Convert(info => new SmServiceBrief(info, Syncer.GetManagedFolders(info.Syncher.Name).ToList()));
        }

        const string AuditGroup = "ServerManager";


        async Task<SmServiceDetail> DoVerb(String serviceName, String verb, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            var res = await RunVerb(info, verb, VerbTimeout).ConfigureAwait(false);
            if (res == -43)
                return null;
            if (res != 0)
                throw new Exception("Failed to " + verb + " service \"" + serviceName + "\", exit code: " + res + (res == 124 ? " (timed out)" : ""));
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            Interlocked.Exchange(ref info.Status, await CheckServiceStatus(info).ConfigureAwait(false));
            return InternalGetDetail(info);
        }

        #region Verbs

        /// <summary>
        /// Restart a managed service
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Restart(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "restart", context);


        /// <summary>
        /// Pause a managed service (no web requests will be allowed)
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Pause(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "pause", context);

        /// <summary>
        /// Continue a managed service (after being paused)
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Continue(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "continue", context);

        /// <summary>
        /// Stop a managed service (will restart when computer start)
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Stop(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "stop", context);

        /// <summary>
        /// Start a managed service (install and start)
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Start(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "start", context);

        /// <summary>
        /// Uninstall a managed service (stop and uninstall)
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<SmServiceDetail> Uninstall(String serviceName, HttpServerRequest context)
            => DoVerb(serviceName, "uninstall", context);


        #endregion//Verbs


        /// <summary>
        /// Kill the service process
        /// </summary>
        /// <param name="serviceName">Name of the managed service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Updated service details</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<SmServiceDetail> Kill(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            var pid = info.Process?.Id ?? 0;
            if (pid == 0)
                throw new Exception("The process isn't running!");
            Process h = Process.GetProcessById((int)pid);
            if (h == null)
                throw new Exception("Couldn't find a process with id " + pid);
            var exe = GetServiceExe(info);
            if (exe == null)
                return null;
            try
            {
                await RunExeVerb(exe, "stop", TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                try
                {
                    h = Process.GetProcessById((int)pid);
                }
                catch
                {
                    h = null;
                }
            }
            catch
            {
            }
            if (h != null)
            {
                Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}Terminating process {serviceName}:{pid} and all child processes");
                h.Kill(true);
            }
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            Interlocked.Exchange(ref info.Status, await CheckServiceStatus(info).ConfigureAwait(false));
            return InternalGetDetail(info);

        }

        /// <summary>
        /// All managed services as a table (administrators also get the action buttons for each service)
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data, one row per managed service that the caller may see</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiRequestCache(4)]
        public TableData ServicesTable(TableDataRequest r, HttpServerRequest context)
        {
            var d = GetServices(context);
            if (!context.Session.IsValid(Auth.AuthTools.AdminAuth))
                return TableDataTools.Get(r, 5000, d);
            return TableDataTools.Get(r, 5000, d.Convert(x => new SmServiceBriefActions(x)));

        }


        #endregion//Services

        #region Storage

        /// <summary>
        /// Returns stats for the folders of the chunked (compressed) storage, the first row is the sum of all folders (if there are more than one)
        /// </summary>
        /// <returns>One entry per chunk storage folder, with the total first</returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]     //  (the same as its table, StorageStatsTable: it was public and showed the storage folders)
        [WebApiClientCache(15)]
        [WebApiRequestCache(14)]
        public async Task<SmChunkFolderStats[]> GetStorageStats()
        {
            var old = DateTime.UtcNow.AddDays(-(RemoveServiceBackupsDays + 30)).ToStartOfDay(12);
            var stats = await ContentDependentChunking.GetFolderStats(false, old).ConfigureAwait(false);
            var l = stats.Length;
            if (l > 1)
            {
                CdcFolderStats sum = null;
                for (int i = 1; i < l; ++i)
                    sum = (sum ?? stats[0]).Merge(stats[i]);
                var n = new CdcFolderStats[l + 1];
                n[0] = sum;
                for (int i = 0; i < l; ++i)
                    n[i + 1] = stats[i];
                stats = n;

            }
            return stats.Convert(x => new SmChunkFolderStats(x));
        }

        /// <summary>
        /// Statistics about the chunked storage
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <returns>Table data, the rows of <see cref="GetStorageStats"/></returns>
        [WebApi]
        [WebApiAuth(Roles.Debug)]
        [WebMenuTable(null, "ChunkStorage", "Chunk storage", "Analysis of the chunk storage", "icons/brick.svg", -3)]
        [WebApiClientCache(14)]
        [WebApiRequestCache(10)]
        public async Task<TableData> StorageStatsTable(TableDataRequest r)
            => TableDataTools.Get(r, 15000, await GetStorageStats().ConfigureAwait(false));

        #endregion//Storage

        #region Version

        SmServiceInfo GetValidatedVersion(out FolderSyncService.ManagedFolderData d, String versionName, HttpServerRequest context)
        {
            var p = versionName.Split(',');
            var serviceName = p[0];
            var uploaded = DateTime.Parse(p[1]).ToUniversalTime();
            var versionFolderName = p[2];
            var info = Validate(serviceName, context);
            var data = Syncer.GetManagedFolders(info.Service.Name).ToList();
            d = null;
            foreach (var x in data)
            {
                if (x.Uploaded != uploaded)
                    continue;
                if (d != null)
                {
                    if (!x.DiscFolder.FastEquals(versionFolderName))
                        continue;
                }
                d = x;
            }
            if (d == null)
            {
                foreach (var x in data)
                {
                    var dt = (x.Uploaded - uploaded).TotalSeconds;
                    if (dt < 0)
                        dt = -dt;
                    if (dt > 1)
                        continue;
                    if (d != null)
                    {
                        if (!x.DiscFolder.FastEquals(versionFolderName))
                            continue;
                    }
                    d = x;
                }
            }
            return info;
        }

        /// <summary>
        /// Get version details
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Details of the version of the managed service</returns>
        /// <exception cref="Exception">The version was not found</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiRequestCache(4)]
        public SmVersionDetail GetVersion(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            return new SmVersionDetail(info, version);
        }


        /// <summary>
        /// Activate a version of a managed service (the version becomes the folder the service runs from)
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the version was activated (failures throw)</returns>
        /// <exception cref="Exception">The version was not found, or it could not be activated</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> VersionActivate(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");

            if (!await Syncer.Activate(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, context).ConfigureAwait(false))
                throw new Exception("Failed to activate \"" + version.DiscFolder + "\"");
            Syncer.GetManagedFolders(info.Syncher.Name);
            Interlocked.Exchange(ref info.Status, await CheckServiceStatus(info).ConfigureAwait(false));
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Touch a version (set last access time to now)
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Compressed file stats or null if not compressed</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<SmCompFileStats> VersionTouch(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            var ret = await Syncer.Touch(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, context).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return ret == null ? null : new SmCompFileStats(ret);
        }

        /// <summary>
        /// Verify a compressed version (looking for missing chunks etc)
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Compressed file stats or null if not compressed</returns>
        [WebApi]
        [WebApiAuth]
        public async Task<SmCompFileStats> VersionVerify(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            var ret = await Syncer.Verify(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, true, context).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return ret == null ? null : new SmCompFileStats(ret);
        }

        /// <summary>
        /// Expand a compressed version to it's individual files
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Compressed file stats or null if not compressed</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<SmCompFileStats> VersionExpand(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            var ret = await Syncer.Expand(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, context).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return ret == null ? null : new SmCompFileStats(ret);
        }


        /// <summary>
        /// Compress a version (store it as chunked, compressed data to save disc space)
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the version was compressed, false if it already was compressed</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> VersionCompress(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            var ret = await Syncer.Compress(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, context).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return ret;
        }

        /// <summary>
        /// Delete a version
        /// </summary>
        /// <param name="versionName">ServiceName,UploadedTime,DiscFolder</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if successful</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> VersionDelete(String versionName, HttpServerRequest context)
        {
            var info = GetValidatedVersion(out var version, versionName, context);
            if (version == null)
                throw new Exception("Version not found!");
            var ret = await Syncer.Remove(new FolderSyncOperation
            {
                Folder = info.Syncher.Name,
                DiscFolder = version.DiscFolder,
            }, context).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return ret;
        }

        #endregion//Version

        #region Configs

        /// <summary>
        /// Use a master config file (copy it into the active version folder)
        /// </summary>
        /// <param name="data">The service name and the name of the config file (a master config file lives in the folder above the active version)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if sucessfully copied</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> UseMasterConfig(SmConfigRequest data, HttpServerRequest context)
        {
            var info = Validate(data.ServiceName, context);
            if (!info.Service.MasterConfig)
                throw new Exception("Service is not configured to have master configs!");
            var sname = data.Config;
            if (!IsValidConfigName(sname))
                throw new Exception("Invalid config name!");
            var bin = info.Syncher.DiscFolder;
            var dname = Path.Combine(bin, sname);
            var p = Path.GetDirectoryName(bin);
            sname = Path.Combine(p, sname);
            if (!File.Exists(sname))
                throw new Exception("The master configuration file does not exist!");
            if (!ServiceHost.BackupConfig(dname, Manager))
                throw new Exception("Failed to backup exsiting file \"" + dname + "\"");
            var ex = await PathExt.TryCopyFileAsync(sname, dname).ConfigureAwait(false);
            if (ex != null)
                throw ex;
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Make a backup config file the active config file (the backup is renamed to the config file name, the config file it replaces is backed up first)
        /// </summary>
        /// <param name="data">The service name, the name of the backup config file and if it's a master config (else a config of the active version)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if sucessfully renamed</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> ActivateConfig(SmConfigRequest data, HttpServerRequest context)
        {
            var info = Validate(data.ServiceName, context);
            var bin = info.Syncher.DiscFolder;
            if (data.IsMaster)
            {
                if (!info.Service.MasterConfig)
                    throw new Exception("Service is not configured to have master configs!");
                bin = Path.GetDirectoryName(bin);
            }
            var sname = data.Config;
            if (!IsValidConfigName(sname))
                throw new Exception("Invalid config name!");
            if (!ServiceHost.IsConfigBackupName(sname, out var dname))
                throw new Exception("Config is not a backup!");
            if (!IsPlainFileName(dname))
                throw new Exception("Invalid config name!");
           
            sname = Path.Combine(bin, sname);
            dname = Path.Combine(bin, dname);
            if (!File.Exists(sname))
                throw new Exception("The configuration file does not exist!");
            if (!ServiceHost.BackupConfig(dname, Manager))
                throw new Exception("Failed to backup exsiting file \"" + dname + "\"");
            var ex = await PathExt.TryMoveFileAsync(sname, dname).ConfigureAwait(false);
            if (ex != null)
                throw ex;
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Delete a config file.
        /// WARNING backup is not guaranteed!
        /// </summary>
        /// <param name="data">The service name, the name of the config file and if it's a master config (else a config of the active version)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was deleted (never false: failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the file no longer exists</exception>
        /// <exception cref="Exception">The file could not be moved to the backup folder, or the backup folder could not be created</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> DeleteConfig(SmConfigRequest data, HttpServerRequest context)
        {
            var info = Validate(data.ServiceName, context);
            var bin = info.Syncher.DiscFolder;
            var masterBin = Path.GetDirectoryName(bin);
            if (data.IsMaster)
            {
                if (!info.Service.MasterConfig)
                    throw new Exception("Service is not configured to have master configs!");
                bin = masterBin;
            }
            var sname = data.Config;
            if (!IsValidConfigName(sname))
                throw new Exception("Invalid config name!");
            sname = Path.Combine(bin, sname);
            if (!File.Exists(sname))
                throw HttpResponseException.Gone("Can't delete the config " + data.Config.ToQuoted() + " of the service " + data.ServiceName.ToQuoted() + ": the file doesn't exist (any more), refresh the list");
            await DeleteFileWithBackup(sname, Path.Combine(masterBin, "bak")).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Delete a log file.
        /// WARNING backup is not guaranteed!
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the log was deleted (never false: failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the service has no log file</exception>
        /// <exception cref="Exception">The log could not be moved to the backup folder, or the backup folder could not be created</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> DeleteLog(String serviceName, HttpServerRequest context)
        {
            var info = Validate(serviceName, context);
            var discFolder = info.Syncher.DiscFolder;
            var exeName = GetServiceExe(info);
            if ((exeName == null))
                throw new Exception("No log found!");
            exeName = Path.GetFileName(exeName);
            var baseName = Path.GetFileNameWithoutExtension(exeName);
            var sname = Path.Combine(discFolder, baseName + ".log");
            var masterBin = Path.GetDirectoryName(discFolder);
            if (!File.Exists(sname))
                throw HttpResponseException.Gone("Can't delete the log of the service " + serviceName.ToQuoted() + ": there is no log file (any more), refresh the list");
            await DeleteFileWithBackup(sname, Path.Combine(masterBin, "bak")).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Update a config file (the existing file is backed up first)
        /// </summary>
        /// <param name="data">The new content, and the url of the config file (ends with "{folder}/{service name}/{config file name}", the folder "Data" is the master config)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if sucessfully saved</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> UpdateConfig(EditSaveTextFile data, HttpServerRequest context)
        {
            var t = data.Url.Split('/');
            var tl = t.Length;
            var serviceName = t[tl - 2];
            bool isMaster = t[tl - 3].FastEquals("Data");
            var sname = t[tl - 1];

            var info = Validate(serviceName, context);
            var bin = info.Syncher.DiscFolder;
            if (isMaster)
            {
                if (!info.Service.MasterConfig)
                    throw new Exception("Service is not configured to have master configs!");
                bin = Path.GetDirectoryName(bin);
            }
            if (!IsValidConfigName(sname))
                throw new Exception("Invalid config name!");
            sname = Path.Combine(bin, sname);
            if (!File.Exists(sname))
                throw new Exception("The configuration file does not exist!");
            if (!ServiceHost.BackupConfig(sname, Manager))
                throw new Exception("Failed to backup exsiting file \"" + sname + "\"");
            await File.WriteAllTextAsync(sname, data.Content).ConfigureAwait(false);
            Syncer.GetManagedFolders(info.Syncher.Name);
            //  Every session: the cached tables of the other users' sessions are stale too (AS7-12)
            context.Server.InvalidateCacheEverywhere();
            return true;
        }

        /// <summary>
        /// Delete a config file.
        /// WARNING no backup is made!
        /// </summary>
        /// <param name="data">The url of the config file (ends with "{folder}/{service name}/{config file name}", the folder "Data" is the master config)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was deleted (never false: failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the file no longer exists</exception>
        /// <exception cref="Exception">The file could not be moved to the backup folder, or the backup folder could not be created</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<bool> DeleteConfigFile(EditFile data, HttpServerRequest context)
        {
            var t = data.Url.Split('/');
            var tl = t.Length;
            var serviceName = t[tl - 2];
            bool isMaster = t[tl - 3].FastEquals("Data");
            var sname = t[tl - 1];
            return DeleteConfig(new SmConfigRequest
            {
                Config = sname,
                ServiceName = serviceName,
                IsMaster = isMaster,
            }, context);
        }



        /// <summary>
        /// Delete a log file.
        /// WARNING backup is not guaranteed!
        /// </summary>
        /// <param name="data">The url of the log file ("..../{service name}/{log file name}", the log of that service is deleted)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was deleted (never false: failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the file no longer exists</exception>
        /// <exception cref="Exception">The file could not be moved to the backup folder, or the backup folder could not be created</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public Task<bool> DeleteLogFile(EditFile data, HttpServerRequest context)
        {
            var t = data.Url.Split('/');
            var tl = t.Length;
            var serviceName = t[tl - 2];
            return DeleteLog(serviceName, context);
        }


        #endregion//Configs

        #region Service management

        readonly AsyncLock ServiceLock = new ();

        /// <summary>
        /// Add a new managed service
        /// </summary>
        /// <param name="service">Service params</param>
        /// <returns>True if sucessfully added</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> AddService(ManagedService service)
        {
            var name = service?.Name?.Trim();
            if (String.IsNullOrEmpty(name))
                throw new Exception("Invalid name! May not be empty or null!");
            if (!PathExt.IsValidFilename(name))
                throw new Exception("Invalid name! May only contain valid file name characters!");
            if (!PathExt.IsValidSubPath(name))
                throw new Exception("Invalid name! May only contain valid folder name characters!");
            service.Name = name;
            using var l = await ServiceLock.Lock().ConfigureAwait(false);
            await InternalAddService(service).ConfigureAwait(false);
            var savedServices = KeyValueStore.AllApp.TryGet<ManagedService[]>(ServerManagerServicesKey);
            savedServices = savedServices.Push(service);
            KeyValueStore.AllApp.Set(ServerManagerServicesKey, savedServices);
            return true;
        }

        /// <summary>
        /// Remove a service from the Service Managers control.
        /// This will NOT stop, uninstall and remove the service from disc,
        /// </summary>
        /// <param name="serviceName">Name of the service</param>
        /// <returns>True when removed (never false: a service that is not managed is a 409 with the reason)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the service is not managed (any more)</exception>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiAudit(AuditGroup)]
        public bool RemoveService(String serviceName)
        {
            using var l = ServiceLock.LockSync();
            if (!InternalRemoveService(serviceName))
                throw HttpResponseException.Gone("The service " + serviceName.ToQuoted() + " is not managed (any more): refresh the list");
            var savedServices = KeyValueStore.AllApp.TryGet<ManagedService[]>(ServerManagerServicesKey);
            if (savedServices == null)
                return true;    //  Removed (it was not saved)
            var i = savedServices.IndexOf(x => x.Name.FastEquals(serviceName));
            if (i < 0)
                return true;    //  Removed (it was not saved)
            savedServices = savedServices.RemoveAt(i);
            KeyValueStore.AllApp.Set(ServerManagerServicesKey, savedServices.Length == 0 ? null : savedServices);
            return true;
        }

        #endregion//Service management

        #region Keys

        /// <summary>
        /// Get a table of all key files found in the key folder
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <returns>Table data, one row per key file</returns>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiRequestCache(4)]
        public TableData KeysTable(TableDataRequest r)
            => TableDataTools.Get(r, 5000, GetKeys());


        /// <summary>
        /// Get a list of all key files found in the key folder
        /// </summary>
        /// <returns>List of key files</returns>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiRequestCache(4)]
        public SmKeyFile[] GetKeys()
        {
            List<SmKeyFile> files = new();
            var f = Folders.KeyFolder;
            if (Directory.Exists(f))
            {
                //  The sizes and times are from the enumeration
                foreach (var fi in new DirectoryInfo(f).GetFiles())
                {
                    try
                    {
                        var n = fi.Name;
                        bool bak = ServiceHost.IsConfigBackupName(n, out var o);
                        files.Add(new SmKeyFile
                        {
                            Name = n,
                            Size = fi.Length,
                            LastModified = fi.LastWriteTimeUtc,
                            Backup = bak
                        });
                    }
                    catch
                    {
                    }
                }
            }
            return files.ToArray();
        }

        #endregion//Keys

        #region IHaveStats

        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            var sys = nameof(ServerManagerService);
            foreach (var x in StatusEx.GetStats(sys, "StatusExs."))
                yield return x;
            foreach (var x in DriveEx.GetStats(sys, "DriveExs."))
                yield return x;
            foreach (var x in StatsExs.GetStats(sys, "StatsExs."))
                yield return x;
            foreach (var x in GetNetworkStats(sys))
                yield return x;
        }

        #endregion//IHaveStats


        /// <summary>
        /// Delete a file and create a .gz backup
        /// </summary>
        /// <param name="sname">The file to delete</param>
        /// <param name="bak">The folder to put the backup in</param>
        /// <returns>Always true (failures throw)</returns>
        /// <exception cref="Exception">The backup folder could not be created, or the file could not be moved to it</exception>
        async Task<bool> DeleteFileWithBackup(String sname, String bak)
        {
            var fi = new FileInfo(sname);
            var bex = await PathExt.EnsureFolderExistAsync(bak).ConfigureAwait(false);
            if (bex != null)
                throw new Exception("Can't delete the file " + fi.Name.ToQuoted() + ": the backup folder " + bak.ToQuoted() + " can't be created (" + bex.Message + ")", bex);
            var dname = ServiceHost.AppendDateAndMakeUnique(bak, fi.Name, fi.LastWriteTime);
            var ex = await PathExt.TryMoveFileAsync(sname, dname).ConfigureAwait(false);
            if (ex != null)
                throw new Exception("Can't delete the file " + fi.Name.ToQuoted() + ": it can't be moved to the backup folder (" + ex.Message + ")", ex);
            if (await PathExt.TryGZipFileAsync(dname, dname + ".gz", CompressionLevel.SmallestSize).ConfigureAwait(false) == null)
                await PathExt.TryDeleteFileAsync(dname).ConfigureAwait(false);
            return true;
        }

        #region IHaveTextFiles

        sealed class InternalTextFile : SmTextFile
        {
            public InternalTextFile(String name, SmTextFile s)
            {
                Name = name;
                CopyFrom(s);
                String p = "";
                if (s.AllowDelete)
                    p += "d=../ServerManager/" + nameof(DeleteTextFile) + "&";
                if (s.AllowEdit)
                    p += "u=../ServerManager/" + nameof(SaveTextFile) + "&";
                if (s.ScrollToEnd)
                    p += "scrollToEnd=true&";
                OpenParams = p;
            }
            public readonly String Name;
            public readonly String OpenParams;
            /// <summary>
            /// The parsed Auth (cached per reference of the requirement string)
            /// </summary>
            public RequiredTokensCache AuthTokens;
        }

        readonly IReadOnlyDictionary<string, InternalTextFile> TextFiles;

        /// <summary>
        /// Information about files on the system
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data, one row per text file the caller is allowed to see</returns>
        [WebApi]
        [WebApiAuth]
        [WebMenuTable(null, "Files", "Files", "Information about files on the system", "icons/organize.svg", -1)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        public TableData TextFilesTable(TableDataRequest r, HttpServerRequest context)
            => Manager.TextFilesTable(r, context, 5000);

        /// <summary>
        /// Delete a text file
        /// </summary>
        /// <param name="file">The name of the file (as listed by <see cref="TextFilesTable"/>)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was deleted (never false: failures throw)</returns>
        /// <exception cref="HttpResponseException">409 with the reason: the file no longer exists; 403 if the caller may not delete it</exception>
        /// <exception cref="Exception">Unknown file, deleting it is not allowed, or it could not be moved to the backup folder</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> DeleteTextFile(EditFile file, HttpServerRequest context)
        {
            if (!TextFiles.TryGetValue(file.Name, out var x))
                throw new Exception("Unknown file!");
            if (!x.AllowDelete)
                throw new Exception("May not delete this file!");
            if (!context.Session.Auth.IsValid(RequiredTokensCache.Get(ref x.AuthTokens, x.Auth)))
                throw new HttpResponseException(403, "You are not allowed to delete this file");
            if (!File.Exists(x.Filename))
                throw HttpResponseException.Gone("Can't delete the file " + file.Name.ToQuoted() + ": it doesn't exist (any more), refresh the list");
            return await DeleteFileWithBackup(x.Filename, Path.Combine(EnvInfo.ExecutableDir, "bak")).ConfigureAwait(false);
        }


        /// <summary>
        /// Save a text file
        /// </summary>
        /// <param name="file">The name of the file (as listed by <see cref="TextFilesTable"/>) and the new content</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was saved (the old file is backed up first)</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit(AuditGroup)]
        public async Task<bool> SaveTextFile(EditSaveTextFile file, HttpServerRequest context)
        {
            if (!TextFiles.TryGetValue(file.Name, out var x))
                throw new Exception("Unknown file!");
            if (!x.AllowEdit)
                throw new Exception("May not save this file!");
            if (!context.Session.Auth.IsValid(RequiredTokensCache.Get(ref x.AuthTokens, x.Auth)))
                throw new HttpResponseException(403, "You are not allowed to save this file");
            await SaveWithBackup(x.Filename, file.Content).ConfigureAwait(false);
            return true;
        }

        async Task SaveWithBackup(String dname, String textData, bool isKey = false)
        {
            if (!File.Exists(dname))
            {
                await File.WriteAllTextAsync(dname, textData).ConfigureAwait(false);
                return;
            }
            var tempName = Path.Combine(Path.GetDirectoryName(dname), String.Concat("Temp", DateTime.UtcNow.Ticks, '_', Path.GetFileName(dname)));
            await File.WriteAllTextAsync(tempName, textData).ConfigureAwait(false);
            try
            {
                await DeleteFileWithBackup(dname, isKey ? BakKeysFolder : BakFolder).ConfigureAwait(false);
            }
            catch
            {
                await PathExt.TryDeleteFileAsync(tempName).ConfigureAwait(false);
                throw;
            }
            await PathExt.TryMoveFileAsync(tempName, dname).ConfigureAwait(false);

        }


        static String GetHostsFile()
        {
            String fn = null;
            var p = PlatformTools.Current.Name;
            if (p.FastEquals("Windows"))
                fn = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Drivers", "etc", "hosts");
            if (p.FastEquals("Linux"))
                fn = "/etc/hosts";
            return fn;

        }

        /// <inheritdoc />
        public IEnumerable<TextFile> GetTextFiles()
        {
            foreach (var x in TextFiles.Values)
            {
                var fn = x.Filename;
                var fi = new FileInfo(fn);
                if (fi.Exists)
                    yield return new TextFile
                    {
                        Auth = x.Auth,
                        AuthTokens = RequiredTokensCache.Get(ref x.AuthTokens, x.Auth),
                        Description = x.Desc,
                        Name = x.Name,
                        Filename = fn,
                        Size = fi.Length,
                        LastUpdate = fi.LastWriteTimeUtc,
                        OpenParams = x.OpenParams,
                    };

            }

        }

        /// <inheritdoc />
        public async Task<ReadOnlyMemory<Byte>> TryReadTextFile(String name)
        {


            if ((name != null) && TextFiles.TryGetValue(name, out var x))
            {
                var fn = x.Filename;
                if ((fn != null) && File.Exists(fn))
                    return await FileExt.TryReadBytesAsync(fn).ConfigureAwait(false);
            }
            //  The hosts file is only available if it's a text file (AllowHosts)
            return null;
        }

        #endregion//IHaveTextFiles

    }


}
