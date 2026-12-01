using System;
using System.IO;
using System.Security.AccessControl;

namespace SysWeaver
{
    /// <summary>
    /// Robust (crash safe) file replacement.
    /// </summary>
    public static class AtomicFile
    {
        /// <summary>
        /// Replace (or create) a file robustly:
        /// 1. The new content is written to a temp file "[file].[random].new" (flushed to disc), with the permissions of the existing file (mode bits on Unix, the DACL on Windows).
        /// 2. The existing file is copied to a temp file "[file].[random].bak" (or to <paramref name="keepBackupAs"/>).
        /// 3. The new temp file is renamed to the file (atomic on the same volume).
        /// 4. The backup temp file is deleted (unless <paramref name="keepBackupAs"/> is specified).
        /// If the process dies half-way the original file is either untouched or available as a backup file.
        /// </summary>
        /// <param name="fileName">The file to replace</param>
        /// <param name="data">The new content</param>
        /// <param name="keepBackupAs">If not null, the original file is copied to this file and kept</param>
        /// <param name="newUnixMode">The Unix mode to use if the file doesn't exist (ignored on Windows), null to use the default (umask)</param>
        public static void Replace(String fileName, ReadOnlySpan<Byte> data, String keepBackupAs = null, UnixFileMode? newUnixMode = null)
        {
            fileName = Path.GetFullPath(fileName);
            var exists = File.Exists(fileName);
            var rnd = Guid.NewGuid().ToString("N").Substring(0, 12);
            var newFile = String.Concat(fileName, ".", rnd, ".new");
            var bakFile = keepBackupAs ?? String.Concat(fileName, ".", rnd, ".bak");
            try
            {
                var opt = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                {
                    var mode = exists ? File.GetUnixFileMode(fileName) : newUnixMode;
                    if (mode != null)
                        opt.UnixCreateMode = mode.Value;
                }
                using (var fs = new FileStream(newFile, opt))
                {
                    fs.Write(data);
                    fs.Flush(true);
                }
                if (exists)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        try
                        {
                            var acl = new FileInfo(fileName).GetAccessControl(AccessControlSections.Access);
                            new FileInfo(newFile).SetAccessControl(acl);
                        }
                        catch
                        {
                            //  Best effort
                        }
                    }
                    File.Copy(fileName, bakFile, keepBackupAs == null);
                }
                File.Move(newFile, fileName, true);
                if ((keepBackupAs == null) && exists)
                    File.Delete(bakFile);
            }
            finally
            {
                try
                {
                    if (File.Exists(newFile))
                        File.Delete(newFile);
                }
                catch
                {
                }
            }
        }

    }
}
