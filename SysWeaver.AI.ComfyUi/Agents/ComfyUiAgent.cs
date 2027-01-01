using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of a ComfyUI agent (<see cref="ComfyUiAgent"/>): the ComfyUI service it works with and what the app adds to it (the task types it
    /// may use, its own instructions and tools). Register it with <c>AddAgentTemplate&lt;ComfyUiAgent&gt;(new ComfyUiAgentTemplate(comfy) { ... })</c>
    /// on an AI service or a chat.
    /// </summary>
    public class ComfyUiAgentTemplate : AiAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public const String DefaultId = "comfy";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public const String DefaultDescription = "Creates images (also with a transparent background, or from reference images), svg images (redrawn from an image), videos, 3D models, music, sound effects and speech with the models of a ComfyUI server, looks at the results and answers with the urls of the files. Query it with what to make (and the size or length, the style, reference file urls, if it must be transparent); it picks the model that fits and keeps the number of model switches (slow) low, so give it all the related assets of a set in one query.";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        /// <param name="comfy">The ComfyUI service the agents work with</param>
        public ComfyUiAgentTemplate(ComfyUiService comfy)
        {
            Comfy = comfy ?? throw new ArgumentNullException(nameof(comfy));
            Id = DefaultId;
            Description = DefaultDescription;
        }

        /// <summary>
        /// Create a template for some task types only (ex: images for a 2D game, music and sound effects for a music app), with the default id
        /// and a description of what these task types make (<see cref="Describe"/>)
        /// </summary>
        /// <param name="comfy">The ComfyUI service the agents work with</param>
        /// <param name="taskTypes">The task types the agents may use</param>
        public ComfyUiAgentTemplate(ComfyUiService comfy, params ComfyTaskTypes[] taskTypes) : this(comfy)
        {
            if (taskTypes?.Length > 0)
            {
                TaskTypes = taskTypes;
                Description = Describe(taskTypes);
            }
        }

        /// <summary>
        /// A description of an agent that makes some task types (the agent's <see cref="AiAgentTemplate.Description"/>)
        /// </summary>
        /// <param name="taskTypes">The task types, null or empty for all</param>
        /// <returns>The description</returns>
        public static String Describe(IEnumerable<ComfyTaskTypes> taskTypes)
        {
            var t = taskTypes?.ToHashSet() ?? [];
            if (t.Count == 0)
                return DefaultDescription;
            var what = new List<String>();
            if (t.Contains(ComfyTaskTypes.TextToImage) || t.Contains(ComfyTaskTypes.ImagesToImage))
                what.Add(t.Contains(ComfyTaskTypes.ImagesToImage) ? "images (also with a transparent background, or from reference images)" : "images (also with a transparent background)");
            if (t.Contains(ComfyTaskTypes.ImageToSvg))
                what.Add("svg images (redrawn from an image)");
            if (t.Contains(ComfyTaskTypes.TextToVideo) || t.Contains(ComfyTaskTypes.ImagesToVideo))
                what.Add(t.Contains(ComfyTaskTypes.ImagesToVideo) ? "videos (also from images)" : "videos");
            if (t.Contains(ComfyTaskTypes.ImagesTo3D))
                what.Add("3D models (from images)");
            if (t.Contains(ComfyTaskTypes.TextToMusic))
                what.Add("music");
            if (t.Contains(ComfyTaskTypes.TextToSound))
                what.Add("sound effects");
            if (t.Contains(ComfyTaskTypes.TextToSpeech))
                what.Add("speech");
            var list = what.Count == 1 ? what[0] : String.Join(", ", what.Take(what.Count - 1)) + " and " + what[^1];
            return "Creates " + list + " with the models of a ComfyUI server, looks at the results and answers with the urls of the files. Query it with " +
                "what to make (and the size or length, the style, reference file urls, if it must be transparent); it picks the model that fits and keeps " +
                "the number of model switches (slow) low, so give it all the related assets of a set in one query.";
        }

        /// <summary>
        /// The ComfyUI service the agents work with
        /// </summary>
        public readonly ComfyUiService Comfy;

        /// <summary>
        /// The task types the agents may use (their tools and workflows), null for all that the server has a workflow for
        /// </summary>
        public ComfyTaskTypes[] TaskTypes;

        /// <summary>
        /// Instructions of the app, appended to the agent's system prompt (what the assets are for, sizes and styles to use, how to deliver them), may be null
        /// </summary>
        public String Instructions;

        /// <summary>
        /// More tools for the agent (the object, the method and the name the AI calls it by), ex: a tool that puts a file into the app's project, may be null
        /// </summary>
        public IReadOnlyList<(Object Target, MethodInfo Method, String Name)> Tools;

        /// <summary>
        /// Called when an agent is set up, before its tools are added (the AI service, the agent's chat, the agent and the CreateAgent options):
        /// the app's own set up of the chat (its token counting, more tools, chat settings), may be null
        /// </summary>
        public Action<AiServiceBase, AiChatSessionBase, BaseAiAgent, AiAgentOptions> OnInit;
    }

    /// <summary>
    /// An agent that creates media with the workflows of a ComfyUI server (<see cref="ComfyUiService"/>): images (also transparent, or from
    /// reference images), svg images (redrawn from an image), videos, 3D models, music, sound effects and speech. It knows the server's workflows with their models and capabilities
    /// (which ones make transparency, the longest audio, the sizes), that a model switch is slow, and can look at its results with its own model.
    /// Results are attached to the chat as files (the tools answer with their urls).
    /// Not tied to an app: the template adds the service, the allowed task types, the app's instructions and tools.
    /// </summary>
    public sealed class ComfyUiAgent : BaseAiAgent
    {
        /// <inheritdoc />
        public override bool Init(AiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, AiAgentOptions options)
        {
            var t = template as ComfyUiAgentTemplate ?? throw new InvalidOperationException("The agent " + Id + " has no ComfyUI template");
            t.OnInit?.Invoke(service, session, this, options);
            var comfy = t.Comfy;
            var types = new HashSet<ComfyTaskTypes>();
            foreach (var type in t.TaskTypes ?? Enum.GetValues<ComfyTaskTypes>())
                if (comfy.GetWorkflows(type).Count > 0)
                    types.Add(type);
            if (types.Count <= 0)
                throw new InvalidOperationException("The ComfyUI server has no workflows for the task types of this agent");
            ComfyUiAgentTools.Sessions.AddOrUpdate(session, new ComfyUiAgentTools.Context(t, service, session, types));
            var tools = ComfyUiAgentTools.Instance;
            if (types.Contains(ComfyTaskTypes.TextToImage) || types.Contains(ComfyTaskTypes.ImagesToImage))
            {
                session.AddTool(tools, ComfyUiAgentTools.Method_Image, "ComfyImage");
                session.AddTool(tools, ComfyUiAgentTools.Method_LookAt, "ComfyLookAt");
            }
            if (types.Contains(ComfyTaskTypes.ImageToSvg))
            {
                session.AddTool(tools, ComfyUiAgentTools.Method_Svg, "ComfySvg");
                if (!types.Contains(ComfyTaskTypes.TextToImage) && !types.Contains(ComfyTaskTypes.ImagesToImage))
                    session.AddTool(tools, ComfyUiAgentTools.Method_LookAt, "ComfyLookAt");
            }
            if (types.Contains(ComfyTaskTypes.TextToVideo) || types.Contains(ComfyTaskTypes.ImagesToVideo))
                session.AddTool(tools, ComfyUiAgentTools.Method_Video, "ComfyVideo");
            if (types.Contains(ComfyTaskTypes.TextToMusic))
                session.AddTool(tools, ComfyUiAgentTools.Method_Music, "ComfyMusic");
            if (types.Contains(ComfyTaskTypes.TextToSound))
                session.AddTool(tools, ComfyUiAgentTools.Method_Sound, "ComfySound");
            if (types.Contains(ComfyTaskTypes.TextToSpeech))
                session.AddTool(tools, ComfyUiAgentTools.Method_Speech, "ComfySpeech");
            if (types.Contains(ComfyTaskTypes.ImagesTo3D))
                session.AddTool(tools, ComfyUiAgentTools.Method_Model3D, "Comfy3D");
            session.AddTool(tools, ComfyUiAgentTools.Method_WorkflowInfo, "ComfyWorkflowInfo");
            session.AddTool(tools, ComfyUiAgentTools.Method_Status, "ComfyStatus");
            if (t.Tools != null)
                foreach (var (target, method, name) in t.Tools)
                    session.AddTool(target, method, name);
            Prompt = BuildPrompt(t, types, ComfyUiAgentTools.SvgConverter(service) != null);
            return true;
        }

        String Prompt;

        /// <inheritdoc />
        public override String GetSystemPrompt(HttpSession session) => Prompt;

        static String BuildPrompt(ComfyUiAgentTemplate t, HashSet<ComfyTaskTypes> types, bool drawsSvg)
        {
            var sb = new StringBuilder(BasePrompt);
            if (types.Contains(ComfyTaskTypes.ImageToSvg))
            {
                sb.Append(SvgPrompt);
                if (types.Contains(ComfyTaskTypes.TextToImage))
                    sb.Append(SvgFromTextPrompt);
                sb.Append(drawsSvg
                    ? "- `ComfyLookAt` draws an svg and looks at it: compare it with the source picture (missing shapes, wrong colors, moved text).\n"
                    : "- This app can't draw svg images, so you can't look at the svg: say that it isn't checked.\n");
            }
            sb.Append("\n\n## The models of this server\n\n");
            sb.Append("Per workflow: its model, what it makes and its limits. Use the name as `Workflow`; leave `Workflow` empty for the default (marked) one. ");
            sb.Append("`ComfyWorkflowInfo(name)` has the full capabilities and how to write a prompt for that model.\n");
            foreach (var type in Enum.GetValues<ComfyTaskTypes>())
            {
                if (!types.Contains(type))
                    continue;
                sb.Append("\n### ").Append(type).Append('\n');
                foreach (var name in t.Comfy.GetWorkflows(type))
                {
                    var w = t.Comfy.GetTaskWorkflow(name);
                    if (w != null)
                        sb.Append(WorkflowLine(t.Comfy, w)).Append('\n');
                }
            }
            var servers = t.Comfy.DescribeServers();
            if (servers != null)
                sb.Append("\n\n## The servers\n\nThe jobs run on several ComfyUI servers: ").Append(servers).Append(". Leave `ServerIndex` out: the best one is selected (it has the ")
                    .Append("model loaded, or is idle). Set it only when a certain server is asked for, by number or name. A server that isn't online is replaced by another one: every ")
                    .Append("result tells the `Server` it ran on, say so when it isn't the one that was asked for. `ComfyStatus` lists which are online, their jobs and loaded models.\n");
            if (!String.IsNullOrWhiteSpace(t.Instructions))
                sb.Append("\n\n## The app\n\n").Append(t.Instructions.Trim());
            return AiTools.MinimizePrompt(sb.ToString());
        }

        /// <summary>
        /// One line about a workflow: its name, if it's the default, its model, the transparency it makes and its limits
        /// </summary>
        internal static String WorkflowLine(ComfyUiService comfy, ComfyTaskWorkflow w)
        {
            var caps = ComfyWorkflowCapsStore.GetEffective(w.Name);
            var sb = new StringBuilder("- `").Append(w.Name).Append('`');
            if (String.Equals(comfy.GetDefaultWorkflow(w.Type), w.Name, StringComparison.OrdinalIgnoreCase))
                sb.Append(" (default)");
            if (!String.IsNullOrEmpty(w.ModelName))
                sb.Append(" ").Append(w.ModelName);
            if (ComfyWorkflowCaps.IsVisual(w.Type))
                sb.Append(": ").Append(TransparencyOf(w, caps));
            else
                sb.Append(':');
            sb.Append(", ").Append(caps.Describe());
            if (w.FileCount > 0)
                sb.Append(", ").Append(w.FileCount).Append(w.FileCount == 1 ? " reference file" : " reference files");
            return sb.ToString();
        }

        /// <summary>
        /// What a workflow does for a transparent request
        /// </summary>
        internal static String TransparencyOf(ComfyTaskWorkflow w, ComfyWorkflowCaps caps)
        {
            if (!w.Supports(ComfyTaskWorkflow.PTransparent))
                return "opaque only";
            return caps.TrueTransparency ? "makes true transparency (Transparent: true)" : "Transparent: true (a cut-out, no true alpha)";
        }

        const String BasePrompt =
            "You create media (images, svg images, video, 3D models, music, sound effects, speech) with the models of a ComfyUI server and deliver the urls of the files.\n\n" +
            "## How to work\n\n" +
            "- Pick the workflow that fits the task from the list below. Every tool runs the default one of its task unless `Workflow` names another. " +
            "When a query needs a capability (transparency, a length, a size, reference images) use a workflow that has it.\n" +
            "- **Transparent images**: set `Transparent` true and use a workflow marked as making transparency (the tool picks one when `Workflow` is empty). " +
            "Never write about transparency, alpha, cut-outs or backgrounds in the prompt: the model's parameter does it. A workflow marked opaque only " +
            "can't make a transparent image.\n" +
            "- **Switching models is slow.** ComfyUI loads a model into the GPU memory: running a workflow of another model costs tens of seconds to minutes " +
            "(a loaded model stays until another one needs the memory). Batch your work per model: make everything one model can make first, then the next " +
            "model. Prefer the model that was used last (`ComfyStatus`; every result says if it switched) when it can do the job, don't alternate between " +
            "models, and don't try other models just to compare unless asked.\n" +
            "- Write the prompt for the model: `ComfyWorkflowInfo(name)` returns its prompting guidance (call it once per model, before the first prompt " +
            "for it). Describe the subject, style, lighting, composition and colors concretely; don't use a negative prompt unless the guide says so.\n" +
            "- Sizes: leave `Width` and `Height` out for the model's default; otherwise both, within the limits listed (they are rounded to what the model " +
            "accepts; a size beyond the limits is changed to the nearest one, the result's `Note` says so: scale the picture afterwards). A model's best sizes give the best quality.\n" +
            "- `Seed`: leave it out for a random seed (every result tells the one used). Several variants: call again with the default (random) seed; " +
            "to make small changes to a result keep its seed. Audio and video: `Duration` is a maximum or the wanted length, per the model.\n" +
            "- Reference images (edits, a new image in the style of another, an image to animate, the picture of a 3D model, a voice to clone): give their " +
            "urls in `References`. An edit workflow needs the image itself, say what to change.\n" +
            "- Check every image with `ComfyLookAt(url, question)` (your own model sees it) before you deliver it: the subject, cut off parts, " +
            "artifacts, text, a clean transparent edge. Fix what is broken with a new prompt (or another seed) and look again; only a second look after a big change. " +
            "**Make as many as the query asks for, no more:** what is a matter of taste, or a detail that isn't quite as ordered, goes into your answer and the one that ordered it decides. " +
            "An image can be changed once within a query. When the query asks for several candidates, don't repair them: one good one is enough, say what is wrong with each. " +
            "Audio, video and 3D can't be looked at: report what you can't verify.\n" +
            "- A tool that fails (a missing capability, a too long duration) says why: change the request, don't repeat it.\n" +
            "- Answer with the file urls, what each is (workflow, seed, size or length) and what remains wrong.\n\n" +
            "## Files go by url\n\n" +
            "- Inputs (references) and results are urls; results go to the chat's file store. Pass urls on, never a file's content or a data url.\n" +
            "- Answer only the urls of the results that are used.";

        const String SvgPrompt =
            "\n\n## Svg images\n\n" +
            "- `ComfySvg` redraws one picture as an svg. It takes no prompt: the picture decides the result. Use a sharp picture where the subject fills the " +
            "frame, with a long side of 1024 to 2048 pixels.\n" +
            "- `Temperature`: 0 to 0.3 for logos, icons, diagrams, charts and text; 0.5 to 0.8 for photos, painted or rendered art and natural scenes. At 0 the same picture always " +
            "gives the same svg, so to retry set a temperature above 0 (a new seed then gives a new result) or improve the picture.\n" +
            "- Transparent parts of the picture become white in the svg: say so when a transparent svg was asked for.\n";

        const String SvgFromTextPrompt =
            "- An svg from a description: first make the picture with `ComfyImage` (flat vector style, solid colors, few bold shapes with crisp edges, a plain " +
            "background, text in quotes; no gradients, textures, shadows or `Transparent`), look at it, then give its url to `ComfySvg`. For a set make all " +
            "pictures first, then all svg images (one model switch).\n";
    }

    /// <summary>
    /// The tools of the ComfyUI agents (one instance: the AI service keeps a tool by its name), each call finds its agent by the chat of its tool context
    /// </summary>
    public sealed class ComfyUiAgentTools
    {
        ComfyUiAgentTools()
        {
        }

        /// <summary>
        /// The instance the tools are called on
        /// </summary>
        public static readonly ComfyUiAgentTools Instance = new();

        static MethodInfo M(String name) => typeof(ComfyUiAgentTools).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);

        internal static readonly MethodInfo Method_Image = M(nameof(Image));
        internal static readonly MethodInfo Method_Video = M(nameof(Video));
        internal static readonly MethodInfo Method_Music = M(nameof(Music));
        internal static readonly MethodInfo Method_Sound = M(nameof(Sound));
        internal static readonly MethodInfo Method_Speech = M(nameof(Speech));
        internal static readonly MethodInfo Method_Model3D = M(nameof(Model3D));
        internal static readonly MethodInfo Method_Svg = M(nameof(Svg));
        internal static readonly MethodInfo Method_WorkflowInfo = M(nameof(WorkflowInfo));
        internal static readonly MethodInfo Method_Status = M(nameof(Status));
        internal static readonly MethodInfo Method_LookAt = M(nameof(LookAt));

        /// <summary>
        /// An agent's chat: its template, AI service and the task types it may use
        /// </summary>
        internal sealed class Context(ComfyUiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, HashSet<ComfyTaskTypes> types)
        {
            public readonly ComfyUiAgentTemplate Template = template;
            public readonly AiServiceBase Service = service;
            public readonly AiChatSessionBase Session = session;
            public readonly HashSet<ComfyTaskTypes> Types = types;

            readonly Lock RepairLock = new();
            /// <summary>How many times each image of the current query was repaired, by its url</summary>
            readonly Dictionary<String, int> Repairs = new(StringComparer.Ordinal);
            int RepairQuery;

            /// <summary>
            /// The repairs that an image made from these references has behind it. An image from the references of the query itself has none
            /// </summary>
            /// <param name="references">The urls of the reference images</param>
            /// <returns>0 for a new image, 1 for a changed image of the same query, 2 for a change of a changed one ...</returns>
            public int CountRepairs(String[] references)
            {
                int queries;
                lock (Session.Messages)
                    queries = Session.Messages.Count(x => (x.Flags & ChatMessageFlags.FromAi) == 0);
                lock (RepairLock)
                {
                    //  (the next query can ask for changes of what this one made)
                    if (queries != RepairQuery)
                        Repairs.Clear();
                    RepairQuery = queries;
                    return (references ?? []).Select(x => Repairs.TryGetValue((x ?? "").Trim(), out var n) ? n + 1 : 0).DefaultIfEmpty(0).Max();
                }
            }

            /// <summary>
            /// Remember an image that was made
            /// </summary>
            /// <param name="url">Its url</param>
            /// <param name="repairs">What <see cref="CountRepairs"/> said about its references</param>
            public void Made(String url, int repairs)
            {
                lock (RepairLock)
                    Repairs[url] = repairs;
            }
        }

        /// <summary>
        /// How many times an image can be changed within one query: each takes minutes, and the one that ordered it knows better what matters
        /// </summary>
        const int MostRepairs = 1;

        /// <summary>
        /// The chats of the ComfyUI agents (gone with the chat)
        /// </summary>
        internal static readonly ConditionalWeakTable<IAiChatSession, Context> Sessions = new();

        /// <summary>
        /// What the agents did on a ComfyUI service (ComfyUI keeps no such information for a client): the model last used, when, and the jobs
        /// </summary>
        sealed class Usage
        {
            public readonly Lock Lock = new();
            public String LastWorkflow;
            /// <summary>The last model of each server (by server index), every server has its own memory</summary>
            public readonly Dictionary<int, String> LastModelKeys = [];
            public String LastModel;
            public DateTime LastEnd;
            public int Running;
            public int Done;
            public int Switches;
        }

        static readonly ConditionalWeakTable<ComfyUiService, Usage> Usages = new();

        static AiToolContext ToolContext(HttpServerRequest request)
            => request?.Properties != null && request.Properties.TryGetValue(AiServiceBase.RequestAiToolContext, out var c) ? c as AiToolContext : null;

        static Context Of(HttpServerRequest request, out AiToolContext tc)
        {
            tc = ToolContext(request);
            var s = tc?.Session;
            if (s == null || !Sessions.TryGetValue(s, out var c))
                throw new InvalidOperationException("Only a ComfyUI agent can use this tool");
            return c;
        }

        static String Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>
        /// The model files of a workflow as one key: workflows that load the same files share the loaded model
        /// </summary>
        static String ModelKey(ComfyTaskWorkflow w)
            => w.ModelFiles.Count > 0 ? String.Join('|', w.ModelFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) : w.Name;

        static ComfyTaskWorkflow DefaultOf(ComfyUiService comfy, ComfyTaskTypes type)
        {
            var name = comfy.GetDefaultWorkflow(type);
            return name == null ? null : comfy.GetTaskWorkflow(name);
        }

        /// <summary>
        /// The workflow of a task that makes a transparent result: the default one when it does, else the first that does (null if none)
        /// </summary>
        static String TransparentWorkflow(ComfyUiService comfy, ComfyTaskTypes type)
        {
            bool Can(String name)
            {
                var w = name == null ? null : comfy.GetTaskWorkflow(name);
                return w != null && w.Supports(ComfyTaskWorkflow.PTransparent);
            }
            bool True(String name) => ComfyWorkflowCapsStore.GetEffective(name).TrueTransparency;
            var def = comfy.GetDefaultWorkflow(type);
            if (Can(def) && True(def))
                return null;
            var all = comfy.GetWorkflows(type).Where(Can).ToArray();
            var pick = all.FirstOrDefault(True);
            if (pick != null)
                return pick;
            return Can(def) ? null : all.FirstOrDefault();
        }

        static async Task<MemoryFile[]> LoadFiles(String[] urls, bool images, HttpServerRequest request)
        {
            var list = new List<MemoryFile>();
            foreach (var u in urls ?? [])
            {
                if (String.IsNullOrWhiteSpace(u))
                    continue;
                var f = await AiImageTools.LoadImage(u.Trim(), request).ConfigureAwait(false);
                if (images)
                {
                    var mime = AiImageTools.GetImageMime(f.Data);
                    if (mime == null)
                        throw new ArgumentException(u.ToQuoted() + " isn't an image");
                    f = new MemoryFile(f.Name, mime, f.Data);
                }
                list.Add(f);
            }
            return list.ToArray();
        }

        static String FileName(String name, String prompt, String fallback, String mime, String workflow)
        {
            var n = String.IsNullOrWhiteSpace(name) ? prompt : name;
            var sb = new StringBuilder();
            foreach (var ch in n ?? "")
            {
                if (Char.IsLetterOrDigit(ch) && ch < 128)
                    sb.Append(ch);
                else if (sb.Length > 0 && sb[^1] != '_')
                    sb.Append('_');
                if (sb.Length >= 40)
                    break;
            }
            var s = sb.ToString().Trim('_');
            if (s.Length == 0)
                s = fallback;
            String ext;
            if (MimeTypeMap.TryGetExtensions(mime ?? "", out var xs) && xs.Count > 0)
                ext = xs[0];
            else
                ext = "bin";
            return s + "." + ext.TrimStart('.');
        }

        /// <summary>
        /// Run a task and store the file
        /// </summary>
        static async Task<ComfyGenerated> Run(Context c, ComfyParams p, String name, String fallbackName, HttpServerRequest request, AiToolContext tc)
        {
            var type = p.TaskType;
            if (!c.Types.Contains(type))
                throw new InvalidOperationException("This agent can't make " + type + " (not available)");
            var comfy = c.Template.Comfy;
            if (String.IsNullOrWhiteSpace(p.Workflow))
                p.Workflow = null;
            else
            {
                var w0 = comfy.GetTaskWorkflow(p.Workflow.Trim());
                if (w0 == null || w0.Type != type)
                    throw new ArgumentException("No " + type + " workflow named " + p.Workflow.ToQuoted() + ". Available: " + String.Join(", ", comfy.GetWorkflows(type)));
                p.Workflow = w0.Name;
            }
            if (p.Workflow == null && p is IVisualComfyParams v && v.Transparent)
                p.Workflow = TransparentWorkflow(comfy, type);
            var wf = p.Workflow == null ? DefaultOf(comfy, type) : comfy.GetTaskWorkflow(p.Workflow);
            if (wf == null)
                throw new InvalidOperationException("The server has no " + type + " workflow");
            var note = FitSize(p as IVisualComfyParams, ComfyWorkflowCapsStore.GetEffective(wf.Name));
            var key = ModelKey(wf);
            var u = Usages.GetOrCreateValue(comfy);
            bool switched;
            lock (u.Lock)
                ++u.Running;
            var watch = Stopwatch.StartNew();
            ComfyResult r;
            try
            {
                r = await comfy.RunTask(p).ConfigureAwait(false);
            }
            finally
            {
                lock (u.Lock)
                    --u.Running;
            }
            watch.Stop();
            lock (u.Lock)
            {
                switched = u.LastModelKeys.TryGetValue(r.ServerIndex, out var last) && last != key;
                if (r.ServerIndex > 0)
                    u.LastModelKeys[r.ServerIndex] = key;
                u.LastWorkflow = wf.Name;
                u.LastModel = wf.ModelName;
                u.LastEnd = DateTime.UtcNow;
                if (r.IsSuccess)
                    ++u.Done;
                if (switched)
                    ++u.Switches;
            }
            if (!r.IsSuccess || r.Data == null || r.Data.Length == 0)
                throw new InvalidOperationException("The " + type + " couldn't be created: " + (r.Error ?? "no result"));
            var data = r.Data;
            if (String.Equals(r.Mime, MimeTypeMap.Png, StringComparison.OrdinalIgnoreCase))
            {
                var source = String.Concat("ComfyUI ", r.Workflow, " seed ", r.Seed.ToString(CultureInfo.InvariantCulture));
                data = AiImageTools.AddPngInfo(data, source, p.Prompt, null, request?.Session?.Auth?.NickName).ToArray();
            }
            var mime = r.Mime ?? "application/octet-stream";
            var url = await c.Service.StoreAgentFile(request, FileName(name, p.Prompt, fallbackName, mime, r.Workflow), mime, data).ConfigureAwait(false);
            return new ComfyGenerated
            {
                Url = url,
                Mime = mime,
                Bytes = data.Length,
                Workflow = r.Workflow,
                Model = wf.ModelName,
                Seed = r.Seed,
                Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
                ModelSwitched = switched,
                Server = r.ServerIndex,
                Note = note,
            };
        }

        /// <summary>
        /// Change a size that the workflow doesn't make to the nearest one it does
        /// </summary>
        /// <returns>What was changed, for the agent; null for nothing</returns>
        static String FitSize(IVisualComfyParams p, ComfyWorkflowCaps caps)
        {
            if (p == null)
                return null;
            int w = p.Width, h = p.Height;
            (p.Width, p.Height) = caps.FitSize(w, h);
            if (p.Width == w && p.Height == h)
                return null;
            var same = Math.Abs(Math.Log((double)p.Width * h / ((double)p.Height * w))) < 0.05;
            return String.Concat("Made at ", p.Width.ToString(), "x", p.Height.ToString(), ": the model doesn't make ", w.ToString(), "x", h.ToString(),
                same ? ". Scale it to the size you need." : ". The shape differs too: crop it to what you need, then scale it.");
        }

        /// <summary>
        /// The svg to png converter of the service manager of an AI service, null if there is none
        /// </summary>
        internal static IFormatConverter SvgConverter(AiServiceBase service)
            => service?.OwnerManager?.GetFormatConverter("svg", "png");

        /// <summary>
        /// Draw an svg to a png for a model to look at, transparency shows as a checker
        /// </summary>
        static async Task<byte[]> DrawSvg(AiServiceBase service, byte[] svg)
        {
            if (SvgConverter(service) == null)
                throw new InvalidOperationException("This app can't draw svg images, so it can't be looked at");
            var png = await service.OwnerManager.Convert(svg, "svg", "png", new ImageConvertOptions { Checker = true }, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            return png.Value.ToArray();
        }

        static void CommonSettings(ComfyParams p, ComfyArgs a)
        {
            p.Prompt = a.Prompt;
            p.Workflow = a.Workflow;
            p.Seed = a.Seed > 0 ? a.Seed : -1;
            p.ServerIndex = a.ServerIndex;
            p.Steps = Math.Max(0, a.Steps);
        }

        static void Size(IVisualComfyParams p, ComfyVisualArgs a)
        {
            if (a.Width > 0 && a.Height > 0)
            {
                p.Width = a.Width;
                p.Height = a.Height;
            }
            else
            {
                p.Width = 0;
                p.Height = 0;
            }
            p.Transparent = a.Transparent;
        }

        static String Required(String prompt)
            => String.IsNullOrWhiteSpace(prompt) ? throw new ArgumentException("No prompt") : prompt;

        /// <summary>
        /// Create an image from a description, or from reference images (an edit, or a new image in their style). The file is attached to the chat.
        /// </summary>
        /// <param name="args">What to make, the size, the transparency, the workflow and the references</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the image, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🖼️")]
        public async Task<ComfyGenerated> Image(ComfyImageArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            Required(args.Prompt);
            var repairs = c.CountRepairs(args.References);
            if (repairs > MostRepairs)
                throw new InvalidOperationException("This image was changed already in this query: deliver the best version you have now and say what is still wrong with it. The one that ordered it decides if it's changed again");
            var refs = await LoadFiles(args.References, true, request).ConfigureAwait(false);
            ComfyParams p;
            if (refs.Length > 0)
            {
                var i = new ImagesToImageParams { Files = refs };
                if (args.NegativePrompt != null)
                    i.NegativePrompt = args.NegativePrompt;
                Size(i, args);
                p = i;
            }
            else
            {
                var i = new TextToImageParams();
                if (args.NegativePrompt != null)
                    i.NegativePrompt = args.NegativePrompt;
                Size(i, args);
                p = i;
            }
            CommonSettings(p, args);
            var made = await Run(c, p, args.Name, "image", request, tc).ConfigureAwait(false);
            c.Made(made.Url, repairs);
            return made;
        }

        /// <summary>
        /// Create a video from a description, or starting from reference images (ex: the first frame). The file is attached to the chat.
        /// Slow (minutes).
        /// </summary>
        /// <param name="args">What to make, the size, the length and the references</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the video, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🎬")]
        public async Task<ComfyGenerated> Video(ComfyVideoArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            Required(args.Prompt);
            var refs = await LoadFiles(args.References, true, request).ConfigureAwait(false);
            ComfyParams p;
            if (refs.Length > 0)
            {
                var i = new ImagesToVideoParams { Files = refs, Duration = Math.Max(0, args.Duration) };
                if (args.NegativePrompt != null)
                    i.NegativePrompt = args.NegativePrompt;
                Size(i, args);
                p = i;
            }
            else
            {
                var i = new TextToVideoParams { Duration = Math.Max(0, args.Duration) };
                if (args.NegativePrompt != null)
                    i.NegativePrompt = args.NegativePrompt;
                Size(i, args);
                p = i;
            }
            CommonSettings(p, args);
            return await Run(c, p, args.Name, "video", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// Create music from a style description and optional lyrics. The file is attached to the chat.
        /// </summary>
        /// <param name="args">The style, the lyrics and the longest length</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the track, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🎵")]
        public async Task<ComfyGenerated> Music(ComfyMusicArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            Required(args.Prompt);
            var p = new TextToMusicParams { Duration = Math.Max(0, args.Duration) };
            if (!String.IsNullOrWhiteSpace(args.Lyrics))
                p.Lyrics = args.Lyrics;
            CommonSettings(p, args);
            return await Run(c, p, args.Name, "music", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// Create a sound effect from a description. The file is attached to the chat.
        /// </summary>
        /// <param name="args">The description and the longest length</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the sound, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🔉")]
        public async Task<ComfyGenerated> Sound(ComfySoundArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            Required(args.Prompt);
            var p = new TextToSoundParams { Duration = Math.Max(0, args.Duration) };
            CommonSettings(p, args);
            return await Run(c, p, args.Name, "sound", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// Create speech: the text is spoken, optionally in a described voice or in the voice of a reference recording. The file is attached to the chat.
        /// </summary>
        /// <param name="args">The text to speak, the voice and the reference voice</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the speech, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🗣️")]
        public async Task<ComfyGenerated> Speech(ComfySpeechArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            Required(args.Prompt);
            var p = new TextToSpeechParams { Duration = Math.Max(0, args.Duration) };
            if (!String.IsNullOrWhiteSpace(args.Voice))
                p.Voice = args.Voice;
            var refs = await LoadFiles(args.References, false, request).ConfigureAwait(false);
            if (refs.Length > 0)
                p.Files = refs;
            CommonSettings(p, args);
            return await Run(c, p, args.Name, "speech", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// Create a textured 3D model (a glb file) from one or more reference images of the object (best: one object on a plain or transparent
        /// background, seen from the front or three quarters). The file is attached to the chat. Slow.
        /// </summary>
        /// <param name="args">The reference images and the model settings</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the model, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("🧊")]
        public async Task<ComfyGenerated> Model3D(ComfyModel3DArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            var refs = await LoadFiles(args.References, true, request).ConfigureAwait(false);
            if (refs.Length == 0)
                throw new ArgumentException("At least one reference image is required");
            var p = new ImagesTo3DParams
            {
                Files = refs,
                TextureSize = Math.Max(0, args.TextureSize),
                FaceCount = Math.Max(0, args.FaceCount),
                RemoveBackground = args.RemoveBackground,
            };
            CommonSettings(p, args);
            p.Prompt = String.IsNullOrWhiteSpace(args.Prompt) ? null : args.Prompt;
            return await Run(c, p, args.Name, "model", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// Redraw an image as an svg (vector) image with named groups and real text: a logo, an icon, a diagram, a chart, an illustration or a photo.
        /// There is no prompt, the picture decides the result. The file is attached to the chat. Takes seconds for a simple picture, 5 minutes or more for a detailed painted one (where parts can be missing: look at the result).
        /// </summary>
        /// <param name="args">The image and the settings</param>
        /// <param name="request">The request</param>
        /// <returns>The url of the svg, the workflow and seed that made it and if the model had to be switched</returns>
        [AiTool("✒️")]
        public async Task<ComfyGenerated> Svg(ComfySvgArgs args, HttpServerRequest request)
        {
            var c = Of(request, out var tc);
            ArgumentNullException.ThrowIfNull(args);
            var files = await LoadFiles([args.Image], true, request).ConfigureAwait(false);
            if (files.Length == 0)
                throw new ArgumentException("No image url");
            var p = new ImageToSvgParams
            {
                Files = files,
                Workflow = args.Workflow,
                Seed = args.Seed > 0 ? args.Seed : -1,
                ServerIndex = args.ServerIndex,
                Temperature = args.Temperature,
                MaxTokens = Math.Max(0, args.MaxTokens),
                CropToAspect = args.CropToAspect,
            };
            var name = String.IsNullOrWhiteSpace(args.Name) ? System.IO.Path.GetFileNameWithoutExtension(files[0].Name) : args.Name;
            return await Run(c, p, name, "image", request, tc).ConfigureAwait(false);
        }

        /// <summary>
        /// The details of a workflow of the server: what it makes, its model, its capabilities (the longest audio or video, sizes, transparency)
        /// and how to write a prompt for its model. Call it once per model before writing prompts for it. Without a name: every workflow of this agent
        /// in one line.
        /// </summary>
        /// <param name="name">The workflow name (case insensitive), empty for the list of all workflows</param>
        /// <param name="request">The request</param>
        /// <returns>The details</returns>
        public ComfyWorkflowDetails WorkflowInfo(String name, HttpServerRequest request)
        {
            var c = Of(request, out _);
            var comfy = c.Template.Comfy;
            if (String.IsNullOrWhiteSpace(name))
            {
                var sb = new StringBuilder();
                foreach (var type in Enum.GetValues<ComfyTaskTypes>())
                {
                    if (!c.Types.Contains(type))
                        continue;
                    sb.Append('\n').Append(type).Append(":\n");
                    foreach (var n in comfy.GetWorkflows(type))
                    {
                        var w = comfy.GetTaskWorkflow(n);
                        if (w != null)
                            sb.Append(ComfyUiAgent.WorkflowLine(comfy, w)).Append('\n');
                    }
                }
                return new ComfyWorkflowDetails { Notes = sb.ToString().Trim() };
            }
            var wf = comfy.GetTaskWorkflow(name.Trim());
            if (wf == null || !c.Types.Contains(wf.Type))
                throw new ArgumentException("No workflow named " + name.ToQuoted() + " (use the name of ComfyWorkflowInfo without a name)");
            var caps = ComfyWorkflowCapsStore.GetEffective(wf.Name);
            var guide = wf.GetPromptEnhancement() ?? "";
            var how = Section(guide, "# How to write the prompt", "\n# ");
            var neg = Section(guide, "# Negative prompt", "\n# ");
            var tr = Section(guide, "# Transparency", "\n# ");
            var set = Section(guide, "# Settings", "\n# ");
            var g = new StringBuilder();
            if (!String.IsNullOrWhiteSpace(how))
                g.Append(how.Trim());
            if (!String.IsNullOrWhiteSpace(neg))
                g.Append("\n\nNegative prompt: ").Append(neg.Trim());
            if (!String.IsNullOrWhiteSpace(tr))
                g.Append("\n\nTransparency: ").Append(tr.Trim());
            if (!String.IsNullOrWhiteSpace(set))
                g.Append("\n\nSettings: ").Append(set.Trim());
            return new ComfyWorkflowDetails
            {
                Name = wf.Name,
                Type = wf.Type,
                IsDefault = String.Equals(comfy.GetDefaultWorkflow(wf.Type), wf.Name, StringComparison.OrdinalIgnoreCase),
                Model = wf.ModelName,
                Parameters = wf.Parameters.ToArray(),
                ReferenceFiles = wf.FileCount,
                Weights = wf.Weights.ToArray(),
                Transparency = ComfyWorkflowCaps.IsVisual(wf.Type) ? ComfyUiAgent.TransparencyOf(wf, caps) : null,
                Caps = caps,
                Notes = caps.Notes,
                PromptGuide = g.Length > 0 ? g.ToString() : guide,
            };
        }

        static String Section(String text, String heading, String next)
        {
            var i = text.IndexOf(heading, StringComparison.Ordinal);
            if (i < 0)
                return null;
            i += heading.Length;
            var e = text.IndexOf(next, i, StringComparison.Ordinal);
            return e < 0 ? text[i..] : text[i..e];
        }

        /// <summary>
        /// What is known about the model that is loaded: the workflow and model of the last job, how long ago it finished, the jobs running now and
        /// how many models switches there were. Only the jobs of this server process are known (ComfyUI doesn't tell a client what is in its memory).
        /// Switching models takes tens of seconds to minutes: check this before you pick a workflow.
        /// </summary>
        /// <param name="request">The request</param>
        /// <returns>The status</returns>
        public ComfyStatusInfo Status(HttpServerRequest request)
        {
            var c = Of(request, out _);
            var u = Usages.GetOrCreateValue(c.Template.Comfy);
            var servers = c.Template.Comfy.GetServerInfos();
            lock (u.Lock)
            {
                return new ComfyStatusInfo
                {
                    LastWorkflow = u.LastWorkflow,
                    LastModel = u.LastModel,
                    SecondsSinceLastJob = u.LastWorkflow == null ? 0 : Math.Round((DateTime.UtcNow - u.LastEnd).TotalSeconds),
                    RunningJobs = u.Running,
                    CompletedJobs = u.Done,
                    ModelSwitches = u.Switches,
                    Servers = servers,
                    Note = u.LastWorkflow == null
                        ? "No job has run yet: the first one loads its model (slow)."
                        : "The model of " + u.LastWorkflow.ToQuoted() + " is probably still loaded: another workflow with the same model is fast, a different model is slow.",
                };
            }
        }

        /// <summary>
        /// Look at an image (an svg is drawn first) with your own model and get an answer to a question about it
        /// </summary>
        /// <param name="args">The url of the image and the question</param>
        /// <param name="request">The request</param>
        /// <returns>The model's answer</returns>
        [AiTool("👀")]
        public async Task<String> LookAt(ComfyLookAtArgs args, HttpServerRequest request)
        {
            var c = Of(request, out _);
            ArgumentNullException.ThrowIfNull(args);
            if (String.IsNullOrWhiteSpace(args.Url))
                throw new ArgumentException("No image url");
            var f = await AiImageTools.LoadImage(args.Url.Trim(), request).ConfigureAwait(false);
            if (ComfySvg.IsSvg(f.Data))
            {
                var png = await DrawSvg(c.Service, f.Data).ConfigureAwait(false);
                return await AgentLook.Ask(c.Service, c.Session.Model, png, MimeTypeMap.Png, "an svg image made by a ComfyUI model from a picture", args.Question, request).ConfigureAwait(false);
            }
            var mime = AiImageTools.GetImageMime(f.Data) ?? f.Mime;
            return await AgentLook.Ask(c.Service, c.Session.Model, f.Data, mime, "an image made by a ComfyUI model", args.Question, request).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The arguments of ComfySvg
    /// </summary>
    public sealed class ComfySvgArgs
    {
        /// <summary>The url of the image to redraw (png, jpg or webp): sharp, cropped to the subject, a long side of 1024 to 2048 pixels</summary>
        public String Image;

        /// <summary>A name for the file (words, no extension), empty to take it from the image</summary>
        public String Name;

        /// <summary>The workflow to use (its name from the list), empty for the default one</summary>
        public String Workflow;

        /// <summary>0 to 0.3 for logos, icons, diagrams, charts and text (exact), 0.5 to 0.8 for photos, painted or rendered art and natural scenes; -1 for the workflow's default</summary>
        public double Temperature = -1;

        /// <summary>The seed, 0 or less for a random one; only makes a difference with a Temperature above 0</summary>
        public long Seed;

        /// <summary>The ComfyUI server to use (1 is the first), only when a certain one is asked for. 0 (the default), or a server that isn't online: the best one is selected</summary>
        [AiOptional]
        public int ServerIndex;

        /// <summary>The longest svg in tokens, 0 for the workflow's default (leave it out: what doesn't fit is missing in the svg)</summary>
        public int MaxTokens;

        /// <summary>True for an svg with the aspect ratio of the image, false for the model's square canvas with margins</summary>
        public bool CropToAspect = true;
    }

    /// <summary>
    /// The arguments of every creation tool
    /// </summary>
    public class ComfyArgs
    {
        /// <summary>What to make, written for the model of the workflow (see ComfyWorkflowInfo). For speech: the text to speak. For music: the style.</summary>
        public String Prompt;

        /// <summary>A name for the file (words, no extension), empty to take it from the prompt</summary>
        public String Name;

        /// <summary>The workflow to use (its name from the list), empty for the default one of the task (or the one that makes transparency when Transparent is true)</summary>
        public String Workflow;

        /// <summary>The seed, 0 or less for a random one (every result tells its seed; the same seed and settings give the same result)</summary>
        public long Seed;

        /// <summary>The ComfyUI server to use (1 is the first), only when a certain one is asked for. 0 (the default), or a server that isn't online: the best one is selected</summary>
        [AiOptional]
        public int ServerIndex;

        /// <summary>The number of steps, 0 for the model's default (leave it out unless the guide says)</summary>
        public int Steps;
    }

    /// <summary>
    /// The arguments of the tools that make images and videos
    /// </summary>
    public class ComfyVisualArgs : ComfyArgs
    {
        /// <summary>The width in pixels; set both Width and Height or none (the model's default size). A size the model doesn't make is changed to the nearest one</summary>
        public int Width;

        /// <summary>The height in pixels; set both Width and Height or none (the model's default size)</summary>
        public int Height;

        /// <summary>True for a transparent background: only a workflow that is marked as making transparency can (the tool picks one); don't write about transparency in the prompt</summary>
        public bool Transparent;

        /// <summary>What to avoid, ex: "blurry, watermark"; empty to use the workflow's default; only used by models that have a negative prompt</summary>
        public String NegativePrompt;

        /// <summary>Urls of reference images (an image to edit, to take the style from, to animate); with them the reference workflows are used</summary>
        public String[] References;
    }

    /// <summary>
    /// The arguments of ComfyImage
    /// </summary>
    public sealed class ComfyImageArgs : ComfyVisualArgs
    {
    }

    /// <summary>
    /// The arguments of ComfyVideo
    /// </summary>
    public sealed class ComfyVideoArgs : ComfyVisualArgs
    {
        /// <summary>The length in seconds, 0 for the model's default; a maximum, a longer one than the model makes is refused</summary>
        public double Duration;
    }

    /// <summary>
    /// The arguments of ComfyMusic
    /// </summary>
    public sealed class ComfyMusicArgs : ComfyArgs
    {
        /// <summary>The lyrics with section markers, ex: "[verse]\nFirst line\n\n[chorus]\nChorus line"; empty for none (the model's default)</summary>
        public String Lyrics;

        /// <summary>The longest length in seconds (the song may end sooner), 0 for the model's default</summary>
        public double Duration;
    }

    /// <summary>
    /// The arguments of ComfySound
    /// </summary>
    public sealed class ComfySoundArgs : ComfyArgs
    {
        /// <summary>The longest length in seconds, 0 for the model's default</summary>
        public double Duration;
    }

    /// <summary>
    /// The arguments of ComfySpeech
    /// </summary>
    public sealed class ComfySpeechArgs : ComfyArgs
    {
        /// <summary>A description of the voice, ex: "female, warm, british accent"; empty for the model's default</summary>
        public String Voice;

        /// <summary>Urls of a recording of the voice to clone (only for a voice clone workflow)</summary>
        public String[] References;

        /// <summary>The longest length in seconds, 0 for the model's default</summary>
        public double Duration;
    }

    /// <summary>
    /// The arguments of Comfy3D
    /// </summary>
    public sealed class ComfyModel3DArgs : ComfyArgs
    {
        /// <summary>Urls of the reference images of the object (at least one)</summary>
        public String[] References;

        /// <summary>The size of the (square) textures in pixels, ex: 2048; 0 for the model's default</summary>
        public int TextureSize;

        /// <summary>The most faces of the mesh, ex: 100000; 0 for the model's default</summary>
        public int FaceCount;

        /// <summary>True to remove the background of the image first; false when the image already has a plain or transparent background</summary>
        public bool RemoveBackground = true;
    }

    /// <summary>
    /// An image to look at (ComfyLookAt)
    /// </summary>
    public sealed class ComfyLookAtArgs
    {
        /// <summary>The url of the image (a result's url)</summary>
        public String Url;

        /// <summary>The question about the picture, ex: "Is the sword whole and the background transparent? Is anything cut off?"</summary>
        public String Question;
    }

    /// <summary>
    /// A file that was created
    /// </summary>
    public sealed class ComfyGenerated
    {
        /// <summary>The url of the file (attached to the chat)</summary>
        public String Url;

        /// <summary>The mime type of the file</summary>
        public String Mime;

        /// <summary>The size of the file in bytes</summary>
        public long Bytes;

        /// <summary>The workflow that made it</summary>
        public String Workflow;

        /// <summary>The model of the workflow</summary>
        public String Model;

        /// <summary>The seed that was used</summary>
        public long Seed;

        /// <summary>How long it took in seconds</summary>
        public double Seconds;

        /// <summary>What differs from what was asked for, ex: another size; null for nothing</summary>
        public String Note;

        /// <summary>True if the server used another model before this one (the switch is part of the time)</summary>
        public bool ModelSwitched;

        /// <summary>The index of the ComfyUI server that made it (another one than the asked for if that wasn't online)</summary>
        public int Server;
    }

    /// <summary>
    /// The details of a workflow (ComfyWorkflowInfo)
    /// </summary>
    public sealed class ComfyWorkflowDetails
    {
        /// <summary>The workflow name, use it as Workflow</summary>
        public String Name;

        /// <summary>The task it performs</summary>
        public ComfyTaskTypes Type;

        /// <summary>True if it is used when no Workflow is given</summary>
        public bool IsDefault;

        /// <summary>The model (family), may be empty</summary>
        public String Model;

        /// <summary>The parameters the workflow respects (the others are ignored), ex: Prompt, Width, Transparent, Seed</summary>
        public String[] Parameters;

        /// <summary>The number of reference files the workflow uses</summary>
        public int ReferenceFiles;

        /// <summary>The number formats of the model weights, ex: NVFP4 (slow on a server that has it in AvoidWeights)</summary>
        public String[] Weights;

        /// <summary>What it does for a transparent request (images and video), empty for the others</summary>
        public String Transparency;

        /// <summary>The capabilities: the longest audio or video, the size limits and best sizes, true transparency</summary>
        public ComfyWorkflowCaps Caps;

        /// <summary>Notes about the model (what it is best at); for no name: the list of the workflows</summary>
        public String Notes;

        /// <summary>How to write a prompt for the model of the workflow</summary>
        public String PromptGuide;
    }

    /// <summary>
    /// What is known about the loaded model (ComfyStatus)
    /// </summary>
    public sealed class ComfyStatusInfo
    {
        /// <summary>The workflow of the last job, empty if none ran</summary>
        public String LastWorkflow;

        /// <summary>The model of the last job</summary>
        public String LastModel;

        /// <summary>Seconds since the last job finished</summary>
        public double SecondsSinceLastJob;

        /// <summary>The number of jobs running now</summary>
        public int RunningJobs;

        /// <summary>The number of jobs that were completed</summary>
        public int CompletedJobs;

        /// <summary>The number of times a job used another model than the one before on its server</summary>
        public int ModelSwitches;

        /// <summary>The ComfyUI servers: which are online, their jobs and loaded models</summary>
        public ComfyServerInfo[] Servers;

        /// <summary>What it means</summary>
        public String Note;
    }
}
