using System;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

#pragma warning disable CA1416

namespace SysWeaver
{
    public sealed partial class WindowsPlatformTools
    {

        /// <inheritdoc/>
        public NamedPipeServerStream CreateIpcPipe(String pipeName, String user, bool first)
        {
            var sec = new PipeSecurity();
            //  Named pipes can be opened from other machines (SMB), IPC is only for this machine
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            using (var id = WindowsIdentity.GetCurrent())
                sec.AddAccessRule(new PipeAccessRule(id.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            if (user != null)
            {
                //  No CreateNewInstance: a client must not be able to act as the server
                sec.AddAccessRule(new PipeAccessRule(GetIpcSid(user), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }
            return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 0, 0, sec);
        }

        static SecurityIdentifier GetIpcSid(String user)
        {
            if (user == IpcPipe.AllUsers)
                return new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            if (user.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return new SecurityIdentifier(user);
            return (SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier));
        }

    }
}
