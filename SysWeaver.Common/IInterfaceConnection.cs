using System;

namespace SysWeaver
{
    /// <summary>
    /// The parameters of a connection to another process or server, that can create instances of interfaces that use the connection.
    /// Implemented by RemoteConnection (SysWeaver.Remote.Connection) and IpcConnection (SysWeaver.Ipc.Connection).
    /// The service manager finds these types by name when an interface is used in a manifest, so that it doesn't depend on them.
    /// </summary>
    public interface IInterfaceConnection
    {
        /// <summary>
        /// Create an instance of an interface that uses the connection
        /// </summary>
        /// <param name="interfaceType">The interface, must inherit <see cref="IDisposable"/></param>
        /// <returns>An instance that can be cast to the interface, the caller owns it and should dispose it</returns>
        IDisposable Create(Type interfaceType);
    }
}
