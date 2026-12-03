# SysWeaver.MicroService.FolderSync

[⬆ SysWeaver overview](../README.md)

> Server side of folder synchronisation: managed folders that can be updated remotely, shared folders that clients pull, and remote folders the server keeps in sync from elsewhere — all with chunk-level transfer and change notification.

| | |
|---|---|
| **Layer** | Files / Sync |
| **Kind** | Micro service |

## Purpose

A deployment and distribution hub: build servers push new versions, target machines pull shared folders or keep remote folders updated automatically.

## How it fits into SysWeaver

```mermaid
flowchart TB
  Push["push: SwSyncTool / FolderSyncer"] --> Managed["managed folders<br/>versions + backups"]
  Shared["shared folders"] --> Pull["pull: SwSyncTool / FolderSyncer"]
  Src["another FolderSync server"] --> Remote["remote folders<br/>synchronised automatically"]
  Managed --> FSS["FolderSyncService"]
  Shared --> FSS
  Remote --> FSS
  FSS --> Cdc["chunk store<br/>Storage.Cdc"]
  FSS --> Wait["wait-for-change API<br/>long poll"]
  SMgr["ServerManager"] --> FSS
```

## Key features

- Three folder roles configured independently (`ManagedFolders`, `SharedFolders`, `RemoteFolders`)
- **Managed folders**: each push becomes a new version folder next to the active one; versions can be activated, removed, compressed (CDC) and are pruned after `RemoveBackupsDays`; `AllowPull` also exposes the folder as a shared folder
- **Shared folders**: clients pull them chunk by chunk and can long-poll (`WaitUntilSharedFolderHasChanged`) for a new version
- **Remote folders**: pulled from another server and optionally served as a web folder, with a swap method (`IFramePage`, `HttpRedirect`, `None`) so browsers never mix files from two versions; old versions are deleted after `DeleteAfterHours`
- Binary POST endpoints for efficient transfer: whole files (`FolderSync/{JobId}/{file}`), chunk lists and missing chunks (`FolderSyncCdc/`, `FolderSyncCdcChunks/`) when pushing, chunk data (`FolderSync/GetChunks`) when pulling
- Operations menu tables for managed, shared and remote folders (Admin / Ops), each with a card view (`srcWeb/foldersync/cards.html`); managed folder versions can be activated and removed from the table (touch, verify, expand and compress are C# methods, used by the server manager); browsable folder contents; audited push operations
- Code hooks on `FsManagedFolder`: `OnNewFolderAsync`, `OnActivateAsync`, `OnDeactivateAsync` and `OnSwapAsync` (takes over the swap, ex: when the swapping process runs from the active folder, as [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md) does). They can only be set from code: there are deliberately no command line hooks in the configuration, since an administrator who can save the configuration could otherwise run any command as the service account; folders can also be added and removed at runtime (`AddManagedFolder`, `AddSharedFolder`, `AddRemoteFolder`, `Remove...`)

## Key components

- [`FolderSyncService`](FolderSyncService.cs) — the micro service (split into partial files per folder role)
- [`FolderSyncParams`](FolderSyncParams.cs) — lists of managed, shared and remote folders
- [`FsManagedFolder`](FsManagedFolder.cs), [`FsSharedFolder`](FsSharedFolder.cs), [`FsRemoteFolder`](FsRemoteFolder.cs) — per-folder configuration

## Using it

```json
{
  "Type": "SysWeaver.MicroService.FolderSyncService, SysWeaver.MicroService.FolderSync",
  "Params": {
    "ManagedFolders": [ { "Name": "MyApp", "DiscFolder": "D:\\Deploy\\MyApp", "AllowPull": true } ]
  }
}
```

## Limitations and considerations

- Disc usage grows with the number of kept versions; tune `RemoveBackupsDays` / `DeleteAfterHours` and consider `Compress`.
- Folder-level auth must be configured carefully — managed folders can overwrite deployed content (a `null` folder auth means `Roles.ServiceSync`: the `Service_Sync`, `Dev` or `Debug` roles, and callers also need `FolderSyncParams.ApiAuth`).
- Serving remote folders on the web needs the `FileHttpServerModule` (and `StaticDataHttpServerModule` for versioned data).

## Folder layout

| Folder | Content |
|---|---|
| [`srcData/`](srcData/README.md) | The iframe shim page template for remote web folders |
| [`srcWeb/`](srcWeb/README.md) | Card templates of the folder tables |

## Relationships

- **Project:** [`SysWeaver.MicroService.FolderSync.csproj`](SysWeaver.MicroService.FolderSync.csproj)
- **Builds on:** [SysWeaver.FolderSync](../SysWeaver.FolderSync/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md), [SysWeaver.Storage.Cdc](../SysWeaver.Storage.Cdc/README.md)
- **Used by:** [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md), [SwServerManager](https://github.com/dosh1974/SysWeaver.Services/blob/main/SwServerManager/README.md) (SysWeaver.Services)
