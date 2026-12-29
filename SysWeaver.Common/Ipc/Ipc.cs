using System;
using System.Threading;

namespace SysWeaver
{

    /// <summary>
    /// A server for calls from other processes on the same machine, implemented by the IpcService (SysWeaver.MicroService.Ipc).
    /// </summary>
    public interface IIpcServer
    {
        /// <summary>
        /// Start listening on a pipe.
        /// </summary>
        /// <param name="pipeName">The name of the pipe, ex: a new guid</param>
        /// <param name="user">Who may connect (in addition to the user of this process), see <see cref="IPlatformTools.CreateIpcPipe"/></param>
        /// <exception cref="Exception">The pipe is already open (by any process), or can't be created</exception>
        void OpenPipe(String pipeName, String user);

        /// <summary>
        /// Stop listening on a pipe and disconnect the clients.
        /// </summary>
        /// <param name="pipeName">The name of the pipe</param>
        /// <returns>True if closed, false if it wasn't open</returns>
        bool ClosePipe(String pipeName);
    }

    /// <summary>
    /// Implemented by the generated instances of an IPC interface (created by an IpcConnection), i.e the calls are executed by another process.
    /// </summary>
    public interface IIpcClient : IDisposable
    {
        /// <summary>
        /// The name of the pipe
        /// </summary>
        String PipeName { get; }
    }

    /// <summary>
    /// Pipe information for this process.
    /// </summary>
    public static class IpcPipe
    {
        /// <summary>
        /// The name of the pipe to the process that started this process, used by an IpcConnection that has no pipe name.
        /// Set by the service host in a user process, null if there is none.
        /// </summary>
        public static String ProcessPipeName;

        /// <summary>
        /// Use as the user to allow all users of this machine to connect to a pipe
        /// </summary>
        public const String AllUsers = "*";
    }

    /// <summary>
    /// Information about the IPC call that is executing.
    /// </summary>
    public sealed class IpcContext
    {
        /// <summary>
        /// Create a context (used by the IPC server)
        /// </summary>
        /// <param name="pipeName">The name of the pipe</param>
        /// <param name="user">The user that the pipe was opened for</param>
        /// <param name="cancel">Cancelled when the client disconnects or the pipe is closed</param>
        public IpcContext(String pipeName, String user, CancellationToken cancel)
        {
            PipeName = pipeName;
            User = user;
            Cancel = cancel;
        }

        /// <summary>
        /// The name of the pipe that the call came from
        /// </summary>
        public readonly String PipeName;

        /// <summary>
        /// The user that the pipe was opened for (<see cref="IIpcServer.OpenPipe"/>): the SID of the user for a user process on Windows,
        /// null if only the user of this process may connect, <see cref="IpcPipe.AllUsers"/> if the caller can be anyone.
        /// NOTE: the user of the server process may always connect too.
        /// </summary>
        public readonly String User;

        /// <summary>
        /// Cancelled when the client disconnects (ex: the caller cancelled or timed out) or the pipe is closed
        /// </summary>
        public readonly CancellationToken Cancel;

        /// <summary>
        /// The context of the call that is executing (flows with async code), null when not called through IPC
        /// </summary>
        public static IpcContext Current
        {
            get => Local.Value;
            set => Local.Value = value;
        }

        static readonly AsyncLocal<IpcContext> Local = new();
    }

}
