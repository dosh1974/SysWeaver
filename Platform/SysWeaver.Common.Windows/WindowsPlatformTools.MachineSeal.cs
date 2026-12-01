using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

#pragma warning disable CA1416 // Only loaded on Windows (see PlatformTools)

namespace SysWeaver
{
    public sealed partial class WindowsPlatformTools
    {
        /*
            Sealed format:
                TPM:        [MachineSealMethod.Tpm][Padding:1][RSA encrypted secret]
                Software:   [MachineSealMethod.Software][DPAPI (machine scope) protected secret]

            TPM: A persisted, non-exportable RSA-2048 machine key in the "Microsoft Platform Crypto Provider" (the TPM) is used to encrypt the secret,
            only SYSTEM and Administrators can use the key.
            Software: DPAPI with machine scope, with the entropy "SysWeaver.MachineSeal" + 32 random bytes from the file "SysWeaver.MachineSeal.Entropy" in the key folder,
            that only SYSTEM and Administrators can read (owned by Administrators, no inherited access). DPAPI machine scope alone can be unprotected by any process
            on the machine, the entropy file limits it to administrators (and it can't be unsealed on another machine).
        */

        const String PcpKeyName = "SysWeaver.MachineSeal";
        const Byte PaddingOaepSha256 = 1;
        const Byte PaddingOaepSha1 = 2;

        static ReadOnlySpan<Byte> DpapiEntropyPrefix => "SysWeaver.MachineSeal"u8;

        /// <summary>
        /// The name of the file with the random part of the DPAPI entropy (in the key folder)
        /// </summary>
        public const String EntropyFileName = "SysWeaver.MachineSeal.Entropy";

        const int EntropySize = 32;

        /// <summary>
        /// Get the DPAPI entropy, creating the entropy file if it doesn't exist (only an elevated process may create it, else the creator could change the access rules)
        /// </summary>
        Byte[] GetDpapiEntropy(bool create)
        {
            var file = Path.Combine(DefaultKeyDir, EntropyFileName);
            if (!File.Exists(file))
            {
                if (!create)
                    throw new CryptographicException("The DPAPI entropy file \"" + file + "\" doesn't exist (deleted, or another machine?)");
                if (!Environment.IsPrivilegedProcess)
                    throw new UnauthorizedAccessException("The DPAPI entropy file \"" + file + "\" can only be created by an elevated process (run as administrator)");
                Directory.CreateDirectory(DefaultKeyDir);
                var temp = String.Concat(file, ".", Guid.NewGuid().ToString("N"), ".tmp");
                try
                {
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                    }
                    //  Restrict before any secret is written
                    SecureFile.RestrictToAdministrators(temp);
                    var rnd = RandomNumberGenerator.GetBytes(EntropySize);
                    using (var fs = new FileStream(temp, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(rnd);
                        fs.Flush(true);
                    }
                    CryptographicOperations.ZeroMemory(rnd);
                    File.Move(temp, file, false);
                }
                catch (IOException) when (File.Exists(file))
                {
                    //  Created by another process, use that
                }
                finally
                {
                    try
                    {
                        if (File.Exists(temp))
                            File.Delete(temp);
                    }
                    catch
                    {
                    }
                }
            }
            var data = File.ReadAllBytes(file);
            if (data.Length != EntropySize)
                throw new CryptographicException("The DPAPI entropy file \"" + file + "\" is invalid");
            var prefix = DpapiEntropyPrefix;
            var e = new Byte[prefix.Length + EntropySize];
            prefix.CopyTo(e);
            data.CopyTo(e, prefix.Length);
            CryptographicOperations.ZeroMemory(data);
            return e;
        }

        /// <summary>
        /// Seal a secret using the TPM (via the "Microsoft Platform Crypto Provider") if available, else using DPAPI (machine scope) with entropy from a file only administrators can read.
        /// Creating the TPM key or the entropy file the first time requires admin rights.
        /// </summary>
        /// <param name="secret">The secret to seal (max 128 bytes)</param>
        /// <returns>The sealed data</returns>
        public byte[] MachineSeal(ReadOnlySpan<byte> secret)
        {
            if (secret.Length > 128)
                throw new ArgumentException("Secret is too large, max 128 bytes", nameof(secret));
            var s = secret.ToArray();
            try
            {
                using var key = OpenTpmKey(true);
                if (key != null)
                {
                    using var rsa = new RSACng(key);
                    Byte padding = PaddingOaepSha256;
                    byte[] enc;
                    try
                    {
                        enc = rsa.Encrypt(s, RSAEncryptionPadding.OaepSHA256);
                        //  Verify that the TPM can decrypt it (some TPM's only support OAEP SHA1)
                        if (!rsa.Decrypt(enc, RSAEncryptionPadding.OaepSHA256).AsSpan().SequenceEqual(s))
                            throw new CryptographicException("TPM round trip failed");
                    }
                    catch (CryptographicException)
                    {
                        padding = PaddingOaepSha1;
                        enc = rsa.Encrypt(s, RSAEncryptionPadding.OaepSHA1);
                    }
                    var res = new byte[enc.Length + 2];
                    res[0] = (Byte)MachineSealMethod.Tpm;
                    res[1] = padding;
                    enc.CopyTo(res, 2);
                    return res;
                }
            }
            catch (Exception ex)
            {
                Exs.OnException(ex);
            }
            //  Software fallback
            var entropy = GetDpapiEntropy(true);
            var prot = ProtectedData.Protect(s, entropy, DataProtectionScope.LocalMachine);
            CryptographicOperations.ZeroMemory(entropy);
            var sres = new byte[prot.Length + 1];
            sres[0] = (Byte)MachineSealMethod.Software;
            prot.CopyTo(sres, 1);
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
                    {
                        if (sealedData.Length < 3)
                            throw new CryptographicException("Sealed data is too short");
                        var padding = sealedData[1] switch
                        {
                            PaddingOaepSha256 => RSAEncryptionPadding.OaepSHA256,
                            PaddingOaepSha1 => RSAEncryptionPadding.OaepSHA1,
                            _ => throw new CryptographicException("Unknown TPM padding " + sealedData[1]),
                        };
                        using var key = OpenTpmKey(false) ?? throw new CryptographicException("The TPM key \"" + PcpKeyName + "\" was not found (TPM cleared or another machine?)");
                        using var rsa = new RSACng(key);
                        return rsa.Decrypt(sealedData.Slice(2).ToArray(), padding);
                    }
                case MachineSealMethod.Software:
                    {
                        var entropy = GetDpapiEntropy(false);
                        try
                        {
                            return ProtectedData.Unprotect(sealedData.Slice(1).ToArray(), entropy, DataProtectionScope.LocalMachine);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(entropy);
                        }
                    }
                default:
                    throw new CryptographicException("Unknown seal method " + sealedData[0]);
            }
        }

        static readonly CngProvider PcpProvider = new CngProvider("Microsoft Platform Crypto Provider");

        [StructLayout(LayoutKind.Sequential)]
        struct TPM_DEVICE_INFO
        {
            public uint structVersion;
            public uint tpmVersion;
            public uint tpmInterfaceType;
            public uint tpmImpRevision;
        }

        [DllImport("tbs.dll")]
        static extern uint Tbsi_GetDeviceInfo(uint size, out TPM_DEVICE_INFO info);

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        static extern int NCryptOpenStorageProvider(out IntPtr provider, String providerName, int flags);

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        static extern int NCryptGetProperty(IntPtr obj, String property, Byte[] output, int outputSize, out int result, int flags);

        [DllImport("ncrypt.dll")]
        static extern int NCryptFreeObject(IntPtr obj);

        /// <summary>
        /// Get the "PCP_PLATFORM_TYPE" of the Platform Crypto Provider, ex: "TPM-Version:2.0 -Level:0-Revision:1.38-VendorID:'INTC'-Firmware:..."
        /// </summary>
        static String GetPcpPlatformType(out String error)
        {
            error = null;
            var r = NCryptOpenStorageProvider(out var h, PcpProvider.Provider, 0);
            if (r != 0)
            {
                error = "The Platform Crypto Provider can't be opened (0x" + r.ToString("X8") + ")";
                return null;
            }
            try
            {
                var buf = new Byte[1024];
                r = NCryptGetProperty(h, "PCP_PLATFORM_TYPE", buf, buf.Length, out var len, 0);
                if (r != 0)
                    return null;
                return System.Text.Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0').Trim();
            }
            finally
            {
                NCryptFreeObject(h);
            }
        }

        /// <summary>
        /// The PCP firmware is the two 32 bit TPM firmware version values ("393220.65936"), each is two 16 bit numbers ("6.4.1.400")
        /// </summary>
        static String FormatFirmware(String f)
        {
            if (f == null)
                return null;
            var p = f.Split('.');
            if ((p.Length == 2) && uint.TryParse(p[0], out var f1) && uint.TryParse(p[1], out var f2))
                return String.Concat((f1 >> 16).ToString(), ".", (f1 & 0xffff).ToString(), ".", (f2 >> 16).ToString(), ".", (f2 & 0xffff).ToString());
            return f;
        }

        static String GetPart(String platform, String name)
        {
            if (platform == null)
                return null;
            var i = platform.IndexOf(name + ":", StringComparison.OrdinalIgnoreCase);
            if (i < 0)
                return null;
            i += name.Length + 1;
            var e = platform.IndexOf('-', i);
            //  Values can contain '-' only in quotes, ex: VendorID:'INTC'
            if ((i < platform.Length) && (platform[i] == '\''))
            {
                var q = platform.IndexOf('\'', i + 1);
                if (q > i)
                    return platform.Substring(i + 1, q - i - 1).Trim();
            }
            return (e < 0 ? platform.Substring(i) : platform.Substring(i, e - i)).Trim();
        }

        /// <inheritdoc/>
        public MachineSealInfo GetMachineSealInfo()
        {
            const String fallback = "DPAPI (machine scope) with an administrator only entropy file";
            String version = null;
            String problem = null;
            try
            {
                var r = Tbsi_GetDeviceInfo((uint)Marshal.SizeOf<TPM_DEVICE_INFO>(), out var di);
                if (r != 0)
                    return new MachineSealInfo { Problem = r == 0x8028400F ? null : ("TPM Base Services error 0x" + r.ToString("X8")), Fallback = fallback };
                version = di.tpmVersion switch
                {
                    1 => "1.2",
                    2 => "2.0",
                    _ => "unknown (" + di.tpmVersion + ")",
                };
            }
            catch (Exception ex)
            {
                return new MachineSealInfo { Problem = "TPM Base Services not available (" + ex.Message + ")", Fallback = fallback };
            }
            var platform = GetPcpPlatformType(out var pcpError);
            if (pcpError != null)
                problem = pcpError;
            else if (version != "2.0")
                problem = "Only TPM 2.0 is supported";
            bool keyExists = false;
            try
            {
                keyExists = CngKey.Exists(PcpKeyName, PcpProvider, CngKeyOpenOptions.MachineKey);
            }
            catch
            {
            }
            return new MachineSealInfo
            {
                TpmPresent = true,
                TpmUsable = problem == null,
                TpmVersion = version,
                Manufacturer = MachineSealInfo.DescribeVendor(GetPart(platform, "VendorID")),
                Firmware = FormatFirmware(GetPart(platform, "Firmware")),
                Details = String.Concat(platform ?? "Platform Crypto Provider", "; TPM key \"", PcpKeyName, keyExists ? "\" exists" : "\" not created yet (created by an elevated process)"),
                Problem = problem,
                Fallback = fallback,
            };
        }

        /// <summary>
        /// Open (or create) the TPM machine key.
        /// </summary>
        /// <param name="create">True to create the key if it doesn't exist</param>
        /// <returns>The key or null if it doesn't exist (and create is false)</returns>
        static CngKey OpenTpmKey(bool create)
        {
            if (CngKey.Exists(PcpKeyName, PcpProvider, CngKeyOpenOptions.MachineKey))
                return CngKey.Open(PcpKeyName, PcpProvider, CngKeyOpenOptions.MachineKey);
            if (!create)
                return null;
            var p = new CngKeyCreationParameters
            {
                Provider = PcpProvider,
                KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Decryption,
            };
            p.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            try
            {
                return CngKey.Create(CngAlgorithm.Rsa, PcpKeyName, p);
            }
            catch (CryptographicException) when (CngKey.Exists(PcpKeyName, PcpProvider, CngKeyOpenOptions.MachineKey))
            {
                //  Created by another process
                return CngKey.Open(PcpKeyName, PcpProvider, CngKeyOpenOptions.MachineKey);
            }
        }

    }
}
