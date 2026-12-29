# SysWeaver.Ipc.Connection

[⬆ SysWeaver overview](../README.md)

> Client for calls between processes on the same machine: describe the api as a C# interface, `IpcConnection.Create<T>()` returns an instance that calls the other process through a named pipe.

| | |
|---|---|
| **Layer** | Remote APIs and networking |
| **Kind** | Library |
| **Platform** | Windows (named pipes) and Linux (unix domain sockets) |

## Purpose

The local counterpart of [SysWeaver.Remote.Connection](../SysWeaver.Remote.Connection/README.md). The other process runs the `IpcService` of [SysWeaver.MicroService.Ipc](../SysWeaver.MicroService.Ipc/README.md). Request / response only (the client calls, the server responds).

## Using it

Share an interface between the two processes (the service can implement it, then the names always match):

```csharp
[IpcApiPrefix("Printer")]
public interface IPrinter : IDisposable
{
    [IpcApi] Task<PrinterStatus> GetStatus(String printer, CancellationToken cancel);
}

using var printer = new IpcConnection { PipeName = "MyPipe" }.Create<IPrinter>();
var status = await printer.GetStatus("Office", default);
```

In a user process (see [SysWeaver.OsServices](../SysWeaver.OsServices/README.md)) the pipe name can be left out. An interface with `[IpcApi]` methods can also be an entry of a service manifest, then other services get it as a constructor argument:

```json
{ "Type": "MyApp.IPrinter, MyApp" }
```

- The interface must inherit `IDisposable`, and the methods must return `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>`; any number of parameters
- `[IpcApi("name")]` and `[IpcApiPrefix("prefix")]` set the name of the call, on the client they are optional (default the method name)
- A `CancellationToken` parameter isn't sent: it cancels the call, and `IpcContext.Cancel` (or the `CancellationToken` parameter) of the method in the other process
- Failures: `IpcException` (`Status`, and `RemoteType` when the method threw an exception), `TimeoutException`, `OperationCanceledException`

## Key components

- [`IpcConnection`](IpcConnection.cs) — parameters (pipe, serializer, time-outs, concurrency, message size) and `Create`
- [`IpcProtocol`](IpcProtocol.cs) — the messages, shared with the server

## Limitations and considerations

- Connections are kept open and reused, one call at a time per connection (`MaxConcurrency` connections)
- After `Disconnected` it's unknown if the call was executed, nothing is retried
- The serializer (default "json") must be registered in both processes

## Relationships

- **Project:** [`SysWeaver.Ipc.Connection.csproj`](SysWeaver.Ipc.Connection.csproj)
- **Builds on:** [SysWeaver.Common](../SysWeaver.Common/README.md) (the attributes, `IpcContext`, `IPlatformTools.CreateIpcPipe`), [SysWeaver.Serialization](../SysWeaver.Serialization/README.md)
- **Used by:** [SysWeaver.MicroService.Ipc](../SysWeaver.MicroService.Ipc/README.md) (the service manager finds it by name for manifest entries, the application must reference this project)
