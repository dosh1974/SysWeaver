using System;
using System.Linq;

namespace SysWeaver.Net
{
    /// <summary>
    /// Parameters for <see cref="FileHttpServerModule"/>.
    /// </summary>
    public class FileHttpServerModuleParams
    {
        /// <summary>
        /// All configured folders, one per line.
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => String.Concat(
            nameof(Folders), ":\n    ", Folders == null ? "null" : String.Join("\n    ", Folders.Select(x => x == null ? "null" : String.Join(x.ToString(), '{', '}'))));

        /// <summary>
        /// The folders to serve files from (folders whose disc folder doesn't exist are ignored).
        /// </summary>
        public FileHttpServerModuleFolder[] Folders;

        /// <summary>
        /// Enable performance monitoring
        /// </summary>
        public bool PerMon = true;

        /// <summary>
        /// If positive, request handler lookups (url to file) are cached for this number of seconds (0 or negative disables the cache).
        /// Note: the cache maps urls to files, file contents are not cached here, a file that is added / removed on disc may take this long to be noticed.
        /// </summary>
        public int CacheSeconds = 5;

        /// <summary>
        /// If true, a url must name a file and its folders in the letter case they have on disc, else nothing is served (a 404), also where the
        /// file system ignores the case (Windows, macOS): a link in the wrong case (ex: "app/home.html" for "app/Home.html") fails while developing
        /// as it would when deployed on Linux. If false, the file system decides (on Windows any case finds the file).
        /// The default is true in DEBUG builds, else false.
        /// Where the file system is case sensitive (Linux) nothing is checked. Elsewhere only a url that found a file is checked, once per
        /// <see cref="CacheSeconds"/> (the handler lookups are cached per url, in its letter case), against the names of its folders, which are
        /// read once and kept as long (read per check when <see cref="CacheSeconds"/> isn't positive).
        /// </summary>
        public bool CaseSensitive =
#if DEBUG
            true;
#else
            false;
#endif

    }


}
