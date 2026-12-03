using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.Zip;
using SysWeaver.Security;

namespace SysWeaver.Auth
{
    /*
        Backup format:
            A zip file with AES-256 (WinZip AE-2) encrypted entries.
            The zip password is NOT the user's password, it's Base64(PBKDF2-SHA256(UTF8(password), salt, iterations, 32)), salt and iterations are stored in the zip comment:
                "SysWeaver machine key backup;v1;pbkdf2-sha256;[iterations];[Base64 salt]"
            This is because the WinZip AES key derivation is weak (PBKDF2-SHA1, 1000 iterations), so brute forcing the zip directly is cheap.
            "MachineKey.txt":
                [128-256 KiB random text]
                SWKEY1:[Base64 key]:[Base64 of the first 8 bytes of SHA256(key)]
                [random text, 1024 chars per line, up to a total of about 20 MiB (about 15 MiB compressed, to deter info stealers that skip large files)]
            "Secrets.txt" (the data protection secrets of all applications on the computer, unsealed):
                SWSECRETS1
                [scope]\t[key]\t[Base64 secret]\t[Base64 of the first 8 bytes of SHA256(secret)]
                Where scope is "shared" (KeyValueStore.AllShared) or "app:[application key]" (KeyValueStore.CreateApplicationStorageAll).
            A backup without "Secrets.txt" only contains the machine key.
    */

    /// <summary>
    /// Backup and restore of the machine key (see <see cref="PlatformTools.Encrypt(ReadOnlySpan{byte})"/>) and the data protection secrets (see <see cref="DataProtection"/>)
    /// of all applications on this computer, to / from a password protected zip file.
    /// Used by the "backup_tpm" / "restore_tpm" service host verbs and the SwBackupSecrets tool (see <see cref="MachineSecretsBackupConsole"/> for the console flows).
    /// </summary>
    public static class MachineSecretsBackup
    {
        /// <summary>
        /// The password policy of backups
        /// </summary>
        public static readonly PasswordPolicy PasswordPolicy = new PasswordPolicy
        {
            MinLength = 12,
            MaxLength = 128,
            MixedCase = true,
            MixedNumerical = true,
        };

        /// <summary>
        /// The number of PBKDF2-SHA256 iterations used to derive the zip password
        /// </summary>
        public const int KdfIterations = 1_000_000;

        const String MachineKeyEntryName = "MachineKey.txt";
        const String SecretsEntryName = "Secrets.txt";
        const String CommentPrefix = "SysWeaver machine key backup";
        const String KeyLinePrefix = "SWKEY1:";
        const String SecretsHeader = "SWSECRETS1";
        const String NoiseAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

        /// <summary>
        /// The scope of the shared store (<see cref="KeyValueStore.AllShared"/>)
        /// </summary>
        public const String SharedScope = "shared";

        /// <summary>
        /// The prefix of the scope of an application store, followed by the application key (see <see cref="KeyValueStore.GetApplicationDataAll"/>)
        /// </summary>
        public const String AppScopePrefix = "app:";

        /// <summary>
        /// Approximate total size of the machine key text, the noise makes the backup file large (about 15 MiB compressed) to deter info stealers that skip large files.
        /// </summary>
        const int BackupTextSize = 20 * 1024 * 1024;

        const int NoiseRowLength = 1024;

        #region Types

        /// <summary>
        /// A data protection secret
        /// </summary>
        public sealed class Secret
        {
            /// <summary>
            /// The scope, <see cref="SharedScope"/> or <see cref="AppScopePrefix"/> followed by the application key
            /// </summary>
            public String Scope { get; init; }

            /// <summary>
            /// The key in the store (see <see cref="DataProtection.IsSecretKey(string)"/>)
            /// </summary>
            public String Key { get; init; }

            /// <summary>
            /// The secret (unsealed)
            /// </summary>
            public Byte[] Value { get; init; }

            /// <summary>
            /// True if the secret is stored sealed (only for secrets read from a store)
            /// </summary>
            public bool IsSealed { get; init; }

            /// <summary>
            /// The (non secret) fingerprint of the secret
            /// </summary>
            public String Fingerprint => new DataProtection(Value).Fingerprint;

            /// <summary>
            /// A display name, ex: "shared / SysWeaver.DataProtection.Secret.Hypnos"
            /// </summary>
            public String Name => String.Concat(Scope, " / ", Key);

            /// <inheritdoc/>
            public override string ToString() => Name;
        }

        /// <summary>
        /// The contents of a backup
        /// </summary>
        public sealed class Contents : IDisposable
        {
            /// <summary>
            /// The machine key (32 bytes)
            /// </summary>
            public Byte[] MachineKey { get; init; }

            /// <summary>
            /// The data protection secrets
            /// </summary>
            public IReadOnlyList<Secret> Secrets { get; init; } = [];

            /// <summary>
            /// False if the backup only contains the machine key (no list of secrets)
            /// </summary>
            public bool HasSecrets { get; init; }

            /// <summary>
            /// Zero all secrets
            /// </summary>
            public void Dispose()
            {
                if (MachineKey != null)
                    CryptographicOperations.ZeroMemory(MachineKey);
                foreach (var x in Secrets)
                    CryptographicOperations.ZeroMemory(x.Value);
            }
        }

        /// <summary>
        /// What happens to the machine key when restoring
        /// </summary>
        public enum MachineKeyAction
        {
            /// <summary>
            /// The current machine key is identical, nothing is done
            /// </summary>
            Same,
            /// <summary>
            /// There is no machine key, the key from the backup is installed
            /// </summary>
            Install,
            /// <summary>
            /// The current machine key can't be read (unsealed), it's replaced
            /// </summary>
            ReplaceUnreadable,
            /// <summary>
            /// A different (working) machine key exists, it's replaced (requires confirmation), current sealed secrets are re-sealed with the new key
            /// </summary>
            Replace,
        }

        /// <summary>
        /// What happens to a data protection secret when restoring
        /// </summary>
        public enum SecretAction
        {
            /// <summary>
            /// The current secret is identical, nothing is done
            /// </summary>
            Same,
            /// <summary>
            /// The secret doesn't exist, it's added (sealed)
            /// </summary>
            Add,
            /// <summary>
            /// A different (or unreadable) secret exists, it's only replaced if confirmed (else it's kept, and re-sealed if the machine key is replaced)
            /// </summary>
            Conflict,
            /// <summary>
            /// The current secret is kept, but it's sealed with the current machine key that is replaced, so it's re-sealed with the new machine key
            /// </summary>
            Reseal,
            /// <summary>
            /// The current secret is sealed with the current machine key that is replaced, but it can't be read (it will stay unreadable)
            /// </summary>
            Lost,
        }

        /// <summary>
        /// A secret in a restore plan
        /// </summary>
        public sealed class PlannedSecret
        {
            /// <summary>
            /// The action
            /// </summary>
            public SecretAction Action { get; init; }
            /// <summary>
            /// The scope
            /// </summary>
            public String Scope { get; init; }
            /// <summary>
            /// The key
            /// </summary>
            public String Key { get; init; }
            /// <summary>
            /// The secret from the backup (null for <see cref="SecretAction.Reseal"/> and <see cref="SecretAction.Lost"/>)
            /// </summary>
            public Byte[] BackupValue { get; init; }
            /// <summary>
            /// The current secret (null if missing or unreadable)
            /// </summary>
            public Byte[] CurrentValue { get; init; }
            /// <summary>
            /// Why the current secret can't be read (null if readable or missing)
            /// </summary>
            public String CurrentError { get; init; }
            /// <summary>
            /// True if the current secret is stored sealed
            /// </summary>
            public bool CurrentSealed { get; init; }
            /// <summary>
            /// True if the application folder doesn't exist (it's created)
            /// </summary>
            public bool NewApplication { get; init; }
            /// <summary>
            /// A display name
            /// </summary>
            public String Name => String.Concat(Scope, " / ", Key);
        }

        /// <summary>
        /// A restore plan (see <see cref="PlanRestore(Contents)"/>), nothing is changed until <see cref="ApplyRestore"/> is called
        /// </summary>
        public sealed class RestorePlan
        {
            /// <summary>
            /// The backup
            /// </summary>
            public Contents Backup { get; init; }
            /// <summary>
            /// What happens to the machine key
            /// </summary>
            public MachineKeyAction MachineKey { get; init; }
            /// <summary>
            /// Why the current machine key can't be read (for <see cref="MachineKeyAction.ReplaceUnreadable"/>)
            /// </summary>
            public String MachineKeyError { get; init; }
            /// <summary>
            /// The secrets (from the backup, and the current sealed secrets that are affected by a machine key change)
            /// </summary>
            public IReadOnlyList<PlannedSecret> Secrets { get; init; } = [];
            /// <summary>
            /// Files in the key folder with sealed values (see <see cref="SealedValue"/>), they can't be read after the machine key is replaced
            /// </summary>
            public IReadOnlyList<String> SealedFiles { get; init; } = [];
            /// <summary>
            /// Problems found when reading the current secrets
            /// </summary>
            public IReadOnlyList<String> Warnings { get; init; } = [];
            /// <summary>
            /// True if there are conflicts (different secrets exist)
            /// </summary>
            public bool HasConflicts => Secrets.Any(x => x.Action == SecretAction.Conflict);
            /// <summary>
            /// True if anything is changed (not counting conflicts, they are only replaced if confirmed)
            /// </summary>
            public bool HasChanges => (MachineKey != MachineKeyAction.Same) || Secrets.Any(x => (x.Action == SecretAction.Add) || (x.Action == SecretAction.Reseal));
        }

        #endregion//Types

        #region Stores

        /// <summary>
        /// Get the store of a scope
        /// </summary>
        /// <param name="scope">The scope, <see cref="SharedScope"/> or <see cref="AppScopePrefix"/> followed by the application key</param>
        /// <returns>The store (application folders are created if missing)</returns>
        /// <exception cref="ArgumentException">Invalid scope</exception>
        public static KeyValueStore GetStore(String scope) => DataProtection.GetSecretStore(GetApplicationKey(scope));

        /// <summary>
        /// Get the all users store of a scope, where secrets may still be (they are moved to <see cref="GetStore(string)"/> when read)
        /// </summary>
        /// <param name="scope">The scope</param>
        /// <returns>The store, null if the application has no all users store</returns>
        public static KeyValueStore GetAllUsersStore(String scope)
        {
            var app = GetApplicationKey(scope);
            if ((app != null) && !Folders.AllRootFolders.Any(r => Directory.Exists(Path.Combine(r, app, "KeyValueStore"))))
                return null;
            return DataProtection.GetAllUsersStore(app);
        }

        /// <summary>
        /// True if the administrator only store of a scope exists (opening it creates it)
        /// </summary>
        static bool SecretStoreExists(String scope)
        {
            var name = GetApplicationKey(scope) ?? Folders.SharedFolderName;
            return Folders.AllRootFolders.Any(r => Directory.Exists(Path.Combine(r, KeyValueStore.SecureFolderName, name)));
        }

        static String GetApplicationKey(String scope)
        {
            if (scope == SharedScope)
                return null;
            if ((scope != null) && scope.StartsWith(AppScopePrefix, StringComparison.Ordinal))
                return scope.Substring(AppScopePrefix.Length);
            throw new ArgumentException("Invalid scope " + (scope ?? "null").ToQuoted(), nameof(scope));
        }

        /// <summary>
        /// Get the secret keys of a scope: the keys in the administrator only store, and the keys that are only in the all users store
        /// </summary>
        /// <param name="scope">The scope</param>
        /// <param name="openStores">If false, a missing administrator only store isn't created (nothing is changed)</param>
        /// <returns>The store and the key of every secret</returns>
        static List<(KeyValueStore Store, String Key)> GetSecretKeys(String scope, bool openStores)
        {
            var res = new List<(KeyValueStore, String)>();
            var seen = new HashSet<String>(KeyValueStore.KeyComparer);
            if (openStores || SecretStoreExists(scope))
            {
                var s = GetStore(scope);
                foreach (var key in s.FindKeys(DataProtection.SecretKeyPattern))
                    if (DataProtection.IsSecretKey(key) && seen.Add(key))
                        res.Add((s, key));
            }
            var a = GetAllUsersStore(scope);
            if (a != null)
                foreach (var key in a.FindKeys(DataProtection.SecretKeyPattern))
                    if (DataProtection.IsSecretKey(key) && seen.Add(key))
                        res.Add((a, key));
            return res;
        }

        /// <summary>
        /// Get all scopes on this computer: the shared store and the store of every application (for all users)
        /// </summary>
        /// <returns>The scopes</returns>
        public static IReadOnlyList<String> GetScopes()
        {
            var l = new List<String> { SharedScope };
            foreach (var a in KeyValueStore.GetApplicationDataAll())
                l.Add(AppScopePrefix + a);
            return l;
        }

        /// <summary>
        /// Read all data protection secrets of all applications on this computer (unsealed).
        /// </summary>
        /// <param name="errors">Secrets that couldn't be read</param>
        /// <returns>The secrets</returns>
        public static List<Secret> CollectSecrets(out List<String> errors)
        {
            errors = new List<String>();
            var res = new List<Secret>();
            foreach (var scope in GetScopes())
            {
                List<(KeyValueStore Store, String Key)> keys;
                try
                {
                    keys = GetSecretKeys(scope, false);
                }
                catch (Exception ex)
                {
                    errors.Add(scope + ": " + ex.Message);
                    continue;
                }
                foreach (var (store, key) in keys)
                {
                    var err = DataProtection.TryReadStoredSecret(store, key, out var value, out var isSealed);
                    if (err != null)
                    {
                        errors.Add(String.Concat(scope, " / ", key, ": ", err.Message));
                        continue;
                    }
                    if (value == null)
                        continue;
                    res.Add(new Secret
                    {
                        Scope = scope,
                        Key = key,
                        Value = value,
                        IsSealed = isSealed,
                    });
                }
            }
            return res;
        }

        #endregion//Stores

        #region Backup

        static String DeriveZipPassword(String password, ReadOnlySpan<Byte> salt, int iterations)
            => Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32));

        static String Check(ReadOnlySpan<Byte> value) => Convert.ToBase64String(SHA256.HashData(value).AsSpan(0, 8));

        static Byte[] BuildMachineKeyText(ReadOnlySpan<Byte> key)
        {
            var alphabet = Encoding.ASCII.GetBytes(NoiseAlphabet);
            var keyLine = Encoding.ASCII.GetBytes(String.Concat(KeyLinePrefix, Convert.ToBase64String(key), ":", Check(key), "\n"));
            var leadLength = RandomNumberGenerator.GetInt32(128 * 1024, 256 * 1024 + 1);
            var rows = Math.Max(1024, (BackupTextSize - leadLength - keyLine.Length) / (NoiseRowLength + 1));
            var data = new Byte[leadLength + 1 + keyLine.Length + rows * (NoiseRowLength + 1)];
            var span = data.AsSpan();
            RandomNumberGenerator.GetItems<Byte>(alphabet, span.Slice(0, leadLength));
            span[leadLength] = (Byte)'\n';
            span = span.Slice(leadLength + 1);
            keyLine.CopyTo(span);
            CryptographicOperations.ZeroMemory(keyLine);
            span = span.Slice(keyLine.Length);
            for (int i = 0; i < rows; ++i)
            {
                RandomNumberGenerator.GetItems<Byte>(alphabet, span.Slice(0, NoiseRowLength));
                span[NoiseRowLength] = (Byte)'\n';
                span = span.Slice(NoiseRowLength + 1);
            }
            return data;
        }

        static Byte[] BuildSecretsText(IReadOnlyList<Secret> secrets)
        {
            var sb = new StringBuilder();
            sb.Append(SecretsHeader).Append('\n');
            foreach (var s in secrets)
                sb.Append(s.Scope).Append('\t').Append(s.Key).Append('\t').Append(Convert.ToBase64String(s.Value)).Append('\t').Append(Check(s.Value)).Append('\n');
            var r = Encoding.UTF8.GetBytes(sb.ToString());
            sb.Clear();
            return r;
        }

        /// <summary>
        /// Create a backup (zip file data, verified by reading it back).
        /// </summary>
        /// <param name="password">The password (see <see cref="PasswordPolicy"/>)</param>
        /// <param name="machineKey">The machine key</param>
        /// <param name="secrets">The secrets</param>
        /// <returns>The zip file data</returns>
        /// <exception cref="ArgumentException">The password doesn't meet the <see cref="PasswordPolicy"/></exception>
        /// <exception cref="CryptographicException">The verification failed</exception>
        public static Byte[] CreateBackup(String password, ReadOnlySpan<Byte> machineKey, IReadOnlyList<Secret> secrets)
        {
            var ps = PasswordPolicy.Check(password);
            if (ps != PasswordStatus.Ok)
                throw new ArgumentException(ps.Describe(PasswordPolicy), nameof(password));
            var salt = RandomNumberGenerator.GetBytes(16);
            var zipPassword = DeriveZipPassword(password, salt, KdfIterations);
            var keyText = BuildMachineKeyText(machineKey);
            var secretsText = BuildSecretsText(secrets);
            Byte[] zipData;
            try
            {
                using var ms = new MemoryStream();
                using (var zos = new ZipOutputStream(ms))
                {
                    zos.IsStreamOwner = false;
                    zos.SetLevel(9);
                    zos.Password = zipPassword;
                    zos.SetComment(String.Join(';', CommentPrefix, "v1", "pbkdf2-sha256", KdfIterations.ToString(), Convert.ToBase64String(salt)));
                    void add(String name, Byte[] data)
                    {
                        zos.PutNextEntry(new ZipEntry(name)
                        {
                            DateTime = DateTime.Now,
                            AESKeySize = 256,
                        });
                        zos.Write(data, 0, data.Length);
                        zos.CloseEntry();
                    }
                    add(MachineKeyEntryName, keyText);
                    add(SecretsEntryName, secretsText);
                    zos.Finish();
                }
                zipData = ms.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyText);
                CryptographicOperations.ZeroMemory(secretsText);
            }
            //  Verify
            using var check = ReadBackup(zipData, password);
            if (!check.MachineKey.AsSpan().SequenceEqual(machineKey))
                throw new CryptographicException("Backup verification failed (machine key)");
            if (check.Secrets.Count != secrets.Count)
                throw new CryptographicException("Backup verification failed (number of secrets)");
            for (int i = 0; i < secrets.Count; ++i)
            {
                var a = secrets[i];
                var b = check.Secrets[i];
                if ((a.Scope != b.Scope) || (a.Key != b.Key) || !a.Value.AsSpan().SequenceEqual(b.Value))
                    throw new CryptographicException("Backup verification failed (" + a.Name + ")");
            }
            return zipData;
        }

        /// <summary>
        /// Write a new file (never overwrites, written to a temp file and moved in place)
        /// </summary>
        /// <param name="fileName">The file name</param>
        /// <param name="data">The data</param>
        /// <exception cref="IOException">The file exists or can't be written</exception>
        public static void WriteNewFile(String fileName, ReadOnlySpan<Byte> data)
        {
            if (File.Exists(fileName))
                throw new IOException("The file " + fileName.ToQuoted() + " already exists, will not overwrite it");
            var dir = Path.GetDirectoryName(fileName);
            if (!String.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var temp = fileName + "." + Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(data);
                    fs.Flush(true);
                }
                File.Move(temp, fileName, false);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }

        /// <summary>
        /// Read a backup
        /// </summary>
        /// <param name="zipData">The zip file data</param>
        /// <param name="password">The password</param>
        /// <returns>The contents (dispose to zero the secrets)</returns>
        /// <exception cref="InvalidDataException">Not a backup</exception>
        /// <exception cref="CryptographicException">Wrong password, or a corrupt backup</exception>
        public static Contents ReadBackup(Byte[] zipData, String password)
        {
            using var zf = new ZipFile(new MemoryStream(zipData, false));
            var comment = zf.ZipFileComment ?? "";
            var parts = comment.Split(';');
            if ((parts.Length != 5) || (parts[0] != CommentPrefix) || (parts[1] != "v1") || (parts[2] != "pbkdf2-sha256") || !int.TryParse(parts[3], out var iterations) || (iterations < 100_000) || (iterations > 100_000_000))
                throw new InvalidDataException("Not a machine key backup (or an unsupported version)");
            var salt = Convert.FromBase64String(parts[4]);
            zf.Password = DeriveZipPassword(password, salt, iterations);
            var e = zf.GetEntry(MachineKeyEntryName) ?? throw new InvalidDataException("Not a machine key backup (no " + MachineKeyEntryName + " entry)");
            Byte[] key;
            try
            {
                using var s = zf.GetInputStream(e);
                using var r = new StreamReader(s, Encoding.ASCII);
                key = ParseMachineKey(r);
            }
            catch (ZipException)
            {
                throw new CryptographicException("Wrong password (or a corrupt backup)");
            }
            var se = zf.GetEntry(SecretsEntryName);
            if (se == null)
                return new Contents { MachineKey = key };
            var secrets = new List<Secret>();
            try
            {
                using var s = zf.GetInputStream(se);
                using var r = new StreamReader(s, Encoding.UTF8);
                if (r.ReadLine() != SecretsHeader)
                    throw new CryptographicException("The backup is corrupt (invalid secrets list)");
                String line;
                while ((line = r.ReadLine()) != null)
                {
                    if (line.Length == 0)
                        continue;
                    var p = line.Split('\t');
                    if (p.Length != 4)
                        throw new CryptographicException("The backup is corrupt (invalid secret line)");
                    var v = Convert.FromBase64String(p[2]);
                    if ((v.Length < 16) || (Check(v) != p[3]) || !DataProtection.IsSecretKey(p[1]) || ((p[0] != SharedScope) && !p[0].StartsWith(AppScopePrefix, StringComparison.Ordinal)))
                        throw new CryptographicException("The backup is corrupt (secret check failed)");
                    secrets.Add(new Secret
                    {
                        Scope = p[0],
                        Key = p[1],
                        Value = v,
                    });
                }
            }
            catch (ZipException)
            {
                throw new CryptographicException("The backup is corrupt (secrets list)");
            }
            return new Contents
            {
                MachineKey = key,
                Secrets = secrets,
                HasSecrets = true,
            };
        }

        static Byte[] ParseMachineKey(TextReader reader)
        {
            String line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!line.StartsWith(KeyLinePrefix, StringComparison.Ordinal))
                    continue;
                var parts = line.Substring(KeyLinePrefix.Length).Trim().Split(':');
                if (parts.Length != 2)
                    break;
                var key = Convert.FromBase64String(parts[0]);
                if ((key.Length != 32) || (Check(key) != parts[1]))
                    throw new CryptographicException("The backup is corrupt (key check failed)");
                return key;
            }
            throw new CryptographicException("The backup is corrupt (no key found)");
        }

        /// <summary>
        /// Get a copy of the machine key (created if it doesn't exist)
        /// </summary>
        /// <returns>The key (32 bytes)</returns>
        public static Byte[] ExportMachineKey() => MachineCrypto.ExportKey();

        /// <summary>
        /// True if a machine key exists
        /// </summary>
        public static bool MachineKeyExists => PlatformTools.MachineKeyExists;

        /// <summary>
        /// The full name of the machine key file
        /// </summary>
        public static String MachineKeyFile => MachineCrypto.KeyFile;

        #endregion//Backup

        #region Restore

        /// <summary>
        /// Plan a restore (nothing is changed): compare the backup with the current machine key and secrets.
        /// </summary>
        /// <param name="backup">The backup</param>
        /// <returns>The plan</returns>
        public static RestorePlan PlanRestore(Contents backup)
        {
            var warnings = new List<String>();
            //  Machine key
            var err = MachineCrypto.TryReadKey(out var current);
            MachineKeyAction mk;
            if (current != null)
                mk = current.AsSpan().SequenceEqual(backup.MachineKey) ? MachineKeyAction.Same : MachineKeyAction.Replace;
            else
                mk = err == null ? MachineKeyAction.Install : MachineKeyAction.ReplaceUnreadable;
            if (current != null)
                CryptographicOperations.ZeroMemory(current);
            var replaceKey = mk == MachineKeyAction.Replace;
            //  Current secrets (without creating any application folders)
            var apps = new HashSet<String>(KeyValueStore.GetApplicationDataAll(), KeyValueStore.KeyComparer);
            var cur = new Dictionary<String, (KeyValueStore Store, String Scope, String Key, Byte[] Value, bool Sealed, String Error)>(StringComparer.Ordinal);
            foreach (var scope in GetScopes())
            {
                foreach (var (store, key) in GetSecretKeys(scope, false))
                {
                    var e = DataProtection.TryReadStoredSecret(store, key, out var v, out var isSealed);
                    if ((e == null) && (v == null))
                        continue;
                    cur[String.Concat(scope, "\t", key)] = (store, scope, key, v, isSealed || (e != null), e?.Message);
                }
            }
            var items = new List<PlannedSecret>();
            var handled = new HashSet<String>(StringComparer.Ordinal);
            foreach (var b in backup.Secrets)
            {
                var id = String.Concat(b.Scope, "\t", b.Key);
                handled.Add(id);
                var newApp = b.Scope.StartsWith(AppScopePrefix, StringComparison.Ordinal) && !apps.Contains(b.Scope.Substring(AppScopePrefix.Length));
                if (!cur.TryGetValue(id, out var c))
                {
                    items.Add(new PlannedSecret { Action = SecretAction.Add, Scope = b.Scope, Key = b.Key, BackupValue = b.Value, NewApplication = newApp });
                    continue;
                }
                SecretAction a;
                if (c.Value == null)
                    a = SecretAction.Conflict;
                else if (CryptographicOperations.FixedTimeEquals(c.Value, b.Value))
                    a = (replaceKey && c.Sealed) ? SecretAction.Reseal : SecretAction.Same;
                else
                    a = SecretAction.Conflict;
                items.Add(new PlannedSecret { Action = a, Scope = b.Scope, Key = b.Key, BackupValue = b.Value, CurrentValue = c.Value, CurrentError = c.Error, CurrentSealed = c.Sealed });
            }
            //  Current secrets that aren't in the backup, affected if the machine key is replaced
            foreach (var x in cur)
            {
                if (handled.Contains(x.Key))
                    continue;
                var c = x.Value;
                if (!replaceKey || !c.Sealed)
                    continue;
                items.Add(new PlannedSecret
                {
                    Action = c.Value == null ? SecretAction.Lost : SecretAction.Reseal,
                    Scope = c.Scope,
                    Key = c.Key,
                    CurrentValue = c.Value,
                    CurrentError = c.Error,
                    CurrentSealed = true,
                });
            }
            //  Sealed files (ex: credential files sealed using SwSeal)
            var sealedFiles = new List<String>();
            if (mk != MachineKeyAction.Same)
            {
                try
                {
                    var kf = Folders.KeyFolder;
                    if (Directory.Exists(kf))
                    {
                        //  The sizes are from the enumeration
                        foreach (var fi in new DirectoryInfo(kf).EnumerateFiles("*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                var f = fi.FullName;
                                if (fi.Length > CredentialFileSealer.MaxFileSize)
                                    continue;
                                if (Encoding.UTF8.GetString(File.ReadAllBytes(f)).Contains(SealedValue.Prefix, StringComparison.Ordinal))
                                    sealedFiles.Add(f);
                            }
                            catch
                            {
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add("Failed to search the key folder for sealed files: " + ex.Message);
                }
            }
            items.Sort((a, b) =>
            {
                var c = String.CompareOrdinal(a.Scope, b.Scope);
                return c != 0 ? c : String.CompareOrdinal(a.Key, b.Key);
            });
            return new RestorePlan
            {
                Backup = backup,
                MachineKey = mk,
                MachineKeyError = err?.Message,
                Secrets = items,
                SealedFiles = sealedFiles,
                Warnings = warnings,
            };
        }

        /// <summary>
        /// Apply a restore plan: install the machine key, re-seal the current sealed secrets (if the machine key is replaced), add the missing secrets and optionally replace conflicting secrets.
        /// Every written secret is verified (read back).
        /// </summary>
        /// <param name="plan">The plan (see <see cref="PlanRestore(Contents)"/>)</param>
        /// <param name="replaceConflicts">If true, conflicting secrets are replaced with the secrets from the backup (data protected by the current secrets can't be read), else they are kept</param>
        /// <param name="log">Called for every change</param>
        /// <returns>The name of the previous machine key file (kept as a backup), null if none</returns>
        /// <exception cref="Exception">A step failed, the steps before it are done</exception>
        public static String ApplyRestore(RestorePlan plan, bool replaceConflicts, Action<String> log)
        {
            String oldKeyFile = null;
            //  The values to write (all values are read before the machine key is changed)
            var writes = new List<(String Scope, String Key, Byte[] Value, String What)>();
            foreach (var x in plan.Secrets)
            {
                switch (x.Action)
                {
                    case SecretAction.Add:
                        writes.Add((x.Scope, x.Key, x.BackupValue, "Added"));
                        break;
                    case SecretAction.Reseal:
                        writes.Add((x.Scope, x.Key, x.CurrentValue ?? x.BackupValue, "Re-sealed"));
                        break;
                    case SecretAction.Conflict:
                        if (replaceConflicts)
                            writes.Add((x.Scope, x.Key, x.BackupValue, "Replaced"));
                        else if ((plan.MachineKey == MachineKeyAction.Replace) && (x.CurrentValue != null) && x.CurrentSealed)
                            writes.Add((x.Scope, x.Key, x.CurrentValue, "Kept and re-sealed"));
                        break;
                }
            }
            //  Machine key
            if (plan.MachineKey != MachineKeyAction.Same)
            {
                var key = plan.Backup.MachineKey;
                var method = MachineCrypto.ImportKey(key, out oldKeyFile);
                var verr = MachineCrypto.TryReadKey(out var verify);
                if ((verr != null) || (verify == null) || !verify.AsSpan().SequenceEqual(key))
                    throw new CryptographicException("Machine key restore verification failed");
                CryptographicOperations.ZeroMemory(verify);
                log?.Invoke("Installed the machine key in " + MachineCrypto.KeyFile.ToQuoted() + ", protected by: " + method + (oldKeyFile != null ? " (the previous key file was saved as " + oldKeyFile.ToQuoted() + ")" : ""));
            }
            //  Secrets
            foreach (var (scope, k, value, what) in writes)
            {
                var store = GetStore(scope);
                DataProtection.WriteStoredSecret(store, k, value);
                var e = DataProtection.TryReadStoredSecret(store, k, out var check, out var isSealed);
                if ((e != null) || (check == null) || !check.AsSpan().SequenceEqual(value))
                    throw new CryptographicException("Verification of " + scope + " / " + k + " failed" + (e != null ? ": " + e.Message : ""));
                CryptographicOperations.ZeroMemory(check);
                //  Only the administrator only store is used
                var all = GetAllUsersStore(scope);
                if ((all != null) && !String.IsNullOrEmpty(all.TryGet<String>(k)))
                    all.Delete(k);
                log?.Invoke(String.Concat(what, " ", scope, " / ", k, " (fingerprint ", new DataProtection(value).Fingerprint, isSealed ? ", sealed)" : ")"));
            }
            return oldKeyFile;
        }

        #endregion//Restore
    }
}
