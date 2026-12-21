using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public sealed partial class McpService
    {
        /// <summary>
        /// The file store of the files that tools make over MCP (MCP is stateless: every file gets a random name and is removed when it hasn't
        /// been used for McpParams.FileLifetimeMinutes), null until the first file, or if there are no AI file stores (no AI service is registered)
        /// </summary>
        IAiExpiringFileStore ExpiringStore;

        readonly Object ExpiringStoreLock = new Object();

        /// <summary>
        /// Get the file store of the tools, made the first time
        /// </summary>
        /// <returns>The store, null if there are no AI file stores</returns>
        IAiExpiringFileStore GetExpiringStore()
        {
            var s = Volatile.Read(ref ExpiringStore);
            if (s != null)
                return s;
            var fs = Manager?.TryGet<IAiFileStores>();
            if (fs == null)
                return null;
            lock (ExpiringStoreLock)
            {
                s = ExpiringStore;
                if (s != null)
                    return s;
                var name = StoreName(Url);
                for (int i = 1; s == null; ++i)
                {
                    try
                    {
                        s = fs.CreateExpiringStore(i == 1 ? name : name + "_" + i, FileLifetime, Math.Max(1L << 20, (long)(Params.FileStoreDiscMB * (1 << 20))));
                    }
                    catch (ArgumentException) when (i < 100)
                    {
                        //  (the name is taken, ex: by another server with the same url)
                    }
                }
                Volatile.Write(ref ExpiringStore, s);
                return s;
            }
        }

        /// <summary>
        /// A store name from the url of the server: "mcp_" and the letters, digits, '-' and '_' of the url
        /// </summary>
        static String StoreName(String url)
        {
            var sb = new StringBuilder("mcp_");
            foreach (var c in url ?? "")
                sb.Append(((c < 128) && Char.IsLetterOrDigit(c)) || (c == '-') ? c : '_');
            var n = sb.ToString().TrimEnd('_');
            return n.Length > 40 ? n.Substring(0, 40) : n;
        }

        /// <summary>
        /// Dispose the file store (its files are removed)
        /// </summary>
        void DisposeExpiringStore()
        {
            IAiExpiringFileStore s;
            lock (ExpiringStoreLock)
            {
                s = ExpiringStore;
                ExpiringStore = null;
            }
            s?.Dispose();
        }

        /// <summary>
        /// The file store as a tool sees it over MCP: the urls it answers are absolute (an MCP client doesn't know the server)
        /// </summary>
        sealed class AbsoluteFileStore : IAiFileStore
        {
            public AbsoluteFileStore(IAiFileStore inner, String prefix)
            {
                Inner = inner;
                Prefix = String.IsNullOrEmpty(prefix) ? "/" : (prefix.EndsWith('/') ? prefix : prefix + "/");
            }

            readonly IAiFileStore Inner;
            readonly String Prefix;

            String Abs(String url)
                => (url == null) || Uri.TryCreate(url, UriKind.Absolute, out _) ? url : String.Concat(Prefix, url.TrimStart('.', '/'));

            public async Task<String> AddFile(String name, String mime, ReadOnlyMemory<Byte> data, bool temporary = false, String createdBy = null)
                => Abs(await Inner.AddFile(name, mime, data, temporary, createdBy).ConfigureAwait(false));

            public async Task<String> AddDiscFile(String name, String path, bool move = true, bool temporary = false, String createdBy = null)
                => Abs(await Inner.AddDiscFile(name, path, move, temporary, createdBy).ConfigureAwait(false));

            public async Task<String[]> AddDiscFolder(String name, String folder, bool move = true, bool temporary = false, String createdBy = null)
                => (await Inner.AddDiscFolder(name, folder, move, temporary, createdBy).ConfigureAwait(false)).Select(Abs).ToArray();

            public bool IsStoreUrl(String url) => Inner.IsStoreUrl(url);

            public Task<MemoryFile> TryRead(String url) => Inner.TryRead(url);

            public Task<String> GetLocalPath(String url) => Inner.GetLocalPath(url);

            public bool Delete(String url) => Inner.Delete(url);
        }

        /// <summary>
        /// The file store that a tool called with a request sees, null if there are no AI file stores
        /// </summary>
        IAiFileStore GetToolFileStore(HttpServerRequest r)
        {
            var s = GetExpiringStore();
            return s == null ? null : new AbsoluteFileStore(s, r.Prefix);
        }
    }
}
