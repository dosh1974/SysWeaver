using System;
using System.Runtime.InteropServices;
using System.Diagnostics;
//using System.Management;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Management;

namespace SysWeaver
{
    /// <summary>
    /// Windows implementation of <see cref="IPlatformTools"/>.
    /// </summary>
    /// <remarks>
    /// <para>Not referenced directly: <see cref="PlatformTools.Current"/> loads it by name ("SysWeaver.WindowsPlatformTools, SysWeaver.Common.Windows") when running on Windows,
    /// so the assembly only needs to be deployed with the application.</para>
    /// <para>Uses WMI for the OS name, a "Processor Information" performance counter for CPU usage, GlobalMemoryStatusEx for memory,
    /// FlushFileBuffers, ExitWindowsEx and directory ACLs.</para>
    /// <para>The performance counter is created on the first <see cref="GetCpuUsage(out double)"/> and WMI is queried on the first <see cref="OsFriendlyName"/> (both are slow, so not at creation);
    /// if the counter can't be created <see cref="GetCpuUsage(out double)"/> returns false,
    /// and if WMI fails <see cref="OsFriendlyName"/> falls back to <see cref="RuntimeInformation.OSDescription"/>.</para>
    /// </remarks>
    public sealed partial class WindowsPlatformTools : IPlatformTools
    {
        /// <summary>
        /// Returns "Windows".
        /// </summary>
        public string Name => "Windows";

        /// <summary>
        /// Returns "C:\Keys".
        /// </summary>
        public String DefaultKeyDir => @"C:\Keys";

        /// <summary>
        /// The WMI caption of the OS with build number and bitness, ex: "Microsoft Windows 11 Pro build 26100 (64 bits)".
        /// </summary>
        public string OsFriendlyName => OsName.Value;

        /// <summary>
        /// The OS name is queried (WMI, slow) on first use, not when the platform tools are created.
        /// </summary>
        readonly Lazy<String> OsName = new Lazy<String>(GetOsFriendlyName);


        /// <summary>
        /// Flushes the OS buffers of a file to disc using FlushFileBuffers.
        /// </summary>
        /// <param name="h">The file handle, must have write access.</param>
        /// <returns>True if successful, false on failure (ex: a handle without write access). Exceptions (ex: a null handle) are tracked in the stats, a failed FlushFileBuffers call isn't.</returns>
        public bool FlushToDisc(SafeHandle h)
        {
            try
            {
                return FlushFileBuffers(h.DangerousGetHandle());
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
                return false;
            }
        }


        /// <summary>
        /// Gets the physical memory size using GlobalMemoryStatusEx.
        /// </summary>
        /// <param name="availableBytes">Receives the available physical memory in bytes, 0 on failure.</param>
        /// <param name="totalBytes">Receives the total physical memory in bytes, 0 on failure.</param>
        /// <returns>True if successful, false on failure (the exception is tracked in the stats).</returns>
        public bool GetMemorySize(out ulong availableBytes, out ulong totalBytes)
        {
            try
            {
                var ms = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(ms))
                {
                    availableBytes = ms.ullAvailPhys;
                    totalBytes = ms.ullTotalPhys;
                }else
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError(), nameof(GlobalMemoryStatusEx) + " failed");
                }
                return true;
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
                availableBytes = 0;
                totalBytes = 0;
                return false;
            }
        }

#pragma warning disable CA1416

        /// <summary>
        /// Holds the CPU usage counter, created (and primed) on the first use of <see cref="GetCpuUsage(out double)"/>, not when the platform tools are created
        /// (most processes never ask for the CPU usage, and creating the counter is slow).
        /// </summary>
        static class Cpu
        {
            public static readonly PerformanceCounter Counter = Create();

            static PerformanceCounter Create()
            {
                //  Performance counters may be corrupted or disabled, that should only affect GetCpuUsage
                PerformanceCounter c = null;
                try
                {
                    c = new PerformanceCounter("Processor Information", "% Processor Time", "_Total");
                    c.NextValue();
                    Thread.Sleep(10);
                    c.NextValue();
                }
                catch
                {
                    c?.Dispose();
                    c = null;
                }
                return c;
            }
        }

        /// <summary>
        /// Gets the total CPU usage from the "Processor Information\% Processor Time\_Total" performance counter.
        /// </summary>
        /// <param name="cpuUsage">Receives the CPU usage in percent, 0 on failure.</param>
        /// <returns>True if successful, false on failure (the exception is tracked in the stats).</returns>
        /// <remarks>The value is averaged over the time since the previous call (by any caller, the counter is shared and calls are serialized).</remarks>
        public bool GetCpuUsage(out double cpuUsage)
        {
            try
            {
                var c = Cpu.Counter;
                if (c == null)
                {
                    cpuUsage = 0;
                    return false;
                }
                lock (c)
                    cpuUsage = c.NextValue();
                return true;
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
            }
            cpuUsage = 0;
            return false;
        }

        /// <summary>
        /// Reboots the computer using ExitWindowsEx (planned shutdown, not forced) after enabling the SeShutdownPrivilege.
        /// </summary>
        /// <returns>True if the reboot was initiated, false if the privilege couldn't be enabled or the call failed.</returns>
        public bool Reboot()
            => ExitWindows(ExitWindowsFlags.Reboot, ShutdownReason.FlagPlanned, true);


        /// <summary>
        /// The name of the built-in administrator account: the local account whose SID ends with the RID 500 (it may be renamed or localized),
        /// "Administrator" if it can't be found.
        /// </summary>
        public String AdminUserName => InternalAdminUserName.Value;

        static readonly Lazy<String> InternalAdminUserName = new Lazy<string>(GetAdminUserName);

        static String GetAdminUserName()
        {
            try
            {
                using ManagementObjectSearcher searcher = new("SELECT Name, SID FROM Win32_UserAccount WHERE LocalAccount = TRUE");
                using var res = searcher.Get();
                foreach (ManagementObject x in res)
                {
                    using (x)
                    {
                        var sid = x["SID"]?.ToString();
                        if ((sid != null) && sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && sid.EndsWith("-500", StringComparison.Ordinal))
                        {
                            var name = x["Name"]?.ToString();
                            if (!String.IsNullOrEmpty(name))
                                return name;
                        }
                    }
                }
            }
            catch
            {
            }
            return "Administrator";
        }

        /// <summary>
        /// Unblock a local user account: clears the "disabled" and "locked out" flags (same as "net user NAME /active:yes"), using NetUserSetInfo.
        /// Requires that the process runs elevated.
        /// </summary>
        /// <param name="userName">The name of the local user, null or empty for the built-in administrator account (<see cref="AdminUserName"/>)</param>
        /// <returns>null if successful (or the account wasn't blocked), else the exception that occurred (also tracked in the stats).</returns>
        public Exception UnblockUser(String userName)
        {
            try
            {
                userName = userName?.Trim();
                if (String.IsNullOrEmpty(userName))
                    userName = AdminUserName;
                if ((userName.Length > 256) || (userName.IndexOfAny(InvalidUserNameChars) >= 0))
                    throw new ArgumentException("Invalid user name \"" + userName + "\"", nameof(userName));
                var err = NetUserGetInfo(null, userName, 1, out var buf);
                if (err != 0)
                    throw NetApiException(err, "Failed to get the account of \"" + userName + "\"");
                uint flags;
                try
                {
                    flags = Marshal.PtrToStructure<USER_INFO_1>(buf).usri1_flags;
                }
                finally
                {
                    NetApiBufferFree(buf);
                }
                const uint clear = UF_ACCOUNTDISABLE | UF_LOCKOUT;
                if ((flags & clear) == 0)
                    return null;
                var info = new USER_INFO_1008
                {
                    usri1008_flags = flags & ~clear,
                };
                err = NetUserSetInfo(null, userName, 1008, ref info, out var _);
                if (err != 0)
                    throw NetApiException(err, "Failed to unblock the account of \"" + userName + "\"");
                return null;
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
                return ex;
            }
        }

        static readonly char[] InvalidUserNameChars = "\"/\\[]:;|=,+*?<>\0\r\n\t".ToCharArray();

        static Exception NetApiException(int err, String message)
        {
            var text = err switch
            {
                NERR_UserNotFound => "The user name could not be found",
                NERR_InvalidComputer => "The computer name is invalid",
                _ => new System.ComponentModel.Win32Exception(err).Message,
            };
            var m = String.Concat(message, ": ", text, " (", err.ToString(), ')');
            return err == ERROR_ACCESS_DENIED ? new UnauthorizedAccessException(m) : new Exception(m);
        }


        static readonly SecurityIdentifier Everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);


        static readonly FileSystemAccessRule FullAll = new FileSystemAccessRule(
            Everyone,
            FileSystemRights.FullControl,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
            PropagationFlags.None,
            AccessControlType.Allow);


        /// <summary>
        /// Find the *.exe files that are PE executable images (console or gui subsystem, not dll's), see <see cref="ExecutableFinder"/>.
        /// </summary>
        /// <param name="folder">The folder (not recursive).</param>
        /// <returns>The executables, the best guess for the main executable first.</returns>
        public IReadOnlyList<ExecutableFile> FindExecutables(String folder)
        {
            try
            {
                return ExecutableFinder.Find(folder, true);
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
                return Array.Empty<ExecutableFile>();
            }
        }

        /// <summary>
        /// Nothing to do on Windows (execution isn't controlled by a file mode bit).
        /// </summary>
        /// <param name="file">Ignored.</param>
        /// <returns>Always null.</returns>
        public Exception MakeExecutable(String file) => null;

        /// <summary>
        /// Allow everyone to read and write a directory and everything inside it, by adding an inheritable full control rule for "Everyone" (if missing).
        /// </summary>
        /// <param name="directoryName">The directory</param>
        /// <returns>Null if successful, else the exception that occurred (also tracked in the stats), ex: a <see cref="DirectoryNotFoundException"/>.</returns>
        /// <remarks>
        /// The rule applies to the directory itself and is inherited by all files and sub directories.
        /// An existing Everyone rule only counts if it grants full control to the directory itself and its descendants
        /// (so directories processed by older versions, that only got an inherit-only rule, are fixed).
        /// A non inherited rule added by older versions (using <see cref="PropagationFlags.NoPropagateInherit"/>, only inherited by direct children) is replaced,
        /// same as <see cref="PathExt.AllowAllAccess(string)"/>.
        /// This makes files and folders created by a service (ex: running as SYSTEM) modifiable by users (without an UAC prompt) and vice versa.
        /// </remarks>
        public Exception MakeDirectoryAccessableToEveryOne(String directoryName)
        {
            try
            {
                var t = new DirectoryInfo(directoryName);
                var ac = t.GetAccessControl();
                bool exist = false;
                bool foundOld = false;
                foreach (FileSystemAccessRule x in ac.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (!x.IdentityReference.Value.FastEquals(Everyone.Value))
                        continue;
                    if (x.AccessControlType != AccessControlType.Allow)
                        continue;
                    if ((x.FileSystemRights & FullAll.FileSystemRights) != FullAll.FileSystemRights)
                        continue;
                    if ((x.InheritanceFlags & FullAll.InheritanceFlags) != FullAll.InheritanceFlags)
                        continue;
                    if (x.PropagationFlags == PropagationFlags.NoPropagateInherit)
                    {
                        //  Rule added by older versions (only inherited by direct children), replace it
                        if ((!x.IsInherited) && (x.FileSystemRights == FullAll.FileSystemRights) && (x.InheritanceFlags == FullAll.InheritanceFlags))
                            foundOld = true;
                        continue;
                    }
                    if (x.PropagationFlags != PropagationFlags.None)
                        continue;
                    exist = true;
                }
                if ((!exist) || foundOld)
                {
                    if (foundOld)
                        ac.RemoveAccessRuleSpecific(new FileSystemAccessRule(Everyone, FileSystemRights.FullControl, FullAll.InheritanceFlags, PropagationFlags.NoPropagateInherit, AccessControlType.Allow));
                    if (!exist)
                        ac.AddAccessRule(FullAll);
                    //  Writing the security descriptor propagates the inheritable rule to all existing (inheriting) files and sub folders
                    t.SetAccessControl(ac);
                }
                return null;
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
                return ex;
            }
        }

        static int GetARCHFriendlyBits(Architecture architecture)
        {
            return architecture switch
            {
                Architecture.X64 => 64,
                Architecture.X86 => 32,
                Architecture.Arm64 => 64,
                Architecture.Arm => 32,
                Architecture.Wasm => -1,
                Architecture.S390x => -1,
                _ => -1,
            };
        }

        static string GetOsFriendlyName()
        {
            //  WMI may be broken or disabled, fall back to the runtime description
            try
            {
                using ManagementObjectSearcher searcher = new("SELECT Caption FROM Win32_OperatingSystem");
                using var res = searcher.Get();
                using ManagementObject os = res.Cast<ManagementObject>().First();
                if (os["Caption"]?.ToString() is string osResult)
                    return $"{osResult} build {Environment.OSVersion.Version.Build} ({GetARCHFriendlyBits(RuntimeInformation.OSArchitecture)} bits)";
            }
            catch
            {
            }
            return $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})";
        }

#pragma warning restore CA1416

        #region Imports

        [DllImport("kernel32", SetLastError = true)]
        static extern bool FlushFileBuffers(IntPtr handle);


        [StructLayout(LayoutKind.Sequential)]
        sealed class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;

            public MEMORYSTATUSEX()
            {
                this.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            }
        }

        [DllImport("kernel32", SetLastError = true)]
        static extern bool GlobalMemoryStatusEx([In][Out] MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32")]
        static extern int GetLastError();

        const uint UF_ACCOUNTDISABLE = 0x0002;
        const uint UF_LOCKOUT = 0x0010;
        const int ERROR_ACCESS_DENIED = 5;
        const int NERR_InvalidComputer = 2351;
        const int NERR_UserNotFound = 2221;

        [StructLayout(LayoutKind.Sequential)]
        struct USER_INFO_1
        {
            public IntPtr usri1_name;
            public IntPtr usri1_password;
            public uint usri1_password_age;
            public uint usri1_priv;
            public IntPtr usri1_home_dir;
            public IntPtr usri1_comment;
            public uint usri1_flags;
            public IntPtr usri1_script_path;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct USER_INFO_1008
        {
            public uint usri1008_flags;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        static extern int NetUserGetInfo(String servername, String username, int level, out IntPtr bufptr);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        static extern int NetUserSetInfo(String servername, String username, int level, ref USER_INFO_1008 buf, out int parm_err);

        [DllImport("netapi32.dll")]
        static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("user32.dll", SetLastError = true)]
        static extern int ExitWindowsEx(ExitWindowsFlags uFlags, ShutdownReason dwReason);

        static bool ExitWindows(ExitWindowsFlags exitWindows, ShutdownReason reason, bool ajustToken)
        {
            if (ajustToken && !TokenAdjuster.EnablePrivilege("SeShutdownPrivilege", true))
            {
                return false;
            }
            return ExitWindowsEx(exitWindows, reason) != 0;
        }

        [Flags]
        enum ExitWindowsFlags : uint
        {
            // ONE of the following:
            LogOff = 0x00,
            ShutDown = 0x01,
            Reboot = 0x02,
            PowerOff = 0x08,
            RestartApps = 0x40,
            // plus AT MOST ONE of the following two:
            Force = 0x04,
            ForceIfHung = 0x10,
        }

        [Flags]
        enum ShutdownReason : uint
        {
            None = 0,

            MajorApplication = 0x00040000,
            MajorHardware = 0x00010000,
            MajorLegacyApi = 0x00070000,
            MajorOperatingSystem = 0x00020000,
            MajorOther = 0x00000000,
            MajorPower = 0x00060000,
            MajorSoftware = 0x00030000,
            MajorSystem = 0x00050000,

            MinorBlueScreen = 0x0000000F,
            MinorCordUnplugged = 0x0000000b,
            MinorDisk = 0x00000007,
            MinorEnvironment = 0x0000000c,
            MinorHardwareDriver = 0x0000000d,
            MinorHotfix = 0x00000011,
            MinorHung = 0x00000005,
            MinorInstallation = 0x00000002,
            MinorMaintenance = 0x00000001,
            MinorMMC = 0x00000019,
            MinorNetworkConnectivity = 0x00000014,
            MinorNetworkCard = 0x00000009,
            MinorOther = 0x00000000,
            MinorOtherDriver = 0x0000000e,
            MinorPowerSupply = 0x0000000a,
            MinorProcessor = 0x00000008,
            MinorReconfig = 0x00000004,
            MinorSecurity = 0x00000013,
            MinorSecurityFix = 0x00000012,
            MinorSecurityFixUninstall = 0x00000018,
            MinorServicePack = 0x00000010,
            MinorServicePackUninstall = 0x00000016,
            MinorTermSrv = 0x00000020,
            MinorUnstable = 0x00000006,
            MinorUpgrade = 0x00000003,
            MinorWMI = 0x00000015,

            FlagUserDefined = 0x40000000,
            FlagPlanned = 0x80000000
        }

        sealed class TokenAdjuster
        {
            // PInvoke stuff required to set/enable security privileges
            const int SE_PRIVILEGE_ENABLED = 0x00000002;
            const int TOKEN_ADJUST_PRIVILEGES = 0X00000020;
            const int TOKEN_QUERY = 0X00000008;
            const int TOKEN_ALL_ACCESS = 0X001f01ff;
            const int PROCESS_QUERY_INFORMATION = 0X00000400;

            [DllImport("advapi32", SetLastError = true)]
            static extern int OpenProcessToken(
                IntPtr ProcessHandle, // handle to process
                int DesiredAccess, // desired access to process
                ref IntPtr TokenHandle // handle to open access token
                );

            [DllImport("kernel32", SetLastError = true)]
            static extern bool CloseHandle(IntPtr handle);

            [DllImport("advapi32.dll", CharSet = CharSet.Auto, SetLastError = true)]
            static extern int AdjustTokenPrivileges(
                IntPtr TokenHandle,
                int DisableAllPrivileges,
                IntPtr NewState,
                int BufferLength,
                IntPtr PreviousState,
                ref int ReturnLength);

            [DllImport("advapi32.dll", CharSet = CharSet.Auto, SetLastError = true)]
            static extern bool LookupPrivilegeValue(
                string lpSystemName,
                string lpName,
                ref LUID lpLuid);

            /// <summary>
            /// Enables a privilege (ex: "SeShutdownPrivilege") in the current process token.
            /// </summary>
            /// <param name="lpszPrivilege">The privilege name.</param>
            /// <param name="bEnablePrivilege">Intended to choose enable/disable, but the privilege is always enabled.</param>
            /// <returns>True if the privilege was enabled (the process holds it), else false.</returns>
            public static bool EnablePrivilege(string lpszPrivilege, bool bEnablePrivilege)
            {
                bool retval = false;
                int ltkpOld = 0;
                IntPtr hToken = IntPtr.Zero;
                TOKEN_PRIVILEGES tkp = new TOKEN_PRIVILEGES();
                tkp.Privileges = new int[3];
                TOKEN_PRIVILEGES tkpOld = new TOKEN_PRIVILEGES();
                tkpOld.Privileges = new int[3];
                LUID tLUID = new LUID();
                tkp.PrivilegeCount = 1;
                if (bEnablePrivilege)
                    tkp.Privileges[2] = SE_PRIVILEGE_ENABLED;
                else
                    tkp.Privileges[2] = 0;
                if (LookupPrivilegeValue(null, lpszPrivilege, ref tLUID))
                {
                    Process proc = Process.GetCurrentProcess();
                    if (proc.Handle != IntPtr.Zero)
                    {
                        if (OpenProcessToken(proc.Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY,
                            ref hToken) != 0)
                        {
                            tkp.PrivilegeCount = 1;
                            tkp.Privileges[2] = SE_PRIVILEGE_ENABLED;
                            tkp.Privileges[1] = tLUID.HighPart;
                            tkp.Privileges[0] = tLUID.LowPart;
                            const int bufLength = 256;
                            IntPtr tu = Marshal.AllocHGlobal(bufLength);
                            Marshal.StructureToPtr(tkp, tu, true);
                            if (AdjustTokenPrivileges(hToken, 0, tu, bufLength, IntPtr.Zero, ref ltkpOld) != 0)
                            {
                                // successful AdjustTokenPrivileges doesn't mean privilege could be changed
                                if (Marshal.GetLastWin32Error() == 0)
                                {
                                    retval = true; // Token changed
                                }
                            }
                            TOKEN_PRIVILEGES tokp = (TOKEN_PRIVILEGES)Marshal.PtrToStructure(tu, typeof(TOKEN_PRIVILEGES));
                            Marshal.FreeHGlobal(tu);
                        }
                    }
                }
                if (hToken != IntPtr.Zero)
                {
                    CloseHandle(hToken);
                }
                return retval;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct LUID
            {
                internal int LowPart;
                internal int HighPart;
            }

            [StructLayout(LayoutKind.Sequential)]
            struct LUID_AND_ATTRIBUTES
            {
                LUID Luid;
                int Attributes;
            }

            [StructLayout(LayoutKind.Sequential)]
            internal struct TOKEN_PRIVILEGES
            {
                internal int PrivilegeCount;
                [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
                internal int[] Privileges;
            }

            [StructLayout(LayoutKind.Sequential)]
            struct _PRIVILEGE_SET
            {
                int PrivilegeCount;
                int Control;

                [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)] // ANYSIZE_ARRAY = 1
                LUID_AND_ATTRIBUTES[] Privileges;
            }
        }


        #endregion//Imports

        #region IHaveStats

        readonly ExceptionTracker Exs = new ExceptionTracker();

        /// <summary>
        /// Returns the exception statistics (system "Windows.Platform", names prefixed with "Exception.").
        /// </summary>
        /// <returns>The statistics.</returns>
        public IEnumerable<Stats> GetStats()
            => Exs.GetStats("Windows.Platform", "Exception.");

        #endregion//IHaveStats





    }


}
