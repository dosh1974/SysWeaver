using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// The temporary files of an AI chat and all of its agents (or of an MCP server): files that tools make, kept in memory (editable text
    /// documents and small files) or in a disc folder of the store (larger files, files that programs wrote to disc), until the store is cleared or
    /// disposed. Made by the <see cref="AiFileStoreService"/>, a chat gets its store with <see cref="AiChatSessionBase.GetFileStore(Net.HttpSession)"/>
    /// and a tool with <see cref="IAiToolContext.FileStore"/>.
    /// </summary>
    /// <remarks>
    /// Names are readable and compared without case: a name that is taken gets a unique suffix ("render.png", "render_7.png").
    /// The urls that tools answer are "../aifiles/c/{chat}/{name}" (relative to the chat page): only the http session that owns the chat can read them.
    /// </remarks>
    public sealed class AiFileStore : IAiExpiringFileStore
    {
        /// <inheritdoc />
        public override string ToString() => String.Concat(UrlPath, ": ", Entries.Count.ToString(), " files, ", (MemoryBytes >> 10).ToString(), " KB in memory, ", (DiscBytes >> 10).ToString(), " KB on disc");

        internal AiFileStore(AiFileStoreService service, String key, String urlPath, String urlBase, String discFolder, AiFileStoreLimits limits, TimeSpan? lifetime, bool randomNames, IReadOnlyList<String> auth)
        {
            Service = service;
            Key = key;
            UrlPath = urlPath;
            UrlBase = urlBase ?? "";
            DiscFolder = discFolder;
            Limits = limits ?? new AiFileStoreLimits();
            Lifetime = lifetime;
            RandomNames = randomNames;
            Auth = auth;
        }

        internal readonly AiFileStoreService Service;

        /// <summary>
        /// The key of the store in the <see cref="AiFileStoreService"/>
        /// </summary>
        public readonly String Key;

        /// <summary>
        /// The url path of the files (relative to the site root, ends with a '/'), ex: "aifiles/c/MyChat/"
        /// </summary>
        public readonly String UrlPath;

        /// <summary>
        /// What is put before <see cref="UrlPath"/> in the urls that are answered (ex: "../" for an AI chat, the chat page is a folder down)
        /// </summary>
        readonly String UrlBase;

        /// <summary>
        /// The disc folder of the store (made when the first file is written to disc)
        /// </summary>
        public readonly String DiscFolder;

        /// <summary>
        /// The limits
        /// </summary>
        public readonly AiFileStoreLimits Limits;

        /// <summary>
        /// The time a file is kept after it was last used (expiring stores), null to keep files until they are deleted
        /// </summary>
        internal readonly TimeSpan? Lifetime;

        /// <summary>
        /// True to put a random part in front of every name (the url is the key of the file)
        /// </summary>
        readonly bool RandomNames;

        /// <summary>
        /// The auth the http server requires to read a file (shared copies), null when the lookup checks the session
        /// </summary>
        internal readonly IReadOnlyList<String> Auth;

        /// <summary>
        /// The files, key is <see cref="AiFileEntry.Key"/>
        /// </summary>
        readonly ConcurrentDictionary<String, AiFileEntry> Entries = new(StringComparer.Ordinal);

        long MemoryUsed;
        long DiscUsed;
        int UniqueId;
        int IsDisposedFlag;
        AiFileStore SharedCopies;
        readonly Object SharedLock = new Object();

        /// <summary>
        /// The bytes used in memory
        /// </summary>
        public long MemoryBytes => Interlocked.Read(ref MemoryUsed);

        /// <summary>
        /// The bytes used on disc
        /// </summary>
        public long DiscBytes => Interlocked.Read(ref DiscUsed);

        /// <summary>
        /// The number of files (a folder counts once for itself and once for each of its files)
        /// </summary>
        public int Count => Entries.Count;

        /// <summary>
        /// True when the store is disposed (no files can be added)
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref IsDisposedFlag) != 0;

        /// <summary>
        /// Called once when the store is disposed
        /// </summary>
        internal event Action<AiFileStore> OnDisposed;

        #region Names and urls

        /// <summary>
        /// The longest name (without a unique suffix)
        /// </summary>
        public const int MaxNameLength = 100;

        /// <summary>
        /// Make a file name safe and readable: the last part of a path, letters, digits, '-', '_' and '.' (other chars become '_'), at most
        /// <see cref="MaxNameLength"/> chars, with an extension of the mime type if it has none
        /// </summary>
        /// <param name="name">The name, may be null</param>
        /// <param name="mime">The mime type, null if unknown</param>
        /// <returns>The safe name</returns>
        public static String CleanName(String name, String mime)
        {
            name = name?.Trim() ?? "";
            var i = name.LastIndexOfAny(['/', '\\']);
            if (i >= 0)
                name = name.Substring(i + 1);
            var sb = new StringBuilder(name.Length);
            foreach (var c in name)
                sb.Append(Char.IsLetterOrDigit(c) || (c == '-') || (c == '_') || (c == '.') ? c : '_');
            var n = sb.ToString().Trim('.', '_');
            if (n.Length <= 0)
                n = "file";
            var ext = Path.GetExtension(n);
            if ((ext.Length <= 1) && !String.IsNullOrEmpty(mime) && MimeTypeMap.TryGetExtensions(BaseMime(mime), out var exts) && (exts.Count > 0))
            {
                ext = exts[0];
                if (!ext.StartsWith('.'))
                    ext = "." + ext;
                n = n.TrimEnd('.') + ext;
            }
            if (n.Length > MaxNameLength)
            {
                if (ext.Length >= (MaxNameLength / 2))
                    ext = "";
                n = n.Substring(0, MaxNameLength - ext.Length).TrimEnd('.', '_') + ext;
            }
            return n;
        }

        /// <summary>
        /// The mime type without parameters (ex: without "; charset=UTF-8")
        /// </summary>
        static String BaseMime(String mime)
        {
            var i = mime.IndexOf(';');
            return (i < 0 ? mime : mime.Substring(0, i)).Trim();
        }

        /// <summary>
        /// Get the mime type to serve a file with (with "; charset=UTF-8" for text)
        /// </summary>
        /// <param name="mime">The given mime type, null to use the extension of the name</param>
        /// <param name="name">The file name</param>
        /// <returns>The mime type</returns>
        internal static String GetMime(String mime, String name)
        {
            if (!String.IsNullOrWhiteSpace(mime) && MimeTypeMap.TryGetMimeType(BaseMime(mime), out var t))
                return t.Item1;
            var fromName = MimeTypeMap.GetMimeFromUrl(name ?? "");
            if (fromName != null && fromName.Item1 != MimeTypeMap.Data)
                return fromName.Item1;
            return String.IsNullOrWhiteSpace(mime) ? MimeTypeMap.Data : mime.Trim();
        }

        /// <summary>
        /// Check if a mime type is text (that can be an editable document)
        /// </summary>
        /// <param name="mime">The mime type (as <see cref="GetMime(string, string)"/> gives it)</param>
        /// <returns>True for text</returns>
        public static bool IsTextMime(String mime)
        {
            if (String.IsNullOrEmpty(mime))
                return false;
            if (mime.EndsWith(MimeTypeMap.Utf8Suffix, StringComparison.OrdinalIgnoreCase))
                return true;
            var m = BaseMime(mime);
            return m.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || m.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
                || m.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
                || m.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || m.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
                || m.Equals("application/javascript", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Get the url of a key
        /// </summary>
        String MakeUrl(String name)
            => String.Concat(UrlBase, UrlPath, String.Join('/', name.Split('/').Select(Uri.EscapeDataString)));

        /// <summary>
        /// Get the key (lower case name) of a file of this store from an url, null if it isn't an url of this store
        /// </summary>
        /// <param name="url">The url (relative, "../", root relative or absolute)</param>
        /// <returns>The key, null if the url isn't in this store</returns>
        internal String GetKey(String url)
        {
            var p = AiFileStoreService.GetLocalPath(url);
            if ((p == null) || !p.StartsWith(UrlPath, StringComparison.OrdinalIgnoreCase))
                return null;
            var k = p.Substring(UrlPath.Length).TrimEnd('/');
            return k.Length > 0 ? k.ToLowerInvariant() : null;
        }

        /// <inheritdoc />
        public bool IsStoreUrl(String url) => GetKey(url) != null;

        /// <summary>
        /// Find a file of this store
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <returns>The file, null if not found</returns>
        internal AiFileEntry Find(String url)
        {
            var k = GetKey(url);
            return k == null ? null : FindKey(k);
        }

        /// <summary>
        /// Find a file of this store by its key
        /// </summary>
        /// <param name="key">The key (lower case name)</param>
        /// <returns>The file, null if not found</returns>
        internal AiFileEntry FindKey(String key)
        {
            if (!Entries.TryGetValue(key, out var e))
                return null;
            e.Touch();
            return e;
        }

        /// <summary>
        /// Add an entry under a unique name: the name, else the name with "_" + a unique number before the extension
        /// </summary>
        AiFileEntry Reserve(String name, AiFileEntry e)
        {
            if (RandomNames)
                name = String.Concat(Guid.NewGuid().ToString("N").AsSpan(0, 16), "_", name);
            e.Wanted = name;
            //  (the unique suffix goes before all extensions of the file name: "a.paint.json" is taken, "a_2.paint.json" is free)
            var slash = name.LastIndexOf('/');
            var dot = name.IndexOf('.', slash + 1);
            if (dot <= slash + 1)
                dot = name.Length;
            var stem = name.Substring(0, dot);
            var ext = name.Substring(dot);
            var n = name;
            for (; ; )
            {
                ThrowIfDisposed();
                e.Name = n;
                e.Key = n.ToLowerInvariant();
                e.Url = MakeUrl(n);
                if (Entries.TryAdd(e.Key, e))
                    return e;
                n = String.Concat(stem, "_", Interlocked.Increment(ref UniqueId).ToString(), ext);
            }
        }

        void ThrowIfDisposed()
        {
            if (IsDisposed)
                throw new InvalidOperationException("The file store is closed (the chat was closed)");
        }

        #endregion//Names and urls

        #region Budget

        /// <summary>
        /// Take some bytes of a budget, files are removed to make room when <paramref name="evict"/> is true
        /// </summary>
        /// <returns>True if they were taken</returns>
        bool TryTake(ref long used, long max, long bytes, bool disc, bool evict)
        {
            if (bytes <= 0)
                return true;
            for (int attempt = 0; ; ++attempt)
            {
                var v = Interlocked.Add(ref used, bytes);
                if (v <= max)
                    return true;
                Interlocked.Add(ref used, -bytes);
                if (!evict || (attempt > 0) || !Evict(disc, v - max))
                    return false;
            }
        }

        /// <summary>
        /// Remove files to free bytes: the temporary files that were used the longest time ago (any file in an expiring store)
        /// </summary>
        /// <param name="disc">True to free disc bytes, false for memory</param>
        /// <param name="bytes">The bytes to free</param>
        /// <returns>True if anything was removed</returns>
        bool Evict(bool disc, long bytes)
        {
            var any = Lifetime.HasValue;
            var c = Entries.Values
                .Where(x => (x.Folder == null) && (any || x.Temporary) && ((disc ? x.DiscBytes : x.MemoryBytes) > 0))
                .OrderBy(x => Interlocked.Read(ref x.LastUsedTicks))
                .ToArray();
            long freed = 0;
            foreach (var x in c)
            {
                if (freed >= bytes)
                    break;
                freed += disc ? x.DiscBytes : x.MemoryBytes;
                RemoveEntry(x);
            }
            return freed > 0;
        }

        static String FullMessage(String what, long used, long max)
            => String.Concat("The file store of this chat is full: ", what, " ", (used >> 10).ToString(), " of ", (max >> 10).ToString(), " KB are used. Delete files that aren't needed (DeleteFiles, ListFiles lists them) or save them (SaveFile)");

        void TakeMemory(long bytes)
        {
            if (!TryTake(ref MemoryUsed, Limits.MaxMemoryBytes, bytes, false, true))
                throw new InvalidOperationException(FullMessage("in memory", MemoryBytes, Limits.MaxMemoryBytes) + ", or make the document smaller");
        }

        void TakeDisc(long bytes)
        {
            if (!TryTake(ref DiscUsed, Limits.MaxDiscBytes, bytes, true, true))
                throw new InvalidOperationException(FullMessage("on disc", DiscBytes, Limits.MaxDiscBytes));
        }

        void GiveMemory(long bytes)
        {
            if (bytes != 0)
                Interlocked.Add(ref MemoryUsed, -bytes);
        }

        void GiveDisc(long bytes)
        {
            if (bytes != 0)
                Interlocked.Add(ref DiscUsed, -bytes);
        }

        #endregion//Budget

        #region Disc

        /// <summary>
        /// Get a disc path for a key in the store folder (sub folders are made)
        /// </summary>
        String DiscPath(String key)
        {
            var p = Path.Combine(DiscFolder, key.Replace('/', Path.DirectorySeparatorChar));
            PathExt.EnsureFolderExist(Path.GetDirectoryName(p));
            return p;
        }

        static void TryDeleteFile(String path)
        {
            if (path == null)
                return;
            try
            {
                File.Delete(path);
            }
            catch
            {
            }
        }

        static void TryDeleteFolder(String path)
        {
            if (path == null)
                return;
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch
            {
            }
        }

        #endregion//Disc

        #region Add

        AiFileEntry NewEntry(String mime, bool temporary, String createdBy, AiFileLocations location)
        {
            var now = DateTime.UtcNow;
            return new AiFileEntry
            {
                Mime = mime,
                Temporary = temporary,
                CreatedBy = String.IsNullOrWhiteSpace(createdBy) ? null : createdBy.Trim(),
                Created = now,
                Modified = now,
                LastUsedTicks = now.Ticks,
                Location = location,
            };
        }

        /// <inheritdoc />
        public async Task<String> AddFile(String name, String mime, ReadOnlyMemory<Byte> data, bool temporary = false, String createdBy = null)
            => (await AddFileEntry(name, mime, data, temporary, createdBy).ConfigureAwait(false)).Url;

        /// <summary>
        /// Store a file, see <see cref="AddFile(string, string, ReadOnlyMemory{byte}, bool, string)"/>
        /// </summary>
        internal async Task<AiFileEntry> AddFileEntry(String name, String mime, ReadOnlyMemory<Byte> data, bool temporary, String createdBy)
        {
            ThrowIfDisposed();
            mime = GetMime(mime, name);
            name = CleanName(name, mime);
            mime = GetMime(mime, name);
            var size = data.Length;
            var l = Limits;
            //  Small files in memory, else on disc; when neither has room, temporary files are removed to make room (memory first)
            var toDisc = l.AlwaysDisc || (size > l.DiscThresholdBytes);
            var discTaken = false;
            if (!toDisc && !TryTake(ref MemoryUsed, l.MaxMemoryBytes, size, false, false))
            {
                toDisc = true;
                if (TryTake(ref DiscUsed, l.MaxDiscBytes, size, true, false))
                    discTaken = true;
                else if (TryTake(ref MemoryUsed, l.MaxMemoryBytes, size, false, true))
                    toDisc = false;
            }
            if (!toDisc)
            {
                var e = NewEntry(mime, temporary, createdBy, AiFileLocations.Memory);
                e.Size = size;
                e.MemoryBytes = size;
                if (IsTextMime(mime) && TryUtf8(data.Span, out var text))
                {
                    e.Location = AiFileLocations.Document;
                    e.Text = text;
                }
                else
                {
                    e.Data = data.ToArray();
                }
                try
                {
                    return Reserve(name, e);
                }
                catch
                {
                    GiveMemory(size);
                    throw;
                }
            }
            if (!discTaken)
                TakeDisc(size);
            var d = NewEntry(mime, temporary, createdBy, AiFileLocations.Disc);
            d.Size = size;
            d.DiscBytes = size;
            try
            {
                Reserve(name, d);
                var path = DiscPath(d.Key);
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, true))
                    await fs.WriteAsync(data).ConfigureAwait(false);
                d.DiscPath = path;
                return d;
            }
            catch
            {
                if (d.Key != null && Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(d.Key, d)))
                    TryDeleteFile(d.DiscPath ?? Path.Combine(DiscFolder, d.Key));
                GiveDisc(size);
                throw;
            }
        }

        static bool TryUtf8(ReadOnlySpan<Byte> data, out String text)
        {
            try
            {
                text = new UTF8Encoding(false, true).GetString(data);
                if ((text.Length > 0) && (text[0] == '\uFEFF'))
                    text = text.Substring(1);
                return true;
            }
            catch (DecoderFallbackException)
            {
                text = null;
                return false;
            }
        }

        /// <summary>
        /// Create an editable text document (always kept in memory)
        /// </summary>
        /// <param name="name">The file name (made safe, a unique suffix is added if it's taken)</param>
        /// <param name="text">The text</param>
        /// <param name="mime">The mime type, null to use the extension of the name</param>
        /// <param name="createdBy">What made it, may be null</param>
        /// <returns>The document</returns>
        /// <exception cref="InvalidOperationException">The memory of the store is full</exception>
        internal AiFileEntry AddDocument(String name, String text, String mime, String createdBy)
        {
            ThrowIfDisposed();
            text ??= "";
            mime = GetMime(mime, name);
            name = CleanName(name, mime);
            mime = GetMime(mime, name);
            if (!IsTextMime(mime))
                mime = MimeTypeMap.PlainText;
            var size = Encoding.UTF8.GetByteCount(text);
            TakeMemory(size);
            var e = NewEntry(mime, false, createdBy, AiFileLocations.Document);
            e.Text = text;
            e.Size = size;
            e.MemoryBytes = size;
            try
            {
                return Reserve(name, e);
            }
            catch
            {
                GiveMemory(size);
                throw;
            }
        }

        /// <inheritdoc />
        public async Task<String> AddDiscFile(String name, String path, bool move = true, bool temporary = false, String createdBy = null)
        {
            ThrowIfDisposed();
            var fi = new FileInfo(path ?? throw new ArgumentNullException(nameof(path)));
            if (!fi.Exists)
                throw new FileNotFoundException("The file doesn't exist", path);
            name ??= fi.Name;
            var mime = GetMime(null, name);
            name = CleanName(name, mime);
            var size = fi.Length;
            TakeDisc(size);
            var e = NewEntry(mime, temporary, createdBy, AiFileLocations.Disc);
            e.Size = size;
            e.DiscBytes = size;
            try
            {
                Reserve(name, e);
                var target = DiscPath(e.Key);
                if (move)
                    await Task.Run(() => File.Move(fi.FullName, target, true)).ConfigureAwait(false);
                else
                    await Task.Run(() => File.Copy(fi.FullName, target, true)).ConfigureAwait(false);
                e.DiscPath = target;
                return e.Url;
            }
            catch
            {
                if ((e.Key != null) && Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(e.Key, e)))
                    TryDeleteFile(e.DiscPath);
                GiveDisc(size);
                throw;
            }
        }

        /// <inheritdoc />
        public async Task<String[]> AddDiscFolder(String name, String folder, bool move = true, bool temporary = false, String createdBy = null)
        {
            ThrowIfDisposed();
            var di = new DirectoryInfo(folder ?? throw new ArgumentNullException(nameof(folder)));
            if (!di.Exists)
                throw new DirectoryNotFoundException("The folder " + folder.ToQuoted() + " doesn't exist");
            var files = di.GetFiles("*", SearchOption.AllDirectories);
            Array.Sort(files, (a, b) => StringComparer.Ordinal.Compare(a.FullName, b.FullName));
            long size = files.Sum(x => x.Length);
            name = CleanName(name ?? di.Name, null);
            //  A folder has no extension (a '.' would read as one)
            name = name.Replace('.', '_');
            TakeDisc(size);
            var f = NewEntry("inode/directory", temporary, createdBy, AiFileLocations.Folder);
            f.Size = size;
            f.DiscBytes = size;
            var added = new List<AiFileEntry>(files.Length);
            try
            {
                Reserve(name, f);
                var target = Path.Combine(DiscFolder, f.Key);
                f.DiscPath = target;
                foreach (var x in files)
                {
                    var rel = Path.GetRelativePath(di.FullName, x.FullName);
                    var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(p => CleanName(p, null)).ToArray();
                    var relName = String.Join('/', parts);
                    var path = Path.Combine(target, Path.Combine(parts));
                    PathExt.EnsureFolderExist(Path.GetDirectoryName(path));
                    if (move)
                        await Task.Run(() => File.Move(x.FullName, path, true)).ConfigureAwait(false);
                    else
                        await Task.Run(() => File.Copy(x.FullName, path, true)).ConfigureAwait(false);
                    var c = NewEntry(GetMime(null, relName), temporary, createdBy, AiFileLocations.Disc);
                    c.Folder = f;
                    c.Size = x.Length;
                    c.DiscPath = path;
                    c.Name = f.Name + "/" + relName;
                    c.Key = c.Name.ToLowerInvariant();
                    c.Url = MakeUrl(c.Name);
                    Entries[c.Key] = c;
                    added.Add(c);
                }
                return added.Select(x => x.Url).ToArray();
            }
            catch
            {
                foreach (var x in added)
                    Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(x.Key, x));
                if ((f.Key != null) && Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(f.Key, f)))
                    TryDeleteFolder(f.DiscPath);
                GiveDisc(size);
                throw;
            }
        }

        #endregion//Add

        #region Read

        /// <inheritdoc />
        public async Task<MemoryFile> TryRead(String url)
        {
            var e = Find(url);
            if ((e == null) || (e.Location == AiFileLocations.Folder))
                return null;
            var name = Path.GetFileName(e.Name);
            var mem = e.GetMemoryBytes();
            if (mem != null)
                return new MemoryFile(name, e.Mime, mem);
            var path = e.DiscPath;
            if (path == null)
                return null;
            return new MemoryFile(name, e.Mime, await File.ReadAllBytesAsync(path).ConfigureAwait(false));
        }

        /// <inheritdoc />
        public async Task<String> GetLocalPath(String url)
        {
            var e = Find(url);
            if (e == null)
                return null;
            if ((e.Location == AiFileLocations.Disc) || (e.Location == AiFileLocations.Folder))
                return e.DiscPath;
            Byte[] data;
            int version;
            String have;
            lock (e.Lock)
            {
                have = e.LocalCopy;
                version = e.Version;
                if ((have != null) && (e.LocalCopyVersion == version))
                    return have;
                data = e.GetMemoryBytes();
            }
            //  (a sub folder that can't collide with the keys of the store: they never start with a '_')
            var path = DiscPath("_local/" + e.Key);
            TakeDisc(data.Length);
            try
            {
                await File.WriteAllBytesAsync(path, data).ConfigureAwait(false);
            }
            catch
            {
                GiveDisc(data.Length);
                throw;
            }
            lock (e.Lock)
            {
                GiveDisc(e.LocalCopyBytes);
                e.LocalCopy = path;
                e.LocalCopyVersion = version;
                e.LocalCopyBytes = data.Length;
                if (e.Removed)
                {
                    GiveDisc(data.Length);
                    TryDeleteFile(path);
                    return null;
                }
            }
            return path;
        }

        /// <summary>
        /// Get a snapshot of the files (the files of a folder too)
        /// </summary>
        /// <returns>The files</returns>
        internal AiFileEntry[] GetEntries() => Entries.Values.ToArray();

        #endregion//Read

        #region Documents

        /// <summary>
        /// Get an editable document: a text file in memory (a file that is on disc, binary or too large, can't be edited)
        /// </summary>
        /// <param name="url">The url</param>
        /// <returns>The document</returns>
        /// <exception cref="ArgumentException">Not found, or not an editable document</exception>
        internal AiFileEntry GetDocument(String url)
        {
            var e = Find(url) ?? throw new ArgumentException("There is no file " + url.ToQuoted() + " in the file store (ListFiles lists the files)");
            if (e.Location != AiFileLocations.Document)
                throw new ArgumentException("The file " + url.ToQuoted() + " isn't an editable document (only text files that are kept in memory can be edited, create a document with CreateDocument)");
            return e;
        }

        /// <summary>
        /// Replace the text of a document (a new version, the earlier one is kept in its history)
        /// </summary>
        /// <param name="e">The document</param>
        /// <param name="expectedVersion">The version the change was made from, the change is refused if the document was changed since</param>
        /// <param name="text">The new text</param>
        /// <returns>The new version</returns>
        /// <exception cref="InvalidOperationException">The document changed since, or the memory of the store is full</exception>
        internal int SetDocumentText(AiFileEntry e, int expectedVersion, String text)
        {
            text ??= "";
            lock (e.Lock)
            {
                if (e.Removed)
                    throw new InvalidOperationException("The document was deleted");
                if (e.Version != expectedVersion)
                    throw new InvalidOperationException("The document was changed by another call (it's version " + e.Version + "), read it again");
                var prev = e.Text;
                var delta = AiDocumentDelta.Make(e.Version, prev, text);
                var history = e.History ??= new List<AiDocumentDelta>();
                long removedBytes = 0;
                var max = Math.Max(0, Limits.DocumentVersions);
                var drop = Math.Max(0, history.Count + 1 - max);
                for (int i = 0; i < drop && i < history.Count; ++i)
                    removedBytes += history[i].Bytes;
                var newSize = Encoding.UTF8.GetByteCount(text);
                var addBytes = (max > 0 ? delta.Bytes : 0) + newSize - e.Size - removedBytes;
                if (addBytes > 0)
                    TakeMemory(addBytes);
                else
                    GiveMemory(-addBytes);
                if (drop > 0)
                    history.RemoveRange(0, Math.Min(drop, history.Count));
                if (max > 0)
                    history.Add(delta);
                e.MemoryBytes += addBytes;
                e.Text = text;
                e.Size = newSize;
                e.Modified = DateTime.UtcNow;
                e.Touch();
                return ++e.Version;
            }
        }

        /// <summary>
        /// Get the text of a version of a document
        /// </summary>
        /// <param name="e">The document</param>
        /// <param name="version">The version, 0 or less for the current one</param>
        /// <returns>The text and the version</returns>
        /// <exception cref="ArgumentException">The version isn't kept</exception>
        internal (String Text, int Version) GetDocumentText(AiFileEntry e, int version = 0)
        {
            lock (e.Lock)
            {
                if ((version <= 0) || (version == e.Version))
                    return (e.Text, e.Version);
                var h = e.History;
                if ((version > e.Version) || (h == null) || (h.Count <= 0) || (version < h[0].Version))
                    throw new ArgumentException("Version " + version + " isn't kept, the document has versions " + ((h?.Count ?? 0) > 0 ? h[0].Version : e.Version) + " to " + e.Version);
                var t = e.Text;
                for (int i = h.Count - 1; i >= 0; --i)
                {
                    t = h[i].Undo(t);
                    if (h[i].Version == version)
                        break;
                }
                return (t, version);
            }
        }

        /// <summary>
        /// Get the oldest version of a document that is kept
        /// </summary>
        internal static int OldestVersion(AiFileEntry e)
        {
            lock (e.Lock)
                return ((e.History?.Count ?? 0) > 0) ? e.History[0].Version : e.Version;
        }

        /// <summary>
        /// Create an editable text document that the AI changes with the document tools (UpdateDocument ...), ex: a script that an application
        /// shows. The type's <see cref="AiDocumentType.Changed"/> isn't called for it (the caller knows).
        /// </summary>
        /// <param name="name">The file name with its extension (made safe, a unique suffix is added if it's taken)</param>
        /// <param name="text">The text</param>
        /// <param name="type">The application's type of the document (its checks and change notifications), null for none</param>
        /// <param name="createdBy">What made it, may be null</param>
        /// <returns>The url of the document</returns>
        /// <exception cref="InvalidOperationException">The memory of the store is full, or the store is closed</exception>
        public String CreateDocument(String name, String text, AiDocumentType type = null, String createdBy = null)
        {
            var e = AddDocument(name, text, null, createdBy);
            e.Type = type;
            return e.Url;
        }

        /// <summary>
        /// Get the text of a document
        /// </summary>
        /// <param name="url">The url of the document</param>
        /// <param name="text">The text</param>
        /// <param name="version">The version</param>
        /// <returns>False if there is no such document</returns>
        public bool TryGetText(String url, out String text, out int version)
        {
            var e = Find(url);
            if ((e == null) || (e.Location != AiFileLocations.Document))
            {
                text = null;
                version = 0;
                return false;
            }
            lock (e.Lock)
            {
                text = e.Text;
                version = e.Version;
                return !e.Removed;
            }
        }

        /// <summary>
        /// Replace the text of a document (a new version, unless the text is the same). The type's <see cref="AiDocumentType.Changed"/> isn't
        /// called (the caller knows).
        /// </summary>
        /// <param name="url">The url of the document</param>
        /// <param name="text">The new text</param>
        /// <returns>The version, 0 if there is no such document (deleted, or the store was cleared)</returns>
        /// <exception cref="InvalidOperationException">The memory of the store is full</exception>
        public int SetText(String url, String text)
        {
            var e = Find(url);
            if ((e == null) || (e.Location != AiFileLocations.Document))
                return 0;
            for (; ; )
            {
                int v;
                lock (e.Lock)
                {
                    if (e.Removed)
                        return 0;
                    if (String.Equals(e.Text, text ?? "", StringComparison.Ordinal))
                        return e.Version;
                    v = e.Version;
                }
                try
                {
                    return SetDocumentText(e, v, text);
                }
                catch (InvalidOperationException) when (!e.Removed && (Volatile.Read(ref e.Version) != v))
                {
                    //  (changed by another call in between: set it again)
                }
            }
        }

        /// <summary>
        /// The url of a file as the store gives it (the same file can be named with "../" in front, or as an absolute url)
        /// </summary>
        /// <param name="url">A url of a file</param>
        /// <returns>The url, null if it isn't a file of this store</returns>
        public String GetUrl(String url) => Find(url)?.Url;

        /// <summary>
        /// Find a document by the file name it was made with (the store adds a unique suffix to a name that is taken) or by the name it has: the one that was changed last
        /// </summary>
        /// <param name="name">The file name with its extension, ex: "Drum.sound.json"</param>
        /// <returns>The url of the document, null if there is none</returns>
        public String FindDocument(String name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return null;
            name = CleanName(name, null);
            return Entries.Values.Where(x => x.Location == AiFileLocations.Document && (name.Equals(x.Name, StringComparison.OrdinalIgnoreCase) || name.Equals(x.Wanted, StringComparison.OrdinalIgnoreCase)))
                .MaxBy(x => x.Modified)?.Url;
        }

        /// <summary>
        /// The file names of the documents with an extension
        /// </summary>
        /// <param name="extension">The extension, ex: ".sound.json"</param>
        /// <returns>The names the documents were made with, sorted, each once</returns>
        public String[] GetDocumentNames(String extension)
            => Entries.Values.Where(x => x.Location == AiFileLocations.Document && x.Name.EndsWith(extension ?? "", StringComparison.OrdinalIgnoreCase)).Select(x => x.Wanted ?? x.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        /// <summary>
        /// The application's type of a document (<see cref="AiDocumentType"/>)
        /// </summary>
        /// <param name="url">The url of the document</param>
        /// <returns>The type, null if it has none or isn't a document of this store</returns>
        public AiDocumentType GetDocumentType(String url) => Find(url)?.Type;

        /// <summary>
        /// Give a document of the store an application's type (ex: a page takes a document another chat made as one of its scripts)
        /// </summary>
        /// <param name="url">The url of the document</param>
        /// <param name="type">The type, null for none</param>
        /// <returns>False if it isn't a document of this store</returns>
        public bool SetDocumentType(String url, AiDocumentType type)
        {
            var e = Find(url);
            if ((e == null) || (e.Location != AiFileLocations.Document))
                return false;
            e.Type = type;
            return true;
        }

        /// <summary>
        /// When a file was added to the store (UTC)
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <returns>The time, null if it isn't a file of this store</returns>
        public DateTime? GetCreated(String url) => Find(url)?.Created;

        /// <summary>
        /// The files that agents made since a time, the newest first
        /// </summary>
        /// <param name="since">The time (UTC)</param>
        /// <returns>The url, the mime type and the agent that made it</returns>
        public (String Url, String Mime, String Agent)[] GetAgentFiles(DateTime since)
            => Entries.Values.Where(e => e.Folder == null && e.CreatedBy != null && e.Created >= since).OrderByDescending(e => e.Created).Select(e => (e.Url, e.Mime, e.CreatedBy)).ToArray();

        #endregion//Documents

        #region Remove

        /// <summary>
        /// Remove an entry (and the files of a folder), its bytes are given back
        /// </summary>
        /// <returns>True if it was removed</returns>
        bool RemoveEntry(AiFileEntry e)
        {
            if (!Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(e.Key, e)))
                return false;
            String local;
            lock (e.Lock)
            {
                e.Removed = true;
                local = e.LocalCopy;
                e.LocalCopy = null;
                GiveDisc(e.LocalCopyBytes);
                e.LocalCopyBytes = 0;
                e.Data = null;
                e.Handler = null;
            }
            GiveMemory(e.MemoryBytes);
            GiveDisc(e.DiscBytes);
            TryDeleteFile(local);
            var changed = e.Type?.Changed;
            if (changed != null)
            {
                try
                {
                    changed(new AiDocumentChange
                    {
                        Kind = AiDocumentChanges.Removed,
                        Url = e.Url,
                        Name = e.Name,
                        Text = e.Text,
                        Version = e.Version,
                        Store = this,
                    });
                }
                catch
                {
                }
            }
            if (e.Location == AiFileLocations.Folder)
            {
                var prefix = e.Key + "/";
                foreach (var c in Entries.Values.Where(x => x.Folder == e).ToArray())
                    if (c.Key.StartsWith(prefix, StringComparison.Ordinal))
                        Entries.TryRemove(new KeyValuePair<String, AiFileEntry>(c.Key, c));
                TryDeleteFolder(e.DiscPath);
            }
            else if (e.Location == AiFileLocations.Disc)
            {
                if (e.Folder == null)
                    TryDeleteFile(e.DiscPath);
            }
            return true;
        }

        /// <inheritdoc />
        public bool Delete(String url)
        {
            var e = Find(url);
            if (e == null)
                return false;
            //  (a file of a folder is deleted with its folder)
            return RemoveEntry(e.Folder ?? e);
        }

        /// <summary>
        /// Delete the files whose names match a wild card pattern (* any text, ? one char, case is ignored)
        /// </summary>
        /// <param name="pattern">The pattern, ex: "draft_*.png"</param>
        /// <returns>The urls of the deleted files</returns>
        /// <param name="keep">Answers true for a file to keep, null for none</param>
        internal String[] DeleteMatching(String pattern, Func<String, bool> keep = null)
        {
            pattern = pattern?.Trim().ToLowerInvariant();
            if (String.IsNullOrEmpty(pattern))
                return [];
            List<String> deleted = new();
            foreach (var e in Entries.Values.Where(x => x.Folder == null).ToArray())
                if (Glob(e.Key, pattern) && !(keep?.Invoke(e.Url) ?? false) && RemoveEntry(e))
                    deleted.Add(e.Url);
            return deleted.ToArray();
        }

        /// <summary>
        /// Remove the files that haven't been used for <see cref="Lifetime"/> (expiring stores)
        /// </summary>
        /// <returns>The number of removed files</returns>
        internal int RemoveExpired()
        {
            var l = Lifetime;
            if (!l.HasValue)
                return 0;
            var old = (DateTime.UtcNow - l.Value).Ticks;
            int count = 0;
            foreach (var e in Entries.Values.Where(x => x.Folder == null).ToArray())
                if ((Interlocked.Read(ref e.LastUsedTicks) < old) && RemoveEntry(e))
                    ++count;
            return count;
        }

        /// <summary>
        /// Remove all files (the store stays open)
        /// </summary>
        public void Clear()
        {
            foreach (var e in Entries.Values.ToArray())
                RemoveEntry(e);
            AiFileStore shared;
            lock (SharedLock)
                shared = SharedCopies;
            shared?.Clear();
        }

        /// <summary>
        /// Remove all files and close the store
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref IsDisposedFlag, 1) != 0)
                return;
            foreach (var e in Entries.Values.ToArray())
                RemoveEntry(e);
            AiFileStore shared;
            lock (SharedLock)
            {
                shared = SharedCopies;
                SharedCopies = null;
            }
            shared?.Dispose();
            var folder = DiscFolder;
            Task.Run(() => TryDeleteFolder(folder));
            OnDisposed?.Invoke(this);
        }

        /// <summary>
        /// Match a text against a wild card pattern in linear time: * matches any text, ? one char
        /// </summary>
        internal static bool Glob(String text, String pattern)
        {
            int t = 0, p = 0, star = -1, mark = 0;
            while (t < text.Length)
            {
                if ((p < pattern.Length) && ((pattern[p] == '?') || (pattern[p] == text[t])))
                {
                    ++t;
                    ++p;
                    continue;
                }
                if ((p < pattern.Length) && (pattern[p] == '*'))
                {
                    star = p++;
                    mark = t;
                    continue;
                }
                if (star < 0)
                    return false;
                p = star + 1;
                t = ++mark;
            }
            while ((p < pattern.Length) && (pattern[p] == '*'))
                ++p;
            return p == pattern.Length;
        }

        #endregion//Remove

        #region Shared copies

        /// <summary>
        /// Get the store of the copies of this store that other users of the chat can read (made the first time, disposed with this store)
        /// </summary>
        /// <param name="auth">The auth tokens that a user needs to read the copies (the join auth of the chat)</param>
        /// <returns>The store of the copies</returns>
        internal AiFileStore GetSharedCopies(IReadOnlyList<String> auth)
        {
            lock (SharedLock)
            {
                ThrowIfDisposed();
                return SharedCopies ??= Service.CreateSharedStore(this, auth);
            }
        }

        #endregion//Shared copies
    }
}
