using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Db;
using SysWeaver.Net;
using SysWeaver.Security;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Support for a user database that is shared by several services (ex: the Hypnos client, system and management servers):
    /// a database lock around the start up migration, and a data protection secret that can be read from a (shared) key file.
    /// </summary>
    public sealed partial class UserManagerService
    {
        /// <summary>
        /// A MySQL named lock (held by its own connection, released on dispose or when the connection closes)
        /// </summary>
        /// <remarks>The lock lives on one session that stays open for the whole init. After GET_LOCK the session's <see cref="DbSession.Connection"/> was touched,
        /// so disposing the session does a full connection reset (a pooled connection never keeps the lock).</remarks>
        sealed class MigrationLock : IAsyncDisposable
        {
            public MigrationLock(DbSession c, String name)
            {
                C = c;
                Name = name;
            }
            DbSession C;
            readonly String Name;

            public async Task ReleaseAsync()
            {
                var c = C;
                if (c == null)
                    return;
                C = null;
                try
                {
                    await using var r = await c.ReaderAsync($"SELECT RELEASE_LOCK({Name})").ConfigureAwait(false);
                }
                catch
                {
                }
                await c.DisposeAsync().ConfigureAwait(false);
            }

            public async ValueTask DisposeAsync()
            {
                var c = C;
                C = null;
                //  Closing the connection releases the lock (the session does a full connection reset, see AcquireMigrationLock)
                if (c != null)
                    await c.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Wait for the migration lock of the user database (at most 15 minutes, a running migration of a large database may take a while)
        /// </summary>
        /// <param name="db">The database</param>
        /// <returns>The lock, dispose (or release) it when done</returns>
        /// <exception cref="Exception">The lock couldn't be acquired</exception>
        async Task<MigrationLock> AcquireMigrationLock(Database db)
        {
            var schema = db.Params?.Schema ?? "";
            var name = "SwUM." + schema;
            //  MySQL lock names are at most 64 chars, and only safe chars are used in the statement
            if ((name.Length > 64) || !IsSafeLockName(name))
                name = "SwUM." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema)), 0, 16);
            var c = await db.OpenAsync().ConfigureAwait(false);
            try
            {
                for (int i = 0; ; ++i)
                {
                    //  MIGRATION: the lock name is a parameter now (was a validated literal in the text, same value)
                    await using (var r = await c.ReaderAsync($"SELECT GET_LOCK({name}, 60)").ConfigureAwait(false))
                    {
                        if (await r.ReadAsync().ConfigureAwait(false) && (r.Get<long?>(0) == 1))
                        {
                            //  MIGRATION: the session holds server state (the named lock): touching Connection makes its clean up a full connection reset,
                            //  so a pooled connection never keeps the lock after the session is disposed
                            _ = c.Connection;
                            return new MigrationLock(c, name);
                        }
                    }
                    if (i >= 14)
                        throw new Exception("Timed out waiting for the migration lock of the user database (another service is migrating it?)");
                    if (i == 0)
                        Manager.AddMessage("Waiting for another service to finish the start up / migration of the shared user database", MessageLevels.Info);
                }
            }
            catch
            {
                await c.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        static bool IsSafeLockName(String s)
        {
            foreach (var ch in s)
                if (!(Char.IsAsciiLetterOrDigit(ch) || (ch == '.') || (ch == '_') || (ch == '-')))
                    return false;
            return true;
        }

        /// <summary>
        /// Get the data protection secret that this service uses for the user database, ex: for a <see cref="AppInfoParams.DataProtectionSecretFile"/>
        /// in another service that shares the database, or to keep a backup (without it the user names, e-mail addresses and phone numbers can't be read).
        /// IMPORTANT: anyone with the secret and a copy of the database can read the personal values, every call is audited.
        /// </summary>
        /// <returns>The secret, its fingerprint and where it's from</returns>
        [WebApi]
        [WebApiAuth(Roles.Admin)]
        [WebApiAudit(AuditGroup)]
        public DataProtectionSecretInfo GetDataProtectionSecret()
        {
            var dp = Volatile.Read(ref Pii) ?? throw new HttpResponseException(503, "The user database isn't ready (or can't be used), the data protection secret isn't loaded");
            var source = DataProtection.ConfiguredSource;
            Manager.AddMessage(MessageLevels.Warning, $"The data protection secret (fingerprint {dp.Fingerprint}) was read using the API");
            return new DataProtectionSecretInfo
            {
                Secret = dp.ToBase64(),
                Fingerprint = dp.Fingerprint,
                Source = source,
            };
        }

        /// <summary>
        /// Get the data protection of the user database: the configured secret of the application (see <see cref="DataProtection.GetConfigured"/>,
        /// <see cref="AppInfoParams.DataProtectionSecretFile"/> and <see cref="AppInfoParams.DataProtectionSecret"/>), created with a new random secret if it doesn't exist (unless read only).
        /// </summary>
        /// <returns>The data protection</returns>
        /// <exception cref="Exception">The old (moved) parameters are used</exception>
        DataProtection GetDataProtection()
        {
            var p = Params;
#pragma warning disable CS0618
            if (!String.IsNullOrEmpty(p.DataProtectionSecret) || !String.IsNullOrEmpty(p.DataProtectionSecretFile))
#pragma warning restore CS0618
                throw new Exception($"{nameof(UserManagerParams)}.DataProtectionSecret and {nameof(UserManagerParams)}.DataProtectionSecretFile have moved to {nameof(AppInfoParams)}.{nameof(AppInfoParams.DataProtectionSecretFile)} (the same file) and {nameof(AppInfoParams)}.{nameof(AppInfoParams.DataProtectionSecret)} (now the name of a random secret, not the secret)");
            return DataProtection.GetConfigured(!p.ReadOnly, Manager);
        }
    }

    /// <summary>
    /// The data protection secret of the user database (see <see cref="UserManagerService.GetDataProtectionSecret"/>)
    /// </summary>
    public sealed class DataProtectionSecretInfo
    {
        /// <summary>
        /// The secret (base64), use it as the content of a <see cref="AppInfoParams.DataProtectionSecretFile"/> (to share the database with services on other computers, or to restore a backup)
        /// </summary>
        public String Secret;

        /// <summary>
        /// The fingerprint of the secret (not secret), the same as the one stored in the user database
        /// </summary>
        public String Fingerprint;

        /// <summary>
        /// Where the secret is from
        /// </summary>
        public String Source;
    }
}
