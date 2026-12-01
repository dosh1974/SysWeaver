using System;
using System.IO;
using System.Security.Cryptography;

namespace SysWeaver
{
    /// <summary>
    /// Implements <see cref="PlatformTools.Encrypt(ReadOnlySpan{byte})"/> and <see cref="PlatformTools.Decrypt(ReadOnlySpan{byte})"/>.
    /// </summary>
    /// <remarks>
    /// A random 256 bit key is created once per machine, sealed using <see cref="IPlatformTools.MachineSeal(ReadOnlySpan{byte})"/> and stored in the file
    /// "SysWeaver.MachineKey" in <see cref="IPlatformTools.DefaultKeyDir"/>, that only administrators can read or replace (see <see cref="SecureFile"/>, applied when the
    /// file is created or restored, and when an elevated process loads it). The key is unsealed once per process and cached.
    /// Data is encrypted using AES-256-GCM, format: [Version:1][Nonce:12][Tag:16][CipherText:N].
    /// </remarks>
    static class MachineCrypto
    {
        const Byte Version = 1;
        const int NonceSize = 12;
        const int TagSize = 16;
        const int KeySize = 32;
        const int HeaderSize = 1 + NonceSize + TagSize;

        /// <summary>
        /// Name of the key file (in <see cref="IPlatformTools.DefaultKeyDir"/>).
        /// </summary>
        public const String KeyFileName = "SysWeaver.MachineKey";

        static ReadOnlySpan<Byte> Aad => "SysWeaver.MachineCrypto"u8;

        public static ReadOnlyMemory<Byte> Encrypt(ReadOnlySpan<Byte> data)
        {
            var key = GetKey();
            var res = new Byte[HeaderSize + data.Length];
            res[0] = Version;
            var nonce = res.AsSpan(1, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, data, res.AsSpan(HeaderSize), res.AsSpan(1 + NonceSize, TagSize), Aad);
            return res;
        }

        public static ReadOnlyMemory<Byte> Decrypt(ReadOnlySpan<Byte> data)
        {
            if (data.Length < HeaderSize)
                throw new CryptographicException("Encrypted data is too short");
            if (data[0] != Version)
                throw new CryptographicException("Unsupported encrypted data version " + data[0]);
            var key = GetKey();
            var res = new Byte[data.Length - HeaderSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data.Slice(1, NonceSize), data.Slice(HeaderSize), data.Slice(1 + NonceSize, TagSize), res, Aad);
            return res;
        }

        public static MachineSealMethod Method
        {
            get
            {
                GetKey();
                return InternalMethod;
            }
        }

        static readonly Object Lock = new Object();
        static volatile Byte[] Key;
        static MachineSealMethod InternalMethod;

        static Byte[] GetKey()
        {
            var k = Key;
            if (k != null)
                return k;
            lock (Lock)
            {
                k = Key;
                if (k != null)
                    return k;
                k = LoadOrCreate(out var method);
                InternalMethod = method;
                Key = k;
                return k;
            }
        }

        /// <summary>
        /// The full name of the machine key file
        /// </summary>
        internal static String KeyFile => Path.Combine(PlatformTools.Current.DefaultKeyDir, KeyFileName);

        /// <summary>
        /// Get a copy of the (unsealed) machine key, creates a new one if none exists.
        /// Only used for backups (ServiceHost "backup_tpm" verb).
        /// </summary>
        /// <returns>The 32 byte key</returns>
        internal static Byte[] ExportKey() => (Byte[])GetKey().Clone();

        /// <summary>
        /// Try to read the current machine key file (without creating one).
        /// </summary>
        /// <param name="key">The key, null if there is no key file or if it couldn't be unsealed</param>
        /// <returns>null if there is no key file or it was unsealed, else the exception</returns>
        internal static Exception TryReadKey(out Byte[] key)
        {
            key = null;
            var file = KeyFile;
            if (!File.Exists(file))
                return null;
            try
            {
                var blob = File.ReadAllBytes(file);
                var k = PlatformTools.Current.MachineUnseal(blob);
                if (k?.Length != KeySize)
                    throw new CryptographicException("The machine key file \"" + file + "\" contains an invalid key");
                key = k;
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Replace the machine key (seal it and write the key file), the previous key file (if any) is kept as "[KeyFile].[timestamp].old".
        /// Only used for restoring backups (ServiceHost "restore_tpm" verb).
        /// </summary>
        /// <param name="key">The 32 byte key</param>
        /// <param name="oldKeyFile">The name of the previous key file backup, or null if there was no previous key file</param>
        /// <returns>How the key was sealed</returns>
        internal static MachineSealMethod ImportKey(ReadOnlySpan<Byte> key, out String oldKeyFile)
        {
            if (key.Length != KeySize)
                throw new CryptographicException("A machine key must be " + KeySize + " bytes");
            lock (Lock)
            {
                var tools = PlatformTools.Current;
                var file = KeyFile;
                var sealedKey = tools.MachineSeal(key);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                oldKeyFile = File.Exists(file) ? String.Concat(file, ".", DateTime.UtcNow.ToString("yyyyMMddHHmmss"), ".old") : null;
                AtomicFile.Replace(file, sealedKey, oldKeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                SecureFile.TryRestrictToAdministrators(file);
                if (oldKeyFile != null)
                    SecureFile.TryRestrictToAdministrators(oldKeyFile);
                var method = (MachineSealMethod)sealedKey[0];
                InternalMethod = method;
                Key = key.ToArray();
                return method;
            }
        }

        static Byte[] LoadOrCreate(out MachineSealMethod method)
        {
            var tools = PlatformTools.Current;
            var dir = tools.DefaultKeyDir;
            var file = Path.Combine(dir, KeyFileName);
            for (int attempt = 0; ; ++attempt)
            {
                //  Existing key
                if (File.Exists(file))
                {
                    //  Only administrators may read or replace the key file (best effort, needs elevation)
                    if (Environment.IsPrivilegedProcess)
                        SecureFile.TryRestrictToAdministrators(file);
                    var blob = File.ReadAllBytes(file);
                    if (blob.Length < 2)
                        throw new CryptographicException("The machine key file \"" + file + "\" is invalid");
                    var key = tools.MachineUnseal(blob);
                    if (key?.Length != KeySize)
                        throw new CryptographicException("The machine key file \"" + file + "\" contains an invalid key");
                    method = (MachineSealMethod)blob[0];
                    return key;
                }
                //  Create a new key, write to a temp file and move in place (atomic, if another process wins the race we use that key instead)
                var newKey = RandomNumberGenerator.GetBytes(KeySize);
                var sealedKey = tools.MachineSeal(newKey);
                Directory.CreateDirectory(dir);
                var temp = String.Concat(file, ".", Guid.NewGuid().ToString("N"), ".tmp");
                try
                {
                    var opt = new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                    };
                    if (!OperatingSystem.IsWindows())
                        opt.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    using (var fs = new FileStream(temp, opt))
                    {
                        fs.Write(sealedKey);
                        fs.Flush(true);
                    }
                    SecureFile.TryRestrictToAdministrators(temp);
                    File.Move(temp, file, false);
                    method = (MachineSealMethod)sealedKey[0];
                    return newKey;
                }
                catch (IOException) when (attempt < 3 && File.Exists(file))
                {
                    //  Another process created the key file, use that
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
        }

    }
}
