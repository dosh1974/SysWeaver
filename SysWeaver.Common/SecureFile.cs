using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

#pragma warning disable CA1416 // Windows only code is guarded by OperatingSystem.IsWindows()

namespace SysWeaver
{
    /// <summary>
    /// Helpers for files that only administrators may read or change (ex: the machine key file).
    /// </summary>
    public static class SecureFile
    {
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        static extern int chown(String path, uint owner, uint group);

        /// <summary>
        /// Restrict a directory (and what is created in it) to administrators: on Windows SYSTEM and Administrators get full control (inherited by the content),
        /// nothing is inherited from the parent and the owner is set to Administrators; on Unix the owner is set to root (when running as root) and the mode to 0700.
        /// Must be called by an elevated process.
        /// </summary>
        /// <param name="directory">The directory</param>
        /// <exception cref="UnauthorizedAccessException">Not allowed to change the access rules or the owner</exception>
        public static void RestrictDirectoryToAdministrators(String directory)
        {
            if (!OperatingSystem.IsWindows())
            {
                if (Environment.IsPrivilegedProcess && (chown(directory, 0, 0) != 0))
                    throw new UnauthorizedAccessException("Failed to change the owner of \"" + directory + "\" to root");
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return;
            }
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            sec.SetOwner(admins);
            new DirectoryInfo(directory).SetAccessControl(sec);
        }

        /// <summary>
        /// Check if a directory is restricted to administrators (see <see cref="RestrictDirectoryToAdministrators(string)"/>): owned by Administrators or SYSTEM (root on Unix)
        /// and no access for anyone else.
        /// </summary>
        /// <param name="directory">The directory</param>
        /// <returns>True if restricted</returns>
        public static bool IsDirectoryRestrictedToAdministrators(String directory)
        {
            if (!OperatingSystem.IsWindows())
                return (File.GetUnixFileMode(directory) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var sec = new DirectoryInfo(directory).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var owner = sec.GetOwner(typeof(SecurityIdentifier));
            if (!admins.Equals(owner) && !system.Equals(owner))
                return false;
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow)
                    continue;
                var id = (SecurityIdentifier)r.IdentityReference;
                if (!id.Equals(admins) && !id.Equals(system))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Create a directory that only administrators can access (see <see cref="RestrictDirectoryToAdministrators(string)"/>), or secure an existing one:
        /// if an existing directory isn't restricted (ex: created by another user first), it and all of it's content is restricted (and owned by Administrators / root).
        /// Must be called by an elevated process.
        /// </summary>
        /// <param name="directory">The directory</param>
        /// <exception cref="UnauthorizedAccessException">Not an elevated process, or the access rules couldn't be changed</exception>
        public static void EnsureAdministratorDirectory(String directory)
        {
            if (!Environment.IsPrivilegedProcess)
                throw new UnauthorizedAccessException("The folder \"" + directory + "\" is only accessible to administrators, run elevated (as administrator, SYSTEM or root)");
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                RestrictDirectoryToAdministrators(directory);
                return;
            }
            if (IsDirectoryRestrictedToAdministrators(directory))
                return;
            //  Not created by us (or changed), secure everything in it
            RestrictDirectoryToAdministrators(directory);
            foreach (var d in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
                RestrictDirectoryToAdministrators(d);
            foreach (var f in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                RestrictToAdministrators(f);
        }
        /// <summary>
        /// Restrict a file to administrators: on Windows SYSTEM and Administrators get full control, nothing is inherited and the owner is set to Administrators (if allowed);
        /// on Unix the mode is set to 0600 (read / write for the owner only).
        /// </summary>
        /// <param name="fileName">The file</param>
        /// <exception cref="UnauthorizedAccessException">Not allowed to change the access rules</exception>
        public static void RestrictToAdministrators(String fileName)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fileName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return;
            }
            var fi = new FileInfo(fileName);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            FileSecurity make()
            {
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(true, false);
                sec.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
                return sec;
            }
            var s = make();
            try
            {
                s.SetOwner(admins);
                fi.SetAccessControl(s);
            }
            catch (Exception ex) when ((ex is InvalidOperationException) || (ex is UnauthorizedAccessException) || (ex is PrivilegeNotHeldException))
            {
                //  Not allowed to set the owner, set the access rules only
                fi.SetAccessControl(make());
            }
        }

        /// <summary>
        /// Check if a file is restricted to administrators (see <see cref="RestrictToAdministrators(string)"/>): on Windows no access rule for anyone but SYSTEM and Administrators,
        /// on Unix no access for the group or others.
        /// </summary>
        /// <param name="fileName">The file</param>
        /// <returns>True if restricted</returns>
        public static bool IsRestrictedToAdministrators(String fileName)
        {
            if (!OperatingSystem.IsWindows())
                return (File.GetUnixFileMode(fileName) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var rules = new FileInfo(fileName).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule r in rules)
            {
                if (r.AccessControlType != AccessControlType.Allow)
                    continue;
                var id = (SecurityIdentifier)r.IdentityReference;
                if (!id.Equals(admins) && !id.Equals(system))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Restrict a file to administrators if it isn't, ignoring failures (ex: not elevated).
        /// </summary>
        /// <param name="fileName">The file</param>
        /// <returns>True if the file is restricted (now or already)</returns>
        public static bool TryRestrictToAdministrators(String fileName)
        {
            try
            {
                if (IsRestrictedToAdministrators(fileName))
                    return true;
                RestrictToAdministrators(fileName);
                return IsRestrictedToAdministrators(fileName);
            }
            catch
            {
                return false;
            }
        }
    }
}
