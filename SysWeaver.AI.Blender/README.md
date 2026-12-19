# SysWeaver.AI.Blender

[⬆ SysWeaver overview](../README.md)

> AI tools (and web API's) that model, render and export 3D scenes with headless Blender processes, run in a pool with a configurable number of concurrent operations.

| | |
|---|---|
| **Layer** | AI |
| **Kind** | Micro service (Blender client, AI tools) |

## Purpose

Lets AI agents (a chat, an MCP client) and other clients work on a Blender scene: inspect it, create, change and delete objects, set materials, render images, export models and run Blender Python code. Each chat session (or http session) has a scene of its own, kept as a `.blend` file between calls. Every file Blender produces is moved to the user's storage, or to a served output folder, and the tools return its url.

## How it fits into SysWeaver

```mermaid
flowchart LR
  Chat["AI chat / MCP client"] --> Tools["BlenderService<br/>AI tools + Api/blender/..."]
  Tools --> Queue["operation slots<br/>(MaxConcurrent)"]
  Queue --> Worker["blender -b<br/>sw_blender_server.py"]
  Worker --> Scene[".blend per scene"]
  Tools --> Store["IUserStorageService<br/>or blender/files"]
```

- `BlenderService` implements `IHaveAiTools` (tool prefix `Blender`, ex: `BlenderRender`) and `IRunTimeWebApiAuth`; the same methods are web API's under `Api/blender/`.
- A Blender worker is `blender -b --factory-startup --disable-autoexec --python-exit-code 1 --python sw_blender_server.py -- --port P --token T`. The script is embedded in the assembly and written to `<app folder>/BlenderScript` at start up. The worker connects back to a loopback port opened by the service and proves the random token, then takes one newline delimited JSON command at a time.
- Workers are pooled: an operation takes an idle worker (preferring one that has its scene loaded already), or starts a new one. Idle workers are stopped after `IdleTimeoutSeconds`. A worker that times out or fails is killed and replaced.
- The scene id is a property of the AI tool context (one scene per chat), else of the http session. Operations on one scene run one at a time, in order.

## Key features

- Tools: `GetSceneInfo`, `GetObjectInfo`, `CreateObject` (primitives, text, empty, camera, lights; curved primitives are smooth shaded), `ModifyObject`, `DeleteObjects`, `SetMaterial` (Principled BSDF), `Render` (EEVEE, Cycles or Workbench; adds a framing camera and a sun when the scene has none), `Export` (GLB, GLTF, FBX, OBJ, STL, PLY, USD/USDZ/USDC/USDA, BLEND), `ExecuteCode` (any `bpy` code, prints and `result` are returned, files written to `OUTPUT_DIR` are returned as urls) and `NewScene`.
- Scheduling: at most `MaxConcurrent` operations (default 2) run at a time, the others wait up to `QueueTimeoutSeconds`. `GetStatus` reports running, queued, completed and failed operations and the worker processes.
- Output files: with an `IUserStorageService` and a logged in user, files are stored as private files of the user (multi file exports, like `.gltf` + `.bin`, and files larger than `MaxUserStorageFileSize` are not). Otherwise they are moved to `Folders.SelectFolder(Folders.AllAppFolders, ..)/<OutputFolderName>/<operation id>/` and served at `<OutputWebFolder>/<operation id>/<file>` through the `FileHttpServerModule`, with `OutputAuth` ("" = any logged in user) and with the last access time updated on every request.
- Pruning: every `PruneIntervalMinutes`, output files and scenes not accessed for `MaxAgeDays` (default 90) are deleted, by last access time, and empty folders removed. Operation work folders (in the temp folder) are deleted after a day.
- Auth: `Auth` for the tools (default "", any logged in user), `CodeAuth` for `ExecuteCode` (default "Blender,Debug", since code can do anything the service account can), `StatusAuth` for `GetStatus`.

## Key components

- [`BlenderService.cs`](BlenderService.cs) — the service: worker pool, scene ids and locks, operation slots, `GetStatus`
- [`BlenderService.Tools.cs`](BlenderService.Tools.cs) — the AI tools / web API's
- [`BlenderService.Files.cs`](BlenderService.Files.cs) — output folders, serving, storing results and pruning
- [`BlenderWorker.cs`](BlenderWorker.cs) — one Blender process and its socket protocol
- [`BlenderParams.cs`](BlenderParams.cs) — the parameters
- [`BlenderToolParams.cs`](BlenderToolParams.cs), [`BlenderToolResults.cs`](BlenderToolResults.cs) — tool parameters and results (their docs are the AI schema)
- [`Python/sw_blender_server.py`](Python/sw_blender_server.py) — the worker script run inside Blender

## Using it

Add it to a service manifest (after the `FileHttpServerModule` and the user storage, if any):

```json
{
  "Type": "SysWeaver.AI.BlenderService, SysWeaver.AI.Blender",
  "Params": {
    "BlenderExe": null,
    "MaxConcurrent": 2,
    "MaxAgeDays": 90
  }
}
```

`BlenderExe` null finds the newest `Program Files\Blender Foundation\*\blender.exe` (Windows), the application bundle (macOS) or `blender` on the path. Any AI chat that adds the tools of all `IHaveAiTools` services (ex: [SysWeaver.AI.UserChat](../SysWeaver.AI.UserChat/README.md)) can then use Blender.

## Dependencies

- SysWeaver.Common, SysWeaver.HttpServer, SysWeaver.MicroServices, SysWeaver.MicroServices.ServiceManager
- Blender 4.2 or later installed on the machine
