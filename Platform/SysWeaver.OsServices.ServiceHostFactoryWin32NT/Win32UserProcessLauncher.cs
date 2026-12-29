using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

#pragma warning disable CA1416

namespace SysWeaver.OsServices
{
    /// <summary>
    /// Starts processes in the sessions of the logged in users, only works when running as LocalSystem (needs SeTcbPrivilege).
    /// </summary>
    sealed class Win32UserProcessLauncher : IUserProcessLauncher
    {
        public Win32UserProcessLauncher(bool physicalOnly)
        {
            PhysicalOnly = physicalOnly;
        }

        readonly bool PhysicalOnly;
        //  Sessions where the user has logged off, but the session may not be gone yet
        readonly HashSet<int> LoggedOff = new();

        /// <summary>
        /// Call when a user logs on or off
        /// </summary>
        public void OnLog(int sessionId, bool loggedOn)
        {
            lock (LoggedOff)
            {
                if (loggedOn)
                    LoggedOff.Remove(sessionId);
                else
                    LoggedOff.Add(sessionId);
            }
        }

        public IReadOnlyCollection<int> GetSessions()
        {
            var res = new List<int>();
            var all = new HashSet<int>();
            var physical = (int)WTSGetActiveConsoleSessionId();
            if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var data, out var count))
                throw new Win32Exception();
            try
            {
                var size = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (int i = 0; i < count; ++i)
                {
                    var id = Marshal.PtrToStructure<WTS_SESSION_INFO>(data + i * size).SessionId;
                    all.Add(id);
                    //  Session 0 is for services
                    if ((id == 0) || (PhysicalOnly && (id != physical)))
                        continue;
                    if (HasUser(id))
                        res.Add(id);
                }
            }
            finally
            {
                WTSFreeMemory(data);
            }
            lock (LoggedOff)
            {
                LoggedOff.IntersectWith(all);
                res.RemoveAll(LoggedOff.Contains);
            }
            return res;
        }

        static bool HasUser(int sessionId)
        {
            const int WTSUserName = 5;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSUserName, out var name, out _))
                return false;
            try
            {
                return !String.IsNullOrEmpty(Marshal.PtrToStringUni(name));
            }
            finally
            {
                WTSFreeMemory(name);
            }
        }

        public UserProcess Start(int sessionId, Func<String, String> getArgs)
        {
            if (!WTSQueryUserToken((uint)sessionId, out var token))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to get the user token of session " + sessionId + " (the service must run as LocalSystem): " + Marshal.GetLastPInvokeErrorMessage());
            using (token)
            {
                String user, sid;
                using (var id = new WindowsIdentity(token.DangerousGetHandle()))
                {
                    sid = id.User.Value;
                    user = id.Name;
                }
                var cmd = ServiceHost.GetCommand(getArgs(sid));
                //  The process is controlled using it's standard input, only the process has the read end so it's closed if this process dies
                var stdIn = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                try
                {
                    var p = CreateProcess(token, cmd, stdIn.ClientSafePipeHandle);
                    stdIn.DisposeLocalCopyOfClientHandle();
                    return new UserProcess(p, user, stdIn);
                }
                catch
                {
                    stdIn.Dispose();
                    throw;
                }
            }
        }

        static Process CreateProcess(SafeAccessTokenHandle token, String cmd, SafeHandle stdIn)
        {
            const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
            const uint EXTENDED_STARTUPINFO_PRESENT = 0x80000;
            const uint CREATE_NO_WINDOW = 0x8000000;
            const int STARTF_USESTDHANDLES = 0x100;
            var PROC_THREAD_ATTRIBUTE_HANDLE_LIST = new IntPtr(0x20002);

            var env = IntPtr.Zero;
            var attr = IntPtr.Zero;
            var attrInit = false;
            var handles = IntPtr.Zero;
            var inherit = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
            //  There is no one to read the output
            using var nul = CreateFileW("NUL", 0x40000000 /* GENERIC_WRITE */, 3 /* share read and write */, ref inherit, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
            if (nul.IsInvalid)
                throw new Win32Exception();
            try
            {
                if (!CreateEnvironmentBlock(out env, token, false))
                    throw new Win32Exception();
                //  Only these handles are inherited, not everything that is inheritable in the service
                handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
                Marshal.WriteIntPtr(handles, 0, stdIn.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size, nul.DangerousGetHandle());
                var attrSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
                attr = Marshal.AllocHGlobal(attrSize);
                if (!InitializeProcThreadAttributeList(attr, 1, 0, ref attrSize))
                    throw new Win32Exception();
                attrInit = true;
                if (!UpdateProcThreadAttribute(attr, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, 2 * IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                var si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                si.StartupInfo.lpDesktop = @"winsta0\default";
                si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
                si.StartupInfo.hStdInput = stdIn.DangerousGetHandle();
                si.StartupInfo.hStdOutput = nul.DangerousGetHandle();
                si.StartupInfo.hStdError = nul.DangerousGetHandle();
                si.lpAttributeList = attr;
                //  The command line buffer may be changed by the function
                var cmdLine = (cmd + '\0').ToCharArray();
                if (!CreateProcessAsUserW(token, null, cmdLine, IntPtr.Zero, IntPtr.Zero, true,
                    CREATE_UNICODE_ENVIRONMENT | EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW, env, EnvInfo.ExecutableDir, ref si, out var pi))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Failed to start " + cmd.ToQuoted() + ": " + Marshal.GetLastPInvokeErrorMessage());
                try
                {
                    //  The process id can't be reused while we have a handle
                    var p = Process.GetProcessById(pi.dwProcessId);
                    _ = p.SafeHandle;
                    return p;
                }
                finally
                {
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }
            }
            finally
            {
                if (attrInit)
                    DeleteProcThreadAttributeList(attr);
                Marshal.FreeHGlobal(attr);
                Marshal.FreeHGlobal(handles);
                if (env != IntPtr.Zero)
                    DestroyEnvironmentBlock(env);
            }
        }

        #region Win32

        [StructLayout(LayoutKind.Sequential)]
        struct WTS_SESSION_INFO
        {
            public int SessionId;
            public IntPtr WinStationName;
            public int State;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public String lpReserved;
            public String lpDesktop;
            public String lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll")]
        static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQueryUserToken(uint sessionId, out SafeAccessTokenHandle token);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr env, SafeAccessTokenHandle token, bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool DestroyEnvironmentBlock(IntPtr env);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFileW(String name, uint access, uint share, ref SECURITY_ATTRIBUTES security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, String application, [In, Out] char[] commandLine, IntPtr processSecurity, IntPtr threadSecurity,
            bool inheritHandles, uint flags, IntPtr env, String currentDirectory, ref STARTUPINFOEX startup, out PROCESS_INFORMATION info);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        #endregion//Win32
    }
}
