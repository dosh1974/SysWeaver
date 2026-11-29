using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Compression;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{

    /*  The file browser of the signed in user (srcWeb/userStorage/index.html) and the profile card (auth/Profile.html):
     *  - Overview: GetMyStorageStats (usage, limits, counts), GetMyStorage (stats + every file and link with what may be done with it).
     *  - Files: DeleteStoredFiles (several), SetStoredFileScope (private / protected / public), SaveStoredTextFile (the text editor), PrepareZipDownload.
     *  - Links: CreateStoredLink (one file, or several files grouped on the page userStorage/link.html), GetLinkFiles (that page, for anyone who may open the link).
     *  Rules (enforced here, the page only shows them):
     *  - A file that is part of a link can't be deleted or moved to another scope (the link would show a missing file): delete the link first.
     *  - Files that other features maintain (not user deletable, ex: the copies the chat stores for a link) can't be deleted, moved or edited by the user.
     *  - Every api only works on the files of the signed in user (the user segment of the url), no admin bypass.
     */


    /// <summary>
    /// Storage usage and limits of the signed in user (<see cref="UserStorageService.GetMyStorageStats"/>)
    /// </summary>
    public sealed class UserStorageStats
    {
        /// <summary>The bytes used (files and links, as counted towards the quota: whole disc sectors)</summary>
        public long UsedBytes;
        /// <summary>The disc quota in bytes (when exceeded the least recently viewed files are deleted)</summary>
        public long QuotaBytes;
        /// <summary>The bytes used by files</summary>
        public long FileBytes;
        /// <summary>The bytes used by links (the link itself, not its files)</summary>
        public long LinkBytes;
        /// <summary>The number of files</summary>
        public int FileCount;
        /// <summary>The number of private files</summary>
        public int PrivateCount;
        /// <summary>The number of protected files (signed in users with the link)</summary>
        public int ProtectedCount;
        /// <summary>The number of public files (anyone with the link)</summary>
        public int PublicCount;
        /// <summary>The number of links</summary>
        public int LinkCount;
        /// <summary>The number of files that are part of at least one link (they can't be deleted until the link is)</summary>
        public int LinkedFileCount;
        /// <summary>The number of files that other features maintain (the user can't delete them, they go with their link or expire)</summary>
        public int SystemFileCount;
        /// <summary>The largest file that may be uploaded in bytes (the largest of the enabled upload scopes), 0 if uploads are not enabled</summary>
        public long MaxFileSize;
        /// <summary>The days a file is kept after it was last viewed, per scope: private, protected, public</summary>
        public int[] RetentionDays;
        /// <summary>The scopes that the user may upload to, make files or create links in (private is always allowed)</summary>
        public UserStorageScopeInfo[] Scopes;
        /// <summary>The maximum number of files in one zip download</summary>
        public int ZipMaxFiles;
        /// <summary>The maximum total size of the files in one zip download in bytes</summary>
        public long ZipMaxBytes;
        /// <summary>True if large icons are thumbnails (a ThumbnailService is running), else they are file type icons</summary>
        public bool Thumbnails;
        /// <summary>The file browser page (relative to the site root)</summary>
        public String Page;
    }

    /// <summary>
    /// What the signed in user may do with a scope (<see cref="UserStorageStats.Scopes"/>)
    /// </summary>
    public sealed class UserStorageScopeInfo
    {
        /// <summary>The scope</summary>
        public UserStorageScopes Scope;
        /// <summary>True if files may be moved to this scope and links created in it</summary>
        public bool Allowed;
        /// <summary>The upload repository of the scope for the file uploader (ex: "UserProtected"), null if uploads to the scope are not enabled (or not allowed)</summary>
        public String UploadRepo;
        /// <summary>The largest file that may be uploaded to the scope in bytes</summary>
        public long MaxFileSize;
        /// <summary>The allowed file extensions (comma separated), null for any</summary>
        public String Whitelist;
        /// <summary>The refused file extensions (comma separated), null for none</summary>
        public String Blacklist;
    }

    /// <summary>
    /// A stored file of the signed in user, with what may be done with it (<see cref="UserStorageService.GetMyStorage"/>)
    /// </summary>
    public sealed class UserStorageItem
    {
        /// <summary>The url of the file (relative to the site root, the name not escaped): the id of the file for the api's</summary>
        public String Url;
        /// <summary>The url to open or download the file (relative to the site root, the name escaped)</summary>
        public String Href;
        /// <summary>The file name</summary>
        public String Name;
        /// <summary>The file extension in lower case without the dot, "" for none</summary>
        public String Ext;
        /// <summary>The mime type</summary>
        public String Mime;
        /// <summary>The size on disc (as counted towards the quota)</summary>
        public long Size;
        /// <summary>The scope</summary>
        public UserStorageScopes Scope;
        /// <summary>A protected file: "" = any signed in user, else the comma separated tokens of which one is required. Null for a public file</summary>
        public String Auth;
        /// <summary>The compression on disc, null for none</summary>
        public String Comp;
        /// <summary>When the file was saved (UTC)</summary>
        public DateTime Saved;
        /// <summary>When the file was last viewed (UTC)</summary>
        public DateTime LastViewed;
        /// <summary>When the file expires if not viewed again (UTC)</summary>
        public DateTime Expires;
        /// <summary>True if the file may be deleted and moved to another scope now</summary>
        public bool Deletable;
        /// <summary>Why it can't be deleted or moved: "Link" (it is part of a link, delete the link first), "System" (another feature maintains it), null if it can</summary>
        public String Blocked;
        /// <summary>The links that the file is part of (their urls), null for none</summary>
        public String[] Links;
        /// <summary>The page that shows the file (the registered extension viewer, relative to the site root), null if there is none</summary>
        public String Viewer;
        /// <summary>The page that edits the file (the registered extension editor, saving with <see cref="UserStorageService.SaveStoredTextFile"/>), null if it can't be edited</summary>
        public String Editor;
        /// <summary>The url of a thumbnail (relative to the site root), null if there is no thumbnail service</summary>
        public String Thumb;
    }

    /// <summary>
    /// A stored link of the signed in user (<see cref="UserStorageService.GetMyStorage"/>)
    /// </summary>
    public sealed class UserStorageLinkItem
    {
        /// <summary>The url of the link (relative to the site root, ends with ".html"): open it to see what it shows, the id of the link for the api's</summary>
        public String Url;
        /// <summary>The name of the link (its random part)</summary>
        public String Name;
        /// <summary>"File" (shows one stored file), "Group" (shows a list of files, userStorage/link.html) or "Page" (a page of the site, ex: a chart with its data file)</summary>
        public String Kind;
        /// <summary>What the link shows (relative to the site root), null for a group</summary>
        public String Target;
        /// <summary>A short name of what it shows: the file name, the page name, or the number of files of a group</summary>
        public String Title;
        /// <summary>The scope</summary>
        public UserStorageScopes Scope;
        /// <summary>A protected link: "" = any signed in user, else the comma separated tokens of which one is required. Null for a public link</summary>
        public String Auth;
        /// <summary>The size of the link itself on disc</summary>
        public long Size;
        /// <summary>When the link was saved (UTC)</summary>
        public DateTime Saved;
        /// <summary>When the link was last viewed (UTC)</summary>
        public DateTime LastViewed;
        /// <summary>When the link expires if not viewed again (UTC)</summary>
        public DateTime Expires;
        /// <summary>The stored files that are part of the link (their urls, as in <see cref="UserStorageItem.Url"/>)</summary>
        public String[] Files;
        /// <summary>The number of files of the link that no longer exist (expired or removed)</summary>
        public int Missing;
    }

    /// <summary>
    /// Everything the file browser shows (<see cref="UserStorageService.GetMyStorage"/>)
    /// </summary>
    public sealed class UserStorageContent
    {
        /// <summary>Usage and limits</summary>
        public UserStorageStats Stats;
        /// <summary>The files</summary>
        public UserStorageItem[] Files;
        /// <summary>The links</summary>
        public UserStorageLinkItem[] Links;
    }

    /// <summary>
    /// Move a stored file to another scope (<see cref="UserStorageService.SetStoredFileScope"/>)
    /// </summary>
    public sealed class UserStorageScopeChange
    {
        /// <summary>The url of the file (<see cref="UserStorageItem.Url"/>)</summary>
        public String Url;
        /// <summary>The new scope (protected = any signed in user with the link)</summary>
        public UserStorageScopes Scope;
    }

    /// <summary>
    /// Create a link (<see cref="UserStorageService.CreateStoredLink"/>)
    /// </summary>
    public sealed class UserStorageLinkRequest
    {
        /// <summary>The urls of the files (<see cref="UserStorageItem.Url"/>): one file is shown as it is, several are listed on a page</summary>
        public String[] Files;
        /// <summary>Who may open the link: private (only you), protected (signed in users with the link), public (anyone with the link)</summary>
        public UserStorageScopes Scope;
    }

    /// <summary>
    /// The result of an operation on several files (<see cref="UserStorageService.DeleteStoredFiles"/>)
    /// </summary>
    public sealed class UserStorageBulkResult
    {
        /// <summary>The urls of the files that were deleted</summary>
        public String[] Done;
        /// <summary>The files that were not deleted, with the reason</summary>
        public UserStorageFailure[] Failed;
    }

    /// <summary>
    /// A file that an operation was not done on
    /// </summary>
    public sealed class UserStorageFailure
    {
        /// <summary>The url of the file</summary>
        public String Url;
        /// <summary>"Link" (part of a link), "System" (maintained by another feature), "Gone" (not found) or "Invalid" (not a file of the user)</summary>
        public String Code;
        /// <summary>The reason in English</summary>
        public String Reason;
    }

    /// <summary>
    /// A prepared zip download (<see cref="UserStorageService.PrepareZipDownload"/>)
    /// </summary>
    public sealed class UserStorageZipTicket
    {
        /// <summary>The url to download the zip from (relative to the site root), valid once, for 2 minutes, in this session</summary>
        public String Url;
        /// <summary>The file name of the zip</summary>
        public String Name;
        /// <summary>The number of files</summary>
        public int Files;
        /// <summary>The size of the files on disc in bytes (compressed files are larger in the zip)</summary>
        public long Bytes;
    }

    /// <summary>
    /// The files of a link (<see cref="UserStorageService.GetLinkFiles"/>)
    /// </summary>
    public sealed class UserStorageLinkView
    {
        /// <summary>The files that the caller may read</summary>
        public UserStorageLinkFile[] Files;
        /// <summary>The number of files of the link that are missing (expired) or that the caller may not read</summary>
        public int Hidden;
        /// <summary>When the link was saved (UTC)</summary>
        public DateTime Saved;
    }

    /// <summary>
    /// A file of a link (<see cref="UserStorageLinkView"/>)
    /// </summary>
    public sealed class UserStorageLinkFile
    {
        /// <summary>The file name</summary>
        public String Name;
        /// <summary>The url of the file (relative to the site root, escaped)</summary>
        public String Href;
        /// <summary>The file extension in lower case without the dot</summary>
        public String Ext;
        /// <summary>The mime type</summary>
        public String Mime;
        /// <summary>The size on disc in bytes</summary>
        public long Size;
        /// <summary>The viewer page (relative to the site root), null for none</summary>
        public String Viewer;
        /// <summary>A thumbnail url (relative to the site root), null for none</summary>
        public String Thumb;
    }


    public sealed partial class UserStorageService
    {
        /// <summary>
        /// The file browser page (srcWeb/userStorage/index.html, relative to the site root)
        /// </summary>
        public const String BrowserPage = "userStorage/index.html";

        /// <summary>
        /// The page that lists the files of a link that groups several files (srcWeb/userStorage/link.html)
        /// </summary>
        public const String GroupPage = "userStorage/link.html";

        /// <summary>
        /// The reason a file that is part of a link can't be deleted or moved
        /// </summary>
        const String FileInLinkMessage = "The file is part of a link: delete the link first";

        /// <summary>
        /// The query of a thumbnail request ("storage/.../name.png?thumb"), answered by the thumbnail service when there is one
        /// </summary>
        const String ThumbQuery = "thumb";

        /// <summary>
        /// The size of the thumbnails of the large icons view
        /// </summary>
        const int ThumbSize = 192;

        /// <summary>
        /// The most files in one link and in one bulk delete
        /// </summary>
        const int MaxLinkFiles = 100;
        const int MaxBulkFiles = 1000;

        /// <summary>
        /// Upload settings per scope (index = <see cref="UserStorageScopes"/>), null if uploads to that scope are not enabled
        /// </summary>
        UserStorageUpload[] ScopeUploads;

        /// <summary>
        /// The upload repo key per scope (index = <see cref="UserStorageScopes"/>)
        /// </summary>
        static readonly String[] ScopeRepos = ["UserPrivate", "UserProtected", "UserPublic"];

        int ZipMaxFiles;
        long ZipMaxBytes;
        String ZipUrlPrefix;
        int MaxLinksPerUser;

        void InitBrowser(UserStorageParams p)
        {
            MaxLinksPerUser = Math.Max(1, p.MaxLinksPerUser);
            ZipMaxPerUser = Math.Max(1, p.ZipMaxPerUser);
            ZipStallTimeout = TimeSpan.FromSeconds(Math.Max(1, p.ZipStallSeconds));
            ScopeUploads = [p.UploadPrivate, p.UploadProtected, p.UploadPublic];
            ZipMaxFiles = Math.Max(1, p.ZipMaxFiles);
            ZipMaxBytes = ((long)Math.Max(1, p.ZipMaxMb)) << 20;
            ZipUrlPrefix = BaseUrlPrefix + "_zip/";
        }

        #region Urls

        /// <summary>
        /// A parsed url of a stored file or link
        /// </summary>
        sealed class StorageRef
        {
            /// <summary>The url (relative to the site root, the name as on disc, not escaped)</summary>
            public String Url;
            public String UserPath;
            public String Scope;
            public String Rnd;
            public int Shard;
            /// <summary>The file name as on disc (without any compression extension), for a link the ".html" name</summary>
            public String Name;
            public bool IsLink;
            public FileInfo Fi;
            public ICompType Comp;
        }

        /// <summary>
        /// Parse the url of a stored file or link and find it on disc.
        /// Accepts urls relative to the site root, with leading "../" or "/", or absolute urls of this site (the request prefix).
        /// Every segment must be a plain name and the path must stay inside the shard folder.
        /// </summary>
        /// <param name="x">The parsed url</param>
        /// <param name="url">The url</param>
        /// <param name="context">The request (for absolute urls), can be null</param>
        /// <param name="mustExist">If true the file must exist</param>
        /// <returns>True if the url is a valid storage url (and the file exists, when required)</returns>
        bool TryParseRef(out StorageRef x, String url, HttpServerRequest context, bool mustExist = true)
        {
            x = null;
            if (String.IsNullOrEmpty(url) || (url.Length > 2048))
                return false;
            var q = url.IndexOfAny(['?', '#']);
            if (q >= 0)
                url = url.Substring(0, q);
            var pre = context?.Prefix;
            if (!String.IsNullOrEmpty(pre) && url.StartsWith(pre, StringComparison.OrdinalIgnoreCase))
                url = url.Substring(pre.Length);
            else if (url.Contains("://", StringComparison.Ordinal))
                return false;
            while (url.FastStartsWith("../"))
                url = url.Substring(3);
            url = url.TrimStart('/');
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!url.FastStartsWith(bp))
                    return false;
                r = 1;
            }
            var parts = url.Split('/');
            if (parts.Length != (5 + r))
                return false;
            if (!uint.TryParse(parts[3 + r], out var shard))
                return false;
            var paths = Paths;
            if (shard >= (uint)paths.Length)
                return false;
            var rnd = parts[2 + r];
            if (!IsPlainSegment(rnd))
                return false;
            var isLink = rnd.FastEquals("l");
            var name = parts[4 + r];
            var o = new StorageRef
            {
                UserPath = parts[r],
                Scope = parts[1 + r],
                Rnd = rnd,
                Shard = (int)shard,
                IsLink = isLink,
            };
            //  The name as is, else url decoded (an escaped url, ex: from a viewer or editor)
            if (!TryFindDisc(o, name) && !(name.Contains('%') && TryFindDisc(o, Uri.UnescapeDataString(name))))
            {
                if (mustExist)
                    return false;
                if (o.Name == null)
                    return false;
            }
            o.Url = bp + String.Join('/', o.UserPath, o.Scope, o.Rnd, o.Shard, o.Name);
            x = o;
            return true;
        }

        /// <summary>
        /// Find the disc file of a parsed url (sets Name, and Fi and Comp if it exists)
        /// </summary>
        bool TryFindDisc(StorageRef o, String name)
        {
            String discName = name;
            if (o.IsLink)
            {
                discName = TrimLinkFilename(name);
                if (discName == null)
                    return false;
                discName = String.Concat(discName, ".", Ser.Extension);
            }
            if (!TryCombineSafe(out var path, Paths[o.Shard], o.UserPath, o.Scope, o.Rnd, discName))
                return false;
            o.Name = name;
            if (!GetDiscFile(out var _, out var comp, out var fi, path))
                return false;
            o.Fi = fi;
            o.Comp = comp;
            return true;
        }

        /// <summary>
        /// The random folder (3rd segment) of a storage url, null if it isn't one
        /// </summary>
        String GetRandomFolder(String url)
        {
            if (url == null)
                return null;
            while (url.FastStartsWith("../"))
                url = url.Substring(3);
            url = url.TrimStart('/');
            var bp = BaseUrlPrefix;
            int r = 0;
            if (bp.Length > 0)
            {
                if (!url.FastStartsWith(bp))
                    return null;
                r = 1;
            }
            var parts = url.Split('/');
            if (parts.Length != (5 + r))
                return null;
            return parts[2 + r];
        }

        /// <summary>
        /// True if the files of a random folder may be deleted by the user (uploads are in "u", links in "l", others end with the flags char)
        /// </summary>
        static bool IsUserDeletableFolder(String rnd)
        {
            if (String.IsNullOrEmpty(rnd))
                return false;
            if (rnd.Length == 1)
                return rnd[0] == 'u';
            var flags = (UserStorageFileFlags)(rnd[rnd.Length - 1] - 'a');
            return (flags & UserStorageFileFlags.UserDeletable) != 0;
        }

        /// <summary>
        /// The url as a comparison key: without "../" or "/" in front and url decoded (link files may be stored escaped or not)
        /// </summary>
        static String UrlKey(String url)
        {
            if (url == null)
                return null;
            var q = url.IndexOfAny(['?', '#']);
            if (q >= 0)
                url = url.Substring(0, q);
            while (url.FastStartsWith("../"))
                url = url.Substring(3);
            url = url.TrimStart('/');
            return url.Contains('%') ? Uri.UnescapeDataString(url) : url;
        }

        /// <summary>
        /// The url to open a stored file (the name escaped)
        /// </summary>
        static String ToHref(String url)
        {
            var i = url.LastIndexOf('/');
            return String.Concat(url.AsSpan(0, i + 1), Uri.EscapeDataString(url.Substring(i + 1)));
        }

        /// <summary>
        /// The scope of a scope folder ("private", "public", "protected" or "_token1_token2") and the auth of it
        /// </summary>
        static UserStorageScopes ScopeOfFolder(String folder, out String auth)
        {
            auth = "";
            if (folder.FastEquals("private"))
                return UserStorageScopes.Private;
            if (folder.FastEquals("public"))
            {
                auth = null;
                return UserStorageScopes.Public;
            }
            if ((folder.Length > 0) && (folder[0] == '_'))
                auth = String.Join(',', folder.Split('_', StringSplitOptions.RemoveEmptyEntries));
            return UserStorageScopes.Protected;
        }

        static String FolderOfScope(UserStorageScopes s)
            => s switch
            {
                UserStorageScopes.Private => "private",
                UserStorageScopes.Public => "public",
                _ => "protected",
            };

        /// <summary>
        /// The signed in user of a request (not an api key)
        /// </summary>
        static Authorization BrowserUser(HttpServerRequest context)
        {
            var a = context?.Session?.Auth;
            if (a == null)
                throw new NoUserLoggedInException();
            return a;
        }

        /// <summary>
        /// Parse a url of a file of the signed in user (403 for a file of someone else, 409 if it doesn't exist)
        /// </summary>
        StorageRef OwnFile(String url, HttpServerRequest context, String userPath, bool allowLink = false)
        {
            if (!TryParseRef(out var x, url, context, false))
                throw new HttpResponseException(400, "Not a stored file: " + (url?.Length > 200 ? url.Substring(0, 200) : url));
            if (!String.Equals(x.UserPath, userPath, StringComparison.Ordinal))
                throw new UserNotAllowedException();
            if (x.IsLink && !allowLink)
                throw new HttpResponseException(400, "This is a link, not a file");
            if (x.Fi == null)
                throw HttpResponseException.Gone("The file was not found (it may already be deleted): refresh the list");
            return x;
        }

        #endregion//Urls

        #region Links of a user

        /// <summary>
        /// A link of a user and the files it uses
        /// </summary>
        sealed class LinkEntry
        {
            public StoredUrl Info;
            public String Target;
            public String[] Files;
        }

        /// <summary>
        /// The links of a user and, per file (<see cref="UrlKey"/>), the links it is part of
        /// </summary>
        sealed class UserLinks
        {
            public List<LinkEntry> Links = new List<LinkEntry>();
            public Dictionary<String, List<String>> ByFile = new Dictionary<String, List<String>>(StringComparer.Ordinal);
        }

        /// <summary>
        /// Every link file of a user on disc: (the url of the link, the disc file)
        /// </summary>
        IEnumerable<ValueTuple<String, String>> EnumLinkDiscFiles(String userPath)
        {
            var paths = Paths;
            var ext = "." + Ser.Extension;
            var compExt = CompExt;
            for (int i = 0; i < paths.Length; ++i)
            {
                var user = Path.Combine(paths[i], userPath);
                if (!Directory.Exists(user))
                    continue;
                String[] scopes;
                try
                {
                    scopes = Directory.GetDirectories(user);
                }
                catch
                {
                    continue;
                }
                foreach (var scopeDir in scopes)
                {
                    var l = Path.Combine(scopeDir, "l");
                    if (!Directory.Exists(l))
                        continue;
                    var scope = Path.GetFileName(scopeDir);
                    foreach (var f in Directory.GetFiles(l))
                    {
                        var n = Path.GetFileName(f);
                        if ((compExt != null) && n.FastEndsWith(compExt))
                            n = n.Substring(0, n.Length - compExt.Length);
                        if (!n.FastEndsWith(ext))
                            continue;
                        n = n.Substring(0, n.Length - ext.Length);
                        yield return ValueTuple.Create(BaseUrlPrefix + String.Join('/', userPath, scope, "l", i, n + ".html"), f);
                    }
                }
            }
        }

        UserStorageLink TryLoadLink(String file)
        {
            try
            {
                return InternalLoadLink(file);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The keys (<see cref="UrlKey"/>) of every file that is part of a link of the user, read from disc (not cached)
        /// </summary>
        HashSet<String> GetLinkedFileKeys(String userPath)
        {
            var res = new HashSet<String>(StringComparer.Ordinal);
            foreach (var x in EnumLinkDiscFiles(userPath))
            {
                var files = TryLoadLink(x.Item2)?.Files;
                if (files == null)
                    continue;
                foreach (var f in files)
                {
                    var k = UrlKey(f);
                    if (k != null)
                        res.Add(k);
                }
            }
            return res;
        }

        /// <summary>
        /// True if a file is part of any link of the user (read from disc, not cached)
        /// </summary>
        /// <param name="userPath">The user path (the owner of the file)</param>
        /// <param name="fileUrl">The url of the file</param>
        /// <returns>True if a link uses the file</returns>
        bool IsFileInAnyLink(String userPath, String fileUrl)
            => GetLinkedFileKeys(userPath).Contains(UrlKey(fileUrl));

        async Task<UserLinks> FetchUserLinks(String key)
        {
            using var _ = PerfMon.Track(nameof(FetchUserLinks));
            var userGuid = key.Split('\n')[0];
            var urls = (await FetchStoredUrls(userGuid).ConfigureAwait(false)).Item1;
            var res = new UserLinks();
            foreach (var u in urls)
            {
                if (!TryParseRef(out var x, u.Url, null))
                    continue;
                var link = TryLoadLink(x.Fi.FullName);
                if (link == null)
                    continue;
                var files = (link.Files ?? []).Where(f => !String.IsNullOrEmpty(f)).Select(f => UrlKey(f)).Distinct(StringComparer.Ordinal).ToArray();
                res.Links.Add(new LinkEntry { Info = u, Target = link.Url, Files = files });
                foreach (var f in files)
                {
                    if (!res.ByFile.TryGetValue(f, out var l))
                        res.ByFile[f] = l = new List<String>();
                    l.Add(u.Url);
                }
            }
            return res;
        }

        Func<String, Task<UserLinks>> FetchUserLinksFunc;

        readonly FastMemCache<String, UserLinks> UserLinksCache = new FastMemCache<String, UserLinks>(TimeSpan.FromSeconds(14), StringComparer.Ordinal);

        ValueTask<UserLinks> GetUserLinks(HttpServerRequest context)
        {
            var session = context.Session;
            var key = String.Join('\n', BrowserUser(context).Guid, session.CacheTimeStamp);
            return UserLinksCache.GetOrUpdateAsync(key, FetchUserLinksFunc ??= FetchUserLinks);
        }

        #endregion//Links of a user

        #region Scopes

        /// <summary>
        /// True if the user may put files and links in a scope: private always, protected and public only when uploads to the scope are enabled
        /// (<see cref="UserStorageParams.UploadProtected"/>, <see cref="UserStorageParams.UploadPublic"/>) and the user has the upload auth of it
        /// (making a file public is the same as uploading it as public).
        /// </summary>
        bool CanUseScope(HttpServerRequest context, UserStorageScopes scope)
        {
            if (scope == UserStorageScopes.Private)
                return true;
            var i = (int)scope;
            if ((i < 0) || (i >= ScopeUploads.Length))
                return false;
            var u = ScopeUploads[i];
            if (u == null)
                return false;
            var a = u.Auth ?? "";
            if (a.FastEquals("-"))
                a = "";
            return context.Session.IsValid(Authorization.GetRequiredTokens(a));
        }

        /// <summary>
        /// The extension rules of the upload settings of a scope (a file moved to the scope must follow them)
        /// </summary>
        static bool IsAllowedExtension(UserStorageUpload u, String name)
        {
            if (u == null)
                return true;
            var ext = Path.GetExtension(name).FastTrimStartToLower('.');
            static IEnumerable<String> List(String s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.FastTrimStartToLower('.'));
            var w = u.Whitelist?.Trim();
            if (!String.IsNullOrEmpty(w))
                return List(w).Contains(ext, StringComparer.Ordinal);
            var b = u.Blacklist?.Trim();
            if (!String.IsNullOrEmpty(b))
                return !List(b).Contains(ext, StringComparer.Ordinal);
            return true;
        }

        #endregion//Scopes

        #region Thumbnails

        IFileTransformer ThumbService;
        String ThumbKey;
        readonly Object ThumbLock = new Object();

        /// <summary>
        /// The thumbnail service (SysWeaver.MicroService.ThumbnailService, found at run time: there is no project reference) and the key of the thumbnail size
        /// of the large icons view (added to the service once with its AddThumbSize)
        /// </summary>
        /// <returns>The key, null if there is no thumbnail service</returns>
        String GetThumbKey()
        {
            var k = ThumbKey;
            if (k != null)
                return k;
            var m = Manager;
            if (m == null)
                return null;
            lock (ThumbLock)
            {
                if (ThumbKey != null)
                    return ThumbKey;
                foreach (var x in m.GetAll<IFileTransformer>())
                {
                    var t = x.GetType();
                    if (!String.Equals(t.FullName, "SysWeaver.MicroService.ThumbnailService", StringComparison.Ordinal))
                        continue;
                    var add = t.GetMethod("AddThumbSize", [typeof(int), typeof(int), typeof(String)]);
                    if (add == null)
                        continue;
                    try
                    {
                        k = add.Invoke(x, [ThumbSize, ThumbSize, null]) as String;
                    }
                    catch
                    {
                        k = null;
                    }
                    if (String.IsNullOrEmpty(k))
                        continue;
                    ThumbService = x;
                    ThumbKey = k;
                    return k;
                }
            }
            return null;
        }

        Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> CachedAsyncHandler;

        /// <summary>
        /// The handler of the module: thumbnails ("?thumb", made by the thumbnail service) are async, everything else is <see cref="Handler(HttpServerRequest)"/>
        /// </summary>
        public Func<HttpServerRequest, ValueTask<IHttpRequestHandler>> AsyncHandler => CachedAsyncHandler ??= HandleAsync;

        ValueTask<IHttpRequestHandler> HandleAsync(HttpServerRequest context)
        {
            var qs = context.QueryStringStart;
            if ((qs > 0) && context.Url.AsSpan(qs).SequenceEqual(ThumbQuery))
                return HandleThumbAsync(context);
            return new ValueTask<IHttpRequestHandler>(Handler(context));
        }

        async ValueTask<IHttpRequestHandler> HandleThumbAsync(HttpServerRequest context)
        {
            //  The same access checks as the file (a thumbnail doesn't count as a view)
            if (!Validate(out var fi, out var mime, out var compType, out var isLink, out var _, context, context.LocalUrl, false))
                return null;
            if (isLink)
                return null;
            var key = GetThumbKey();
            var ts = ThumbService;
            if ((key == null) || (ts == null))
                return null;
            using var _ = PerfMon.Track("Thumbnail");
            return await ts.Modify(key, mime, fi, Opt, true, compType, false, false).ConfigureAwait(false);
        }

        #endregion//Thumbnails

        #region Overview

        async Task<UserStorageStats> BuildStats(HttpServerRequest context, IReadOnlyList<StoredFile> files, UserLinks links)
        {
            var a = BrowserUser(context);
            var quota = await GetMaxSize(a.Guid).ConfigureAwait(false);
            var defRetention = Retention;
            var retention = defRetention;
            var puh = PerUserHandler;
            if (puh != null)
                retention = (await puh.GetUserDataRetention(a.Guid).ConfigureAwait(false)) ?? retention;
            var times = retention.Get(defRetention);
            var s = new UserStorageStats
            {
                QuotaBytes = quota,
                RetentionDays = times.Select(x => (int)Math.Round(x.TotalDays)).ToArray(),
                ZipMaxFiles = ZipMaxFiles,
                ZipMaxBytes = ZipMaxBytes,
                Thumbnails = GetThumbKey() != null,
                Page = BrowserPage,
            };
            foreach (var f in files)
            {
                s.FileBytes += f.Size;
                ++s.FileCount;
                var sc = ScopeOfFolder(f.Url.Split('/')[BaseUrlPrefix.Length > 0 ? 2 : 1], out var _);
                switch (sc)
                {
                    case UserStorageScopes.Private: ++s.PrivateCount; break;
                    case UserStorageScopes.Protected: ++s.ProtectedCount; break;
                    default: ++s.PublicCount; break;
                }
                if (links.ByFile.ContainsKey(UrlKey(f.Url)))
                    ++s.LinkedFileCount;
                if (!IsUserDeletableFolder(GetRandomFolder(f.Url)))
                    ++s.SystemFileCount;
            }
            foreach (var l in links.Links)
            {
                ++s.LinkCount;
                s.LinkBytes += l.Info.Size;
            }
            s.UsedBytes = s.FileBytes + s.LinkBytes;
            var scopes = new List<UserStorageScopeInfo>();
            var haveUploader = FileUploader != null;
            foreach (var sc in new[] { UserStorageScopes.Private, UserStorageScopes.Protected, UserStorageScopes.Public })
            {
                var u = ScopeUploads[(int)sc];
                var info = new UserStorageScopeInfo
                {
                    Scope = sc,
                    Allowed = CanUseScope(context, sc),
                };
                if (haveUploader && (u != null) && IsUploadAllowed(context, u))
                {
                    info.UploadRepo = ScopeRepos[(int)sc];
                    var max = u.MaxFileSize;
                    info.MaxFileSize = ((max <= 0) || (max > quota)) ? quota : max;
                    info.Whitelist = String.IsNullOrWhiteSpace(u.Whitelist) ? null : u.Whitelist;
                    info.Blacklist = (info.Whitelist != null) || String.IsNullOrWhiteSpace(u.Blacklist) ? null : u.Blacklist;
                    s.MaxFileSize = Math.Max(s.MaxFileSize, info.MaxFileSize);
                }
                scopes.Add(info);
            }
            s.Scopes = scopes.ToArray();
            return s;
        }

        static bool IsUploadAllowed(HttpServerRequest context, UserStorageUpload u)
        {
            var a = u.Auth ?? "";
            if (a.FastEquals("-"))
                a = "";
            return context.Session.IsValid(Authorization.GetRequiredTokens(a));
        }

        UserStorageItem ToItem(StoredFile f, UserLinks links, String thumbKey)
        {
            var url = f.Url;
            var href = ToHref(url);
            var name = url.Substring(url.LastIndexOf('/') + 1);
            var dot = name.LastIndexOf('.');
            var ext = dot < 0 ? "" : name.Substring(dot + 1).ToLowerInvariant();
            var rnd = GetRandomFolder(url);
            var parts = url.Split('/');
            var scope = ScopeOfFolder(parts[BaseUrlPrefix.Length > 0 ? 2 : 1], out var auth);
            links.ByFile.TryGetValue(UrlKey(url), out var inLinks);
            var userDeletable = IsUserDeletableFolder(rnd);
            var read = "../" + href;
            var m = Manager;
            String editor = null;
            if (userDeletable && (m != null) && (ext.Length > 0) && (m.GetExtensionEditorFormat(ext) != null))
                editor = m.GetExtensionEditor(ext, read, "../Api/UserStorage/" + nameof(SaveStoredTextFile), null);
            return new UserStorageItem
            {
                Url = url,
                Href = href,
                Name = name,
                Ext = ext,
                Mime = MimeTypeMap.GetMimeFromUrl(name).Item1,
                Size = f.Size,
                Scope = scope,
                Auth = auth,
                Comp = f.Comp,
                Saved = f.Saved,
                LastViewed = f.LastViewed,
                Expires = f.Expires,
                Links = inLinks?.ToArray(),
                Deletable = userDeletable && (inLinks == null),
                Blocked = inLinks != null ? "Link" : (userDeletable ? null : "System"),
                Viewer = (ext.Length > 0) ? m?.GetExtensionViewer(ext, read) : null,
                Editor = editor,
                Thumb = thumbKey == null ? null : String.Concat(href, "?", ThumbQuery),
            };
        }

        UserStorageLinkItem ToLinkItem(LinkEntry l)
        {
            var u = l.Info;
            var url = u.Url;
            var parts = url.Split('/');
            var scope = ScopeOfFolder(parts[BaseUrlPrefix.Length > 0 ? 2 : 1], out var auth);
            var name = url.Substring(url.LastIndexOf('/') + 1);
            if (name.FastEndsWith(".html"))
                name = name.Substring(0, name.Length - 5);
            var t = l.Target;
            String kind, title;
            if (t == null)
            {
                kind = "Group";
                title = l.Files.Length == 1 ? "1 file" : (l.Files.Length + " files");
            }
            else
            {
                var tk = UrlKey(t);
                var path = tk.SplitFirst('?');
                if (path.FastStartsWith(BaseUrlPrefix) && (BaseUrlPrefix.Length > 0))
                {
                    kind = "File";
                    title = path.Substring(path.LastIndexOf('/') + 1);
                }
                else
                {
                    kind = "Page";
                    title = path;
                    //  A page that shows one stored file (ex: "chart/chart.html?q=../storage/.../Chart.json"): the file name
                    if (l.Files.Length == 1)
                        title = String.Concat(path, " (", l.Files[0].Substring(l.Files[0].LastIndexOf('/') + 1), ")");
                }
            }
            int missing = 0;
            foreach (var f in l.Files)
                if (!TryParseRef(out var _, f, null))
                    ++missing;
            return new UserStorageLinkItem
            {
                Url = url,
                Name = name,
                Kind = kind,
                Target = t,
                Title = title,
                Scope = scope,
                Auth = auth,
                Size = u.Size,
                Saved = u.Saved,
                LastViewed = u.LastViewed,
                Expires = u.Expires,
                Files = l.Files,
                Missing = missing,
            };
        }

        /// <summary>
        /// The storage usage and limits of the signed in user: used and quota, file and link counts (per scope, in links, maintained by other features),
        /// the upload limits and the retention (the profile page card).
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Usage and limits</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiSessionRateLimit(60, 60, 5, 5)]
        public async Task<UserStorageStats> GetMyStorageStats(HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(GetMyStorageStats));
            //  Read from disc (not the 14 s session cache: an upload or a feature may just have stored a file)
            var guid = BrowserUser(context).Guid;
            var files = (await FetchStoredFiles(guid).ConfigureAwait(false)).Item1;
            var links = await FetchUserLinks(guid).ConfigureAwait(false);
            return await BuildStats(context, files, links).ConfigureAwait(false);
        }

        /// <summary>
        /// Everything the file browser (userStorage/index.html) shows: usage and limits, every file of the signed in user (with the links it is part of,
        /// whether it may be deleted or moved and why not, the viewer, the editor and the thumbnail) and every link (what it shows and its files).
        /// </summary>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The stats, files and links</returns>
        [WebApi]
        [WebApiAuth]
        [WebApiSessionRateLimit(60, 60, 5, 5)]
        public async Task<UserStorageContent> GetMyStorage(HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(GetMyStorage));
            //  Read from disc (not the 14 s session cache: an upload or a feature may just have stored a file)
            var guid = BrowserUser(context).Guid;
            var files = (await FetchStoredFiles(guid).ConfigureAwait(false)).Item1;
            var links = await FetchUserLinks(guid).ConfigureAwait(false);
            var thumbKey = GetThumbKey();
            return new UserStorageContent
            {
                Stats = await BuildStats(context, files, links).ConfigureAwait(false),
                Files = files.Select(x => ToItem(x, links, thumbKey)).OrderByDescending(x => x.Saved).ToArray(),
                Links = links.Links.Select(ToLinkItem).OrderByDescending(x => x.Saved).ToArray(),
            };
        }

        #endregion//Overview

        #region File operations

        /// <summary>
        /// Delete several stored files of the signed in user (the "Delete all" of the file browser). Each file follows the rules of <see cref="DeleteStoredFile"/>:
        /// a file that is part of a link, or that another feature maintains, is not deleted (it is listed in <see cref="UserStorageBulkResult.Failed"/> with the reason).
        /// Only the user's own files (no admin bypass).
        /// </summary>
        /// <param name="urls">The urls of the files (<see cref="UserStorageItem.Url"/>), at most 1000</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The deleted files and the files that were not deleted</returns>
        /// <exception cref="HttpResponseException">400: no files or too many</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(10, 10, 5, 5)]
        public UserStorageBulkResult DeleteStoredFiles(String[] urls, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(DeleteStoredFiles));
            var a = BrowserUser(context);
            if ((urls == null) || (urls.Length <= 0))
                throw new HttpResponseException(400, "Select one or more files");
            if (urls.Length > MaxBulkFiles)
                throw new HttpResponseException(400, "At most " + MaxBulkFiles + " files can be deleted at once");
            var userPath = GetUserPath(a.Guid);
            var linked = GetLinkedFileKeys(userPath);
            var done = new List<String>();
            var failed = new List<UserStorageFailure>();
            foreach (var u in urls.Distinct(StringComparer.Ordinal))
            {
                if (!TryParseRef(out var x, u, context, false) || x.IsLink || !String.Equals(x.UserPath, userPath, StringComparison.Ordinal))
                {
                    failed.Add(new UserStorageFailure { Url = u, Code = "Invalid", Reason = "Not one of your stored files" });
                    continue;
                }
                if (x.Fi == null)
                {
                    failed.Add(new UserStorageFailure { Url = x.Url, Code = "Gone", Reason = "The file was not found (it may already be deleted)" });
                    continue;
                }
                if (linked.Contains(UrlKey(x.Url)))
                {
                    failed.Add(new UserStorageFailure { Url = x.Url, Code = "Link", Reason = FileInLinkMessage });
                    continue;
                }
                if (!IsUserDeletableFolder(x.Rnd))
                {
                    failed.Add(new UserStorageFailure { Url = x.Url, Code = "System", Reason = "The file is maintained by the site and can't be deleted by you" });
                    continue;
                }
                if (DeleteFileAndEmptyPath(x.Fi.FullName, Paths[x.Shard].Length, false))
                    done.Add(x.Url);
                else
                    failed.Add(new UserStorageFailure { Url = x.Url, Code = "Gone", Reason = "The file could not be deleted" });
            }
            if (done.Count > 0)
                context.Session.InvalidateCache();
            return new UserStorageBulkResult { Done = done.ToArray(), Failed = failed.ToArray() };
        }

        /// <summary>
        /// Remove the empty folders above a folder, stopping at a path length
        /// </summary>
        void RemoveEmptyFolders(String folder, int stopAtPathLen)
        {
            try
            {
                while ((folder != null) && (folder.Length > stopAtPathLen))
                {
                    if (Directory.EnumerateFileSystemEntries(folder).Any())
                        return;
                    Directory.Delete(folder);
                    folder = Path.GetDirectoryName(folder);
                }
            }
            catch (Exception ex)
            {
                DeleteExceptions.OnException(ex);
            }
        }

        /// <summary>
        /// Make a stored file of the signed in user private (only you), protected (signed in users with the link) or public (anyone with the link).
        /// The url of the file changes (the scope is part of it): old links to the file stop working.
        /// Refused for a file that is part of a link (delete the link first), a file that another feature maintains, and a scope the user may not use:
        /// protected and public need the uploads of that scope to be enabled (and its upload auth), the file must follow the extension rules of the scope.
        /// </summary>
        /// <param name="change">The file and the new scope</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The new url of the file</returns>
        /// <exception cref="HttpResponseException">400: not a file; 403: not your file, maintained by the site, or the scope is not allowed; 409: part of a link, not found, or a file with the same name is already in the scope</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(30, 10, 5, 5)]
        public String SetStoredFileScope(UserStorageScopeChange change, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(SetStoredFileScope));
            var a = BrowserUser(context);
            if (change == null)
                throw new HttpResponseException(400, "No file");
            var userPath = GetUserPath(a.Guid);
            var x = OwnFile(change.Url, context, userPath);
            var target = change.Scope;
            if ((target < UserStorageScopes.Private) || (target > UserStorageScopes.Public))
                throw new HttpResponseException(400, "Unknown scope");
            var folder = FolderOfScope(target);
            if (x.Scope.FastEquals(folder))
                return x.Url;
            if (!IsUserDeletableFolder(x.Rnd))
                throw HttpResponseException.Refused("The file is maintained by the site, its scope can't be changed", 403);
            if (GetLinkedFileKeys(userPath).Contains(UrlKey(x.Url)))
                throw HttpResponseException.Refused(FileInLinkMessage);
            if (!CanUseScope(context, target))
                throw HttpResponseException.Refused(target == UserStorageScopes.Public ? "Public files are not allowed on this site" : "Protected files are not allowed on this site", 403);
            if (!IsAllowedExtension(ScopeUploads[(int)target], x.Name))
                throw HttpResponseException.Refused("Files of this type are not allowed in the " + folder + " scope", 403);
            var shardPath = Paths[x.Shard];
            if (!TryCombineSafe(out var destDir, shardPath, x.UserPath, folder, x.Rnd))
                throw new HttpResponseException(400, "Invalid file");
            var dest = Path.Combine(destDir, x.Fi.Name);
            if (File.Exists(dest) || GetDiscFile(out var _, out var _, out var _, Path.Combine(destDir, x.Name)))
                throw HttpResponseException.Refused("A file with the same name is already " + folder + ": delete or rename it first");
            PathExt.EnsureFolderExist(destDir);
            var srcDir = x.Fi.DirectoryName;
            File.Move(x.Fi.FullName, dest);
            RemoveEmptyFolders(srcDir, shardPath.Length + 1 + x.UserPath.Length);
            context.Session.InvalidateCache();
            return BaseUrlPrefix + String.Join('/', x.UserPath, folder, x.Rnd, x.Shard, x.Name);
        }

        /// <summary>
        /// Save a text file of the signed in user (the save url of the text editor, edit/text.html, opened from the file browser).
        /// Only files the user may delete (not files that another feature maintains), not larger than the upload limit of the scope (or the quota).
        /// The file keeps its url, scope and compression on disc.
        /// </summary>
        /// <param name="file">The read url of the file (Url) and the new text (Content)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>True when the file was saved</returns>
        /// <exception cref="HttpResponseException">400: not a file; 403: not your file or maintained by the site; 409: not found; 413: too large</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiAuditFilterParams(nameof(AuditSaveFilter))]
        [WebApiSessionRateLimit(30, 10, 5, 5)]
        public async Task<bool> SaveStoredTextFile(EditSaveTextFile file, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(SaveStoredTextFile));
            var a = BrowserUser(context);
            if (file == null)
                throw new HttpResponseException(400, "No file");
            var x = OwnFile(file.Url, context, GetUserPath(a.Guid));
            if (!IsUserDeletableFolder(x.Rnd))
                throw HttpResponseException.Refused("The file is maintained by the site and can't be changed by you", 403);
            var data = Encoding.UTF8.GetBytes(file.Content ?? "");
            var max = await GetMaxSize(a.Guid).ConfigureAwait(false);
            var sc = ScopeOfFolder(x.Scope, out var _);
            var up = ScopeUploads[(int)sc];
            if ((up != null) && (up.MaxFileSize > 0) && (up.MaxFileSize < max))
                max = up.MaxFileSize;
            if (data.Length > max)
                throw new HttpResponseException(413, "The text is too large (at most " + max + " bytes)");
            ReadOnlyMemory<Byte> mem = data;
            if (x.Comp != null)
                mem = x.Comp.GetCompressed(data, Level);
            var temp = x.Fi.FullName + ".saving";
            await mem.WriteToFileAsync(temp).ConfigureAwait(false);
            File.Move(temp, x.Fi.FullName, true);
            context.Session.InvalidateCache();
            return true;
        }

        static Object AuditSaveFilter(long callId, Object p)
            => p is EditSaveTextFile f ? String.Concat(f.Url, " (", f.Content?.Length ?? 0, " chars)") : p;

        #endregion//File operations

        #region Links

        /// <summary>
        /// Create a link to one or more stored files of the signed in user, to share them: one file is shown as it is (in its viewer), several files are listed
        /// on a page (userStorage/link.html) where each can be opened or downloaded.
        /// Who may open the link is its scope. Every file must be readable by them: a private link may use any file, a protected link protected or public files,
        /// a public link only public files (make the files protected or public first).
        /// While the link exists its files can't be deleted or moved; deleting the link keeps the files.
        /// </summary>
        /// <param name="request">The files and the scope</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The url of the link (relative to the site root)</returns>
        /// <exception cref="HttpResponseException">400: no files, too many or not files; 403: not your file or the scope is not allowed; 409: a file is not found or not readable in the scope, or the user has <see cref="UserStorageParams.MaxLinksPerUser"/> links</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(20, 60, 5, 5)]
        public async Task<String> CreateStoredLink(UserStorageLinkRequest request, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(CreateStoredLink));
            var a = BrowserUser(context);
            var files = request?.Files;
            if ((files == null) || (files.Length <= 0))
                throw new HttpResponseException(400, "Select one or more files");
            if (files.Length > MaxLinkFiles)
                throw new HttpResponseException(400, "A link can have at most " + MaxLinkFiles + " files");
            var scope = request.Scope;
            if ((scope < UserStorageScopes.Private) || (scope > UserStorageScopes.Public))
                throw new HttpResponseException(400, "Unknown scope");
            if (!CanUseScope(context, scope))
                throw HttpResponseException.Refused(scope == UserStorageScopes.Public ? "Public links are not allowed on this site" : "Protected links are not allowed on this site", 403);
            var userPath = GetUserPath(a.Guid);
            //  The links of the user, read from disc (links made by features count, they aren't capped themselves)
            if ((await FetchUserLinks(a.Guid).ConfigureAwait(false)).Links.Count >= MaxLinksPerUser)
                throw HttpResponseException.Refused("You have reached the maximum number of links (" + MaxLinksPerUser + "): delete a link before creating a new one");
            var refs = new List<StorageRef>();
            var seen = new HashSet<String>(StringComparer.Ordinal);
            foreach (var f in files)
            {
                var x = OwnFile(f, context, userPath);
                if (!seen.Add(x.Url))
                    continue;
                //  Everyone who may open the link must be able to read the file
                var ok = scope switch
                {
                    UserStorageScopes.Private => true,
                    UserStorageScopes.Protected => x.Scope.FastEquals("protected") || x.Scope.FastEquals("public"),
                    _ => x.Scope.FastEquals("public"),
                };
                if (!ok)
                    throw HttpResponseException.Refused("\"" + x.Name + "\" can't be read by everyone who may open the link: make it " + (scope == UserStorageScopes.Public ? "public" : "protected") + " first");
                refs.Add(x);
            }
            var urls = refs.Select(x => x.Url).ToArray();
            var bp = GetBasePath(scope != UserStorageScopes.Private, context, scope == UserStorageScopes.Protected ? "" : null);
            var res = await InternalStoreLink(context, urls.Length == 1 ? urls[0] : null, bp, urls).ConfigureAwait(false);
            context.Session.InvalidateCache();
            return res;
        }

        /// <summary>
        /// The files of a link that groups several files (the page userStorage/link.html). Anyone who may open the link may call it
        /// (a public link: anyone, a protected link: signed in users, a private link: the owner); only the files the caller may read are listed.
        /// </summary>
        /// <param name="link">The url of the link (ex: "storage/.../l/0/abc.html")</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The files</returns>
        /// <exception cref="HttpResponseException">404: not a link (or not found); 401 / 403: the caller may not open the link</exception>
        [WebApi]
        [WebApiIpRateLimit(120, 60, 10, 5)]
        public UserStorageLinkView GetLinkFiles(String link, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(GetLinkFiles));
            if (!TryParseRef(out var x, link, context) || !x.IsLink)
                throw new HttpResponseException(404, "The link was not found (it may have expired or been deleted)");
            //  The same access check as opening the link (throws for a caller that may not)
            if (!Validate(out var fi, out var _, out var _, out var _, out var _, context, x.Url, false))
                throw new HttpResponseException(404, "The link was not found (it may have expired or been deleted)");
            var l = TryLoadLink(fi.FullName);
            if (l == null)
                throw new HttpResponseException(404, "The link was not found (it may have expired or been deleted)");
            var thumbKey = GetThumbKey();
            var m = Manager;
            var res = new List<UserStorageLinkFile>();
            int hidden = 0;
            foreach (var f in l.Files ?? [])
            {
                try
                {
                    if (!TryParseRef(out var r, f, null) || r.IsLink || !Validate(out var _, out var mime, out var _, out var _, out var _, context, r.Url, false))
                    {
                        ++hidden;
                        continue;
                    }
                    var href = ToHref(r.Url);
                    var dot = r.Name.LastIndexOf('.');
                    var ext = dot < 0 ? "" : r.Name.Substring(dot + 1).ToLowerInvariant();
                    res.Add(new UserStorageLinkFile
                    {
                        Name = r.Name,
                        Href = href,
                        Ext = ext,
                        Mime = mime.Item1,
                        Size = r.Fi.Length,
                        Viewer = (ext.Length > 0) ? m?.GetExtensionViewer(ext, "../" + href) : null,
                        Thumb = thumbKey == null ? null : String.Concat(href, "?", ThumbQuery),
                    });
                }
                catch
                {
                    ++hidden;
                }
            }
            return new UserStorageLinkView { Files = res.ToArray(), Hidden = hidden, Saved = fi.LastWriteTimeUtc };
        }

        #endregion//Links

        #region Zip download

        sealed class ZipTicket
        {
            public String Guid;
            public HttpSession Session;
            public String Name;
            public long Expires;
            public List<StorageRef> Files;
        }

        readonly ConcurrentDictionary<String, ZipTicket> ZipTickets = new ConcurrentDictionary<String, ZipTicket>(StringComparer.Ordinal);

        /// <summary>
        /// The number of zip downloads that are streaming now
        /// </summary>
        int ZipActive;

        /// <summary>
        /// At most this many zip downloads stream at the same time (per service)
        /// </summary>
        const int MaxZipActive = 4;

        /// <summary>
        /// At most this many zip downloads stream at the same time for one user (<see cref="UserStorageParams.ZipMaxPerUser"/>), so that one user
        /// (a few sessions, a slow reader) can't use up the service wide <see cref="MaxZipActive"/> slots
        /// </summary>
        int ZipMaxPerUser = 2;

        /// <summary>
        /// A zip download whose writer has been paused this long (the reader doesn't take the data) is aborted and its slots are freed (<see cref="UserStorageParams.ZipStallSeconds"/>)
        /// </summary>
        TimeSpan ZipStallTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// The number of zips that stream now, per user guid (entries are removed when they reach zero)
        /// </summary>
        readonly Dictionary<String, int> ZipActiveByUser = new Dictionary<String, int>(StringComparer.Ordinal);

        /// <summary>
        /// Take a slot (service wide and per user) for a streaming zip, must be paired with <see cref="ReleaseZipSlot"/> if true is returned
        /// </summary>
        bool TryAcquireZipSlot(String user, out String refusal)
        {
            refusal = null;
            lock (ZipActiveByUser)
            {
                ZipActiveByUser.TryGetValue(user, out var n);
                if (n >= ZipMaxPerUser)
                {
                    refusal = "You already have " + n + " zip downloads running, wait for one to finish";
                    return false;
                }
                if (ZipActive >= MaxZipActive)
                {
                    refusal = "Too many zip downloads right now, try again in a minute";
                    return false;
                }
                ZipActiveByUser[user] = n + 1;
                ++ZipActive;
                return true;
            }
        }

        /// <summary>
        /// Free the slots taken by <see cref="TryAcquireZipSlot"/>
        /// </summary>
        void ReleaseZipSlot(String user)
        {
            lock (ZipActiveByUser)
            {
                if (ZipActiveByUser.TryGetValue(user, out var n))
                {
                    if (n <= 1)
                        ZipActiveByUser.Remove(user);
                    else
                        ZipActiveByUser[user] = n - 1;
                }
                if (ZipActive > 0)
                    --ZipActive;
            }
        }

        /// <summary>
        /// The write side of the zip pipe: a write that stays paused for longer than the stall timeout fails (the reader doesn't take data),
        /// and so does a write when the reader is gone (the client disconnected)
        /// </summary>
        sealed class ZipPipeStream : Stream
        {
            public ZipPipeStream(PipeWriter writer, TimeSpan stall)
            {
                Writer = writer;
                Stall = stall;
            }

            readonly PipeWriter Writer;
            readonly TimeSpan Stall;

            async ValueTask WriteInner(ReadOnlyMemory<byte> buffer, bool flushOnly, CancellationToken cancellationToken)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(Stall);
                FlushResult r;
                try
                {
                    r = flushOnly ? await Writer.FlushAsync(cts.Token).ConfigureAwait(false) : await Writer.WriteAsync(buffer, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("The zip download was aborted: the client didn't read the data for " + (int)Stall.TotalSeconds + " seconds");
                }
                if (r.IsCompleted)
                    throw new IOException("The zip download was aborted: the client closed the download");
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => WriteInner(default, true, default).AsTask().GetAwaiter().GetResult();
            public override Task FlushAsync(CancellationToken cancellationToken) => WriteInner(default, true, cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => WriteInner(buffer.AsMemory(offset, count), false, default).AsTask().GetAwaiter().GetResult();
            public override void Write(ReadOnlySpan<byte> buffer) => WriteInner(buffer.ToArray(), false, default).AsTask().GetAwaiter().GetResult();
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteInner(buffer.AsMemory(offset, count), false, cancellationToken).AsTask();
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => WriteInner(buffer, false, cancellationToken);
        }

        void PruneZipTickets()
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var x in ZipTickets)
                if (x.Value.Expires < now)
                    ZipTickets.TryRemove(x.Key, out var _);
        }

        /// <summary>
        /// Prepare a zip download of stored files of the signed in user ("Download as .zip" of the file browser).
        /// Only the user's own files (no admin bypass), each must also pass the access check of a single download; at most <see cref="UserStorageParams.ZipMaxFiles"/> files
        /// and <see cref="UserStorageParams.ZipMaxMb"/> MB (checked here on the disc sizes, and again while streaming the uncompressed data: a zip that would be larger is cut off).
        /// The zip has the files at its root (the file names only, made unique), it is streamed (never built in memory or on disc).
        /// </summary>
        /// <param name="urls">The urls of the files (<see cref="UserStorageItem.Url"/>)</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>The download url: valid once, for 2 minutes, in this session only</returns>
        /// <exception cref="HttpResponseException">400: no files, too many, or not files; 403: not your file; 409: a file is not found; 413: the files are too large</exception>
        [WebApi]
        [WebApiAuth]
        [WebApiAudit("UserStorage")]
        [WebApiSessionRateLimit(6, 60, 2, 5)]
        public UserStorageZipTicket PrepareZipDownload(String[] urls, HttpServerRequest context)
        {
            using var _ = PerfMon.Track(nameof(PrepareZipDownload));
            var a = BrowserUser(context);
            if ((urls == null) || (urls.Length <= 0))
                throw new HttpResponseException(400, "Select one or more files");
            if (urls.Length > ZipMaxFiles)
                throw new HttpResponseException(400, "At most " + ZipMaxFiles + " files can be downloaded at once");
            var userPath = GetUserPath(a.Guid);
            var refs = new List<StorageRef>();
            var seen = new HashSet<String>(StringComparer.Ordinal);
            long bytes = 0;
            foreach (var u in urls)
            {
                var x = OwnFile(u, context, userPath);
                if (!seen.Add(x.Url))
                    continue;
                //  The same check as a single download (throws if not allowed)
                if (!Validate(out var _, out var _, out var _, out var _, out var _, context, x.Url, false))
                    throw HttpResponseException.Gone("The file was not found (it may already be deleted): refresh the list");
                bytes += x.Fi.Length;
                if (bytes > ZipMaxBytes)
                    throw new HttpResponseException(413, "The files are too large for one zip (at most " + (ZipMaxBytes >> 20) + " MB)");
                refs.Add(x);
            }
            PruneZipTickets();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
            var name = refs.Count == 1 ? Path.GetFileNameWithoutExtension(refs[0].Name) + ".zip" : String.Concat("files-", DateTime.UtcNow.ToString("yyyy-MM-dd"), ".zip");
            name = PathExt.SafeFilename(name);
            ZipTickets[token] = new ZipTicket
            {
                Guid = a.Guid,
                Session = context.Session,
                Name = name,
                Expires = DateTime.UtcNow.AddMinutes(2).Ticks,
                Files = refs,
            };
            return new UserStorageZipTicket
            {
                Url = String.Concat(ZipUrlPrefix, token, "/", Uri.EscapeDataString(name)),
                Name = name,
                Files = refs.Count,
                Bytes = bytes,
            };
        }

        /// <summary>
        /// The handler of a zip download url ("storage/_zip/[ticket]/[name].zip"): the ticket is used up, it must be for this session and user
        /// </summary>
        IHttpRequestHandler GetZipHandler(HttpServerRequest context, String localUrl)
        {
            var rest = localUrl.AsSpan(ZipUrlPrefix.Length);
            var e = rest.IndexOf('/');
            if (e <= 0)
                return null;
            var token = rest.Slice(0, e).ToString();
            if (!ZipTickets.TryRemove(token, out var t))
                return null;
            if (t.Expires < DateTime.UtcNow.Ticks)
                return null;
            var a = context.Session?.Auth;
            if ((a == null) || (context.Session != t.Session) || !String.Equals(a.Guid, t.Guid, StringComparison.Ordinal))
                return null;
            return new ZipRequestHandler(this, t);
        }

        /// <summary>
        /// The names of the entries of a zip: the file names, made unique ("a.txt", "a (2).txt")
        /// </summary>
        static List<String> ZipEntryNames(List<StorageRef> files)
        {
            var used = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            var res = new List<String>(files.Count);
            foreach (var f in files)
            {
                //  A plain name (the urls were checked: no path parts), never a folder in the zip
                var n = PathExt.SafeFilename(Path.GetFileName(f.Name));
                if (String.IsNullOrEmpty(n))
                    n = "file";
                var b = Path.GetFileNameWithoutExtension(n);
                var ext = Path.GetExtension(n);
                var c = n;
                for (int i = 2; !used.Add(c); ++i)
                    c = String.Concat(b, " (", i, ")", ext);
                res.Add(c);
            }
            return res;
        }

        /// <summary>
        /// File types that are already compressed (stored in the zip as they are)
        /// </summary>
        static readonly IReadOnlySet<String> StoredInZip = ReadOnlyData.Set(StringComparer.OrdinalIgnoreCase,
            ".zip", ".7z", ".rar", ".gz", ".br", ".zst", ".xz", ".bz2", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".avif", ".heic", ".mp3", ".mp4", ".m4a", ".m4v", ".mov", ".webm", ".ogg", ".opus", ".flac", ".mkv", ".pdf", ".docx", ".xlsx", ".pptx");

        /// <summary>
        /// Write the zip of a ticket to a stream (the uncompressed data is counted, a zip that gets larger than the limit is cut off)
        /// </summary>
        async Task WriteZip(ZipTicket t, Stream to)
        {
            using var _ = PerfMon.Track(nameof(WriteZip));
            var names = ZipEntryNames(t.Files);
            long total = 0;
            var max = ZipMaxBytes;
            await using (var zip = new ZipArchive(to, ZipArchiveMode.Create, true))
            {
                for (int i = 0; i < t.Files.Count; ++i)
                {
                    var f = t.Files[i];
                    //  Read again: the file may have been deleted or moved since the ticket was made
                    if (!TryParseRef(out var x, f.Url, null) || (x.Fi == null))
                        continue;
                    var level = StoredInZip.Contains(Path.GetExtension(x.Name)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                    var entry = zip.CreateEntry(names[i], level);
                    entry.LastWriteTime = x.Fi.LastWriteTimeUtc;
                    await using var es = await entry.OpenAsync().ConfigureAwait(false);
                    var ls = new CountingWriteStream(es, max - total);
                    await using (var fs = new FileStream(x.Fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true))
                    {
                        if (x.Comp != null)
                            await x.Comp.DecompressAsync(fs, ls).ConfigureAwait(false);
                        else
                            await fs.CopyToAsync(ls).ConfigureAwait(false);
                    }
                    total += ls.Written;
                }
            }
        }

        /// <summary>
        /// Counts the bytes written, throws when more than a limit is written
        /// </summary>
        sealed class CountingWriteStream : Stream
        {
            public CountingWriteStream(Stream inner, long max)
            {
                Inner = inner;
                Max = max;
            }
            readonly Stream Inner;
            readonly long Max;
            public long Written;

            void Add(int count)
            {
                var w = Written + count;
                if (w > Max)
                    throw new IOException("The zip is larger than the allowed size");
                Written = w;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Written;
            public override long Position { get => Written; set => throw new NotSupportedException(); }
            public override void Flush() => Inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => Inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
            {
                Add(count);
                Inner.Write(buffer, offset, count);
            }
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Add(buffer.Length);
                Inner.Write(buffer);
            }
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                Add(count);
                return Inner.WriteAsync(buffer, offset, count, cancellationToken);
            }
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Add(buffer.Length);
                return Inner.WriteAsync(buffer, cancellationToken);
            }
        }

        /// <summary>
        /// Streams the zip of a ticket: written to a pipe by a background task while the server sends what is read from it (no length, no caching)
        /// </summary>
        sealed class ZipRequestHandler : IHttpRequestHandler
        {
            public ZipRequestHandler(UserStorageService s, ZipTicket t)
            {
                Service = s;
                Ticket = t;
            }

            readonly UserStorageService Service;
            readonly ZipTicket Ticket;

            String IHttpRequestHandler.Name => nameof(ZipRequestHandler);
            public HttpServerRequest Redirected { get; set; }
            public int ClientCacheDuration => 0;
            public int RequestCacheDuration => 0;
            public HttpCompressionPriority Compression => null;
            public ICompDecoder Decoder => null;
            public IReadOnlyList<String> Auth => AuthTools.Empty;
            public ValueTask<String> GetCacheKey(HttpServerRequest request) => ValueTask.FromResult("");

            public String GetEtag(out bool useAsync, HttpServerRequest request)
            {
                useAsync = true;
                request.SetResMime("application/zip");
                var n = Ticket.Name;
                var ascii = new String(n.Select(c => (c < 32) || (c > 126) || (c == '"') || (c == '\\') ? '_' : c).ToArray());
                request.SetResHeader("Content-Disposition", String.Concat("attachment; filename=\"", ascii, "\"; filename*=UTF-8''", Uri.EscapeDataString(n)));
                request.SetResHeader("X-Content-Type-Options", "nosniff");
                return null;
            }

            public HttpRequestData Get(HttpServerRequest request) => throw new NotSupportedException();

            public ValueTask<HttpRequestData> GetAsync(HttpServerRequest request)
            {
                var s = Service;
                var user = Ticket.Guid ?? "";
                //  Both the service wide and the per user slot are released exactly once, by whoever got them (the task below, or here if it can't start)
                if (!s.TryAcquireZipSlot(user, out var refusal))
                    throw new HttpResponseException(503, refusal);
                try
                {
                    var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
                    var stall = s.ZipStallTimeout;
                    var ticket = Ticket;
                    var data = new HttpRequestData(pipe.Reader.AsStream());
                    _ = Task.Run(async () =>
                    {
                        Exception error = null;
                        try
                        {
                            //  (a writer that is paused for longer than the stall timeout, or a reader that is gone, ends the zip)
                            await using var ws = new ZipPipeStream(pipe.Writer, stall);
                            await s.WriteZip(ticket, ws).ConfigureAwait(false);
                            await ws.FlushAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            //  (the client went away, a stalled reader, or the size limit: the download fails, the zip is incomplete)
                            error = ex;
                        }
                        finally
                        {
                            s.ReleaseZipSlot(user);
                            try
                            {
                                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }
                    });
                    return new ValueTask<HttpRequestData>(data);
                }
                catch
                {
                    //  (only reached before the task was started: the task releases the slots otherwise)
                    s.ReleaseZipSlot(user);
                    throw;
                }
            }
        }

        #endregion//Zip download
    }
}
