using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public sealed partial class BlenderService
    {
        /// <summary>
        /// The folder where operations write their files (one sub folder per operation), before they are stored.
        /// In the temp folder: the app folders have braces in their names ("{guid}"), that Blender expands as path templates in output paths.
        /// </summary>
        static readonly String WorkRoot = Path.Combine(Path.GetTempPath(), "SysWeaverBlenderWork");

        /// <summary>
        /// Files that are left in the work folders (ex: the service stopped during an operation) are deleted after this time
        /// </summary>
        static readonly TimeSpan WorkMaxAge = TimeSpan.FromDays(1);

        String OutputFolderName;
        String SceneFolderName;
        String OutputWebFolder;
        String OutputAuth;
        long MaxUserStorageFileSize;
        TimeSpan MaxAge;

        /// <summary>
        /// The disc folders where files are stored when there is no user storage (one per app folder)
        /// </summary>
        IReadOnlyList<String> OutputFolders;

        /// <summary>
        /// The user storage, null if none
        /// </summary>
        IUserStorageService UserStorage;

        /// <summary>
        /// The file module that serves the output folders, null if none
        /// </summary>
        FileHttpServerModule FileModule;

        /// <summary>
        /// The folders added to <see cref="FileModule"/>
        /// </summary>
        FileHttpServerModuleFolder[] AddedFolders;

        long PrunedFiles;

        readonly Object FileModuleLock = new Object();

        void InitFiles(BlenderParams p)
        {
            OutputFolderName = SafeFolderName(p.OutputFolderName, "BlenderOutput");
            SceneFolderName = SafeFolderName(p.SceneFolderName, "BlenderScenes");
            OutputWebFolder = (p.OutputWebFolder ?? "").Trim('/');
            if (OutputWebFolder.Length <= 0)
                OutputWebFolder = "blender/files";
            OutputAuth = p.OutputAuth;
            MaxAge = TimeSpan.FromDays(Math.Max(1, p.MaxAgeDays));
            var of = Folders.AllAppFolders.Select(x => Path.Combine(x, OutputFolderName)).ToArray();
            foreach (var x in of)
                PathExt.EnsureFolderExist(x);
            OutputFolders = of;
        }

        static String SafeFolderName(String name, String def)
        {
            name = name?.Trim();
            if (String.IsNullOrEmpty(name) || (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) || (name == ".") || (name == ".."))
                return def;
            return name;
        }

        /// <summary>
        /// Serve the output folders using a file module (removed from the previous one), null to stop serving.
        /// </summary>
        /// <param name="fm">The file module, null for none</param>
        /// <param name="onlyIfNone">If true, nothing is done if a file module is already used</param>
        void SetFileModule(FileHttpServerModule fm, bool onlyIfNone = false)
        {
            lock (FileModuleLock)
            {
                var prev = FileModule;
                if (onlyIfNone && (prev != null))
                    return;
                if (ReferenceEquals(prev, fm))
                    return;
                var added = AddedFolders;
                if ((prev != null) && (added != null))
                {
                    foreach (var x in added)
                        prev.RemoveFolder(x);
                }
                AddedFolders = null;
                Volatile.Write(ref FileModule, null);
                if (fm == null)
                    return;
                List<FileHttpServerModuleFolder> folders = new();
                foreach (var x in OutputFolders)
                {
                    var f = new FileHttpServerModuleFolder
                    {
                        DiscFolder = x,
                        WebFolder = OutputWebFolder,
                        Auth = OutputAuth,
                        //  The access time is used to delete old files
                        UpdateAccessTime = true,
                        IsDynamic = true,
                        AssumePreCompressed = false,
                        ClientCacheDuration = 3600,
                        RequestCacheDuration = 0,
                    };
                    if (fm.AddFolder(f))
                        folders.Add(f);
                }
                AddedFolders = folders.ToArray();
                Volatile.Write(ref FileModule, fm);
            }
        }

        /// <summary>
        /// Files that refers to other files in the same folder (they must be kept together)
        /// </summary>
        static readonly IReadOnlySet<String> MultiFileFormats = ReadOnlyData.Set(StringComparer.OrdinalIgnoreCase, ".gltf", ".obj", ".usda");

        /// <summary>
        /// Store the files created by an operation, in the user storage of the user if possible, else in the output folder.
        /// </summary>
        /// <param name="request">The request (identifies the user)</param>
        /// <param name="work">The folder with the created files</param>
        /// <param name="opId">The operation id (used as a folder name in the output folder)</param>
        /// <returns>The urls of the stored files</returns>
        async Task<String[]> StoreFiles(HttpServerRequest request, String work, String opId)
        {
            if (!Directory.Exists(work))
                return [];
            var files = Directory.GetFiles(work, "*", SearchOption.AllDirectories);
            if (files.Length <= 0)
                return [];
            Array.Sort(files, StringComparer.Ordinal);
            var urls = new List<String>(files.Length);
            var remaining = new List<String>(files.Length);
            var us = Volatile.Read(ref UserStorage);
            //  A file set that refers to other files (ex: a gltf and its bin) must be kept in the same folder
            var keepTogether = (files.Length > 1) && files.Any(x => MultiFileFormats.Contains(Path.GetExtension(x)));
            //  In an AI chat (or over MCP) the files are moved to its file store: the disc files stay on disc, a file set stays in one folder
            var tc = request?.Properties != null && request.Properties.TryGetValue(OpenAiToolExt.RequestAiToolContext, out var tco) ? tco as IAiToolContext : null;
            var store = tc?.FileStore;
            if (store != null)
            {
                if (keepTogether)
                {
                    var main = files.First(x => MultiFileFormats.Contains(Path.GetExtension(x)));
                    return await store.AddDiscFolder(Path.GetFileNameWithoutExtension(main), work, true, false, "Blender").ConfigureAwait(false);
                }
                foreach (var f in files)
                    urls.Add(await store.AddDiscFile(Path.GetFileName(f), f, true, false, "Blender").ConfigureAwait(false));
                return urls.ToArray();
            }
            if ((us != null) && (request.Session?.Auth != null) && !keepTogether)
            {
                foreach (var f in files)
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Length <= MaxUserStorageFileSize)
                        {
                            var data = await File.ReadAllBytesAsync(f).ConfigureAwait(false);
                            var url = await us.StorePrivateFile(request, fi.Name, data).ConfigureAwait(false);
                            if (!String.IsNullOrEmpty(url))
                            {
                                urls.Add(MakeAbsolute(request, url));
                                continue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Manager?.AddMessage("Blender: failed to store " + Path.GetFileName(f).ToQuoted() + " in the user storage, using the output folder", ex, MessageLevels.Warning);
                    }
                    remaining.Add(f);
                }
            }
            else
            {
                remaining.AddRange(files);
            }
            if (remaining.Count <= 0)
                return urls.ToArray();
            var dest = Path.Combine(Folders.SelectFolder(OutputFolders, opId), opId);
            var now = DateTime.UtcNow;
            var prefix = String.Concat(GetPrefix(request), OutputWebFolder, "/", opId, "/");
            foreach (var f in remaining)
            {
                var rel = Path.GetRelativePath(work, f);
                var target = Path.Combine(dest, rel);
                PathExt.EnsureFolderExist(Path.GetDirectoryName(target));
                File.Move(f, target, true);
                try
                {
                    File.SetLastAccessTimeUtc(target, now);
                }
                catch
                {
                }
                urls.Add(prefix + String.Join('/', rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(Uri.EscapeDataString)));
            }
            if (Volatile.Read(ref FileModule) == null)
                Manager?.AddMessage("Blender: files are stored in " + dest.ToQuoted() + " but there is no FileHttpServerModule that serves them", MessageLevels.Warning);
            return urls.ToArray();
        }

        /// <summary>
        /// The server prefix of a request (ex: "https://host:port/"), empty if unknown
        /// </summary>
        static String GetPrefix(HttpServerRequest request)
        {
            var p = request.Prefix;
            if (String.IsNullOrEmpty(p))
                return "/";
            return p.EndsWith('/') ? p : p + '/';
        }

        /// <summary>
        /// Make a local url (relative to the server root) absolute
        /// </summary>
        static String MakeAbsolute(HttpServerRequest request, String url)
            => Uri.TryCreate(url, UriKind.Absolute, out _) ? url : String.Concat(GetPrefix(request), url.TrimStart('/'));

        static void TouchAccessTime(String file)
        {
            try
            {
                if (File.Exists(file))
                    File.SetLastAccessTimeUtc(file, DateTime.UtcNow);
            }
            catch
            {
            }
        }

        static void TryDeleteFolder(String folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
            catch
            {
            }
        }

        /// <summary>
        /// The file types a tool call can give Blender by url (<see cref="SaveInput"/>): images, model files and numpy data (no .blend: it can carry scripts)
        /// </summary>
        internal static readonly IReadOnlySet<String> InputExtensions = new HashSet<String>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".tga", ".bmp", ".tif", ".tiff", ".exr", ".hdr", ".glb", ".gltf", ".obj", ".mtl", ".fbx", ".stl", ".ply", ".svg", ".npz",
        };

        /// <summary>
        /// The largest file a tool call can give Blender by url (100 MB)
        /// </summary>
        internal const int MaxInputBytes = 100 << 20;

        /// <summary>
        /// Write a file that a tool call gives by url to a local folder Blender can read (a folder of its own in the work folders, deleted with
        /// them after <see cref="WorkMaxAge"/>)
        /// </summary>
        /// <param name="fileName">The file name (letters, digits, '-', '_' and '.' only)</param>
        /// <param name="data">The file's bytes</param>
        /// <returns>The local path, with '/' separators (for Python)</returns>
        internal static async Task<String> SaveInput(String fileName, ReadOnlyMemory<byte> data)
        {
            var folder = Path.Combine(WorkRoot, "inputs", Guid.NewGuid().ToString("N"));
            PathExt.EnsureFolderExist(folder);
            var path = Path.Combine(folder, fileName);
            await File.WriteAllBytesAsync(path, data.ToArray()).ConfigureAwait(false);
            return path.Replace('\\', '/');
        }

        /// <summary>
        /// Delete output files and scenes that haven't been accessed for <see cref="BlenderParams.MaxAgeDays"/> days, and old files in the work folders (periodic task).
        /// </summary>
        bool PruneOldFiles()
        {
            var now = DateTime.UtcNow;
            var old = now - MaxAge;
            long count = 0;
            foreach (var root in Folders.AllAppFolders)
            {
                count += PruneFolder(Path.Combine(root, OutputFolderName), old);
                count += PruneFolder(Path.Combine(root, SceneFolderName), old);
            }
            count += PruneFolder(WorkRoot, now - WorkMaxAge);
            if (count > 0)
            {
                Interlocked.Add(ref PrunedFiles, count);
                Manager?.AddMessage(String.Concat("Blender: deleted ", count.ToString(), " old files"), MessageLevels.Debug);
            }
            return true;
        }

        /// <summary>
        /// Delete all files in a folder (recursively) that haven't been accessed since a time, then all empty sub folders.
        /// </summary>
        /// <param name="folder">The folder (not deleted)</param>
        /// <param name="old">Files last accessed before this time are deleted</param>
        /// <returns>The number of deleted files</returns>
        static long PruneFolder(String folder, DateTime old)
        {
            var di = new DirectoryInfo(folder);
            if (!di.Exists)
                return 0;
            long count = 0;
            try
            {
                foreach (var f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (f.LastAccessTimeUtc >= old)
                            continue;
                        f.Delete();
                        ++count;
                    }
                    catch
                    {
                    }
                }
                //  Deepest folders first, so that a folder whose sub folders are all deleted is deleted too
                foreach (var d in di.EnumerateDirectories("*", SearchOption.AllDirectories).OrderByDescending(x => x.FullName.Length).ToArray())
                {
                    try
                    {
                        if (!d.EnumerateFileSystemInfos().Any())
                            d.Delete();
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            return count;
        }

    }

}
