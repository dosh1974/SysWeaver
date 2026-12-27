using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;

namespace SysWeaver.AI
{
    /// <summary>
    /// Run ComfyUI workflows using typed inputs and outputs, through the ComfyUI-Connect REST API.
    /// See: https://github.com/Good-Dream-Studio/ComfyUI-Connect
    /// Workflows are loaded from a local folder (API format json files) and uploaded to the server on first use (optional).
    /// </summary>
    public sealed partial class ComfyUiService
    {
        /// <inheritdoc/>
        public override string ToString() => Servers.Length == 1
            ? String.Concat("End point: ", EndPoint.ToString().ToQuoted(), ", Workflow folder: ", WorkflowFolder.ToFilename())
            : String.Concat("End points: ", String.Join(", ", Servers.Select(x => x.EndPoint.ToString().ToQuoted())), ", Workflow folder: ", WorkflowFolder.ToFilename());

        /// <summary>
        /// Create a ComfyUI service with an own http client for its requests (ex: one that sends them through the user's browser,
        /// SysWeaver.BrowserRelay). Not used by the service manager (manifests): create the service in code.
        /// </summary>
        /// <param name="p">The parameters</param>
        /// <param name="httpClient">The http client of the requests to the first server (its time out applies to a workflow run), null for the default.
        /// Additional servers use their own http client</param>
        public ComfyUiService(ComfyUiParams p, HttpClient httpClient)
            : this(httpClient, null, p, null)
        {
        }

        /// <summary>
        /// Create a ComfyUI service
        /// </summary>
        /// <param name="sm">The service manager</param>
        /// <param name="p">The parameters</param>
        /// <param name="msg">Optional message host (if null the service manager is used)</param>
        public ComfyUiService(ServiceManager sm = null, ComfyUiParams p = null, IMessageHost msg = null)
            : this(null, sm, p, msg)
        {
        }

        ComfyUiService(HttpClient httpClient, ServiceManager sm, ComfyUiParams p, IMessageHost msg)
        {
            p = p ?? new ComfyUiParams();
            Msg = msg ?? sm;
            Servers = CreateServers(p, ServerSync, httpClient);
            EndPoint = Servers[0].EndPoint;
            MaxAffinityQueue = Math.Max(0, p.MaxAffinityQueue);
            UploadWorkflows = p.UploadWorkflows;
            var folder = p.WorkflowFolder;
            if (String.IsNullOrEmpty(folder))
                throw new Exception(nameof(p.WorkflowFolder) + " parameter may not be empty!");
            folder = PathTemplate.Resolve(folder);
            folder = EnvInfo.MakeAbsoulte(folder);
            WorkflowFolder = Path.GetFullPath(folder);
            if (!Directory.Exists(WorkflowFolder))
                Msg?.AddMessage(MessageLevels.Warning, $"{MsgPrefix}The workflow folder {WorkflowFolder.ToFilename()} doesn't exist!");
            AnnotateSubgraphInputs = p.AnnotateSubgraphInputs;
            FetchUiWorkflows = p.FetchUiWorkflows;
            var uiFolder = p.UiWorkflowFolder;
            if (!String.IsNullOrEmpty(uiFolder))
                UiWorkflowFolder = Path.GetFullPath(EnvInfo.MakeAbsoulte(PathTemplate.Resolve(uiFolder)));
            //  Workflows for the task methods
            var taskFolders = p.TaskWorkflowFolders;
            if (taskFolders != null)
                foreach (var f in taskFolders)
                    if (!String.IsNullOrWhiteSpace(f))
                        AddWorkflows(f);
            //  Image defaults (IAiImageGenService and IAiImageEditService)
            DefaultImageWidth = p.DefaultImageWidth > 0 ? p.DefaultImageWidth : 1280;
            DefaultImageHeight = p.DefaultImageHeight > 0 ? p.DefaultImageHeight : 720;
            InitDefaultWorkflow(ComfyTaskTypes.TextToImage, p.DefaultTextToImage);
            InitDefaultWorkflow(ComfyTaskTypes.ImagesToImage, p.DefaultImagesToImage);
            if (Servers.Length > 1)
                Msg?.AddMessage(MessageLevels.Debug, $"{MsgPrefix}Using {Servers.Length} servers: {String.Join(", ", Servers.Select(x => x.ToString() + (x.Enabled ? "" : " (disabled)")))}");
            StartStatusChecks(p.StatusCheckSeconds);
        }

        /// <summary>
        /// Set a configured default workflow, if it's not available (yet), the first workflow (in alphabetical order) is used until it is (see GetDefaultWorkflow)
        /// </summary>
        void InitDefaultWorkflow(ComfyTaskTypes type, String name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return;
            name = name.Trim();
            Volatile.Write(ref TaskDefaults[(int)type], name);
            var wf = GetTaskWorkflow(name);
            if ((wf != null) && (wf.Type == type))
                return;
            Msg?.AddMessage(MessageLevels.Warning, $"{MsgPrefix}The default {type} workflow {name.ToQuoted()} isn't available, using {(GetDefaultWorkflow(type)?.ToQuoted() ?? "none")} instead");
        }

        /// <summary>
        /// The width in pixels of an image created using IAiImageGenService.TextToImage or IAiImageEditService.ImageToImage when no width is specified
        /// </summary>
        public readonly int DefaultImageWidth;

        /// <summary>
        /// The height in pixels of an image created using IAiImageGenService.TextToImage or IAiImageEditService.ImageToImage when no height is specified
        /// </summary>
        public readonly int DefaultImageHeight;

        readonly bool AnnotateSubgraphInputs;
        readonly bool FetchUiWorkflows;

        /// <summary>
        /// The full path of the folder where UI format workflows are loaded from (used to annotate subgraph inputs), null if not used
        /// </summary>
        public readonly String UiWorkflowFolder;

        internal const String MsgPrefix = "ComfyUi: ";

        readonly IMessageHost Msg;

        /// <summary>
        /// The authorization header for an api key: a key of the form "user:password" (or "user:hash") is sent as basic auth
        /// (base64 encoded) when the scheme is "Bearer" (the default) or "Basic"; any other key is sent as it is with the scheme.
        /// (A bearer token or an already encoded basic token never contains ':', base64 has no ':')
        /// </summary>
        /// <param name="scheme">The configured scheme, null or empty = "Bearer"</param>
        /// <param name="apiKey">The api key</param>
        /// <returns>The header value</returns>
        internal static AuthenticationHeaderValue MakeAuth(String scheme, String apiKey)
        {
            scheme = String.IsNullOrEmpty(scheme) ? "Bearer" : scheme;
            var basic = String.Equals(scheme, "Basic", StringComparison.OrdinalIgnoreCase);
            if ((basic || String.Equals(scheme, "Bearer", StringComparison.OrdinalIgnoreCase)) && (apiKey.IndexOf(':') > 0))
                return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(apiKey)));
            return new AuthenticationHeaderValue(scheme, apiKey);
        }

        readonly bool UploadWorkflows;

        /// <summary>
        /// The ComfyUI end point of the first server (always ends with a '/')
        /// </summary>
        public readonly Uri EndPoint;

        /// <summary>
        /// The full path of the folder where workflows are loaded from
        /// </summary>
        public readonly String WorkflowFolder;

        #region Run

        /// <summary>
        /// Run a workflow.
        /// The public properties and fields of T are mapped to the workflow inputs (case insensitive, ignoring non letters or digits):
        ///   "TagInput" (or "Tag_Input" etc) maps to the input "input" of the node(s) annotated with "$tag".
        ///   "Tag" maps to the input of the "$tag" node(s) if the tag only has one input (subgraph inputs are annotated like this).
        ///   A bool named "Tag" maps to the node(s) annotated with "$tag" or "#tag", false will bypass the node(s).
        ///   "Input" maps to the input "input" if it's unique among all tags.
        ///   Use [ComfyUiName("tag.input")] or [ComfyUiName("tag")] to map explicitly, [ComfyUiIgnore] to ignore.
        ///   Null values are not sent (the workflow default is used).
        ///   byte[], ComfyUiFile and Uri values are sent as files (ex: for a "Load Image" node).
        /// The public settable properties and fields of R are mapped to the outputs (nodes annotated with "#tag").
        ///   Supported types are: byte[] (first result), byte[][] / List&lt;byte[]&gt; (all results), String / String[] / List&lt;String&gt; (base64 encoded).
        /// Mapping warnings are reported (once) to the message host.
        /// </summary>
        /// <typeparam name="T">The input type</typeparam>
        /// <typeparam name="R">The output type</typeparam>
        /// <param name="p">The input values, may be null</param>
        /// <param name="workflowName">The name of the workflow (base filename, the ".json" extension is added)</param>
        /// <param name="cancel">Optional cancellation token</param>
        /// <param name="serverIndex">The server to use: 1 is the first server, 2 the second etc. 0, or a server that doesn't exist or isn't online: the service selects a server</param>
        /// <returns>The output values</returns>
        public Task<R> RunWorkflow<T, R>(T p, String workflowName, CancellationToken cancel = default, int serverIndex = 0) where R : new()
        {
            if (Workflows.TryGetValue(workflowName, out var wt) && wt.IsCompletedSuccessfully)
                return WorkflowCache<T, R>.Get(wt.Result, Msg)(p, new ComfyUiRunContext(this, cancel, serverIndex));
            return RunWorkflowLoad<T, R>(p, workflowName, cancel, serverIndex);
        }

        async Task<R> RunWorkflowLoad<T, R>(T p, String workflowName, CancellationToken cancel, int serverIndex) where R : new()
        {
            var wf = await GetWorkflow(workflowName).ConfigureAwait(false);
            return await WorkflowCache<T, R>.Get(wf, Msg)(p, new ComfyUiRunContext(this, cancel, serverIndex)).ConfigureAwait(false);
        }

        /// <summary>
        /// Called by the compiled workflow delegates
        /// </summary>
        internal async Task<R> Execute<T, R>(CancellationToken cancel, int serverIndex, ComfyUiWorkflow wf, T p, Action<T, Utf8JsonWriter> write, Func<JsonElement, R> read)
            => (await ExecuteCore(cancel, wf, p, write, read, UploadWorkflows, serverIndex).ConfigureAwait(false)).Result;

        /// <summary>
        /// Run a workflow on one of the servers (see <see cref="AssignJob"/>).
        /// If the connection to the server fails (the request never reached ComfyUI), the server is marked as offline and the job is sent to another server (if any).
        /// </summary>
        /// <param name="cancel">Cancellation token</param>
        /// <param name="wf">The workflow</param>
        /// <param name="p">The input</param>
        /// <param name="write">Writes the input values (tag objects)</param>
        /// <param name="read">Reads the output from the "result" object</param>
        /// <param name="upload">If true the workflow is uploaded (once per version and server)</param>
        /// <param name="serverIndex">The index of the asked for server (1 is the first), 0 for none</param>
        /// <returns>The output and the server that ran the workflow</returns>
        internal async Task<(R Result, ComfyUiServer Server)> ExecuteCore<T, R>(CancellationToken cancel, ComfyUiWorkflow wf, T p, Action<T, Utf8JsonWriter> write, Func<JsonElement, R> read, bool upload, int serverIndex)
        {
            List<ComfyUiServer> failed = null;
            Exception lastError = null;
            for (; ; )
            {
                cancel.ThrowIfCancellationRequested();
                var server = AssignJob(wf, failed, serverIndex);
                if (server == null)
                {
                    if (lastError != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(lastError);
                    throw new Exception(String.Concat(MsgPrefix, "No ComfyUI server is available to run workflow ", wf.Name.ToQuoted(), "!"));
                }
                bool started = false;
                Exception error = null;
                bool retry = false;
                try
                {
                    if (upload)
                        await EnsureUploaded(server, wf).ConfigureAwait(false);
                    var buf = new ArrayBufferWriter<byte>(4096);
                    using (var w = new Utf8JsonWriter(buf))
                    {
                        w.WriteStartObject();
                        write(p, w);
                        var token = server.ComfyUiToken;
                        if (token != null)
                            w.WriteString("_token", token);
                        w.WriteEndObject();
                    }
                    using var req = server.NewRequest(HttpMethod.Post, "api/connect/workflows/" + Uri.EscapeDataString(wf.Name));
                    req.Content = new ReadOnlyMemoryContent(buf.WrittenMemory);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    using var turn = await server.Turns.Enter(wf.Models, cancel).ConfigureAwait(false);
                    using var gate = server.OneHeavyJob ? await HeavyJobGate.Enter(null, cancel).ConfigureAwait(false) : null;
                    JobStarted(server, wf);
                    started = true;
                    using var doc = await server.Send(req, wf.Name, cancel).ConfigureAwait(false);
                    if (!doc.RootElement.TryGetProperty("result", out var result) || (result.ValueKind != JsonValueKind.Object))
                        throw new Exception(String.Concat(MsgPrefix, "Workflow ", wf.Name.ToQuoted(), " returned no result!"));
                    return (read(result), server);
                }
                catch (Exception ex) when (ComfyUiServer.IsConnectionFailure(ex) && !cancel.IsCancellationRequested)
                {
                    error = ex;
                    lastError = ex;
                    server.SetStatus(Msg, ComfyUiServerStatus.Offline, ex.Message);
                    (failed ??= []).Add(server);
                    retry = Servers.Any(x => x.Enabled && !failed.Contains(x));
                    if (retry)
                        Msg?.AddMessage(MessageLevels.Warning, $"{server.MsgPrefix}Failed to connect, running workflow {wf.Name.ToQuoted()} on another server: {ex.Message}");
                    else
                        throw;
                }
                catch (Exception ex)
                {
                    error = ex;
                    throw;
                }
                finally
                {
                    JobDone(server, wf, started, error, retry);
                }
            }
        }

        /// <summary>
        /// Let ComfyUI drop the models it holds (tens of GB of RAM and VRAM): after a series of workflows, when something else needs the memory.
        /// The next workflow loads its models again. Done on all enabled servers, a server on this machine waits for the other heavy jobs of the machine.
        /// </summary>
        /// <param name="cancel">Cancellation token</param>
        /// <returns>False if a server didn't do it</returns>
        public async Task<bool> FreeMemory(CancellationToken cancel = default)
        {
            var res = await Task.WhenAll(Servers.Where(x => x.Enabled).Select(s => FreeMemory(s, cancel))).ConfigureAwait(false);
            return res.All(x => x);
        }

        async Task<bool> FreeMemory(ComfyUiServer s, CancellationToken cancel)
        {
            try
            {
                using var req = s.NewRequest(HttpMethod.Post, "free");
                req.Content = new StringContent("{\"unload_models\":true,\"free_memory\":true}", Encoding.UTF8, "application/json");
                using var gate = s.OneHeavyJob ? await HeavyJobGate.Enter(null, cancel).ConfigureAwait(false) : null;
                using var resp = await s.Http.SendAsync(req, cancel).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return false;
                lock (ServerSync)
                {
                    //  Unless a job started meanwhile
                    if (s.Running == 0)
                    {
                        s.LoadedModels = null;
                        s.CurrentWorkflow = null;
                    }
                }
                return true;
            }
            catch (Exception ex) when (ComfyUiServer.IsConnectionFailure(ex))
            {
                s.SetStatus(Msg, ComfyUiServerStatus.Offline, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Get a file saved by a run from the ComfyUI server (used for outputs that ComfyUI-Connect doesn't return, ex: 3D models).
        /// The recent history ("/history") is searched for an output file whose name (with the sub folder) starts with the prefix, the file is downloaded using "/view".
        /// </summary>
        /// <param name="server">The server that ran the workflow</param>
        /// <param name="prefix">The unique file name prefix that the run used, ex: "3d/sw_0f1e2d.."</param>
        /// <param name="cancel">Cancellation token</param>
        /// <returns>The file data, null if not found</returns>
        internal async Task<byte[]> GetSavedOutput(ComfyUiServer server, String prefix, CancellationToken cancel)
        {
            //  The run just completed, so it's among the latest items (more are searched if other runs completed in between)
            foreach (var max in (int[])[16, 256])
            {
                using var req = server.NewRequest(HttpMethod.Get, "history?max_items=" + max.ToString());
                using var resp = await server.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                var json = await resp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception(String.Concat(MsgPrefix, "Getting the history failed with status ", ((int)resp.StatusCode).ToString(), " (", resp.ReasonPhrase, "): ", Encoding.UTF8.GetString(json, 0, Math.Min(json.Length, 2048))));
                var f = FindSavedFile(json, prefix);
                if (f == null)
                    continue;
                var (fileName, subFolder, type) = f.Value;
                var url = String.Concat("view?filename=", Uri.EscapeDataString(fileName), "&subfolder=", Uri.EscapeDataString(subFolder), "&type=", Uri.EscapeDataString(type));
                using var vreq = server.NewRequest(HttpMethod.Get, url);
                using var vresp = await server.Http.SendAsync(vreq, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
                var data = await vresp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
                if (!vresp.IsSuccessStatusCode)
                    throw new Exception(String.Concat(MsgPrefix, "Downloading ", fileName.ToQuoted(), " failed with status ", ((int)vresp.StatusCode).ToString(), " (", vresp.ReasonPhrase, ")"));
                Msg?.AddMessage(MessageLevels.Debug, $"{server.MsgPrefix}Got {fileName.ToQuoted()} ({data.Length} bytes) from the ComfyUI history");
                return data;
            }
            return null;
        }

        /// <summary>
        /// Find an output file in a ComfyUI history response, ex: { "[prompt id]": { "outputs": { "[node id]": { "3d": [ { "filename": "sw_0f1e_00001.glb", "subfolder": "3d", "type": "output" } ] } } } }
        /// </summary>
        /// <param name="history">The history json</param>
        /// <param name="prefix">The file name prefix (with the sub folder, using '/'), ex: "3d/sw_0f1e"</param>
        /// <returns>The file name, sub folder and type (to use with "/view"), null if not found</returns>
        internal static (String FileName, String SubFolder, String Type)? FindSavedFile(byte[] history, String prefix)
        {
            using var doc = JsonDocument.Parse(history);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var item in doc.RootElement.EnumerateObject())
            {
                if ((item.Value.ValueKind != JsonValueKind.Object) || !item.Value.TryGetProperty("outputs", out var outputs) || (outputs.ValueKind != JsonValueKind.Object))
                    continue;
                foreach (var node in outputs.EnumerateObject())
                {
                    if (node.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var kind in node.Value.EnumerateObject())
                    {
                        if (kind.Value.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var f in kind.Value.EnumerateArray())
                        {
                            if ((f.ValueKind != JsonValueKind.Object) || !f.TryGetProperty("filename", out var fn) || (fn.ValueKind != JsonValueKind.String))
                                continue;
                            var fileName = fn.GetString();
                            var sub = f.TryGetProperty("subfolder", out var sf) && (sf.ValueKind == JsonValueKind.String) ? sf.GetString() : "";
                            var full = sub.Length > 0 ? String.Concat(sub.Replace('\\', '/').TrimEnd('/'), "/", fileName) : fileName;
                            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                continue;
                            var type = f.TryGetProperty("type", out var tp) && (tp.ValueKind == JsonValueKind.String) ? tp.GetString() : "output";
                            return (fileName, sub, type);
                        }
                    }
                }
            }
            return null;
        }

        #endregion//Run

        #region Workflows

        readonly ConcurrentDictionary<String, Task<ComfyUiWorkflow>> Workflows = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Get a workflow (loaded from disc on first use and cached).
        /// If AnnotateSubgraphInputs is enabled, the UI format workflow is loaded (or fetched from the server) to annotate the subgraph inputs.
        /// </summary>
        /// <param name="name">The name of the workflow (base filename, the ".json" extension is added)</param>
        /// <returns>The workflow</returns>
        public Task<ComfyUiWorkflow> GetWorkflow(String name)
        {
            var w = Workflows;
            if (w.TryGetValue(name, out var t) && !(t.IsFaulted || t.IsCanceled))
                return t;
            if (String.IsNullOrWhiteSpace(name) || (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) || name.Contains(".."))
                throw new ArgumentException("Invalid workflow name " + name.ToQuoted() + "!", nameof(name));
            lock (w)
            {
                if (w.TryGetValue(name, out t) && !(t.IsFaulted || t.IsCanceled))
                    return t;
                t = LoadWorkflow(name);
                w[name] = t;
                //  A failed load (ex: an unknown name) is not kept: every made up name would stay in the dictionary
                t.ContinueWith(static (x, s) =>
                {
                    var (d, n) = ((System.Collections.Concurrent.ConcurrentDictionary<String, Task<ComfyUiWorkflow>>, String))s;
                    d.TryRemove(new KeyValuePair<String, Task<ComfyUiWorkflow>>(n, x));
                }, (w, name), CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return t;
            }
        }

        async Task<ComfyUiWorkflow> LoadWorkflow(String name)
        {
            //  Use the casing of the file name (the server is case sensitive)
            var fileName = Path.Combine(WorkflowFolder, name + ".json");
            if (Directory.Exists(WorkflowFolder))
                fileName = Directory.EnumerateFiles(WorkflowFolder, "*.json").FirstOrDefault(x => String.Equals(Path.GetFileNameWithoutExtension(x), name, StringComparison.OrdinalIgnoreCase)) ?? fileName;
            name = Path.GetFileNameWithoutExtension(fileName);
            byte[] ui = null;
            if (AnnotateSubgraphInputs)
                ui = await GetUiWorkflow(name).ConfigureAwait(false);
            return ComfyUiWorkflow.Load(name, fileName, ui, Msg);
        }

        /// <summary>
        /// Get the UI format version of a workflow, from the UiWorkflowFolder or the ComfyUI server
        /// </summary>
        /// <param name="name">The name of the workflow</param>
        /// <returns>The UI workflow json or null if not found</returns>
        async Task<byte[]> GetUiWorkflow(String name)
        {
            var folder = UiWorkflowFolder;
            if ((folder != null) && Directory.Exists(folder))
            {
                var fn = Directory.EnumerateFiles(folder, "*.json").FirstOrDefault(x => String.Equals(Path.GetFileNameWithoutExtension(x), name, StringComparison.OrdinalIgnoreCase));
                if (fn != null)
                {
                    Msg?.AddMessage(MessageLevels.Debug, $"{MsgPrefix}Using UI workflow {fn.ToFilename()} to annotate subgraph inputs of {name.ToQuoted()}");
                    return await File.ReadAllBytesAsync(fn).ConfigureAwait(false);
                }
            }
            if (!FetchUiWorkflows)
            {
                Msg?.AddMessage(MessageLevels.Debug, $"{MsgPrefix}No UI workflow found for {name.ToQuoted()}, subgraph inputs are not annotated");
                return null;
            }
            //  The user's saved workflows, ex: "/api/userdata/workflows%2Fmy_workflow.json"
            var server = AnyServer;
            using var req = server.NewRequest(HttpMethod.Get, "api/userdata/" + Uri.EscapeDataString("workflows/" + name + ".json"));
            using var resp = await server.Http.SendAsync(req).ConfigureAwait(false);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                Msg?.AddMessage(MessageLevels.Debug, $"{server.MsgPrefix}No UI workflow named {name.ToQuoted()} found on the server, subgraph inputs are not annotated");
                return null;
            }
            if (!resp.IsSuccessStatusCode)
                throw new Exception(String.Concat(MsgPrefix, "Failed to fetch UI workflow ", name.ToQuoted(), ", status ", ((int)resp.StatusCode).ToString(), " (", resp.ReasonPhrase, ")"));
            var data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            //  Make sure that it's a UI workflow
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (!ComfyUiWorkflow.IsUiFormat(doc.RootElement))
                    return null;
            }
            catch (JsonException)
            {
                return null;
            }
            Msg?.AddMessage(MessageLevels.Debug, $"{server.MsgPrefix}Using UI workflow {name.ToQuoted()} from the server to annotate subgraph inputs");
            return data;
        }

        /// <summary>
        /// Get the names of all workflows in the workflow folder
        /// </summary>
        /// <returns>The workflow names</returns>
        public IReadOnlyList<String> GetWorkflowNames()
        {
            if (!Directory.Exists(WorkflowFolder))
                return [];
            return Directory.GetFiles(WorkflowFolder, "*.json").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        /// <summary>
        /// Clear the loaded workflows, so that they are re-loaded (and uploaded) on next use.
        /// Use if the workflow files have changed.
        /// </summary>
        public void ReloadWorkflows()
        {
            Workflows.Clear();
            foreach (var s in Servers)
                s.Uploads.Clear();
        }

        Task EnsureUploaded(ComfyUiServer server, ComfyUiWorkflow wf)
        {
            var u = server.Uploads;
            var key = wf.CacheKey;
            if (u.TryGetValue(key, out var t) && !(t.IsFaulted || t.IsCanceled))
                return t;
            lock (u)
            {
                if (u.TryGetValue(key, out t) && !(t.IsFaulted || t.IsCanceled))
                    return t;
                t = UploadWorkflow(server, wf);
                u[key] = t;
                return t;
            }
        }

        /// <summary>
        /// Upload (save) a workflow to the ComfyUI-Connect server of all enabled servers
        /// </summary>
        /// <param name="name">The name of the workflow (base filename, the ".json" extension is added)</param>
        /// <param name="cancel">Optional cancellation token</param>
        /// <returns></returns>
        public async Task UploadWorkflow(String name, CancellationToken cancel = default)
        {
            var wf = await GetWorkflow(name).ConfigureAwait(false);
            await Task.WhenAll(Servers.Where(x => x.Enabled).Select(s => UploadWorkflow(s, wf, cancel))).ConfigureAwait(false);
        }

        async Task UploadWorkflow(ComfyUiServer server, ComfyUiWorkflow wf, CancellationToken cancel = default)
        {
            var buf = new ArrayBufferWriter<byte>(wf.Json.Length + 256);
            using (var w = new Utf8JsonWriter(buf))
            {
                w.WriteStartObject();
                w.WriteString("name", wf.Name);
                w.WritePropertyName("workflow");
                w.WriteRawValue(wf.Json, true);
                w.WriteEndObject();
            }
            using var req = server.NewRequest(HttpMethod.Put, "api/connect/workflows");
            req.Content = new ReadOnlyMemoryContent(buf.WrittenMemory);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var doc = await server.Send(req, wf.Name, cancel).ConfigureAwait(false);
            Msg?.AddMessage(MessageLevels.Debug, $"{server.MsgPrefix}Uploaded workflow {wf.Name.ToQuoted()} from {wf.FileName.ToFilename()}");
        }

        #endregion//Workflows
    }
}
