using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// A key value storage per user of an application (a user belongs to the application that it signs in to).
    /// </summary>
    /// <remarks>
    /// Implemented by the user manager service (in its database) and by BasicUserStore in SysWeaver.Storage (in files on this computer).
    /// Portable keys are at most 64 chars and don't differ in case only: an implementation may allow longer keys, and may see "Name" and "name" as the same key.
    /// The callers decide which user it is, nothing is authorized here: use the guid of the signed in user, never one from a request.
    /// </remarks>
    public interface IUserKeyValueStore
    {
        /// <summary>
        /// Get all keys of a user (a snapshot, sorted)
        /// </summary>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <returns>The keys, empty if the user has none</returns>
        /// <exception cref="ArgumentException">Invalid user guid</exception>
        Task<IReadOnlyList<String>> GetKeys(String userGuid);

        /// <summary>
        /// Enumerate all keys of a user (a snapshot, sorted), see <see cref="GetKeys(string)"/>
        /// </summary>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <returns>An enumerator of the keys</returns>
        /// <exception cref="ArgumentException">Invalid user guid</exception>
        Task<IEnumerator<String>> GetEnumerator(String userGuid);

        /// <summary>
        /// Find the keys of a user that match a wildcard pattern
        /// </summary>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <param name="pattern">The pattern (* and ?), ex: "Dashboard.*"</param>
        /// <returns>The matching keys (sorted)</returns>
        /// <exception cref="ArgumentException">Invalid user guid, or the pattern is null</exception>
        Task<IEnumerable<String>> FindKeys(String userGuid, String pattern);

        /// <summary>
        /// Get a value of a user, encrypted values are decrypted
        /// </summary>
        /// <typeparam name="T">The type of the value (should be the same type as used when setting it)</typeparam>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <param name="key">The key</param>
        /// <param name="returnWhenNotFound">The value to return when the user doesn't have the key</param>
        /// <param name="tryAll">If the value can't be read as a <typeparamref name="T"/>: try older copies (if the store has any), then return <paramref name="returnWhenNotFound"/> instead of throwing</param>
        /// <returns>The value, or <paramref name="returnWhenNotFound"/></returns>
        /// <exception cref="ArgumentException">Invalid user guid or key</exception>
        /// <exception cref="Exception">The value can't be decrypted or deserialized, and <paramref name="tryAll"/> is false</exception>
        Task<T> TryGetAsync<T>(String userGuid, String key, T returnWhenNotFound = default, bool tryAll = false);

        /// <summary>
        /// Set (add or replace) a value of a user
        /// </summary>
        /// <typeparam name="T">The type of the value (must be serializable as json)</typeparam>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <param name="key">The key</param>
        /// <param name="value">The value</param>
        /// <param name="encrypt">True to store the value encrypted. An implementation may always encrypt, but never stores a value as plain text when this is true.</param>
        /// <returns>A task that completes when the value is stored</returns>
        /// <exception cref="ArgumentException">Invalid user guid or key</exception>
        Task SetAsync<T>(String userGuid, String key, T value, bool encrypt = true);

        /// <summary>
        /// Delete a value of a user, does nothing if the user doesn't have the key
        /// </summary>
        /// <param name="userGuid">The guid of the user (Authorization.Guid)</param>
        /// <param name="key">The key</param>
        /// <returns>A task that completes when the value is deleted</returns>
        /// <exception cref="ArgumentException">Invalid user guid or key</exception>
        Task DeleteAsync(String userGuid, String key);
    }


}
