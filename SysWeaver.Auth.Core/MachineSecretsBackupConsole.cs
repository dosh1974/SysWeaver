using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SysWeaver.Security;

namespace SysWeaver.Auth
{
    /// <summary>
    /// The console flows of backing up and restoring the machine key and the data protection secrets (see <see cref="MachineSecretsBackup"/>),
    /// used by the "backup_tpm" / "restore_tpm" service host verbs and the SwBackupSecrets tool.
    /// The caller must make sure that the process is elevated and run by a human (see <see cref="InteractiveGuard.Check"/>).
    /// </summary>
    public static class MachineSecretsBackupConsole
    {
        /// <summary>
        /// Exit code: success
        /// </summary>
        public const int ExitSuccess = 0;
        /// <summary>
        /// Exit code: an error
        /// </summary>
        public const int ExitGenericError = 1;
        /// <summary>
        /// Exit code: invalid arguments (ex: the zip file exists, or an invalid password)
        /// </summary>
        public const int ExitInvalidArguments = 2;
        /// <summary>
        /// Exit code: cancelled by the user (or the wrong code was typed)
        /// </summary>
        public const int ExitCancelled = 4;

        static void WriteColor(ConsoleColor color, String text)
        {
            ConsoleTools.ForegroundColor = color;
            Console.WriteLine(text);
            ConsoleTools.ResetColor();
        }

        static int Fail(int code, String text)
        {
            WriteColor(ConsoleColor.Red, text);
            return code;
        }

        /// <summary>
        /// Check a backup password against the policy, the problem and the rules are written to the console.
        /// </summary>
        /// <param name="password">The password</param>
        /// <returns>True if valid</returns>
        public static bool CheckPassword(String password)
        {
            var p = MachineSecretsBackup.PasswordPolicy;
            var s = p.Check(password);
            if (s == PasswordStatus.Ok)
                return true;
            WriteColor(ConsoleColor.Red, "Invalid password! " + s.Describe(p));
            WriteColor(ConsoleColor.Yellow, p.Describe());
            return false;
        }

        /// <summary>
        /// Let the user type a new backup password (twice), validated against the policy.
        /// </summary>
        /// <returns>The password, null if cancelled</returns>
        public static String ReadNewPassword()
        {
            WriteColor(ConsoleColor.Gray, MachineSecretsBackup.PasswordPolicy.Describe());
            for (int attempt = 0; attempt < 3; ++attempt)
            {
                var a = InteractiveGuard.ReadPassword("Backup password: ");
                if (a == null)
                    return null;
                if (!CheckPassword(a))
                    continue;
                var b = InteractiveGuard.ReadPassword("Repeat the password: ");
                if (b == null)
                    return null;
                if (a == b)
                    return a;
                WriteColor(ConsoleColor.Red, "The passwords don't match!");
            }
            return null;
        }

        static void ListSecrets(IEnumerable<MachineSecretsBackup.Secret> secrets)
        {
            foreach (var s in secrets)
                Console.WriteLine(String.Concat("  ", s.Name, " (fingerprint ", s.Fingerprint, s.IsSealed ? ", sealed)" : ")"));
        }

        /// <summary>
        /// Back up the machine key and all data protection secrets of all applications to a new zip file.
        /// </summary>
        /// <param name="zip">The zip file name (must not exist)</param>
        /// <param name="password">The password, null to let the user type it (twice)</param>
        /// <param name="preview">If true, only show what would be backed up (nothing is written, no password is needed)</param>
        /// <returns>The exit code</returns>
        public static int Backup(String zip, String password, bool preview)
        {
            zip = Path.GetFullPath(zip);
            if (File.Exists(zip))
                return Fail(ExitInvalidArguments, "The file " + zip.ToQuoted() + " already exists, will not overwrite it!");
            Console.WriteLine("TPM: " + PlatformTools.DescribeTpm());
            Console.WriteLine("Reading the data protection secrets of all applications..");
            var secrets = MachineSecretsBackup.CollectSecrets(out var errors);
            try
            {
                var keyExists = MachineSecretsBackup.MachineKeyExists;
                Console.WriteLine(keyExists ? ("Machine key: " + MachineSecretsBackup.MachineKeyFile.ToQuoted()) : "Machine key: none exists, a new one will be created");
                Console.WriteLine(secrets.Count + " data protection secret(s):");
                ListSecrets(secrets);
                foreach (var e in errors)
                    WriteColor(ConsoleColor.Red, "  Can't be read (not backed up): " + e);
                if (preview)
                {
                    WriteColor(ConsoleColor.Magenta, "Preview: the machine key and the secrets above would be written to " + zip.ToQuoted() + ", nothing was done.");
                    return ExitSuccess;
                }
                if (password == null)
                {
                    password = ReadNewPassword();
                    if (password == null)
                        return Fail(ExitCancelled, "Cancelled, nothing done.");
                }
                else if (!CheckPassword(password))
                    return ExitInvalidArguments;
                var key = MachineSecretsBackup.ExportMachineKey();
                try
                {
                    Console.WriteLine("The machine key is protected by: " + PlatformTools.MachineKeyMethod);
                    Console.WriteLine("Deriving the zip key (" + MachineSecretsBackup.KdfIterations + " PBKDF2-SHA256 iterations), writing and verifying..");
                    var data = MachineSecretsBackup.CreateBackup(password, key, secrets);
                    MachineSecretsBackup.WriteNewFile(zip, data);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
                WriteColor(ConsoleColor.Green, "The machine key and " + secrets.Count + " data protection secret(s) were backed up to " + zip.ToQuoted() + ".");
                if (errors.Count > 0)
                    WriteColor(ConsoleColor.Red, errors.Count + " secret(s) couldn't be read and are NOT in the backup.");
                WriteColor(ConsoleColor.Yellow, "Store the backup and the password separately and securely, anyone with both can decrypt all data protected by these secrets!");
                return errors.Count > 0 ? ExitGenericError : ExitSuccess;
            }
            finally
            {
                foreach (var s in secrets)
                    CryptographicOperations.ZeroMemory(s.Value);
            }
        }

        /// <summary>
        /// Restore the machine key and the data protection secrets from a backup: a preview of exactly what will change is always shown first,
        /// then the user must type a random code (and confirm replacing a different machine key or conflicting secrets).
        /// </summary>
        /// <param name="zip">The zip file name</param>
        /// <param name="password">The password, null to let the user type it</param>
        /// <param name="preview">If true, only show the preview</param>
        /// <returns>The exit code</returns>
        public static int Restore(String zip, String password, bool preview)
        {
            zip = Path.GetFullPath(zip);
            if (!File.Exists(zip))
                return Fail(ExitInvalidArguments, "The file " + zip.ToQuoted() + " doesn't exist!");
            Console.WriteLine("TPM: " + PlatformTools.DescribeTpm());
            if (password == null)
            {
                password = InteractiveGuard.ReadPassword("Backup password: ");
                if (password == null)
                    return Fail(ExitCancelled, "Cancelled, nothing done.");
            }
            Console.WriteLine("Reading the backup (" + MachineSecretsBackup.KdfIterations + " PBKDF2-SHA256 iterations)..");
            MachineSecretsBackup.Contents backup;
            try
            {
                backup = MachineSecretsBackup.ReadBackup(File.ReadAllBytes(zip), password);
            }
            catch (Exception ex)
            {
                return Fail(ExitGenericError, "Failed to read the backup: " + ex.Message);
            }
            using (backup)
            {
                Console.WriteLine("Comparing with the current machine key and secrets..");
                var plan = MachineSecretsBackup.PlanRestore(backup);
                ShowPlan(plan);
                if (preview)
                {
                    WriteColor(ConsoleColor.Magenta, "Preview only, nothing was done.");
                    return ExitSuccess;
                }
                if (!plan.HasChanges && !plan.HasConflicts)
                {
                    WriteColor(ConsoleColor.Green, "Nothing to do.");
                    return ExitSuccess;
                }
                if (!InteractiveGuard.Challenge("restore the machine key and the data protection secrets as listed above"))
                    return Fail(ExitCancelled, "Wrong code or cancelled, nothing done.");
                if (plan.MachineKey == MachineSecretsBackup.MachineKeyAction.Replace)
                {
                    WriteColor(ConsoleColor.Red, "WARNING: A different (working) machine key is replaced! Sealed secrets in the key value stores are re-sealed, but other sealed data (ex: the sealed files listed above) can't be read afterwards.");
                    if (!InteractiveGuard.ConfirmYes("Replace the current machine key?"))
                        return Fail(ExitCancelled, "Cancelled, nothing done.");
                }
                var replaceConflicts = false;
                if (plan.HasConflicts)
                {
                    WriteColor(ConsoleColor.Red, "WARNING: Replacing the conflicting secrets makes the data protected by the current secrets unreadable!");
                    replaceConflicts = InteractiveGuard.ConfirmYes("Replace the " + plan.Secrets.Count(x => x.Action == MachineSecretsBackup.SecretAction.Conflict) + " conflicting secret(s) with the ones from the backup (anything else keeps them)?");
                    Console.WriteLine(replaceConflicts ? "The conflicting secrets will be replaced." : "The conflicting secrets are kept.");
                }
                try
                {
                    MachineSecretsBackup.ApplyRestore(plan, replaceConflicts, x => WriteColor(ConsoleColor.Green, "  " + x));
                }
                catch (Exception ex)
                {
                    return Fail(ExitGenericError, "The restore failed: " + ex.Message);
                }
                WriteColor(ConsoleColor.Green, "The restore completed.");
                WriteColor(ConsoleColor.Yellow, "Restart any running services that use the machine key or the restored secrets.");
                return ExitSuccess;
            }
        }

        /// <summary>
        /// Write a restore plan to the console
        /// </summary>
        /// <param name="plan">The plan</param>
        public static void ShowPlan(MachineSecretsBackup.RestorePlan plan)
        {
            Console.WriteLine();
            WriteColor(ConsoleColor.Cyan, "Restore preview:");
            switch (plan.MachineKey)
            {
                case MachineSecretsBackup.MachineKeyAction.Same:
                    Console.WriteLine("  Machine key: identical, unchanged.");
                    break;
                case MachineSecretsBackup.MachineKeyAction.Install:
                    WriteColor(ConsoleColor.Green, "  Machine key: none exists, the key from the backup is installed.");
                    break;
                case MachineSecretsBackup.MachineKeyAction.ReplaceUnreadable:
                    WriteColor(ConsoleColor.Yellow, "  Machine key: the current key can't be read (" + plan.MachineKeyError + "), it's replaced (the old key file is kept).");
                    break;
                default:
                    WriteColor(ConsoleColor.Red, "  Machine key: a DIFFERENT working key exists, it's replaced (the old key file is kept), requires confirmation.");
                    break;
            }
            if (!plan.Backup.HasSecrets)
                WriteColor(ConsoleColor.Yellow, "  The backup only contains the machine key (no data protection secrets).");
            foreach (var x in plan.Secrets)
            {
                var fp = x.BackupValue != null ? new DataProtection(x.BackupValue).Fingerprint : null;
                var cfp = x.CurrentValue != null ? new DataProtection(x.CurrentValue).Fingerprint : null;
                switch (x.Action)
                {
                    case MachineSecretsBackup.SecretAction.Same:
                        Console.WriteLine(String.Concat("  ", x.Name, ": identical (fingerprint ", fp, "), unchanged."));
                        break;
                    case MachineSecretsBackup.SecretAction.Add:
                        WriteColor(ConsoleColor.Green, String.Concat("  ", x.Name, ": missing, added (fingerprint ", fp, ")", x.NewApplication ? ", the application folder is created." : "."));
                        break;
                    case MachineSecretsBackup.SecretAction.Reseal:
                        WriteColor(ConsoleColor.Green, String.Concat("  ", x.Name, ": kept (fingerprint ", cfp ?? fp, "), re-sealed with the new machine key."));
                        break;
                    case MachineSecretsBackup.SecretAction.Lost:
                        WriteColor(ConsoleColor.Red, String.Concat("  ", x.Name, ": can't be read (", x.CurrentError, ") and isn't in the backup, it stays unreadable."));
                        break;
                    default:
                        WriteColor(ConsoleColor.Red, String.Concat("  ", x.Name, ": CONFLICT, the current secret ", cfp != null ? ("(fingerprint " + cfp + ")") : ("can't be read (" + x.CurrentError + ")"), " differs from the backup (fingerprint ", fp, "), only replaced if confirmed."));
                        break;
                }
            }
            if (plan.SealedFiles.Count > 0)
            {
                WriteColor(ConsoleColor.Yellow, "  Files with sealed values (they can only be read with the current machine key, unseal them first if the key is replaced):");
                foreach (var f in plan.SealedFiles)
                    WriteColor(ConsoleColor.Yellow, "    " + f);
            }
            foreach (var w in plan.Warnings)
                WriteColor(ConsoleColor.Yellow, "  " + w);
            Console.WriteLine();
        }
    }
}
