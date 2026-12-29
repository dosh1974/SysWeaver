using System;
using System.Reflection;

namespace SysWeaver.Ipc
{
    /// <summary>
    /// Parameters for a connection to the IpcService (SysWeaver.MicroService.Ipc) of another process on the same machine,
    /// and the factory (<see cref="Create{T}"/>) that creates an instance of an interface that calls that process.
    /// </summary>
    /// <remarks>
    /// Every method of the interface (and the interfaces that it inherits) is a call, the name is given by the optional <see cref="IpcApiPrefixAttribute"/> and <see cref="IpcApiAttribute"/>
    /// (see <see cref="IpcApiAttribute.GetFullName"/>). Use the same interface in both processes and the names always match.
    /// The methods must return a Task, Task'1, ValueTask or ValueTask'1 and can have any number of parameters.
    /// A <see cref="System.Threading.CancellationToken"/> parameter isn't sent, it cancels the call (and the <see cref="IpcContext.Cancel"/> in the other process).
    /// </remarks>
    public class IpcConnection : IInterfaceConnection
    {
        /// <summary>
        /// Shows the pipe name
        /// </summary>
        public override string ToString() => "Pipe: " + (PipeName ?? IpcPipe.ProcessPipeName).ToQuoted();

        /// <summary>
        /// The name of the pipe, if null or empty the pipe to the process that started this process is used (<see cref="IpcPipe.ProcessPipeName"/>), ex: from a user process to it's service.
        /// </summary>
        public String PipeName;

        /// <summary>
        /// The serializer (file extension name) to use for the arguments and return values, must be registered in both processes
        /// </summary>
        public String Serializer = "json";

        /// <summary>
        /// The maximum time in milliseconds for a call (including connecting), less or equal to zero for no limit.
        /// </summary>
        public int TimeoutInMilliSeconds = 60000;

        /// <summary>
        /// The maximum time in milliseconds to wait for the pipe when connecting
        /// </summary>
        public int ConnectTimeoutInMilliSeconds = 5000;

        /// <summary>
        /// Maximum number of concurrent calls, more calls have to wait
        /// </summary>
        public int MaxConcurrency = 16;

        /// <summary>
        /// The maximum size in bytes of a request or response
        /// </summary>
        public int MaxMessageSize = 64 << 20;

        /// <summary>
        /// Create an instance of an interface that calls the other process. Nothing is connected until the first call.
        /// </summary>
        /// <typeparam name="T">The interface, must inherit <see cref="IDisposable"/></typeparam>
        /// <returns>An instance (thread safe), the caller owns it and should dispose it</returns>
        /// <exception cref="NotSupportedException">The interface is invalid</exception>
        /// <exception cref="Exception">A parameter is invalid, ex: there is no pipe name</exception>
        public T Create<T>() where T : class, IDisposable => (T)Create(typeof(T));

        /// <summary>
        /// Create an instance of an interface that calls the other process. Non-generic version of <see cref="Create{T}"/>.
        /// </summary>
        /// <param name="t">The interface, must inherit <see cref="IDisposable"/></param>
        /// <returns>An instance (thread safe) that can be cast to the interface and to <see cref="IIpcClient"/>, the caller owns it and should dispose it</returns>
        public IDisposable Create(Type t)
        {
            var methods = IpcClientMethod.GetAll(t);
            var client = new IpcClient(this);
            var p = (IpcProxy)DispatchProxy.Create(t, typeof(IpcProxy));
            p.Init(client, methods);
            return p;
        }
    }
}
