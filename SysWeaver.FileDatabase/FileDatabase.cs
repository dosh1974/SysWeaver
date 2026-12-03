using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.FileDatabase
{

    /// <summary>
    /// Keeps a database table (of T, one row per file) in sync with the files in some folders (including sub folders).
    /// <see cref="Init(string[])"/> syncs the table with the file system and starts file system watchers, changes are then applied in the background (every 100 ms).
    /// Files that were modified during the last 15 seconds are only processed once they are older, or when marked with <see cref="MarkAsCompleted(string)"/>
    /// </summary>
    /// <typeparam name="T">The row type, the entry function can fill in extra columns (meta data)</typeparam>
    public sealed class FileDatabase<T> : IDisposable, IHaveStats, IPerfMonitored where T : DbFileData, new()
    {

        /// <summary>
        /// The system name, and the monitored folders (after <see cref="Init(string[])"/>)
        /// </summary>
        /// <returns>A text</returns>
        public override string ToString()
        {
            var f = Folders;
            if (f == null)
                return SysName;
            var fl = f.Length;
            return String.Concat(SysName, " monitoring ", fl, fl == 1 ? " folder:" : " folders: ", String.Join(", ", f.Select(x => x.ToQuoted())));
        }

        /// <summary>
        /// Called before a file is inserted or updated in the database, can fill in extra columns.
        /// Return false to skip the insert / update (a new file isn't added)
        /// </summary>
        /// <param name="data">The row, with the file data filled in</param>
        /// <returns>True to insert / update the row</returns>
        public delegate Task<bool> UpdateEntry(T data);

        /// <summary>
        /// Create a file database, call <see cref="Init(string[])"/> to start it
        /// </summary>
        /// <param name="msg">Optional message host for logging</param>
        /// <param name="db">The database to use</param>
        /// <param name="entryFn">Called before a row is inserted or updated</param>
        /// <param name="isMetaData">Optional, given a changed file name it returns the name of the file that it's meta data for (or null if it isn't a meta data file).
        /// When a meta data file changes (or is deleted) the row of the other file is updated</param>
        /// <param name="instanceName">The instance name used in the system name ("FileDatabase." + instance name), null to use the name of T</param>
        public FileDatabase(IMessageHost msg, Database db, UpdateEntry entryFn, Func<String, String> isMetaData = null, String instanceName = null)
        {
            Db = db;
            Msg = msg;
            EntryFn = entryFn;
            IsMetaData = isMetaData ?? (x => null);
            var name = "FileDatabase." + (instanceName ?? typeof(T).Name);
            SysName = name;
            PerfMon = new PerfMonitor(SysName);
            Prefix = "[" + name + "] ";
        }
        /// <inheritdoc/>
        public PerfMonitor PerfMon { get; init; }

        readonly Func<String, String> IsMetaData;
        readonly IMessageHost Msg;
        readonly String Prefix;
        readonly String SysName;
        String[] Folders;
        StringTree ValidFolders;
        readonly UpdateEntry EntryFn;
        readonly Database Db;

        // MIGRATION: old InitTable/ValidateTable added missing columns and indices (it also altered / dropped columns: not done anymore)
        static readonly DbSchemaPolicy LegacyPolicy = DbSchemaPolicy.AddMissing;


        readonly ExceptionTracker GenericFails = new ExceptionTracker();
        readonly ExceptionTracker UpdateFails = new ExceptionTracker();
        readonly ExceptionTracker InsertFails = new ExceptionTracker();
        readonly ExceptionTracker DeleteFails = new ExceptionTracker();
        readonly ExceptionTracker LengthFails = new ExceptionTracker();




        /// <summary>
        /// Resolves the full paths of the folders (relative ones against the current directory), each with exactly one trailing directory separator
        /// (a root like "C:\" or "/" stays a root), ordered by length so that a parent folder comes before its sub folders.
        /// </summary>
        /// <param name="folders">The folders</param>
        /// <returns>The full folder names, in processing order</returns>
        internal static String[] GetOrderedFolderNames(String[] folders)
        {
            var fc = folders.Length;
            var names = new String[fc];
            for (int i = 0; i < fc; ++i)
            {
                var full = Path.GetFullPath(folders[i]);
                names[i] = Path.EndsInDirectorySeparator(full) ? full : (full + Path.DirectorySeparatorChar);
            }
            //  Stable sort
            return names.OrderBy(x => x.Length).ToArray();
        }

        int InitCalled;

        /// <summary>
        /// Must be called once after construction, can be slow since it will bring everything up to date:
        /// creates the table if needed, adds new files, updates changed files (other last write time or size) and deletes rows of files that no longer exist.
        /// Folders that don't exist or are inside an already added folder are ignored (with a warning).
        /// The folders are resolved to full paths (relative ones against the current directory) before they are compared.
        /// </summary>
        /// <param name="folders">The folders to monitor (including sub folders)</param>
        /// <returns>The rows that were in the database before the sync</returns>
        /// <exception cref="InvalidOperationException">Init was already called (also if that call failed).</exception>
        public async Task<List<T>> Init(params String[] folders)
        {
            if (Interlocked.Exchange(ref InitCalled, 1) != 0)
                throw new InvalidOperationException(SysName + ": Init can only be called once!");
            using var _ = PerfMon.Track(nameof(Init));
            var msg = Msg;
            List<T> allList = new List<T>();
            msg?.AddMessage(MessageLevels.Info, $"{Prefix}Syncing file system with database");
            using (msg?.Tab())
            {
                var db = Db;
                //  MIGRATION: the old ObjectPool of connections (cons.Alloc()) is replaced by a session per use from the library's pool (DbSession is
                //  only IAsyncDisposable: the ObjectPool would never close them); at most 10 at a time as before (maxConc)
                //  MIGRATION: old (MySql) InitTable did nothing when the old params were ReadOnly; the frozen db.Params.ReadOnly is false when the
                //  database was started with LegacyStart, but that leaves SchemaPolicy = ReportOnly (CreateTables = false): such a database gets no DDL
                //  here either (a read only account may not even run CREATE TABLE IF NOT EXISTS on an existing table)
                var dbp = db.Params;
                if ((!dbp.ReadOnly) && (dbp.SchemaPolicy?.CreateTables ?? true))
                    await db.EnsureAsync(LegacyPolicy, db.Table<T>()).ConfigureAwait(false);
                if (folders != null)
                {
                    StringTree validFolders = null;
                    var fc = folders.Length;
                    var ws = new List<FileSystemWatcher>(fc);
                    var newFolders = new List<String>(fc);
                    var entryFn = EntryFn;
                    ConcurrentDictionary<String, T> all = new ConcurrentDictionary<string, T>(StringComparer.Ordinal);
                    await using (var c = await db.OpenAsync().ConfigureAwait(false))
                        foreach (var x in await c.SelectAsync(db.Table<T>()).ConfigureAwait(false))
                        {
                            all[x.FullPath] = x;
                            allList.Add(x);
                        }
                    List<Task> tasks = new List<Task>();
                    using var maxConc = new SemaphoreSlim(10, 10);

                    async Task addNew(FileInfo fi, string ext)
                    {
                        await maxConc.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            var data = new T
                            {
                                FullPath = fi.FullName,
                                Ext = ext.FastToLower(),
                                LastModified = fi.LastWriteTimeUtc.Ticks,
                                Size = fi.Length,
                                Changed = DateTime.UtcNow.Ticks,
                            };
                            if (!await entryFn(data).ConfigureAwait(false))
                                return;
                            await using (var c = await db.OpenAsync().ConfigureAwait(false))
                                await c.InsertAsync(data).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            InsertFails.OnException(ex);
                        }
                        finally
                        {
                            maxConc.Release();
                        }
                        all.TryRemove(fi.FullName, out var _);
                    }

                    async Task update(T data, FileInfo fi)
                    {
                        await maxConc.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            data.LastModified = fi.LastWriteTimeUtc.Ticks;
                            data.Size = fi.Length;
                            data.Changed = DateTime.UtcNow.Ticks;
                            if (!await entryFn(data).ConfigureAwait(false))
                                return;
                            await using (var c = await db.OpenAsync().ConfigureAwait(false))
                                await c.UpdateAsync(data).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            UpdateFails.OnException(ex);
                        }
                        finally
                        {
                            maxConc.Release();
                        }
                        all.TryRemove(fi.FullName, out var _);
                    }

                    async Task delete(T data)
                    {
                        await maxConc.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            await using (var c = await db.OpenAsync().ConfigureAwait(false))
                                await c.DeleteAsync(data).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            DeleteFails.OnException(ex);
                        }
                        finally
                        {
                            maxConc.Release();
                        }
                    }

                    foreach (var folderName in GetOrderedFolderNames(folders))
                    {
                        if (!Directory.Exists(folderName))
                        {
                            msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Folder {folderName.ToQuoted()} doesn't exist, ignoring!");
                            continue;
                        }
                        var folder = folderName;
                        if (validFolders != null)
                        {
                            var pex = validFolders.StartsWithAny(folderName);
                            if (pex != null)
                            {
                                msg?.AddMessage(MessageLevels.Warning, $"{Prefix}Folder {folderName.ToQuoted()} is already covered by folder {pex.ToQuoted()}, ignoring!");
                                continue;
                            }
                        }
#if DEBUG
                        msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Syncing folder {folderName.ToQuoted()}");
#endif//DEBUG

                        validFolders = StringTree.Add(folderName, false, validFolders);
                        newFolders.Add(folderName);
                        //  Start listening for changes
                        var w = new FileSystemWatcher(folder);
                        w.IncludeSubdirectories = true;
                        w.Changed += W_Changed;
                        w.Created += W_Created;
                        w.Deleted += W_Deleted;
                        w.Renamed += W_Renamed;
                        w.Error += W_Error;
                        w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName | NotifyFilters.CreationTime;
                        //w.Filter = "*.*";
                        w.EnableRaisingEvents = true;
                        ws.Add(w);
                        //  Update current state
                        //  The sizes and times are from the enumeration (no file system call per file), later changes are reported by the watcher
                        foreach (var fi in new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories))
                        {
                            var fname = fi.FullName;
                            if (fname.Length > DbFileData.MaxNameLen)
                            {
                                LengthFails.OnException(new Exception("Length of filename " + fname.ToQuoted() + " exceeds the maxium, ignored"));
                                continue;
                            }
                            var ext = fi.Extension;
                            var el = ext.Length;
                            if (el > (DbFileData.MaxExtLen + 1))
                            {
                                LengthFails.OnException(new Exception("Length of file extension for " + fname.ToQuoted() + " exceeds the maxium, ignored"));
                                continue;
                            }
                            if (el > 0)
                                ext = ext.Substring(1);

                            if (!all.TryGetValue(fname, out var data))
                            {
                                tasks.Add(addNew(fi, ext));
                                continue;
                            }
                            if ((data.LastModified == fi.LastWriteTimeUtc.Ticks) && (data.Size == fi.Length))
                            {
                                all.TryRemove(fname, out var _);
                                continue;
                            }
                            tasks.Add(update(data, fi));
                        }
                    }
                    if (tasks.Count > 0)
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                    await all.ProcessAsync(x => delete(x.Value)).ConfigureAwait(false);
                    ValidFolders = validFolders;
                    Watchers = ws.ToArray();
                    Folders = newFolders.ToArray();
                }
                UpdateTask = new PeriodicTask(ProcessUpdates, 100, true, true);
            }
            return allList;
        }


        private void W_Error(object sender, ErrorEventArgs e)
        {
#if DEBUG
            Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}File watch error: {e.GetException()}");
#endif//DEBUG
            GenericFails.OnException(e.GetException());
        }

        PeriodicTask UpdateTask;

        void W_Renamed(object sender, RenamedEventArgs e)
        {
            try
            {
                var name = e.FullPath;
                var oname = e.OldFullPath;
                var valid = ValidFolders;
                if ((File.GetAttributes(name) & FileAttributes.Directory) != 0)
                {
                    bool doCreate = valid.StartsWithAny(name + Path.DirectorySeparatorChar) != null;
                    bool doDelete = valid.StartsWithAny(oname + Path.DirectorySeparatorChar) != null;
#if DEBUG
                    Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Renamed directory {name.ToQuoted()} from {oname.ToQuoted()}");
#endif//DEBUG
                    var dl = name.Length + 1;
                    foreach (var file in Directory.GetFiles(name, "*", SearchOption.AllDirectories))
                    {
                        if (doDelete)
                            Updates.Enqueue(new Update(Path.Combine(oname, file.Substring(dl)) , true));
                        if (doCreate)
                            Updates.Enqueue(new Update(file, false));
                    }
                    return;
                }
#if DEBUG
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Renamed file {name.ToQuoted()} from {oname.ToQuoted()}");
#endif//DEBUG
                if (valid.StartsWithAny(oname) != null)
                    Updates.Enqueue(new Update(oname, true));
                if (valid.StartsWithAny(name) != null)
                    Updates.Enqueue(new Update(name, false));
            }
            catch (Exception ex)
            {
                GenericFails.OnException(ex);
            }
        }

        void W_Deleted(object sender, FileSystemEventArgs e)
        {
            try
            {
                var name = e.FullPath;
#if DEBUG
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Deleted file (or folder) {name.ToQuoted()}");
#endif//DEBUG
                Updates.Enqueue(new Update(e.FullPath, true));
            }
            catch (Exception ex)
            {
                GenericFails.OnException(ex);
            }
        }

        void W_Created(object sender, FileSystemEventArgs e)
        {
            try
            {
                var name = e.FullPath;
                if ((File.GetAttributes(name) & FileAttributes.Directory) != 0)
                {
#if DEBUG
                    Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Created folder {name.ToQuoted()}");
#endif//DEBUG
                    foreach (var x in Directory.GetFiles(name, "*", SearchOption.AllDirectories))
                        Updates.Enqueue(new Update(x, false));
                    return;
                }
#if DEBUG
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Created file {name.ToQuoted()}");
#endif//DEBUG
                Updates.Enqueue(new Update(name, false));
            }
            catch (Exception ex)
            {
                GenericFails.OnException(ex);
            }
        }

        void W_Changed(object sender, FileSystemEventArgs e)
        {
            try
            {
                var name = e.FullPath;
                if ((File.GetAttributes(name) & FileAttributes.Directory) != 0)
                    return;
#if DEBUG
                Msg?.AddMessage(MessageLevels.Debug, $"{Prefix}Changed file {name.ToQuoted()}");
#endif//DEBUG
                Updates.Enqueue(new Update(name, false));
            }
            catch (Exception ex)
            {
                GenericFails.OnException(ex);
            }
        }

        FileSystemWatcher[] Watchers;

        /// <summary>
        /// Stop the background processing and the file system watchers
        /// </summary>
        public void Dispose()
        {
            Interlocked.Exchange(ref UpdateTask, null)?.Dispose();
            var ws = Interlocked.Exchange(ref Watchers, null);
            if (ws != null)
            {
                var l = ws.Length;
                while (l > 0)
                {
                    --l;
                    ws[l]?.Dispose();
                }
            }
        }

        long DeleteCount;
        long UpdateCount;
        long InsertCount;

        /// <summary>
        /// Mark a file as completely written, so that a recent change of it is processed without waiting 15 seconds
        /// </summary>
        /// <param name="file">The full path of the file</param>
        public void MarkAsCompleted(String file)
            => CompletedFiles.TryAdd(file, true);

        ConcurrentDictionary<String, bool> CompletedFiles = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        /// <summary>
        /// Insert or update the row of a completely written file now (ex: right after an upload), instead of when the folder watcher gets to it.
        /// Works before <see cref="Init(string[])"/> is done (the row is then simply up to date when the sync gets to it).
        /// The entry function is called as usual; the file must be inside one of the folders of this database (not checked).
        /// </summary>
        /// <param name="file">The full path of the file</param>
        /// <returns>True if the row was inserted or updated, false if the file doesn't exist, has a too long name or extension, or the entry function skipped it</returns>
        public async Task<bool> AddOrUpdateNow(String file)
        {
            using var _ = PerfMon.Track(nameof(AddOrUpdateNow));
            var fi = new FileInfo(file);
            if (!fi.Exists)
                return false;
            var fname = fi.FullName;
            if (fname.Length > DbFileData.MaxNameLen)
                return false;
            var ext = fi.Extension;
            var el = ext.Length;
            if (el > (DbFileData.MaxExtLen + 1))
                return false;
            if (el > 0)
                ext = ext.Substring(1);
            await using var c = await Db.OpenAsync().ConfigureAwait(false);
            // MIGRATION: isolation (old: REPEATABLE READ, new DbTxMode.Snapshot: REPEATABLE READ too), the row is read and then inserted / updated
            await using var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false);
            var data = await c.FirstOrDefaultAsync<T>(x => x.FullPath == fname).ConfigureAwait(false);
            bool isNew = data == null;
            data ??= new T
            {
                FullPath = fname,
                Ext = ext.FastToLower(),
            };
            data.LastModified = fi.LastWriteTimeUtc.Ticks;
            data.Size = fi.Length;
            data.Changed = DateTime.UtcNow.Ticks;
            if (!await EntryFn(data).ConfigureAwait(false))
                return false;
            if (isNew)
            {
                await c.InsertAsync(data).ConfigureAwait(false);
                Interlocked.Increment(ref InsertCount);
            }
            else
            {
                await c.UpdateAsync(data).ConfigureAwait(false);
                Interlocked.Increment(ref UpdateCount);
            }
            await tr.CommitAsync().ConfigureAwait(false);
            Interlocked.Increment(ref Cc);
            return true;
        }

        async Task<bool> ProcessUpdates()
        {
            var updates = Updates;
            //  Nothing to do (the common case, this runs every 100 ms): don't open a connection
            if (updates.IsEmpty)
            {
                if (!CompletedFiles.IsEmpty)
                    Interlocked.Exchange(ref CompletedFiles, new ConcurrentDictionary<string, bool>(StringComparer.Ordinal));
                return true;
            }
            using var _ = PerfMon.Track(nameof(ProcessUpdates));
            List<Update> toEnque = new List<Update>();

            var completedFiles = Interlocked.Exchange(ref CompletedFiles, new ConcurrentDictionary<string, bool>(StringComparer.Ordinal));
            try
            {
                var entryFn = EntryFn;
                await using var c = await Db.OpenAsync().ConfigureAwait(false);
                var minTime = DateTime.UtcNow - TimeSpan.FromSeconds(15);
                while (updates.TryDequeue(out var d))
                {
                    var fname = d.Filename;
                    var metaName = IsMetaData(fname);
                    if (d.Deleted)
                    {
                        try
                        {
                            bool isDir = String.IsNullOrEmpty(Path.GetExtension(fname)) || ((await c.FirstOrDefaultAsync<T>(x => x.FullPath == fname).ConfigureAwait(false)) == null);
                            if (isDir)
                            {
                                fname += Path.DirectorySeparatorChar;
                                //  MIGRATION: fixed 2026-12-01: the old code doubled the backslashes here (for a LIKE without ESCAPE), so on
                                //  Windows a folder moved out of the watched folder kept its rows; StartsWith escapes the pattern itself
                                //  Old SQL: upper(FullPath) LIKE UPPER(fname)% (case insensitive)
                                await c.DeleteAsync<T>(x => Sql.Upper(x.FullPath).StartsWith(fname.ToUpper())).ConfigureAwait(false);
                            }
                            else
                            {
                                await c.DeleteAsync<T>(x => x.FullPath == fname).ConfigureAwait(false);
                            }
                            Interlocked.Increment(ref DeleteCount);
                            Interlocked.Increment(ref Cc);
                        }
                        catch (Exception ex)
                        {
                            DeleteFails.OnException(ex);
                        }
                        if (metaName == null)
                            continue;
                        fname = metaName;
                        metaName = null;
                        d = new Update(fname, false);
                    }
                    try
                    {
                        var fi = new FileInfo(fname);
                        if (!fi.Exists)
                            continue;
                        bool wasCompleted = false;
                        if (fi.LastWriteTimeUtc > minTime)
                        {
                            if (!completedFiles.TryRemove(fname, out wasCompleted))
                            {
                                toEnque.Add(d);
                                continue;
                            }
                        }
                        if (metaName != null)
                        {
                            fname = metaName;
                            metaName = null;
                            d = new Update(fname, false);
                            fi = new FileInfo(fname);
                            if (!fi.Exists)
                                continue;
                            if (fi.LastWriteTimeUtc > minTime)
                            {
                                if (!wasCompleted)
                                {
                                    toEnque.Add(d);
                                    continue;
                                }
                            }
                        }
                        // MIGRATION: isolation (old: REPEATABLE READ, new DbTxMode.Snapshot: REPEATABLE READ too), the row is read and then inserted / updated.
                        // MIGRATION: a failed UpdateAsync / InsertAsync is caught inside the transaction and CommitAsync still runs (as before): check
                        // that the session / transaction is still usable after a failed statement
                        await using (var tr = await c.BeginAsync(DbTxMode.Snapshot).ConfigureAwait(false))
                        {
                            var data = await c.FirstOrDefaultAsync<T>(x => x.FullPath == fname).ConfigureAwait(false);
                            if (data != null)
                            {
                                data.LastModified = fi.LastWriteTimeUtc.Ticks;
                                data.Size = fi.Length;
                                data.Changed = DateTime.UtcNow.Ticks;
                                try
                                {
                                    if (!await entryFn(data).ConfigureAwait(false))
                                        continue;
                                    await c.UpdateAsync(data).ConfigureAwait(false);
                                    Interlocked.Increment(ref UpdateCount);
                                }
                                catch (Exception ex)
                                {
                                    UpdateFails.OnException(ex);
                                    toEnque.Add(d);
                                }
                            }
                            else
                            {
                                if (fname.Length > DbFileData.MaxNameLen)
                                {
                                    LengthFails.OnException(new Exception("Length of filename " + fname.ToQuoted() + " exceeds the maxium, ignored"));
                                    continue;
                                }
                                var ext = fi.Extension;
                                var el = ext.Length;
                                if (el > (DbFileData.MaxExtLen + 1))
                                {
                                    LengthFails.OnException(new Exception("Length of file extension for " + fname.ToQuoted() + " exceeds the maxium, ignored"));
                                    continue;
                                }
                                if (el > 0)
                                    ext = ext.Substring(1);
                                data = new T
                                {
                                    FullPath = fi.FullName,
                                    Ext = ext.FastToLower(),
                                    LastModified = fi.LastWriteTimeUtc.Ticks,
                                    Size = fi.Length,
                                    Changed = DateTime.UtcNow.Ticks,
                                };
                                try
                                {
                                    if (!await entryFn(data).ConfigureAwait(false))
                                        continue;
                                    await c.InsertAsync(data).ConfigureAwait(false);
                                    Interlocked.Increment(ref InsertCount);
                                }
                                catch (Exception ex)
                                {
                                    InsertFails.OnException(ex);
                                    toEnque.Add(d);
                                }
                            }
                            await tr.CommitAsync().ConfigureAwait(false);
                        }

                        Interlocked.Increment(ref Cc);
                    }
                    catch (Exception ex)
                    {
                        GenericFails.OnException(ex);
                        toEnque.Add(d);
                    }
                }
            }
            catch
            {
            }
            foreach (var x in toEnque)
                updates.Enqueue(x);
            return true;
        }

        /// <inheritdoc/>
        public IEnumerable<Stats> GetStats()
        {
            var sys = SysName;
            yield return new Stats(SysName, "Insert.Count", Interlocked.Read(ref InsertCount), "The number of times a new file have been inserted into the database after initial sync");
            foreach (var s in InsertFails.GetStats(sys, "Insert.Fails."))
                yield return s;
            yield return new Stats(SysName, "Update.Count", Interlocked.Read(ref UpdateCount), "The number of times a file have been update in the database after initial sync");
            foreach (var s in UpdateFails.GetStats(sys, "Update.Fails."))
                yield return s;
            yield return new Stats(SysName, "Delete.Count", Interlocked.Read(ref DeleteCount), "The number of times a file have been deleted from the database after initial sync");
            foreach (var s in DeleteFails.GetStats(sys, "Delete.Fails."))
                yield return s;

            foreach (var s in LengthFails.GetStats(sys, "Length.Fails."))
                yield return s;
            foreach (var s in GenericFails.GetStats(sys, "Generic.Fails."))
                yield return s;
        }

        sealed class Update
        {
            public readonly String Filename;
            public readonly bool Deleted;

            public Update(string filename, bool deleted)
            {
                Filename = filename;
                Deleted = deleted;
            }
        }

        long Cc;

        readonly ConcurrentQueue<Update> Updates = new ConcurrentQueue<Update>();


        /// <summary>
        /// Get the rows as table data
        /// </summary>
        /// <param name="r">The request (filters, order, paging)</param>
        /// <param name="refreshRate">The refresh rate to report in the table data</param>
        /// <returns>The table data</returns>
        public async Task<TableData> GetAsTable(TableDataRequest r, int refreshRate)
        {
            //  MIGRATION: DbTableData refuses unindexed filters, caps the skip (MaxSkip), cuts text cells to MaxCellBytes and has a 10 s timeout +
            //  EXPLAIN guard (old GetAsTableData: none of these)
            return await DbTableData.GetAsync(Db.Table<T>(), r, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.RefreshRate = refreshRate;
                o.MaxAllowedRows = 100000;
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The rows the old DbData.GetFiltered returned when no limit was given
        /// </summary>
        const int DefaultRows = 1000;

        /// <summary>
        /// The request of the old DbData.GetFiltered: skip, limit and look ahead clamped exactly as before, the copy asks for limit + lookAhead
        /// rows (and no look ahead) starting at skip
        /// </summary>
        static TableDataRequest GetFilteredRequest(TableDataRequest request, long maxAllowedRows, out long skip, out long limit, out long lookAhead)
        {
            long s = request.Row;
            if (s < 0)
                s = 0;
            if (s > Int32.MaxValue)
                s = Int32.MaxValue;
            long l = request.MaxRowCount;
            if (l <= 0)
                l = DefaultRows;
            if (l > maxAllowedRows)
                l = maxAllowedRows;
            long la = request.LookAheadCount;
            if (la <= 0)
                la = 0;
            if (la > DefaultRows)
                la = DefaultRows;
            skip = s;
            limit = l;
            lookAhead = la;
            return new TableDataRequest
            {
                Filters = request.Filters,
                Order = request.Order,
                Row = s,
                MaxRowCount = l + la,
                LookAheadCount = 0,
                Cc = request.Cc,
                Param = request.Param,
                SearchIndex = request.SearchIndex,
                SearchText = request.SearchText,
                SearchNatural = request.SearchNatural,
            };
        }

        /// <summary>
        /// The rows of a request made by GetFilteredRequest
        /// </summary>
        async Task<List<T>> GetFilteredRows(TableDataRequest copy, long rows)
        {
            //  MIGRATION: DbTableData refuses unindexed filters, caps the skip (MaxSkip) and has a 10 s timeout + EXPLAIN guard (old GetFiltered:
            //  none of these); the byte budget and the cell cut are off (old: whole rows), check that typed rows read back unchanged
            await using var c = await Db.OpenAsync().ConfigureAwait(false);
            var res = await DbTableData.GetTypedAsync(c, Db.Table<T>(), copy, o =>
            {
                o.Legacy();              // MIGRATION: the old DbData limits (DbTableDataOptions.Legacy)
                o.MaxAllowedRows = rows;
            }).ConfigureAwait(false);
            return res.Rows.ToList();
        }

        /// <summary>
        /// Get the rows matching a table data request
        /// </summary>
        /// <param name="r">The request (filters, order, paging)</param>
        /// <returns>The matching rows</returns>
        public async Task<List<T>> GetFiltered(TableDataRequest r)
        {
            var copy = GetFilteredRequest(r, 100000, out _, out var limit, out var lookAhead);
            return await GetFilteredRows(copy, limit + lookAhead).ConfigureAwait(false);
        }

        /// <summary>
        /// Get the rows matching a table data request, and the paging values used
        /// </summary>
        /// <param name="r">The request (filters, order, paging)</param>
        /// <returns>Result List, skip, limit, lookAhead</returns>
        public async Task<Tuple<List<T>, long, long, long>> GetFilteredWithParams(TableDataRequest r)
        {
            var copy = GetFilteredRequest(r, 100000, out var skip, out var limit, out var lookAhead);
            var res = await GetFilteredRows(copy, limit + lookAhead).ConfigureAwait(false);
            return Tuple.Create(res, skip, limit, lookAhead);
        }

    }
}
