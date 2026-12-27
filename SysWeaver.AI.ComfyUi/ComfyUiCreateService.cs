using System;
using System.Collections.Generic;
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
    /// The creations run on the server (see <see cref="Start"/>), so the page can be left or refreshed while they run.
    /// </summary>
    [WebApiUrl("comfyui/create")]
    [WebMenuEmbedded(null, "Create", "Create", "comfyui/create.html", "Create images, videos, music, speech, sounds and 3D models", "IconAiImageModels", -10, "")]
    public sealed partial class ComfyUiCreateService : IRunTimeWebApiAuth, IDisposable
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
            KeepBytes = Math.Max(0L, p.KeepFilesMb) << 20;
            KeepTime = TimeSpan.FromHours(Math.Max(0, p.KeepFilesHours));
            //  The page is never open to everyone: null is any logged in user too
            var auth = p.Auth ?? "";
            MethodAuths = new Dictionary<String, String>(StringComparer.Ordinal)
            {
                [nameof(GetWorkflows)] = auth,
                [nameof(GetServers)] = auth,
                [nameof(Start)] = auth,
                [nameof(Stop)] = auth,
                [nameof(GetJobs)] = auth,
                [nameof(GetFile)] = auth,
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
        /// Get the servers that can be selected (the enabled ones)
        /// </summary>
        /// <returns>The servers, by index</returns>
        [WebApi]
        [AiHideMcp]
        public ComfyCreateServer[] GetServers()
            => Comfy.GetServerInfos().Select(x => new ComfyCreateServer { Index = x.Index, Name = x.Name, IsOnline = x.IsOnline }).ToArray();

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
            c.ServerIndex = p.ServerIndex;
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
