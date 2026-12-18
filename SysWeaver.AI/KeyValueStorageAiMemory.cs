using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// An <see cref="IAiMemory"/> that stores the memories of each user in the application key value store.
    /// A named memory keeps its own entries (ex: one per page or agent of an application); the default one is named by nothing.
    /// </summary>
    public sealed partial class KeyValueStorageAiMemory : IAiMemory
    {
        /// <summary>
        /// The memory of each user (no name: the default memory)
        /// </summary>
        public KeyValueStorageAiMemory()
            : this(null)
        {
        }

        /// <summary>
        /// A named memory of each user: memories of different names don't see each other's entries
        /// </summary>
        /// <param name="name">The name (letters, digits, '.', '-' and '_'), null or empty: the default memory</param>
        public KeyValueStorageAiMemory(String name)
        {
            name = name?.Trim();
            if (String.IsNullOrEmpty(name))
            {
                Key = "AiMemory";
                return;
            }
            foreach (var c in name)
                if (!(Char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_'))
                    throw new ArgumentException("The memory name " + name.ToQuoted() + " may only hold letters, digits, '.', '-' and '_'", nameof(name));
            Key = "AiMemory." + name;
        }

        /// <summary>
        /// The key of the memory: of the user's cached entries (on the auth) and the start of the key value store key
        /// </summary>
        readonly String Key;


        String BuildKey(HttpSession session)
           => String.Join('_', Key, session.Auth.Guid.ToHex());


        async Task<Mem> GetMem(HttpSession session)
        {
            if (session == null)
                throw new Exception("No session found!");
            var a = session.Auth;
            if (a == null)
                throw new Exception("Must have a user!");
            if (!a.TryGet<Mem>(Key, out var mem))
            {
                mem = new Mem();
                if (!a.TryAdd(Key, mem))
                    if (!a.TryGet<Mem>(Key, out mem))
                        throw new Exception("Internal error!");
            }
            if (mem.M != null)
                return mem;
            using var l = await mem.Lock.Lock().ConfigureAwait(false);
            //  Loaded by another call while waiting for the lock (loading again would drop the changes made since)
            if (mem.M != null)
                return mem;
            //  Load from disc
            var d = await KeyValueStore.AllApp.TryGetAsync<MemEntry[]>(BuildKey(session)).ConfigureAwait(false);
            mem.M = d == null ? new (StringComparer.Ordinal) : d.ToDictionary(x => x.H.Key, StringComparer.Ordinal);
            return mem;
        }

        /// <inheritdoc />
        public async Task<AiMemoryEntry[]> GetMemoryEntries(HttpSession session)
        {
            var mem = await GetMem(session).ConfigureAwait(false);
            return mem.M.Values.Select(x => x.H).ToArray();
        }

        /// <inheritdoc />
        public async Task<bool> AddMemory(HttpSession session, string key, string desc, string value)
        {
            if (String.IsNullOrEmpty(key))
                throw new Exception("You must supply a key!");
            if (key.Length > AiMemoryLimits.MaxKeyLen)
                throw new Exception("The key \"" + key + "\" is too long, maximum length is " + AiMemoryLimits.MaxKeyLen + " chars");
            if (String.IsNullOrEmpty(desc))
                throw new Exception("Please provide a short but meaningful description");
            if (desc.Length > AiMemoryLimits.MaxDescLen)
                throw new Exception("The description is too long (" + desc.Length + " chars), maximum length is " + AiMemoryLimits.MaxDescLen + " chars");
            if (String.IsNullOrEmpty(value))
                throw new Exception("Please provide some value");
            if (value.Length > AiMemoryLimits.MaxContentLen)
                throw new Exception("The value is too long (" + value.Length + " chars), maximum length is " + AiMemoryLimits.MaxContentLen + " chars");
            var mem = await GetMem(session).ConfigureAwait(false);
            using var l = await mem.Lock.Lock().ConfigureAwait(false);
            var m = mem.M;
            //  Check the limit before adding (a rejected entry must not stay), updating an existing entry is always allowed
            if ((m.Count >= AiMemoryLimits.MaxRecords) && !m.ContainsKey(key))
                throw new Exception("Too many memory records, the maximum number of memory records is " + AiMemoryLimits.MaxRecords + ", remove some old or update an existing");
            m[key] = new MemEntry(key, desc, value);
            await KeyValueStore.AllApp.SetAsync(BuildKey(session), m.Values.ToArray()).ConfigureAwait(false);
            return true;
        }

        /// <inheritdoc />
        public async Task<string> GetMemory(HttpSession session, string key)
        {
            var mem = await GetMem(session).ConfigureAwait(false);
            using var l = await mem.Lock.Lock().ConfigureAwait(false);
            if (!mem.M.TryGetValue(key, out var r))
                return null;
            r.H.Last = DateTime.UtcNow.Ticks;
            await KeyValueStore.AllApp.SetAsync(BuildKey(session), mem.M.Values.ToArray()).ConfigureAwait(false);
            return r.V;
        }



        /// <inheritdoc />
        public async Task<bool> RemoveMemory(HttpSession session, string key)
        {
            var mem = await GetMem(session).ConfigureAwait(false);
            using var l = await mem.Lock.Lock().ConfigureAwait(false);
            if (!mem.M.TryRemove(key, out var r))
                throw new Exception("The memory \"" + key + "\" do NOT exist");
            await KeyValueStore.AllApp.SetAsync(BuildKey(session), mem.M.Values.ToArray()).ConfigureAwait(false);
            return true;
        }

        /// <inheritdoc />
        public async Task<bool> SetMemory(HttpSession session, string key, string value)
        {
            if (String.IsNullOrEmpty(value))
                throw new Exception("Please provide some value");
            if (value.Length > AiMemoryLimits.MaxContentLen)
                throw new Exception("The value is too long (" + value.Length + " chars), maximum length is " + AiMemoryLimits.MaxContentLen + " chars");
            var mem = await GetMem(session).ConfigureAwait(false);
            using var l = await mem.Lock.Lock().ConfigureAwait(false);
            if (!mem.M.TryGetValue(key, out var r))
                throw new Exception("The memory \"" + key + "\" do NOT exist, add a new memory using AddMemory instead?");
            r.V = value;
            r.H.Last = DateTime.UtcNow.Ticks;
            await KeyValueStore.AllApp.SetAsync(BuildKey(session), mem.M.Values.ToArray()).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Displays what the AI has remembered about you (your own entries only)
        /// </summary>
        /// <param name="r"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth("")]
        [WebMenuTable(null, "AiMemory", "AI memory", null, "../icons/brain.svg", 8)]
        public async Task<TableData> GetAiMemoryTable(TableDataRequest r, HttpServerRequest context)
        {
            var mem = await GetMem(context.Session).ConfigureAwait(false);
            if (mem == null)
                return null;
            return TableDataTools.Get(r, mem.M.Values.Select(x => new MemDebug(x)), "AI memory");
        }

        /// <summary>
        /// A row of the AI memory table
        /// </summary>
        [TableDataPrimaryKey(nameof(Key))]
        public sealed class MemDebug
        {
            /// <summary>
            /// Create an empty row (for deserialization)
            /// </summary>
            public MemDebug()
            {
            }

            /// <summary>
            /// Create a row from a memory entry
            /// </summary>
            /// <param name="e">The memory entry</param>
            public MemDebug(MemEntry e)
            {
                var h = e.H;
                Key = h.Key;
                Last = new DateTime(Interlocked.Read(ref h.Last), DateTimeKind.Utc);
                Desc = h.Desc;
                Value = e.V;
            }
            /// <summary>
            /// The key used to access the memory
            /// </summary>
            public String Key;
            
            /// <summary>
            /// When the memory was last accessed
            /// </summary>
            public DateTime Last;

            /// <summary>
            /// A short description / hint of the memory contents
            /// </summary>
            [TableDataText(40)]
            public String Desc;
            
            /// <summary>
            /// The content of the memory
            /// </summary>
            [TableDataMd(80)]
            public String Value;
        }

    }

}
