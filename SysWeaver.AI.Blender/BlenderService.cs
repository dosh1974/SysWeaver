using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// Gives AI agents (AI chats and MCP clients) access to Blender, like the Blender plugin of Claude Desktop does with a local Blender:
    /// headless Blender processes are started and kept running, and the tools of this service inspect and change a scene, render it,
    /// export it and execute Python code in it.
    /// <para>
    /// Each AI chat (or MCP / http session) has its own scene, kept as a .blend file between operations, so any Blender process can run any
    /// operation (a process skips loading the scene if it already has it loaded and it's unchanged).
    /// At most <see cref="BlenderParams.MaxConcurrent"/> operations run at the same time (one Blender process each), more are queued,
    /// operations on the same scene are run in order.
    /// </para>
    /// <para>
    /// Files created by an operation (renders, exports, files written by code) are stored in the user storage of the user (<see cref="IUserStorageService"/>)
    /// if available, else in a folder of the app folders that is served by the <see cref="FileHttpServerModule"/> at <see cref="BlenderParams.OutputWebFolder"/>,
    /// where files not accessed for <see cref="BlenderParams.MaxAgeDays"/> days are deleted. The tools return the urls of the files.
    /// </para>
    /// </summary>
    [WebApiUrl("blender")]
    [AiToolPrefix("Blender")]
    public sealed partial class BlenderService : IHaveAiTools, IRunTimeWebApiAuth, IDisposable
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat("Blender: ", BlenderExe.ToQuoted(), ", max concurrent: ", MaxConcurrent);

        /// <summary>
        /// Create the service, Blender processes are started when needed.
        /// </summary>
        /// <param name="manager">The service manager (used to find the user storage and the file http server module)</param>
        /// <param name="p">The parameters, null to use the defaults</param>
        public BlenderService(ServiceManager manager, BlenderParams p = null)
        {
            p = p ?? new BlenderParams();
            Manager = manager;
            BlenderExe = String.IsNullOrEmpty(p.BlenderExe) ? FindBlender() : PathTemplate.Resolve(p.BlenderExe);
            ExtraArgs = p.ExtraArgs ?? [];
            MaxConcurrent = Math.Max(1, p.MaxConcurrent);
            Slots = new SemaphoreSlim(MaxConcurrent, MaxConcurrent);
            OneHeavyJob = p.OneHeavyJob;
            QueueTimeout = TimeSpan.FromSeconds(Math.Max(1, p.QueueTimeoutSeconds));
            OperationTimeout = TimeSpan.FromSeconds(Math.Max(5, p.OperationTimeoutSeconds));
            StartTimeout = TimeSpan.FromSeconds(Math.Max(5, p.StartTimeoutSeconds));
            IdleTimeoutMs = p.IdleTimeoutSeconds <= 0 ? 0 : p.IdleTimeoutSeconds * 1000L;
            MaxUserStorageFileSize = p.MaxUserStorageFileSize;
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                ["*"] = p.Auth,
                [nameof(ExecuteCode)] = p.CodeAuth,
                [nameof(GetStatus)] = p.StatusAuth,
            }.Freeze();
            Script = WriteScript();
            InitFiles(p);
            if (manager != null)
            {
                UserStorage = manager.TryGet<IUserStorageService>();
                manager.OnServiceAdded += Manager_OnServiceAdded;
                manager.OnServiceRemoved += Manager_OnServiceRemoved;
                SetFileModule(manager.TryGet<FileHttpServerModule>());
                if (!File.Exists(BlenderExe) && Path.IsPathRooted(BlenderExe))
                    manager.AddMessage("Blender: the executable " + BlenderExe.ToQuoted() + " doesn't exist, set BlenderExe in the parameters", MessageLevels.Warning);
            }
            IdleTask = new PeriodicTask(StopIdleWorkers, 15000, true, true, true);
            PruneTask = new PeriodicTask(PruneOldFiles, Math.Max(1, p.PruneIntervalMinutes) * 60000, true, true, false);
        }

        /// <summary>
        /// Stop all Blender processes.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref IsDisposed, 1) != 0)
                return;
            var m = Manager;
            if (m != null)
            {
                m.OnServiceAdded -= Manager_OnServiceAdded;
                m.OnServiceRemoved -= Manager_OnServiceRemoved;
            }
            IdleTask.Dispose();
            PruneTask.Dispose();
            SetFileModule(null);
            BlenderWorker[] all;
            lock (Workers)
            {
                all = Workers.ToArray();
                Workers.Clear();
                Idle.Clear();
            }
            foreach (var w in all)
                w.Dispose();
        }

        int IsDisposed;

        readonly ServiceManager Manager;

        /// <summary>
        /// The Blender executable.
        /// </summary>
        public readonly String BlenderExe;

        /// <summary>
        /// The max number of operations that runs at the same time.
        /// </summary>
        public readonly int MaxConcurrent;

        readonly String[] ExtraArgs;
        readonly SemaphoreSlim Slots;

        /// <summary>
        /// Operations wait for the other heavy jobs of this machine
        /// </summary>
        readonly bool OneHeavyJob;
        readonly TimeSpan QueueTimeout;
        readonly TimeSpan OperationTimeout;
        readonly TimeSpan StartTimeout;
        readonly long IdleTimeoutMs;
        readonly PeriodicTask IdleTask;
        readonly PeriodicTask PruneTask;

        /// <summary>
        /// The full path of the worker script.
        /// </summary>
        readonly String Script;

        /// <inheritdoc/>
        public IReadOnlyDictionary<String, String> MethodAuths { get; init; }

        void Manager_OnServiceAdded(Object instance, ServiceInfo info)
        {
            if (instance is IUserStorageService us)
                Interlocked.CompareExchange(ref UserStorage, us, null);
            if (instance is FileHttpServerModule fm)
                SetFileModule(fm, true);
        }

        void Manager_OnServiceRemoved(Object instance, ServiceInfo info)
        {
            if (instance is IUserStorageService us)
                Interlocked.CompareExchange(ref UserStorage, Manager.TryGet<IUserStorageService>(), us);
            if ((instance is FileHttpServerModule fm) && ReferenceEquals(fm, Volatile.Read(ref FileModule)))
                SetFileModule(Manager.TryGet<FileHttpServerModule>());
        }

        #region Blender executable and script

        /// <summary>
        /// Find the Blender executable (the newest installed version on Windows).
        /// </summary>
        static String FindBlender()
        {
            if (OperatingSystem.IsWindows())
            {
                String best = null;
                Version bestVersion = null;
                foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                {
                    if (String.IsNullOrEmpty(pf))
                        continue;
                    var root = Path.Combine(pf, "Blender Foundation");
                    if (!Directory.Exists(root))
                        continue;
                    foreach (var d in Directory.GetDirectories(root))
                    {
                        var exe = Path.Combine(d, "blender.exe");
                        if (!File.Exists(exe))
                            continue;
                        //  Folders are named "Blender 5.3"
                        var n = Path.GetFileName(d);
                        var i = n.LastIndexOf(' ');
                        Version.TryParse(i >= 0 ? n.Substring(i + 1) : n, out var v);
                        v ??= new Version(0, 0);
                        if ((best == null) || (v > bestVersion))
                        {
                            best = exe;
                            bestVersion = v;
                        }
                    }
                }
                return best ?? "blender.exe";
            }
            if (OperatingSystem.IsMacOS())
            {
                const String mac = "/Applications/Blender.app/Contents/MacOS/Blender";
                if (File.Exists(mac))
                    return mac;
            }
            return "blender";
        }

        const String ScriptName = "sw_blender_server.py";

        /// <summary>
        /// Write the embedded worker script to the app folder (if changed), returns the full path.
        /// </summary>
        static String WriteScript()
        {
            var asm = typeof(BlenderService).Assembly;
            Byte[] data;
            using (var s = asm.GetManifestResourceStream("SysWeaver.AI.Blender." + ScriptName))
            {
                if (s == null)
                    throw new Exception("The embedded resource " + ScriptName.ToQuoted() + " is missing");
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                data = ms.ToArray();
            }
            var folder = Path.Combine(Folders.AllAppFolders[0], "BlenderScript");
            PathExt.EnsureFolderExist(folder);
            var fn = Path.Combine(folder, ScriptName);
            if (!File.Exists(fn) || !File.ReadAllBytes(fn).AsSpan().SequenceEqual(data))
                File.WriteAllBytes(fn, data);
            return fn;
        }

        #endregion//Blender executable and script

        #region Workers

        /// <summary>
        /// All Blender processes (running or idle)
        /// </summary>
        readonly List<BlenderWorker> Workers = new List<BlenderWorker>();

        /// <summary>
        /// Idle Blender processes, most recently used last
        /// </summary>
        readonly List<BlenderWorker> Idle = new List<BlenderWorker>();

        int WorkerSeq;
        long ProcessesStarted;
        int Running;
        int Queued;
        long Completed;
        long Failed;

        /// <summary>
        /// Get an idle worker (preferably one that has the scene loaded) or start a new one.
        /// Must only be called while holding a slot (so there are never more than <see cref="MaxConcurrent"/> workers).
        /// </summary>
        async Task<BlenderWorker> GetWorker(String scene)
        {
            List<BlenderWorker> dead = null;
            BlenderWorker w = null;
            lock (Workers)
            {
                var idle = Idle;
                for (int i = idle.Count - 1; i >= 0; --i)
                {
                    var x = idle[i];
                    if (!x.IsAlive)
                    {
                        idle.RemoveAt(i);
                        Workers.Remove(x);
                        (dead ??= new()).Add(x);
                        continue;
                    }
                    if ((w == null) || String.Equals(x.LastScene, scene, StringComparison.Ordinal))
                        w = x;
                }
                if (w != null)
                    idle.Remove(w);
            }
            if (dead != null)
            {
                foreach (var x in dead)
                    x.Dispose();
            }
            if (w != null)
                return w;
            var id = Interlocked.Increment(ref WorkerSeq);
            w = await BlenderWorker.Start(id, BlenderExe, Script, ExtraArgs, StartTimeout).ConfigureAwait(false);
            Interlocked.Increment(ref ProcessesStarted);
            lock (Workers)
                Workers.Add(w);
            Manager?.AddMessage(String.Concat("Blender: started ", w.ToString(), ", Blender ", w.Version), MessageLevels.Debug);
            return w;
        }

        /// <summary>
        /// Return a worker after use (dead workers are removed).
        /// </summary>
        void ReturnWorker(BlenderWorker w)
        {
            var alive = w.IsAlive && (Volatile.Read(ref IsDisposed) == 0);
            lock (Workers)
            {
                if (alive)
                {
                    Idle.Add(w);
                    return;
                }
                Workers.Remove(w);
            }
            w.Dispose();
        }

        /// <summary>
        /// Stop workers that have been idle for too long (periodic task).
        /// </summary>
        bool StopIdleWorkers()
        {
            var timeout = IdleTimeoutMs;
            if (timeout <= 0)
                return true;
            var now = Environment.TickCount64;
            List<BlenderWorker> stop = null;
            lock (Workers)
            {
                var idle = Idle;
                for (int i = idle.Count - 1; i >= 0; --i)
                {
                    var x = idle[i];
                    if (x.IsAlive && ((now - x.LastUsed) < timeout))
                        continue;
                    idle.RemoveAt(i);
                    Workers.Remove(x);
                    (stop ??= new()).Add(x);
                }
            }
            if (stop != null)
            {
                foreach (var x in stop)
                {
                    Manager?.AddMessage(String.Concat("Blender: stopping idle ", x.ToString()), MessageLevels.Debug);
                    x.Dispose();
                }
            }
            return true;
        }

        #endregion//Workers

        #region Scenes

        /// <summary>
        /// The key of the scene id in the tool context / http session properties.
        /// </summary>
        const String ScenePropertyKey = "Blender.Scene";

        static String NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        static bool IsValidId(String id)
        {
            if ((id == null) || (id.Length != 32))
                return false;
            foreach (var c in id)
            {
                if (!(((c >= '0') && (c <= '9')) || ((c >= 'a') && (c <= 'f'))))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Get the id of the scene of a request: one per AI chat session when called as a tool, else one per http session.
        /// </summary>
        static String GetSceneId(HttpServerRequest request)
        {
            if (request.Properties.TryGetValue(OpenAiToolExt.RequestAiToolContext, out var o) && (o is IAiToolContext c))
            {
                if (c.TryGetProperty(ScenePropertyKey, out String cid) && IsValidId(cid))
                    return cid;
                cid = NewId();
                c.SetProperty(ScenePropertyKey, cid);
                return cid;
            }
            var s = request.Session;
            if (s != null)
            {
                if (s.TryGet(ScenePropertyKey, out String sid) && IsValidId(sid))
                    return sid;
                sid = NewId();
                s.Set(ScenePropertyKey, sid);
                return sid;
            }
            return NewId();
        }

        /// <summary>
        /// A lock that serializes the operations on a scene
        /// </summary>
        sealed class SceneLock
        {
            public readonly SemaphoreSlim Sem = new SemaphoreSlim(1, 1);
            public int Refs;
        }

        readonly Dictionary<String, SceneLock> SceneLocks = new Dictionary<String, SceneLock>(StringComparer.Ordinal);

        SceneLock AddSceneRef(String scene)
        {
            lock (SceneLocks)
            {
                if (!SceneLocks.TryGetValue(scene, out var l))
                {
                    l = new SceneLock();
                    SceneLocks[scene] = l;
                }
                ++l.Refs;
                return l;
            }
        }

        void RemoveSceneRef(String scene, SceneLock l)
        {
            lock (SceneLocks)
            {
                if (--l.Refs <= 0)
                    SceneLocks.Remove(scene);
            }
        }

        #endregion//Scenes

        #region Operations

        static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
        };

        /// <summary>
        /// The result of an operation
        /// </summary>
        readonly struct OpResult
        {
            public OpResult(JsonObject response, String[] files)
            {
                Response = response;
                Files = files;
            }

            /// <summary>
            /// The response from the worker
            /// </summary>
            public readonly JsonObject Response;

            /// <summary>
            /// Urls of the created files
            /// </summary>
            public readonly String[] Files;

            /// <summary>
            /// True if the operation succeeded
            /// </summary>
            public bool Ok => Response["ok"]?.GetValue<bool>() ?? false;

            /// <summary>
            /// The error message (if failed)
            /// </summary>
            public String Error => Response["error"]?.ToString() ?? "Unknown error";

            /// <summary>
            /// The result node (if succeeded)
            /// </summary>
            public JsonNode Result => Response["result"];

            /// <summary>
            /// Get the result as a type
            /// </summary>
            public T Get<T>() => Result == null ? default : Result.Deserialize<T>(ReadOptions);

            /// <summary>
            /// Get the result as a type, throws if the operation failed
            /// </summary>
            public T GetOrThrow<T>()
            {
                if (!Ok)
                    throw new Exception("Blender: " + Error);
                return Get<T>();
            }
        }

        /// <summary>
        /// Run an operation on the scene of the request: wait for the scene and a free slot, run the command in a Blender process
        /// and store the created files.
        /// </summary>
        /// <param name="request">The request</param>
        /// <param name="cmd">The command</param>
        /// <param name="p">The command parameters (an object that is converted to JSON), null for none</param>
        /// <returns>The result</returns>
        async Task<OpResult> Run(HttpServerRequest request, String cmd, Object p)
        {
            if (Volatile.Read(ref IsDisposed) != 0)
                throw new ObjectDisposedException(nameof(BlenderService));
            var sceneId = GetSceneId(request);
            var scene = Path.Combine(Folders.SelectFolder(Folders.AllAppFolders, sceneId), SceneFolderName, sceneId + ".blend");
            var opId = NewId();
            var work = Path.Combine(WorkRoot, opId);
            Directory.CreateDirectory(work);
            try
            {
                JsonObject res;
                var sl = AddSceneRef(scene);
                try
                {
                    //  Operations on the same scene runs in order (one at a time), then the operation waits for a free slot
                    Interlocked.Increment(ref Queued);
                    bool haveSlot;
                    IDisposable gate = null;
                    try
                    {
                        await sl.Sem.WaitAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        Interlocked.Decrement(ref Queued);
                        throw;
                    }
                    try
                    {
                        try
                        {
                            var queued = Environment.TickCount64;
                            haveSlot = await Slots.WaitAsync(QueueTimeout).ConfigureAwait(false);
                            if (haveSlot && OneHeavyJob)
                            {
                                //  Then for the other heavy jobs of the machine (with what is left of the time)
                                try
                                {
                                    gate = await HeavyJobGate.Enter(TimeSpan.FromMilliseconds(Math.Max(0, QueueTimeout.TotalMilliseconds - (Environment.TickCount64 - queued)))).ConfigureAwait(false);
                                }
                                finally
                                {
                                    if (gate == null)
                                    {
                                        haveSlot = false;
                                        Slots.Release();
                                    }
                                }
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref Queued);
                        }
                        if (!haveSlot)
                        {
                            Interlocked.Increment(ref Failed);
                            throw new TimeoutException(String.Concat("Blender is busy, the operation waited for more than ", QueueTimeout.TotalSeconds.ToString(), " seconds"));
                        }
                        Interlocked.Increment(ref Running);
                        try
                        {
                            res = await Execute(cmd, scene, work, BlenderWorker.ToJson(p)).ConfigureAwait(false);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref Running);
                            gate?.Dispose();
                            Slots.Release();
                        }
                    }
                    finally
                    {
                        sl.Sem.Release();
                    }
                }
                finally
                {
                    RemoveSceneRef(scene, sl);
                }
                var files = await StoreFiles(request, work, opId).ConfigureAwait(false);
                return new OpResult(res, files);
            }
            finally
            {
                TryDeleteFolder(work);
            }
        }

        /// <summary>
        /// Execute a command in a worker (the caller must hold a slot).
        /// </summary>
        async Task<JsonObject> Execute(String cmd, String scene, String work, JsonNode p)
        {
            BlenderWorker w;
            try
            {
                w = await GetWorker(scene).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Increment(ref Failed);
                throw;
            }
            try
            {
                //  The access time is used to delete old scenes
                TouchAccessTime(scene);
                var res = await w.Call(cmd, scene, work, p, OperationTimeout).ConfigureAwait(false);
                if (res["ok"]?.GetValue<bool>() ?? false)
                    Interlocked.Increment(ref Completed);
                else
                    Interlocked.Increment(ref Failed);
                return res;
            }
            catch
            {
                Interlocked.Increment(ref Failed);
                throw;
            }
            finally
            {
                ReturnWorker(w);
            }
        }

        #endregion//Operations

        /// <summary>
        /// Get the status of the service.
        /// </summary>
        /// <returns>The status</returns>
        [WebApi]
        public BlenderStatus GetStatus()
        {
            int processes;
            lock (Workers)
                processes = Workers.Count;
            return new BlenderStatus
            {
                BlenderExe = BlenderExe,
                MaxConcurrent = MaxConcurrent,
                Processes = processes,
                Running = Volatile.Read(ref Running),
                Queued = Volatile.Read(ref Queued),
                Completed = Interlocked.Read(ref Completed),
                Failed = Interlocked.Read(ref Failed),
                ProcessesStarted = Interlocked.Read(ref ProcessesStarted),
                PrunedFiles = Interlocked.Read(ref PrunedFiles),
                OutputFolders = OutputFolders.ToArray(),
                OutputServed = Volatile.Read(ref FileModule) != null,
                HaveUserStorage = Volatile.Read(ref UserStorage) != null,
            };
        }

    }

}
