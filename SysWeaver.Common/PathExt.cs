using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Path validation and manipulation, and file system operations that retries on failure (the Try* and Ensure* methods never throws, they return the exception instead)
    /// </summary>
    public static class PathExt
    {

        /// <summary>
        /// Remove the extension from a path.
        /// Example: "C:\Windows\Temp\Data.dll" to "C:\Windows\Temp\Data"
        /// Example: "C:\Windows\Temp\NoExt" to "C:\Windows\Temp\NoExt"
        /// </summary>
        /// <param name="path">A path with an extension.
        /// Example: "C:\Windows\Temp\Data.dll" to "C:\Windows\Temp\Data"
        /// Example: "C:\Windows\Temp\NoExt" to "C:\Windows\Temp\NoExt"
        /// </param>
        /// <returns>The path without an extension or the original path (same instance) if non exist.
        /// Example: "C:\Windows\Temp\Data.dll" to "C:\Windows\Temp\Data"
        /// Example: "C:\Windows\Temp\NoExt" to "C:\Windows\Temp\NoExt"
        /// </returns>
        /// <remarks>
        /// Only the last '.' is removed (along with everything after it), so "a.tar.gz" becomes "a.tar".
        /// A '.' in a directory name (followed by a '/' or '\') is not considered to be an extension, both '/' and '\' are treated as separators on all platforms.
        /// A file name starting with a '.' (ex: ".gitignore") is treated as an extension, so the file name part becomes empty.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null (debug builds only; release builds throw a <see cref="NullReferenceException"/>).</exception>
        public static String StripExtension(String path)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(path);
#endif//DEBUG
            var e = path.LastIndexOf('.');
            if (e < 0)
                return path;
            // A '.' in a directory name is not an extension
            if (path.AsSpan(e + 1).IndexOfAny('/', '\\') >= 0)
                return path;
            return path.Substring(0, e);
        }

        /// <summary>
        /// Make a path relative to the executables path if it's not already rooted
        /// </summary>
        /// <param name="path">A relative or rooted path</param>
        /// <returns>A rooted path (a rooted input is returned as is, without any normalization)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> contains invalid characters (ex: '\0').</exception>
        public static String RootExecutable(string path)
        {
            if (Path.IsPathRooted(path))
                return path;
            return Path.GetFullPath(Path.Combine(EnvInfo.ExecutableDir, path));
        }

        /// <summary>
        /// Make a path relative to the current path if it's not already rooted
        /// </summary>
        /// <param name="path">A relative or rooted path</param>
        /// <returns>A rooted path (a rooted input is returned as is, without any normalization).
        /// The path is resolved by <see cref="Path.GetFullPath(string)"/>, so only the directory separators of the OS are used: on Linux "a\b.txt" is a single file name.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> contains invalid characters (ex: '\0').</exception>
        public static String RootCurrent(string path)
        {
            if (Path.IsPathRooted(path))
                return path;
            return Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, path));
        }



        static readonly SearchValues<Char> InvalidFilenameChars = SearchValues.Create(GetInvalidFilenameChars().ToArray());
        static readonly SearchValues<Char> InvalidFolderPathChars = SearchValues.Create(GetInvalidFolderPathChars().ToArray());

        static readonly SearchValues<Char> InvalidFilenameCharsUnique = SearchValues.Create(GetInvalidFilenameChars("+").ToArray());


        static HashSet<Char> GetInvalidFilenameChars(String extra = null)
        {
            var t = new HashSet<char>(Path.GetInvalidFileNameChars())
            {
                Path.VolumeSeparatorChar,
                Path.PathSeparator,
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar
            };
            foreach (var x in Path.GetInvalidPathChars())
                t.Add(x);
            if (extra != null)
                foreach (var x in extra)
                    t.Add(x);
            return t;
        }

        static HashSet<Char> GetInvalidFolderPathChars()
        {
            var t = new HashSet<char>(Path.GetInvalidPathChars());
            t.Add(Path.PathSeparator);
            return t;
        }

        static void SetSafeFilename(Span<Char> d, (String Text, int First) state)
        {
            state.Text.AsSpan().CopyTo(d);
            // The first invalid char is known, replace it and search for the next one
            var t = d.Slice(state.First);
            var inv = InvalidFilenameChars;
            for (; ; )
            {
                t[0] = '_';
                t = t.Slice(1);
                var i = t.IndexOfAny(inv);
                if (i < 0)
                    return;
                t = t.Slice(i);
            }
        }


        static void SetSafeUniqueFilename(Span<Char> d, String org)
        {
            // The first invalid char is known, replace it and search for the next one
            var inv = InvalidFilenameCharsUnique;
            var s = org.AsSpan();
            var l = s.Length;
            int di = 0;
            for (int si = 0; si < l; ++ si)
            {
                var c = s[si];
                if (inv.Contains(c))
                {
                    d[di] = '+';
                    ++di;
                    d.WriteHex((ushort)c, di);
                    di += 4;
                }else
                {
                    d[di] = c;
                    ++di;
                }
            }
        }
        

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool InternalIsValidFilename(ReadOnlySpan<Char> filename)
            => filename.IndexOfAny(InvalidFilenameChars) < 0;

        static bool InternalIsValidFolderPath(ReadOnlySpan<Char> dirPath)
        {
            if (dirPath.IndexOfAny(InvalidFolderPathChars) >= 0)
                return false;
            // At most one volume separator
            var ci = dirPath.IndexOf(':');
            if (ci >= 0 && dirPath.Slice(ci + 1).IndexOf(':') >= 0)
                return false;
            // No consecutive separators (except at the start, ex: "\\server\share")
            var ds = Path.DirectorySeparatorChar;
            var ads = Path.AltDirectorySeparatorChar;
            var l = dirPath.Length;
            int o = 0;
            for (; ; )
            {
                var i = dirPath.Slice(o).IndexOfAny(ds, ads);
                if (i < 0)
                    return true;
                var n = o + i + 1;
                if (n >= l)
                    return true;
                var c = dirPath[n];
                if ((c == ds || c == ads) && (n != 1))
                    return false;
                o = n;
            }
        }


        /// <summary>
        /// Check if a filename without a path is valid, ex: "Filename.txt".
        /// </summary>
        /// <param name="filename">The filename to test</param>
        /// <returns>True if valid (no invalid file name or path chars, and no volume, path or directory separators), only way to make sure is to actuallty try to use it though.
        /// An empty string is considered valid.</returns>
        /// <remarks>
        /// The rules of the OS that the process runs on are used (<see cref="Path.GetInvalidFileNameChars"/>, <see cref="Path.GetInvalidPathChars"/> and the separators of <see cref="Path"/>):
        /// on Windows the control chars (0-31), '"', '&lt;', '&gt;', '|', '*', '?', ':', ';', '\' and '/' are invalid,
        /// on Linux (and other Unix platforms) only '\0', '/' and ':' (the path separator) are invalid, so ex: "a\b", "a*b" or "a|b" are valid file names there.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        public static bool IsValidFilename(String filename)
        {
            ArgumentNullException.ThrowIfNull(filename);
            return InternalIsValidFilename(filename);
        }

        /// <summary>
        /// Check if a folder with a path is valid, ex: "C:\Windows\System32".
        /// </summary>
        /// <param name="dirPath">The path to the directory to test</param>
        /// <returns>True if valid, only way to make sure is to actuallty try to use it though.
        /// Invalid paths contains invalid path chars, a path separator (';' on Windows), more than one ':' or two consecutive directory separators (except at the start, to allow UNC paths).
        /// An empty string is considered valid.</returns>
        /// <remarks>
        /// The rules of the OS that the process runs on are used: on Windows the invalid chars are '|', '\0', the control chars and ';', and both '\' and '/' are directory separators.
        /// On Linux (and other Unix platforms) the invalid chars are '\0' and ':' (the path separator, so a Windows path like "C:\Windows" is invalid) and only '/' is a directory separator ('\' is a valid file name char).
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="dirPath"/> is null.</exception>
        public static bool IsValidFolderPath(String dirPath)
        {
            ArgumentNullException.ThrowIfNull(dirPath);
            return InternalIsValidFolderPath(dirPath);
        }

        /// <summary>
        /// Check if a file with a path is valid, ex: "C:\Windows\System32\Filename.txt".
        /// </summary>
        /// <param name="fullPath">The path to the file to test</param>
        /// <returns>True if valid, only way to make sure is to actuallty try to use it though.
        /// The part after the last volume or directory separator must be a valid file name (see <see cref="IsValidFilename(string)"/>) and the part before it must be a valid folder path (see <see cref="IsValidFolderPath(string)"/>).
        /// The rules (separators and invalid chars) of the OS that the process runs on are used, on Linux a Windows path like "C:\Filename.txt" is invalid (':') and "a\b.txt" is a valid file name.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="fullPath"/> is null.</exception>
        public static bool IsValidFilePath(String fullPath)
        {
            ArgumentNullException.ThrowIfNull(fullPath);
            var s = fullPath.AsSpan();
            var li = s.LastIndexOfAny(Path.VolumeSeparatorChar, Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + 1;
            if (!InternalIsValidFilename(s.Slice(li)))
                return false;
            return InternalIsValidFolderPath(s.Slice(0, li));
        }


        /// <summary>
        /// Replaces all bad filename chars in the input string with '_'
        /// </summary>
        /// <param name="s">The string to make into a safe filename, can be null or empty</param>
        /// <returns>A string of the same length as the input where every char that is invalid in a file name (see <see cref="IsValidFilename(string)"/>) is replaced with a '_'.
        /// If no chars needs to be replaced (or if the input is null or empty) the input instance is returned.
        /// The rules of the OS that the process runs on are used: on Linux only '\0', '/' and ':' are replaced (ex: "a\b*c" is kept as is), so the result may not be a valid file name on Windows.</returns>
        public static String SafeFilename(String s)
        {
            if (String.IsNullOrEmpty(s))
                return s;
            var i = s.AsSpan().IndexOfAny(InvalidFilenameChars);
            if (i < 0)
                return s;
            return String.Create(s.Length, (s, i), SetSafeFilename);
        }

        /// <summary>
        /// Replaces all bad filename chars with a sequence that makes it unique. 
        /// "+" in the source is considered invalid.
        /// All invalid chars are replaced with "+xxxx" where xxxx is the hexadecimal char code, so different strings always give different names.
        /// </summary>
        /// <param name="s">The string to make into a safe filename, can be null or empty</param>
        /// <returns>A string where every '+' and every char that is invalid in a file name (see <see cref="IsValidFilename(string)"/>) is replaced with "+xxxx" (4 chars longer for each).
        /// If no chars needs to be replaced (or if the input is null or empty) the input instance is returned.
        /// The rules of the OS that the process runs on are used: on Linux only '\0', '/' and ':' are replaced (ex: "a\b*c" is kept as is), so the result may not be a valid file name on Windows.</returns>
        public static String SafeUniqueFilename(String s)
        {
            if (String.IsNullOrEmpty(s))
                return s;
            var i = s.AsSpan().CountAny(InvalidFilenameCharsUnique);
            if (i <= 0)
                return s;
            return String.Create(s.Length + i * 4, s, SetSafeUniqueFilename);
        }


        /// <summary>
        /// Validate that the path doesn't contain ".", ".." or any invalid chars, including volume separator
        /// </summary>
        /// <param name="s">A relative path, using <see cref="Path.DirectorySeparatorChar"/> as the separator, ex: "Sub\Folder\File.txt" (Windows) or "Sub/Folder/File.txt" (Linux)</param>
        /// <returns>True if every part (separated by <see cref="Path.DirectorySeparatorChar"/>) is a non-empty valid file name (see <see cref="IsValidFilename(string)"/>) that isn't "." or "..".
        /// An empty string, a leading or trailing separator or two consecutive separators makes the path invalid.
        /// The alternative separator ('/' on Windows) is not a separator, it's an invalid file name char on Windows. On Linux '\' is a valid file name char, so ex: "..\a" is a single (valid) name.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="s"/> is null.</exception>
        public static bool IsValidSubPath(String s)
        {
            ArgumentNullException.ThrowIfNull(s);
            var p = s.AsSpan();
            var sep = Path.DirectorySeparatorChar;
            for (; ; )
            {
                var i = p.IndexOf(sep);
                var pp = i < 0 ? p : p.Slice(0, i);
                var l = pp.Length;
                if (l <= 0)
                    return false;
                if ((l <= 2) && (pp[0] == '.') && ((l == 1) || (pp[1] == '.')))
                    return false;
                if (!InternalIsValidFilename(pp))
                    return false;
                if (i < 0)
                    return true;
                p = p.Slice(i + 1);
            }
        }



        /// <summary>
        /// Get the full directory name (fixes casing)
        /// </summary>
        /// <param name="directoryName">Name of an absolute or relative directory</param>
        /// <returns>A full directory name with correct case (the casing of the parts that doesn't exist is kept as is).
        /// On case sensitive file systems (Linux) a part with another casing is another (missing) entry, so the casing is kept as is.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="directoryName"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="directoryName"/> is empty or contains invalid characters (ex: '\0').</exception>
        /// <exception cref="PathTooLongException">The path is too long.</exception>
        public static String GetFullDirectoryName(String directoryName)
        {
            var di = new DirectoryInfo(directoryName);
            return FixCase(di.FullName);
        }

        /// <summary>
        /// Get the full file name (fixes casing)
        /// </summary>
        /// <param name="fileName">Name of an absolute or relative file</param>
        /// <returns>A full file name with correct case (the casing of the parts that doesn't exist is kept as is).
        /// On case sensitive file systems (Linux) a part with another casing is another (missing) entry, so the casing is kept as is.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="fileName"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="fileName"/> is empty or contains invalid characters (ex: '\0').</exception>
        /// <exception cref="PathTooLongException">The path is too long.</exception>
        public static String GetFullFileName(String fileName)
        {
            var di = new FileInfo(fileName);
            return FixCase(di.FullName);
        }

        /// <summary>
        /// True if the file system is assumed to be case insensitive (same as <see cref="MatchCasing.PlatformDefault"/>: Windows and Apple platforms)
        /// </summary>
        static readonly bool CaseInsensitiveFileSystem = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS() || OperatingSystem.IsTvOS() || OperatingSystem.IsWatchOS();

        /// <summary>
        /// Use the casing of the file system for all existing parts of a full path (the root is kept as is).
        /// A name containing wild cards ('*' or '?', only valid on non-Windows file systems) is matched by name only (not used as a search pattern).
        /// On case sensitive platforms (ex: Linux) only exact matches exist, so the casing is never changed.
        /// </summary>
        /// <param name="full">A full path</param>
        /// <returns>The path with the casing of the existing parts fixed</returns>
        static String FixCase(String full)
        {
            try
            {
                var t = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var parent = Path.GetDirectoryName(t);
                if (String.IsNullOrEmpty(parent))
                    return full;
                var p = FixCase(parent);
                var name = Path.GetFileName(t);
                var di = new DirectoryInfo(p);
                FileSystemInfo m = null;
                if (di.Exists)
                {
                    if (name.AsSpan().IndexOfAny('*', '?') < 0)
                    {
                        m = di.EnumerateFileSystemInfos(name).FirstOrDefault();
                    }
                    else
                    {
                        //  Wild cards are valid file name chars on some file systems, don't use the name as a search pattern
                        m = di.EnumerateFileSystemInfos().FirstOrDefault(x => String.Equals(x.Name, name, StringComparison.Ordinal));
                        //  Only match another casing on file systems that are case insensitive (on Linux it's another file)
                        if ((m == null) && CaseInsensitiveFileSystem)
                            m = di.EnumerateFileSystemInfos().FirstOrDefault(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    }
                }
                return Path.Combine(p, m?.Name ?? name) + full.Substring(t.Length);
            }
            catch
            {
                return full;
            }
        }


        /// <summary>
        /// Make sure a folder exists.
        /// If the folder doesn't exist it will be created.
        /// If the create fails it can retry.
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the folder exists, else the exception</returns>
        public static Exception EnsureFolderExist(String folder, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                for (; ; )
                {
                    if (Directory.Exists(folder))
                        return null;
                    try
                    {
                        Directory.CreateDirectory(folder);
                        if (Directory.Exists(folder))
                            return null;
                        // Created but doesn't exist (deleted by someone else?), treat as a failure (instead of looping forever)
                        throw new IOException("Failed to create directory " + folder.ToQuoted());
                    }
                    catch (ArgumentException ex)
                    {
                        // Invalid path (null, empty, invalid chars), no point in retrying
                        return ex;
                    }
                    catch (Exception ex)
                    {
                        --retryCount;
                        if (retryCount <= 0)
                            return ex;
                        Thread.Sleep(delayInMs);
                    }
                }
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Make sure that the folder containing the supplied filename exists.
        /// If the folder doesn't exist it will be created.
        /// If the create fails it can retry.
        /// </summary>
        /// <param name="filename">The filename that it's containing folder must exist</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the folder exists, else the exception</returns>
        public static Exception EnsureCanWriteFile(String filename, int retryCount = 10, int delayInMs = 100)
        {
            var dir = GetContainingFolder(filename, out var ex);
            return ex ?? EnsureFolderExist(dir, retryCount, delayInMs);
        }


        /// <summary>
        /// Make sure a folder exists.
        /// If the folder doesn't exist it will be created.
        /// If the create fails it can retry.
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the folder exists, else the exception</returns>
        public static async Task<Exception> EnsureFolderExistAsync(String folder, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                for (; ; )
                {
                    if (Directory.Exists(folder))
                        return null;
                    try
                    {
                        Directory.CreateDirectory(folder);
                        if (Directory.Exists(folder))
                            return null;
                        // Created but doesn't exist (deleted by someone else?), treat as a failure (instead of looping forever)
                        throw new IOException("Failed to create directory " + folder.ToQuoted());
                    }
                    catch (ArgumentException ex)
                    {
                        // Invalid path (null, empty, invalid chars), no point in retrying
                        return ex;
                    }
                    catch (Exception ex)
                    {
                        --retryCount;
                        if (retryCount <= 0)
                            return ex;
                        await Task.Delay(delayInMs).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Make sure that the folder containing the supplied filename exists.
        /// If the folder doesn't exist it will be created.
        /// If the create fails it can retry.
        /// </summary>
        /// <param name="filename">The filename that it's containing folder must exist</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the folder exists, else the exception</returns>
        public static Task<Exception> EnsureCanWriteFileAsync(String filename, int retryCount = 10, int delayInMs = 100)
        {
            var dir = GetContainingFolder(filename, out var ex);
            return ex != null ? Task.FromResult(ex) : EnsureFolderExistAsync(dir, retryCount, delayInMs);
        }

        /// <summary>
        /// Get the folder that contains a file (for relative file names without a folder the current directory is used, for a root, the root is used)
        /// </summary>
        /// <param name="filename">The filename</param>
        /// <param name="ex">Set to the exception on error</param>
        /// <returns>The folder</returns>
        static String GetContainingFolder(String filename, out Exception ex)
        {
            ex = null;
            if (filename == null)
            {
                ex = new ArgumentNullException(nameof(filename));
                return null;
            }
            if (filename.Length == 0)
            {
                ex = new ArgumentException("The filename can't be empty", nameof(filename));
                return null;
            }
            try
            {
                var dir = Path.GetDirectoryName(filename);
                // null => filename is a root, "" => a file name without a folder
                if (dir == null)
                    return filename;
                return dir.Length == 0 ? "." : dir;
            }
            catch (Exception e)
            {
                ex = e;
                return null;
            }
        }


        /// <summary>
        /// The Windows attributes that make a file system call fail with "access denied" (<see cref="UnauthorizedAccessException"/>):
        /// <see cref="FileAttributes.ReadOnly"/> blocks deleting and overwriting a file (and deleting a folder),
        /// <see cref="FileAttributes.Hidden"/> and <see cref="FileAttributes.System"/> block overwriting a file (<see cref="FileMode.Create"/>, <see cref="File.Copy(string, string, bool)"/>).
        /// </summary>
        const FileAttributes BlockingAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

        /// <summary>
        /// Remove the attributes that block deleting or overwriting a file or folder on Windows: <see cref="FileAttributes.ReadOnly"/>, <see cref="FileAttributes.Hidden"/> and <see cref="FileAttributes.System"/>.
        /// Does nothing on other platforms (there the file permissions decide, and writing the attributes may change the mode bits).
        /// </summary>
        /// <param name="info">The file or folder (it's refreshed)</param>
        /// <returns>True if any attribute was removed</returns>
        /// <exception cref="UnauthorizedAccessException">If the attributes can't be changed</exception>
        /// <exception cref="IOException">If the attributes can't be changed</exception>
        static bool ClearBlockingAttributes(FileSystemInfo info)
        {
            if (!OperatingSystem.IsWindows())
                return false;
            info.Refresh();
            if (!info.Exists)
                return false;
            var a = info.Attributes;
            if ((a & BlockingAttributes) == 0)
                return false;
            info.Attributes = a & ~BlockingAttributes;
            return true;
        }

        /// <summary>
        /// Remove the attributes that block deleting or overwriting a file on Windows (<see cref="FileAttributes.ReadOnly"/>, <see cref="FileAttributes.Hidden"/> and <see cref="FileAttributes.System"/>), if the file exists.
        /// Does nothing on other platforms.
        /// </summary>
        /// <param name="filename">The file</param>
        /// <returns>True if any attribute was removed</returns>
        /// <exception cref="UnauthorizedAccessException">If the attributes can't be changed</exception>
        /// <exception cref="IOException">If the attributes can't be changed</exception>
        public static bool ClearBlockingFileAttributes(String filename)
            => ClearBlockingAttributes(new FileInfo(filename));

        /// <summary>
        /// Remove the attributes that block deleting a folder and its content on Windows (<see cref="FileAttributes.ReadOnly"/>, <see cref="FileAttributes.Hidden"/> and <see cref="FileAttributes.System"/>),
        /// from the folder and all files and sub folders in it (hidden and system entries included).
        /// Links (reparse points, ex: a junction) are cleared but not followed, so nothing outside the folder is changed (<see cref="Directory.Delete(string, bool)"/> removes a link, not its target).
        /// Does nothing on other platforms.
        /// </summary>
        /// <param name="directory">The folder</param>
        /// <returns>True if any attribute was removed</returns>
        /// <remarks>Entries that can't be changed are skipped (the delete reports them).</remarks>
        public static bool ClearBlockingFolderAttributes(String directory)
        {
            if (!OperatingSystem.IsWindows())
                return false;
            bool changed = false;
            var folders = new Stack<DirectoryInfo>();
            folders.Push(new DirectoryInfo(directory));
            //  Every entry: the default options skip hidden and system entries
            var opt = new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
            };
            while (folders.TryPop(out var d))
            {
                try
                {
                    changed |= ClearBlockingAttributes(d);
                    if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    foreach (var x in d.EnumerateFileSystemInfos("*", opt))
                    {
                        if ((x is DirectoryInfo sub) && ((x.Attributes & FileAttributes.ReparsePoint) == 0))
                        {
                            folders.Push(sub);
                            continue;
                        }
                        try
                        {
                            changed |= ClearBlockingAttributes(x);
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
            return changed;
        }

        /// <summary>
        /// Delete a file if it exists, a read only file is deleted too (on Windows the attribute is removed if the delete is denied)
        /// </summary>
        /// <param name="filename">The file to delete</param>
        static void InternalDeleteFile(String filename)
        {
            if (!File.Exists(filename))
                return;
            try
            {
                File.Delete(filename);
            }
            catch (UnauthorizedAccessException) when (ClearBlockingFileAttributes(filename))
            {
                File.Delete(filename);
            }
            if (File.Exists(filename))
                throw new IOException("Failed to delete file " + filename.ToQuoted());
        }

        /// <summary>
        /// Delete a directory if it exists, read only content is deleted too (on Windows the attribute is removed if the delete is denied)
        /// </summary>
        /// <param name="directory">The directory to delete</param>
        /// <param name="onlyEmpty">Only delete the directory if it's empty</param>
        /// <returns>Null if the directory doesn't exists, a <see cref="DirectoryNotEmptyException"/> if <paramref name="onlyEmpty"/> is true and the directory isn't empty</returns>
        static Exception InternalDeleteDirectory(String directory, bool onlyEmpty)
        {
            if (!Directory.Exists(directory))
                return null;
            try
            {
                try
                {
                    Directory.Delete(directory, !onlyEmpty);
                }
                //  A read only file is UnauthorizedAccessException, a read only folder is IOException (also used for a file in use and a folder that isn't empty).
                //  Only an empty folder is changed when only empty folders are deleted
                catch (Exception ex) when (((ex is UnauthorizedAccessException) || (ex is IOException))
                    && (onlyEmpty ? ((!HaveEntries(directory)) && ClearBlockingAttributes(new DirectoryInfo(directory))) : ClearBlockingFolderAttributes(directory)))
                {
                    Directory.Delete(directory, !onlyEmpty);
                }
            }
            catch (IOException)
            {
                if (onlyEmpty)
                {
                    if (Directory.EnumerateFileSystemEntries(directory).Any())
                        return new DirectoryNotEmptyException(directory);
                }
                throw;
            }
            if (Directory.Exists(directory))
                throw new IOException("Failed to delete directory " + directory.ToQuoted());
            return null;
        }

        /// <summary>
        /// Copy a file, overwriting the destination, also if it's read only, hidden or system (on Windows those attributes are removed from the destination first)
        /// </summary>
        /// <param name="source">The file to copy</param>
        /// <param name="dest">The file to overwrite or create</param>
        static void CopyOverwrite(String source, String dest)
        {
            PrepareOverwrite(new FileInfo(dest));
            File.Copy(source, dest, true);
        }

        /// <summary>
        /// Make an existing file overwritable: on Windows the read only, hidden and system attributes are removed (see <see cref="ClearBlockingAttributes(FileSystemInfo)"/>),
        /// on other platforms a read only file is made writable.
        /// </summary>
        /// <param name="file">The file that is about to be overwritten (may not exist)</param>
        static void PrepareOverwrite(FileInfo file)
        {
            if (OperatingSystem.IsWindows())
            {
                ClearBlockingAttributes(file);
                return;
            }
            file.Refresh();
            if (file.Exists && file.IsReadOnly)
                file.IsReadOnly = false;
        }


        /// <summary>
        /// Delete a file if it exists, a read only file is deleted too (on Windows the attribute is removed).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// On Windows a file that is open without <see cref="FileShare.Delete"/> can't be deleted, on Linux an open file can always be deleted (unlinked, open handles stay valid).
        /// </summary>
        /// <param name="filename">The file to delete</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file doesn't exist anymore, else the exception</returns>
        public static Exception TryDeleteFile(String filename, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                Retry.Op(() => InternalDeleteFile(filename), retryCount, delayInMs, Retry.UnlessNotFound);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Delete a file if it exists, a read only file is deleted too (on Windows the attribute is removed).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// On Windows a file that is open without <see cref="FileShare.Delete"/> can't be deleted, on Linux an open file can always be deleted (unlinked, open handles stay valid).
        /// </summary>
        /// <param name="filename">The file to delete</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file doesn't exist anymore, else the exception</returns>
        public static async Task<Exception> TryDeleteFileAsync(String filename, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                await Retry.OpAsync(() => InternalDeleteFile(filename), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        /// <summary>
        /// Set the creation, last write and last access times of a file.
        /// On Windows the file is opened once for all three (setting them one by one opens the file three times),
        /// if it can't be opened for writing (ex: read only, or opened by someone else without write sharing) the times are set one by one.
        /// On other platforms the times are set one by one (the creation time first: on Linux it can't be set, .NET sets the last write time instead).
        /// </summary>
        /// <param name="file">The file</param>
        /// <param name="creationTimeUtc">The creation time (UTC)</param>
        /// <param name="lastWriteTimeUtc">The last write time (UTC)</param>
        /// <param name="lastAccessTimeUtc">The last access time (UTC)</param>
        public static void SetFileTimes(FileInfo file, DateTime creationTimeUtc, DateTime lastWriteTimeUtc, DateTime lastAccessTimeUtc)
        {
            if (OperatingSystem.IsWindows())
            {
                Microsoft.Win32.SafeHandles.SafeFileHandle h = null;
                try
                {
                    h = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (IOException ex) when (!((ex is FileNotFoundException) || (ex is DirectoryNotFoundException)))
                {
                }
                if (h != null)
                {
                    using (h)
                    {
                        File.SetCreationTimeUtc(h, creationTimeUtc);
                        File.SetLastWriteTimeUtc(h, lastWriteTimeUtc);
                        File.SetLastAccessTimeUtc(h, lastAccessTimeUtc);
                    }
                    //  Note: the (cached) times of the FileInfo are not updated, call Refresh if they are needed
                    return;
                }
            }
            file.CreationTimeUtc = creationTimeUtc;
            file.LastWriteTimeUtc = lastWriteTimeUtc;
            file.LastAccessTimeUtc = lastAccessTimeUtc;
        }

        static void InternalCopy(String source, String dest)
        {
            var fi = new FileInfo(source);
            var ct = fi.CreationTimeUtc;
            var lwt = fi.LastWriteTimeUtc;
            var la = fi.LastAccessTimeUtc;
            var di = new FileInfo(dest);
            PrepareOverwrite(di);
            var dir = di.Directory;
            if (!dir.Exists)
                dir.Create();
            File.Copy(source, dest, true);
            SetFileTimes(di, ct, lwt, la);
        }

        /// <summary>
        /// A retryable move operation, remembers if the file have been moved so that a retry (after a failure to restore the file times) only restores the file times
        /// </summary>
        sealed class InternalMoveOp
        {
            public InternalMoveOp(String source, String dest)
            {
                Source = source;
                Dest = dest;
            }

            readonly String Source;
            readonly String Dest;
            bool Moved;
            DateTime Ct;
            DateTime Lwt;
            DateTime La;

            public void Run()
            {
                var di = new FileInfo(Dest);
                if (!Moved)
                {
                    var fi = new FileInfo(Source);
                    Ct = fi.CreationTimeUtc;
                    Lwt = fi.LastWriteTimeUtc;
                    La = fi.LastAccessTimeUtc;
                    PrepareOverwrite(di);
                    var dir = di.Directory;
                    if (!dir.Exists)
                        dir.Create();
                    File.Move(Source, Dest, true);
                    Moved = true;
                }
                SetFileTimes(di, Ct, Lwt, La);
            }
        }


        static void InternalCompress(String source, String dest, CompressionLevel level)
        {
            var fi = new FileInfo(source);
            var ct = fi.CreationTimeUtc;
            var lwt = fi.LastWriteTimeUtc;
            var la = fi.LastAccessTimeUtc;
            var di = new FileInfo(dest);
            PrepareOverwrite(di);
            var dir = di.Directory;
            if (!dir.Exists)
                dir.Create();
            using (var src = fi.OpenRead())
            {
                using var dst = di.Create();
                using var x = new GZipStream(dst, level);
                src.CopyTo(x);
            }
            SetFileTimes(di, ct, lwt, la);
        }

        static async Task InternalCompressAsync(String source, String dest, CompressionLevel level)
        {
            var fi = new FileInfo(source);
            var ct = fi.CreationTimeUtc;
            var lwt = fi.LastWriteTimeUtc;
            var la = fi.LastAccessTimeUtc;
            var di = new FileInfo(dest);
            PrepareOverwrite(di);
            var dir = di.Directory;
            if (!dir.Exists)
                dir.Create();
            using (var src = fi.OpenRead())
            {
                using var dst = di.Create();
                using var x = new GZipStream(dst, level);
                await src.CopyToAsync(x).ConfigureAwait(false);
            }
            SetFileTimes(di, ct, lwt, la);
        }

        /// <summary>
        /// Try to copy a file (the destination folder is created if needed, a read only destination is overwritten and the file times of the source are applied to the destination).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// On Linux the creation (birth) time can't be set (.NET sets the last write time instead), so only the last write and last access times are applied.
        /// </summary>
        /// <param name="source">The file to copy</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was copied successfully, else the exception</returns>
        public static Exception TryCopyFile(String source, String dest, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                Retry.Op(() => InternalCopy(source, dest), retryCount, delayInMs, Retry.UnlessNotFound);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Try to copy a file (the destination folder is created if needed, a read only destination is overwritten and the file times of the source are applied to the destination).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// On Linux the creation (birth) time can't be set (.NET sets the last write time instead), so only the last write and last access times are applied.
        /// </summary>
        /// <param name="source">The file to copy</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was copied successfully, else the exception</returns>
        public static async Task<Exception> TryCopyFileAsync(String source, String dest, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                await Retry.OpAsync(() => InternalCopy(source, dest), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Try to move / rename a file (the destination folder is created if needed, an existing destination is overwritten and the file times of the source are kept).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="source">The file to move</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was moved successfully, else the exception</returns>
        public static Exception TryMoveFile(String source, String dest, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                Retry.Op(new InternalMoveOp(source, dest).Run, retryCount, delayInMs, Retry.UnlessNotFound);
/*                Retry.Op(() => 
                {
                    using (new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None)) ;
                }, retryCount, delayInMs);
*/                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Try to move / rename a file (the destination folder is created if needed, an existing destination is overwritten and the file times of the source are kept).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="source">The file to move</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was moved successfully, else the exception</returns>
        public static async Task<Exception> TryMoveFileAsync(String source, String dest, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                await Retry.OpAsync(new InternalMoveOp(source, dest).Run, retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
/*                await Retry.OpAsync(() =>
                {
                    using (new FileStream(dest, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                    }
                }, retryCount, delayInMs).ConfigureAwait(false);
*/                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        /// <summary>
        /// Try to Gzip-compress a file (the creation, last write and last access times of the source are applied to the destination).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="source">The file to compress</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="compressionLevel">The compression level to use</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was compressed  successfully, else the exception</returns>
        public static Exception TryGZipFile(String source, String dest, CompressionLevel compressionLevel = CompressionLevel.Optimal, int retryCount = 3, int delayInMs = 100)
        {
            try
            {
                Retry.Op(() => InternalCompress(source, dest, compressionLevel), retryCount, delayInMs, Retry.UnlessNotFound);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Try to Gzip-compress a file (the creation, last write and last access times of the source are applied to the destination).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="source">The file to compress</param>
        /// <param name="dest">The file to overwrite or create</param>
        /// <param name="compressionLevel">The compression level to use</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the file was compressed successfully, else the exception</returns>
        public static async Task<Exception> TryGZipFileAsync(String source, String dest, CompressionLevel compressionLevel = CompressionLevel.Optimal, int retryCount = 3, int delayInMs = 100)
        {
            try
            {
                await Retry.OpAsync(() => InternalCompressAsync(source, dest, compressionLevel), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }



        /// <summary>
        /// Delete a directory if it exists, read only, hidden and system content is deleted too (on Windows those attributes are removed if the delete is denied).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="directory">The directory to delete</param>
        /// <param name="onlyEmpty">Only delete the directory if it's empty</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the directory doesn't exists, else the exception</returns>
        public static Exception TryDeleteDirectory(String directory, bool onlyEmpty = true, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                return Retry.Op<Exception>(() => InternalDeleteDirectory(directory, onlyEmpty), retryCount, delayInMs, Retry.UnlessNotFound);
            }
            catch (Exception ex)
            {
                return ex;
            }
        }



        /// <summary>
        /// Delete a directory if it exists, read only, hidden and system content is deleted too (on Windows those attributes are removed if the delete is denied).
        /// If it fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="directory">The directory to delete</param>
        /// <param name="onlyEmpty">Only delete the directory if it's empty</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the directory doesn't exists, else the exception</returns>
        public static async Task<Exception> TryDeleteDirectoryAsync(String directory, bool onlyEmpty = true, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                return await Retry.OpAsync<Exception>(() => InternalDeleteDirectory(directory, onlyEmpty), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        static readonly Task<Exception> NullExpectionValueTask = Task.FromResult((Exception)null);

        /// <summary>
        /// Clean a directory, decide on a per file and per folder basis if it should be deleted
        /// If a delete operation fails, it's retried (up to retryCount attempts in total).
        /// </summary>
        /// <param name="directory">The directory to delete</param>
        /// <param name="doDelete">Callback used to determine if it should be deleted or not, first argument is the file or folder name, if the second argument is true, it's a folder.
        /// The callback will be executed in paralell so it must be thread safe</param>
        /// <param name="continueOnError">Continue to delete as much as possible on delete errors, will return the first exception as usual</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <returns>Null if successful or if the directory doesn't exist, else the (first) exception</returns>
        /// <remarks>Folders are processed bottom up, so a folder is only deleted (if the callback says so) after all of it's content have been processed, a folder that isn't empty is not deleted (a <see cref="DirectoryNotEmptyException"/> is returned).
        /// This method never throws, any exception is returned instead.</remarks>
        public static async Task<Exception> TryCleanDirectoryAsync(String directory, Func<String, bool, bool> doDelete, bool continueOnError = true, int retryCount = 10, int delayInMs = 100)
        {
            Exception rex = null;
            try
            {
                HashSet<String> seen = new HashSet<string>(StringComparer.Ordinal);
                Stack<String> folders = new Stack<string>();
                folders.Push(directory);
                while (folders.TryPop(out directory))
                {
                    if (!Directory.Exists(directory))
                        continue;
                    if (seen.Add(directory))
                    {
                        var dirs = Directory.GetDirectories(directory, "*");
                        var dl = dirs.Length;
                        if (dl > 0)
                        {
                            folders.Push(directory);
                            for (int i = 0; i < dl; ++i)
                                folders.Push(dirs[i]);
                            continue;
                        }
                    }
                    var files = Directory.GetFiles(directory, "*");
                    var exs = await files.ConvertAsync<String, Exception>(f => doDelete(f, false) ? TryDeleteFileAsync(f, retryCount, delayInMs) : NullExpectionValueTask).ConfigureAwait(false);
                    if (continueOnError)
                    {
                        foreach (var x in exs)
                            rex = rex ?? x;
                    }
                    else
                    {
                        foreach (var x in exs)
                            if (x != null)
                                return x;
                    }
                    if (doDelete(directory, true))
                    {
                        var ex = await TryDeleteDirectoryAsync(directory, true, retryCount, delayInMs).ConfigureAwait(false);
                        if (!continueOnError)
                            if (ex != null)
                                return ex;
                        rex = rex ?? ex;
                    }
                }
                return rex;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        /// <summary>
        /// Delete all empty directories in the supplied folder, or any subfolder.
        /// </summary>
        /// <param name="directory">The directory to clean up</param>
        /// <param name="deleteDirectoryIfEmpty">If true, the directory it self will be remove if it's empty</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the clean up was successful, else the first exception (an exception is returned if the directory doesn't exist)</returns>
        public static Exception TryRemoveEmptyFolders(String directory, bool deleteDirectoryIfEmpty = true, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                var dirs = Directory.GetDirectories(directory, "*", SearchOption.AllDirectories);
                Array.Sort(dirs, (a, b) => b.Length - a.Length);
                if (deleteDirectoryIfEmpty)
                    dirs = dirs.Push(directory);
                Exception ex = null;
                foreach (var dir in dirs)
                {
                    if (HaveEntries(dir))
                        continue;
                    var e = TryDeleteDirectory(dir, true, retryCount, delayInMs);
                    ex = ex ?? e;
                }
                return ex;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        /// <summary>
        /// Delete all empty directories in the supplied folder, or any subfolder.
        /// </summary>
        /// <param name="directory">The directory to clean up</param>
        /// <param name="deleteDirectoryIfEmpty">If true, the directory it self will be remove if it's empty</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <returns>Null if the clean up was successful, else the first exception (an exception is returned if the directory doesn't exist)</returns>
        public static async Task<Exception> TryRemoveEmptyFoldersAsync(String directory, bool deleteDirectoryIfEmpty = true, int retryCount = 10, int delayInMs = 100)
        {
            try
            {
                var dirs = Directory.GetDirectories(directory, "*", SearchOption.AllDirectories);
                Array.Sort(dirs, (a, b) => b.Length - a.Length);
                if (deleteDirectoryIfEmpty)
                    dirs = dirs.Push(directory);
                Exception ex = null;
                foreach (var dir in dirs)
                {
                    if (HaveEntries(dir))
                        continue;
                    var e = await TryDeleteDirectoryAsync(dir, true, retryCount, delayInMs).ConfigureAwait(false);
                    ex = ex ?? e;
                }
                return ex;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Check if a directory contains any file or directory (stops at the first entry, same entries as Directory.GetFiles(dir, "*") and Directory.GetDirectories(dir, "*"))
        /// </summary>
        /// <param name="dir">The directory</param>
        /// <returns>True if the directory have any files or sub directories</returns>
        public static bool HaveEntries(String dir)
        {
            using var e = Directory.EnumerateFileSystemEntries(dir, "*").GetEnumerator();
            return e.MoveNext();
        }

        /// <summary>
        /// The minimum time between updates of the last access time by <see cref="TouchAccess(FileSystemInfo)"/>: 4 hours.
        /// </summary>
        public static readonly TimeSpan TouchInterval = TimeSpan.FromHours(4);

        /// <summary>
        /// Mark a file (or folder) as used now, for pruning by last access time: sets the last access time to now unless it's already less than <see cref="TouchInterval"/> old.
        /// Setting the time is a file system write (an open and a metadata update), so a file that is used often is only updated every few hours,
        /// the pruning periods (days) are much longer. Failures are ignored.
        /// </summary>
        /// <param name="fi">The file or folder, the current last access time is read from it (it's refreshed by the file system on first use if needed)</param>
        /// <returns>True if the time was set</returns>
        public static bool TouchAccess(FileSystemInfo fi)
        {
            try
            {
                var now = DateTime.UtcNow;
                var a = fi.LastAccessTimeUtc;
                if ((a <= now) && ((now - a) < TouchInterval))
                    return false;
                fi.LastAccessTimeUtc = now;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Check if a file hasn't been accessed since a time, for pruning files found by an enumeration (DirectoryInfo.GetFiles / EnumerateFiles):
        /// the time from the enumeration is used, and if the file looks unused the time is read again (the file may have been used since the enumeration).
        /// So only the files to delete cost a file system call.
        /// </summary>
        /// <param name="fi">A file from an enumeration (or any file info, refreshed if needed)</param>
        /// <param name="utc">The time (UTC)</param>
        /// <returns>True if the file exists and the last access time is before <paramref name="utc"/></returns>
        public static bool IsUnusedSince(FileInfo fi, DateTime utc)
        {
            if (fi.LastAccessTimeUtc >= utc)
                return false;
            fi.Refresh();
            return fi.Exists && (fi.LastAccessTimeUtc < utc);
        }

        /// <summary>
        /// Check if a file hasn't been written since a time, for pruning files found by an enumeration (DirectoryInfo.GetFiles / EnumerateFiles):
        /// the time from the enumeration is used, and if the file looks unchanged the time is read again (the file may have been written since the enumeration).
        /// So only the files to delete cost a file system call.
        /// </summary>
        /// <param name="fi">A file from an enumeration (or any file info, refreshed if needed)</param>
        /// <param name="utc">The time (UTC)</param>
        /// <returns>True if the file exists and the last write time is before <paramref name="utc"/></returns>
        public static bool IsUnchangedSince(FileInfo fi, DateTime utc)
        {
            if (fi.LastWriteTimeUtc >= utc)
                return false;
            fi.Refresh();
            return fi.Exists && (fi.LastWriteTimeUtc < utc);
        }

        /// <summary>
        /// Combine a folder with a relative name that came from someone else (a remote peer, a request), refusing anything that could leave the folder
        /// (path traversal): a rooted name ("/x", "C:\x", "\\server\x"), a ".." segment, a NUL char, on Windows a ':' (a drive or an NTFS stream),
        /// a name the file system can't have (too long), and a result that isn't inside the folder (compared with a trailing separator, so "C:\data2" is
        /// not inside "C:\data"; case insensitive on Windows). Both '/' and '\' separate segments. The check is on the names (a symbolic link inside
        /// the folder can still point outside).
        /// </summary>
        /// <param name="path">The full path, null if refused</param>
        /// <param name="folder">The folder (trusted)</param>
        /// <param name="relativeName">The relative name (untrusted), ex: "sub/file.txt"</param>
        /// <returns>True if the path is inside the folder</returns>
        public static bool TryCombineRelative(out String path, String folder, String relativeName)
        {
            path = null;
            if (String.IsNullOrEmpty(folder) || String.IsNullOrEmpty(relativeName))
                return false;
            var n = relativeName.AsSpan();
            var win = OperatingSystem.IsWindows();
            //  ':' is a drive or an NTFS stream on Windows only (a legal file name char on Linux, ex: "10:30.log")
            if ((n.IndexOf('\0') >= 0) || (win && (n.IndexOf(':') >= 0)) || Path.IsPathRooted(relativeName) || (n[0] == '/') || (n[0] == '\\'))
                return false;
            foreach (var r in n.SplitAny(SegmentSeparators))
            {
                var s = n[r].Trim();
                if (s.SequenceEqual(".."))
                    return false;
            }
            try
            {
                var root = Path.GetFullPath(folder);
                if (!Path.EndsInDirectorySeparator(root))
                    root += Path.DirectorySeparatorChar;
                var p = Path.GetFullPath(Path.Combine(root, relativeName));
                if (!p.StartsWith(root, win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return false;
                path = p;
                return true;
            }
            catch (Exception ex) when (ex is PathTooLongException || ex is ArgumentException || ex is NotSupportedException)
            {
                //  (a name the file system can't have is refused, not thrown)
                return false;
            }
        }

        static readonly System.Buffers.SearchValues<Char> SegmentSeparators = System.Buffers.SearchValues.Create("/\\");


        /// <summary>
        /// The functions used to determine if the file is a web file or a local file
        /// </summary>
        /// <param name="filename">The filename or url to test</param>
        /// <returns>True if the file is a web file (contains "://" anywhere, ex: "http://", "https://" or "file://"), false if null</returns>
        public static bool IsWeb(string filename)
            =>
            filename.FastIndexOf("://") >= 0;

        /// <summary>
        /// Get the filename part from an url.
        /// Example: "http://example.com/a/b.png?x=1" => "b.png"
        /// </summary>
        /// <param name="filename">An url (or a path using '/' as the separator)</param>
        /// <returns>The part after the last '/' (any query string, starting at the first '?', is removed first).
        /// If the url ends with a '/' (ex: "http://example.com/"), "index.html" is returned.
        /// If there is no '/' the input (without any query string) is returned</returns>
        /// <exception cref="ArgumentNullException"><paramref name="filename"/> is null.</exception>
        public static String ExtractWebFilename(string filename)
        {
            ArgumentNullException.ThrowIfNull(filename);
            var s = filename.AsSpan();
            var end = s.IndexOf('?');
            if (end < 0)
                end = s.Length;
            var t = s.Slice(0, end).LastIndexOf('/') + 1;
            if (t <= 0)
                return end == s.Length ? filename : filename.Substring(0, end);
            var l = end - t;
            return l <= 0 ? "index.html" : filename.Substring(t, l);
        }


        /*
        static void IsFolderReady(String folder)
        {
            foreach (var f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                using (new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                }
            }
        }
        */
        /// <summary>
        /// Renames / moves a folder
        /// </summary>
        /// <param name="from">The existing folder that should be moved</param>
        /// <param name="to">The desired name of the target folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <param name="replaceTo">If replace to is true and a folder named to exists, it will be removed before moving</param>
        /// <returns>An exception if there was an error, null if everything went well</returns>
        public static Exception TryMoveFolder(String from, String to, int retryCount = 10, int delayInMs = 100, bool replaceTo = false)
        {
            try
            {
                if (replaceTo)
                    TryDeleteDirectory(to, false, retryCount, delayInMs);
                Retry.Op(() => Directory.Move(from, to), retryCount, delayInMs, Retry.UnlessNotFound);
                //Retry.Op(() => IsFolderReady(to), retryCount, delayInMs, Retry.UnlessNotFound);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Renames / moves a folder
        /// </summary>
        /// <param name="from">The existing folder that should be moved</param>
        /// <param name="to">The desired name of the target folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <param name="replaceTo">If replace to is true and a folder named to exists, it will be removed before moving</param>
        /// <returns>An exception if there was an error, null if everything went well</returns>
        public static async Task<Exception> TryMoveFolderAsync(String from, String to, int retryCount = 10, int delayInMs = 100, bool replaceTo = false)
        {
            try
            {
                if (replaceTo)
                    await TryDeleteDirectoryAsync(to, false, retryCount, delayInMs).ConfigureAwait(false);
                await Retry.OpAsync(() => Directory.Move(from, to), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                //await Retry.OpAsync(() => IsFolderReady(to), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        static void DirectoryCopy(String from, String to)
        {
            var t = Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var tl = t.Length + 1;
            var files = Directory.GetFiles(t, "*", SearchOption.AllDirectories);
            // Make sure that the destination exists (even if the source folder is empty)
            Directory.CreateDirectory(to);
            foreach (var f in files)
            {
                var dest = Path.Combine(to, f.Substring(tl));
                var dir = Path.GetDirectoryName(dest);
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                CopyOverwrite(f, dest);
            }
            //  The attributes and times are from the enumeration
            foreach (var fi in new DirectoryInfo(t).GetDirectories("*", SearchOption.AllDirectories).OrderByDescending(x => x.FullName.Length))
            {
                var dest = Path.Combine(to, fi.FullName.Substring(tl));
                if (!Directory.Exists(dest))
                    Directory.CreateDirectory(dest);
                var di = new DirectoryInfo(dest);
                di.Attributes = fi.Attributes;
                //  The creation time first: on Linux it can't be set, .NET sets the last write time instead
                di.CreationTimeUtc = fi.CreationTimeUtc;
                di.LastWriteTimeUtc = fi.LastWriteTimeUtc;
            }
        }


        /// <summary>
        /// Make a copy of a folder (recursively, existing files in the destination are overwritten).
        /// File times are kept for files (by <see cref="File.Copy(string, string, bool)"/>), attributes and times are copied for sub folders (on Linux only the last write time, the creation time can't be set).
        /// </summary>
        /// <param name="from">The existing folder that should be copied</param>
        /// <param name="to">The desired name of the target folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <param name="replaceTo">If replace to is true and a folder named to exists, it will be removed before copying</param>
        /// <returns>An exception if there was an error, null if everything went well</returns>
        public static async Task<Exception> TryCopyFolderAsync(String from, String to, int retryCount = 10, int delayInMs = 100, bool replaceTo = false)
        {
            try
            {
                if (replaceTo)
                    await TryDeleteDirectoryAsync(to, false, retryCount, delayInMs).ConfigureAwait(false);
                await Retry.OpAsync(() => DirectoryCopy(from, to), retryCount, delayInMs, Retry.UnlessNotFound).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }


        /// <summary>
        /// Renames the target folder to backup folder then renames the new folder to target folder.
        /// </summary>
        /// <param name="targetFolder">The folder that should be replaced</param>
        /// <param name="backupFolder">The backup name of the folder that is replaced</param>
        /// <param name="newFolder">The folder that should replace the target folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <param name="replaceBak">If true and the backup folder exist, it will de deleted before swapping</param>
        /// <returns>Null if the swap was successful, else the exception (if the new folder couldn't be moved, an attempt is made to restore the target folder from the backup folder)</returns>
        public static Exception TryFolderSwap(String targetFolder, String backupFolder, String newFolder, int retryCount = 10, int delayInMs = 100, bool replaceBak = true)
        {
            Exception ex;
            bool didBak = Directory.Exists(targetFolder);
            if (didBak)
            {
                ex = TryMoveFolder(targetFolder, backupFolder, retryCount, delayInMs, replaceBak);
                if (ex != null)
                    return ex;
            }
            ex = TryMoveFolder(newFolder, targetFolder, retryCount, delayInMs);
            if (ex == null)
                return null;
            if (didBak)
                TryMoveFolder(backupFolder, targetFolder);
            return ex;
        }

        /// <summary>
        /// Renames the target folder to backup folder then renames the new folder to target folder.
        /// </summary>
        /// <param name="targetFolder">The folder that should be replaced</param>
        /// <param name="backupFolder">The backup name of the folder that is replaced</param>
        /// <param name="newFolder">The folder that should replace the target folder</param>
        /// <param name="retryCount">The maximum number of times to try the operation (a value less than 2 means that it's only tried once)</param>
        /// <param name="delayInMs">Number of milli seconds to wait between any retries</param>
        /// <remarks>This method never throws, any exception is returned instead.</remarks>
        /// <param name="replaceBak">If true and the backup folder exist, it will de deleted before swapping</param>
        /// <param name="onBackupCopy">if non null, the existing folder is copied to the backup folder, then this function is executed.
        /// If it returns an exception (or throws), the backup folder is deleted and the exception is returned (nothing is swapped)</param>
        /// <returns>Null if the swap was successful, else the exception (if the new folder couldn't be moved, an attempt is made to restore the target folder from the backup folder)</returns>
        public static async Task<Exception> TryFolderSwapAsync(String targetFolder, String backupFolder, String newFolder, int retryCount = 10, int delayInMs = 100, bool replaceBak = true, Func<String, Task<Exception>> onBackupCopy = null)
        {
            Exception ex;
            bool didBak = Directory.Exists(targetFolder);
            if (didBak)
            {
                if (onBackupCopy != null)
                {
                    ex = await TryCopyFolderAsync(targetFolder, backupFolder, retryCount, delayInMs, replaceBak).ConfigureAwait(false);
                    if (ex != null)
                        return ex;
                    try
                    {
                        ex = await onBackupCopy(backupFolder).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        ex = e;
                    }
                    if (ex != null)
                    {
                        await TryDeleteDirectoryAsync(backupFolder, false, retryCount, delayInMs).ConfigureAwait(false);
                        return ex;
                    }
                }
                else
                {
                    ex = await TryMoveFolderAsync(targetFolder, backupFolder, retryCount, delayInMs, replaceBak).ConfigureAwait(false);
                    if (ex != null)
                        return ex;
                }
            }
            ex = await TryMoveFolderAsync(newFolder, targetFolder, retryCount, delayInMs, didBak | replaceBak).ConfigureAwait(false);
            if (ex == null)
                return null;
            if (didBak)
                await TryMoveFolderAsync(backupFolder, targetFolder).ConfigureAwait(false);
            return ex;
        }



        /// <summary>
        /// Allow all users to read / write a folder (on Windows: adds a full control rule for "Everyone").
        /// On other platforms <see cref="IPlatformTools.MakeDirectoryAccessableToEveryOne(string)"/> of <see cref="PlatformTools.Current"/> is used
        /// (Linux: "a+rwX" on the folder and all content plus a POSIX default ACL, see the SysWeaver.Common.Linux LinuxPlatformTools).
        /// </summary>
        /// <remarks>
        /// The rule is container and object inherited (<see cref="PropagationFlags.None"/>), so it applies to the folder and is inherited by all nested files and sub folders (at any depth).
        /// This makes files and folders created by a service (ex: running as SYSTEM) modifiable by users (without an UAC prompt) and vice versa.
        /// Applying the rule to an existing folder also propagates it to the existing files and sub folders that inherit permissions (Windows does this when the security descriptor is written).
        /// A rule added by older versions (using <see cref="PropagationFlags.NoPropagateInherit"/>, only inherited by direct children) is replaced.
        /// Granting everyone full control makes the folder writable by any local user, only use it for data that isn't security sensitive.
        /// On Linux the mode bits (rwx for everyone and setgid on folders, rw on files) are applied to the folder and all of it's content, but only the owner (or root) can change them,
        /// and the default ACL (for entries created later) requires the "setfacl" tool (package "acl"): if it's missing, the mode bits are still applied but false is returned.
        /// If the platform assembly (SysWeaver.Common.Linux) isn't deployed, nothing is done and true is returned.
        /// </remarks>
        /// <param name="folder">The folder</param>
        /// <returns>True if successful (or if the folder doesn't exist or the platform has no implementation), false on error (never throws)</returns>
        public static bool AllowAllAccess(String folder)
        {
            try
            {
                if (EnvInfo.OsPlatform.FastEquals("windows"))
                {
#pragma warning disable CA1416
                    var dInfo = new DirectoryInfo(folder);
                    if (!dInfo.Exists)
                        return true;
                    var dSecurity = dInfo.GetAccessControl();
                    var sid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                    const InheritanceFlags inherit = InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit;
                    var rule = new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow);
                    bool found = false;
                    bool foundOld = false;
                    foreach (FileSystemAccessRule x in dSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    {
                        if (x.IdentityReference.Value != rule.IdentityReference.Value)
                            continue;
                        if (x.AccessControlType != rule.AccessControlType)
                            continue;
                        if (x.FileSystemRights != rule.FileSystemRights)
                            continue;
                        if (x.InheritanceFlags != rule.InheritanceFlags)
                            continue;
                        if (x.PropagationFlags == PropagationFlags.NoPropagateInherit)
                        {
                            //  Rule added by older versions (only inherited by direct children), replace it
                            if (!x.IsInherited)
                                foundOld = true;
                            continue;
                        }
                        if (x.PropagationFlags != rule.PropagationFlags)
                            continue;
                        found = true;
                    }
                    if ((!found) || foundOld)
                    {
                        if (foundOld)
                            dSecurity.RemoveAccessRuleSpecific(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.NoPropagateInherit, AccessControlType.Allow));
                        if (!found)
                            dSecurity.AddAccessRule(rule);
                        //  Writing the security descriptor propagates the inheritable rule to all existing (inheriting) files and sub folders
                        dInfo.SetAccessControl(dSecurity);
                    }
#pragma warning restore CA1416
                    return true;
                }
                if (!Directory.Exists(folder))
                    return true;
                return PlatformTools.Current.MakeDirectoryAccessableToEveryOne(folder) == null;
            }
            catch
            {
                return false;
            }
        }


        /// <summary>
        /// Disable content indexing of a folder (sets the <see cref="FileAttributes.NotContentIndexed"/> attribute on Windows).
        /// On other platforms there is no such attribute, nothing is done and true is returned (the attributes aren't written back,
        /// on Unix .NET would map the <see cref="FileAttributes.ReadOnly"/> attribute to the mode bits).
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <returns>True if successful (or if the folder doesn't exist or the platform has no such attribute), false on error (never throws)</returns>
        public static bool DisableIndexing(String folder)
        {
            //  Windows only attribute, .NET ignores it on other platforms (but writing the attributes may change the mode bits)
            if (!OperatingSystem.IsWindows())
                return true;
            try
            {
                var dInfo = new DirectoryInfo(folder);
                if (!dInfo.Exists)
                    return true;
                if ((dInfo.Attributes & FileAttributes.NotContentIndexed) != 0)
                    return true;
                dInfo.Attributes |= FileAttributes.NotContentIndexed;
                return true;
            }
            catch
            {
                return false;
            }
        }


        /// <summary>
        /// Create a folder if it doesn't exist and set it up for data usage (enable all access and disable indexing, see <see cref="SetupDataFolder(string)"/>).
        /// If the folder exist and <paramref name="forceSetup"/> is false nothing will be done.
        /// </summary>
        /// <param name="path">The folder to setup</param>
        /// <param name="forceSetup">If true and the folder exists, the folder itself is checked and set up if needed (see <see cref="EnsureAllAccess(string)"/>, cheap),
        /// if false nothing is done to an existing folder. A created folder is always set up (failures to set up the folder are ignored)</param>
        /// <returns>The full path, or null if the folder couldn't be created (never throws)</returns>
        public static String CreateDataFolder(String path, bool forceSetup = true)
        {
            bool isNew = !Path.Exists(path);
            var ex = PathExt.EnsureFolderExist(path);
            if (ex != null)
                return null;
            path = new DirectoryInfo(path).FullName;
            if (isNew)
            {
                SetupDataFolder(path);
            }
            else if (forceSetup)
            {
                //  Existing folder: only check the folder itself (cheap), the content is only processed if the folder isn't set up
                EnsureAllAccess(path);
                DisableIndexing(path);
            }
            return path;
        }

        /// <summary>
        /// Make an existing folder accessible to everyone if it isn't already, checking only the folder itself.
        /// On Windows this is <see cref="AllowAllAccess(string)"/> (it only reads the rules of the folder, and only writes them if the rule is missing).
        /// On other platforms the mode bits of the folder are checked, and only if they don't give everyone full access is <see cref="AllowAllAccess(string)"/> used
        /// (on Linux that processes all of the content, which is slow for large folders).
        /// </summary>
        /// <param name="folder">The folder</param>
        /// <returns>True if successful (or if the folder doesn't exist), false on error (never throws)</returns>
        public static bool EnsureAllAccess(String folder)
        {
            if (OperatingSystem.IsWindows())
                return AllowAllAccess(folder);
            try
            {
                var di = new DirectoryInfo(folder);
                if (!di.Exists)
                    return true;
                const UnixFileMode all = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
#pragma warning disable CA1416
                if ((di.UnixFileMode & all) == all)
                    return true;
#pragma warning restore CA1416
            }
            catch
            {
                return false;
            }
            return AllowAllAccess(folder);
        }


        /// <summary>
        /// Set up a folder for data: disable content indexing (see <see cref="DisableIndexing(string)"/>) and allow it to be accessed by everyone (see <see cref="AllowAllAccess(string)"/>)
        /// </summary>
        /// <param name="path">The folder</param>
        /// <returns>True if successful, false on error (never throws). On Linux false is returned if the default ACL can't be set ("setfacl" not installed), see <see cref="AllowAllAccess(string)"/></returns>
        public static bool SetupDataFolder(String path)
        {
            bool r = PathExt.AllowAllAccess(path);
            r &= PathExt.DisableIndexing(path);
            return r;
        }

        /// <summary>
        /// Get the directory name and file mask from a path (typically containing wild cards).
        /// Example: "D:\Temp\*.png" => "D:\Temp" and fileMask = "*.png".
        /// Handles cases like having no directory (uses Environment.CurrentDirectory), ex: "*.png", "..\*.txt", ".\*.exe", "Sub\*.jpg" and so on.
        /// Only the separators of the OS that the process runs on are used ('\', '/' and ':' on Windows, '/' on Linux, where ex: "Sub\*.jpg" is a mask in the current directory, '\' being a valid file name char).
        /// </summary>
        /// <param name="pathWithMask">Path (directory and file mask), ex: "D:\Temp\*.png"</param>
        /// <param name="fileMask">Will be filled in with the file mask</param>
        /// <returns>Will return the rooted (full) directory part of the path, the directory doesn't have to exist (it may end with a directory separator)</returns>
        /// <exception cref="ArgumentNullException"><paramref name="pathWithMask"/> is null (debug builds only; release builds throw a <see cref="NullReferenceException"/>).</exception>
        /// <exception cref="ArgumentException">The directory part is invalid (ex: contains a '\0').</exception>
        /// <exception cref="PathTooLongException">The directory part is too long.</exception>
        public static String GetDirectoryAndMask(String pathWithMask, out String fileMask)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(pathWithMask);
#endif//DEBUG
            var x = pathWithMask.AsSpan().LastIndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, Path.VolumeSeparatorChar) + 1;
            var dir = pathWithMask.Substring(0, x);
            if (!Path.IsPathRooted(dir))
            {
                var e = Environment.CurrentDirectory;
                dir = dir.Length == 0 ? e : Path.Combine(e, dir);
            }
            dir = new DirectoryInfo(dir).FullName;
            fileMask = pathWithMask.Substring(x);
            return dir;
        }




        /// <summary>
        /// Validate that a string is a valid path to a filename and optionally that it exist
        /// </summary>
        /// <param name="filenameAndPath">The (relative or absolute) path to a file</param>
        /// <param name="mustExist">If true, the file must also exist (a directory is not a file)</param>
        /// <returns>False if null, empty, an url (contains "://"), an invalid path or if the file must exist and doesn't, else true (never throws)</returns>
        public static bool IsValidPathToFile(String filenameAndPath, bool mustExist = false)
        {
            if (String.IsNullOrEmpty(filenameAndPath))
                return false;
            if (filenameAndPath.FastIndexOf("://") >= 0)
                return false;
            //  TODO: Make smarter
            try
            {
                var fi = new FileInfo(filenameAndPath);
                return mustExist ? fi.Exists : true;
            }
            catch
            {
                return false;
            }
        }

    }

    /// <summary>
    /// Returned (not thrown) by <see cref="PathExt.TryDeleteDirectory(string, bool, int, int)"/> and <see cref="PathExt.TryDeleteDirectoryAsync(string, bool, int, int)"/> when only empty directories should be deleted and the directory isn't empty
    /// </summary>
    public sealed class DirectoryNotEmptyException : Exception
    {
        /// <summary>
        /// Create a new exception
        /// </summary>
        /// <param name="directory">The directory that isn't empty</param>
        public DirectoryNotEmptyException(String directory) : base("The directory " + directory.ToFolder() + " is not empty")
        {
            Directory = directory;
        }

        /// <summary>
        /// The directory that isn't empty
        /// </summary>
        public readonly String Directory;
    }

}