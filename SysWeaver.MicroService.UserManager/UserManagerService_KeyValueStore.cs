using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// The key value storage per user (<see cref="IUserKeyValueStore"/>), in the table of <see cref="DbUserKvStorage"/>.
    /// The values are always encrypted, and are deleted with the user.
    /// </summary>
    public sealed partial class UserManagerService
    {
        #region IUserKeyValueStore

        /// <summary>
        /// The serializer of the values
        /// </summary>
        static readonly ISerializerType KvSerializer = SerManager.Get("json");

        static void ValidateKvUser(String userGuid)
        {
            ArgumentException.ThrowIfNullOrEmpty(userGuid);
            AuthTools.ValidateUserGuid(userGuid);
        }

        static void ValidateKvKey(String userGuid, String key)
        {
            ValidateKvUser(userGuid);
            ArgumentException.ThrowIfNullOrEmpty(key);
            if (key.Length > DbUserKvStorage.MaxKeyLength)
                throw new ArgumentException("The key \"" + key + "\" may only be at most " + DbUserKvStorage.MaxKeyLength + " chars in length!", nameof(key));
        }

        async Task<List<String>> ListKvKeys(String userGuid)
        {
            ValidateKvUser(userGuid);
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  Only the keys are read, no value is decrypted
            var keys = await c.ProjectAsync<DbUserKvStorage, String>(x => x.Key, q => q.Where(x => x.UserGuid == userGuid)).ConfigureAwait(false);
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<String>> GetKeys(String userGuid) => await ListKvKeys(userGuid).ConfigureAwait(false);

        /// <inheritdoc/>
        public async Task<IEnumerator<String>> GetEnumerator(String userGuid) => (await ListKvKeys(userGuid).ConfigureAwait(false)).GetEnumerator();

        /// <inheritdoc/>
        public async Task<IEnumerable<String>> FindKeys(String userGuid, String pattern)
        {
            ArgumentNullException.ThrowIfNull(pattern);
            var keys = await ListKvKeys(userGuid).ConfigureAwait(false);
            //  Keys are case sensitive
            keys.RemoveAll(x => !Wildcard.Match(x, pattern, true));
            return keys;
        }

        /// <inheritdoc/>
        public async Task<T> TryGetAsync<T>(String userGuid, String key, T returnWhenNotFound = default, bool tryAll = false)
        {
            ValidateKvKey(userGuid, key);
            DbUserKvStorage row;
            try
            {
                await using var c = await DbGetAsync().ConfigureAwait(false);
                row = await c.FirstOrDefaultAsync<DbUserKvStorage>(x => (x.UserGuid == userGuid) && (x.Key == key)).ConfigureAwait(false);
            }
            //  Only a value that can't be decrypted or decompressed: a database that can't be used still throws
            catch (DbValidationException) when (tryAll)
            {
                return returnWhenNotFound;
            }
            if (row?.Value == null)
                return returnWhenNotFound;
            try
            {
                return KvSerializer.Create<T>(new ReadOnlyMemory<Byte>(Encoding.UTF8.GetBytes(row.Value)));
            }
            catch when (tryAll)
            {
                return returnWhenNotFound;
            }
        }

        /// <summary>
        /// Set (add or replace) a value of a user
        /// </summary>
        /// <typeparam name="T">The type of the value (must be serializable as json)</typeparam>
        /// <param name="userGuid">The guid of the user</param>
        /// <param name="key">The key (case sensitive)</param>
        /// <param name="value">The value</param>
        /// <param name="encrypt">Ignored: the values are always encrypted</param>
        /// <returns>A task that completes when the value is stored</returns>
        /// <exception cref="ArgumentException">Invalid user guid or key</exception>
        public async Task SetAsync<T>(String userGuid, String key, T value, bool encrypt = true)
        {
            ValidateKvKey(userGuid, key);
            var row = new DbUserKvStorage
            {
                UserGuid = userGuid,
                Key = key,
                Value = Encoding.UTF8.GetString(KvSerializer.Serialize(value).Span),
            };
            await using var c = await DbGetAsync().ConfigureAwait(false);
            await c.UpsertAsync(row).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task DeleteAsync(String userGuid, String key)
        {
            ValidateKvKey(userGuid, key);
            await using var c = await DbGetAsync().ConfigureAwait(false);
            await c.DeleteAsync<DbUserKvStorage>(x => (x.UserGuid == userGuid) && (x.Key == key)).ConfigureAwait(false);
        }

        #endregion//IUserKeyValueStore
    }
}
