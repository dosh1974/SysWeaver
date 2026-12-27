using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    [WebApiUrl("comfyui/servers")]
    //  The same folder as AiModelsService of SysWeaver.AI (the first declaration is kept), so the "ComfyUI servers" table has its folder without an AI service
    [WebMenuPath(null, "Data/AiModels", "AI models", "The models of the AI services, their features, costs and usage", "icons/brain.svg", 40)]
    public sealed partial class ComfyUiService : IDisposable
    {
        #region Servers

        /// <summary>
        /// The servers, the first one is the one of the connection parameters of <see cref="ComfyUiParams"/>, followed by the <see cref="ComfyUiParams.AdditionalServers"/>
        /// </summary>
        readonly ComfyUiServer[] Servers;

        /// <summary>
        /// Guards the mutable state of all servers (the scheduling of jobs)
        /// </summary>
        readonly Lock ServerSync = new();

        /// <summary>
        /// The most jobs that may be ahead on a server with the models of a workflow before an idle server is used
        /// </summary>
        readonly int MaxAffinityQueue;

        /// <summary>
        /// Checks the status of the servers periodically, null if disabled
        /// </summary>
        PeriodicTask StatusTask;

        /// <summary>
        /// The number of servers (enabled or not)
        /// </summary>
        public int ServerCount => Servers.Length;

        static ComfyUiServer[] CreateServers(ComfyUiParams p, Lock sync, HttpClient httpClient)
        {
            var list = new List<ComfyUiServer>
            {
                new ComfyUiServer(1, p, sync, httpClient)
            };
            var more = p.AdditionalServers;
            if (more != null)
                foreach (var s in more)
                    if (s != null)
                        list.Add(new ComfyUiServer(list.Count + 1, s, sync, null));
            var names = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in list)
                if (!names.Add(s.Name))
                    throw new Exception(String.Concat("Two ComfyUI servers are named ", s.Name.ToQuoted(), ", use ", nameof(ComfyUiServerParams.ServerName), " to give them unique names!"));
            if (!list.Any(x => x.Enabled))
                throw new Exception("At least one ComfyUI server must be enabled!");
            return list.ToArray();
        }

        void StartStatusChecks(int seconds)
        {
            if (seconds <= 0)
                return;
            StatusTask = new PeriodicTask(async stop =>
            {
                await Task.WhenAll(Servers.Select(s => s.CheckStatus(Msg, stop))).ConfigureAwait(false);
                return true;
            }, seconds * 1000, true, true, false);
        }

        /// <summary>
        /// Stops the status checks
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref StatusTask, null)?.Dispose();
        }

        /// <summary>
        /// The server to use for requests that aren't jobs (ex: fetching UI workflows): the first enabled server that is online, else the first enabled one
        /// </summary>
        ComfyUiServer AnyServer
        {
            get
            {
                var servers = Servers;
                lock (ServerSync)
                {
                    var s = servers.FirstOrDefault(x => x.Status == ComfyUiServerStatus.Online)
                        ?? servers.FirstOrDefault(x => x.Status == ComfyUiServerStatus.Unknown)
                        ?? servers.First(x => x.Enabled);
                    return s;
                }
            }
        }

        /// <summary>
        /// How usable a server is (lower is better), servers of the best level are used
        /// </summary>
        static int Usability(ComfyUiServer s) => s.Status switch
        {
            ComfyUiServerStatus.Online => 0,
            ComfyUiServerStatus.Unknown => 1,
            ComfyUiServerStatus.NoConnect => 2,
            _ => 3,
        };

        /// <summary>
        /// Select the server for a job and add the job to it (call <see cref="JobDone"/> when done).
        /// The asked for server is used if it's online (or not checked yet: the job goes to another server if it can't be reached), else:
        /// 1. A server that has the models of the workflow loaded (or has jobs with those models) with at most MaxAffinityQueue jobs ahead (the one with the fewest jobs).
        /// 2. An idle server, the one that was used the longest time ago (it loads the models).
        /// 3. A server that has the models (the one with the fewest jobs).
        /// 4. The server with the fewest jobs (the least recently used if equal).
        /// Only enabled servers of the best usability (online, else not checked yet, else without ComfyUI-Connect, else offline) are considered,
        /// and of those only the ones that run the weights of the models natively (ex: NVFP4), if there are any.
        /// </summary>
        /// <param name="wf">The workflow</param>
        /// <param name="exclude">Servers not to use (ex: they failed to connect), may be null</param>
        /// <param name="serverIndex">The index of the asked for server (1 is the first), 0 (or an invalid index) for none</param>
        /// <returns>The server, null if there is none</returns>
        ComfyUiServer AssignJob(ComfyUiWorkflow wf, List<ComfyUiServer> exclude, int serverIndex)
        {
            var models = wf.Models ?? "";
            var weights = wf.Weights;
            var servers = Servers;
            lock (ServerSync)
            {
                ComfyUiServer best = null;
                if ((serverIndex > 0) && (serverIndex <= servers.Length))
                {
                    var s = servers[serverIndex - 1];
                    if ((s.Status is ComfyUiServerStatus.Online or ComfyUiServerStatus.Unknown) && ((exclude == null) || !exclude.Contains(s)))
                        best = s;
                }
                if ((best == null) && (servers.Length == 1) && (exclude == null))
                    best = servers[0];
                if (best == null)
                {
                    var all = servers.Where(x => x.Enabled && ((exclude == null) || !exclude.Contains(x))).ToList();
                    if (all.Count > 0)
                    {
                        var level = all.Min(Usability);
                        var c = all.Where(x => Usability(x) == level).ToList();
                        var native = c.Where(x => !x.AvoidWeights.Any(w => weights.Contains(w))).ToList();
                        if (native.Count > 0)
                            c = native;
                        //  Without model files any server will do (nothing slow to load)
                        var aff = models.Length == 0 ? [] : c.Where(x => (x.LoadedModels == models) || x.PendingModels.ContainsKey(models)).ToList();
                        best = aff.Where(x => x.Pending <= MaxAffinityQueue).MinBy(x => x.Pending)
                            ?? c.Where(x => x.Pending == 0).MinBy(x => x.LastUsed)
                            ?? aff.MinBy(x => x.Pending)
                            ?? c.OrderBy(x => x.Pending).ThenBy(x => x.LastUsed).First();
                    }
                }
                if (best == null)
                    return null;
                ++best.Pending;
                best.PendingModels.TryGetValue(models, out var n);
                best.PendingModels[models] = n + 1;
                best.LastUsed = Environment.TickCount64;
                return best;
            }
        }

        /// <summary>
        /// A job starts running on its server (it's sent to ComfyUI)
        /// </summary>
        void JobStarted(ComfyUiServer s, ComfyUiWorkflow wf)
        {
            var models = wf.Models ?? "";
            lock (ServerSync)
            {
                ++s.Running;
                if ((s.LoadedModels != null) && (s.LoadedModels != models))
                    ++s.Switches;
                s.LoadedModels = models;
                s.CurrentWorkflow = wf.Name;
                s.LastJobStart = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// A job that was assigned to a server is done
        /// </summary>
        /// <param name="s">The server</param>
        /// <param name="wf">The workflow</param>
        /// <param name="started">True if <see cref="JobStarted"/> was called</param>
        /// <param name="error">The error, null if the job succeeded</param>
        /// <param name="retry">True if the job is sent to another server</param>
        void JobDone(ComfyUiServer s, ComfyUiWorkflow wf, bool started, Exception error, bool retry)
        {
            var models = wf.Models ?? "";
            bool reached = error == null;
            lock (ServerSync)
            {
                --s.Pending;
                if (s.PendingModels.TryGetValue(models, out var n))
                {
                    if (n <= 1)
                        s.PendingModels.Remove(models);
                    else
                        s.PendingModels[models] = n - 1;
                }
                if (started)
                {
                    --s.Running;
                    var now = DateTime.UtcNow;
                    s.LastJobEnd = now;
                    s.BusyTime += now - s.LastJobStart;
                }
                if (retry)
                    ++s.Retried;
                else if (error == null)
                {
                    ++s.Completed;
                    s.ConnectWorks = true;
                    s.LastJobError = null;
                }
                else if (!(error is OperationCanceledException))
                {
                    ++s.Failed;
                    s.LastJobError = error.Message;
                }
                reached = reached && (s.Status != ComfyUiServerStatus.Online);
            }
            //  A job that went through shows that the server (and ComfyUI-Connect) works
            if (reached)
                s.SetStatus(Msg, ComfyUiServerStatus.Online, null);
        }

        #endregion// Servers

        #region Server table


        /// <summary>
        /// Get the current state of the servers
        /// </summary>
        /// <returns>One row per server</returns>
        public IReadOnlyList<ComfyUiServerStats> GetServers()
        {
            var servers = Servers;
            var names = new Dictionary<String, String>(StringComparer.Ordinal);
            foreach (var t in TaskWorkflows)
                if (t.Workflow?.Models != null)
                    names.TryAdd(t.Workflow.Models, t.Name);
            String NameOf(String models) => names.TryGetValue(models, out var n) ? n : (models.Length == 0 ? "(no models)" : models);
            lock (ServerSync)
            {
                return servers.Select(s => new ComfyUiServerStats
                {
                    Busy = s.Running > 0,
                    Index = s.Index,
                    Name = s.Name,
                    Status = s.Status,
                    EndPoint = s.EndPoint.ToString(),
                    CurrentWorkflow = s.CurrentWorkflow ?? "",
                    Pending = s.Pending,
                    Running = s.Running,
                    PendingWorkflows = String.Join(", ", s.PendingModels.Select(x => String.Concat(NameOf(x.Key), " (", x.Value.ToString(), ")"))),
                    ServerRunning = s.QueueRunning,
                    ServerQueue = s.QueuePending,
                    Completed = s.Completed,
                    Failed = s.Failed,
                    Retried = s.Retried,
                    Switches = s.Switches,
                    BusyTime = s.Running > 0 ? s.BusyTime + (DateTime.UtcNow - s.LastJobStart) : s.BusyTime,
                    LastJobStart = s.LastJobStart,
                    LastJobEnd = s.LastJobEnd,
                    LastJobError = s.LastJobError ?? "",
                    Version = s.Version ?? "",
                    Device = s.Device ?? "",
                    AvoidWeights = String.Join(", ", s.AvoidWeights),
                    VramFree = s.VramFree,
                    VramTotal = s.VramTotal,
                    RamFree = s.RamFree,
                    RamTotal = s.RamTotal,
                    Uploaded = s.Uploads.Count(x => x.Value.IsCompletedSuccessfully),
                    LoadedModels = s.LoadedModels?.Replace("|", ", ") ?? "",
                    OneHeavyJob = s.OneHeavyJob,
                    LastError = s.LastError ?? "",
                    LastCheck = s.LastCheck,
                    StatusChanged = s.StatusChanged,
                }).ToArray();
            }
        }

        /// <summary>
        /// The servers that a job can ask for (the enabled ones) by <see cref="ComfyParams.ServerIndex"/>, without their addresses
        /// </summary>
        /// <returns>The servers, by index</returns>
        public ComfyServerInfo[] GetServerInfos()
            => GetServers().Where(x => x.Status != ComfyUiServerStatus.Disabled).Select(x => new ComfyServerInfo
            {
                Index = x.Index,
                //  Without a configured name it's the address, that isn't for every user
                Name = String.Equals(x.Name, new Uri(x.EndPoint).Authority, StringComparison.OrdinalIgnoreCase) ? null : x.Name,
                IsOnline = x.Status is ComfyUiServerStatus.Online or ComfyUiServerStatus.Unknown,
                Jobs = x.Pending,
                LoadedModels = x.LoadedModels,
                AvoidWeights = x.AvoidWeights,
            }).ToArray();

        /// <summary>
        /// The servers for the system prompt of an AI that can ask for one, ex: 1, 2 "Laptop"
        /// </summary>
        /// <returns>The servers, null if there is no choice (less than two)</returns>
        public String DescribeServers()
        {
            var s = GetServerInfos();
            return s.Length < 2 ? null : String.Join(", ", s.Select(x => x.Name == null ? x.Index.ToString() : String.Concat(x.Index.ToString(), " ", x.Name.ToQuoted())));
        }

        /// <summary>
        /// The ComfyUI servers: status, current workflow, pending jobs, statistics, version, device and memory
        /// </summary>
        /// <param name="r">Table request parameters (paging, sorting, filtering)</param>
        /// <returns>A table with one row per server</returns>
        [WebApi]
        [WebApiAuth(Roles.Admin + "," + Roles.Service)]
        [WebMenuTable(null, "Data/AiModels/ComfyUiServers", "ComfyUI servers", "The ComfyUI servers: status, current workflow, pending jobs, statistics and memory", null, 5, Roles.Admin)]
        public TypedTableData<ComfyUiServerStats> GetServers(TableDataRequest r)
            => TableDataTools.GetTyped(r, 5000, GetServers(), "ComfyUI servers");

        #endregion// Server table
    }


    /// <summary>
    /// A ComfyUI server that a job can ask for, see <see cref="ComfyUiService.GetServerInfos"/>
    /// </summary>
    public sealed class ComfyServerInfo
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Index.ToString(), ": ", Name ?? "", IsOnline ? "" : " (not available)");

        /// <summary>
        /// The index of the server (1 is the first), use it as ServerIndex to run a job on the server
        /// </summary>
        public int Index;

        /// <summary>
        /// The configured name, null if it has none
        /// </summary>
        public String Name;

        /// <summary>
        /// True if the server can be used, else a job that asks for it runs on another one
        /// </summary>
        public bool IsOnline;

        /// <summary>
        /// The number of jobs that run or wait on the server
        /// </summary>
        public int Jobs;

        /// <summary>
        /// The model files of the last workflow, a workflow with the same models starts fast. Empty if unknown
        /// </summary>
        public String LoadedModels;

        /// <summary>
        /// Number formats of model weights that the server doesn't run natively (slow), ex: NVFP4. A workflow with these Weights shouldn't ask for the server. Empty if none
        /// </summary>
        public String AvoidWeights;
    }

    /// <summary>
    /// A ComfyUI server, a row of <see cref="ComfyUiService.GetServers(TableDataRequest)"/>
    /// </summary>
    [TableDataPrimaryKey(nameof(Index))]
    [TableDataDefaultOrder(nameof(Index))]
    public sealed class ComfyUiServerStats
    {
        /// <inheritdoc/>
        public override string ToString() => Name;

        /// <summary>
        /// True if a job is running on the server (the row is marked)
        /// </summary>
        [TableDataHide]
        [TableDataMarkRow]
        public bool Busy;

        /// <summary>
        /// The index of the server, 1 is the first server (the end point of the parameters), the others are the additional servers.
        /// Use as <see cref="ComfyParams.ServerIndex"/> to run a job on the server.
        /// </summary>
        [TableDataTitle("#")]
        public int Index;

        /// <summary>
        /// The name of the server
        /// </summary>
        public String Name;

        /// <summary>
        /// The status of the server
        /// </summary>
        public ComfyUiServerStatus Status;

        /// <summary>
        /// The ComfyUI end point
        /// </summary>
        [TableDataUrl("{0}", "+{0}", "Open the ComfyUI page of the server")]
        public String EndPoint;

        /// <summary>
        /// The workflow of the last job that ran (or runs) on the server, empty if unknown (nothing ran yet, the server restarted or the memory was freed)
        /// </summary>
        public String CurrentWorkflow;

        /// <summary>
        /// The jobs of this service that are assigned to the server and haven't completed (waiting or running)
        /// </summary>
        public int Pending;

        /// <summary>
        /// The jobs of this service that run on the server
        /// </summary>
        public int Running;

        /// <summary>
        /// The workflows of the pending jobs (by their models), with the number of jobs
        /// </summary>
        public String PendingWorkflows;

        /// <summary>
        /// The prompts that run on the server (of any client, from the last status check)
        /// </summary>
        public int ServerRunning;

        /// <summary>
        /// The prompts that wait in the queue of the server (of any client, from the last status check)
        /// </summary>
        public int ServerQueue;

        /// <summary>
        /// The number of jobs that completed on the server
        /// </summary>
        public long Completed;

        /// <summary>
        /// The number of jobs that failed on the server
        /// </summary>
        public long Failed;

        /// <summary>
        /// The number of jobs that were sent to another server, since the connection to this one failed
        /// </summary>
        public long Retried;

        /// <summary>
        /// The number of times a job had other models than the job before it (the models had to be loaded)
        /// </summary>
        public long Switches;

        /// <summary>
        /// The total time that jobs have been running on the server
        /// </summary>
        [TableDataDuration]
        public TimeSpan BusyTime;

        /// <summary>
        /// When the last job started (UTC)
        /// </summary>
        public DateTime LastJobStart;

        /// <summary>
        /// When the last job ended (UTC)
        /// </summary>
        public DateTime LastJobEnd;

        /// <summary>
        /// The error of the last job, empty if it succeeded
        /// </summary>
        public String LastJobError;

        /// <summary>
        /// The ComfyUI version
        /// </summary>
        public String Version;

        /// <summary>
        /// The (first) device of the server, ex: "cuda:0 NVIDIA GeForce RTX 4090 : cudaMallocAsync"
        /// </summary>
        public String Device;

        /// <summary>
        /// Number formats of model weights that the server doesn't run natively, ex: NVFP4: workflows with such models go to another server if possible
        /// </summary>
        public String AvoidWeights;

        /// <summary>
        /// The free video memory of the device
        /// </summary>
        [TableDataByteSize]
        public long VramFree;

        /// <summary>
        /// The total video memory of the device
        /// </summary>
        [TableDataByteSize]
        public long VramTotal;

        /// <summary>
        /// The free memory of the server
        /// </summary>
        [TableDataByteSize]
        public long RamFree;

        /// <summary>
        /// The total memory of the server
        /// </summary>
        [TableDataByteSize]
        public long RamTotal;

        /// <summary>
        /// The number of workflows that are uploaded to the server
        /// </summary>
        public int Uploaded;

        /// <summary>
        /// The model files of the last job that ran (or runs) on the server
        /// </summary>
        public String LoadedModels;

        /// <summary>
        /// True if the jobs wait for the other heavy jobs of this machine (only for a server on this machine)
        /// </summary>
        public bool OneHeavyJob;

        /// <summary>
        /// The error (or warning) of the last status check, empty if none
        /// </summary>
        public String LastError;

        /// <summary>
        /// When the status was last checked (UTC)
        /// </summary>
        public DateTime LastCheck;

        /// <summary>
        /// When the status changed (UTC)
        /// </summary>
        public DateTime StatusChanged;
    }

}
