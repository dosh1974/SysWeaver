using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// The status of a ComfyUI server
    /// </summary>
    public enum ComfyUiServerStatus
    {
        /// <summary>
        /// Not checked yet
        /// </summary>
        Unknown,
        /// <summary>
        /// The server answers and has ComfyUI-Connect
        /// </summary>
        Online,
        /// <summary>
        /// The server answers but ComfyUI-Connect isn't installed (or failed to import, ex: a missing python package), workflows can't run
        /// </summary>
        NoConnect,
        /// <summary>
        /// The server doesn't answer
        /// </summary>
        Offline,
        /// <summary>
        /// The server is disabled in the configuration
        /// </summary>
        Disabled,
    }

    /// <summary>
    /// One ComfyUI server (connection) of a <see cref="ComfyUiService"/>: the http client, auth, uploaded workflows, the turns of its jobs, its status and statistics.
    /// The mutable state is guarded by the service's lock (<see cref="Sync"/>).
    /// </summary>
    sealed class ComfyUiServer
    {
        /// <inheritdoc/>
        public override string ToString() => String.Concat(Name.ToQuoted(), " (", EndPoint.ToString(), ")");

        public ComfyUiServer(int index, ComfyUiServerParams p, Lock sync, HttpClient http)
        {
            Index = index;
            Sync = sync;
            var ep = p.EndPoint;
            if (String.IsNullOrEmpty(ep))
                throw new Exception(nameof(p.EndPoint) + " parameter may not be empty (server " + index + ")!");
            if (!ep.EndsWith('/'))
                ep += '/';
            EndPoint = new Uri(ep, UriKind.Absolute);
            Name = String.IsNullOrWhiteSpace(p.ServerName) ? EndPoint.Authority : p.ServerName.Trim();
            Enabled = p.Enabled;
            ConfiguredAvoid = p.AvoidWeights?.Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim().ToUpperInvariant()).ToArray();
            OneHeavyJob = p.OneHeavyJob && EndPoint.IsLoopback;
            var apiKey = p.GetApiKey(false);
            if (!String.IsNullOrEmpty(apiKey))
                Auth = ComfyUiService.MakeAuth(p.AuthScheme, apiKey);
            ComfyUiToken = String.IsNullOrEmpty(p.ComfyUiToken) ? null : SealedValue.UnsealText(p.ComfyUiToken);
            Http = http ?? WebTools.GetHttpClient(Math.Max(5, p.NetworkTimeoutSeconds));
            Status = Enabled ? ComfyUiServerStatus.Unknown : ComfyUiServerStatus.Disabled;
            StatusChanged = DateTime.UtcNow;
        }

        /// <summary>
        /// The index of the server (1 = the first server)
        /// </summary>
        public readonly int Index;

        /// <summary>
        /// The name of the server (configured, or the host and port)
        /// </summary>
        public readonly String Name;

        /// <summary>
        /// The ComfyUI end point (always ends with a '/')
        /// </summary>
        public readonly Uri EndPoint;

        public readonly bool Enabled;

        /// <summary>
        /// The configured weight formats to avoid, null to use those that the device doesn't run natively
        /// </summary>
        readonly String[] ConfiguredAvoid;

        /// <summary>
        /// The weight formats to avoid on this server (empty until the device is known), guarded by <see cref="Sync"/>
        /// </summary>
        public String[] AvoidWeights => ConfiguredAvoid ?? ComfyWeights.NotNative(Device);

        /// <summary>
        /// Workflows wait for the other heavy jobs of this machine
        /// </summary>
        public readonly bool OneHeavyJob;

        public readonly AuthenticationHeaderValue Auth;

        public readonly String ComfyUiToken;

        public readonly HttpClient Http;

        /// <summary>
        /// Among the workflows of this server those with the loaded models go first
        /// </summary>
        public readonly ComfyUiTurns Turns = new();

        /// <summary>
        /// The workflows that are uploaded to this server (key is the workflow cache key)
        /// </summary>
        public readonly ConcurrentDictionary<String, Task> Uploads = new(StringComparer.Ordinal);

        /// <summary>
        /// The lock of the service, guards all mutable state below
        /// </summary>
        public readonly Lock Sync;

        #region State (guarded by Sync)

        /// <summary>
        /// Jobs assigned to this server that haven't completed (waiting or running)
        /// </summary>
        public int Pending;

        /// <summary>
        /// Jobs that are running (sent to ComfyUI)
        /// </summary>
        public int Running;

        /// <summary>
        /// The models (see <see cref="ComfyUiTurns.ModelsOf"/>) of the pending jobs, with the number of jobs
        /// </summary>
        public readonly Dictionary<String, int> PendingModels = new(StringComparer.Ordinal);

        /// <summary>
        /// The models of the last job that ran (or runs) on the server, null if unknown (nothing ran yet, the server restarted or the memory was freed)
        /// </summary>
        public String LoadedModels;

        /// <summary>
        /// The workflow of the last job that ran (or runs) on the server, null if unknown
        /// </summary>
        public String CurrentWorkflow;

        /// <summary>
        /// Environment.TickCount64 when a job was last assigned to the server (0 = never), used to replace the workflow of the least recently used server
        /// </summary>
        public long LastUsed;

        public long Completed;
        public long Failed;
        public long Retried;
        /// <summary>
        /// The number of times a job had other models than the job before it (the models had to be loaded)
        /// </summary>
        public long Switches;
        public TimeSpan BusyTime;
        public DateTime LastJobStart;
        public DateTime LastJobEnd;
        public String LastJobError;
        /// <summary>
        /// True if a job succeeded since the server was last offline: ComfyUI-Connect works, even if it isn't found among the extensions
        /// </summary>
        public bool ConnectWorks;

        public ComfyUiServerStatus Status;
        public DateTime StatusChanged;
        public DateTime LastCheck;
        public String LastError;
        public String Version;
        public String Device;
        public long VramTotal;
        public long VramFree;
        public long RamTotal;
        public long RamFree;
        public int QueueRunning;
        public int QueuePending;

        #endregion// State

        /// <summary>
        /// Create a request to the server (with the authorization header)
        /// </summary>
        /// <param name="method">The http method</param>
        /// <param name="url">The url relative to the end point, ex: "history?max_items=16"</param>
        /// <returns>The request</returns>
        public HttpRequestMessage NewRequest(HttpMethod method, String url)
        {
            var req = new HttpRequestMessage(method, new Uri(EndPoint, url));
            if (Auth != null)
                req.Headers.Authorization = Auth;
            return req;
        }

        /// <summary>
        /// Send a ComfyUI-Connect request, the response must be a json object with "status": "success"
        /// </summary>
        public async Task<JsonDocument> Send(HttpRequestMessage req, String workflowName, CancellationToken cancel)
        {
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            var data = await resp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var text = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 2048));
                throw new Exception(String.Concat(MsgPrefix, "Workflow ", workflowName.ToQuoted(), " request ", req.Method.ToString(), " failed with status ", ((int)resp.StatusCode).ToString(), " (", resp.ReasonPhrase, "): ", text));
            }
            var doc = JsonDocument.Parse(data);
            try
            {
                var root = doc.RootElement;
                if ((root.ValueKind != JsonValueKind.Object) || !root.TryGetProperty("status", out var status) || (status.ValueKind != JsonValueKind.String) || (status.GetString() != "success"))
                    throw new Exception(String.Concat(MsgPrefix, "Workflow ", workflowName.ToQuoted(), " request ", req.Method.ToString(), " failed: ", Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 2048))));
                return doc;
            }
            catch
            {
                doc.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The prefix of messages about this server
        /// </summary>
        public String MsgPrefix => String.Concat(ComfyUiService.MsgPrefix, "[", Name, "] ");

        /// <summary>
        /// True if a request failed because there is no connection to the server (the request never reached ComfyUI, so it's safe to send it to another server)
        /// </summary>
        public static bool IsConnectionFailure(Exception ex)
            => (ex is HttpRequestException h) && (h.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError);

        #region Status

        /// <summary>
        /// The longest time a status check may take
        /// </summary>
        static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Check the status of the server: /system_stats (version, device, memory), /queue (all jobs of the server, also those of other clients) and /extensions (if ComfyUI-Connect is installed)
        /// </summary>
        /// <param name="msg">Where to report status changes</param>
        /// <param name="stop">Stops the check</param>
        public async Task CheckStatus(IMessageHost msg, CancellationToken stop)
        {
            if (!Enabled)
                return;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            cts.CancelAfter(CheckTimeout);
            var cancel = cts.Token;
            try
            {
                String version = null, device = null;
                long vramTotal = 0, vramFree = 0, ramTotal = 0, ramFree = 0;
                int running = 0, pending = 0;
                var (code, stats) = await GetJson("system_stats", cancel).ConfigureAwait(false);
                using (stats)
                {
                    if (code >= 500)
                    {
                        SetStatus(msg, ComfyUiServerStatus.Offline, String.Concat("The server answered with status ", code.ToString()));
                        return;
                    }
                    if (stats == null)
                    {
                        //  Reachable, but no details (ex: an authenticating proxy that only lets ComfyUI-Connect requests through)
                        SetStatus(msg, ComfyUiServerStatus.Online, String.Concat("No server details, \"system_stats\" answered with status ", code.ToString()));
                        return;
                    }
                    var root = stats.RootElement;
                    if (root.TryGetProperty("system", out var sys) && (sys.ValueKind == JsonValueKind.Object))
                    {
                        version = GetString(sys, "comfyui_version");
                        ramTotal = GetLong(sys, "ram_total");
                        ramFree = GetLong(sys, "ram_free");
                    }
                    if (root.TryGetProperty("devices", out var devs) && (devs.ValueKind == JsonValueKind.Array) && (devs.GetArrayLength() > 0))
                    {
                        var d = devs[0];
                        if (d.ValueKind == JsonValueKind.Object)
                        {
                            device = GetString(d, "name");
                            vramTotal = GetLong(d, "vram_total");
                            vramFree = GetLong(d, "vram_free");
                        }
                    }
                }
                var (qcode, queue) = await GetJson("queue", cancel).ConfigureAwait(false);
                using (queue)
                {
                    if (queue != null)
                    {
                        var root = queue.RootElement;
                        running = GetCount(root, "queue_running");
                        pending = GetCount(root, "queue_pending");
                    }
                }
                //  ComfyUI-Connect has a web extension ("/extensions/ComfyUI-Connect/index.js"), it isn't listed if the custom node failed to import
                bool? connect = null;
                var (ecode, ext) = await GetJson("extensions", cancel).ConfigureAwait(false);
                using (ext)
                {
                    if ((ext != null) && (ext.RootElement.ValueKind == JsonValueKind.Array))
                    {
                        connect = false;
                        foreach (var e in ext.RootElement.EnumerateArray())
                            if ((e.ValueKind == JsonValueKind.String) && (e.GetString().Contains("/comfyui-connect/", StringComparison.OrdinalIgnoreCase)))
                            {
                                connect = true;
                                break;
                            }
                    }
                }
                lock (Sync)
                {
                    Version = version;
                    Device = device;
                    VramTotal = vramTotal;
                    VramFree = vramFree;
                    RamTotal = ramTotal;
                    RamFree = ramFree;
                    QueueRunning = running;
                    QueuePending = pending;
                }
                bool works;
                lock (Sync)
                    works = ConnectWorks;
                if ((connect == false) && !works)
                    SetStatus(msg, ComfyUiServerStatus.NoConnect, "ComfyUI-Connect isn't installed on the server, or it failed to import (see the ComfyUI log, ex: a missing python package)");
                else
                    SetStatus(msg, ComfyUiServerStatus.Online, null);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException)
            {
                SetStatus(msg, ComfyUiServerStatus.Offline, String.Concat("No answer within ", CheckTimeout.TotalSeconds.ToString(), " seconds"));
            }
            catch (Exception ex)
            {
                SetStatus(msg, ComfyUiServerStatus.Offline, ex.Message);
            }
        }

        /// <summary>
        /// Get a json response
        /// </summary>
        /// <returns>The http status code and the json (null if the status isn't a success or if the response isn't json)</returns>
        async Task<(int Code, JsonDocument Json)> GetJson(String url, CancellationToken cancel)
        {
            using var req = NewRequest(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            var code = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                return (code, null);
            var data = await resp.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            try
            {
                return (code, JsonDocument.Parse(data));
            }
            catch (JsonException)
            {
                return (code, null);
            }
        }

        static String GetString(JsonElement e, String name) => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.String) ? v.GetString() : null;

        static long GetLong(JsonElement e, String name) => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Number) && v.TryGetInt64(out var l) ? l : 0;

        static int GetCount(JsonElement e, String name) => e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.Array) ? v.GetArrayLength() : 0;

        /// <summary>
        /// Set the status, a change is reported
        /// </summary>
        /// <param name="msg">Where to report a change</param>
        /// <param name="status">The new status</param>
        /// <param name="error">The error (or warning), null if none</param>
        public void SetStatus(IMessageHost msg, ComfyUiServerStatus status, String error)
        {
            ComfyUiServerStatus old;
            String details;
            lock (Sync)
            {
                old = Status;
                LastCheck = DateTime.UtcNow;
                LastError = error;
                if (old == status)
                    return;
                Status = status;
                StatusChanged = LastCheck;
                if (status == ComfyUiServerStatus.Offline)
                    ConnectWorks = false;
                //  A server that was away may have restarted: nothing is loaded and the uploaded workflows may be gone
                if (old == ComfyUiServerStatus.Offline)
                {
                    LoadedModels = null;
                    CurrentWorkflow = null;
                    Uploads.Clear();
                }
                details = String.Join(", ", new[] { Version == null ? null : ("ComfyUI " + Version), Device }.Where(x => x != null));
            }
            if (msg == null)
                return;
            switch (status)
            {
                case ComfyUiServerStatus.Online:
                    msg.AddMessage(String.Concat(MsgPrefix, "Online at ", EndPoint.ToString().ToQuoted(), details.Length > 0 ? (" (" + details + ")") : "", error == null ? "" : (": " + error)), MessageLevels.Info);
                    break;
                case ComfyUiServerStatus.NoConnect:
                    msg.AddMessage(String.Concat(MsgPrefix, "Can't run workflows at ", EndPoint.ToString().ToQuoted(), ": ", error), MessageLevels.Warning);
                    break;
                case ComfyUiServerStatus.Offline:
                    msg.AddMessage(String.Concat(MsgPrefix, "Offline at ", EndPoint.ToString().ToQuoted(), ": ", error), MessageLevels.Warning);
                    break;
            }
        }

        #endregion// Status
    }

}
