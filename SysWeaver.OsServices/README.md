# SysWeaver.OsServices

[⬆ SysWeaver overview](../README.md)

> Turns a SysWeaver application into a proper operating-system service — Windows service, systemd unit or SysVinit script — controlled with simple command line verbs, with an interactive console mode and automatic recovery from broken manifests.

| | |
|---|---|
| **Layer** | Runtime |
| **Kind** | Library (host entry point) |
| **Platform** | Windows and Linux (via the platform factory assemblies) |

## Purpose

Writing and installing services is repetitive and OS specific. `ServiceHost.Run` makes it a one-liner: the same executable can be installed, controlled, debugged in a console, and run by the OS service manager.

## How it fits into SysWeaver

```mermaid
flowchart TB
  Main["Program.Main"] --> Run["ServiceHost.Run"]
  Run -->|resolve by OS name| F{"factory"}
  F --> Win["ServiceHostFactoryWin32NT<br/>Service Control Manager"]
  F --> Unix["ServiceHostFactoryUnix<br/>systemd or SysVinit"]
  Run -->|debug / execute / daemon| SM["ServiceManager<br/>loads the manifest"]
```

## Key features

- One executable for install, control, debugging and production
- OS-specific behaviour isolated in separately deployed factory assemblies ([Win32NT](../Platform/SysWeaver.OsServices.ServiceHostFactoryWin32NT/README.md), [Unix](../Platform/SysWeaver.OsServices.ServiceHostFactoryUnix/README.md))
- Interactive console mode: `Esc` stops the application, `Space` pauses/resumes all services, OS signals (SIGINT, SIGTERM, SIGHUP, SIGQUIT) trigger a graceful shutdown
- Restart-on-failure for the installed service: SCM failure actions on Windows (`RestartOnFail`, `RestartDelaySeconds`, ...), `Restart=always` in the systemd unit (SysVinit has none)
- Start-up mode (`ServiceStarts`: disabled, manual, normal, delayed) applied when installing (Windows only)
- Exit codes that follow the common 0 = success convention, with LSB init script codes for failures
- **User processes** (`ServiceParams.UserProcess`, Windows): a service can't interact with the users, so it runs this application again as every logged in user, see [User processes](#user-processes)
- **Manifest auto-recovery** (`AutoRecover`): after a successful start the manifest is saved as `[Manifest].LastGood.json`; if an unhandled exception occurs during a later start-up, the current manifest is saved as `[Manifest].Replace.json`, the last good manifest is restored and the service (or console process) restarted (`IServiceHost.RequestRestart`). Overwritten manifests are backed up as `Bak_[date]_[date].[Manifest].json` (see `ServiceHost.BackupConfig` / `IsConfigBackupName`) and can be inspected from the [server manager](../SysWeaver.MicroService.ServerManager/README.md).

## Key components

- [`ServiceHost`](ServiceHost.cs) — `Run` entry point, console mode, auto-recovery and manifest backup helpers
- [`ServiceParams`](ServiceParams.cs) — service name, display name, description, start mode, restart policy, elevation (`NeedToRunElevated`), console ASCII logo, auto-recover
- [`ServiceResponse`](ServiceResponse.cs) / [`ServiceStatus`](ServiceStatus.cs) — operation results and service states, with exit code mapping (`ServiceResponseHelper`, `ServiceStatusHelper`)
- [`IServiceHost`](IServiceHost.cs) / [`IServiceHostFactory`](IServiceHostFactory.cs) — the OS specific install / control / run contract, implemented as `SysWeaver.OsServices.ServiceHostFactory[Platform]`
- [`OsSystem`](OsSystem.cs) — finds the platform factory and exposes the OS wide functionality below (`Services`, `Firewall`, `Storage`, `NetworkConfig`, `Environment`, `Startup`, `Power`, `FilePermissions`, null if not supported; the `Require*` methods throw a descriptive exception instead)
- [`ISystemServices`](ISystemServices.cs) / [`OsServiceInfo`](OsServiceInfo.cs) — list all services of the OS and start, stop, restart, pause, continue, reload, change the start mode or delete them
- [`IFirewall`](IFirewall.cs) / [`FirewallRule`](FirewallRule.cs) — list, add, update, enable / disable and remove firewall rules, and read the profile states
- [`IStorage`](OsStorage.cs) — the mounted volumes (size, free space, file system, encryption, health) and the physical disks with their partitions
- [`INetworkConfig`](OsNetworkConfig.cs) — the network adapters (including disabled ones) and their ip configuration, enable / disable an adapter, the routing table, flush the DNS cache, the path of the hosts file
- [`IEnvironmentVariables`](OsEnvironment.cs) — read, set and delete the environment variables of the process, the user and the machine
- [`IStartupItems`](OsStartup.cs) — programs started at boot / log on (Windows Run keys and startup folders, Linux XDG autostart, cron @reboot and rc.local): list, add, enable / disable and remove
- [`IPower`](OsPower.cs) — shut down or restart (with a delay and a message), abort, sleep and hibernate
- [`IFilePermissions`](OsFilePermissions.cs) — the owner and permissions of files and folders: Windows ACL entries (add, remove, inheritance), Linux owner, group and mode

```csharp
foreach (var s in OsSystem.RequireServices().GetServices())
    Console.WriteLine($"{s.Name}: {s.Status} ({s.StartMode})");
var id = OsSystem.RequireFirewall().AddRule(new FirewallRule { Name = "Web", Protocol = "TCP", LocalPorts = "80,443" });
foreach (var v in OsSystem.RequireStorage().GetVolumes())
    Console.WriteLine($"{v.MountPoint}: {v.Free} of {v.Size} bytes free");
OsSystem.RequireEnvironment().SetVariable(OsEnvironmentScopes.User, "MY_VAR", "value");
OsSystem.RequirePower().Shutdown(restart: true, delaySeconds: 300, force: false, message: "Updating");
```

## Using it

```csharp
using SysWeaver.OsServices;
public static class Program
{
    public static int Main() => ServiceHost.Run(new ServiceParams
    {
        Name = "MyService", DisplayName = "My Service", Description = "…",
    });
}
```
The services are created from the manifest `MyService.Services.json`, or `MyService.Services.Windows.json` / `MyService.Services.Linux.json` when that file exists (see [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)).

```text
MyService debug        # develop
MyService install      # deploy
MyService start
```

### Verbs

| Verb | Effect |
|---|---|
| `install`, `uninstall`, `reinstall` | Register/remove the OS service (elevation is requested when needed) |
| `start`, `stop`, `pause`, `continue`, `restart`, `status` | Control the installed service (`start` installs first if needed, on Windows it also updates an outdated command line, display name or description of an installed service, the account is kept) |
| `debug` | Run in the console showing all message levels |
| `execute` | Run in the console with normal verbosity |
| `daemon` | The entry point used by the OS service manager |
| `user` | Run only the user process (to debug it), normally started by the service |
| `hash [user] [password]` | Prints a users file line `user:$s1$...` (a SCRAM verifier, `AuthTools.ComputeSimpleVerifier`) for the `SimpleAuthorizer` of this service: the binding (`AppHashString`) and `ScramIterations` are read from the service manifest, else the defaults (entry assembly name). Add the tokens (and domain) to the line, see [SysWeaver.Auth.Core](../SysWeaver.Auth.Core/README.md) |
| `help` (also `-h`, `/h`, `-help`, `/help`, `-?`, `/?`, `?`; or none, in a console) | Usage; with no arguments and no console, `start` is used |

Verbs are matched case insensitively. Before starting, console mode waits up to 15 seconds for another console mode instance of the *same application* (same executable / entry assembly path, tracked with a global named mutex) to exit, ex: the old process during a restart.

`restart` stops the service and starts it again (a service that isn't running is just started); `reinstall` uninstalls and then starts the service if it was running, starting, pausing, paused or resuming, else only installs it.

### User processes

```csharp
ServiceHost.Run(new ServiceParams
{
    Name = "MyService",
    UserProcess = new UserProcessParams { PhysicalUsersOnly = false },
});
```

- The Windows service starts `MyService.exe user` in the session of every user that is logged in (or logs in), as that user. With `PhysicalUsersOnly` only for the user at the physical screen, not for remote desktop users or users that are switched out
- The process creates the services of `MyService.User.Services.json` (never those of the service manifest). `UserProcessParams.OnStart` runs after that, `UserProcessParams.Run` replaces it (ex: to show a window with [SysWeaver.OsApplication](../SysWeaver.OsApplication/README.md))
- It's started again if it exits (`KeepAlive`), paused and resumed with the service, and stopped when the user logs out or the service stops (also if the service crashes)
- To call the service, add the `IpcService` of [SysWeaver.MicroService.Ipc](../SysWeaver.MicroService.Ipc/README.md) to the service manifest and an `[IpcApi]` interface ([SysWeaver.Ipc.Connection](../SysWeaver.Ipc.Connection/README.md)) to the user manifest. Every process gets its own pipe
- `debug` and `execute` start one user process as the current user (on any OS)
- The service must run as LocalSystem (the default). Not elevated, even if the user is an administrator
- The folder of the executable is often read only for the user: use `$(LocalApplicationData)` for the log file etc. in the user manifest. Startup errors are written to `[LocalApplicationData]/[AppName]/MyService.User.err`

### Exit codes

**0 = success, non-zero = failure**, with the failure codes taken from the LSB init script codes where one exists, all in the range 0-255. The `ServiceResponse` / `ServiceStatus` enum values are *not* the exit codes; they are mapped with `ServiceResponseHelper.ToExitCode(verb)` / `ServiceStatusHelper.ToExitCode()` (the printed result line still shows the response, ex: `The service is already running [AlreadyRunning: 3]`, and `ServiceResponseHelper.TryParseOutput` finds it in the output).

| Exit code | Meaning (verbs except `status`) |
|---|---|
| 0 | Success: `Ok`, or the service already is in the requested state (`AlreadyInstalled`, `AlreadyRunning`, `AlreadyStarting`, `AlreadyStopping`, `AlreadyPaused`, `NotRunning` for `stop`, `NotInstalled` / `NotFound` for `uninstall`); also `help`, `hash`, `debug` / `execute` and `daemon` when they end normally |
| 1 | Generic error (`GenericError`, an exception) |
| 2 | Invalid or excess arguments (`InvalidCommad`, `ToManyArgs`, invalid `hash` input) |
| 3 | Not supported (`NotSupported`), or no service system for this OS (`UnhandledOs`) |
| 5 | The service is not installed (`NotInstalled`, `NotFound`) |
| 7 | The service is not running / not paused (`NotRunning`, `NotPaused`) |
| 150-155 | `InstallFailed`, `UninstallFailed`, `StartFailed`, `StopFailed`, `PauseFailed`, `ContinueFailed` (LSB application range) |

`status` exits with the LSB status codes: 0 = running, 3 = stopped, 4 = unknown, and 150 + the `ServiceStatus` value for the others (151 = not installed, 153 = starting, 154 = stopping, 156 = resuming, 157 = pausing, 158 = paused).
A verb that is re-run elevated exits with the exit code of the elevated process; if the elevation itself fails (ex: `sudo` isn't installed) the exit code is 1, and a code outside 0-255 also becomes 1.

An exception (exit code 1), or a service system that couldn't be loaded or created, is also appended to `[ExecutableBase].err` (next to the default log file, ex: `MyService.err`). Look there when the service doesn't start and nothing is logged (ex: Windows error 1053, "The service did not respond to the start or control request in a timely fashion"). When the file is larger than 2 MB, the next error replaces the content.

## Limitations and considerations

- The OS factory assemblies are resolved by name at runtime (`SysWeaver.OsServices.ServiceHostFactory[Platform]`, already loaded or as a dll next to the executable); forgetting to reference/deploy them makes all service verbs (`install`, `start`, `status`, `daemon`, `hash`, ...) unavailable, only `debug`, `execute` and `help` work.
- Auto-recovery only reacts to unhandled exceptions during start-up, not to services that merely fail to start.
- Installing and controlling services requires administrative rights.
- Only Windows and Linux are implemented.
- `IsConfigBackupName` only checks the shape of the name (digits and separators), the dates themselves are not validated.
- Only console mode instances of the current version take the console instance mutex; a console instance of an older version isn't waited for.

## Relationships

- **Project:** [`SysWeaver.OsServices.csproj`](SysWeaver.OsServices.csproj)
- **Builds on:** [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
- **Used by:** [SysWeaver.MicroService.ServerManager](../SysWeaver.MicroService.ServerManager/README.md), [SysWeaver.OsServices.ServiceHostFactoryUnix](../Platform/SysWeaver.OsServices.ServiceHostFactoryUnix/README.md), [SysWeaver.OsServices.ServiceHostFactoryWin32NT](../Platform/SysWeaver.OsServices.ServiceHostFactoryWin32NT/README.md); services [ExchangeRateService](https://github.com/dosh1974/SysWeaver.Services/blob/main/ExchangeRateService/README.md), [IpLocationService](https://github.com/dosh1974/SysWeaver.Services/blob/main/IpLocationService/README.md), [TranslationService](https://github.com/dosh1974/SysWeaver.Services/blob/main/TranslationService/README.md)
