using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Serialization;

namespace SysWeaver.Ipc
{
    /// <summary>
    /// Sends requests to an IPC server and waits for the responses, keeps connections open for later calls.
    /// </summary>
    sealed class IpcClient : IDisposable
    {
        public IpcClient(IpcConnection p)
        {
            PipeName = String.IsNullOrEmpty(p.PipeName) ? IpcPipe.ProcessPipeName : p.PipeName;
            if (String.IsNullOrEmpty(PipeName))
                throw new ArgumentException("No pipe name: set " + nameof(IpcConnection) + "." + nameof(IpcConnection.PipeName) + ", or start this process from a service that has an IPC server");
            ClientPipeName = PlatformTools.Current.GetIpcClientPipeName(PipeName);
            Ser = SerManager.Get(p.Serializer ?? "json") ?? throw new ArgumentException("The serializer " + p.Serializer.ToQuoted() + " isn't registered");
            SerName = p.Serializer ?? "json";
            Timeout = p.TimeoutInMilliSeconds;
            ConnectTimeout = Math.Max(1, p.ConnectTimeoutInMilliSeconds);
            MaxMessageSize = p.MaxMessageSize;
            Gate = new SemaphoreSlim(Math.Max(1, p.MaxConcurrency));
        }

        public readonly String PipeName;
        public readonly ISerializerType Ser;
        public readonly String SerName;
        readonly String ClientPipeName;
        readonly int Timeout;
        readonly int ConnectTimeout;
        readonly int MaxMessageSize;
        readonly SemaphoreSlim Gate;
        readonly ConcurrentStack<Connection> Idle = new();
        readonly CancellationTokenSource Disposed = new();

        sealed class Connection : IDisposable
        {
            public Connection(NamedPipeClientStream s, int maxSize)
            {
                S = s;
                Receiver = new IpcReceiver(s, maxSize);
            }
            public readonly NamedPipeClientStream S;
            public readonly IpcReceiver Receiver;
            public void Dispose() => S.Dispose();
        }

        async Task<Connection> Connect(CancellationToken cancel)
        {
            //  An idle connection that has received something is closed by the server
            while (Idle.TryPop(out var c))
            {
                if (!c.Receiver.Wait().IsCompleted)
                    return c;
                c.Dispose();
            }
            //  Identification: the server can see who we are, but never act as us
            var s = new NamedPipeClientStream(".", ClientPipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await s.ConnectAsync(ConnectTimeout, cancel).ConfigureAwait(false);
                return new Connection(s, MaxMessageSize);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Send a request and wait for the response.
        /// </summary>
        /// <param name="name">The name of the method (for messages)</param>
        /// <param name="request">The request</param>
        /// <param name="callerCancel">Cancels the call</param>
        /// <returns>The serialized return value</returns>
        public async Task<ReadOnlyMemory<Byte>> Call(String name, IpcMessageWriter request, CancellationToken callerCancel)
        {
            if (request.Size > MaxMessageSize)
                throw new ArgumentException("The IPC request " + name.ToQuoted() + " is " + request.Size + " bytes, the maximum is " + MaxMessageSize + " bytes");
            ObjectDisposedException.ThrowIf(Disposed.IsCancellationRequested, this);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCancel, Disposed.Token);
            if (Timeout > 0)
                cts.CancelAfter(Timeout);
            var cancel = cts.Token;
            Byte[] response;
            try
            {
                await Gate.WaitAsync(cancel).ConfigureAwait(false);
                try
                {
                    Connection c;
                    try
                    {
                        c = await Connect(cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
                    {
                        throw new IpcException(IpcStatus.Disconnected, "Failed to connect to the IPC pipe " + PipeName.ToQuoted() + ": " + ex.Message, null, ex);
                    }
                    bool keep = false;
                    try
                    {
                        await request.Send(c.S, cancel).ConfigureAwait(false);
                        response = await c.Receiver.Receive(cancel).ConfigureAwait(false);
                        keep = response != null;
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        //  EndOfStreamException is an IOException
                        throw new IpcException(IpcStatus.Disconnected, "The IPC connection was lost when calling " + name.ToQuoted(), null, ex);
                    }
                    finally
                    {
                        if (keep)
                            Return(c);
                        else
                            c.Dispose();
                    }
                }
                finally
                {
                    Gate.Release();
                }
            }
            catch (OperationCanceledException) when (!callerCancel.IsCancellationRequested)
            {
                ObjectDisposedException.ThrowIf(Disposed.IsCancellationRequested, this);
                throw new TimeoutException("The IPC call " + name.ToQuoted() + " timed out after " + Timeout + " ms");
            }
            if (response == null)
                throw new IpcException(IpcStatus.Disconnected, "The IPC connection was closed when calling " + name.ToQuoted());
            var r = new IpcMessageReader(response);
            var status = (IpcStatus)r.ReadByte();
            if (status == IpcStatus.Ok)
                return r.Remaining;
            var type = r.ReadString();
            throw new IpcException(status, Encoding.UTF8.GetString(r.Remaining.Span), type.Length > 0 ? type : null);
        }

        void Return(Connection c)
        {
            //  Start waiting now, to detect if the server disconnects
            c.Receiver.Wait();
            Idle.Push(c);
            if (Disposed.IsCancellationRequested)
                CloseIdle();
        }

        void CloseIdle()
        {
            while (Idle.TryPop(out var c))
                c.Dispose();
        }

        public void Dispose()
        {
            Disposed.Cancel();
            CloseIdle();
        }
    }
}
