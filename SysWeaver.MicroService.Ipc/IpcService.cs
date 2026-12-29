using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Ipc;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Micro service that makes the [IpcApi] methods of every local service (also services added later, removed with the service) available to other processes on this machine,
    /// using named pipes (unix domain sockets on Linux). It's a request / response api, as the [WebApi]: the client calls, the server responds.
    /// The other process uses an <see cref="IpcConnection"/>.
    /// </summary>
    /// <remarks>
    /// A pipe is protected by the OS, only the user that it's opened for (and the user of this process) can connect. A connected client can call all methods,
    /// use <see cref="IpcContext.Current"/> to find out where a call came from.
    /// </remarks>
    [IsMicroService]
    public sealed class IpcService : IIpcServer, IPerfMonitored, IDisposable
    {
        public override string ToString() => String.Concat("[Service] Methods: ", Methods.Count, ", Pipes: ", Pipes.Count);

        /// <summary>
        /// Create the service, adds the methods of the registered services
        /// </summary>
        /// <param name="manager">The service manager</param>
        /// <param name="p">The parameters, null for the defaults</param>
        public IpcService(ServiceManager manager, IpcServiceParams p = null)
        {
            p = p ?? new IpcServiceParams();
            Manager = manager;
            MaxMessageSize = p.MaxMessageSize;
            MaxConnections = Math.Max(1, p.MaxConnections);
            PerfMon.Enabled = p.PerMon;
            manager.OnServiceAdded += OnServiceAdded;
            manager.OnServiceRemoved += OnServiceRemoved;
            try
            {
                AddRegistered();
                if (!String.IsNullOrEmpty(p.PipeName))
                    OpenPipe(p.PipeName, String.IsNullOrEmpty(p.PipeUser) ? null : p.PipeUser);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        const String Prefix = "[IpcService] ";

        readonly ServiceManager Manager;
        readonly int MaxMessageSize;
        readonly int MaxConnections;
        readonly ConcurrentDictionary<String, IpcMethod> Methods = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<String, Pipe> Pipes = new(StringComparer.Ordinal);
        readonly Lock MethodLock = new();
        volatile bool IsDisposed;

        /// <inheritdoc/>
        public PerfMonitor PerfMon { get; } = new PerfMonitor(nameof(IpcService));

        /// <summary>
        /// The names of all methods that can be called
        /// </summary>
        public IReadOnlyList<String> MethodNames => Methods.Keys.Order(StringComparer.Ordinal).ToArray();


        #region Methods

        void AddRegistered()
        {
            foreach (var o in Manager.GetAll(ServiceInstanceTypes.LocalOnly, ServiceInstanceOrders.Oldest))
                AddObject(o);
        }

        void OnServiceAdded(Object instance, ServiceInfo info)
        {
            if (!info.Remote)
                AddObject(instance);
        }

        void OnServiceRemoved(Object instance, ServiceInfo info)
        {
            int count = 0;
            lock (MethodLock)
            {
                foreach (var m in Methods)
                    if (ReferenceEquals(m.Value.Instance, instance) && Methods.TryRemove(m))
                        ++count;
            }
            if (count <= 0)
                return;
            Manager.AddMessage(MessageLevels.Debug, $"{Prefix}Removed {count} IPC methods from type \"{instance.GetType()}\" ({instance})");
            //  Another instance may have methods with the same names (the first one is used)
            if (!IsDisposed)
                AddRegistered();
        }

        /// <summary>
        /// Find the [IpcApi] methods of a type: public methods with the attribute, and the implementations of interface methods with the attribute.
        /// </summary>
        static IEnumerable<KeyValuePair<String, MethodInfo>> FindMethods(Type t)
        {
            foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                if (m.IsDefined(typeof(IpcApiAttribute), true))
                    yield return new(IpcApiAttribute.GetFullName(m.DeclaringType, m), m);
            foreach (var i in t.GetInterfaces())
                foreach (var m in i.GetMethods())
                    if (m.IsDefined(typeof(IpcApiAttribute), false))
                        yield return new(IpcApiAttribute.GetFullName(i, m), m);
        }

        void AddObject(Object o)
        {
            var t = o.GetType();
            int count = 0;
            foreach (var x in FindMethods(t))
            {
                try
                {
                    lock (MethodLock)
                    {
                        if (Methods.TryGetValue(x.Key, out var current))
                        {
                            if (!ReferenceEquals(current.Instance, o))
                                Manager.AddMessage(MessageLevels.Warning, $"{Prefix}The IPC method {x.Key.ToQuoted()} of type \"{t}\" is ignored, type \"{current.Instance.GetType()}\" already has a method with that name");
                            continue;
                        }
                        Methods[x.Key] = new IpcMethod(o, x.Value, x.Key, PerfMon);
                        ++count;
                    }
                }
                catch (Exception ex)
                {
                    Manager.AddMessage(MessageLevels.Error, $"{Prefix}Failed to add the IPC method {x.Key.ToQuoted()} of type \"{t}\"", ex);
                }
            }
            if (count > 0)
                Manager.AddMessage(MessageLevels.Debug, $"{Prefix}Added {count} IPC methods from type \"{t}\" ({o})");
        }

        #endregion//Methods


        #region Pipes

        sealed class Pipe
        {
            public String Name;
            public String User;
            public readonly CancellationTokenSource Cancel = new();
            public Task Listener;
        }

        /// <inheritdoc/>
        public void OpenPipe(String pipeName, String user)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var p = new Pipe { Name = pipeName, User = user };
            if (!Pipes.TryAdd(pipeName, p))
                throw new ArgumentException("The pipe " + pipeName.ToQuoted() + " is already open", nameof(pipeName));
            try
            {
                //  Created here: it must exist (and any error must be reported) before the client is started
                var first = PlatformTools.Current.CreateIpcPipe(pipeName, user, true);
                p.Listener = Task.Run(() => Listen(p, first));
            }
            catch
            {
                Pipes.TryRemove(pipeName, out _);
                throw;
            }
            if (IsDisposed)
                ClosePipe(pipeName);
        }

        /// <inheritdoc/>
        public bool ClosePipe(String pipeName)
        {
            if (!Pipes.TryRemove(pipeName, out var p))
                return false;
            p.Cancel.Cancel();
            return true;
        }

        async Task Listen(Pipe p, NamedPipeServerStream next)
        {
            var cancel = p.Cancel.Token;
            using var gate = new SemaphoreSlim(MaxConnections);
            var active = new ConcurrentDictionary<Task, bool>();
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    try
                    {
                        next ??= PlatformTools.Current.CreateIpcPipe(p.Name, p.User, false);
                        await next.WaitForConnectionAsync(cancel).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancel.IsCancellationRequested)
                    {
                        //  Ex: the client disconnected at once
                        Manager.AddMessage(MessageLevels.Debug, $"{Prefix}Failed to accept a connection to pipe {p.Name.ToQuoted()}", ex);
                        next?.Dispose();
                        next = null;
                        await Task.Delay(100, cancel).ConfigureAwait(false);
                        continue;
                    }
                    await gate.WaitAsync(cancel).ConfigureAwait(false);
                    var s = next;
                    next = null;
                    var t = Serve(p, s, gate);
                    active[t] = true;
                    _ = t.ContinueWith(x => active.TryRemove(x, out _), TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                next?.Dispose();
                //  Serve never throws
                await Task.WhenAll(active.Keys).ConfigureAwait(false);
            }
        }

        async Task Serve(Pipe p, NamedPipeServerStream s, SemaphoreSlim gate)
        {
            await Task.Yield();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(p.Cancel.Token);
            try
            {
                using (s)
                {
                    var receiver = new IpcReceiver(s, MaxMessageSize);
                    IpcContext.Current = new IpcContext(p.Name, p.User, cts.Token);
                    for (; ; )
                    {
                        var request = await receiver.Receive(cts.Token).ConfigureAwait(false);
                        if (request == null)
                            break;
                        //  The client doesn't send anything while waiting for the response, so if this completes it has disconnected
                        var done = new Object();
                        Object state = null;
                        _ = receiver.Wait().ContinueWith(x =>
                        {
                            if (Interlocked.CompareExchange(ref state, cts, null) == null)
                                cts.Cancel();
                        }, TaskContinuationOptions.ExecuteSynchronously);
                        var response = await Execute(request, cts.Token).ConfigureAwait(false);
                        //  From now on the next request may arrive
                        if (Interlocked.CompareExchange(ref state, done, null) != null)
                            break;
                        await response.Send(s, cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                //  Disconnected or closed
            }
            catch (Exception ex)
            {
                Manager.AddMessage(MessageLevels.Warning, $"{Prefix}A connection to pipe {p.Name.ToQuoted()} was closed", ex);
            }
            finally
            {
                gate.Release();
            }
        }

        async Task<IpcMessageWriter> Execute(Byte[] request, CancellationToken cancel)
        {
            String name = null;
            try
            {
                var r = new IpcMessageReader(request);
                name = r.ReadString();
                var serName = r.ReadString();
                if (!Methods.TryGetValue(name, out var m))
                    return Error(IpcStatus.NotFound, null, "There is no IPC method named " + name.ToQuoted());
                var ser = SerManager.Get(serName);
                if (ser == null)
                    return Error(IpcStatus.BadRequest, null, "The serializer " + serName.ToQuoted() + " isn't registered");
                var args = m.ReadArgs(ref r, ser, cancel);
                ReadOnlyMemory<Byte> data;
                using (m.Tracker.Track())
                    data = await m.Invoke(args, ser).ConfigureAwait(false);
                if (data.Length >= MaxMessageSize)
                    return Error(IpcStatus.Exception, null, "The response is " + data.Length + " bytes, the maximum is " + MaxMessageSize + " bytes");
                var w = new IpcMessageWriter();
                w.WriteByte((Byte)IpcStatus.Ok);
                w.WriteRaw(data.Span);
                return w;
            }
            catch (IpcException ex) when (ex.Status == IpcStatus.BadRequest)
            {
                return Error(ex.Status, null, ex.Message);
            }
            catch (InvalidDataException ex) when (name == null)
            {
                return Error(IpcStatus.BadRequest, null, ex.Message);
            }
            catch (Exception ex)
            {
                if (!cancel.IsCancellationRequested)
                    Manager.AddMessage(MessageLevels.Warning, $"{Prefix}The IPC method {name.ToQuoted()} failed", ex);
                return Error(IpcStatus.Exception, ex.GetType().FullName, ex.Message);
            }
        }

        static IpcMessageWriter Error(IpcStatus status, String type, String message)
        {
            var w = new IpcMessageWriter();
            w.WriteByte((Byte)status);
            w.WriteString(type);
            w.WriteRaw(Encoding.UTF8.GetBytes(message ?? ""));
            return w;
        }

        #endregion//Pipes

        /// <summary>
        /// Close all pipes, waits (at most 5 seconds) for the calls in progress
        /// </summary>
        public void Dispose()
        {
            if (IsDisposed)
                return;
            IsDisposed = true;
            Manager.OnServiceAdded -= OnServiceAdded;
            Manager.OnServiceRemoved -= OnServiceRemoved;
            var listeners = Pipes.Values.Select(x => x.Listener).Where(x => x != null).ToArray();
            foreach (var name in Pipes.Keys.ToArray())
                ClosePipe(name);
            try
            {
                Task.WaitAll(listeners, 5000);
            }
            catch
            {
            }
        }
    }

}
