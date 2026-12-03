using CommunityToolkit.HighPerformance;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.FolderSync;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{


    /// <summary>
    /// Server side of folder synchronization: managed folders that clients push new versions to, shared folders that clients pull,
    /// and remote folders that this server keeps in sync from another server (see <see cref="FolderSyncParams"/>).
    /// The json api is used for the checks, the content is transferred with binary POST requests handled by this module:
    /// "FolderSync/{JobId}/{LocalFile}" (a whole file), "FolderSyncCdc/{JobId}/{LocalFile}" (the chunk list of a file),
    /// "FolderSyncCdcChunks/{JobId}/..." (missing chunks) and "FolderSync/GetChunks" (chunk data when pulling).
    /// </summary>
    [WebApiUrl("../FolderSync")]
    [IsMicroService]
    public partial class FolderSyncService : IHttpServerModule, IHttpRequestHandler, IDisposable, IHaveStats, IPerfMonitored, IRunTimeWebApiAuth
    {

        #region Auth

        /// <summary>
        /// The json API's used by sync clients, they get <see cref="FolderSyncParams.ApiAuth"/> (the folder auth is checked by each call)
        /// </summary>
        static readonly String[] SyncApiMethods =
        [
            nameof(CheckManagedFolder), nameof(Activate), nameof(Remove),
            nameof(CheckSharedFolder), nameof(SharedFolderHasChanged), nameof(WaitUntilSharedFolderHasChanged), nameof(GetSharedFileChunks),
        ];

        /// <inheritdoc />
        public IReadOnlyDictionary<String, String> MethodAuths { get; private set; }

        /// <summary>
        /// The parsed <see cref="FolderSyncParams.ApiAuth"/>, the auth of the binary upload and chunk end points
        /// </summary>
        IReadOnlyList<String> ApiAuthTokens;

        /// <summary>
        /// The auth of a folder, <see cref="Roles.ServiceSync"/> if none is given (null)
        /// </summary>
        static String FolderAuth(String auth) => auth ?? Roles.ServiceSync;

        void InitAuth(FolderSyncParams p)
        {
            var a = p.ApiAuth ?? FolderSyncParams.DefaultApiAuth;
            ApiAuthTokens = SysWeaver.Auth.Authorization.GetRequiredTokens(a);
            var m = new Dictionary<String, String>(StringComparer.Ordinal);
            foreach (var x in SyncApiMethods)
                m[x] = a;
            MethodAuths = m.Freeze();
        }

        #endregion//Auth

        #region IHttpRequestHandler

        /// <inheritdoc />
        public HttpServerRequest Redirected { get; set; }

        /// <inheritdoc />
        public int ClientCacheDuration => 0;

        /// <inheritdoc />
        public int RequestCacheDuration => 0;

        /// <inheritdoc />
        public HttpCompressionPriority Compression => null;

        /// <inheritdoc />
        public ICompDecoder Decoder => null;

        /// <summary>
        /// The binary upload and chunk end points need <see cref="FolderSyncParams.ApiAuth"/> (uploads also check the folder auth of the sync job)
        /// </summary>
        public IReadOnlyList<string> Auth => ApiAuthTokens;

        /// <inheritdoc />
        public ValueTask<String> GetCacheKey(HttpServerRequest request) => TaskExt.NullStringValueTask;

        /// <inheritdoc />
        public string GetEtag(out bool useAsync, HttpServerRequest request)
        {
            useAsync = true;
            request.SetResMime(HttpServerTools.JsonMime);
            return null;
        }

        /// <inheritdoc />
        public HttpRequestData Get(HttpServerRequest request)
        {
            throw new NotImplementedException();
        }

        /// <inheritdoc />
        public async ValueTask<HttpRequestData> GetAsync(HttpServerRequest request)
        {
            if (request.HttpMethod != HttpServerMethods.POST)
                return FalseValue;
            var x = request.LocalUrl.Split('/');
            var len = x.Length;
            if (len < 2)
                return FalseValue;
            if (x[1].FastEquals(nameof(GetChunks)))
            {
                if (len != 2)
                    return FalseValue;
                request.SetResMime(MimeTypeMap.Data);
                return new HttpRequestData(await GetChunks(request).ConfigureAwait(false));
            }
            if (len < 3)
                return FalseValue;
            var jobId = x[1];
            var filename = String.Join('/', x, 2, len - 2);
            var u = x[0];
            if (u.FastEquals("FolderSync"))
            {
                var res = await UploadFile(jobId, filename, request).ConfigureAwait(false);
                return res ? TrueValue : FalseValue;
            }
            if (u.FastEquals("FolderSyncCdc"))
            {
                request.SetResMime(MimeTypeMap.Data);
                return new HttpRequestData(await UploadCdcFile(jobId, filename, request).ConfigureAwait(false));
            }

            var res2 = await UploadCdcChunks(jobId, request).ConfigureAwait(false);
            return res2 ? TrueValue : FalseValue;

        }

        static readonly HttpRequestData TrueValue = new (Encoding.UTF8.GetBytes("true"));
        static readonly HttpRequestData FalseValue = new (Encoding.UTF8.GetBytes("false"));

        #endregion//IHttpRequestHandler

        #region IHttpServerModule

        /// <inheritdoc />
        public String[] OnlyForPrefixes { get; init; } =
        [
            "FolderSync/",
            "FolderSyncCdc/",
            "FolderSyncCdcChunks/",
            "FolderSyncCdcPullChunks/",
        ];

        /// <inheritdoc />
        public PerfMonitor PerfMon { get; } = new PerfMonitor(nameof(FolderSyncService));

        /// <inheritdoc />
        public IHttpRequestHandler Handler(HttpServerRequest context)
            => IsApiOrExplore(context.LocalUrl) ? null : this;

        /// <summary>
        /// Check if a local url is an api call or an explore request (handled by the api / explore modules), same as the original:
        /// localUrl.SplitFirst('/', out var r); var f = r.SplitFirst('?').SplitFirst('/'); var l = r.SplitLast('/'); return Apis.Contains(f) || l.FastEquals("explore");
        /// but without allocating any sub strings
        /// </summary>
        /// <param name="localUrl">The local url</param>
        /// <returns>True if it's an api call or an explore request</returns>
        static bool IsApiOrExplore(String localUrl)
        {
            var p = String.IsNullOrEmpty(localUrl) ? -1 : localUrl.IndexOf('/');
            //  No '/' gives a null api name (and no explore)
            if (p < 0)
                return Apis.Contains(null);
            var r = localUrl.AsSpan(p + 1);
            var q = r.IndexOf('?');
            var f = q < 0 ? r : r.Slice(0, q);
            var s = f.IndexOf('/');
            if (s >= 0)
                f = f.Slice(0, s);
            if (ApisLookup.Contains(f))
                return true;
            var ls = r.LastIndexOf('/');
            var l = ls < 0 ? r : r.Slice(ls + 1);
            return l.SequenceEqual("explore");
        }

        static readonly IReadOnlySet<String> Apis = ReadOnlyData.Set(StringComparer.Ordinal,
            nameof(FolderSyncParams.ManagedFolders),
            nameof(FolderSyncParams.SharedFolders),
            nameof(CheckManagedFolder),
            nameof(ManagedFoldersTable),
            nameof(Activate),
            nameof(Remove),
            nameof(GetManagedFolderManifest),
            nameof(CheckSharedFolder),
            nameof(SharedFolderHasChanged),
            nameof(GetSharedFileChunks),
            nameof(SharedFoldersTable),
            nameof(GetFolderVersion),
            nameof(SyncRemoteFolderNow),
            nameof(RemoteFoldersTable),
            nameof(WaitUntilSharedFolderHasChanged),
            ""
            );

        /// <summary>
        /// The <see cref="Apis"/>, looked up using a span (ordinal)
        /// </summary>
        static readonly System.Collections.Frozen.FrozenSet<String>.AlternateLookup<ReadOnlySpan<Char>> ApisLookup = System.Collections.Frozen.FrozenSet.ToFrozenSet(Apis, StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<Char>>();

        #endregion//IHttpServerModule

        /// <summary>
        /// Create the service, the folders in the parameters are added
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">Parameters, null to use the defaults</param>
        public FolderSyncService(ServiceManager manager, FolderSyncParams p)
        {
            p = p ?? new();
            InitAuth(p);
            Manager = manager;
            FileMod = manager.TryGet<FileHttpServerModule>();
            if (FileMod == null)
                manager.AddMessage("No file module available, serving folder will not be possible!", MessageLevels.Warning);
            StaticMod = manager.TryGet<StaticDataHttpServerModule>();
            if (StaticMod == null)
                manager.AddMessage("No static data module available, serving versioned data not possible!", MessageLevels.Warning);
            var httpServer = manager.TryGet<HttpServerBase>();
            HttpServer = httpServer;


            String redirectText = typeof(FolderSyncService).GetManifestResourceText("data.redirect.html");
            RedirectTemplate = new TextTemplate(redirectText, "${", "}");


            foreach (var x in p.ManagedFolders.Nullable())
                AddManagedFolder(x).RunAsync();
            foreach (var x in p.SharedFolders.Nullable())
                AddSharedFolder(x).RunAsync();
            foreach (var x in p.RemoteFolders.Nullable())
                AddRemoteFolder(x).RunAsync();
            if (httpServer != null)
            {
                RemoteOnHttpServerAdd(httpServer);
            }




            manager.OnServiceAdded += OnServiceAdded;
            manager.OnServiceRemoved += OnServiceRemoved;


            TempRemove = TimeSpan.Zero;
            Prune().RunAsync();
            TempRemove = TimeSpan.FromHours(12);
            PruneTask = new PeriodicTask(Prune, 5 * 60 * 1000, true, true, true);
            ScanTask = new PeriodicTask(ScanSharedFolders, 3000, true, true, true);
        }
        readonly TextTemplate RedirectTemplate;

        void OnServiceAdded(object service, ServiceInfo info)
        {
            var httpServer = service as HttpServerBase;
            if (httpServer != null)
            {
                HttpServer = httpServer;
                RemoteOnHttpServerAdd(httpServer);
            }

        }

        void OnServiceRemoved(object service, ServiceInfo info)
        {
            var httpServer = service as HttpServerBase;
            if (httpServer != null)
            {
                RemoteOnHttpServerRemove(httpServer);
                HttpServer = null;
            }
        }

        HttpServerBase HttpServer;


        /// <summary>
        /// Add a managed folder (and a shared folder for it, if pulling is allowed)
        /// </summary>
        /// <param name="x">The folder</param>
        /// <returns>The full path of the folder on disc</returns>
        public async Task<String> AddManagedFolder(FsManagedFolder x)
        {
            var folders = ManagedFolders;
            var path = Path.GetFullPath(PathTemplate.Resolve(x.DiscFolder));
            var name = x.Name;
            path = PathExt.CreateDataFolder(path);
            if (String.IsNullOrEmpty(name))
                name = Path.GetFileName(path);
            var auth = FolderAuth(x.Auth);
            var pullF = x.AllowPull ? new FsSharedFolder
            {
                Name = name,
                DiscFolder = path,
                Auth = x.PullAuth ?? auth,
            } : null;
            var folder = new ManagedFolder(
                name,
                path,
                auth,
                TimeSpan.FromDays(Math.Max(0, x.RemoveBackupsDays)),
                x,
                pullF
                );
            folders.TryAdd(name.FastToLower(), folder);
            var fm = FileMod;
            if (fm != null)
                fm.AddFolder(folder.ModFolder);
            if (pullF != null)
                await AddSharedFolder(pullF).ConfigureAwait(false);
            return path;
        }

        /// <summary>
        /// Remove a managed folder (and its shared folder, if any), nothing is deleted on disc
        /// </summary>
        /// <param name="x">The folder (identified by its name, or the name of its disc folder if it has no name)</param>
        /// <returns>True if the folder was removed, false if it wasn't added</returns>
        public bool RemoveManagedFolder(FsManagedFolder x)
        {
            var path = Path.GetFullPath(PathTemplate.Resolve(x.DiscFolder));
            var name = x.Name;
            path = new DirectoryInfo(path).FullName;
            if (String.IsNullOrEmpty(name))
                name = Path.GetFileName(path);
            if (!ManagedFolders.TryRemove(name.FastToLower(), out var folder))
                return false;
            var pf = folder.PullFolder;
            if (pf != null)
                RemoveSharedFolder(pf);
            var fm = FileMod;
            if (fm != null)
                fm.RemoveFolder(folder.ModFolder);
            return true;
        }

        /// <summary>
        /// Add a shared folder
        /// </summary>
        /// <param name="x">The folder</param>
        /// <returns>The full path of the folder on disc</returns>
        public async Task<String> AddSharedFolder(FsSharedFolder x)
        {
            var folders = SharedFolders;
            var path = Path.GetFullPath(PathTemplate.Resolve(x.DiscFolder));
            var name = x.Name;
            path = PathExt.CreateDataFolder(path);
            if (String.IsNullOrEmpty(name))
                name = Path.GetFileName(path);
            var auth = FolderAuth(x.Auth);
            var folder = new SharedFolder(
                name,
                path,
                auth);
            using (var l = await SystemLock.GetAsync(folder.LockName).ConfigureAwait(false))
                await folder.UpdateFiles().ConfigureAwait(false);
            folders.TryAdd(name.FastToLower(), folder);
            var fm = FileMod;
            if (fm != null)
                fm.AddFolder(folder.ModFolder);
            return path;
        }

        /// <summary>
        /// Remove a shared folder, nothing is deleted on disc
        /// </summary>
        /// <param name="x">The folder (identified by its name, or the name of its disc folder if it has no name)</param>
        /// <returns>True if the folder was removed, false if it wasn't added</returns>
        public bool RemoveSharedFolder(FsSharedFolder x)
        {
            var path = Path.GetFullPath(PathTemplate.Resolve(x.DiscFolder));
            var name = x.Name;
            path = new DirectoryInfo(path).FullName;
            if (String.IsNullOrEmpty(name))
                name = Path.GetFileName(path);
            if (!SharedFolders.TryRemove(name.FastToLower(), out var folder))
                return false;
            var fm = FileMod;
            if (fm != null)
                fm.RemoveFolder(folder.ModFolder);
            return true;
        }



        readonly FileHttpServerModule FileMod;
        readonly StaticDataHttpServerModule StaticMod;
        readonly ServiceManager Manager;

        PeriodicTask PruneTask;
        PeriodicTask ScanTask;

        readonly TimeSpan TempRemove;


        async Task<bool> Prune()
        {
            using var _ = PerfMon.Track(nameof(Prune));
            List<String> toDelete = new List<string>();
            var syncJobs = SyncJobs;
            foreach (var x in syncJobs)
            {
                var s = x.Value;
                if (Interlocked.Read(ref s.FileInProgess) <= 0)
                    if (s.IsOld)
                        toDelete.Add(x.Key);
            }
            foreach (var x in toDelete)
            {
                if (!syncJobs.TryRemove(x, out var job))
                    continue;
                try
                {
                    job.D.Dispose();
                }
                catch
                {
                }
            }

            var tempRemove = TempRemove;
            foreach (var f in ManagedFolders)
            {
                try
                {
                    var d = f.Value;
                    var targetDir = d.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var parentDir = Path.GetDirectoryName(targetDir);
                    var dirName = Path.GetFileName(targetDir);
                    var exp = d.RemoveAfter;
                    var tempStart = dirName + "_Temp";
                    //  The times are from the enumeration, read again for a folder to delete (it may have been used since)
                    foreach (var di in new DirectoryInfo(parentDir).GetDirectories(dirName + "_*", SearchOption.TopDirectoryOnly))
                    {
                        var dir = di.FullName;
                        var isTemp = di.Name.FastStartsWith(tempStart);
                        var maxAge = isTemp ? tempRemove : exp;
                        TimeSpan Age()
                        {
                            var lastTime = di.LastWriteTimeUtc;
                            var acc = di.LastAccessTimeUtc;
                            if (acc > lastTime)
                                lastTime = acc;
                            return DateTime.UtcNow - lastTime;
                        }
                        if (Age() <= maxAge)
                            continue;
                        di.Refresh();
                        if (di.Exists && (Age() > maxAge))
                        {
                            await PathExt.TryDeleteDirectoryAsync(dir, false).ConfigureAwait(false);
                            await PathExt.TryDeleteFileAsync(dir + ContentDependentChunking.DotFileExt).ConfigureAwait(false);
                            await Task.Delay(100).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        //  Perform and schedule compression
            var scheduled = Scheduled;
            while (scheduled.TryDequeue(out var f))
            {
                if (!SystemLock.TryGet("ActLock" + f, out var lck))
                    break;
                using var __ = lck;
                await TryCompressFolderLog(f).ConfigureAwait(false);
            }
            foreach (var f in GetManagedFolders())
            {
                if (f.IsActive)
                    continue;
                if (f.Comp)
                    continue;
                if (f.Folder.Compress)
                    scheduled.Enqueue(f.FullPath);
            }
            await PruneRemoteFolders().ConfigureAwait(false);
            return true;
        }

        async Task<Exception> TryCompressFolderLog(String folder)
        {
            var m = Manager;
            m.AddMessage(MessageLevels.Info, $"{LogPrefix}Compressing: \"{folder}\"");
            using var _ = m.Tab();
            var ex = await TryCompressFolder(folder).ConfigureAwait(false);
            if (ex == null)
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}Compression done!");
            else
                m.AddMessage(MessageLevels.Warning, $"{LogPrefix}Compression of: \"{folder}\" failed!", ex);
            return ex;
        }

        async Task<ValueTuple<Exception, CdcChunkStats>> TryExpandFolderLog(String compact)
        {
            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}Expanding \"{compact}\"");
            try
            {
                var stats = await ContentDependentChunking.Expand(compact).ConfigureAwait(false);
                var ex = await PathExt.TryDeleteFileAsync(compact).ConfigureAwait(false);
                return ValueTuple.Create(ex, stats);
            }
            catch (Exception ex3)
            {
                return ValueTuple.Create(ex3, (CdcChunkStats)null);
            }
        }

        async Task<Exception> TryCompressFolder(String folder)
        { 
            try
            {
                if (!Directory.Exists(folder))
                    return null;
                var comp = folder + ContentDependentChunking.DotFileExt;
                if (File.Exists(comp))
                    return null;
                await ContentDependentChunking.Compact(folder).ConfigureAwait(false);
                var noDel = Path.Combine(folder, "_FolderSync.txt");
                return await PathExt.TryCleanDirectoryAsync(folder, (fn, isFolder) => !fn.FastEquals(isFolder ? folder : noDel)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        readonly ConcurrentDictionary<String, int> IsCompressing = new ConcurrentDictionary<string, int>();
        readonly ConcurrentQueue<String> Scheduled = new ConcurrentQueue<string>();


        /// <inheritdoc />
        public void Dispose()
        {
            Manager.OnServiceRemoved -= OnServiceRemoved;
            Manager.OnServiceAdded -= OnServiceAdded;
            Interlocked.Exchange(ref ScanTask, null)?.Dispose();
            Interlocked.Exchange(ref PruneTask, null)?.Dispose();
            var fm = FileMod;
            if (fm != null)
            {
                foreach (var x in ManagedFolders.Values)
                    fm.RemoveFolder(x.ModFolder);
            }
            foreach (var x in RemoteFolders.Values.Select(x => x.Folder).ToList())
                RemoveRemoteFolder(x);
        }

        readonly ConcurrentDictionary<String, ManagedFolder> ManagedFolders = new (StringComparer.Ordinal);

        readonly ConcurrentDictionary<String, SharedFolder> SharedFolders = new (StringComparer.Ordinal);

        readonly ConcurrentDictionary<String, RemoteFolder> RemoteFolders = new (StringComparer.Ordinal);

        

        readonly ConcurrentDictionary<String, Sync> SyncJobs = new (StringComparer.Ordinal);



        const String LogPrefix = "[FolderSync] ";

        async Task<int> RunCommand(String cmd)
        {
            var m = Manager;
            m.AddMessage(MessageLevels.Info, $"{LogPrefix}Running command: \"{cmd}\":");
            using var _ = m.Tab();
            try
            {
                var exe = SystemHelper.GetCommandAndArgs(out var args, cmd);
                return await ExternalProcess.RunAsync(exe, args, (text, err) =>
                {
                    m.AddMessage(err ? MessageLevels.Warning : MessageLevels.Info, $"{LogPrefix}{text}");
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m.AddMessage(LogPrefix + "Failed to run!", ex, MessageLevels.Warning);
            }
            return -42;
        }


        /// <inheritdoc />
        public IEnumerable<Stats> GetStats()
        {
            const String n = nameof(FolderSyncService);
            foreach (var x in ChunkDataListCache.GetStats(n, "ChunkPullCache."))
                yield return x;
        }

    }

}
