using System;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    /// <summary>
    /// The temporary file store of an AI chat (shared by the chat and all of its agents) or of an MCP server: files that tools make (images,
    /// renders, models, sounds, documents) are kept here, in memory or in a temporary disc folder, until the chat is cleared or closed (or, for
    /// MCP, until they haven't been used for a while). Tools answer the urls of the files, the files never pass through a model.
    /// Get the store of a tool call from <see cref="IAiToolContext.FileStore"/> (null when there is none: store the file another way then).
    /// </summary>
    /// <remarks>
    /// Names are kept readable: a name that is taken gets a unique suffix ("render.png", "render_7.png"), always use the url that is returned.
    /// Names are compared without case.
    /// </remarks>
    public interface IAiFileStore
    {
        /// <summary>
        /// Store a file. Small files are kept in memory, larger ones in the store's disc folder.
        /// </summary>
        /// <param name="name">The file name (made safe, a unique suffix is added if it's taken)</param>
        /// <param name="mime">The mime type, null to use the extension of the name</param>
        /// <param name="data">The file's bytes (copied)</param>
        /// <param name="temporary">True for an intermediate file that may be removed first when the store is full</param>
        /// <param name="createdBy">What made the file (ex: a tool or agent name), shown when files are listed, may be null</param>
        /// <returns>The url of the file</returns>
        /// <exception cref="InvalidOperationException">The store is full or closed</exception>
        Task<String> AddFile(String name, String mime, ReadOnlyMemory<Byte> data, bool temporary = false, String createdBy = null);

        /// <summary>
        /// Store a file that is already on disc (ex: the output of an external program). It's always kept on disc, never in memory.
        /// </summary>
        /// <param name="name">The file name (made safe, a unique suffix is added if it's taken), null to use the name of the file</param>
        /// <param name="path">The path of the file</param>
        /// <param name="move">True to move the file into the store (fast), false to copy it</param>
        /// <param name="temporary">True for an intermediate file that may be removed first when the store is full</param>
        /// <param name="createdBy">What made the file, may be null</param>
        /// <returns>The url of the file</returns>
        /// <exception cref="InvalidOperationException">The store is full or closed</exception>
        Task<String> AddDiscFile(String name, String path, bool move = true, bool temporary = false, String createdBy = null);

        /// <summary>
        /// Store a folder of files that refer to each other (ex: a gltf with its bin and textures): they are kept together on disc, in a sub
        /// folder with the same layout, so relative references keep working.
        /// </summary>
        /// <param name="name">The folder name (made safe, a unique suffix is added if it's taken)</param>
        /// <param name="folder">The disc folder with the files</param>
        /// <param name="move">True to move the files into the store (fast), false to copy them</param>
        /// <param name="temporary">True for intermediate files that may be removed first when the store is full</param>
        /// <param name="createdBy">What made the files, may be null</param>
        /// <returns>The urls of the files (in the order of their relative paths)</returns>
        /// <exception cref="InvalidOperationException">The store is full or closed</exception>
        Task<String[]> AddDiscFolder(String name, String folder, bool move = true, bool temporary = false, String createdBy = null);

        /// <summary>
        /// Check if an url is a file of this store (it may be deleted)
        /// </summary>
        /// <param name="url">The url (relative, "../", root relative or absolute)</param>
        /// <returns>True if the url points into this store</returns>
        bool IsStoreUrl(String url);

        /// <summary>
        /// Read a file of this store
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <returns>The file (name, mime type and bytes), null if it's not a file of this store</returns>
        Task<MemoryFile> TryRead(String url);

        /// <summary>
        /// Get a disc path of a file of this store, for programs that read files from disc. A file that is kept in memory is written to a
        /// temporary file of the store first (counted as disc use, removed with the file).
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <returns>The full path, null if it's not a file of this store</returns>
        Task<String> GetLocalPath(String url);

        /// <summary>
        /// Delete a file (or a folder added with <see cref="AddDiscFolder"/>) of this store
        /// </summary>
        /// <param name="url">The url</param>
        /// <returns>True if it was deleted, false if it's not in the store</returns>
        bool Delete(String url);
    }


    /// <summary>
    /// The file stores of a service manager (registered by SysWeaver.AI): used by services that don't reference SysWeaver.AI, ex: the MCP
    /// service, to get a store of their own.
    /// </summary>
    public interface IAiFileStores
    {
        /// <summary>
        /// Create a store whose files are removed when they haven't been used (read or written) for a time, ex: for an MCP server (no session).
        /// Its files are always kept on disc, their urls are random (anyone with the url can read the file while it exists).
        /// Dispose the store to remove all of its files.
        /// </summary>
        /// <param name="name">The name of the store (letters, digits, '-' and '_'), part of the urls, must be unique</param>
        /// <param name="lifetime">How long a file is kept after it was last used</param>
        /// <param name="maxDiscBytes">The most bytes the files may use, the files that were used the longest time ago are removed when it's full</param>
        /// <returns>The store</returns>
        /// <exception cref="ArgumentException">The name is invalid or taken</exception>
        IAiExpiringFileStore CreateExpiringStore(String name, TimeSpan lifetime, long maxDiscBytes);
    }

    /// <summary>
    /// A file store whose files expire (see <see cref="IAiFileStores.CreateExpiringStore"/>), dispose it to remove all of its files
    /// </summary>
    public interface IAiExpiringFileStore : IAiFileStore, IDisposable
    {
    }

}
