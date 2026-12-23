using System;
using System.Threading.Tasks;
using SysWeaver.Data;

namespace SysWeaver.Net
{

    /// <summary>
    /// Interface for a user storage service.
    /// Can be used to store user owned files with support for:
    /// - Access scope (private, protected, public etc).
    /// - Old data is automatically pruned (files are deleted if the time since last access exceeds the policy).
    /// - Disc quota is maintained (the files that would expire in the nearest future are deleted when exceeded).
    /// </summary>
    public interface IUserStorageService
    {

        /// <summary>
        /// Store some private data, only accessible by the user who stored it
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="filename">The desired filename and extension (no path)</param>
        /// <param name="data">The data to store</param>
        /// <param name="userDeletable">If true, the user can delete this file</param>
        /// <returns>The url to the file</returns>
        Task<string> StorePrivateFile(HttpServerRequest context, string filename, ReadOnlyMemory<byte> data, bool userDeletable = true);

        /// <summary>
        /// Store some public or protected data, accessible to anyone that have the specified auth
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="filename">The desired filename and extension (no path)</param>
        /// <param name="data">The data to store</param>
        /// <param name="requireAuthTokens">
        /// null or "-" = Anyone can access the data, even if they are not logged in.
        /// "" = Any logged in user can access the data.
        /// One or more tokens that is accepted to read the data.
        /// </param>
        /// <param name="userDeletable">If true, the user can delete this file</param>
        /// <returns>The url to the file</returns>
        Task<string> StorePublicFile(HttpServerRequest context, string filename, ReadOnlyMemory<byte> data, string requireAuthTokens = null, bool userDeletable = true);

        /// <summary>
        /// Store a link to something as private, only accessible by the user who stored it
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="url">The link (url) to store</param>
        /// <param name="storedFiles">The url's to any stored files that are required to display the link correctly, they should not be user deletable</param>
        /// <returns>The url that can be used to view the stored link</returns>
        Task<string> StorePrivateLink(HttpServerRequest context, string url, params String[] storedFiles);

        /// <summary>
        /// Store a link to something as public or protected, accessible to anyone that have the specified auth
        /// </summary>
        /// <param name="context">The request context that triggered this store</param>
        /// <param name="url">The link (url) to store</param>
        /// <param name="requireAuthTokens">
        /// null or "-" = Anyone can access the data, even if they are not logged in.
        /// "" = Any logged in user can access the data.
        /// One or more tokens that is accepted to read the data.
        /// </param>
        /// <param name="storedFiles">The url's to any stored files that are required to display the link correctly (must be stored with the same auth), they should not be user deletable</param>
        /// <returns>The url that can be used to view the stored link</returns>
        Task<string> StorePublicLink(HttpServerRequest context, string url, string requireAuthTokens, params String[] storedFiles);

        /// <summary>
        /// Read a file from the store
        /// </summary>
        /// <param name="context">The request context that triggered this read</param>
        /// <param name="url">Url to the file</param>
        /// <param name="markAsAccessed">If true the file is marked as accessed and expiration time is moved forward</param>
        /// <returns>The uncompressed content of the file</returns>
        Task<IUnmanagedReadOnlyMemory<Byte>> ReadFile(HttpServerRequest context, string url, bool markAsAccessed = true);

        /// <summary>
        /// Get the scope of a link or a file
        /// </summary>
        /// <param name="context">The request context (used to validate access)</param>
        /// <param name="url">Url to the file or link</param>
        /// <returns>The scope, or null if the url isn't a valid stored file or link (or isn't accessible)</returns>
        Task<UserStorageScopes?> GetScope(HttpServerRequest context, string url);

        /// <summary>
        /// Get the URL prefix used by this storage
        /// </summary>
        /// <returns>The local url prefix that all stored files and links are placed under</returns>
        Task<String> GetBaseUrlPrefix();

        /// <summary>
        /// Test if an url is a stored link (see <see cref="StorePrivateLink"/> and <see cref="StorePublicLink"/>): a page that shows its target
        /// (in the viewer of the target's file type), not a file. Only looks at the url, not if the link exists or may be read.
        /// </summary>
        /// <param name="url">The url, relative to the site root (leading "../" are ignored)</param>
        /// <returns>True for the url of a stored link</returns>
        bool IsLinkUrl(String url);

        /// <summary>
        /// Get the user part of the path
        /// </summary>
        /// <param name="userGuid">The user guid</param>
        /// <returns>A url safe string identifying the user (an encoding of the guid, not a hash)</returns>
        String GetUserPath(String userGuid);

        /// <summary>
        /// Get all stored files for the user of the request
        /// </summary>
        /// <param name="context">The request context identifying the user</param>
        /// <returns>All files stored by the user</returns>
        Task<StoredFileInfo[]> GetAllStoredFiles(HttpServerRequest context);

        /// <summary>
        /// Get all stored links for the user of the request
        /// </summary>
        /// <param name="context">The request context identifying the user</param>
        /// <returns>All links stored by the user</returns>
        Task<StoredLinkInfo[]> GetAllStoredLinks(HttpServerRequest context);

        /// <summary>
        /// Delete a stored file of the user of the request.
        /// A file that is part of a stored link, or that the user may not delete (stored for a link), is refused.
        /// </summary>
        /// <param name="context">The request context identifying the user (the file must be the user's, unless the session may manage every user's files)</param>
        /// <param name="url">The url of the file, as <see cref="GetAllStoredFiles"/> gives it</param>
        /// <returns>True if the file was deleted, false if it wasn't found</returns>
        /// <exception cref="HttpResponseException">The file is part of a link</exception>
        /// <exception cref="UserNotAllowedException">The file isn't the user's, or the user may not delete it</exception>
        Task<bool> DeleteStoredFile(HttpServerRequest context, String url);

        /// <summary>
        /// Delete a stored link of the user of the request, with the files that were stored for it (and that no other link uses).
        /// </summary>
        /// <param name="context">The request context identifying the user (the link must be the user's, unless the session may manage every user's links)</param>
        /// <param name="url">The url of the link, as <see cref="GetAllStoredLinks"/> gives it</param>
        /// <returns>True if the link was deleted, false if it wasn't found</returns>
        /// <exception cref="UserNotAllowedException">The link isn't the user's</exception>
        Task<bool> DeleteStoredLink(HttpServerRequest context, String url);

    }


    /// <summary>
    /// Interface that services can implement to specially handle the chat's storing of links.
    /// </summary>
    public interface IChatStoreLinkHandler
    {
        /// <summary>
        /// Called when the chat wants to store a link to something.
        /// Can override default behavior.
        /// </summary>
        /// <param name="us">The storeage to store to</param>
        /// <param name="url">The url to store (override based on this)</param>
        /// <param name="scope">The scope to store data under</param>
        /// <param name="context">The current request context</param>
        /// <returns>The store linked or null (if no special handling was performed)</returns>
        Task<String> HandleLink(IUserStorageService us, String url, UserStorageScopes scope, HttpServerRequest context);
    }

    /// <summary>
    /// Information about a file stored in an <see cref="IUserStorageService"/>.
    /// </summary>
    [TableDataPrimaryKey(nameof(Url))]
    public class StoredFileInfo
    {
        /// <summary>
        /// The url to the file
        /// </summary>
        [TableDataUrl("{0}", "../{0}")]
        public String Url;

        /// <summary>
        /// The size of the file on disc (what counts towards quota)
        /// </summary>
        [TableDataByteSize]
        public long Size;

        /// <summary>
        /// When the file was saved
        /// </summary>
        [TableDataOrder(2)]
        public DateTime Saved;

        /// <summary>
        /// If true, the file is hidden from other users
        /// </summary>
        [TableDataOrder(2)]
        public bool Private;

        /// <summary>
        /// If the file isn't private, and this is:
        /// null - anyone can see this file, logged in or not.
        /// "" - any logged in user can see this file.
        /// [other] - Users with at least one of these tokens can see the file.
        /// </summary>
        [TableDataAuth]
        [TableDataOrder(2)]
        public String Auth;

        /// <summary>
        /// When the file was last viewed
        /// </summary>
        [TableDataOrder(2)]
        public DateTime LastViewed;

        /// <summary>
        /// When the file expires
        /// </summary>
        [TableDataOrder(2)]
        public DateTime Expires;


        /// <summary>
        /// Copy all values from another instance.
        /// </summary>
        /// <param name="s">The instance to copy from.</param>
        public void CopyFrom(StoredFileInfo s)
        {
            Url = s.Url;
            Size = s.Size;
            Saved = s.Saved;
            Private = s.Private;
            Auth = s.Auth;
            LastViewed = s.LastViewed;
            Expires = s.Expires;
        }

        /// <summary>
        /// Create a shallow copy of this instance.
        /// </summary>
        /// <returns>A new instance with the same values.</returns>
        public StoredFileInfo Clone()
        {
            var t = new StoredFileInfo();
            t.CopyFrom(this);
            return t;
        }

    }


    /// <summary>
    /// Information about a link stored in an <see cref="IUserStorageService"/>.
    /// </summary>
    [TableDataPrimaryKey(nameof(Url))]
    public class StoredLinkInfo
    {
        /// <summary>
        /// The url
        /// </summary>
        [TableDataUrl("{0}", "../{0}")]
        public String Url;

        /// <summary>
        /// The size of the url on disc, excluding any stored files (what counts towards quota)
        /// </summary>
        [TableDataByteSize]
        public long Size;

        /// <summary>
        /// When the url was saved
        /// </summary>
        [TableDataOrder(2)]
        public DateTime Saved;

        /// <summary>
        /// If true, the url is hidden from other users
        /// </summary>
        [TableDataOrder(2)]
        public bool Private;

        /// <summary>
        /// If the url isn't private, and this is:
        /// null - anyone can see this url, logged in or not.
        /// "" - any logged in user can see this url.
        /// [other] - Users with at least one of these tokens can see the url.
        /// </summary>
        [TableDataAuth]
        [TableDataOrder(2)]
        public String Auth;

        /// <summary>
        /// When the url was last viewed
        /// </summary>
        [TableDataOrder(2)]
        public DateTime LastViewed;

        /// <summary>
        /// When the url expires
        /// </summary>
        [TableDataOrder(2)]
        public DateTime Expires;


        /// <summary>
        /// Copy all values from another instance.
        /// </summary>
        /// <param name="s">The instance to copy from.</param>
        public void CopyFrom(StoredLinkInfo s)
        {
            Url = s.Url;
            Size = s.Size;
            Saved = s.Saved;
            Private = s.Private;
            Auth = s.Auth;
            LastViewed = s.LastViewed;
            Expires = s.Expires;
        }

        /// <summary>
        /// Create a shallow copy of this instance.
        /// </summary>
        /// <returns>A new instance with the same values.</returns>
        public StoredLinkInfo Clone()
        {
            var t = new StoredLinkInfo();
            t.CopyFrom(this);
            return t;
        }


    }



}
