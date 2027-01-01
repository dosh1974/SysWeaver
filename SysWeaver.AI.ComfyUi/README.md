# SysWeaver.AI.ComfyUi

[⬆ SysWeaver overview](../README.md)

> Run ComfyUI workflows with typed inputs and outputs through the ComfyUI-Connect REST API, workflows loaded from disc with compiled and cached mappings.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (ComfyUI client) |

## Purpose

Call [ComfyUI](https://github.com/comfyanonymous/ComfyUI) workflows (image, svg, video, audio and 3D generation) as if they were typed methods, using the [ComfyUI-Connect](https://github.com/Good-Dream-Studio/ComfyUI-Connect) REST API: one class describes the inputs, another the outputs, and the mapping to the workflow is generated (as compiled LINQ expressions) and cached the first time a workflow is used with those types.

## How it fits into SysWeaver

`ComfyUiService` is a plain service registered in the manifest; application code gets it from the service manager and calls `RunWorkflow`. It has no dependency on the LLM projects (it only shares the `SysWeaver.AI` namespace).

## Key features

- Workflows are API format JSON files loaded from `WorkflowFolder` (name = file name) and uploaded to the ComfyUI-Connect server on first use (optional); `ReloadWorkflows()` picks up changed files
- `RunWorkflow<T, R>(input, workflowName)`: public fields / properties of `T` map to the inputs of nodes tagged `$tag` in their title, those of `R` to the outputs of nodes tagged `#tag`
- Forgiving name matching (`TagInput`, `Tag` or `Input`; case insensitive, ignoring non letters/digits), explicit mapping with `[ComfyUiName]`, `[ComfyUiIgnore]` to skip a member, and a `bool` named after a tag bypasses that node; unmappable or ambiguous members are reported as warnings
- Automatic annotation of subgraph inputs, using the matching UI format workflow (from `UiWorkflowFolder` or fetched from the ComfyUI server)
- File inputs (`byte[]`, `ComfyUiFile`, `Uri`), enum and nullable inputs (null keeps the workflow default); outputs as bytes or base64 strings, first or all results
- `ComfyUiTypeGenerator` generates the C# source of the input and output types for a workflow (`GetInputOutputTypes`: two sources, `GetSource`: one file with both), optionally with nested types for object inputs (`NestedTypes`) and a base type for the input type (`InputBaseType`); the [ComfyApiToCs](https://github.com/dosh1974/SysWeaver.Tools/blob/main/ComfyApiToCs/README.md) tool converts workflow files to `.cs` files
- Generic task methods that work with any (unannotated) workflow: `TextToImage`, `ImagesToImage`, `TextToVideo`, `ImagesToVideo`, `TextToMusic`, `TextToSpeech`, `TextToSound`, `ImagesTo3D` and `ImageToSvg`, with common parameters (`Prompt`, `NegativePrompt`, `Seed`, `Steps` (0 = the workflow default; several samplers keep their ratio and split samplers their split point), `EnhancePrompt`, `Width` / `Height` / `Transparent`, `Files`, `Duration`, `Lyrics`, `Voice`, for 3D `TextureSize` / `FaceCount` / `RemoveBackground`, and for svg `Temperature` / `MaxTokens` / `CropToAspect`). `AddWorkflows(pathAndMask)` loads and analyzes workflows: the task type is determined from the output and load nodes (audio is classified by names), each parameter is mapped by following the node graph (ex: the prompt is the text that reaches the positive conditioning, links from a resolution node are replaced when a size is given, text combined with the prompt by concatenate / replace nodes is kept, and a `{prompt}` placeholder or a LoRA trigger in the default prompt becomes a prefix / suffix; `Transparent` on a model that makes transparency from the prompt, ex: Qwen-Image 2.1 or later, adds the model's transparency prefix / suffix to the prompt). Annotating a node `$Prompt`, `$Seed`, `$Width` etc overrides the analysis. The workflow is selected by name (`Workflow`), else the default for the task (the first in alphabetical order, or `DefaultTextToImage` etc)
- `ImageToSvg` redraws one picture as an svg (ex: with [Unlimited-SVG](https://huggingface.co/baidu/Unlimited-SVG)). The model has one fixed prompt (`<image> SVG:`), so a default prompt with an `<image>` token isn't mapped and a `Prompt` is ignored: the picture decides the result. `Temperature`: 0 - 0.3 for logos, icons, diagrams, charts, CAD and text, 0.5 - 0.8 for photos, painted or rendered art and natural scenes (0 can repeat the same strokes until the token limit), -1 (the default) for the workflow's value; `Seed` only matters above 0. `MaxTokens` limits the length (what doesn't fit is missing). A flat picture takes seconds, a detailed painted one 5 minutes or more on a mid range GPU and can lose parts, so check the result. `CropToAspect` (default true) gives the svg the aspect ratio of the picture instead of the model's square canvas. Transparent parts become white. The svg is checked and cleaned: the workflow that ComfyUI embeds as metadata, scripts, event attributes and links to other files are removed, an svg that isn't well formed is an error
- `GetPromptEnhancement(workflow)` returns a system prompt for an LLM that rewrites a user request into a prompt optimized for the workflow: the model is recognized from the model files (FLUX.1/.2, Kontext, Ideogram 4.6, Krea 2, Qwen-Image (Edit), Z-Image, SD 1.5 / SDXL / Pony / Illustrious / SD 3.5, Chroma, HiDream, Lumina, HunyuanImage, OmniGen2, Wan, LTX, HunyuanVideo, CogVideoX, Mochi, ACE-Step, YuE, Stable Audio, MMAudio, Pixal3D, TRELLIS.2, Unlimited-SVG and several TTS models) and its prompting guidance is combined with the task, the prefix / suffix, the negative prompt support, the workflow's default prompt as a format example and output rules. For an svg workflow without a prompt it's the prompt of the image model that makes the source picture (flat vector style, few bold shapes, plain background), and the settings to use
- Implements `IAiImageGenService` and `IAiImageEditService` of SysWeaver.AI (the model is the workflow name, `DefaultTextToImage` / `DefaultImagesToImage` and `DefaultImageWidth` / `DefaultImageHeight` in the parameters, an unavailable default workflow falls back to the first workflow of the task), and `IAiImageToSvgService` (`DefaultImageToSvg`), which gives the `SvgAgent` of the app its `SvgFromImage` tool
- Workflow capabilities ([`ComfyWorkflowCaps`](ComfyWorkflowCaps.cs)): the longest audio / video (`MaxDuration`, seconds), the resolution rules of images and videos (`MinWidth` / `MinHeight` / `MaxWidth` / `MaxHeight`, `MaxPixels`, `Multiple`, `MaxAspect`, the best `Sizes`), `TrueTransparency` (the model makes an alpha channel) and `Notes`. One json per workflow is embedded from [`srcData/Workflows`](srcData/README.md); an admin override (`SetWorkflowCapsOverride`, stored per workflow in `KeyValueStore.AllShared` as `SysWeaver.AI.ComfyUi.Caps.<workflow>`, so every service on the computer uses it) replaces it until it is removed (`DeleteWorkflowCapsOverride`). `RunTask` refuses a request beyond the capabilities that are used before it runs (a longer `Duration`, a size outside the limits, a transparent result from a workflow without true transparency or a `Transparent` parameter, with the workflows of the task that can), and rounds the size to `Multiple` when it is set. `GetWorkflow` returns them (`Caps`, `CapsOverridden`), so an AI sees the limits
- Optional API key (`Authorization` header, e.g. for an authenticating proxy) and ComfyUI token
- Several ComfyUI servers (`AdditionalServers`, see [Several servers](#several-servers)): each job runs on one server, chosen by the models of its workflow, with status checks, fail over and the *Data > AI models > ComfyUI servers* table
- An input type can inherit `ComfyUiParams` (members declared by it are connection parameters, never mapped to inputs), ex: the [RunComfyUi](https://github.com/dosh1974/SysWeaver.Tools/blob/main/RunComfyUi/README.md) tool parses both from the command line; `ComfyUiFile.GetExtension(data)` gets a file extension from file data

## Key components

- [`ComfyUiService`](ComfyUiService.cs) — the service: workflow loading, upload and `RunWorkflow`
- [`ComfyUiService.Servers`](ComfyUiService.Servers.cs) — the servers of the service: the scheduling of jobs, the periodic status checks and the `GetServers` API (`Api/comfyui/servers/GetServers`)
- [`ComfyUiServer`](ComfyUiServer.cs) — one server: its http client, auth, uploaded workflows, turns, status (`ComfyUiServerStatus`) and statistics; [`ComfyUiServerParams`](ComfyUiServerParams.cs) — its connection parameters (inherited by `ComfyUiParams` for the first server)
- [`ComfyUiWorkflow`](ComfyUiWorkflow.cs) — a loaded API format workflow with its tagged nodes
- [`ComfyUiSubgraphs`](ComfyUiSubgraphs.cs) — annotation of subgraph inputs from the UI format workflow
- [`ComfyUiTypeGenerator`](ComfyUiTypeGenerator.cs) — C# source generation of input and output types
- [`ComfyTaskWorkflow`](ComfyTaskWorkflow.cs) — a workflow analyzed for the task methods (type and parameter mappings, `Describe()` shows them)
- [`ComfyTaskParams`](ComfyTaskParams.cs) — the task parameters (`TextToImageParams` etc) and `ComfyResult`
- [`ComfySvg`](ComfySvg.cs) — recognizes, checks and cleans svg files
- [`ComfyUiService.Tasks`](ComfyUiService.Tasks.cs) — the task methods, `AddWorkflows`, the workflow lists and defaults
- [`ComfyUiCreateService`](ComfyUiCreateService.cs) — the *Create* page ([`comfyui/create.html`](srcWeb/README.md), *Create* in the menu of all logged in users): select a workflow, fill in a form with presets, see the result in the viewer of its file type, with a history. It has web API's of its own (`Api/comfyui/create/GetWorkflows`, `GetServers`, `Start`, `Stop`, `GetJobs`, `GetFile`, `GetHistory` and `ClearHistory`) with the auth of [`ComfyUiCreateParams`](ComfyUiCreateParams.cs) (default any logged in user, no API keys), so the auth of `ComfyUiApiService` can be stricter. Reference files must have data: links, that the server would download, are refused. If an `IUserKeyValueStore` is registered before it (ex: the user manager, or `BasicUserStore` of SysWeaver.Storage), the settings and stats of the last 50 completed creations of each user are kept there (key `ComfyCreate.History`); the created files and the reference files aren't. The creations run on the server ([`ComfyUiCreateService.Jobs.cs`](ComfyUiCreateService.Jobs.cs)), one at a time per user, also when the page is refreshed or left: `Start` returns at once, `GetJobs` waits for the next change. The created files are kept in memory (`KeepFilesMb` = 512 for all users, `KeepFilesHours` = 24, the file created last always), so the page shows them again; a restart of the service ends what runs and drops the files
- [`ComfyUiApiService`](ComfyUiApiService.cs) — web API's for the task methods (`Api/comfyui/TextToImage` etc, returning the file with its mime type; a png image gets the prompt, the workflow and seed and the user as png information chunks, see `AiImageTools.AddPngInfo` of SysWeaver.AI) and the workflow lookups: `GetWorkflow(name)` and `GetDefaultWorkflow(type)` (the details of a workflow, [`ComfyWorkflowInfo`](ComfyWorkflowInfo.cs)), `GetWorkflowNames(type)`, `GetDefaultWorkflows()` and `WorkflowTable`, a table of the loaded workflows (type, model, parameters, capabilities and where they come from: *Embedded*, *Override* with the changed values, or *None*, model files, LoRA's, prefix / suffix, mappings, the prompt enhancement and more; the row actions *Edit*: the capabilities page `comfyui/caps.html?<workflow>` of [`srcWeb`](srcWeb/README.md), and *Download config*), in the menu as *ComfyUI > ComfyUI workflows*. The capability API's: `GetWorkflowCaps(name)` (embedded, override, used and overridden values, `ComfyWorkflowCapsInfo`), `DownloadWorkflowCaps(name)` (the json that is used, a download named `<workflow>.json` in the format of the embedded files), and for Admin / Ops `SetWorkflowCapsOverride(caps)` and `DeleteWorkflowCapsOverride(name)` (audited); these four are hidden from MCP. The other API's use one auth, `Auth` of [`ComfyUiApiParams`](ComfyUiApiParams.cs) (default: any logged in user)
- [`ComfyWorkflowCaps`](ComfyWorkflowCaps.cs) — the capabilities of a workflow (`CheckDuration`, `CheckSize`, `Describe`, `Clean`, json), `ComfyWorkflowCapsInfo` and `ComfyWorkflowCapsStore` (the embedded configurations and the admin overrides)

## The ComfyUI agent

[`ComfyUiAgent`](Agents/ComfyUiAgent.cs) is a generic agent (`BaseAiAgent` of SysWeaver.AI) that makes media with the workflows of a `ComfyUiService`. Register it with `AddAgentTemplate<ComfyUiAgent>(new ComfyUiAgentTemplate(comfy) { ... })` on an AI service or a chat (id `comfy`); the template has `TaskTypes` (the task types the agent may use, null: all that have a workflow), `Instructions` (the app's text appended to the prompt), `Tools` (more tools) and `OnInit`. One template class covers every use: `new ComfyUiAgentTemplate(comfy, ComfyTaskTypes.TextToImage, ComfyTaskTypes.ImagesToImage)` makes an agent for those task types only, with a description of what they make (`ComfyUiAgentTemplate.Describe`); register several with other ids for several uses. Give it an image editing agent with `SubAgents` (ex: `AiSubAgent.Of<GpuBitmapAgent>(...)` of SysWeaver.Media.Gpu.AI).

- Tools (only for the task types that have workflows): `ComfyImage` (text to image, or images to image when `References` are given, `Transparent`, size, negative prompt), `ComfyVideo`, `ComfyMusic`, `ComfySound`, `ComfySpeech`, `Comfy3D`, `ComfySvg` (an image redrawn as an svg), `ComfyLookAt` (the agent's own model looks at an image; an svg is drawn with the svg to png converter of the service manager, ex: `SvgFormatConverter` of SysWeaver.Media.Svg), `ComfyWorkflowInfo(name)` (details, `Caps` and the prompting guidance of the workflow's model; without a name one line per workflow) and `ComfyStatus`. Results are stored with `AiServiceBase.StoreAgentFile` (the chat's file store, shared with the chat that asked the agent, so the url outlives the agent) and answered as `ComfyGenerated` (url, workflow, model, seed, seconds, `ModelSwitched`).
- An image can be changed once within a query (`ComfyImage` with an image of the same query in `References`); a change of a changed one is refused, so the agent delivers what it has and the one that ordered it decides. The next query can change it again.
- The system prompt lists the workflows per task type when the agent is set up: the model, the default marker, whether it makes true transparency (`Transparent` parameter and `ComfyWorkflowCaps.TrueTransparency`) and its capabilities (`ComfyWorkflowCaps.Describe`). With `Transparent` and no `Workflow`, the tool picks a workflow that makes transparency. A size beyond the workflow's limits is changed to the nearest one it makes (`ComfyWorkflowCaps.FitSize`), the result's `Note` says so.
- Switching models is slow (ComfyUI loads a model into GPU memory): the prompt tells the agent to batch per model and prefer the last used one. ComfyUI doesn't tell a client what is loaded, so the tools record the model files of the last job per `ComfyUiService` (`ComfyStatus`, `ModelSwitched` of every result); jobs that don't go through the agent aren't seen.

Its tools and agent follow the [rules for tools and agents](../SysWeaver.AI/README.md#rules-for-tools-and-agents) of SysWeaver.AI: files go by url both ways (inputs are urls, results go to the chat's file store and are answered as urls), drafts stay in the file store, results can be looked at.

## Using it

```json
{ "Type": "SysWeaver.AI.ComfyUiService, SysWeaver.AI.ComfyUi", "Params": { "EndPoint": "http://127.0.0.1:8188", "WorkflowFolder": "$(ExecutableDir)/ComfyUi" } }
```
```csharp
public sealed class Txt2ImgIn
{
    public long? Seed;                              // the input "seed", if unique among all tags
    public int? SamplerSteps;                       // "$sampler" node, input "steps"
    [ComfyUiName("positive.text")]
    public String Prompt;
    public bool? Upscale;                           // false bypasses the "$upscale" node
}

public sealed class Txt2ImgOut
{
    public byte[] Output;                           // "#output" node
}

var comfy = manager.Get<ComfyUiService>();
var r = await comfy.RunWorkflow<Txt2ImgIn, Txt2ImgOut>(new Txt2ImgIn { Seed = 42, Prompt = "A cat" }, "txt2img");
```

Task methods (no types needed, the workflows are analyzed). The task workflows can be loaded from the configuration using `TaskWorkflowFolders` (folders or file masks, variables supported):

```json
{ "Type": "SysWeaver.AI.ComfyUiService, SysWeaver.AI.ComfyUi", "Params": { "EndPoint": "http://127.0.0.1:8188", "TaskWorkflowFolders": [ "$(ExecutableDir)/ComfyUi/Tasks" ] } }
```

Or from code:

```csharp
comfy.AddWorkflows("$(ExecutableDir)/ComfyUi");             // a folder, or a mask like "D:/Workflows/video_*.json"
var img = await comfy.TextToImage(new TextToImageParams { Prompt = "A red fox in the snow", Width = 1024, Height = 768 });
if (img.IsSuccess)
    File.WriteAllBytes(img.Name, img.Data);                   // ex: "image_t2i_1234.png", img.Seed is the seed that was used
var edit = await comfy.ImagesToImage(new ImagesToImageParams { Prompt = "Make it a watercolor", Files = [img], Workflow = "image_edit" });
```

To expose the task methods as web API's (`Api/comfyui/...`), also register the API service after the ComfyUI service:

```json
{ "Type": "SysWeaver.AI.ComfyUiApiService, SysWeaver.AI.ComfyUi", "Params": { "Auth": "" } },
{ "Type": "SysWeaver.BasicUserStore, SysWeaver.Storage" },
{ "Type": "SysWeaver.AI.ComfyUiCreateService, SysWeaver.AI.ComfyUi" }
```

The `ComfyUiExample` program in the SysWeaver.Tests repository has complete examples (image, image edit, image to video, text to video and music).

## Several servers

The connection parameters of `ComfyUiParams` (`EndPoint`, `ServerName`, `Enabled`, `ApiKey` / `CredFile`, `AuthScheme`, `ComfyUiToken`, `NetworkTimeoutSeconds`, `AvoidWeights` and `OneHeavyJob`, declared by `ComfyUiServerParams`) are those of the first server. `AdditionalServers` adds more, each with its own connection parameters; an existing configuration doesn't change. The workflows are the same on every server, so every server needs the models (and custom nodes) of the workflows.

```json
{ "Type": "SysWeaver.AI.ComfyUiService, SysWeaver.AI.ComfyUi", "Params": {
    "EndPoint": "http://127.0.0.1:8188",
    "AdditionalServers": [
        { "EndPoint": "http://192.168.1.112:8188", "ServerName": "Laptop" },
        { "EndPoint": "https://comfy.example.com", "CredFile": "$(KeyFolder)/ComfyUi2.txt" }
    ],
    "TaskWorkflowFolders": [ "$(ExecutableDir)/ComfyUi/Tasks" ] } }
```

- **Scheduling**: loading other models takes long (minutes, when they are on a network drive), so a job goes to a server that has the models of its workflow loaded (or has jobs waiting with them) when at most `MaxAffinityQueue` (default 2) jobs are ahead of it there; else to an idle server, the one used the longest time ago (least recently used), which loads the new models; else to a server with the models, else to the one with the fewest jobs. Workflows are compared by their model files (`ComfyUiTurns.ModelsOf`), so two workflows with the same models count as one. The jobs of a server run one at a time in its own `ComfyUiTurns` order. The service tracks what each server has loaded from the jobs it sent, ComfyUI doesn't tell (jobs of other clients aren't seen)
- **Weight formats**: a workflow's `Weights` (`ComfyTaskWorkflow`, `ComfyWorkflowInfo`, the workflow table) are the number formats of its model files, read from the file names ([`ComfyWeights`](ComfyWeights.cs)), ex: `NVFP4, INT8, BF16`; a file name without a format adds nothing. NVFP4 and FP4 are only native on NVIDIA Blackwell GPU's (ex: GeForce RTX 50): a server with another GPU (the device of the status check) avoids them, so such a job goes to a server that runs them natively whenever one is online, also when it has to wait there, and to the others only when there is none. `AvoidWeights` of a server overrides this (ex: `[ "NVFP4" ]`, `[]` = avoid nothing). A `ServerIndex` goes first: the job runs on that server
- **A certain server**: `ServerIndex` of the task parameters (all generating web API's, MCP tools and the ComfyUI agent's tools; an argument of `RunWorkflow`): 1 is the first server, 2 the first of `AdditionalServers` etc (the *#* of the *ComfyUI servers* table). The job goes to that server if it's online (or not checked yet), whatever waits there. With 0 (the default), or a server that doesn't exist or isn't online, the scheduling above selects the server
- **Servers for AI**: the `GetServers` web API / MCP tool of `ComfyUiApiService` (`GetServerInfos()` from code) lists the enabled servers by index: name, online, jobs and loaded models, never the address. With several servers the prompt of the ComfyUI agent names them, `ComfyStatus` has their state and every result has the `Server` that made it (`ComfyResult.ServerIndex`). `SvgFromImage` of the svg agent takes a `ServerIndex` too
- **Status**: every `StatusCheckSeconds` (default 30, 0 = off) each server is asked for `/system_stats` (version, device, memory), `/queue` (the prompts of all clients) and `/extensions`: a server without ComfyUI-Connect in the extensions (not installed, or it failed to import, ex: a missing python package) is *NoConnect*, one that doesn't answer is *Offline*. Online servers are used first, then servers that weren't checked yet, then *NoConnect*, then *Offline* ones (so a job still runs, or fails with the real error, when nothing better is available). A job that succeeds marks its server as online. Status changes are logged
- **Fail over**: when the connection to a server fails (the request never reached ComfyUI), the server is marked offline and the job is sent to another server. A server that comes back is assumed to have restarted: nothing loaded, workflows uploaded again
- The history lookups of a run (`/history`, `/view`) and the diagnosis of a run without output (`/object_info`) go to the server that ran it; `FreeMemory` and `UploadWorkflow` go to all enabled servers; UI workflows (subgraph annotation) are fetched from the first online server
- **ComfyUI servers** table (*Data > AI models > ComfyUI servers*, Admin / Debug, `GetServers`, refreshes every 5 seconds): status, end point, current workflow, the pending and running jobs of the service (with the workflows waiting), the server's own queue, completed / failed / retried jobs, model switches, busy time, the last job and its error, ComfyUI version, device, video and system memory, uploaded workflows, the loaded model files and the last status error. `GetServers()` returns the same rows from code

## Limitations and considerations

- Only the API workflow format can be run (the UI format is only used for subgraph annotation); subgraph annotation requires the UI and API workflows to be in sync
- ComfyUI-Connect only returns the files listed under `"images"`: images and videos work, audio is returned empty unless ComfyUI-Connect is patched to also collect `"audio"` (and `"videos"`, `"gifs"`). 3D models (`"3d"`, ex: from `Save3D` / `Save3DAdvanced` / `SaveGLB`) aren't returned either, so `ImagesTo3D` and `ImageToSvg` set the `filename_prefix` of the save node to a unique name per run and, when no file is returned, fetch the saved file from the ComfyUI server (`/history` and `/view`)
- ComfyUI caches node results, so identical inputs return the cached result — expose and randomize a seed to get new results
- ComfyUI-Connect caches input files by name, so a supplied `ComfyUiFile.Name` must be unique for its content
- A request doesn't return until the workflow has completed (`NetworkTimeoutSeconds`, a parameter of the service, default 12 hours: the longest time a workflow may run, including the time in the ComfyUI queue)
- One heavy job at a time (`OneHeavyJob`, default true): a workflow on a ComfyUI of this machine waits for the Blender operations and other workflows of all SysWeaver processes (`HeavyJobGate` in SysWeaver.Common). Jobs started in ComfyUI's own page aren't seen. Among the waiting workflows of a server those with the models used last go first (`ComfyUiTurns`: changing models can take minutes), for at most 10 minutes past the one that waits longest
- Task workflows are analyzed using heuristics (node class names, input names and titles), check `ComfyTaskWorkflow.Describe()` for new workflows and annotate nodes (`$Prompt` etc) or use `AddWorkflow(file, type)` where the analysis is wrong. They are always uploaded (as `sw_[name]`, plus `sw_[name]_sized` when a size requires replacing links or flipping switches), regardless of `UploadWorkflows`
- Task seeds use the lower 31 bits (valid for all nodes), a negative seed (the default) is random

## Relationships

- **Project:** [`SysWeaver.AI.ComfyUi.csproj`](SysWeaver.AI.ComfyUi.csproj) (the `EmbedLocal` target compresses `srcWeb` into `web/` and `srcData` into `data/` and embeds them)
- **Builds on:** [SysWeaver.AI](../SysWeaver.AI/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
