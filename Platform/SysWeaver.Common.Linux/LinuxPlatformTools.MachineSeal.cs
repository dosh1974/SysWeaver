using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Tpm2Lib;

namespace SysWeaver
{
    public sealed partial class LinuxPlatformTools
    {
        /*
            Sealed format:
                TPM:        [MachineSealMethod.Tpm][TpmSealer data]
                Software:   [MachineSealMethod.Software][secret XOR HKDF(machine-id)]

            TPM: Uses /dev/tpmrm0 (kernel resource manager, kernel 4.12+) or /dev/tpm0, the process needs read/write access (typically root or member of the "tss" group).
            Software: The secret is obfuscated using the /etc/machine-id, so a copied file is useless on another machine,
                      but the real protection is the file permissions (anyone that can read the file and the machine-id can unseal it).
        */

        static readonly String[] TpmDevices = ["/dev/tpmrm0", "/dev/tpm0"];

        static ReadOnlySpan<Byte> HkdfInfo => "SysWeaver.MachineSeal"u8;

        static Tpm2Device OpenTpm()
        {
            foreach (var path in TpmDevices)
            {
                if (!File.Exists(path))
                    continue;
                var dev = new LinuxTpmDevice(path);
                try
                {
                    dev.Connect();
                    return dev;
                }
                catch
                {
                    dev.Dispose();
                    throw;
                }
            }
            return null;
        }

        /// <summary>
        /// Seal a secret using the TPM (/dev/tpmrm0 or /dev/tpm0) if available and accessible, else using the software fallback (obfuscated using /etc/machine-id).
        /// </summary>
        /// <param name="secret">The secret to seal (max 128 bytes)</param>
        /// <returns>The sealed data</returns>
        public byte[] MachineSeal(ReadOnlySpan<byte> secret)
        {
            if (secret.Length > 128)
                throw new ArgumentException("Secret is too large, max 128 bytes", nameof(secret));
            try
            {
                var dev = OpenTpm();
                if (dev != null)
                {
                    var t = TpmSealer.Seal(dev, secret);
                    var res = new byte[t.Length + 1];
                    res[0] = (Byte)MachineSealMethod.Tpm;
                    t.CopyTo(res, 1);
                    return res;
                }
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
            }
            //  Software fallback
            var sres = new byte[secret.Length + 1];
            sres[0] = (Byte)MachineSealMethod.Software;
            Xor(sres.AsSpan(1), secret);
            return sres;
        }

        /// <summary>
        /// Unseal a secret sealed by <see cref="MachineSeal(ReadOnlySpan{byte})"/> on this machine.
        /// </summary>
        /// <param name="sealedData">The sealed data</param>
        /// <returns>The secret</returns>
        public byte[] MachineUnseal(ReadOnlySpan<byte> sealedData)
        {
            if (sealedData.Length < 2)
                throw new CryptographicException("Sealed data is too short");
            switch ((MachineSealMethod)sealedData[0])
            {
                case MachineSealMethod.Tpm:
                    var dev = OpenTpm() ?? throw new CryptographicException("No TPM device found");
                    return TpmSealer.Unseal(dev, sealedData.Slice(1));
                case MachineSealMethod.Software:
                    var res = new byte[sealedData.Length - 1];
                    Xor(res, sealedData.Slice(1));
                    return res;
                default:
                    throw new CryptographicException("Unknown seal method " + sealedData[0]);
            }
        }

        /// <inheritdoc/>
        public MachineSealInfo GetMachineSealInfo()
        {
            const String fallback = "obfuscated with /etc/machine-id, protected by the root only key file";
            String device = null;
            foreach (var path in TpmDevices)
                if (File.Exists(path))
                {
                    device = path;
                    break;
                }
            if (device == null)
                return new MachineSealInfo { Fallback = fallback };
            String version = null;
            try
            {
                var major = "/sys/class/tpm/tpm0/tpm_version_major";
                if (File.Exists(major))
                    version = File.ReadAllText(major).Trim() == "2" ? "2.0" : "1.2";
            }
            catch
            {
            }
            String manufacturer = null;
            String firmware = null;
            String problem = null;
            try
            {
                using var dev = OpenTpm();
                using var tpm = new Tpm2(dev);
                tpm.GetCapability(Cap.TpmProperties, (uint)Pt.Manufacturer, 1, out var caps);
                foreach (var p in ((TaggedTpmPropertyArray)caps).tpmProperty)
                    if (p.property == Pt.Manufacturer)
                        manufacturer = MachineSealInfo.DescribeVendor(ToVendorString(p.value));
                tpm.GetCapability(Cap.TpmProperties, (uint)Pt.FirmwareVersion1, 2, out caps);
                uint f1 = 0, f2 = 0;
                foreach (var p in ((TaggedTpmPropertyArray)caps).tpmProperty)
                {
                    if (p.property == Pt.FirmwareVersion1)
                        f1 = p.value;
                    if (p.property == Pt.FirmwareVersion2)
                        f2 = p.value;
                }
                firmware = String.Concat((f1 >> 16).ToString(), ".", (f1 & 0xffff).ToString(), ".", (f2 >> 16).ToString(), ".", (f2 & 0xffff).ToString());
                version ??= "2.0";
            }
            catch (Exception ex)
            {
                problem = (ex is UnauthorizedAccessException) || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                    ? "No access to " + device + " (run as root, or add the user to the tss group)"
                    : ("Can't use " + device + ": " + ex.Message);
            }
            if ((problem == null) && (version != "2.0"))
                problem = "Only TPM 2.0 is supported";
            return new MachineSealInfo
            {
                TpmPresent = true,
                TpmUsable = problem == null,
                TpmVersion = version,
                Manufacturer = manufacturer,
                Firmware = firmware,
                Details = device,
                Problem = problem,
                Fallback = fallback,
            };
        }

        static String ToVendorString(uint v)
        {
            Span<char> c = stackalloc char[4];
            for (int i = 0; i < 4; ++i)
            {
                var b = (char)((v >> (24 - i * 8)) & 0xff);
                c[i] = (b >= ' ') && (b < 127) ? b : ' ';
            }
            return new String(c).Trim();
        }

        static void Xor(Span<byte> dest, ReadOnlySpan<byte> src)
        {
            String machineId = "";
            try
            {
                machineId = File.ReadAllText("/etc/machine-id").Trim();
            }
            catch
            {
            }
            Span<byte> mask = stackalloc byte[src.Length];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes("SysWeaver:" + machineId), mask, default, HkdfInfo);
            for (int i = 0; i < src.Length; ++i)
                dest[i] = (byte)(src[i] ^ mask[i]);
        }

    }
}
