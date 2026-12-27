# SysWeaver.AI.Blender

[⬆ SysWeaver overview](../README.md)

> AI tools (and web API's) that model, render and export 3D scenes with headless Blender processes, run in a pool with a configurable number of concurrent operations.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (Blender client, AI tools) |

## Purpose

Lets AI agents (a chat, an MCP client) and other clients work on a Blender scene: inspect it, create, change and delete objects, set materials, render images, export models and run Blender Python code. Each chat session (or http session) has a scene of its own, kept as a `.blend` file between calls. Every file Blender produces is moved to the file store of the AI chat (or MCP server), else to the user's storage or a served output folder, and the tools return its url.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Chat["AI chat / MCP client"] --> Tools["BlenderService<br/>AI tools + Api/blender/..."]
  Tools --> Queue["one heavy job at a time<br/>(OneHeavyJob, MaxConcurrent)"]
  Queue --> Worker["blender -b<br/>sw_blender_server.py"]
  Worker --> Scene[".blend per scene"]
  Tools --> Store["AI file store, IUserStorageService<br/>or blender/files"]
```

- `BlenderService` implements `IHaveAiTools` (tool prefix `Blender`, ex: `BlenderRender`) and `IRunTimeWebApiAuth`; the same methods are web API's under `Api/blender/`.
- A Blender worker is `blender -b --factory-startup --disable-autoexec --python-exit-code 1 --python sw_blender_server.py -- --port P --token T`. The script is embedded in the assembly and written to `<app folder>/BlenderScript` at start up. The worker connects back to a loopback port opened by the service and proves the random token, then takes one newline delimited JSON command at a time.
- Workers are pooled: an operation takes an idle worker (preferring one that has its scene loaded already), or starts a new one. Idle workers are stopped after `IdleTimeoutSeconds`. A worker that times out or fails is killed and replaced.
- The scene id is a property of the AI tool context (one scene per chat), else of the http session. Operations on one scene run one at a time, in order.

## Key features

- Tools: `GetSceneInfo`, `GetObjectInfo`, `CreateObject` (primitives, text, empty, camera, lights; curved primitives are smooth shaded), `ModifyObject`, `DeleteObjects`, `SetMaterial` (Principled BSDF), `Render` (EEVEE, Cycles or Workbench; adds a framing camera and a sun when the scene has none), `Export` (GLB, GLTF, FBX, OBJ, STL, PLY, USD/USDZ/USDC/USDA, BLEND), `ExecuteCode` (any `bpy` code, prints and `result` are returned, files written to `OUTPUT_DIR` are returned as urls) and `NewScene`.
- Scheduling: one heavy job at a time on the machine (`OneHeavyJob`, default true): an operation waits for the Blender operations and ComfyUI workflows of all SysWeaver processes (`HeavyJobGate` in SysWeaver.Common). Without it at most `MaxConcurrent` operations (default 2) of the service run at a time. The others wait up to `QueueTimeoutSeconds` (default an hour). `GetStatus` reports running, queued, completed and failed operations and the worker processes.
- Output files: called by an AI chat or over MCP, files are moved to its file store (`IAiToolContext.FileStore`; a set of files that refer to each other, like `.gltf` + `.bin` + textures, as one folder), where they stay on disc. Otherwise, with an `IUserStorageService` and a logged in user, files are stored as private files of the user (multi file exports, like `.gltf` + `.bin`, and files larger than `MaxUserStorageFileSize` are not). Otherwise they are moved to `Folders.SelectFolder(Folders.AllAppFolders, ..)/<OutputFolderName>/<operation id>/` and served at `<OutputWebFolder>/<operation id>/<file>` through the `FileHttpServerModule`, with `OutputAuth` ("" = any logged in user) and with the last access time updated on every request.
- Pruning: every `PruneIntervalMinutes`, output files and scenes not accessed for `MaxAgeDays` (default 90) are deleted, by last access time, and empty folders removed. Operation work folders (in the temp folder) are deleted after a day.
- Auth: `Auth` for the tools (default "", any logged in user), `CodeAuth` for `ExecuteCode` (default "", any logged in user; code can do anything the service account can, so set it on a server that others can sign in to), `StatusAuth` for `GetStatus`.

## The Blender agent

[`BlenderAgent`](Agents/BlenderAgent.cs) is a generic agent (`BaseAiAgent` of SysWeaver.AI) that models, lights and renders with this service, in a scene of its own (its chat's). Register it with `AddAgentTemplate<BlenderAgent>(new BlenderAgentTemplate(blender) { ... })` on an AI service or a chat (id `blender`); the template has `Export` (the export tool, off by default), `Code` (the Python tool, on by default), `CodeAuth` (tokens a user also needs for Python), `Instructions` (the app's text appended to the prompt), `Tools` (more tools) and `OnInit`.

- Tools: the service's tools as `Blender<Tool>` (`GetStatus` left out), `BlenderLookAt(url, question)` (the agent's own model looks at a render, `AgentLook.Ask`) and `BlenderPython` (`ExecuteCode`, checked against the service's CodeAuth and the template's `CodeAuth`); the code can't install packages (pip, uv, conda) and can write at most 64 files to OUTPUT_DIR, with it `BlenderLoadFile(url)`: an image or model file given by url (an upload, another tool's result, a public http(s) url; png, jpg, webp, tga, bmp, tif, exr, hdr, glb, gltf, obj, mtl, fbx, stl, ply, svg; no .blend; at most 100 MB) copied to a folder of its own in the work folders (pruned with them) and answered as a local path for the Python code (a file of the chat's file store is used where it is). Files go by url both ways: the prompt tells the agent to pass urls on, never file contents, and to answer only the urls that are used.
- The prompt: build from primitives, product studio light, render each part alone on a transparent background, look at every render before delivering it.

Its tools and agent follow the [rules for tools and agents](../SysWeaver.AI/README.md#rules-for-tools-and-agents) of SysWeaver.AI: files go by url both ways (inputs are urls, results go to the chat's file store and are answered as urls), drafts stay in the file store, results can be looked at.

## Key components

- [`BlenderService.cs`](BlenderService.cs) — the service: worker pool, scene ids and locks, operation slots, `GetStatus`
- [`BlenderService.Tools.cs`](BlenderService.Tools.cs) — the AI tools / web API's
- [`BlenderService.Files.cs`](BlenderService.Files.cs) — output folders, serving, storing results and pruning
- [`BlenderWorker.cs`](BlenderWorker.cs) — one Blender process and its socket protocol
- [`BlenderParams.cs`](BlenderParams.cs) — the parameters
- [`BlenderToolParams.cs`](BlenderToolParams.cs), [`BlenderToolResults.cs`](BlenderToolResults.cs) — tool parameters and results (their docs are the AI schema)
- [`Agents/BlenderAgent.cs`](Agents/BlenderAgent.cs) — the Blender agent and its template
- [`Python/sw_blender_server.py`](Python/sw_blender_server.py) — the worker script run inside Blender

## Using it

Add it to a service manifest (after the `FileHttpServerModule` and the user storage, if any):

```json
{
  "Type": "SysWeaver.AI.BlenderService, SysWeaver.AI.Blender",
  "Params": {
    "BlenderExe": null,
    "MaxAgeDays": 90
  }
}
```

`BlenderExe` null finds the newest `Program Files\Blender Foundation\*\blender.exe` (Windows), the application bundle (macOS) or `blender` on the path. Any AI chat that adds the tools of all `IHaveAiTools` services (ex: [SysWeaver.AI.UserChat](../SysWeaver.AI.UserChat/README.md)) can then use Blender.

## Dependencies

- SysWeaver.AI (the agent), SysWeaver.Common, SysWeaver.HttpServer, SysWeaver.MicroServices, SysWeaver.MicroServices.ServiceManager
- Blender 4.2 or later installed on the machine
