# SysWeaver.MicroService.Ipc

[⬆ SysWeaver overview](../README.md)

> Makes the `[IpcApi]` methods of the running services available to other processes on the same machine, using named pipes.

| | |
|---|---|
| **Layer** | Remote APIs and networking |
| **Kind** | Micro service (`IIpcServer`) |
| **Platform** | Windows (named pipes) and Linux (unix domain sockets) |

## Purpose

The local, simplified counterpart of the web api: no http server, no port and no login. The operating system decides who can connect. Mainly used by the user processes of a service (see [SysWeaver.OsServices](../SysWeaver.OsServices/README.md)), the client is [SysWeaver.Ipc.Connection](../SysWeaver.Ipc.Connection/README.md).

## Using it

```json
{ "Type": "SysWeaver.MicroService.IpcService, SysWeaver.MicroService.Ipc" }
```

```csharp
public sealed class PrinterService
{
    [IpcApi] public PrinterStatus GetStatus(String printer) => ...;
}
```

- `[IpcApi]` is found on public methods and on the methods of implemented interfaces; services added later are included and removed services are removed
- If two services have a method with the same name the first is used (a warning is logged), use `[IpcApiPrefix]` to avoid it
- Methods can be synchronous or asynchronous and have any number of parameters; a `CancellationToken` parameter is cancelled when the client disconnects
- `IpcContext.Current` tells which pipe and user a call came from

## Security

- Every user process gets a pipe with a random name, that only that user (and the user of the service) can connect to. Set `IpcServiceParams.PipeName` and `PipeUser` to also open a fixed pipe for other processes
- **A client can call every `[IpcApi]` method.** The service often runs as LocalSystem and the caller is an ordinary user: validate the arguments as for a public web api, and don't expose anything that the user shouldn't be able to do
- The message of an exception is sent to the client
- Windows: pipes can't be opened from other machines. Linux: the socket is a file in `/tmp`, protected by its owner and mode; only a service that runs as root can open a pipe for another user

## Relationships

- **Project:** [`SysWeaver.MicroService.Ipc.csproj`](SysWeaver.MicroService.Ipc.csproj)
- **Builds on:** [SysWeaver.Ipc.Connection](../SysWeaver.Ipc.Connection/README.md), [SysWeaver.MicroServices.ServiceManager](../SysWeaver.MicroServices.ServiceManager/README.md)
