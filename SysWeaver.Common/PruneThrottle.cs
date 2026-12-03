using System;
using System.IO;

namespace SysWeaver
{
    /// <summary>
    /// Limits how often a cache folder is pruned, shared by all processes using a marker file in the folder (the last write time of the marker is the last prune).
    /// </summary>
    /// <remarks>
    /// Pruning a large cache folder means enumerating every file in it, many short lived processes (ex: build tools) using the same cache
    /// would otherwise spend most of their time pruning the same folder at exit.
    /// The claim isn't atomic: processes racing for an expired marker may all prune, that is harmless (deletes of already deleted files are ignored).
    /// </remarks>
    public static class PruneThrottle
    {
        /// <summary>
        /// The name of the marker file, starts with a dot so that it never looks like a cache entry (hash names and meta data names).
        /// </summary>
        public const String MarkerName = ".last_prune";

        /// <summary>
        /// The default minimum time between prunes of a folder.
        /// </summary>
        public static readonly TimeSpan DefaultInterval = TimeSpan.FromHours(1);

        /// <summary>
        /// Claim the right to prune a folder, returns false if the folder was pruned (by any process) less than <paramref name="minInterval"/> ago.
        /// A successful claim marks the folder as pruned now.
        /// </summary>
        /// <param name="folder">The folder to prune</param>
        /// <param name="minInterval">The minimum time between prunes, defaults to <see cref="DefaultInterval"/></param>
        /// <returns>True if the caller should prune the folder now</returns>
        public static bool TryClaim(String folder, TimeSpan? minInterval = null)
        {
            var interval = minInterval ?? DefaultInterval;
            var marker = Path.Combine(folder, MarkerName);
            try
            {
                var fi = new FileInfo(marker);
                var now = DateTime.UtcNow;
                if (!fi.Exists)
                {
                    try
                    {
                        using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                        {
                        }
                        return true;
                    }
                    catch (IOException) when (File.Exists(marker))
                    {
                        //  Another process created it just now (and is pruning)
                        return false;
                    }
                }
                var last = fi.LastWriteTimeUtc;
                //  A marker in the future (clock changed) is treated as expired
                if ((last <= now) && ((now - last) < interval))
                    return false;
                fi.LastWriteTimeUtc = now;
                return true;
            }
            catch
            {
                //  Can't use a marker (ex: no write access), prune as if there was no throttling (deletes are likely to fail as well)
                return true;
            }
        }
    }
}
