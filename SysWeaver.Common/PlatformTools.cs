using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Provides access to the platform (OS) specific tools implementation (<see cref="IPlatformTools"/>).
    /// </summary>
    /// <remarks>
    /// The implementation is loaded at runtime by convention: for the platform name "Windows" the type "SysWeaver.WindowsPlatformTools"
    /// in the assembly "SysWeaver.Common.Windows" is instantiated (using <see cref="TypeFinder"/>).
    /// If it can't be found or created, a <see cref="DummyPlatformTools"/> is used instead (its name describes the failure).
    /// </remarks>
    public static class PlatformTools
    {
        static readonly IPlatformTools Dummy = new DummyPlatformTools("Unknown");

        static IPlatformTools Get(String p)
        {
            if (p == null)
                return Dummy;
            var name = p.MakeFirstUppercase();
            var tools = Tools;
            if (tools.TryGetValue(name, out var tool))
                return tool;
            lock (tools)
            {
                if (tools.TryGetValue(name, out tool))
                    return tool;
                var t = typeof(PlatformTools);
                var asmName = String.Join('.', t.Assembly.GetName().Name, name);
                var className = String.Concat(t.Namespace, ".", name, "PlatformTools");
                var typeName = String.Join(", ", className, asmName);
                Type type = null;
                try
                {
                    type = TypeFinder.Get(typeName);
                    if (type == null)
                    {
                        tool = new DummyPlatformTools(name + " [Type not found]");
                        tools.TryAdd(name, tool);
                        return tool;
                    }
                    tool = Activator.CreateInstance(type) as IPlatformTools;
                    tools.TryAdd(name, tool);
                    return tool;
                }
                catch (Exception ex)
                {
                    if (type == null)
                    {
                        tool = new DummyPlatformTools(String.Concat(name, " [Type failed: ", ex.Message, ']'));
                        tools.TryAdd(name, tool);
                        return tool;
                    }
                    tool = new DummyPlatformTools(String.Concat(name, " [New failed: ", ex.Message, ']'));
                    tools.TryAdd(name, tool);
                    return tool;
                }
            }
        }

        static readonly ConcurrentDictionary<String, IPlatformTools> Tools = new ConcurrentDictionary<string, IPlatformTools>(StringComparer.Ordinal);

        /// <summary>
        /// The platform tools for the OS that the current process is running under (based on <see cref="EnvInfo.OsPlatform"/>).
        /// Never null in practice, falls back to a <see cref="DummyPlatformTools"/>.
        /// </summary>
        public static readonly IPlatformTools Current = Get(EnvInfo.OsPlatform);

        /// <summary>
        /// Encrypt data so that it can only be decrypted on this machine (using the TPM if available, else a software fallback, see <see cref="MachineKeyMethod"/>).
        /// Uses AES-256-GCM with a per machine key that is sealed by <see cref="IPlatformTools.MachineSeal(ReadOnlySpan{byte})"/> and stored in <see cref="IPlatformTools.DefaultKeyDir"/>.
        /// </summary>
        /// <param name="data">The data to encrypt</param>
        /// <returns>The encrypted data (29 bytes larger than the input)</returns>
        public static ReadOnlyMemory<Byte> Encrypt(ReadOnlySpan<Byte> data) => MachineCrypto.Encrypt(data);

        /// <summary>
        /// Decrypt data that was encrypted using <see cref="Encrypt(ReadOnlySpan{byte})"/> on this machine.
        /// </summary>
        /// <param name="data">The encrypted data</param>
        /// <returns>The decrypted data</returns>
        /// <exception cref="System.Security.Cryptography.CryptographicException">If the data is invalid, tampered with or encrypted on another machine</exception>
        public static ReadOnlyMemory<Byte> Decrypt(ReadOnlySpan<Byte> data) => MachineCrypto.Decrypt(data);

        /// <summary>
        /// How the machine key used by <see cref="Encrypt(ReadOnlySpan{byte})"/> and <see cref="Decrypt(ReadOnlySpan{byte})"/> is protected (loads or creates the key).
        /// </summary>
        public static MachineSealMethod MachineKeyMethod => MachineCrypto.Method;

        /// <summary>
        /// True if a machine key file exists (doesn't load or create the key), if false nothing has been encrypted using <see cref="Encrypt(ReadOnlySpan{byte})"/> on this machine (or the key was lost).
        /// </summary>
        public static bool MachineKeyExists => System.IO.File.Exists(MachineCrypto.KeyFile);

        /// <summary>
        /// Describe the TPM, the software fallback and the machine key (nothing is created or changed, the key isn't unsealed), ex: for the "-Info" option of tools.
        /// </summary>
        /// <returns>The lines of text</returns>
        public static System.Collections.Generic.IReadOnlyList<String> DescribeMachineKey()
        {
            var l = new System.Collections.Generic.List<String>();
            MachineSealInfo i;
            try
            {
                i = Current.GetMachineSealInfo();
            }
            catch (Exception ex)
            {
                i = new MachineSealInfo { Problem = ex.Message };
            }
            l.Add("TPM:              " + (i.TpmPresent ? (i.TpmUsable ? "available" : "present, can't be used") : "not found"));
            if (i.TpmVersion != null)
                l.Add("  Version:        " + i.TpmVersion);
            if (i.Manufacturer != null)
                l.Add("  Manufacturer:   " + i.Manufacturer);
            if (i.Firmware != null)
                l.Add("  Firmware:       " + i.Firmware);
            if (i.Details != null)
                l.Add("  Details:        " + i.Details);
            if (i.Problem != null)
                l.Add("  Problem:        " + i.Problem);
            l.Add("Fallback:         " + i.Fallback + (i.TpmUsable ? " (not used, the TPM is available)" : " (used, no usable TPM)"));
            var file = MachineCrypto.KeyFile;
            l.Add("Machine key file: " + file);
            if (!System.IO.File.Exists(file))
            {
                l.Add("  State:          none, created on first use" + (i.TpmUsable ? " (sealed by the TPM)" : " (software fallback)"));
                return l;
            }
            try
            {
                var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
                var b = fs.ReadByte();
                fs.Dispose();
                l.Add("  Sealed by:      " + (b < 0 ? "invalid (empty file)" : ((MachineSealMethod)b).ToString())
                    + ((b == (int)MachineSealMethod.Software) && i.TpmUsable ? " (moved to the TPM the next time an administrator / root process loads the key, ex: when a service starts)" : ""));
            }
            catch (UnauthorizedAccessException)
            {
                l.Add("  Sealed by:      unknown (only administrators can read the key file, run elevated)");
            }
            catch (Exception ex)
            {
                l.Add("  Sealed by:      unknown (" + ex.Message + ")");
            }
            try
            {
                l.Add("  Access:         " + (SecureFile.IsRestrictedToAdministrators(file) ? "administrators only" : "OTHER USERS HAVE ACCESS (it's restricted when an elevated process loads it)"));
            }
            catch
            {
            }
            return l;
        }

        /// <summary>
        /// A one line summary of the TPM, ex: "TPM 2.0 (INTC, firmware 1.2.3)" or "No TPM found, using the software fallback (...)"
        /// </summary>
        /// <returns>The summary</returns>
        public static String DescribeTpm()
        {
            try
            {
                var i = Current.GetMachineSealInfo();
                return i.TpmUsable ? i.ToString() : String.Concat(i.ToString(), ", using the software fallback: ", i.Fallback);
            }
            catch (Exception ex)
            {
                return "Unknown TPM state (" + ex.Message + ")";
            }
        }

    }


    /// <summary>
    /// Platform (OS) specific functionality, implemented in separate platform assemblies and accessed through <see cref="PlatformTools.Current"/>.
    /// </summary>
    public interface IPlatformTools : IHaveStats
    {
        /// <summary>
        /// Name of the platform
        /// </summary>
        String Name { get; }

        /// <summary>
        /// The friendly name of the OS
        /// </summary>
        String OsFriendlyName { get; }


        /// <summary>
        /// The default folder for key files
        /// </summary>
        String DefaultKeyDir { get; }

        /// <summary>
        /// Flush (write through) a file to disc
        /// </summary>
        /// <param name="h">The handle to the file</param>
        /// <returns>True if successful (and supported)</returns>
        bool FlushToDisc(SafeHandle h);

        /// <summary>
        /// Get system memory information (physical)
        /// </summary>
        /// <param name="availableBytes">Current number of free bytes</param>
        /// <param name="totalBytes">Installed (available) memory bytes</param>
        /// <returns>True if successful (and supported)</returns>
        bool GetMemorySize(out ulong availableBytes, out ulong totalBytes);



        /// <summary>
        /// Get the current CPU usage as a percentage
        /// </summary>
        /// <param name="cpuUsage">[0, 100] the cpu usage as a percentage</param>
        /// <returns>True if successful (and supported)</returns>
        bool GetCpuUsage(out double cpuUsage);

        /// <summary>
        /// Reboot the computer
        /// </summary>
        /// <returns>True if the reboot was initiated (and supported)</returns>
        bool Reboot();

        /// <summary>
        /// The name of the built-in administrator account (Windows: the local account with RID 500, usually "Administrator"; Linux: "root"),
        /// used by <see cref="UnblockUser(string)"/> when no user name is given.
        /// Null if <see cref="UnblockUser(string)"/> isn't supported.
        /// </summary>
        String AdminUserName { get; }

        /// <summary>
        /// Unblock a user account that was locked (ex: after too many failed logins caused by RDP or SSH password spraying).
        /// Windows: clears the "disabled" and "locked out" flags of a local account (same as "net user NAME /active:yes").
        /// Linux: resets the failed login counters of pam_faillock ("faillock --user NAME --reset") and pam_tally2 (when installed).
        /// The process must run elevated (Windows) or as root / with password less sudo (Linux).
        /// </summary>
        /// <param name="userName">The name of the (local) user, null or empty for the built-in administrator account (<see cref="AdminUserName"/>)</param>
        /// <returns>null if successful, else the exception that occurred (ex: a <see cref="NotSupportedException"/> if not supported)</returns>
        Exception UnblockUser(String userName);

        /// <summary>
        /// Make a directory accessible to all users
        /// </summary>
        /// <param name="directoryName">The full path to the directory</param>
        /// <returns>null if successful, else the exception that occurred</returns>
        Exception MakeDirectoryAccessableToEveryOne(String directoryName);

        /// <summary>
        /// Find the executables of this platform in a folder (not recursive), by inspecting the file content (not by trusting names), see <see cref="ExecutableFinder"/>.
        /// Windows: *.exe files that are PE images (not dll's). Linux: any file that is an ELF executable or a script ("#!").
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <returns>The executables, the best guess for the main executable first (never null)</returns>
        IReadOnlyList<ExecutableFile> FindExecutables(String folder);

        /// <summary>
        /// Make sure that a file can be executed.
        /// Linux: adds the execute bit for every class (user, group, other) that can read the file (like "chmod +x" honoring the read bits).
        /// Windows: nothing to do.
        /// </summary>
        /// <param name="file">The file</param>
        /// <returns>null if successful (or nothing needed to be done), else the exception that occurred</returns>
        Exception MakeExecutable(String file);

        /// <summary>
        /// Seal (protect) a small secret (ex: a 32 byte key) so that it can only be unsealed on this machine.
        /// Uses the TPM if available, else a software fallback (Windows: DPAPI machine scope, Linux: obfuscated with the machine-id, rely on file permissions).
        /// The first byte of the result is the <see cref="MachineSealMethod"/> used.
        /// </summary>
        /// <param name="secret">The secret to seal (keep it small, max 128 bytes)</param>
        /// <returns>The sealed data, pass to <see cref="MachineUnseal(ReadOnlySpan{byte})"/> to get the secret back</returns>
        byte[] MachineSeal(ReadOnlySpan<byte> secret);

        /// <summary>
        /// Unseal a secret that was sealed using <see cref="MachineSeal(ReadOnlySpan{byte})"/> on this machine.
        /// </summary>
        /// <param name="sealedData">The sealed data</param>
        /// <returns>The secret</returns>
        /// <exception cref="Exception">On failure (ex: other machine, TPM cleared, no access to the TPM)</exception>
        byte[] MachineUnseal(ReadOnlySpan<byte> sealedData);

        /// <summary>
        /// Get information about the TPM (if any) and the software fallback used by <see cref="MachineSeal(ReadOnlySpan{byte})"/>, nothing is created or changed.
        /// </summary>
        /// <returns>The information</returns>
        MachineSealInfo GetMachineSealInfo();

        /// <summary>
        /// Create the server end of a (duplex, asynchronous, byte mode) named pipe that only the specified user can connect to, see IpcService.
        /// Windows: a named pipe with an access list, never accessible from other machines.
        /// Linux: a unix domain socket, protected by the file permissions.
        /// </summary>
        /// <param name="pipeName">The name of the pipe</param>
        /// <param name="user">Who may connect in addition to the user of this process: null for no one else, <see cref="IpcPipe.AllUsers"/> for all users of this machine,
        /// else a user name or id (Windows: an account name or a SID, Linux: a user name or a numeric user id, only root can use another user).</param>
        /// <param name="first">True for the first instance of the pipe (fails if any process already has a pipe with this name), false for additional instances</param>
        /// <returns>The pipe, not connected</returns>
        /// <exception cref="Exception">The pipe can't be created</exception>
        NamedPipeServerStream CreateIpcPipe(String pipeName, String user, bool first)
        {
            if (user != null)
                throw new NotSupportedException("Can't create an IPC pipe for another user on this platform");
            return new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None));
        }

        /// <summary>
        /// Get the pipe name that a <see cref="NamedPipeClientStream"/> should use to connect to a pipe created by <see cref="CreateIpcPipe"/>.
        /// </summary>
        /// <param name="pipeName">The name of the pipe</param>
        /// <returns>The name to use</returns>
        String GetIpcClientPipeName(String pipeName) => pipeName;

    }

    /// <summary>
    /// Information about the TPM and the software fallback of <see cref="IPlatformTools.MachineSeal(ReadOnlySpan{byte})"/> (see <see cref="IPlatformTools.GetMachineSealInfo"/>).
    /// </summary>
    public sealed class MachineSealInfo
    {
        /// <summary>
        /// True if a TPM was found
        /// </summary>
        public bool TpmPresent { get; init; }
        /// <summary>
        /// True if this process can use the TPM (it's present, a supported version and accessible)
        /// </summary>
        public bool TpmUsable { get; init; }
        /// <summary>
        /// The TPM version, ex: "2.0", null if unknown
        /// </summary>
        public String TpmVersion { get; init; }
        /// <summary>
        /// The TPM manufacturer (vendor id), ex: "INTC", null if unknown
        /// </summary>
        public String Manufacturer { get; init; }
        /// <summary>
        /// The TPM firmware version, null if unknown
        /// </summary>
        public String Firmware { get; init; }
        /// <summary>
        /// Other details (ex: the device, the provider), null if none
        /// </summary>
        public String Details { get; init; }
        /// <summary>
        /// Why the TPM can't be used, null if it can
        /// </summary>
        public String Problem { get; init; }
        /// <summary>
        /// A description of the software fallback (used when the TPM can't be used)
        /// </summary>
        public String Fallback { get; init; }

        /// <summary>
        /// Describe a TPM vendor id (the TCG vendor id registry), ex: "INTC" => "INTC (Intel)"
        /// </summary>
        /// <param name="vendorId">The vendor id, ex: "INTC"</param>
        /// <returns>The vendor id with the name if known, null if null or empty</returns>
        public static String DescribeVendor(String vendorId)
        {
            if (String.IsNullOrWhiteSpace(vendorId))
                return null;
            var id = vendorId.Trim();
            String name = id.ToUpperInvariant() switch
            {
                "AMD" => "AMD",
                "ATML" => "Atmel",
                "BRCM" => "Broadcom",
                "CSCO" => "Cisco",
                "FLYS" => "Flyslice",
                "GOOG" => "Google",
                "HPE" => "HPE",
                "HISI" => "Huawei",
                "IBM" => "IBM",
                "IFX" => "Infineon",
                "INTC" => "Intel",
                "LEN" => "Lenovo",
                "MSFT" => "Microsoft, a firmware or virtual TPM",
                "NSM" => "National Semiconductor",
                "NTZ" => "Nationz",
                "NTC" => "Nuvoton",
                "QCOM" => "Qualcomm",
                "ROCC" => "Fuzhou Rockchip",
                "SMSC" => "SMSC",
                "SMSN" => "Samsung",
                "SNS" => "Sinosun",
                "STM" => "STMicroelectronics",
                "TXN" => "Texas Instruments",
                "WEC" => "Winbond",
                _ => null,
            };
            return name == null ? id : String.Concat(id, " (", name, ")");
        }

        /// <summary>
        /// A one line summary, ex: "TPM 2.0 (INTC, firmware 1.2.3)" or "No TPM (...)"
        /// </summary>
        /// <returns>The summary</returns>
        public override string ToString()
        {
            if (!TpmPresent)
                return "No TPM found" + (Problem != null ? " (" + Problem + ")" : "");
            var parts = new System.Collections.Generic.List<String>();
            if (!String.IsNullOrEmpty(Manufacturer))
                parts.Add(Manufacturer);
            if (!String.IsNullOrEmpty(Firmware))
                parts.Add("firmware " + Firmware);
            var s = String.Concat("TPM ", TpmVersion ?? "(unknown version)", parts.Count > 0 ? " (" + String.Join(", ", parts) + ")" : "");
            return TpmUsable ? s : String.Concat(s, ", can't be used: ", Problem ?? "unknown reason");
        }
    }

    /// <summary>
    /// How a secret was sealed using <see cref="IPlatformTools.MachineSeal(ReadOnlySpan{byte})"/> (the first byte of the sealed data).
    /// </summary>
    public enum MachineSealMethod : byte
    {
        /// <summary>
        /// Not sealed / unknown
        /// </summary>
        None = 0,
        /// <summary>
        /// Sealed using the TPM (hardware bound)
        /// </summary>
        Tpm = 1,
        /// <summary>
        /// Software fallback (Windows: DPAPI machine scope, Linux: machine-id obfuscation + file permissions).
        /// </summary>
        Software = 2,
    }

    /// <summary>
    /// Fallback <see cref="IPlatformTools"/> used when no platform specific implementation is available, most operations are no-ops that report "not supported".
    /// </summary>
    public sealed class DummyPlatformTools : IPlatformTools
    {
        /// <summary>
        /// Create a dummy platform tools instance.
        /// </summary>
        /// <param name="name">The name to report, typically the platform name and the reason why the real implementation couldn't be used.</param>
        public DummyPlatformTools(String name)
        {
            Name = name;
        }

        /// <inheritdoc/>
        public string Name { get; init; }

        /// <summary>
        /// The OS description from <see cref="Environment.OSVersion"/>.
        /// </summary>
        public string OsFriendlyName { get; } = Environment.OSVersion.ToString();

        /// <summary>
        /// Always "C:\Keys" (regardless of OS).
        /// </summary>
        public String DefaultKeyDir => @"C:\Keys";

        /// <summary>
        /// Not supported, does nothing.
        /// </summary>
        /// <param name="h">Ignored.</param>
        /// <returns>Always false.</returns>
        public bool FlushToDisc(SafeHandle h) => false;

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="availableBytes">Always 0.</param>
        /// <param name="totalBytes">Always 0.</param>
        /// <returns>Always false.</returns>
        public bool GetMemorySize(out ulong availableBytes, out ulong totalBytes)
        {
            availableBytes = 0;
            totalBytes = 0;
            return false;
        }
        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="cpuUsage">Always 0.</param>
        /// <returns>Always false.</returns>
        public bool GetCpuUsage(out double cpuUsage)
        {
            cpuUsage = 0;
            return false;
        }

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <returns>Always false.</returns>
        public bool Reboot()
            => false;

        /// <summary>
        /// Not supported, always null.
        /// </summary>
        public String AdminUserName => null;

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="userName">Ignored.</param>
        /// <returns>Always a <see cref="NotSupportedException"/>.</returns>
        public Exception UnblockUser(String userName) => new NotSupportedException("Unblocking users is not supported on " + Name);

        /// <summary>
        /// Does nothing.
        /// </summary>
        /// <param name="directoryName">Ignored.</param>
        /// <returns>Always null (reported as success).</returns>
        public Exception MakeDirectoryAccessableToEveryOne(String directoryName) => null;

        /// <summary>
        /// Uses <see cref="ExecutableFinder"/> for the OS that the process runs on (Windows executables on Windows, else Linux executables).
        /// </summary>
        /// <param name="folder">The folder.</param>
        /// <returns>The executables, best guess first.</returns>
        public IReadOnlyList<ExecutableFile> FindExecutables(String folder) => ExecutableFinder.Find(folder, OperatingSystem.IsWindows());

        /// <summary>
        /// Does nothing.
        /// </summary>
        /// <param name="file">Ignored.</param>
        /// <returns>Always null (reported as success).</returns>
        public Exception MakeExecutable(String file) => null;

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="secret">Ignored.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotSupportedException">Always</exception>
        public byte[] MachineSeal(ReadOnlySpan<byte> secret) => throw new NotSupportedException("Machine sealing is not supported on " + Name);

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="sealedData">Ignored.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotSupportedException">Always</exception>
        public byte[] MachineUnseal(ReadOnlySpan<byte> sealedData) => throw new NotSupportedException("Machine sealing is not supported on " + Name);

        /// <inheritdoc/>
        public MachineSealInfo GetMachineSealInfo() => new MachineSealInfo
        {
            Problem = "Machine sealing is not supported on " + Name,
            Fallback = "None",
        };

        #region IHaveStats

        /// <summary>
        /// No statistics are available.
        /// </summary>
        /// <returns>An empty sequence.</returns>
        public IEnumerable<Stats> GetStats() => Enumerable.Empty<Stats>();

        #endregion//IHaveStats

    }


}
