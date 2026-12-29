using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

#pragma warning disable CA1416

namespace SysWeaver
{
    public sealed partial class LinuxPlatformTools
    {

        [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
        static extern int IpcChown([MarshalAs(UnmanagedType.LPUTF8Str)] String path, uint owner, uint group);

        /// <inheritdoc/>
        /// <remarks>A fixed folder: the default of .NET is the temp folder, that can be different for the two processes (TMPDIR)</remarks>
        public String GetIpcClientPipeName(String pipeName)
        {
            if (pipeName.AsSpan().ContainsAny('/', '\0'))
                throw new ArgumentException("Invalid pipe name " + pipeName.ToQuoted(), nameof(pipeName));
            return "/tmp/SysWeaver.Ipc." + pipeName;
        }

        /// <inheritdoc/>
        public NamedPipeServerStream CreateIpcPipe(String pipeName, String user, bool first)
        {
            var path = GetIpcClientPipeName(pipeName);
            //  Resolve the user first, so that nothing is created for an unknown user
            uint uid = 0;
            var chown = first && (user != null) && (user != IpcPipe.AllUsers);
            if (chown)
                uid = GetIpcUserId(user);
            var s = new NamedPipeServerStream(path, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));
            if (!first)
                return s;
            try
            {
                //  Write permission is needed to connect to a unix domain socket
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (user == IpcPipe.AllUsers)
                    mode |= UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
                File.SetUnixFileMode(path, mode);
                if (chown && (IpcChown(path, uid, uint.MaxValue) != 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to change the owner of " + path.ToQuoted() + " to " + user.ToQuoted());
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        static uint GetIpcUserId(String user)
        {
            if (uint.TryParse(user, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                return id;
            foreach (var line in File.ReadLines("/etc/passwd"))
            {
                //  name:password:uid:gid:...
                var p = line.Split(':');
                if ((p.Length > 2) && (p[0] == user) && uint.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out id))
                    return id;
            }
            throw new ArgumentException("Unknown user " + user.ToQuoted(), nameof(user));
        }

    }
}
