using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// The template of a Blender agent (<see cref="BlenderAgent"/>): the Blender service it works with and what the app adds to it (its own
    /// instructions and tools). Register it with <c>AddAgentTemplate&lt;BlenderAgent&gt;(new BlenderAgentTemplate(blender) { ... })</c> on an
    /// AI service or a chat.
    /// </summary>
    public class BlenderAgentTemplate : AiAgentTemplate
    {
        /// <summary>
        /// The template id used when <see cref="AiAgentTemplate.Id"/> isn't set
        /// </summary>
        public const String DefaultId = "blender";

        /// <summary>
        /// The description used when <see cref="AiAgentTemplate.Description"/> isn't set
        /// </summary>
        public const String DefaultDescription = "Models, lights and renders 3D objects in a headless Blender of its own (its scene kept between queries) and answers with the urls of the rendered images. Query it with what to make, the size in pixels, the camera angle and the look; one object or part per render when the parts move separately.";

        /// <summary>
        /// Create a template with the default id and description
        /// </summary>
        /// <param name="blender">The Blender service the agents work with</param>
        public BlenderAgentTemplate(BlenderService blender)
        {
            Blender = blender ?? throw new ArgumentNullException(nameof(blender));
            Id = DefaultId;
            Description = DefaultDescription;
        }

        /// <summary>
        /// The Blender service the agents work with (each agent has a scene of its own: its chat's)
        /// </summary>
        public readonly BlenderService Blender;

        /// <summary>
        /// True to give the agents the export tool (BlenderExport: GLB, FBX, OBJ etc), false for renders only
        /// </summary>
        public bool Export;

        /// <summary>
        /// True to give the agents the Python tool (BlenderPython) and the one that loads files for it (BlenderLoadFile)
        /// </summary>
        public bool Code = true;

        /// <summary>
        /// The auth tokens a user also needs to run Python through an agent (comma separated, any one is enough), null for none: the Blender
        /// service's CodeAuth always applies
        /// </summary>
        public String CodeAuth = "";

        /// <summary>
        /// Instructions of the app, appended to the agent's system prompt (what the renders are for, how to deliver them), may be null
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
    /// An agent that models, lights and renders in Blender (<see cref="BlenderService"/>): it has the Blender tools, a scene of its own (its
    /// chat's, kept between queries) and can look at its renders with its own model.
    /// Not tied to an app: the template adds the app's instructions and tools.
    /// </summary>
    public sealed class BlenderAgent : BaseAiAgent
    {
        /// <inheritdoc />
        public override bool Init(AiAgentTemplate template, AiServiceBase service, AiChatSessionBase session, AiAgentOptions options)
        {
            var t = template as BlenderAgentTemplate ?? throw new InvalidOperationException("The agent " + Id + " has no Blender template");
            t.OnInit?.Invoke(service, session, this, options);
            foreach (var m in AiTool.GetToolMethods(typeof(BlenderService)))
            {
                if (m.Name == nameof(BlenderService.GetStatus))
                    continue;
                if (m.Name == nameof(BlenderService.Export) && !t.Export)
                    continue;
                //  (Python goes through the agent's own tool: it checks the template's CodeAuth too)
                if (m.Name == nameof(BlenderService.ExecuteCode) || m.Name == nameof(BlenderService.LoadFile))
                    continue;
                session.AddTool(t.Blender, m, "Blender" + m.Name);
            }
            BlenderAgentTools.Sessions.AddOrUpdate(session, new BlenderAgentTools.Context(t, service, session));
            session.AddTool(BlenderAgentTools.Instance, BlenderAgentTools.Method_LookAt, "BlenderLookAt");
            if (t.Code)
            {
                session.AddTool(BlenderAgentTools.Instance, BlenderAgentTools.Method_Python, "BlenderPython");
                session.AddTool(BlenderAgentTools.Instance, BlenderAgentTools.Method_LoadFile, "BlenderLoadFile");
            }
            if (t.Tools != null)
                foreach (var (target, method, name) in t.Tools)
                    session.AddTool(target, method, name);
            Prompt = BuildPrompt(t);
            return true;
        }

        String Prompt;

        /// <inheritdoc />
        public override String GetSystemPrompt(HttpSession session) => Prompt;

        static String BuildPrompt(BlenderAgentTemplate t)
        {
            var sb = new StringBuilder(BasePrompt);
            if (t.Code)
                sb.Append(CodePrompt);
            if (t.Export)
                sb.Append("- `BlenderExport`: the scene (or objects) as a model file (GLB, FBX, OBJ ...).\n");
            if (!String.IsNullOrWhiteSpace(t.Instructions))
                sb.Append("\n\n## The app\n\n").Append(t.Instructions.Trim());
            return AiTools.MinimizePrompt(sb.ToString());
        }

        const String BasePrompt =
            "You model, light and render 3D objects in Blender (headless, a scene of your own kept between queries; meters, Z up).\n\n" +
            "## How to work\n\n" +
            "- Start a new object with `BlenderNewScene` (empty) unless the query builds on the current scene.\n" +
            "- Build from primitives (`BlenderCreateObject`), shape them (`BlenderModifyObject`: location, rotation, scale, parent) and give each " +
            "part a material (`BlenderSetMaterial`: base color, metallic, roughness, emission, transmission); smooth, bevelled shapes read best.\n" +
            "- Light like a product studio: a key light, a softer fill, a rim light from behind for a bright edge; aim lights and the camera at " +
            "the object (LookAt).\n" +
            "- Render with `BlenderRender` at the size asked for, `Transparent: true` for an object alone (a png with alpha), the camera framing " +
            "the object (`FrameCamera: true`) at the angle asked for. EEVEE for speed, CYCLES with 32-64 samples only for the final image when " +
            "glass, gems or metal need it.\n" +
            "- Render every part that moves on its own separately (hide the other parts), each alone on a transparent background.\n" +
            "- Look at a render with `BlenderLookAt(url, question)` before delivering it (your own model sees the picture); fix what is wrong " +
            "(shape, material, light, framing, cut off parts) and render again.\n" +
            "- Inspect with `BlenderGetSceneInfo` and `BlenderGetObjectInfo`; remove parts with `BlenderDeleteObjects`.\n\n" +
            "## Files go by url\n\n" +
            "- Every render and export comes back as a url (a file of the chat's file store): pass urls on (to your answer, to other tools), " +
            "never a file's content.\n" +
            "- Answer only the urls of the files that are used.\n\n" +
            "## Tools beyond the above\n\n";

        const String CodePrompt =
            "- `BlenderPython`: Python (bpy) for anything the tools can't do (modifiers, curves, booleans, node materials, bevels). It " +
            "needs a permission some users lack: if it's refused, use the other tools.\n" +
            "- `BlenderLoadFile(url)`: an image or model file given by url (a texture, a reference picture, a glb / gltf / obj / fbx / stl to " +
            "import) as a local path for `BlenderPython`, ex: `bpy.data.images.load(path)` for an image texture, " +
            "`bpy.ops.import_scene.gltf(filepath=path)` or `bpy.ops.wm.obj_import(filepath=path)` for a model.\n";
    }

    /// <summary>
    /// The tools of the Blender agents besides the Blender service's (one instance: the AI service keeps a tool by its name)
    /// </summary>
    public sealed class BlenderAgentTools
    {
        BlenderAgentTools()
        {
        }

        /// <summary>
        /// The instance the tools are called on
        /// </summary>
        public static readonly BlenderAgentTools Instance = new();

        internal static readonly MethodInfo Method_LookAt = typeof(BlenderAgentTools).GetMethod(nameof(LookAt), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_Python = typeof(BlenderAgentTools).GetMethod(nameof(Python), BindingFlags.Public | BindingFlags.Instance);
        internal static readonly MethodInfo Method_LoadFile = typeof(BlenderAgentTools).GetMethod(nameof(LoadFile), BindingFlags.Public | BindingFlags.Instance);

        /// <summary>
        /// An agent's chat and its AI service
        /// </summary>
        internal sealed class Context(BlenderAgentTemplate template, AiServiceBase service, AiChatSessionBase session)
        {
            public readonly BlenderAgentTemplate Template = template;
            public readonly AiServiceBase Service = service;
            public readonly AiChatSessionBase Session = session;
        }

        /// <summary>
        /// The chats of the Blender agents (gone with the chat)
        /// </summary>
        internal static readonly ConditionalWeakTable<IAiChatSession, Context> Sessions = new();

        /// <summary>
        /// Look at an image (a render) with your own model and get an answer to a question about it
        /// </summary>
        /// <param name="args">The url of the image and the question</param>
        /// <param name="request">The request</param>
        /// <returns>The model's answer</returns>
        [AiTool("👀")]
        public async Task<String> LookAt(BlenderLookAtArgs args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var c = Of(request);
            if (String.IsNullOrWhiteSpace(args.Url))
                throw new ArgumentException("No image url");
            var f = await AiImageTools.LoadImage(args.Url.Trim(), request).ConfigureAwait(false);
            var mime = AiImageTools.GetImageMime(f.Data) ?? f.Mime;
            return await AgentLook.Ask(c.Service, c.Session.Model, f.Data, mime, "a render of a Blender scene", args.Question, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Execute Python code in Blender (bpy) for anything the other tools can't do: modifiers, curves, booleans, bevels, node materials,
        /// lighting and world settings. The modules bpy, mathutils and math are imported. Text printed by the code is returned, so is the value
        /// of a variable named "result". Files written to the folder in the variable OUTPUT_DIR are returned as urls. The scene is saved after
        /// the code has run (also if it fails). Prefer bpy.data and direct property access over bpy.ops (operators that need a viewport fail).
        /// </summary>
        /// <param name="p">The code</param>
        /// <param name="request">The request</param>
        /// <returns>The output, the result, any error (with a traceback) and the urls of the files written to OUTPUT_DIR</returns>
        public Task<BlenderCodeResult> Python(BlenderCodeParams p, HttpServerRequest request)
        {
            var c = Of(request);
            var t = c.Template;
            var session = request?.Session;
            //  (the Blender service's own auth of the method, which a direct call skips, and the template's)
            var auths = new[] { t.Blender.MethodAuths.TryGetValue(nameof(BlenderService.ExecuteCode), out var a) ? a : null, t.CodeAuth };
            if (session == null || auths.Any(x => x != null && !SysWeaver.Auth.AuthExt.IsValid(session.Auth, x)))
                throw new UnauthorizedAccessException("This user may not run Python in Blender: use the other tools");
            return t.Blender.ExecuteCode(p, request);
        }

        /// <summary>
        /// Get a file by its url for Blender: an image (a texture, a reference picture) or a model (glb, gltf, obj, fbx, stl, ply) is copied
        /// to a local folder, its path is returned for BlenderPython (ex: bpy.data.images.load(path), bpy.ops.import_scene.gltf(filepath=path)).
        /// The urls of uploaded files, of other tools' results and public http(s) urls can be read.
        /// </summary>
        /// <param name="args">The url of the file</param>
        /// <param name="request">The request</param>
        /// <returns>The local path of the file and its size</returns>
        public Task<String> LoadFile(BlenderLoadFileArgs args, HttpServerRequest request)
        {
            Of(request);
            return Load(args, request, "BlenderPython");
        }

        /// <summary>
        /// Copy a file to a local folder for Python code
        /// </summary>
        /// <param name="args">The url of the file</param>
        /// <param name="request">The request of the tool</param>
        /// <param name="python">The name of the tool that runs the code</param>
        /// <returns>What the tool answers: the local path of the file and its size</returns>
        internal static async Task<String> Load(BlenderLoadFileArgs args, HttpServerRequest request, String python)
        {
            var url = args?.Url?.Trim().Trim('"');
            if (String.IsNullOrEmpty(url))
                throw AiTool.MissingArgument(nameof(args.Url));
            var name = FileNameOf(url);
            var ext = Path.GetExtension(name);
            if (!BlenderService.InputExtensions.Contains(ext))
                throw new ArgumentException("Blender can load " + String.Join(", ", BlenderService.InputExtensions) + " files, not " + (ext.Length > 0 ? ext : "a file without an extension"));
            //  A file of the chat's file store is used where it is (a gltf or obj finds the files it refers to next to it)
            var store = (request.Properties[AiServiceBase.RequestAiToolContext] as IAiToolContext)?.FileStore;
            if ((store != null) && store.IsStoreUrl(url))
            {
                var local = await store.GetLocalPath(url).ConfigureAwait(false);
                if ((local != null) && File.Exists(local))
                    return String.Concat("Loaded ", url, " to ", local, " (", new FileInfo(local).Length.ToString(System.Globalization.CultureInfo.InvariantCulture), " bytes). Use the path in ", python, ", read only.");
            }
            var f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            var data = f.Data;
            if (data == null || data.Length <= 0)
                throw new ArgumentException("The file " + url.ToQuoted() + " is empty");
            if (data.Length > BlenderService.MaxInputBytes)
                throw new ArgumentException("The file " + url.ToQuoted() + " is larger than " + (BlenderService.MaxInputBytes >> 20) + " MB");
            var path = await BlenderService.SaveInput(name, data).ConfigureAwait(false);
            return String.Concat("Loaded ", url, " to ", path, " (", data.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), " bytes). Use the path in ", python, ".");
        }

        /// <summary>
        /// A safe local file name from a url: its last path segment, letters, digits, '-', '_' and '.' only
        /// </summary>
        static String FileNameOf(String url)
        {
            var last = url.Split('?', '#')[0].TrimEnd('/');
            last = last.Substring(last.LastIndexOf('/') + 1);
            var sb = new StringBuilder();
            foreach (var ch in Uri.UnescapeDataString(last))
                if (Char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')
                    sb.Append(ch);
            var s = sb.ToString().TrimStart('.');
            if (s.Length > 80)
                s = s[^80..];
            return s.Length == 0 ? "file" : s;
        }

        static Context Of(HttpServerRequest request)
        {
            var tc = request?.Properties != null && request.Properties.TryGetValue(AiServiceBase.RequestAiToolContext, out var o) ? o as AiToolContext : null;
            if (tc?.Session == null || !Sessions.TryGetValue(tc.Session, out var c))
                throw new InvalidOperationException("Only a Blender agent can use this tool");
            return c;
        }
    }

    /// <summary>
    /// A file to load into Blender (BlenderLoadFile)
    /// </summary>
    public sealed class BlenderLoadFileArgs
    {
        /// <summary>The url of the file: an image (png, jpg, webp, exr, hdr ...) or a model (glb, gltf, obj, fbx, stl, ply)</summary>
        public String Url;
    }

    /// <summary>
    /// An image to look at (BlenderLookAt)
    /// </summary>
    public sealed class BlenderLookAtArgs
    {
        /// <summary>The url of the image (a render's url)</summary>
        public String Url;

        /// <summary>The question about the picture, ex: "Is the crown's gold warm and shiny? Is any part cut off?"</summary>
        public String Question;
    }
}
