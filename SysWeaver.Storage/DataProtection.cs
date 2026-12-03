using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SysWeaver.Security
{
    /// <summary>
    /// Protects stored personal / secret values (e-mail addresses, phone numbers, user names, API keys ...) using a random program secret
    /// that is stored outside of the data. A leaked database (or data file) doesn't reveal the values without the secret, which needs access to the machine.
    /// Secrets are always random (generated on first use), never chosen by a user:
    /// <list type="bullet">
    /// <item><see cref="Default"/>: the secret of the application on this computer (for data that only this application uses, ex: API keys).</item>
    /// <item><see cref="GetConfigured"/>: the named secret selected by <see cref="AppInfoParams.DataProtectionSecret"/> or <see cref="AppInfoParams.DataProtectionSecretFile"/>,
    /// shared by the applications on this computer that use the same name, else <see cref="Default"/> (for data that can be shared, ex: a user database).</item>
    /// </list>
    /// The secrets are stored sealed (see <see cref="SealedValue"/>) in administrator only key value stores (<see cref="AppSecretStore"/>, <see cref="SharedSecretStore"/>):
    /// other local users can't read, replace or delete them, and only an elevated process (administrator, SYSTEM or root) can use them.
    /// A secret found in the all users store of the application (<see cref="KeyValueStore.AllApp"/>) or the shared all users store (<see cref="KeyValueStore.AllShared"/>)
    /// is moved to the administrator only store the first time it's read.
    /// </summary>
    /// <remarks>
    /// For every protected value:
    /// <list type="bullet">
    /// <item>A lookup hash (<see cref="Lookup"/>): HMAC-SHA256(secret, kind + "\0" + normalized value), indexable, used to find a row from a value (ex: e-mail => user id).</item>
    /// <item>A per row random value (<see cref="NewRandom"/>), replaced on every change.</item>
    /// <item>The encrypted value (<see cref="Encrypt"/>): AES-256-GCM with the key HMAC-SHA256(secret, "enc\0" + kind + "\0" + random) and a random nonce,
    /// stored as nonce (12 bytes) + cipher text + tag (16 bytes). Used to get the value back (ex: the e-mail address of a user).</item>
    /// </list>
    /// IMPORTANT: if the secret is lost (ex: the key value store folder is deleted, or the data is moved to another computer) the protected values can't be read or found.
    /// Applications (or computers) that share the same data must use the same secret (see <see cref="GetConfigured"/>).
    /// Thread safe.
    /// </remarks>
    public sealed class DataProtection
    {
        /// <summary>
        /// The key value store key of the default secret
        /// </summary>
        public const String SecretKey = "SysWeaver.DataProtection.Secret";

        /// <summary>
        /// The size of the secret in bytes
        /// </summary>
        public const int SecretSize = 32;

        /// <summary>
        /// The size of a lookup hash in bytes
        /// </summary>
        public const int LookupSize = 32;

        /// <summary>
        /// The size of the per row random value in bytes
        /// </summary>
        public const int RandomSize = 16;

        const int NonceSize = 12;
        const int TagSize = 16;

        /// <summary>
        /// The extra bytes of an encrypted value (nonce + tag)
        /// </summary>
        public const int Overhead = NonceSize + TagSize;

        /// <summary>
        /// Create using a secret
        /// </summary>
        /// <param name="secret">The secret (at least 16 bytes)</param>
        /// <exception cref="ArgumentException">The secret is too short</exception>
        public DataProtection(ReadOnlySpan<Byte> secret)
        {
            if (secret.Length < 16)
                throw new ArgumentException("The secret must be at least 16 bytes", nameof(secret));
            Secret = secret.ToArray();
        }

        readonly Byte[] Secret;

        /// <summary>
        /// Create using a base64 encoded secret (ex: to restore an exported secret), can be sealed (see <see cref="SealedValue"/>).
        /// </summary>
        /// <param name="secret">The base64 encoded secret (at least 16 bytes)</param>
        /// <returns>The instance</returns>
        public static DataProtection FromBase64(String secret) => new DataProtection(Convert.FromBase64String(SealedValue.UnsealText(secret?.Trim())));

        /// <summary>
        /// Get the secret as base64 (the inverse of <see cref="FromBase64(string)"/>), ex: to configure another application or computer that must share the data.
        /// IMPORTANT: anyone with the secret can read the protected values of a copy of the data.
        /// </summary>
        /// <returns>The base64 encoded secret</returns>
        public String ToBase64() => Convert.ToBase64String(Secret);

        /// <summary>
        /// The default instance, the secret is stored (sealed, see <see cref="SealedValue"/>) in <see cref="AppSecretStore"/> (created on first use).
        /// </summary>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process</exception>
        public static DataProtection Default
        {
            get
            {
                var d = InternalDefault;
                if (d != null)
                    return d;
                lock (DefaultLock)
                {
                    d = InternalDefault;
                    if (d != null)
                        return d;
                    var store = AppSecretStore;
                    d = WithMachineLock(store.LockPrefix + SecretKey, () => new DataProtection(GetStoredSecret(store, SecretKey, true, null, "the administrator only key value store of the application", KeyValueStore.AllApp)));
                    Volatile.Write(ref InternalDefault, d);
                    return d;
                }
            }
        }

        static DataProtection InternalDefault;
        static readonly Object DefaultLock = new Object();

        static readonly Lazy<KeyValueStore> InternalAppSecretStore = new(() => KeyValueStore.CreateApplicationAdminStorage(KeyValueStore.CurrentApplicationKey), LazyThreadSafetyMode.PublicationOnly);
        static readonly Lazy<KeyValueStore> InternalSharedSecretStore = new(KeyValueStore.CreateSharedAdminStorage, LazyThreadSafetyMode.PublicationOnly);

        /// <summary>
        /// The administrator only store of the secrets of this application (see <see cref="KeyValueStore.CreateApplicationAdminStorage(string)"/>).
        /// </summary>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process</exception>
        public static KeyValueStore AppSecretStore => InternalAppSecretStore.Value;

        /// <summary>
        /// The administrator only store of the named (shared) secrets of this computer (see <see cref="KeyValueStore.CreateSharedAdminStorage"/>).
        /// </summary>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process</exception>
        public static KeyValueStore SharedSecretStore => InternalSharedSecretStore.Value;

        /// <summary>
        /// Get the administrator only secret store of an application, or the shared one.
        /// </summary>
        /// <param name="applicationKey">The application key (see <see cref="KeyValueStore.GetApplicationDataAll"/>), null for the shared store</param>
        /// <returns>The store</returns>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process</exception>
        public static KeyValueStore GetSecretStore(String applicationKey)
        {
            if (applicationKey == null)
                return SharedSecretStore;
            if (KeyValueStore.KeyComparer.Equals(applicationKey, KeyValueStore.CurrentApplicationKey))
                return AppSecretStore;
            return KeyValueStore.CreateApplicationAdminStorage(applicationKey);
        }

        /// <summary>
        /// Get the all users store where a secret of an application (or a shared one) may still be (it's moved to <see cref="GetSecretStore(string)"/> when read).
        /// </summary>
        /// <param name="applicationKey">The application key, null for the shared store</param>
        /// <returns>The store</returns>
        public static KeyValueStore GetAllUsersStore(String applicationKey)
        {
            if (applicationKey == null)
                return KeyValueStore.AllShared;
            if (KeyValueStore.KeyComparer.Equals(applicationKey, KeyValueStore.CurrentApplicationKey))
                return KeyValueStore.AllApp;
            return KeyValueStore.CreateApplicationStorageAll(applicationKey);
        }

        /// <summary>
        /// Move a secret from an all users store to the administrator only store (if it's only in the all users store).
        /// Must be called with the machine wide lock of the key in the administrator only store.
        /// </summary>
        static void MoveToSecretStore(KeyValueStore store, String key, KeyValueStore from, IMessageHost msg, String storeName)
        {
            if (from == null)
                return;
            if (!String.IsNullOrEmpty(store.TryGet<String>(key)))
                return;
            var s = from.TryGet<String>(key);
            if (String.IsNullOrEmpty(s))
                return;
            var secret = ParseSecret(s, key.ToQuoted());
            if (!StoreSealed(store, key, secret, msg, null))
            {
                var b64 = Convert.ToBase64String(secret);
                store.Set(key, b64);
                if (store.TryGet<String>(key) != b64)
                    throw new Exception("Failed to store the data protection secret " + key.ToQuoted() + " in " + storeName);
            }
            try
            {
                from.Delete(key);
            }
            catch (Exception ex)
            {
                Log(msg, MessageLevels.Warning, "Failed to delete the data protection secret " + key.ToQuoted() + " from the all users store (it's no longer used)", ex);
            }
            Log(msg, MessageLevels.Info, "Moved the data protection secret " + key.ToQuoted() + " to " + storeName, null);
        }

        /// <summary>
        /// Called when a secret couldn't be sealed (it's stored unsealed), or when an unsealed secret was sealed (upgraded), for logging when no message host is available
        /// </summary>
        public static event Action<String, Exception> OnSealMessage;

        /// <summary>
        /// Read a secret from a key value store, unseal it (an unsealed secret is sealed and written back, an automatic upgrade).
        /// If the secret doesn't exist a new random one is created and stored (sealed).
        /// Must be called with a machine wide lock.
        /// </summary>
        static Byte[] GetStoredSecret(KeyValueStore store, String key, bool allowCreate, IMessageHost msg, String storeName, KeyValueStore moveFrom)
        {
            MoveToSecretStore(store, key, moveFrom, msg, storeName);
            var s = store.TryGet<String>(key);
            if (!String.IsNullOrEmpty(s))
            {
                var secret = ParseSecret(s, key.ToQuoted() + " in " + storeName);
                if (!SealedValue.IsSealed(s.Trim()))
                    StoreSealed(store, key, secret, msg, "Sealed the (unsealed) data protection secret " + key.ToQuoted() + " in " + storeName);
                return secret;
            }
            if (!allowCreate)
                throw new Exception("The data protection secret " + key.ToQuoted() + " doesn't exist in " + storeName);
            var n = RandomNumberGenerator.GetBytes(SecretSize);
            if (!StoreSealed(store, key, n, msg, null))
            {
                //  Couldn't seal, store unsealed (never lose a secret)
                var b64 = Convert.ToBase64String(n);
                store.Set(key, b64);
                //  Read back: never use a secret that wasn't stored (everything protected with it would be lost on restart)
                if (store.TryGet<String>(key) != b64)
                    throw new Exception("Failed to store the data protection secret " + key.ToQuoted() + " in " + storeName);
            }
            Log(msg, MessageLevels.Warning, $"Created a new data protection secret {key.ToQuoted()} in {storeName}: back it up (and the machine key, see backup_tpm), without it the protected data can't be read", null);
            return n;
        }

        static void Log(IMessageHost msg, MessageLevels level, String text, Exception ex)
        {
            if (msg != null)
                msg.AddMessage(text, ex, level);
            else
                OnSealMessage?.Invoke(text, ex);
        }

        /// <summary>
        /// Store a secret sealed, verified by reading it back.
        /// </summary>
        /// <returns>True if stored (sealed), false if it couldn't be sealed (the store isn't changed)</returns>
        /// <exception cref="Exception">The sealed secret couldn't be stored</exception>
        static bool StoreSealed(KeyValueStore store, String key, ReadOnlySpan<Byte> secret, IMessageHost msg, String okMessage)
        {
            var b64 = Convert.ToBase64String(secret);
            String sealedValue;
            try
            {
                sealedValue = SealedValue.Seal(b64);
                if (SealedValue.Unseal(sealedValue) != b64)
                    throw new CryptographicException("Seal verification failed");
            }
            catch (Exception ex)
            {
                Log(msg, MessageLevels.Warning, "Failed to seal the data protection secret " + key.ToQuoted() + ", it's stored unsealed", ex);
                return false;
            }
            store.Set(key, sealedValue);
            //  Read back: never use a secret that wasn't stored (everything protected with it would be lost on restart)
            var r = store.TryGet<String>(key);
            if ((r == null) || (SealedValue.UnsealText(r) != b64))
                throw new Exception("Failed to store the data protection secret " + key.ToQuoted());
            if (okMessage != null)
                Log(msg, MessageLevels.Info, okMessage, null);
            return true;
        }

        /// <summary>
        /// The prefix of the <see cref="SharedSecretStore"/> key of a named secret, followed by the name (see <see cref="AppInfoParams.DataProtectionSecret"/>).
        /// </summary>
        public const String SharedSecretKeyPrefix = SecretKey + ".";

        /// <summary>
        /// Get the configured data protection (see <see cref="AppInfoParams.DataProtectionSecretFile"/> and <see cref="AppInfoParams.DataProtectionSecret"/>):
        /// a named secret in <see cref="SharedSecretStore"/> (the name from the file, or the name), else <see cref="Default"/>.
        /// A random secret is created (and stored) if none exists and <paramref name="allowCreate"/> is true.
        /// </summary>
        /// <param name="allowCreate">If false, a missing secret is an error (ex: for read only access to shared data)</param>
        /// <param name="msg">Optional message host, a warning is logged when a new secret is created</param>
        /// <returns>The data protection (cached)</returns>
        /// <exception cref="Exception">The secret doesn't exist and <paramref name="allowCreate"/> is false, or is invalid, or can't be stored</exception>
        public static DataProtection GetConfigured(bool allowCreate = true, IMessageHost msg = null)
        {
            var file = AppInfo.DataProtectionSecretFile;
            var name = AppInfo.DataProtectionSecret;
            if (String.IsNullOrEmpty(file) && String.IsNullOrEmpty(name))
                return Default;
            var d = InternalConfigured;
            if (d != null)
                return d;
            lock (ConfiguredLock)
            {
                d = InternalConfigured;
                if (d != null)
                    return d;
                if (!String.IsNullOrEmpty(file))
                    name = GetNameFromFile(file, allowCreate, msg);
                d = GetNamed(name, allowCreate, msg);
                Volatile.Write(ref InternalConfigured, d);
                return d;
            }
        }

        /// <summary>
        /// A description of where the configured secret is (see <see cref="GetConfigured"/>), not secret.
        /// </summary>
        public static String ConfiguredSource
        {
            get
            {
                var file = AppInfo.DataProtectionSecretFile;
                if (!String.IsNullOrEmpty(file))
                    return String.Concat("The shared key value store of this computer (the name of the secret is in ", file.ToQuoted(), ", ", nameof(AppInfoParams), ".", nameof(AppInfoParams.DataProtectionSecretFile), ")");
                var name = AppInfo.DataProtectionSecret;
                if (!String.IsNullOrEmpty(name))
                    return String.Concat("The shared key value store of this computer (", SharedSecretKeyPrefix, name, ", ", nameof(AppInfoParams), ".", nameof(AppInfoParams.DataProtectionSecret), ")");
                return String.Concat("The key value store of the application on this computer (", SecretKey, ")");
            }
        }

        static DataProtection InternalConfigured;
        static readonly Object ConfiguredLock = new Object();

        static Byte[] ParseSecret(String base64, String where)
        {
            var secret = Convert.FromBase64String(SealedValue.UnsealText(base64.Trim()));
            if (secret.Length < 16)
                throw new Exception("The data protection secret in " + where + " is invalid (less than 16 bytes)");
            return secret;
        }

        /// <summary>
        /// Run an action with a machine wide lock (so that only one application creates a shared secret)
        /// </summary>
        static T WithMachineLock<T>(String name, Func<T> action)
        {
            var id = "SysWeaver.DataProtection." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 16);
            Mutex m;
            try
            {
                m = new Mutex(false, OperatingSystem.IsWindows() ? @"Global\" + id : id);
            }
            catch (UnauthorizedAccessException)
            {
                m = new Mutex(false, id);
            }
            using (m)
            {
                try
                {
                    m.WaitOne();
                }
                catch (AbandonedMutexException)
                {
                }
                try
                {
                    return action();
                }
                finally
                {
                    m.ReleaseMutex();
                }
            }
        }

        /// <summary>
        /// Check if a name can be used as the name of a shared secret (see <see cref="AppInfoParams.DataProtectionSecret"/>): 1-100 letters, digits, '.', '_' and '-'.
        /// </summary>
        /// <param name="name">The name</param>
        /// <returns>True if valid</returns>
        public static bool IsValidSecretName(String name)
        {
            if (String.IsNullOrEmpty(name) || (name.Length > 100) || (name == ".") || (name == ".."))
                return false;
            foreach (var c in name)
                if (!(Char.IsAsciiLetterOrDigit(c) || (c == '.') || (c == '_') || (c == '-')))
                    return false;
            return true;
        }

        static void ValidateName(String name)
        {
            if (!IsValidSecretName(name))
                throw new Exception("Invalid data protection secret name " + name.ToQuoted() + ", only letters, digits, '.', '_' and '-' are allowed (1-100 chars)");
        }

        /// <summary>
        /// Get the data protection of a named (shared) secret, stored (sealed) in <see cref="SharedSecretStore"/> as "SysWeaver.DataProtection.Secret.[name]" (not cached).
        /// An unsealed secret is sealed.
        /// </summary>
        /// <param name="name">The name (see <see cref="IsValidSecretName(string)"/>)</param>
        /// <param name="allowCreate">If true, a new random secret is created if it doesn't exist</param>
        /// <param name="msg">Optional message host</param>
        /// <returns>The data protection</returns>
        /// <exception cref="Exception">Invalid name, the secret doesn't exist (and <paramref name="allowCreate"/> is false) or can't be read / stored</exception>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process</exception>
        public static DataProtection GetNamed(String name, bool allowCreate = false, IMessageHost msg = null)
        {
            ValidateName(name);
            var key = SharedSecretKeyPrefix + name;
            var store = SharedSecretStore;
            return WithMachineLock(store.LockPrefix + key, () => new DataProtection(GetStoredSecret(store, key, allowCreate, msg, "the administrator only shared key value store of this computer", KeyValueStore.AllShared)));
        }

        /// <summary>
        /// The pattern that matches the keys of all data protection secrets in a store (see <see cref="KeyValueStore.FindKeys(string)"/>): <see cref="SecretKey"/> (the secret of an application) and the named secrets.
        /// </summary>
        public const String SecretKeyPattern = SecretKey + "*";

        /// <summary>
        /// Check if a key value store key is the key of a data protection secret (<see cref="SecretKey"/> or a named secret)
        /// </summary>
        /// <param name="key">The key</param>
        /// <returns>True if it's the key of a secret</returns>
        public static bool IsSecretKey(String key)
            => String.Equals(key, SecretKey, StringComparison.Ordinal) || ((key != null) && key.StartsWith(SharedSecretKeyPrefix, StringComparison.Ordinal) && IsValidSecretName(key.Substring(SharedSecretKeyPrefix.Length)));

        /// <summary>
        /// Read a data protection secret from any key value store (unsealed, not upgraded), ex: for backups.
        /// </summary>
        /// <param name="store">The store</param>
        /// <param name="key">The key of the secret (see <see cref="IsSecretKey(string)"/>)</param>
        /// <param name="secret">The secret, null if not found or on error</param>
        /// <param name="isSealed">True if the secret is stored sealed</param>
        /// <returns>null if read (or not found, then <paramref name="secret"/> is null), else the exception (ex: it's sealed using another machine key)</returns>
        public static Exception TryReadStoredSecret(KeyValueStore store, String key, out Byte[] secret, out bool isSealed)
        {
            secret = null;
            isSealed = false;
            try
            {
                var s = store.TryGet<String>(key);
                if (String.IsNullOrEmpty(s))
                    return null;
                isSealed = SealedValue.IsSealed(s.Trim());
                secret = ParseSecret(s, key.ToQuoted());
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Write a data protection secret to any key value store (sealed and verified, with the same machine wide lock as the applications use), ex: to restore a backup.
        /// Replaces any existing secret.
        /// </summary>
        /// <param name="store">The store</param>
        /// <param name="key">The key of the secret (see <see cref="IsSecretKey(string)"/>)</param>
        /// <param name="secret">The secret (at least 16 bytes)</param>
        /// <exception cref="Exception">Invalid key or secret, or the secret couldn't be sealed / stored / verified</exception>
        public static void WriteStoredSecret(KeyValueStore store, String key, ReadOnlySpan<Byte> secret)
        {
            if (!IsSecretKey(key))
                throw new ArgumentException("Not a data protection secret key " + (key ?? "null").ToQuoted(), nameof(key));
            if (secret.Length < 16)
                throw new ArgumentException("The secret must be at least 16 bytes", nameof(secret));
            var copy = secret.ToArray();
            WithMachineLock(store.LockPrefix + key, () =>
            {
                if (!StoreSealed(store, key, copy, null, null))
                    throw new Exception("Failed to seal the data protection secret " + key.ToQuoted() + ", nothing was stored");
                return true;
            });
        }

        /// <summary>
        /// Store a secret as a named (shared) secret (sealed), ex: to migrate a secret, or to use the secret of another computer (exported from it).
        /// </summary>
        /// <param name="name">The name (see <see cref="IsValidSecretName(string)"/>)</param>
        /// <param name="secret">The secret</param>
        /// <param name="msg">Optional message host</param>
        /// <returns>True if the secret was stored, false if the same secret was already stored (an unsealed one is sealed)</returns>
        /// <exception cref="Exception">Invalid name or secret, another secret is already stored with this name (never replaced), or the secret can't be stored (sealed)</exception>
        public static bool ImportNamed(String name, ReadOnlySpan<Byte> secret, IMessageHost msg = null)
        {
            ValidateName(name);
            if (secret.Length < 16)
                throw new ArgumentException("The secret must be at least 16 bytes", nameof(secret));
            var key = SharedSecretKeyPrefix + name;
            var copy = secret.ToArray();
            var store = SharedSecretStore;
            return WithMachineLock(store.LockPrefix + key, () =>
            {
                MoveToSecretStore(store, key, KeyValueStore.AllShared, msg, "the administrator only shared key value store of this computer");
                var s = store.TryGet<String>(key);
                if (!String.IsNullOrEmpty(s))
                {
                    var existing = ParseSecret(s, key.ToQuoted());
                    if (!CryptographicOperations.FixedTimeEquals(existing, copy))
                        throw new Exception("Another data protection secret is already stored as " + key.ToQuoted() + " (fingerprint " + new DataProtection(existing).Fingerprint + "), it's never replaced");
                    if (!SealedValue.IsSealed(s.Trim()))
                        StoreSealed(store, key, copy, msg, "Sealed the (unsealed) data protection secret " + key.ToQuoted());
                    return false;
                }
                if (!StoreSealed(store, key, copy, msg, null))
                    throw new Exception("Failed to seal the data protection secret " + key.ToQuoted() + ", nothing was stored");
                return true;
            });
        }

        /// <summary>
        /// Read the name of the shared secret from a file (the first non comment line), if the file doesn't exist it's created with a new random name.
        /// </summary>
        static String GetNameFromFile(String file, bool allowCreate, IMessageHost msg)
        {
            if (!File.Exists(file))
            {
                if (!allowCreate)
                    throw new Exception("The data protection secret file " + file.ToQuoted() + " doesn't exist");
                var dir = Path.GetDirectoryName(file);
                if (!String.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                //  Written to a temp file and moved in place (no overwrite): another application never reads a partial file, and never overwrites a name that another application just created
                var temp = String.Concat(file, ".", Guid.NewGuid().ToString("N"), ".tmp");
                try
                {
                    var name = "DataProtection-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
                    File.WriteAllText(temp, String.Concat("# The name of the data protection secret (in the shared key value store of this computer), not the secret", Environment.NewLine, name, Environment.NewLine), Encoding.ASCII);
                    File.Move(temp, file, false);
                    Log(msg, MessageLevels.Info, $"Created the data protection secret file {file.ToQuoted()} with a new secret name", null);
                }
                catch (IOException) when (File.Exists(file))
                {
                    //  Another application created it first
                }
                finally
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch
                    {
                    }
                }
            }
            var n = SealedValue.UnsealText(FileExt.ReadNonCommentString(file) ?? "").Trim();
            if (IsValidSecretName(n))
                return n;
            //  The file contains a secret instead of a name
            String detail = "";
            try
            {
                if (Convert.FromBase64String(n).Length >= 16)
                    detail = ", it contains a secret, store it under a name with: SwUpgradeSecret " + file.ToQuoted() + " [Name]";
            }
            catch
            {
            }
            throw new Exception("The data protection secret file " + file.ToQuoted() + " doesn't contain a valid secret name" + detail);
        }

        /// <summary>
        /// A short, non secret fingerprint of the secret (to detect that data was protected with another secret), 8 hex chars
        /// </summary>
        public String Fingerprint => Convert.ToHexString(HMACSHA256.HashData(Secret, "fingerprint"u8), 0, 4);

        /// <summary>
        /// Create a new random value (one per row, replace it on every change)
        /// </summary>
        /// <returns>16 random bytes</returns>
        public static Byte[] NewRandom() => RandomNumberGenerator.GetBytes(RandomSize);

        static Byte[] Join(String a, String b)
            => Encoding.UTF8.GetBytes(String.Concat(a ?? "", "\0", b ?? ""));

        /// <summary>
        /// Compute the lookup hash of a value, the value must be normalized by the caller (ex: lower case e-mail).
        /// </summary>
        /// <param name="kind">The kind of value (ex: "email"), so that equal values of different kinds have different hashes</param>
        /// <param name="normalizedValue">The normalized value</param>
        /// <returns>The lookup hash (32 bytes)</returns>
        public Byte[] Lookup(String kind, String normalizedValue)
            => HMACSHA256.HashData(Secret, Join(kind, normalizedValue));

        Byte[] GetKey(String kind, ReadOnlySpan<Byte> random)
        {
            var k = Encoding.UTF8.GetBytes(String.Concat("enc\0", kind ?? "", "\0"));
            var b = new Byte[k.Length + random.Length];
            k.CopyTo(b, 0);
            random.CopyTo(b.AsSpan(k.Length));
            return HMACSHA256.HashData(Secret, b);
        }

        /// <summary>
        /// Encrypt a value
        /// </summary>
        /// <param name="kind">The kind of value (ex: "email")</param>
        /// <param name="random">The random value of the row (see <see cref="NewRandom"/>)</param>
        /// <param name="value">The value, null returns null</param>
        /// <returns>The encrypted value (nonce + cipher text + tag), null if the value is null</returns>
        public Byte[] Encrypt(String kind, ReadOnlySpan<Byte> random, String value)
        {
            if (value == null)
                return null;
            var plain = Encoding.UTF8.GetBytes(value);
            var key = GetKey(kind, random);
            try
            {
                var r = new Byte[NonceSize + plain.Length + TagSize];
                var nonce = r.AsSpan(0, NonceSize);
                RandomNumberGenerator.Fill(nonce);
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(nonce, plain, r.AsSpan(NonceSize, plain.Length), r.AsSpan(NonceSize + plain.Length, TagSize));
                return r;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        /// <summary>
        /// Decrypt a value
        /// </summary>
        /// <param name="kind">The kind of value (ex: "email"), must be the same as when it was encrypted</param>
        /// <param name="random">The random value of the row, must be the same as when it was encrypted</param>
        /// <param name="data">The encrypted value, null returns null</param>
        /// <returns>The value, null if the data is null</returns>
        /// <exception cref="CryptographicException">The data was changed, or encrypted with another secret, kind or random value</exception>
        public String Decrypt(String kind, ReadOnlySpan<Byte> random, Byte[] data)
        {
            if (data == null)
                return null;
            if (data.Length < Overhead)
                throw new CryptographicException("Invalid protected data");
            var key = GetKey(kind, random);
            var l = data.Length - Overhead;
            var plain = new Byte[l];
            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, l), data.AsSpan(NonceSize + l, TagSize), plain);
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        /// <summary>
        /// Encrypt binary data (same scheme as <see cref="Encrypt(string, ReadOnlySpan{byte}, string)"/>)
        /// </summary>
        /// <param name="kind">The kind of value</param>
        /// <param name="random">The random value of the row</param>
        /// <param name="plain">The data</param>
        /// <returns>The encrypted data (nonce + cipher text + tag)</returns>
        public Byte[] EncryptBytes(String kind, ReadOnlySpan<Byte> random, ReadOnlySpan<Byte> plain)
        {
            var key = GetKey(kind, random);
            try
            {
                var r = new Byte[NonceSize + plain.Length + TagSize];
                var nonce = r.AsSpan(0, NonceSize);
                RandomNumberGenerator.Fill(nonce);
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(nonce, plain, r.AsSpan(NonceSize, plain.Length), r.AsSpan(NonceSize + plain.Length, TagSize));
                return r;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        /// <summary>
        /// Encrypt binary data DETERMINISTICALLY: the nonce is HMAC-SHA256(key, plain) (a synthetic IV), so equal data gives equal bytes (a
        /// database can find a row by its encrypted value, exactly like a lookup hash: it reveals which rows have equal values, nothing else).
        /// Decrypted by <see cref="DecryptBytes"/>. Use the random nonce form (<see cref="EncryptBytes"/>) unless equality lookups are needed.
        /// </summary>
        /// <param name="kind">The kind of value</param>
        /// <param name="random">The random value of the row (or a constant, ex: the table name, for a findable column)</param>
        /// <param name="plain">The data</param>
        /// <returns>The encrypted data (nonce + cipher text + tag)</returns>
        public Byte[] EncryptBytesDeterministic(String kind, ReadOnlySpan<Byte> random, ReadOnlySpan<Byte> plain)
        {
            var key = GetKey(kind, random);
            //  the nonce key is a key of its own (never the AES key)
            var nonceKey = GetKey(String.Concat(kind, "\0siv"), random);
            try
            {
                var r = new Byte[NonceSize + plain.Length + TagSize];
                Span<Byte> mac = stackalloc Byte[HMACSHA256.HashSizeInBytes];
                HMACSHA256.HashData(nonceKey, plain, mac);
                mac.Slice(0, NonceSize).CopyTo(r);
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(r.AsSpan(0, NonceSize), plain, r.AsSpan(NonceSize, plain.Length), r.AsSpan(NonceSize + plain.Length, TagSize));
                return r;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(nonceKey);
            }
        }

        /// <summary>
        /// Decrypt binary data
        /// </summary>
        /// <param name="kind">The kind of value, must be the same as when it was encrypted</param>
        /// <param name="random">The random value of the row, must be the same as when it was encrypted</param>
        /// <param name="data">The encrypted data</param>
        /// <returns>The data</returns>
        /// <exception cref="CryptographicException">The data was changed, or encrypted with another secret, kind or random value</exception>
        public Byte[] DecryptBytes(String kind, ReadOnlySpan<Byte> random, ReadOnlySpan<Byte> data)
        {
            if (data.Length < Overhead)
                throw new CryptographicException("Invalid protected data");
            var key = GetKey(kind, random);
            try
            {
                var l = data.Length - Overhead;
                var plain = new Byte[l];
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(data.Slice(0, NonceSize), data.Slice(NonceSize, l), data.Slice(NonceSize + l, TagSize), plain);
                return plain;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        /// <summary>
        /// Try to decrypt a value
        /// </summary>
        /// <param name="kind">The kind of value</param>
        /// <param name="random">The random value of the row</param>
        /// <param name="data">The encrypted value</param>
        /// <returns>The value, or null if the data is null or can't be decrypted</returns>
        public String TryDecrypt(String kind, ReadOnlySpan<Byte> random, Byte[] data)
        {
            try
            {
                return Decrypt(kind, random, data);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }
    }
}
