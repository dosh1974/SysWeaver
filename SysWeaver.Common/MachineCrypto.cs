using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace SysWeaver
{
    /// <summary>
    /// Implements <see cref="PlatformTools.Encrypt(ReadOnlySpan{byte})"/> and <see cref="PlatformTools.Decrypt(ReadOnlySpan{byte})"/>.
    /// </summary>
    /// <remarks>
    /// A random 256 bit key is created once per machine, sealed using <see cref="IPlatformTools.MachineSeal(ReadOnlySpan{byte})"/> and stored in the file
    /// "SysWeaver.MachineKey" in <see cref="IPlatformTools.DefaultKeyDir"/>, that only administrators can read or replace (see <see cref="SecureFile"/>, applied when the
    /// file is created or restored, and when an elevated process loads it). The key is unsealed once per process and cached.
    /// A key sealed by the software fallback is moved to the TPM when a process that can use the TPM loads it (a TPM that was added or enabled later),
    /// see <see cref="TryMoveToTpm"/>: the key stays the same, so encrypted data never needs to be re-encrypted.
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

        /// <summary>
        /// The number of bytes that the encrypted data is larger than the plain data
        /// </summary>
        internal const int Overhead = HeaderSize;

        public static ReadOnlyMemory<Byte> Encrypt(ReadOnlySpan<Byte> data)
        {
            var res = new Byte[HeaderSize + data.Length];
            Encrypt(data, res);
            return res;
        }

        /// <summary>
        /// Encrypt data to an existing buffer
        /// </summary>
        /// <param name="data">The data to encrypt</param>
        /// <param name="dest">The encrypted data, must be exactly <see cref="Overhead"/> bytes larger than the data (and not overlap it)</param>
        internal static void Encrypt(ReadOnlySpan<Byte> data, Span<Byte> dest)
        {
            var key = GetKey();
            dest[0] = Version;
            var nonce = dest.Slice(1, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            var c = RentCipher(key);
            bool ok = false;
            try
            {
                c.Aes.Encrypt(nonce, data, dest.Slice(HeaderSize), dest.Slice(1 + NonceSize, TagSize), Aad);
                ok = true;
            }
            finally
            {
                ReturnCipher(c, ok);
            }
        }

        public static ReadOnlyMemory<Byte> Decrypt(ReadOnlySpan<Byte> data)
        {
            if (data.Length < HeaderSize)
                throw new CryptographicException("Encrypted data is too short");
            if (data[0] != Version)
                throw new CryptographicException("Unsupported encrypted data version " + data[0]);
            var key = GetKey();
            var res = new Byte[data.Length - HeaderSize];
            Decrypt(key, data, res);
            return res;
        }

        /// <summary>
        /// Decrypt data to an existing buffer (ex: a buffer on the stack, so that the plain data is never on the heap)
        /// </summary>
        /// <param name="data">The encrypted data</param>
        /// <param name="dest">The buffer for the plain data, at least <see cref="Overhead"/> bytes smaller than the data is enough (it may not overlap the data)</param>
        /// <returns>The number of bytes of plain data</returns>
        /// <exception cref="CryptographicException">The data isn't encrypted by this machine key (or is corrupt)</exception>
        internal static int Decrypt(ReadOnlySpan<Byte> data, Span<Byte> dest)
        {
            if (data.Length < HeaderSize)
                throw new CryptographicException("Encrypted data is too short");
            if (data[0] != Version)
                throw new CryptographicException("Unsupported encrypted data version " + data[0]);
            var key = GetKey();
            var len = data.Length - HeaderSize;
            Decrypt(key, data, dest.Slice(0, len));
            return len;
        }

        static void Decrypt(Byte[] key, ReadOnlySpan<Byte> data, Span<Byte> dest)
        {
            var c = RentCipher(key);
            bool ok = false;
            try
            {
                c.Aes.Decrypt(data.Slice(1, NonceSize), data.Slice(HeaderSize), data.Slice(1 + NonceSize, TagSize), dest, Aad);
                ok = true;
            }
            finally
            {
                ReturnCipher(c, ok);
            }
        }

        /// <summary>
        /// A cipher for a key: creating one imports the key into the crypto provider (and releasing it frees that), which cost more than a small encryption or decryption itself
        /// </summary>
        sealed class Cipher
        {
            public Cipher(Byte[] key)
            {
                Key = key;
                Aes = new AesGcm(key, TagSize);
            }
            public readonly Byte[] Key;
            public readonly AesGcm Aes;
        }

        /// <summary>
        /// The cipher that isn't in use (one is kept: it's taken out while it's used, since a cipher object may only be used by one thread at a time)
        /// </summary>
        static Cipher IdleCipher;

        /// <summary>
        /// Take the kept cipher, or make one (it's in use by another thread, or it's for a key that has been replaced)
        /// </summary>
        static Cipher RentCipher(Byte[] key)
        {
            var c = Interlocked.Exchange(ref IdleCipher, null);
            if (c != null)
            {
                if (ReferenceEquals(c.Key, key))
                    return c;
                c.Aes.Dispose();
            }
            return new Cipher(key);
        }

        /// <summary>
        /// Keep a cipher for the next use (released if another one is kept already, or if the operation failed)
        /// </summary>
        static void ReturnCipher(Cipher c, bool ok)
        {
            if (ok && (Interlocked.CompareExchange(ref IdleCipher, c, null) == null))
                return;
            c.Aes.Dispose();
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

        /// <summary>
        /// The error of the last failed attempt to move the machine key to the TPM in this process, null if none (see <see cref="TryMoveToTpm"/>).
        /// </summary>
        internal static Exception LastMoveToTpmError { get; private set; }

        /// <summary>
        /// Move a machine key that is sealed by the software fallback to the TPM, if the TPM can be used now
        /// (ex: a virtual TPM was added to a VM, or the TPM was enabled in the BIOS / UEFI after the key was created).
        /// The key itself doesn't change, only the key file is re-sealed: nothing that was encrypted with the key needs to be re-encrypted.
        /// The new key file is verified (unsealed and compared) before and after it replaces the old one; the old file is kept until then and put back on any failure.
        /// Never throws, the key keeps working with the software fallback if anything fails (it's tried again the next time a process loads the key).
        /// </summary>
        /// <param name="tools">The platform tools</param>
        /// <param name="file">The machine key file</param>
        /// <param name="key">The unsealed key</param>
        /// <param name="blob">The current (software sealed) content of the key file</param>
        /// <returns>True if the key file is now sealed by the TPM</returns>
        internal static bool TryMoveToTpm(IPlatformTools tools, String file, ReadOnlySpan<Byte> key, Byte[] blob)
        {
            String backup = null;
            bool replaced = false;
            try
            {
                if ((blob.Length < 1) || ((MachineSealMethod)blob[0] != MachineSealMethod.Software))
                    return false;
                if (!tools.GetMachineSealInfo().TpmUsable)
                    return false;
                var sealedKey = tools.MachineSeal(key);
                //  MachineSeal falls back to software sealing if the TPM fails
                if ((sealedKey.Length < 2) || ((MachineSealMethod)sealedKey[0] != MachineSealMethod.Tpm))
                    throw new CryptographicException("The TPM couldn't seal the machine key");
                if (!Verify(tools, sealedKey, key))
                    throw new CryptographicException("The TPM sealed machine key doesn't unseal to the same key");
                //  Another process may have moved it already
                if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(blob))
                    return false;
                backup = String.Concat(file, ".", Guid.NewGuid().ToString("N"), ".software");
                AtomicFile.Replace(file, sealedKey, backup, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                replaced = true;
                SecureFile.TryRestrictToAdministrators(backup);
                SecureFile.TryRestrictToAdministrators(file);
                if (!Verify(tools, File.ReadAllBytes(file), key))
                    throw new CryptographicException("The new machine key file doesn't unseal to the same key");
                //  Don't keep the software sealed copy, it's as weak as before
                replaced = false;
                LastMoveToTpmError = null;
                try
                {
                    File.Delete(backup);
                }
                catch (Exception ex)
                {
                    LastMoveToTpmError = new IOException("The machine key was moved to the TPM, but the old key file \"" + backup + "\" couldn't be deleted: " + ex.Message, ex);
                }
                return true;
            }
            catch (Exception ex)
            {
                LastMoveToTpmError = ex;
                if (replaced)
                {
                    //  Put the software sealed key file back
                    try
                    {
                        AtomicFile.Replace(file, blob, null, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        SecureFile.TryRestrictToAdministrators(file);
                        File.Delete(backup);
                    }
                    catch
                    {
                        //  The backup file is kept
                    }
                }
                else if (backup != null)
                {
                    //  The replace failed, remove the copy if the key file is still the original
                    try
                    {
                        if (File.ReadAllBytes(file).AsSpan().SequenceEqual(blob))
                            File.Delete(backup);
                    }
                    catch
                    {
                    }
                }
                return false;
            }
        }

        static bool Verify(IPlatformTools tools, ReadOnlySpan<Byte> sealedKey, ReadOnlySpan<Byte> key)
        {
            var k = tools.MachineUnseal(sealedKey);
            try
            {
                return (k != null) && k.AsSpan().SequenceEqual(key);
            }
            finally
            {
                if (k != null)
                    CryptographicOperations.ZeroMemory(k);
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
                    //  A TPM that was added or enabled after the key was created (Windows: only administrators and SYSTEM can replace the key file and create the TPM key)
                    if ((method == MachineSealMethod.Software) && (!OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) && TryMoveToTpm(tools, file, key, blob))
                        method = MachineSealMethod.Tpm;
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
