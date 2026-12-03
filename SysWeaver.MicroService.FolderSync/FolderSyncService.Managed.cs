using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.FolderSync;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{
    public partial class FolderSyncService
    {


        async Task<Exception> InternalActivate(ManagedFolder folder, String target, String from, HttpServerRequest context)
        {
            if (!SystemLock.TryGet("ActLock" + from, out var lck))
                return new Exception("Folder \"" + from + "\" is in use, try later!");
            using var _ = lck;
            if (folder.Compress)
            {
                //  De-compress stored
                var compact = from + ContentDependentChunking.DotFileExt;
                if (File.Exists(compact))
                {
                    var ex2 = (await TryExpandFolderLog(compact).ConfigureAwait(false)).Item1;
                    if (ex2 != null)
                        return ex2;
                }
            }
            var destFolder = folder.DestPath;
            var swap = folder.OnSwapAsync;
            if (swap != null)
            {
                //  An external swap (ex: a self update), everything is done by the handler (no compression of the backup, that can be done later)
                Task<Exception> ext;
                try
                {
                    var t = Path.TrimEndingDirectorySeparator(target);
                    ext = swap(folder.Name, t, FolderSyncer.GetBakName(t), Path.TrimEndingDirectorySeparator(from));
                }
                catch (Exception ex2)
                {
                    return ex2;
                }
                if (ext != null)
                {
                    Exception ex4;
                    try
                    {
                        ex4 = await ext.ConfigureAwait(false);
                    }
                    catch (Exception ex2)
                    {
                        ex4 = ex2;
                    }
                    if (ex4 == null)
                        Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}The activation of \"{from}\" as \"{target}\" was handed over to an external swap");
                    context?.Server.InvalidateCache();
                    return ex4;
                }
            }
            var a = folder.OnDeactivateAsync;
            if (a != null)
            {
                try
                {
                    var ex3 = await a(folder.Name, destFolder, RunCommand).ConfigureAwait(false);
                    if (ex3 != null)
                        return ex3;
                }
                catch (Exception ex2)
                {
                    return ex2;
                }
            }
            var bakName = FolderSyncer.GetBakName(target);
            //  A stopped process can hold on to it's files (images, logs) for a while, retry for up to ~20 seconds
            var ex = await PathExt.TryFolderSwapAsync(target, bakName, from, SwapRetryCount, SwapRetryDelayMs).ConfigureAwait(false);
            if (ex == null)
            {
                new DirectoryInfo(target).LastAccessTimeUtc = DateTime.UtcNow;
                Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}Backed up \"{target}\" to \"{bakName}\" and replaced it with \"{from}\"");
            }
            else
            {
                Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}Failed to backup \"{target}\" to \"{bakName}\" and didn't replace it with \"{from}\"", ex);
            }
            a = folder.OnActivateAsync;
            if (a != null)
            {
                try
                {
                    var ex3 = await a(folder.Name, destFolder, RunCommand).ConfigureAwait(false);
                    if (ex3 != null)
                        return ex3;
                }
                catch (Exception ex2)
                {
                    return ex2;
                }
            }
            context.Server.InvalidateCache();

            if (folder.Compress)
            {
                //  Compress stored
                var ex2 = await TryCompressFolderLog(bakName).ConfigureAwait(false);
                if (ex2 != null)
                    return ex2;
            }

            return ex;
        }

        /// <summary>
        /// Number of times to try to swap in a new folder on activation
        /// </summary>
        const int SwapRetryCount = 100;

        /// <summary>
        /// The delay in milli seconds between swap attempts on activation
        /// </summary>
        const int SwapRetryDelayMs = 200;

        static Object AuditInputFilter_SyncFolder(long id, HttpServerRequest request, Object obj)
        {
            var i = obj as ManagedFolderSyncRequest;
            if (i == null)
                return null;
            return new FolderSyncRequestAudit
            {
                FileCount = i.Files?.Length ?? 0,
                Folder = i.Folder,
                UseFolder = i.UseFolder,
                Machine = i.Machine,
                Comment = i.Comment,
            };
        }

        static Object AuditOutputFilter_SyncFolder(long id, HttpServerRequest request, Object obj)
        {
            var i = obj as ManagedFolderDiff;
            if (i == null)
                return null;
            return new FolderSyncResponseAudit
            {
                FileCount = i.Files?.Length ?? 0,
                FolderCode = i.FolderCode,
                Cdc = i.Cdc,
            };
        }

        readonly ExceptionTracker Exs = new ExceptionTracker();

        /// <summary>
        /// Upload a file
        /// </summary>
        /// <param name="jobId"></param>
        /// <param name="filename"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        async Task<bool> UploadFile(String jobId, String filename, HttpServerRequest context)
        {
            if (!SyncJobs.TryGetValue(jobId, out Sync sync))
                throw new Exception("Invalid sync job!");
            sync.Touch();
            var target = sync.Target;
            if (!context.Session.IsValid(target.Auth))
                throw new Exception("Not authorized!");
            var fileKey = filename.FastToLower();
            if (!sync.Files.TryGetValue(fileKey, out var file))
                throw new Exception("Invalid filename!");
            if (Interlocked.CompareExchange(ref file.InProgress, 1, 0) != 0)
                throw new Exception("File is already being uploaded!");

            ICompType cmp = null;
            var compression = context.GetReqHeader("Content-Encoding");
            if (!String.IsNullOrEmpty(compression))
            {
                cmp = CompManager.GetFromHttp(compression);
                if (cmp == null)
                    throw new Exception("Unsupported compression method");
            }
            var data = context.InputStream;
            if (!PathExt.TryCombineRelative(out var dest, sync.DestPath, file.Name))
                throw new Exception("Invalid file name!");
            Interlocked.Increment(ref sync.FileInProgess);
            try
            {

                var ex = await PathExt.EnsureCanWriteFileAsync(dest).ConfigureAwait(false);
                if (ex != null)
                    throw ex;
                //  FileMode.Create is denied for an existing read only, hidden or system file (Windows)
                PathExt.ClearBlockingFileAttributes(dest);
                using (var destStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                {
                    if (cmp == null)
                    {
                        await data.CopyToAsync(destStream).ConfigureAwait(false);
                    }
                    else
                    {
                        await cmp.DecompressAsync(data, destStream).ConfigureAwait(false);
                    }
                    Interlocked.Add(ref sync.UploadSize, destStream.Position);
                }
                Interlocked.Add(ref sync.NetworkSize, context.ReqContentLength);
                Interlocked.Increment(ref sync.UploadCount);
                sync.Touch();
                new FileInfo(dest).LastWriteTimeUtc = file.LastModified;
                sync.Files.TryRemove(fileKey, out var __);
                return await CompleteUpdate(sync, jobId, context).ConfigureAwait(false);
            }
            catch (Exception exx)
            {
                await PathExt.TryDeleteFileAsync(dest).ConfigureAwait(false);
                Interlocked.Exchange(ref file.InProgress, 0);
                Exs.OnException(exx);
                Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] File upload failed, to folder \"{target.Name}\"", exx);
                sync.Files.TryRemove(fileKey, out var __);
                await CompleteUpdate(sync, jobId, context, true).ConfigureAwait(false);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref sync.FileInProgess);
            }
        }


        Task<bool> CompleteUpdate(Sync sync, String jobId, HttpServerRequest context, bool isError = false)
        {
            if (!sync.Files.IsEmpty)
                return TaskExt.TrueTask;
            if (sync.Files.Count > 0)
                return TaskExt.TrueTask;
            if (Interlocked.CompareExchange(ref sync.DoExit, 1, 0) != 0)
                return TaskExt.TrueTask;
            return Finalize(jobId, sync, context, isError);
        }

        /// <summary>
        /// Upload a file using Cdc chunks
        /// </summary>
        /// <param name="jobId"></param>
        /// <param name="filename"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        async Task<ReadOnlyMemory<Byte>> UploadCdcFile(String jobId, String filename, HttpServerRequest context)
        {
            if (!SyncJobs.TryGetValue(jobId, out Sync sync))
                throw new Exception("Invalid sync job!");
            sync.Touch();
            var target = sync.Target;
            if (!context.Session.IsValid(target.Auth))
                throw new Exception("Not authorized!");
            var fileKey = filename.FastToLower();
            if (!sync.Files.TryGetValue(fileKey, out var file))
                throw new Exception("Invalid filename!");
            if (Interlocked.CompareExchange(ref file.InProgress, 1, 0) != 0)
                throw new Exception("File is already being uploaded!");
            if (!PathExt.TryCombineRelative(out var dest, sync.DestPath, file.Name))
                throw new Exception("Invalid file name!");
            Interlocked.Increment(ref sync.FileInProgess);
            try
            {
                var hashData = await context.InputStream.ReadAllMemoryAsync().ConfigureAwait(false);
                var hashDataLen = hashData.Length;
                var hashSize = CdcProps.Default.HashSize;
                var hashCount = hashDataLen / hashSize;
                var maxMissingLen = (hashCount + 7) >> 3;
                var missingMap = new Byte[maxMissingLen];
                bool anyMissing = false;
                int chunkIndex = 0;
                for (int i = 0; i < hashDataLen; i += hashSize, ++chunkIndex)
                {
                    var hashMem = hashData.Slice(i, hashSize);
                    if (!ContentDependentChunking.ValidateChunk(hashMem.Span))
                    {
                        anyMissing = true;
                        if (sync.MissingChunks.TryAdd(hashMem, 0))
                        {
                            missingMap[chunkIndex >> 3] |= (Byte)(1 << (chunkIndex & 7));
                            Interlocked.Increment(ref sync.NewChunkCount);
                        }
                    }
                }
                Interlocked.Add(ref sync.ChunkCount, hashCount);
                if (anyMissing)
                {
                    file.CdcChunks = hashData;
                    var l = maxMissingLen;
                    while (l > 0)
                    {
                        --l;
                        if (missingMap[l] != 0)
                        {
                            ++l;
                            break;
                        }
                    }
                    if (l <= 0)
                        return ReadOnlyMemory<Byte>.Empty;
                    if (l == maxMissingLen)
                        return missingMap;
                    return new ReadOnlyMemory<Byte>(missingMap, 0, l);
                }
                var ex = await PathExt.EnsureCanWriteFileAsync(dest).ConfigureAwait(false);
                if (ex != null)
                    throw ex;
                //  FileMode.Create is denied for an existing read only, hidden or system file (Windows)
                PathExt.ClearBlockingFileAttributes(dest);
                using (var destStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                {
                    for (int i = 0; i < hashDataLen; i += hashSize)
                    {
                        var l = await ContentDependentChunking.TryDecompressChunk(destStream, hashData.Slice(i, hashSize).Span).ConfigureAwait(false);
                        if (l <= 0)
                            throw new Exception("Failed to decompress existing chunk! " + hashData.Slice(i, hashSize).Span.ToHexString());
                    }
                    Interlocked.Add(ref sync.UploadSize, destStream.Position);
                }
                Interlocked.Add(ref sync.NetworkSize, context.ReqContentLength);
                Interlocked.Increment(ref sync.UploadCount);
                sync.Touch();
                new FileInfo(dest).LastWriteTimeUtc = file.LastModified;
                sync.Files.TryRemove(fileKey, out var __);
                await CompleteUpdate(sync, jobId, context).ConfigureAwait(false);
                return ReadOnlyMemory<Byte>.Empty;
            }
            catch (Exception exx)
            {
                await PathExt.TryDeleteFileAsync(dest).ConfigureAwait(false);
                Interlocked.Exchange(ref file.InProgress, 0);
                Exs.OnException(exx);
                Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] File upload failed, fo folder \"{target.Name}\"", exx);
                sync.Files.TryRemove(fileKey, out var __);
                await CompleteUpdate(sync, jobId, context, true).ConfigureAwait(false);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref sync.FileInProgess);
            }


        }


        /// <summary>
        /// Upload the Cdc chunks required to create all files
        /// </summary>
        /// <param name="jobId"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        async Task<bool> UploadCdcChunks(String jobId, HttpServerRequest context)
        {
            if (!SyncJobs.TryGetValue(jobId, out Sync sync))
                throw new Exception("Invalid sync job!");
            sync.Touch();
            var target = sync.Target;
            if (!context.Session.IsValid(target.Auth))
                throw new Exception("Not authorized!");
            Interlocked.Increment(ref sync.FileInProgess);
            try
            {
                long added = await ContentDependentChunking.AddChunkList(context.InputStream).ConfigureAwait(false);
                if (added < 0)
                    throw new Exception("Failed to add missing chunks!");
                var rl = context.ReqContentLength;
                Interlocked.Add(ref sync.NetworkSize, rl);
                Interlocked.Add(ref sync.NewChunkSize, rl);
                if (Interlocked.Add(ref sync.SavedChunks, added) != sync.NewChunkCount)
                    return true;
                var hashSize = CdcProps.Default.HashSize;
                var exceptions = await sync.Files.ToList().ConvertAsyncValue(async fileX =>
                {
                    var fileKey = fileX.Key;
                    var file = fileX.Value;
                    var hashData = file.CdcChunks;
                    if (hashData.IsEmpty)
                        return null;
                    if (!PathExt.TryCombineRelative(out var dest, sync.DestPath, file.Name))
                        throw new Exception("Invalid file name!");
                    try
                    {
                        var ex = await PathExt.EnsureCanWriteFileAsync(dest).ConfigureAwait(false);
                        if (ex != null)
                            throw ex;
                        //  FileMode.Create is denied for an existing read only, hidden or system file (Windows)
                        PathExt.ClearBlockingFileAttributes(dest);
                        var hashDataLen = hashData.Length;
                        using (var destStream = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                        {
                            for (int i = 0; i < hashDataLen; i += hashSize)
                            {
                                String hash = hashData.Slice(i, hashSize).Span.ToHexString();
                                var l = await ContentDependentChunking.TryDecompressChunk(destStream, hash).ConfigureAwait(false);
                                if (l <= 0)
                                    throw new Exception("Failed to decompress chunk from cache! " + hashData.Slice(i, hashSize).Span.ToHexString());
                            }
                            Interlocked.Add(ref sync.UploadSize, destStream.Position);
                        }
                        new FileInfo(dest).LastWriteTimeUtc = file.LastModified;
                        Interlocked.Increment(ref sync.UploadCount);
                        return null;
                    }
                    catch (Exception exx)
                    {
                        await PathExt.TryDeleteFileAsync(dest).ConfigureAwait(false);
                        Interlocked.Exchange(ref file.InProgress, 0);
                        Exs.OnException(exx);
                        Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] File upload failed, Cdc to folder \"{target.Name}\"", exx);
                        return exx;
                    }
                    finally
                    {
                        sync.Files.TryRemove(fileKey, out var __);
                    }
                }).ConfigureAwait(false);
                sync.Touch();
                var e = exceptions.FirstOrDefault(x => x != null);
                if (e != null)
                    throw e;
                return await CompleteUpdate(sync, jobId, context).ConfigureAwait(false);
            }
            catch (Exception exx)
            {
                Exs.OnException(exx);
                Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] File upload failed, to folder \"{target.Name}\"", exx);
                await CompleteUpdate(sync, jobId, context, true).ConfigureAwait(false);
                throw;
            }
            finally
            {
                Interlocked.Decrement(ref sync.FileInProgess);
            }
        }



        /// <summary>
        /// Finalize a sync job (write the manifest and activate or store the uploaded folder).
        /// </summary>
        /// <returns>True</returns>
        /// <exception cref="Exception">The folder couldn't be activated or stored, the exception is passed on to the client (that made the last upload request)</exception>
        async Task<bool> Finalize(String jobId, Sync sync, HttpServerRequest context, bool isError = false)
        {
            var dest = sync.DestPath;
            var target = sync.Target;
            bool reported = false;
            try
            {
                if (isError)
                {
                    Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync job failed for folder \"{target.Name}\"");
                }
                else
                {
                    Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Writing sync job manifest for \"{target.Name}\"");
                    await WriteManifest(target, sync.R, dest, sync.CopyCount, sync.CopySize, sync.UploadCount, sync.UploadSize, sync.NetworkSize, sync.User, sync.Start).ConfigureAwait(false);
                    if (sync.UseFolder)
                    {
                        var exx = await InternalActivate(target, target.DestPath, dest, context).ConfigureAwait(false);
                        if (exx == null)
                        {
                            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Activated folder \"{target.Name}\"");
                        }
                        else
                        {
                            Exs.OnException(exx);
                            Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync failed, activating folder \"{target.Name}\"", exx);
                            reported = true;
                            throw new Exception($"Sync failed, activating folder \"{target.Name}\": {exx.Message}", exx);
                        }
                    }
                    else
                    {
                        var bakFolder = String.Concat(dest.TrimEnd(Path.DirectorySeparatorChar), "_", jobId);
                        var exx = await PathExt.TryMoveFolderAsync(dest, bakFolder).ConfigureAwait(false);
                        if (exx == null)
                        {
                            new DirectoryInfo(bakFolder).LastAccessTimeUtc = DateTime.UtcNow;
                            context.Server.InvalidateCache();
                            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Synced folder \"{target.Name}\"");
                        }
                        else
                        {
                            Exs.OnException(exx);
                            Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync failed, creating folder \"{target.Name}\"", exx);
                            reported = true;
                            throw new Exception($"Sync failed, creating folder \"{target.Name}\": {exx.Message}", exx);
                        }
                    }
                }
                return true;
            }
            catch (Exception exx)
            {
                if (!reported)
                {
                    Exs.OnException(exx);
                    Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync failed for folder \"{target.Name}\"", exx);
                }
                throw;
            }
            finally
            {
                SyncJobs.TryRemove(jobId, out var _);
                sync.D.Dispose();
            }
        }

        /// <summary>
        /// Touch a folder (setting its last access time to now)
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The chunk stats for a compressed file or null if no compressed file exist</returns>
        /// <exception cref="Exception"></exception>
        public async Task<CdcChunkStats> Touch(FolderSyncOperation r, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            var targetDir = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentDir = Path.GetDirectoryName(targetDir);
            var fullName = Path.Combine(parentDir, discFolder);
            if (!Directory.Exists(fullName))
                throw new Exception("Folder does not exist! " + fullName.ToQuoted());
            new DirectoryInfo(fullName).LastAccessTimeUtc = DateTime.UtcNow;
            fullName += ContentDependentChunking.DotFileExt;
            if (File.Exists(fullName))
                return await ContentDependentChunking.Verify(fullName, null, true).ConfigureAwait(false);
            return null;
        }

        /// <summary>
        /// Verify the integrity of a compressed folder and return some stats
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc</param>
        /// <param name="getExpandedSize">If true, decompress the chunks to get the expanded size.
        /// WARNING! This is much slower!</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The chunk stats for a compressed file or null if no compressed file exist</returns>
        /// <exception cref="Exception"></exception>
        public async Task<CdcChunkStats> Verify(FolderSyncOperation r, bool getExpandedSize, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!folder.Compress)
                throw new Exception("Folder doesn't support compression!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            var targetDir = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentDir = Path.GetDirectoryName(targetDir);
            var fullName = Path.Combine(parentDir, discFolder);
            if (!Directory.Exists(fullName))
                throw new Exception("Folder does not exist! " + fullName.ToQuoted());
            fullName += ContentDependentChunking.DotFileExt;
            if (File.Exists(fullName))
                return await ContentDependentChunking.Verify(fullName, null, false, getExpandedSize).ConfigureAwait(false);
            return null;
        }

        /// <summary>
        /// Expand a folder
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The chunk stats for a compressed file or null if no compressed file exist</returns>
        public async Task<CdcChunkStats> Expand(FolderSyncOperation r, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!folder.Compress)
                throw new Exception("Folder doesn't support compression!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            var targetDir = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentDir = Path.GetDirectoryName(targetDir);
            var fullName = Path.Combine(parentDir, discFolder);
            if (!Directory.Exists(fullName))
                throw new Exception("Folder does not exist! " + fullName.ToQuoted());
            fullName += ContentDependentChunking.DotFileExt;
            if (!File.Exists(fullName))
                return null;
            var stats = await TryExpandFolderLog(fullName).ConfigureAwait(false);
            var ex = stats.Item1;
            if (ex != null)
                throw ex;
            return stats.Item2;

        }

        /// <summary>
        /// Compress a folder
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the folder was compressed or false if it was already compressed</returns>
        public async Task<bool> Compress(FolderSyncOperation r, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!folder.Compress)
                throw new Exception("Folder doesn't support compression!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            var targetDir = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentDir = Path.GetDirectoryName(targetDir);
            var fullName = Path.Combine(parentDir, discFolder);
            if (!Directory.Exists(fullName))
                throw new Exception("Folder does not exist! " + fullName.ToQuoted());
            if (File.Exists(fullName + ContentDependentChunking.DotFileExt))
                return false;
            var ex = await TryCompressFolderLog(fullName).ConfigureAwait(false);
            if (ex != null)
                throw ex;
            return true;
        }

        /// <summary>
        /// Activate a folder: make a version of a managed folder (a sibling folder on disc) the active one.
        /// Fails if a folder sync is in progress, or if the version is already active or a temporary folder.
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc to activate</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the folder was activated (failures throw)</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth(FolderSyncParams.DefaultApiAuth)]
        [WebApiAudit("FolderSync")]
        public async Task<bool> Activate(FolderSyncOperation r, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            //  Validate 
            var path = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(path);
            var parent = Path.GetDirectoryName(path);
            var temp = name + "_Temp";
            var di = new DirectoryInfo(Path.Combine(parent, discFolder));
            if (!di.Exists)
                throw new Exception("Can't find disc folder!");
            discFolder = di.Name;
            if (discFolder.FastEquals(name))
                throw new Exception("Can't activate an active folder!");
            if (discFolder.FastStartsWith(temp))
                throw new Exception("Can't activate a temporary folder!");
            var ex = await InternalActivate(folder, path, di.FullName, context).ConfigureAwait(false);
            if (ex != null)
            {
                Exs.OnException(ex);
                Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}Failed to activate folder \"{folder.Name}\"", ex);
                throw ex;
            }
            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}Activated folder \"{folder.Name}\"");
            return true;
        }

        /// <summary>
        /// Remove a folder: delete a version of a managed folder (a sibling folder on disc).
        /// Fails if a folder sync is in progress, or if the version is the active one or a temporary folder.
        /// </summary>
        /// <param name="r">The managed folder and the name of the folder (version) on disc to delete</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True if the folder was deleted (failures throw)</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth(FolderSyncParams.DefaultApiAuth)]
        [WebApiAudit("FolderSync")]
        public async Task<bool> Remove(FolderSyncOperation r, HttpServerRequest context)
        {
            var discFolder = r.DiscFolder;
            if (!PathExt.IsValidFilename(discFolder))
                throw new Exception("Invalid disc folder!");
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var folder))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(folder.Auth))
                throw new Exception("Not authorized!");
            if (!SystemLock.TryGet(folder.LockName, out var lck))
                throw new Exception("A folder sync is in progress!");
            using var _x = lck;
            //  Validate 
            var path = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(path);
            var parent = Path.GetDirectoryName(path);
            var temp = name + "_Temp";
            var di = new DirectoryInfo(Path.Combine(parent, discFolder));
            if (!di.Exists)
                throw new Exception("Can't find disc folder!");
            discFolder = di.Name;
            if (discFolder.FastEquals(name))
                throw new Exception("Can't remove an active folder!");
            if (discFolder.FastStartsWith(temp))
                throw new Exception("Can't remove a temporary folder!");
            var ex = await PathExt.TryDeleteDirectoryAsync(di.FullName, false).ConfigureAwait(false);
            context.Server.InvalidateCache();
            if (ex != null)
                throw ex;
            return true;
        }

        const String ManifestName = "_FolderSync.txt";

        static String V(long value) => value.ToString("### ### ### ### ### ### ### ##0").TrimStart();

        void BuildManifest(ManagedFolder ff, String manifestName)
        {
            var start = DateTime.UtcNow;
            long totCount = 0;
            long totBytes = 0;
            String folder = Path.GetDirectoryName(manifestName);
            var di = new DirectoryInfo(folder);
            foreach (var f in di.GetFiles("*", SearchOption.AllDirectories))
            {
                ++totCount;
                totBytes += f.Length;
            }
            var end = DateTime.UtcNow;
            var duration = end - start;
            StringBuilder b = new StringBuilder();
            int tab = 16;
            b.Append("Start :".PadRight(tab)).AppendLine(start.ToString("O"));
            b.Append("End :".PadRight(tab)).AppendLine(end.ToString("O"));
            b.Append("Duration :".PadRight(tab)).AppendLine(duration.ToString());
            b.Append("Files :".PadRight(tab)).AppendLine(V(totCount));
            b.Append("Size :".PadRight(tab)).Append(V(totBytes)).AppendLine(" bytes");
            b.AppendLine("Comment :").AppendLine(totCount <= 0 ? "Initial empty folder" : "Re-constructed from exsiting or manually copied data");
            File.WriteAllText(manifestName, b.ToString());
        }

        async Task WriteManifest(ManagedFolder ff, ManagedFolderSyncRequest r, String folder, long copyCount, long copySize, long uploadCount, long uploadSize, long networkSize, String user, DateTime start)
        {
            var end = DateTime.UtcNow;
            var duration = end - start;
            var totCount = copyCount + uploadCount;
            var totBytes = copySize + uploadSize;
            StringBuilder b = new StringBuilder();
            int tab = 16;
            b.Append("Start :".PadRight(tab)).AppendLine(start.ToString("O"));
            b.Append("End :".PadRight(tab)).AppendLine(end.ToString("O"));
            b.Append("Duration :".PadRight(tab)).AppendLine(duration.ToString());
            b.Append("User :".PadRight(tab)).AppendLine(user ?? "-");
            b.Append("Machine :".PadRight(tab)).AppendLine(r.Machine ?? "-");
            b.Append("Files :".PadRight(tab)).AppendLine(V(totCount));
            b.Append("Size :".PadRight(tab)).Append(V(totBytes)).AppendLine(" bytes");
            b.Append("Copied :".PadRight(tab)).Append(V(copyCount)).Append(" [ ").Append((100M * (Decimal)copyCount / (Decimal)Math.Max(1, totCount)).ToString("0.00", CultureInfo.InvariantCulture)).AppendLine(" % ]");
            b.Append("Copied size :".PadRight(tab)).Append(V(copySize)).Append(" bytes [ ").Append((100M * (Decimal)copySize / (Decimal)Math.Max(1, totBytes)).ToString("0.00", CultureInfo.InvariantCulture)).AppendLine(" % ]");
            b.Append("Uploaded :".PadRight(tab)).Append(V(uploadCount)).Append(" [ ").Append((100M * (Decimal)uploadCount / (Decimal)Math.Max(1, totCount)).ToString("0.00", CultureInfo.InvariantCulture)).AppendLine(" % ]");
            b.Append("Uploaded size :".PadRight(tab)).Append(V(uploadSize)).Append(" bytes [ ").Append((100M * (Decimal)uploadSize / (Decimal)Math.Max(1, totBytes)).ToString("0.00", CultureInfo.InvariantCulture)).AppendLine(" % ]");
            b.Append("Network size :".PadRight(tab)).Append(V(networkSize)).Append(" bytes [ ").Append((100M * (Decimal)networkSize / (Decimal)Math.Max(1, uploadSize)).ToString("0.00", CultureInfo.InvariantCulture)).AppendLine(" % ]");
            var c = r.Comment;
            if (!String.IsNullOrEmpty(c))
                b.AppendLine("Comment :").AppendLine(c);
            await File.WriteAllTextAsync(Path.Combine(folder, ManifestName), b.ToString()).ConfigureAwait(false);

            var a = ff.OnNewFolderAsync;
            if (a != null)
            {
                try
                {
                    var ex3 = await a(ff.Name, folder, RunCommand).ConfigureAwait(false);
                    if (ex3 != null)
                        Exs.OnException(ex3);
                }
                catch (Exception ex2)
                {
                    Exs.OnException(ex2);
                }
            }
        }

        static readonly IReadOnlyDictionary<String, Action<ManagedFolderData, String, String[], int>> ManifestParsers = new Dictionary<String, Action<ManagedFolderData, String, String[], int>>(StringComparer.Ordinal)
        {
            { "end", (data, value, l, i) => data.Uploaded = DateTime.Parse(value).ToUniversalTime() },
            { "files", (data, value, l, i) => data.Count = long.Parse(value.Replace(" ", "")) },
            { "size", (data, value, l, i) => data.Size = long.Parse(value.SplitFirst('b').Replace(" ", "")) },
            { "user", (data, value, l, i) => data.User = value },
            { "machine", (data, value, l, i) => data.Machine = value },
            { "comment", (data, value, l, i) => data.Comment = String.Join('\n', l, i + 1, l.Length - i - 1).Trim() },

        }.Freeze();

        static readonly ITextSerializer JsonSer = SerManager.GetText("json");

        #region Push folder

        /// <summary>
        /// Check if there are any differences in the managed folder
        /// </summary>
        /// <param name="r">Folder and local files</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Changes required to sync the managed folder</returns>
        /// <exception cref="Exception"></exception>
        [WebApi]
        [WebApiAuth(FolderSyncParams.DefaultApiAuth)]
        [WebApiAudit("FolderSync")]
        [WebApiAuditFilterParams(nameof(AuditInputFilter_SyncFolder))]
        [WebApiAuditFilterReturn(nameof(AuditOutputFilter_SyncFolder))]
        public async Task<ManagedFolderDiff> CheckManagedFolder(ManagedFolderSyncRequest r, HttpServerRequest context)
        {
            DateTime start = DateTime.UtcNow;
            var folderName = r.Folder.FastToLower();
            if (!ManagedFolders.TryGetValue(folderName, out var target))
                throw new Exception("Unknown folder id");
            if (!context.Session.IsValid(target.Auth))
                throw new Exception("Not authorized!");
            String newFolderName = null;
            var lck = await SystemLock.GetAsync(target.LockName).ConfigureAwait(false);
//            if (!SystemLock.TryGet(target.LockName, out var lck))
//                throw new Exception("A folder sync is already in progress!");
            try
            {
                var dest = target.DestPath;
                ConcurrentDictionary<String, FileSync> upload = new(StringComparer.Ordinal);
                ConcurrentDictionary<String, int> copy = new(StringComparer.Ordinal);
                ConcurrentDictionary<String, int> all = new(StringComparer.Ordinal);
                await r.Files.ProcessAsyncValue(async x =>
                {
                    var name = x.Name;
                    //  A name from the peer: inside the destination only ("../Photos2/x" passed a plain prefix test against "D:\Sync\Photos")
                    if (!PathExt.TryCombineRelative(out var fullPath, dest, name))
                        throw new Exception("Invalid file name!");
                    all.TryAdd(name, 0);
                    var hash = await FileHash.GetHashAsync(fullPath).ConfigureAwait(false);
                    if ((hash == null) || (!hash.FastEquals(x.Hash)))
                    {
                        upload.TryAdd(name, new FileSync(name, x.LastModified));
                        return;
                    }
                    copy.TryAdd(name, 0);
                }).ConfigureAwait(false);
                all.TryAdd(ManifestName, 0);
                var destL = dest.Length;
                if (upload.Count <= 0)
                {
                    //  Check for any removed files
                    bool foundExtra = false;
                    foreach (var x in Directory.GetFiles(dest, "*", SearchOption.AllDirectories))
                    {
                        var local = x.Substring(destL);
                        foundExtra = !all.ContainsKey(local);
                        if (foundExtra)
                            break;
                    }
                    //  Noting to do!
                    if (!foundExtra)
                        return new ManagedFolderDiff();
                }
                String jobId;
                DateTime now;
                for (int ret = 0; ; ++ret)
                {
                    now = DateTime.UtcNow;
                    jobId = now.ToString(FolderSyncer.TimeFmt);
                    newFolderName = String.Concat(dest.TrimEnd(Path.DirectorySeparatorChar), "_Temp", jobId);
                    if (!Directory.Exists(newFolderName))
                    {
                        if (!SyncJobs.ContainsKey(jobId))
                        {
                            var ex = await PathExt.EnsureFolderExistAsync(newFolderName).ConfigureAwait(false);
                            if (ex == null)
                            {
                                PathExt.AllowAllAccess(newFolderName);
                                PathExt.DisableIndexing(newFolderName);
                                break;
                            }
                            if (ret > 10)
                                throw ex;
                        }
                    }
                    await Task.Delay(1).ConfigureAwait(false);
                }
                Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Begun a sync push job to \"{target.Name}\" using temporary folder \"{newFolderName}\"");
                var f = new DirectoryInfo(newFolderName);
                f.LastWriteTimeUtc = now;
                long copySize = 0;
                if (copy.Count > 0)
                {
                    foreach (var name in copy.Keys)
                    {
                        var destFile = Path.Combine(newFolderName, name);
                        PathExt.CreateDataFolder(Path.GetDirectoryName(destFile));
                        var sourceFile = Path.Combine(dest, name);
                        File.Copy(sourceFile, destFile);
                        //  The copy keeps the attributes: a read only (hidden, system) file would block deleting or replacing the synced folder later,
                        //  and an uploaded file never has them
                        PathExt.ClearBlockingFileAttributes(destFile);
                        copySize += new FileInfo(sourceFile).Length;
                    }
                }
                if (upload.Count <= 0)
                {
                    await WriteManifest(target, r, newFolderName, copy.Count, copySize, 0, 0, 0, context.Session.Auth?.Username, start).ConfigureAwait(false);
                    if (r.UseFolder)
                    {
                        var exx = await InternalActivate(target, dest, newFolderName, context).ConfigureAwait(false);
                        if (exx == null)
                        {
                            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Activated folder \"{target.Name}\"");
                        }
                        else
                        {
                            Exs.OnException(exx);
                            Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync failed, activating folder \"{target.Name}\"", exx);
                            throw exx;
                        }
                    }
                    else
                    {
                        var syncedFolderName = String.Concat(dest.TrimEnd(Path.DirectorySeparatorChar), "_", jobId);
                        var exx = await PathExt.TryMoveFolderAsync(newFolderName, syncedFolderName).ConfigureAwait(false);
                        if (exx == null)
                        {
                            new DirectoryInfo(syncedFolderName).LastAccessTimeUtc = DateTime.UtcNow;
                            context.Server.InvalidateCache();
                            Manager.AddMessage(MessageLevels.Info, $"{LogPrefix}[{jobId}] Synced folder \"{target.Name}\"");
                        }
                        else
                        {
                            Exs.OnException(exx);
                            Manager.AddMessage(MessageLevels.Warning, $"{LogPrefix}[{jobId}] Sync failed, creating folder \"{target.Name}\"", exx);
                            throw exx;
                        }
                    }
                    return new ManagedFolderDiff();
                }
                SyncJobs.TryAdd(jobId, new Sync(r, upload.Values, newFolderName, target, r.UseFolder, lck, copy.Count, copySize, context.Session.Auth?.Username, start));
                lck = null;
                return new ManagedFolderDiff
                {
                    FolderCode = jobId,
                    Files = upload.Values.Select(x => x.Name).ToArray(),
                    Cdc = CdcProps.Default.Key.FastEquals(r.Cdc) ? CdcProps.Default.Key : null,
                };
            }
            catch
            {
                if (newFolderName != null)
                    await PathExt.TryDeleteDirectoryAsync(newFolderName, false).ConfigureAwait(false);
                throw;
            }
            finally
            {
                lck?.Dispose();
            }
        }

        IEnumerable<ManagedFolderData> GetManagedFolders(ManagedFolder folder)
        {
            var uploadName = folder.Name;
            var path = folder.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileName(path);
            var parent = Path.GetDirectoryName(path);
            var temp = Path.Combine(parent, name + "_Temp");
            var mp = ManifestParsers;
            //  The times are from the enumeration
            return new DirectoryInfo(parent).GetDirectories(name + "*", SearchOption.TopDirectoryOnly)
            .Where(x => !x.FullName.FastStartsWith(temp))
            .Select(di =>
            {
                var fn = di.Name;
                var lastTime = di.LastWriteTimeUtc;
                var acc = di.LastAccessTimeUtc;
                if (acc > lastTime)
                    lastTime = acc;
                String actions = null;
                var isActive = name.FastEquals(fn);
                if (!isActive)
                {
                    actions = JsonSer.ToString(new FolderSyncOperation
                    {
                        Folder = uploadName,
                        DiscFolder = fn,
                    });
                    actions = Uri.EscapeDataString(actions);
                }
                var a = folder.Auth;
                var data = new ManagedFolderData
                {
                    Name = uploadName,
                    DiscFolder = fn,
                    IsActive = isActive,
                    Uploaded = di.CreationTimeUtc,
                    LastUsed = lastTime,
                    Actions = actions,
                    FullPath = di.FullName,
                    Comp = File.Exists(di.FullName + ContentDependentChunking.DotFileExt),
                    Auth = a == null ? null : String.Join(',', a),
                    Folder = folder,
                };
                try
                {
                    var mn = Path.Combine(di.FullName, ManifestName);
                    if (!File.Exists(mn))
                    {
                        try
                        {
                            BuildManifest(folder, mn);
                            if (folder.Compress)
                            {

                            }
                        }
                        catch
                        {
                        }
                    }
                    if (File.Exists(mn))
                    {
                        var t = FileExt.ReadLines(mn, null, true, true);
                        int lineIndex = 0;
                        foreach (var x in t)
                        {
                            var line = x;
                            var key = line.SplitFirst(':', out var value).FastTrimEndToLower();
                            if (mp.TryGetValue(key, out var fnx))
                            {
                                try
                                {
                                    fnx(data, value.TrimStart(), t, lineIndex);
                                }
                                catch
                                {
                                }
                            }
                            ++lineIndex;
                        }
                    }
                }
                catch
                {
                }
                return data;
            });

        }

        static readonly IEnumerable<ManagedFolderData> Empty = Array.Empty<ManagedFolderData>();

        /// <summary>
        /// Get the versions of a managed folder
        /// </summary>
        /// <param name="syncName">The name of the managed folder (case insensitive)</param>
        /// <returns>One row per version, empty if there is no such managed folder</returns>
        public IEnumerable<ManagedFolderData> GetManagedFolders(String syncName)
            => ManagedFolders.TryGetValueLower(syncName, out var f) ? GetManagedFolders(f) : Empty;

        /// <summary>
        /// Get the versions of all managed folders
        /// </summary>
        /// <returns>One row per version</returns>
        public IEnumerable<ManagedFolderData> GetManagedFolders()
            => ManagedFolders.Values.SelectMany(GetManagedFolders);


        /// <summary>
        /// All managed folders as a table
        /// </summary>
        /// <param name="r">Table request: paging, sorting and filtering (default order is by name, then newest first)</param>
        /// <returns>Table data, one row per version of each managed folder</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebMenuTable(null, HttpServerBase.MenuOperations + "/{0}", "Managed folders", "Details about folders that can be updated (managed) remotely", "IconSync", 20)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        public TableData ManagedFoldersTable(TableDataRequest r)
        {
            if (r == null)
                r = new TableDataRequest();
            if ((r.Order == null) || (r.Order.Length <= 0))
                r.Order = [
                    nameof(ManagedFolderData.Name),
                    "-" + nameof(ManagedFolderData.Uploaded),
                    ];
            return TableDataTools.Get(r, 5000, GetManagedFolders());
        }

        /// <summary>
        /// Display the manifest of a folder
        /// </summary>
        /// <param name="folder">name/version, ex: "web/web_asas"</param>
        /// <returns>The manifest text of the folder version (when it was uploaded, by whom, file counts and sizes)</returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebApiClientCache(4)]
        [WebApiRequestCache(3)]
        [WebApiRawText]
        public async Task<ReadOnlyMemory<Byte>> GetManagedFolderManifest(String folder)
        {
            var f = folder.Split('/');
            var folderName = f[0].FastToLower();
            var ff = f.Length == 2 ? f[1] : null;
            if (!ManagedFolders.TryGetValue(folderName, out var data))
                throw new Exception("Unknown folder id");
            var target = data.DestPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fname = Path.GetFileName(target);
            var parent = Path.GetDirectoryName(target);
            //  Must be a sibling folder of the managed folder (no separators or "..")
            if ((ff == null) || (!ff.FastStartsWith(fname)) || (ff.AsSpan().IndexOfAny('\\', '/', Path.DirectorySeparatorChar) >= 0) || ff.Contains("..", StringComparison.Ordinal))
                throw new Exception("Invalid folder version name");
            var name = Path.Combine(parent, ff, ManifestName);
            return await FileExt.ReadBytesAsync(name).ConfigureAwait(false);
        }

        #endregion// Push folder


    }

}
