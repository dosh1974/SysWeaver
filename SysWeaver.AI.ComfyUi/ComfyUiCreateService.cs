using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The Create page (comfyui/create.html, "Create" in the menu of logged in users): select a workflow of the <see cref="ComfyUiService"/>, fill in a form and create an image, video, sound etc.
    /// The web API's are only for the page, services and other clients use the <see cref="ComfyUiApiService"/> (that has an auth of its own).
    /// If an <see cref="IUserKeyValueStore"/> is registered before this service, it keeps the history of each user (settings and stats, no files).
    /// </summary>
    [WebApiUrl("comfyui/create")]
    [WebMenuEmbedded(null, "Create", "Create", "comfyui/create.html", "Create images, videos, music, speech, sounds and 3D models", "IconAiImageModels", -10, "")]
    public sealed class ComfyUiCreateService : IRunTimeWebApiAuth
    {
        /// <inheritdoc/>
        public override string ToString() => "The Create page of the ComfyUI service";

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="manager">The service manager, a <see cref="ComfyUiService"/> must be registered</param>
        /// <param name="p">The parameters</param>
        public ComfyUiCreateService(ServiceManager manager, ComfyUiCreateParams p = null)
        {
            ArgumentNullException.ThrowIfNull(manager);
            p = p ?? new ComfyUiCreateParams();
            Comfy = manager.Get<ComfyUiService>();
            Msg = manager;
            UserStore = manager.TryGet<IUserKeyValueStore>();
            //  The page is never open to everyone: null is any logged in user too
            var auth = p.Auth ?? "";
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                [nameof(GetWorkflows)] = auth,
                [nameof(Create)] = auth,
                [nameof(GetHistory)] = auth,
                [nameof(ClearHistory)] = auth,
            }.Freeze();
        }

        readonly ComfyUiService Comfy;

        readonly IMessageHost Msg;

        /// <summary>
        /// Keeps the history of the users, null if there is no such service
        /// </summary>
        readonly IUserKeyValueStore UserStore;

        /// <summary>
        /// The most entries of the history of a user
        /// </summary>
        public const int MaxHistory = 50;

        /// <summary>
        /// The most chars of all texts of a creation that is kept in the history
        /// </summary>
        const int MaxHistoryText = 100000;

        /// <summary>
        /// The key of the history in the <see cref="UserStore"/>
        /// </summary>
        const String HistoryKey = "ComfyCreate.History";

        /// <summary>
        /// One change of a stored history at a time
        /// </summary>
        readonly AsyncLock HistoryLock = new AsyncLock();

        /// <inheritdoc/>
        public IReadOnlyDictionary<String, String> MethodAuths { get; init; }

        /// <summary>
        /// Get all workflows that can be used
        /// </summary>
        /// <returns>The workflows, in alphabetical order</returns>
        [WebApi]
        [WebApiClientCache(10)]
        [AiHideMcp]
        public ComfyCreateWorkflow[] GetWorkflows()
            => Comfy.TaskWorkflows.Select(w => new ComfyCreateWorkflow
            {
                Name = w.Name,
                Type = w.Type,
                IsDefault = String.Equals(Comfy.GetDefaultWorkflow(w.Type), w.Name, StringComparison.OrdinalIgnoreCase),
                Model = w.ModelName,
                Parameters = w.Parameters.ToArray(),
                FileCount = w.FileCount,
                NegativePrompt = ComfyWorkflowCaps.IsVisual(w.Type) ? ComfyParams.DefNegativeImagePrompt : w.DefaultNegativePrompt,
                Caps = ComfyWorkflowCapsStore.GetEffective(w.Name),
            }).ToArray();

        /// <summary>
        /// Run a workflow and return the created file.
        /// Doesn't return until the workflow has completed, a client that disconnects leaves the queue.
        /// </summary>
        /// <param name="p">The workflow and its parameters</param>
        /// <param name="request">The request (the user is stored as the author of a png image)</param>
        /// <returns>The created file, ex: image/png, video/mp4, audio/flac or model/gltf-binary</returns>
        [WebApi]
        [WebApiRaw]
        [AiHideMcp]
        public async Task<MemoryFile> Create(ComfyCreateRequest p, HttpServerRequest request)
        {
            var c = GetParams(p);
            var cancel = request?.GetRequestCancellationToken() ?? default;
            var start = DateTime.UtcNow;
            var time = Stopwatch.GetTimestamp();
            var task = Comfy.RunTask(c, cancel);
            var file = await ComfyUiApiService.Get(task, c, request).ConfigureAwait(false);
            var ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
            p.Seed = (await task.ConfigureAwait(false)).Seed;
            await AddHistory(request?.Session?.Auth?.Guid, p, file, start, ms).ConfigureAwait(false);
            return file;
        }

        /// <summary>
        /// Get what the user has created, the created files aren't kept
        /// </summary>
        /// <param name="request">The request (of the user)</param>
        /// <returns>At most <see cref="MaxHistory"/> creations, the newest first. Null if no history is kept (there is no <see cref="IUserKeyValueStore"/>)</returns>
        [WebApi]
        [AiHideMcp]
        public async Task<ComfyCreateHistoryItem[]> GetHistory(HttpServerRequest request)
        {
            var user = request?.Session?.Auth?.Guid;
            if ((UserStore == null) || String.IsNullOrEmpty(user))
                return null;
            return await UserStore.TryGetAsync<ComfyCreateHistoryItem[]>(user, HistoryKey, null, true).ConfigureAwait(false) ?? [];
        }

        /// <summary>
        /// Forget everything that the user has created
        /// </summary>
        /// <param name="request">The request (of the user)</param>
        /// <returns>True if a history is kept, false if there is nothing to forget</returns>
        [WebApi]
        [AiHideMcp]
        public async Task<bool> ClearHistory(HttpServerRequest request)
        {
            var user = request?.Session?.Auth?.Guid;
            if ((UserStore == null) || String.IsNullOrEmpty(user))
                return false;
            using var _ = await HistoryLock.Lock().ConfigureAwait(false);
            await UserStore.DeleteAsync(user, HistoryKey).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Keep the settings and the stats of a completed creation. Never throws: the user gets the file even when the store fails.
        /// </summary>
        async Task AddHistory(String user, ComfyCreateRequest p, MemoryFile file, DateTime start, double ms)
        {
            if ((UserStore == null) || String.IsNullOrEmpty(user))
                return;
            //  (every entry is read and written with each creation)
            if ((p.Prompt?.Length ?? 0) + (p.NegativePrompt?.Length ?? 0) + (p.Lyrics?.Length ?? 0) + (p.Voice?.Length ?? 0) > MaxHistoryText)
                return;
            var names = p.Files?.Where(x => x != null).Select(x => x.Name ?? "").ToArray();
            p.Files = null;
            var item = new ComfyCreateHistoryItem
            {
                Request = p,
                ReferenceNames = (names?.Length ?? 0) > 0 ? names : null,
                Start = start,
                Ms = ms,
                FileName = file.Name,
                Mime = file.Mime,
                Size = file.Data.Length,
            };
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

        /// <summary>
        /// The parameters of the task that the workflow performs
        /// </summary>
        ComfyParams GetParams(ComfyCreateRequest p)
        {
            ArgumentNullException.ThrowIfNull(p);
            var w = String.IsNullOrWhiteSpace(p.Workflow) ? null : Comfy.GetTaskWorkflow(p.Workflow.Trim());
            if (w == null)
                throw new Exception("No workflow named " + (p.Workflow ?? "").ToQuoted() + " found!");
            var files = p.Files?.Where(x => x != null).ToArray() ?? [];
            //  A file without data is a link that the server downloads: not for every user (it can reach addresses that the user can't)
            foreach (var f in files)
                if ((f.Data == null) || (f.Data.Length == 0))
                    throw new Exception("The file " + (f.Name ?? "").ToQuoted() + " is empty!");
            ComfyParams c = w.Type switch
            {
                ComfyTaskTypes.TextToImage => new TextToImageParams(),
                ComfyTaskTypes.ImagesToImage => new ImagesToImageParams(),
                ComfyTaskTypes.TextToVideo => new TextToVideoParams(),
                ComfyTaskTypes.ImagesToVideo => new ImagesToVideoParams(),
                ComfyTaskTypes.TextToMusic => new TextToMusicParams { Lyrics = p.Lyrics },
                ComfyTaskTypes.TextToSpeech => new TextToSpeechParams { Voice = p.Voice },
                ComfyTaskTypes.TextToSound => new TextToSoundParams(),
                ComfyTaskTypes.ImagesTo3D => new ImagesTo3DParams { TextureSize = p.TextureSize, FaceCount = p.FaceCount, RemoveBackground = p.RemoveBackground },
                ComfyTaskTypes.ImageToSvg => new ImageToSvgParams { Temperature = p.Temperature, MaxTokens = p.MaxTokens, CropToAspect = p.CropToAspect },
                _ => throw new Exception("The Create page doesn't support " + w.Type + " workflows!"),
            };
            c.Workflow = w.Name;
            c.Prompt = p.Prompt;
            if (p.NegativePrompt != null)
                c.NegativePrompt = p.NegativePrompt;
            c.EnhancePrompt = p.EnhancePrompt;
            c.Seed = p.Seed;
            c.Steps = p.Steps;
            if (c is IVisualComfyParams v)
            {
                v.Width = p.Width;
                v.Height = p.Height;
                v.Transparent = p.Transparent;
            }
            if (c is IDurationComfyParams d)
                d.Duration = p.Duration;
            if (c is IReferenceComfyParams r)
                r.Files = files;
            return c;
        }
    }
}
