using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public sealed partial class ComfyUiCreateService
    {
        #region State

        /// <summary>
        /// A creation of a user, guarded by <see cref="Sync"/>
        /// </summary>
        sealed class Job
        {
            /// <summary>
            /// What the page sees, <see cref="ComfyCreateHistoryItem.HasFile"/> is only set in the copies
            /// </summary>
            public ComfyCreateHistoryItem Item;

            /// <summary>
            /// The parameters with the reference files, null when it has ended
            /// </summary>
            public ComfyParams Params;

            /// <summary>
            /// The size of the reference files
            /// </summary>
            public long ReferenceBytes;

            /// <summary>
            /// The name of the user, stored in png images
            /// </summary>
            public String Author;

            public readonly CancellationTokenSource Cancel = new();

            /// <summary>
            /// The created file, null if there is none (or it was dropped)
            /// </summary>
            public MemoryFile File;

            /// <summary>
            /// When it ended (UTC)
            /// </summary>
            public DateTime Ended;

            public bool IsPending => Item.State <= ComfyCreateStates.Running;
        }

        /// <summary>
        /// The creations of a user since the service started, guarded by <see cref="Sync"/>
        /// </summary>
        sealed class Owner
        {
            /// <summary>
            /// The guid of the user, null if there is none (nothing is stored)
            /// </summary>
            public String UserGuid;

            /// <summary>
            /// A hash that identifies the owner
            /// </summary>
            public String Hash;

            /// <summary>
            /// The newest first
            /// </summary>
            public readonly List<Job> Jobs = new();

            /// <summary>
            /// Starts with the time in ms, so a version of before a restart is never the current one
            /// </summary>
            public long Version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            /// <summary>
            /// Completes with the next change
            /// </summary>
            public TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnChanged()
            {
                ++Version;
                var c = Changed;
                Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                c.TrySetResult();
            }
        }

        readonly Lock Sync = new();

        readonly Dictionary<String, Owner> Owners = new(StringComparer.Ordinal);

        readonly long KeepBytes;

        readonly TimeSpan KeepTime;

        /// <summary>
        /// The most bytes of the reference files of everything that waits or runs
        /// </summary>
        const long MaxReferenceBytes = 512L << 20;

        /// <summary>
        /// The longest wait of <see cref="GetJobs"/> in milliseconds
        /// </summary>
        const int WaitMs = 20000;

        bool Disposed;

        /// <summary>
        /// Stop everything that runs or waits
        /// </summary>
        public void Dispose()
        {
            Job[] pending;
            lock (Sync)
            {
                Disposed = true;
                pending = Owners.Values.SelectMany(x => x.Jobs).Where(x => x.IsPending).ToArray();
            }
            foreach (var j in pending)
                j.Cancel.Cancel();
        }

        /// <summary>
        /// Get the owner of the creations of a request: the user, else the session. Call with <see cref="Sync"/> taken.
        /// </summary>
        Owner GetOwner(HttpServerRequest request)
        {
            var session = request?.Session;
            var guid = session?.Auth?.Guid;
            var keys = BackgroundJobs.OwnersOf(guid, session?.TokenHash);
            if (keys.Length <= 0)
                throw new HttpResponseException(403, "A session is required!");
            if (!Owners.TryGetValue(keys[0], out var o))
            {
                o = new Owner
                {
                    UserGuid = String.IsNullOrEmpty(guid) ? null : guid,
                    Hash = HttpSession.HashToken(keys[0]),
                };
                Owners.Add(keys[0], o);
            }
            return o;
        }

        static ComfyCreateHistoryItem Copy(Job j) => new ComfyCreateHistoryItem
        {
            Id = j.Item.Id,
            State = j.Item.State,
            Error = j.Item.Error,
            HasFile = j.File != null,
            Request = j.Item.Request,
            ReferenceNames = j.Item.ReferenceNames,
            Start = j.Item.Start,
            Ms = j.Item.Ms,
            FileName = j.Item.FileName,
            Mime = j.Item.Mime,
            Size = j.Item.Size,
        };

        ComfyCreateHistory MakeHistory(Owner o, IEnumerable<ComfyCreateHistoryItem> items) => new ComfyCreateHistory
        {
            Version = o.Version,
            Now = DateTime.UtcNow,
            Keeps = (UserStore != null) && (o.UserGuid != null),
            User = o.Hash,
            Items = items.ToArray(),
        };

        /// <summary>
        /// Drop the files that are too old or don't fit, and the creations beyond <see cref="MaxHistory"/>. Call with <see cref="Sync"/> taken.
        /// </summary>
        void Prune()
        {
            var oldest = DateTime.UtcNow - KeepTime;
            var files = new List<(Job Job, Owner Owner, bool Newest)>();
            long total = 0;
            List<String> empty = null;
            foreach (var (key, o) in Owners)
            {
                for (int i = o.Jobs.Count - 1; (i >= 0) && (o.Jobs.Count > MaxHistory); --i)
                    if (!o.Jobs[i].IsPending)
                        o.Jobs.RemoveAt(i);
                bool newest = true;
                bool changed = false;
                foreach (var j in o.Jobs)
                {
                    if (j.File == null)
                        continue;
                    if (j.Ended < oldest)
                    {
                        j.File = null;
                        changed = true;
                        continue;
                    }
                    files.Add((j, o, newest));
                    total += j.File.Data.Length;
                    newest = false;
                }
                if (changed)
                    o.OnChanged();
                //  Nothing that isn't in the store (or is of no use): forget the owner
                if (o.Jobs.All(x => !x.IsPending && (x.File == null) && (x.Ended < oldest)))
                    (empty ??= new()).Add(key);
            }
            //  The file that was created last is always kept, whatever its size: the page has to get it
            foreach (var x in files.OrderBy(x => x.Newest).ThenBy(x => x.Job.Ended).SkipLast(1))
            {
                if (total <= KeepBytes)
                    break;
                total -= x.Job.File.Data.Length;
                x.Job.File = null;
                x.Owner.OnChanged();
            }
            if (empty != null)
                foreach (var key in empty)
                    Owners.Remove(key);
        }

        #endregion//State

        #region Run

        /// <summary>
        /// Run the oldest waiting creation of an owner, unless one runs. Call with <see cref="Sync"/> taken.
        /// </summary>
        void RunNext(Owner o)
        {
            if (Disposed || o.Jobs.Any(x => x.Item.State == ComfyCreateStates.Running))
                return;
            var j = o.Jobs.LastOrDefault(x => x.Item.State == ComfyCreateStates.Waiting);
            if (j == null)
                return;
            j.Item.State = ComfyCreateStates.Running;
            j.Item.Start = DateTime.UtcNow;
            o.OnChanged();
            _ = Task.Run(() => Run(o, j));
        }

        async Task Run(Owner o, Job j)
        {
            var time = Stopwatch.GetTimestamp();
            MemoryFile file = null;
            String error = null;
            long seed = -1;
            bool stopped = false;
            try
            {
                var task = Comfy.RunTask(j.Params, j.Cancel.Token);
                file = await ComfyUiApiService.Get(task, j.Params, j.Author).ConfigureAwait(false);
                seed = (await task.ConfigureAwait(false)).Seed;
            }
            catch (Exception) when (j.Cancel.IsCancellationRequested)
            {
                stopped = true;
            }
            catch (Exception ex)
            {
                error = ex.SafeMessage();
            }
            ComfyCreateHistoryItem done = null;
            lock (Sync)
            {
                var i = j.Item;
                i.Ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
                i.Error = error;
                i.State = file != null ? ComfyCreateStates.Done : (stopped ? ComfyCreateStates.Stopped : ComfyCreateStates.Failed);
                j.Ended = DateTime.UtcNow;
                j.Params = null;
                if (file != null)
                {
                    i.Request.Seed = seed;
                    i.FileName = file.Name;
                    i.Mime = file.Mime;
                    i.Size = file.Data.Length;
                    j.File = new MemoryFile(file.Name, file.Mime, file.Data);
                    done = Copy(j);
                    done.HasFile = false;
                }
                Prune();
                o.OnChanged();
                RunNext(o);
            }
            if (done != null)
                await AddHistory(o.UserGuid, done).ConfigureAwait(false);
        }

        /// <summary>
        /// Keep the settings and the stats of a completed creation. Never throws: the user gets the file even when the store fails.
        /// </summary>
        async Task AddHistory(String user, ComfyCreateHistoryItem item)
        {
            if ((UserStore == null) || (user == null))
                return;
            //  (every entry is read and written with each creation)
            var p = item.Request;
            if ((p.Prompt?.Length ?? 0) + (p.NegativePrompt?.Length ?? 0) + (p.Lyrics?.Length ?? 0) + (p.Voice?.Length ?? 0) > MaxHistoryText)
                return;
            try
            {
                using var _ = await HistoryLock.Lock().ConfigureAwait(false);
                var old = await UserStore.TryGetAsync<ComfyCreateHistoryItem[]>(user, HistoryKey, null, true).ConfigureAwait(false) ?? [];
                await UserStore.SetAsync(user, HistoryKey, old.Prepend(item).Take(MaxHistory).ToArray()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage("ComfyUi: Failed to store the history of the Create page", ex, MessageLevels.Warning);
            }
        }

        #endregion//Run

        #region Web API

        /// <summary>
        /// Create a file with a workflow. Returns at once: it runs on the server when the ones before it (of the same user) are done, also when the page is left.
        /// </summary>
        /// <param name="p">The workflow and its parameters</param>
        /// <param name="request">The request (the user is stored as the author of a png image)</param>
        /// <returns>The new creation, use <see cref="GetJobs"/> to follow it</returns>
        [WebApi]
        [AiHideMcp]
        public ComfyCreateHistory Start(ComfyCreateRequest p, HttpServerRequest request)
        {
            var c = GetParams(p);
            var id = String.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N") : p.Id.Trim();
            if ((id.Length > 64) || !id.All(Char.IsAsciiLetterOrDigit))
                throw new HttpResponseException(400, "Invalid id, use at most 64 letters and digits!");
            var files = p.Files?.Where(x => x != null).ToArray() ?? [];
            p.Files = null;
            p.Id = null;
            var bytes = files.Sum(x => (long)x.Data.Length);
            lock (Sync)
            {
                Prune();
                var o = GetOwner(request);
                var j = o.Jobs.FirstOrDefault(x => x.Item.Id == id);
                if (j == null)
                {
                    if (o.Jobs.Count(x => x.IsPending) >= MaxHistory)
                        throw new HttpResponseException(429, "Too many are waiting, wait until some are done!");
                    if ((bytes > 0) && (Owners.Values.SelectMany(x => x.Jobs).Where(x => x.IsPending).Sum(x => x.ReferenceBytes) + bytes > MaxReferenceBytes))
                        throw new HttpResponseException(429, "Too many files are waiting, try again when some are done!");
                    j = new Job
                    {
                        Item = new ComfyCreateHistoryItem
                        {
                            Id = id,
                            Request = p,
                            ReferenceNames = files.Length > 0 ? files.Select(x => x.Name ?? "").ToArray() : null,
                            Start = DateTime.UtcNow,
                        },
                        Params = c,
                        ReferenceBytes = bytes,
                        Author = request.Session.Auth?.NickName,
                    };
                    o.Jobs.Insert(0, j);
                    o.OnChanged();
                    RunNext(o);
                }
                return MakeHistory(o, [Copy(j)]);
            }
        }

        /// <summary>
        /// Stop a creation that waits or runs
        /// </summary>
        /// <param name="id">The id of the creation</param>
        /// <param name="request">The request (of the user)</param>
        /// <returns>True if it was stopped, false if it has ended (or there is none)</returns>
        [WebApi]
        [AiHideMcp]
        public bool Stop(String id, HttpServerRequest request)
        {
            Job j;
            lock (Sync)
            {
                var o = GetOwner(request);
                j = o.Jobs.FirstOrDefault(x => x.Item.Id == id);
                if ((j == null) || !j.IsPending)
                    return false;
                if (j.Item.State == ComfyCreateStates.Waiting)
                {
                    j.Item.State = ComfyCreateStates.Stopped;
                    j.Ended = DateTime.UtcNow;
                    j.Params = null;
                    o.OnChanged();
                    return true;
                }
            }
            //  (outside of the lock: the work may continue on this thread)
            j.Cancel.Cancel();
            return true;
        }

        /// <summary>
        /// Get what the user has created since the service started, and what waits or runs.
        /// Waits for a change (at most 20 seconds) if nothing has changed since a version.
        /// </summary>
        /// <param name="version">The <see cref="ComfyCreateHistory.Version"/> that the caller has, 0 to not wait</param>
        /// <param name="request">The request (of the user)</param>
        /// <returns>The creations, the newest first</returns>
        [WebApi]
        [AiHideMcp]
        public async Task<ComfyCreateHistory> GetJobs(long version, HttpServerRequest request)
        {
            Task changed = null;
            lock (Sync)
            {
                var o = GetOwner(request);
                if (o.Version == version)
                    changed = o.Changed.Task;
            }
            if (changed != null)
                await Task.WhenAny(changed, Task.Delay(WaitMs)).ConfigureAwait(false);
            lock (Sync)
            {
                var o = GetOwner(request);
                return MakeHistory(o, o.Jobs.Select(Copy));
            }
        }

        /// <summary>
        /// Get a created file, while it's in memory
        /// </summary>
        /// <param name="id">The id of the creation</param>
        /// <param name="request">The request (of the user)</param>
        /// <returns>The file, ex: image/png, video/mp4, audio/flac or model/gltf-binary</returns>
        [WebApi]
        [WebApiRaw]
        [WebApiClientCache(3600)]
        [AiHideMcp]
        public MemoryFile GetFile(String id, HttpServerRequest request)
        {
            lock (Sync)
                return GetOwner(request).Jobs.FirstOrDefault(x => x.Item.Id == id)?.File
                    ?? throw new HttpResponseException(404, "The file isn't kept any longer!");
        }

        /// <summary>
        /// Get everything that the user has created (also before the service started), and what waits or runs
        /// </summary>
        /// <param name="request">The request (of the user)</param>
        /// <returns>The creations, the newest first. Of what is completed at most <see cref="MaxHistory"/> are kept.</returns>
        [WebApi]
        [AiHideMcp]
        public async Task<ComfyCreateHistory> GetHistory(HttpServerRequest request)
        {
            var user = request?.Session?.Auth?.Guid;
            ComfyCreateHistoryItem[] stored = null;
            if ((UserStore != null) && !String.IsNullOrEmpty(user))
            {
                try
                {
                    stored = await UserStore.TryGetAsync<ComfyCreateHistoryItem[]>(user, HistoryKey, null, true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    //  What runs is shown anyway
                    Msg?.AddMessage("ComfyUi: Failed to read the history of the Create page", ex, MessageLevels.Warning);
                }
            }
            stored = stored?.Where(x => x?.Request != null).ToArray() ?? [];
            foreach (var x in stored)
            {
                x.Id ??= "t" + x.Start.Ticks;
                x.State = ComfyCreateStates.Done;
                x.HasFile = false;
            }
            lock (Sync)
            {
                Prune();
                var o = GetOwner(request);
                var ids = o.Jobs.Select(x => x.Item.Id).ToHashSet(StringComparer.Ordinal);
                return MakeHistory(o, o.Jobs.Select(Copy).Concat(stored.Where(x => !ids.Contains(x.Id)).Take(Math.Max(0, MaxHistory - ids.Count))));
            }
        }

        /// <summary>
        /// Forget everything that the user has created, what waits or runs continues
        /// </summary>
        /// <param name="request">The request (of the user)</param>
        /// <returns>True</returns>
        [WebApi]
        [AiHideMcp]
        public async Task<bool> ClearHistory(HttpServerRequest request)
        {
            var user = request?.Session?.Auth?.Guid;
            using var _ = await HistoryLock.Lock().ConfigureAwait(false);
            lock (Sync)
            {
                var o = GetOwner(request);
                if (o.Jobs.RemoveAll(x => !x.IsPending) > 0)
                    o.OnChanged();
            }
            if ((UserStore != null) && !String.IsNullOrEmpty(user))
                await UserStore.DeleteAsync(user, HistoryKey).ConfigureAwait(false);
            return true;
        }

        #endregion//Web API
    }
}
