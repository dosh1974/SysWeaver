using System;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Parameters for the <see cref="IpcService"/>
    /// </summary>
    public sealed class IpcServiceParams
    {
        public override string ToString() => String.Concat(nameof(PipeName), ": ", PipeName.ToQuoted());

        /// <summary>
        /// Optional name of a pipe that is always open, for processes that aren't started by this service.
        /// Not needed for user processes, they get a pipe each (with a random name).
        /// </summary>
        public String PipeName;

        /// <summary>
        /// Who may connect to <see cref="PipeName"/>, in addition to the user that runs this service:
        /// null for no one else, "*" for all users of this machine, else a user name (or on Windows a SID).
        /// </summary>
        public String PipeUser;

        /// <summary>
        /// The maximum size in bytes of a request or response
        /// </summary>
        public int MaxMessageSize = 64 << 20;

        /// <summary>
        /// The maximum number of connections to a pipe, more clients have to wait
        /// </summary>
        public int MaxConnections = 64;

        /// <summary>
        /// Set to false to disable performance monitoring of the methods
        /// </summary>
        public bool PerMon = true;
    }
}
