using System;
using System.IO;
using SysWeaver.Auth;

namespace SysWeaver.OsServices
{
    /*
        The "seal", "unseal", "backup_tpm" and "restore_tpm" verbs.

        seal [file | base64]:       Seal (machine bound encryption, see PlatformTools.Encrypt) the key / password in a credentials file, or a Base64 encoded blob.
                                    Can be automated, elevates (UAC / sudo) only if the machine key can't be accessed.
        unseal [file | base64]:     The opposite.
        backup_tpm [zip] [pwd]:     Write the machine key and the data protection secrets of all applications on this computer to a password protected zip file.
        restore_tpm [zip] [pwd]:    Restore the machine key and the data protection secrets from a backup (a preview of the changes is shown first).

        All but "seal" always run elevated and are protected by the InteractiveGuard (must be run by a human from an interactive console, a random code must be typed).
        The backup format and the flows are in SysWeaver.Auth.MachineSecretsBackup / MachineSecretsBackupConsole (shared with the SwBackupSecrets tool).
    */

    public static partial class ServiceHost
    {
        static PasswordPolicy BackupPasswordPolicy => MachineSecretsBackup.PasswordPolicy;

        static void WriteColor(ConsoleColor color, String text)
        {
            ConsoleTools.ForegroundColor = color;
            Console.WriteLine(text);
            ConsoleTools.ResetColor();
        }

        static int Fail(int exitCode, String text)
        {
            WriteColor(ConsoleColor.Red, text);
            ConsoleTools.SetProgress(ConsoleProgressDisplays.Error, 100);
            return exitCode;
        }

        /// <summary>
        /// Run one of the secret verbs
        /// </summary>
        static int RunSecretVerb(ServiceVerbs verb, ServiceParams p, IServiceHost sm, String[] args)
        {
            var quiet = (verb == ServiceVerbs.Seal) && Console.IsOutputRedirected;
            if (!quiet)
            {
                Header(p, sm);
                Console.WriteLine();
            }
            int c;
            try
            {
                c = RunSecretVerbInternal(verb, sm, args, quiet);
            }
            catch (Exception ex)
            {
                WriteError("Failed to run " + verb, ex);
                c = Fail(ServiceResponseHelper.ExitGenericError, "Failed: " + ex.Message);
            }
            if (c == ServiceResponseHelper.ExitSuccess)
                ConsoleTools.SetProgress(ConsoleProgressDisplays.Disabled, 0);
            //  An elevated process (UAC) has it's own console window that closes on exit
            if (InteractiveGuard.OwnsConsole)
            {
                Console.WriteLine();
                Console.Write("Press any key to close..");
                Console.ReadKey(true);
                Console.WriteLine();
            }
            return c;
        }

        static int RunElevatedSecretVerb(IServiceHost sm, ServiceVerbs verb)
        {
            Console.WriteLine("Running elevated..");
            int c;
            try
            {
                c = ToElevatedExitCode(sm.RunElevated(EnvInfo.CommandLine, true, false));
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return Fail(ServiceResponseHelper.ExitGenericError, "Failed to run elevated: " + ex.Message);
            }
            if (c == ServiceResponseHelper.ExitSuccess)
                WriteColor(ConsoleColor.Green, "The elevated " + verb.ToString().FastToLower() + " completed successfully.");
            else
                WriteColor(ConsoleColor.Red, "The elevated " + verb.ToString().FastToLower() + " failed with exit code " + c + ".");
            return c;
        }

        static bool CheckBackupPassword(String password) => MachineSecretsBackupConsole.CheckPassword(password);

        static int RunSecretVerbInternal(ServiceVerbs verb, IServiceHost sm, String[] args, bool quiet)
        {
            //  Validate arguments (before elevation)
            String file = null;
            Byte[] blob = null;
            String zip = null;
            String password = null;
            switch (verb)
            {
                case ServiceVerbs.Seal:
                case ServiceVerbs.Unseal:
                    {
                        var input = args[2];
                        if (File.Exists(input))
                        {
                            file = Path.GetFullPath(input);
                            break;
                        }
                        try
                        {
                            blob = Convert.FromBase64String(input.Trim());
                        }
                        catch
                        {
                        }
                        if ((blob == null) || (blob.Length <= 0))
                            return Fail(ServiceResponseHelper.ExitInvalidArguments, "The input " + input.ToQuoted() + " is neither an existing file nor valid Base64 data!");
                    }
                    break;
                case ServiceVerbs.BackupTpm:
                    zip = Path.GetFullPath(args[2]);
                    password = args[3];
                    if (File.Exists(zip))
                        return Fail(ServiceResponseHelper.ExitInvalidArguments, "The file " + zip.ToQuoted() + " already exists, will not overwrite it!");
                    if (!CheckBackupPassword(password))
                        return ServiceResponseHelper.ExitInvalidArguments;
                    break;
                case ServiceVerbs.RestoreTpm:
                    zip = Path.GetFullPath(args[2]);
                    password = args[3];
                    if (!File.Exists(zip))
                        return Fail(ServiceResponseHelper.ExitInvalidArguments, "The file " + zip.ToQuoted() + " doesn't exist!");
                    if (!CheckBackupPassword(password))
                        return ServiceResponseHelper.ExitInvalidArguments;
                    break;
                default:
                    throw new NotImplementedException();
            }

            //  Seal can be automated, elevate only if needed
            if (verb == ServiceVerbs.Seal)
            {
                try
                {
                    return file == null ? SealBlob(blob, true, quiet) : SealFile(file, true, quiet);
                }
                catch (Exception ex) when (!sm.IsElevated)
                {
                    if (!quiet)
                        WriteColor(ConsoleColor.Yellow, "Failed to seal without elevation (" + ex.Message + ")");
                    return RunElevatedSecretVerb(sm, verb);
                }
            }

            //  The rest must be elevated
            if (!sm.IsElevated)
                return RunElevatedSecretVerb(sm, verb);

            //  ..and run by a human
            var reason = InteractiveGuard.Check();
            if (reason != null)
            {
                WriteError("Refused to run " + verb + ": " + reason);
                return Fail(ServiceResponseHelper.ExitNotSupported, "Refusing to run, this command must be run by a human from an interactive console: " + reason);
            }
            //  Restore shows a preview of the changes first, then asks for the code
            if (verb == ServiceVerbs.RestoreTpm)
                return ToVerbExitCode(MachineSecretsBackupConsole.Restore(zip, password, false));
            var what = verb switch
            {
                ServiceVerbs.Unseal => file == null ? "unseal data and display it" : "unseal the credentials in " + file.ToQuoted(),
                ServiceVerbs.BackupTpm => "export the machine key and the data protection secrets of all applications to " + zip.ToQuoted(),
                _ => verb.ToString(),
            };
            if (!InteractiveGuard.Challenge(what))
            {
                WriteError("Wrong confirmation code for " + verb);
                return Fail(ServiceResponseHelper.ExitGenericError, "Wrong code or cancelled, nothing done.");
            }
            Console.WriteLine();
            return verb switch
            {
                ServiceVerbs.Unseal => file == null ? SealBlob(blob, false, false) : SealFile(file, false, false),
                ServiceVerbs.BackupTpm => ToVerbExitCode(MachineSecretsBackupConsole.Backup(zip, password, false)),
                _ => throw new NotImplementedException(),
            };
        }

        /// <summary>
        /// Map an exit code of MachineSecretsBackupConsole to a service host exit code
        /// </summary>
        static int ToVerbExitCode(int c) => c switch
        {
            MachineSecretsBackupConsole.ExitSuccess => ServiceResponseHelper.ExitSuccess,
            MachineSecretsBackupConsole.ExitInvalidArguments => ServiceResponseHelper.ExitInvalidArguments,
            _ => ServiceResponseHelper.ExitGenericError,
        };

        #region Seal / Unseal

        static int SealBlob(Byte[] data, bool seal, bool quiet)
        {
            var r = seal ? PlatformTools.Encrypt(data) : PlatformTools.Decrypt(data);
            var s = Convert.ToBase64String(r.Span);
            if (quiet)
            {
                Console.WriteLine(s);
                return ServiceResponseHelper.ExitSuccess;
            }
            Console.WriteLine(seal ? "Sealed data (Base64):" : "Unsealed data (Base64):");
            WriteColor(ConsoleColor.White, s);
            return ServiceResponseHelper.ExitSuccess;
        }

        static int SealFile(String file, bool seal, bool quiet)
        {
            var r = CredentialFileSealer.Process(file, seal, false);
            if (r.Format == CredentialFileFormat.Unknown)
                return Fail(ServiceResponseHelper.ExitInvalidArguments, "The file " + file.ToQuoted() + " is not a known credentials file format: " + r.Reason);
            int failed = 0;
            foreach (var x in r.Items)
            {
                var what = String.Concat(x.User == null ? "The key" : ("The " + (x.Type == CredentialValueType.Verifier ? "password verifier" : "password") + " of " + x.User.ToQuoted()), " (line ", x.LineNumber.ToString(), ")");
                switch (x.Result)
                {
                    case CredentialSealResult.Sealed:
                    case CredentialSealResult.Unsealed:
                        if (!quiet)
                            WriteColor(ConsoleColor.Green, what + " was " + (seal ? "sealed" : "unsealed") + ".");
                        break;
                    case CredentialSealResult.AlreadySealed:
                    case CredentialSealResult.NotSealed:
                        if (!quiet)
                            Console.WriteLine(what + " is already " + (seal ? "sealed" : "unsealed") + ", nothing to do.");
                        break;
                    case CredentialSealResult.LegacyHash:
                        if (!quiet)
                            WriteColor(ConsoleColor.Yellow, what + " is a legacy password hash (no longer valid), ignored.");
                        break;
                    case CredentialSealResult.Verifier:
                        if (!quiet)
                            Console.WriteLine(what + " is not sealed (a verifier isn't a secret).");
                        break;
                    default:
                        ++failed;
                        WriteColor(ConsoleColor.Red, what + " failed: " + x.Error);
                        break;
                }
            }
            if (failed > 0)
                return Fail(ServiceResponseHelper.ExitGenericError, "The file " + file.ToQuoted() + " was not changed.");
            if (!quiet)
                WriteColor(ConsoleColor.Green, r.Written ? ("Updated " + file.ToQuoted() + ".") : ("Nothing to do in " + file.ToQuoted() + "."));
            return ServiceResponseHelper.ExitSuccess;
        }

        #endregion//Seal / Unseal


    }
}
