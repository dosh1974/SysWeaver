using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// A key value store per user, in the files of a <see cref="KeyValueStore"/> (<see cref="KeyValueStore.AllApp"/> by default, so it's per application).
    /// The key in the store is "User_[user guid]_[key]", escaped to a valid file name (see <see cref="GetStoreKey(string, string)"/>).
    /// </summary>
    /// <remarks>
    /// Values are encrypted by default (sealed to this computer, see <see cref="SealedValue"/>): a process that can't use the machine key can't read or write them.
    /// The store key is at most <see cref="KeyValueStore.MaxKeyLength"/> chars, so there is room for a key of at least 64 chars unless many chars are escaped (5 chars each).
    /// On Windows keys that only differ in case are the same key (they are file names).
    /// </remarks>
    public sealed class BasicUserStore : IUserKeyValueStore
    {
        /// <summary>
        /// Store the values in <see cref="KeyValueStore.AllApp"/>
        /// </summary>
        public BasicUserStore() : this(KeyValueStore.AllApp)
        {
        }

        /// <summary>
        /// Store the values in a given store
        /// </summary>
        /// <param name="store">The store, null for <see cref="KeyValueStore.AllApp"/></param>
        public BasicUserStore(KeyValueStore store)
        {
            Store = store ?? KeyValueStore.AllApp;
        }

        readonly KeyValueStore Store;

        const String Prefix = "User_";

        /// <summary>
        /// The start of the store keys of a user: "User_[user guid]_".
        /// '_' is escaped in the guid, so no user's prefix is the start of another user's keys (guid "a" with key "b_c", guid "a_b" with key "c").
        /// </summary>
        static String GetPrefix(String userGuid)
        {
            ArgumentException.ThrowIfNullOrEmpty(userGuid);
            return String.Concat(Prefix, PathExt.SafeUniqueFilename(userGuid).Replace("_", "+005f", StringComparison.Ordinal), "_");
        }

        /// <summary>
        /// Get the key in the store of a value: "User_[user guid]_[key]", chars that aren't valid in a file name (and '+') are "+xxxx" (hexadecimal)
        /// </summary>
        /// <param name="userGuid">The guid of the user</param>
        /// <param name="key">The key</param>
        /// <returns>The key in the store</returns>
        /// <exception cref="ArgumentException">The guid or the key is null or empty, or they are too long together</exception>
        public static String GetStoreKey(String userGuid, String key)
        {
            var prefix = GetPrefix(userGuid);
            ArgumentException.ThrowIfNullOrEmpty(key);
            var name = PathExt.SafeUniqueFilename(key);
            //  Windows ignores a '.' or ' ' at the end of a file name ("a" and "a." would be the same file)
            var last = name[^1];
            if ((last == '.') || (last == ' '))
                name = String.Concat(name.AsSpan(0, name.Length - 1), "+", ((int)last).ToString("x4", CultureInfo.InvariantCulture));
            var res = prefix + name;
            if (res.Length > KeyValueStore.MaxKeyLength)
                throw new ArgumentException("The key \"" + key + "\" is too long, it may be at most " + (KeyValueStore.MaxKeyLength - prefix.Length) + " chars for this user (chars that aren't valid in a file name count as 5)!", nameof(key));
            return res;
        }

        /// <summary>
        /// Get the text of an escaped name (the reverse of <see cref="PathExt.SafeUniqueFilename(string)"/>), null if it's not a valid escaped name
        /// </summary>
        static String Unescape(String name)
        {
            var i = name.IndexOf('+');
            if (i < 0)
                return name;
            var sb = new StringBuilder(name.Length);
            int pos = 0;
            while (i >= 0)
            {
                if ((i + 5 > name.Length) || !UInt16.TryParse(name.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var c))
                    return null;
                sb.Append(name, pos, i - pos).Append((Char)c);
                pos = i + 5;
                i = name.IndexOf('+', pos);
            }
            return sb.Append(name, pos, name.Length - pos).ToString();
        }

        List<String> ListKeys(String userGuid)
        {
            var prefix = GetPrefix(userGuid);
            var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var res = new List<String>();
            foreach (var x in Store)
            {
                if ((x.Length <= prefix.Length) || !x.StartsWith(prefix, comp))
                    continue;
                var key = Unescape(x.Substring(prefix.Length));
                if (key != null)
                    res.Add(key);
            }
            res.Sort(KeyValueStore.KeyComparer);
            return res;
        }

        /// <inheritdoc/>
        public Task<IReadOnlyList<String>> GetKeys(String userGuid)
            => Task.FromResult<IReadOnlyList<String>>(ListKeys(userGuid));

        /// <inheritdoc/>
        public Task<IEnumerator<String>> GetEnumerator(String userGuid)
            => Task.FromResult<IEnumerator<String>>(ListKeys(userGuid).GetEnumerator());

        /// <inheritdoc/>
        public Task<IEnumerable<String>> FindKeys(String userGuid, String pattern)
        {
            ArgumentNullException.ThrowIfNull(pattern);
            var unix = !OperatingSystem.IsWindows();
            var keys = ListKeys(userGuid);
            keys.RemoveAll(x => !Wildcard.Match(x, pattern, unix));
            return Task.FromResult<IEnumerable<String>>(keys);
        }

        /// <inheritdoc/>
        public Task<T> TryGetAsync<T>(String userGuid, String key, T returnWhenNotFound = default, bool tryAll = false)
            => Store.TryGetAsync(GetStoreKey(userGuid, key), returnWhenNotFound, tryAll);

        /// <inheritdoc/>
        public Task SetAsync<T>(String userGuid, String key, T value, bool encrypt = true)
            => Store.SetAsync(GetStoreKey(userGuid, key), value, encrypt);

        /// <inheritdoc/>
        public Task DeleteAsync(String userGuid, String key)
            => Store.DeleteAsync(GetStoreKey(userGuid, key));
    }
}
