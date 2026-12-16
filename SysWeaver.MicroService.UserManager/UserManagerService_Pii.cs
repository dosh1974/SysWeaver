using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Db;
using SysWeaver.MicroService.Db;
using SysWeaver.Security;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Protection of the personal values (user names, nick names, e-mail addresses, phone numbers), see <see cref="DataProtection"/>:
    /// the database only holds a lookup hash (to find a user from a value, and for uniqueness), a per row random value (replaced on every change)
    /// and the encrypted value. A leaked database doesn't reveal them without the secret (<see cref="DataProtection.GetConfigured"/>: a random secret selected by
    /// <see cref="AppInfoParams.DataProtectionSecretFile"/> / <see cref="AppInfoParams.DataProtectionSecret"/>, else the one in the key value store of the application on this computer).
    /// The fingerprint of the secret is stored in the database (<see cref="DbUserManagerMeta"/>): another secret makes the service refuse to use the database.
    /// A database in the old (plain text) format is migrated on start.
    /// </summary>
    public sealed partial class UserManagerService
    {
        const String KindEmail = "email";
        const String KindPhone = "phone";
        const String KindUserName = "username";
        const String KindNickName = "nickname";

        /// <summary>
        /// The name of the meta value with the fingerprint of the data protection secret
        /// </summary>
        const String FingerprintMeta = "DataProtection.Fingerprint";

        /// <summary>
        /// The protection (null until <see cref="PrepareProtectedData"/> ran)
        /// </summary>
        DataProtection Pii;

        /// <summary>
        /// Completed when the database can be used (the secret is checked and an old database is migrated), faulted if it can't be used
        /// </summary>
        readonly TaskCompletionSource<bool> PiiReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// True if sign in (and every other use of the database) is unavailable: <see cref="UserManagerParams.DisableLogin"/>, or the database can't be used
        /// (wrong data protection secret, failed migration)
        /// </summary>
        bool LoginUnavailable => DisableLogin || PiiReady.Task.IsFaulted;

        /// <summary>
        /// Open a database connection, waits until the database is ready (secret checked, migrated)
        /// </summary>
        /// <returns>An open connection, the caller must dispose it</returns>
        /// <exception cref="Exception">The database can't be used (see the log)</exception>
        async Task<DbSession> DbGetAsync()
        {
            await PiiReady.Task.ConfigureAwait(false);
            return await Db.OpenAsync().ConfigureAwait(false);
        }

        #region Values

        /// <summary>
        /// Normalize a user name or e-mail address for the lookup hash (the columns used to be case insensitive): trimmed, invariant lower case
        /// </summary>
        static String NormalizeText(String value) => (value ?? "").Trim().ToLowerInvariant();

        /// <summary>
        /// Normalize a phone number for the lookup hash (it is already normalized by the validation): trimmed
        /// </summary>
        static String NormalizePhone(String value) => (value ?? "").Trim();

        /// <summary>
        /// Who performed an action, for log messages: the user guid (never a user name, they are often e-mail addresses)
        /// </summary>
        /// <param name="context">The request, may be null</param>
        /// <returns>The guid of the signed in user, or "?"</returns>
        static String LogActor(SysWeaver.Net.HttpServerRequest context) => context?.Session?.Auth?.Guid ?? "?";

        String LookupKey(String kind, String normalized) => Convert.ToHexStringLower(Pii.Lookup(kind, normalized));

        /// <summary>
        /// The lookup key of a user name
        /// </summary>
        String UserNameKey(String userName) => LookupKey(KindUserName, NormalizeText(userName));

        /// <summary>
        /// The lookup key of an e-mail address
        /// </summary>
        String EmailKey(String email) => LookupKey(KindEmail, NormalizeText(email));

        /// <summary>
        /// The lookup key of a phone number
        /// </summary>
        String PhoneKey(String phone) => LookupKey(KindPhone, NormalizePhone(phone));

        /// <summary>
        /// Protect a value row: a new random value, the lookup key and the encrypted value (from <see cref="IDbProtectedValue.Value"/>)
        /// </summary>
        T ProtectValue<T>(T row, String kind, String key) where T : IDbProtectedValue
        {
            var rnd = DataProtection.NewRandom();
            row.Rnd = rnd;
            row.Key = key;
            row.Enc = Pii.Encrypt(kind, rnd, row.Value ?? "");
            return row;
        }

        /// <summary>
        /// Decrypt a value row (sets <see cref="IDbProtectedValue.Value"/>), null returns null
        /// </summary>
        T UnprotectValue<T>(T row, String kind) where T : class, IDbProtectedValue
        {
            if (row == null)
                return null;
            row.Value = Pii.Decrypt(kind, row.Rnd, row.Enc);
            return row;
        }

        DbEmailAddress Protect(DbEmailAddress row) => ProtectValue(row, KindEmail, EmailKey(row.Email));
        DbPhoneNumber Protect(DbPhoneNumber row) => ProtectValue(row, KindPhone, PhoneKey(row.Phone));
        DbEmailAddress Unprotect(DbEmailAddress row) => UnprotectValue(row, KindEmail);
        DbPhoneNumber Unprotect(DbPhoneNumber row) => UnprotectValue(row, KindPhone);

        /// <summary>
        /// Protect the user name and nick name of a user (a new random value)
        /// </summary>
        DbUser Protect(DbUser user)
        {
            var rnd = DataProtection.NewRandom();
            user.Rnd = rnd;
            user.NameKey = UserNameKey(user.UserName);
            user.NameEnc = Pii.Encrypt(KindUserName, rnd, user.UserName ?? "");
            user.NickEnc = Pii.Encrypt(KindNickName, rnd, user.NickName);
            return user;
        }

        /// <summary>
        /// Decrypt the user name and nick name of a user, null returns null
        /// </summary>
        DbUser Unprotect(DbUser user)
        {
            if (user == null)
                return null;
            user.UserName = Pii.Decrypt(KindUserName, user.Rnd, user.NameEnc);
            user.NickName = Pii.Decrypt(KindNickName, user.Rnd, user.NickEnc);
            return user;
        }

        #endregion//Values

        #region Database helpers

        async Task<DbUser> GetDbUser(DbSession c, long id)
            => Unprotect(await c.FirstOrDefaultAsync<DbUser>(x => x.Id == id).ConfigureAwait(false));

        /// <summary>
        /// The nick names of many users in one read (only the user rows: no email, phone or tokens, as TryGetUserInfo reads).
        /// For lists that only show names, ex: leaderboards and top lists.
        /// </summary>
        /// <param name="userIds">The user ids</param>
        /// <returns>The nick name (may be null) per user id, users that don't exist are missing</returns>
        public async Task<IReadOnlyDictionary<long, String>> GetNickNames(IEnumerable<long> userIds)
        {
            ArgumentNullException.ThrowIfNull(userIds);
            var ids = userIds.Distinct().ToList();
            var res = new Dictionary<long, String>(ids.Count);
            if (ids.Count == 0)
                return res;
            await using var c = await DbGetAsync().ConfigureAwait(false);
            //  In chunks: keeps the IN list (parameters) of one statement bounded
            const int chunk = 1000;
            for (int i = 0; i < ids.Count; i += chunk)
            {
                var part = ids.GetRange(i, Math.Min(chunk, ids.Count - i));
                foreach (var u in await c.SelectAsync<DbUser>(x => part.Contains(x.Id)).ConfigureAwait(false))
                {
                    var user = Unprotect(u);
                    res[user.Id] = user.NickName;
                }
            }
            return res;
        }

        async Task<DbUser> FindDbUserByName(DbSession c, String userName)
        {
            if (String.IsNullOrEmpty(userName))
                return null;
            var k = UserNameKey(userName);
            return Unprotect(await c.FirstOrDefaultAsync<DbUser>(x => x.NameKey == k).ConfigureAwait(false));
        }

        async Task<DbEmailAddress> GetDbEmail(DbSession c, long userId)
            => Unprotect(await c.FirstOrDefaultAsync<DbEmailAddress>(x => x.UserId == userId).ConfigureAwait(false));

        async Task<List<DbEmailAddress>> GetDbEmails(DbSession c, long userId)
            => (await c.SelectAsync<DbEmailAddress>(x => x.UserId == userId).ConfigureAwait(false)).Select(Unprotect).ToList();

        async Task<DbEmailAddress> FindDbEmail(DbSession c, String email)
        {
            if (String.IsNullOrEmpty(email))
                return null;
            var k = EmailKey(email);
            return Unprotect(await c.FirstOrDefaultAsync<DbEmailAddress>(x => x.Key == k).ConfigureAwait(false));
        }

        async Task<DbPhoneNumber> GetDbPhone(DbSession c, long userId)
            => Unprotect(await c.FirstOrDefaultAsync<DbPhoneNumber>(x => x.UserId == userId).ConfigureAwait(false));

        async Task<List<DbPhoneNumber>> GetDbPhones(DbSession c, long userId)
            => (await c.SelectAsync<DbPhoneNumber>(x => x.UserId == userId).ConfigureAwait(false)).Select(Unprotect).ToList();

        async Task<DbPhoneNumber> FindDbPhone(DbSession c, String phone)
        {
            if (String.IsNullOrEmpty(phone))
                return null;
            var k = PhoneKey(phone);
            return Unprotect(await c.FirstOrDefaultAsync<DbPhoneNumber>(x => x.Key == k).ConfigureAwait(false));
        }

        ValueTask<long> InsertEmail(DbSession c, DbEmailAddress row) => c.InsertAsync(Protect(row));

        ValueTask<long> InsertPhone(DbSession c, DbPhoneNumber row)
        {
            InvalidateUserList();
            return c.InsertAsync(Protect(row));
        }

        ValueTask<long> InsertUser(DbSession c, DbUser user)
        {
            InvalidateUserList();
            return c.InsertAsync(Protect(user));
        }

        /// <summary>
        /// Store a changed user name and / or nick name of a user (both are encrypted again with a new random value)
        /// </summary>
        ValueTask<bool> UpdateUserNames(DbSession c, DbUser user)
        {
            Protect(user);
            InvalidateUserList();
            return c.UpdateAsync(user, x => new { x.Rnd, x.NameKey, x.NameEnc, x.NickEnc });
        }

        #endregion//Database helpers

        #region User list (admin tables)

        /// <summary>
        /// How long the decrypted user list of the admin tables is kept, in ms
        /// </summary>
        const long UserListCacheMs = 3000;

        Tuple<long, List<DbUser>> UserList;
        readonly AsyncLock UserListLock = new AsyncLock();

        void InvalidateUserList()
        {
            Interlocked.Exchange(ref UserList, null);
            Interlocked.Exchange(ref PhoneList, null);
        }

        Tuple<long, Dictionary<long, String>> PhoneList;

        /// <summary>
        /// The phone number of every user that has one, decrypted (key = the user id; a user with several numbers: one of them).
        /// For the admin tables, cached for <see cref="UserListCacheMs"/> ms like the users (a removed number may show for that long).
        /// </summary>
        async Task<Dictionary<long, String>> GetAllPhones()
        {
            var now = Environment.TickCount64;
            var l = PhoneList;
            if ((l != null) && (l.Item1 > now))
                return l.Item2;
            using var _ = await UserListLock.Lock().ConfigureAwait(false);
            l = PhoneList;
            if ((l != null) && (l.Item1 > now))
                return l.Item2;
            var phones = new Dictionary<long, String>();
            await using (var c = await DbGetAsync().ConfigureAwait(false))
                foreach (var x in await c.SelectAsync(Db.Table<DbPhoneNumber>()).ConfigureAwait(false))
                {
                    var p = Unprotect(x)?.Phone;
                    if (!String.IsNullOrEmpty(p))
                        phones.TryAdd(x.UserId, p);
                }
            Interlocked.Exchange(ref PhoneList, Tuple.Create(Environment.TickCount64 + UserListCacheMs, phones));
            return phones;
        }

        /// <summary>
        /// All users, decrypted (the admin tables sort, filter and search them in memory: the database can't, the values are encrypted).
        /// Cached for <see cref="UserListCacheMs"/> ms.
        /// </summary>
        async Task<List<DbUser>> GetAllUsers(bool noCache = false)
        {
            var now = Environment.TickCount64;
            var l = UserList;
            if (!noCache && (l != null) && (l.Item1 > now))
                return l.Item2;
            using var _ = await UserListLock.Lock().ConfigureAwait(false);
            l = UserList;
            if (!noCache && (l != null) && (l.Item1 > now))
                return l.Item2;
            List<DbUser> users;
            await using (var c = await DbGetAsync().ConfigureAwait(false))
                users = (await c.SelectAsync(Db.Table<DbUser>()).ConfigureAwait(false)).Select(Unprotect).ToList();
            Interlocked.Exchange(ref UserList, Tuple.Create(Environment.TickCount64 + UserListCacheMs, users));
            return users;
        }

        #endregion//User list (admin tables)

        #region Start up (secret check, migration)

        /// <summary>
        /// Rows per migration batch
        /// </summary>
        const int MigrateBatch = 500;

        /// <summary>
        /// The suffix of an old (plain text) table while it is migrated
        /// </summary>
        const String OldTableSuffix = "_PlainOld";

        /// <summary>
        /// Check the data protection secret against the database and migrate an old (plain text) database, then init the protected tables.
        /// Restartable: an interrupted migration continues on the next start, the plain text data is only removed after it has been converted (and checked).
        /// </summary>
        /// <param name="db">The database</param>
        /// <exception cref="Exception">The database can't be used (another secret, a failed migration, an old database in read only mode)</exception>
        async Task PrepareProtectedData(Database db)
        {
            var p = Params;
            var dp = GetDataProtection();
            Pii = dp;
            var fingerprint = dp.Fingerprint;
            await using var c = await db.OpenAsync().ConfigureAwait(false);
            var stored = (await c.FirstOrDefaultAsync<DbUserManagerMeta>(x => x.Name == FingerprintMeta).ConfigureAwait(false))?.Value;
            if ((stored != null) && !String.Equals(stored, fingerprint, StringComparison.Ordinal))
                throw new Exception($"The data protection secret (fingerprint {fingerprint}, {DataProtection.ConfiguredSource}) isn't the one used for this user database (fingerprint {stored}): set {nameof(AppInfoParams)}.{nameof(AppInfoParams.DataProtectionSecretFile)} to a file with the secret that was used (see GetDataProtectionSecret), or restore the key value store");
            //  Only the names: the raw migration statements below use them as plain identifiers (no typed use of these tables before InitProtectedTables)
            var usersT = db.Table<DbUser>().Name;
            var emailsT = db.Table<DbEmailAddress>().Name;
            var phonesT = db.Table<DbPhoneNumber>().Name;
            var oldUsers = await IsOldFormat(c, usersT, nameof(DbUser.UserName)).ConfigureAwait(false);
            var oldEmails = await IsOldFormat(c, emailsT, nameof(DbEmailAddress.Email)).ConfigureAwait(false) || await TableExists(c, emailsT + OldTableSuffix).ConfigureAwait(false);
            var oldPhones = await IsOldFormat(c, phonesT, nameof(DbPhoneNumber.Phone)).ConfigureAwait(false) || await TableExists(c, phonesT + OldTableSuffix).ConfigureAwait(false);
            var migrate = oldUsers || oldEmails || oldPhones;
            if (migrate && p.ReadOnly)
                throw new Exception("The user database is in the old (plain text) format and the service is read only, it can't be migrated");
            if (stored == null)
            {
                //  No fingerprint: a new database, an old (plain text) one or a protected one without a stored fingerprint, any protected data must decrypt with this secret
                if (!migrate && (await TableExists(c, usersT).ConfigureAwait(false)))
                {
                    //  MIGRATION: the first typed use of the users table (adopts it, before InitProtectedTables ensured it; no migration in this branch)
                    var any = await c.FirstOrDefaultAsync<DbUser>(x => x.Id > 0).ConfigureAwait(false);
                    if ((any != null) && (dp.TryDecrypt(KindUserName, any.Rnd, any.NameEnc) == null))
                        throw new Exception($"The user database is protected with another data protection secret than this one (fingerprint {fingerprint}, {DataProtection.ConfiguredSource}): set {nameof(AppInfoParams)}.{nameof(AppInfoParams.DataProtectionSecretFile)} to a file with the secret that was used");
                }
                if (!p.ReadOnly)
                    await c.InsertAsync(new DbUserManagerMeta { Name = FingerprintMeta, Value = fingerprint }).ConfigureAwait(false);
            }
            if (migrate)
            {
                Manager.AddMessage($"The user database is in the old format (plain text user names, e-mail addresses and phone numbers), migrating it (protected with the data protection secret {fingerprint}, keep a backup of the key value store of this application: without the secret the data can't be read)", MessageLevels.Warning);
                if (oldUsers)
                    await MigrateUsers(db, c, usersT).ConfigureAwait(false);
                if (oldEmails)
                    await MigrateValues<DbEmailAddress>(db, c, emailsT, nameof(DbEmailAddress.Email), (v, uid) => Protect(new DbEmailAddress { Email = v, UserId = uid })).ConfigureAwait(false);
                if (oldPhones)
                    await MigrateValues<DbPhoneNumber>(db, c, phonesT, nameof(DbPhoneNumber.Phone), (v, uid) => Protect(new DbPhoneNumber { Phone = v, UserId = uid })).ConfigureAwait(false);
            }
            await InitProtectedTables(db).ConfigureAwait(false);
            if (migrate)
                Manager.AddMessage("The user database was migrated, the plain text user names, e-mail addresses and phone numbers are removed", MessageLevels.Info);
            else
            {
                //  A sanity check: the first user decrypts (a wrong secret is found before anything is written)
                var any = await c.FirstOrDefaultAsync<DbUser>(x => x.Id > 0).ConfigureAwait(false);
                if ((any != null) && (dp.TryDecrypt(KindUserName, any.Rnd, any.NameEnc) == null))
                    throw new Exception($"The user names can't be decrypted with the data protection secret (fingerprint {fingerprint})");
            }
            if (!p.ReadOnly)
                await RenormalizePhones(c).ConfigureAwait(false);
        }

        /// <summary>
        /// The meta value (<see cref="DbUserManagerMeta"/>) that tells which phone number normalization the stored numbers (and their lookup keys) use
        /// </summary>
        const String PhoneFormatMeta = "Phones.Format";

        /// <summary>
        /// The current phone number normalization (<see cref="PhoneFormatMeta"/>), change it when <see cref="PhonePrefix"/> splits numbers differently.
        /// 2: the Canadian area codes are region prefixes ("+1 416 5551234", was "+1 4165551234").
        /// </summary>
        const String PhoneFormat = "2";

        /// <summary>
        /// One time upgrade when the phone number normalization changed (<see cref="PhoneFormat"/>): every stored number is normalized again, and a number
        /// whose normalized text changed is stored again with the new text and lookup key (the key is a hash of the normalized text, so the old row would
        /// never be found by a sign in, a reset or the uniqueness check). The new row is inserted before the old one is deleted (an interrupted upgrade
        /// loses nothing and runs again on the next start). A number that no longer validates, or whose new form is already stored, is left as it is.
        /// </summary>
        /// <summary>
        /// The normalized form of a phone number with the current <see cref="PhonePrefix"/> data: "prefix local" (the same as AuthManagerService.ValidatePhoneNumber
        /// stores), ex: "+1 4165551234" -> "+1 416 5551234"
        /// </summary>
        /// <param name="phone">A stored (or any) phone number</param>
        /// <returns>The normalized number, null if it isn't valid</returns>
        internal static String NormalizeStoredPhone(String phone)
        {
            try
            {
                PhonePrefix.GetValidatedPhoneNumber(out _, out _, out var prefix, out var local, phone);
                return String.Concat(prefix, ' ', local);
            }
            catch
            {
                return null;
            }
        }

        async Task RenormalizePhones(DbSession c)
        {
            var meta = await c.FirstOrDefaultAsync<DbUserManagerMeta>(x => x.Name == PhoneFormatMeta).ConfigureAwait(false);
            if (String.Equals(meta?.Value, PhoneFormat, StringComparison.Ordinal))
                return;
            int changed = 0, kept = 0;
            foreach (var row in await c.SelectAsync(Db.Table<DbPhoneNumber>()).ConfigureAwait(false))
            {
                var oldKey = row.Key;
                var old = Unprotect(row)?.Phone;
                if (String.IsNullOrEmpty(old))
                    continue;
                var n = NormalizeStoredPhone(old);
                if (n == null)
                {
                    ++kept;
                    continue;
                }
                if (String.Equals(n, old, StringComparison.Ordinal))
                    continue;
                if (await FindDbPhone(c, n).ConfigureAwait(false) != null)
                {
                    ++kept;
                    continue;
                }
                await InsertPhone(c, new DbPhoneNumber { Phone = n, UserId = row.UserId }).ConfigureAwait(false);
                await c.DeleteAsync<DbPhoneNumber>(x => x.Key == oldKey).ConfigureAwait(false);
                ++changed;
            }
            if (meta == null)
                await c.InsertAsync(new DbUserManagerMeta { Name = PhoneFormatMeta, Value = PhoneFormat }).ConfigureAwait(false);
            else
            {
                meta.Value = PhoneFormat;
                await c.UpdateAsync(meta).ConfigureAwait(false);
            }
            if ((changed > 0) || (kept > 0))
                Manager.AddMessage($"Phone numbers normalized again (format {PhoneFormat}): {changed} changed, {kept} left as they were (no longer valid, or already stored in the new form)", MessageLevels.Info);
        }

        /// <summary>
        /// Init (create or validate) the tables with protected values
        /// </summary>
        async Task InitProtectedTables(Database db)
        {
            await InitTable<DbUser>(db).ConfigureAwait(false);
            await InitTable<DbEmailAddress>(db).ConfigureAwait(false);
            await InitTable<DbPhoneNumber>(db).ConfigureAwait(false);
        }

        /// <summary>
        /// Get the column names of a table, null if the table doesn't exist
        /// </summary>
        static async Task<HashSet<String>> GetColumns(DbSession c, String table)
        {
            try
            {
                var cols = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
                //  MIGRATION: a missing table is detected by the exception (as before): check the failed statement leaves the session usable and isn't logged as an error
                await using var r = await c.ReaderAsync($"SHOW COLUMNS FROM {new DbIdentifier(table)}").ConfigureAwait(false);
                while (await r.ReadAsync().ConfigureAwait(false))
                    cols.Add(r.Inner.GetString(0));
                return cols;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The stored form of a [DbBinary] value for raw SQL (null stays NULL): the header byte, uncompressed (any header reads back)
        /// </summary>
        static Byte[] Stored(Byte[] value) => value == null ? null : DbBinaryHeader.Encode(value, null);

        static async Task<bool> TableExists(DbSession c, String table) => (await GetColumns(c, table).ConfigureAwait(false)) != null;

        static async Task<bool> IsOldFormat(DbSession c, String table, String plainColumn)
            => (await GetColumns(c, table).ConfigureAwait(false))?.Contains(plainColumn) ?? false;

        /// <summary>
        /// Migrate the users table in place (the ids are kept, other tables refer to them): add the protected columns (nullable), fill them in batches,
        /// check that every row is filled, then <see cref="InitProtectedTables"/> drops the plain text columns and adds the indexes / constraints of the model.
        /// </summary>
        async Task MigrateUsers(Database db, DbSession c, String table)
        {
            //  Raw statements on the plain names (DbIdentifier: quoted, never bound / adopted as a typed table), before the first typed use of the users table
            var t = new DbIdentifier(table);
            var cols = await GetColumns(c, table).ConfigureAwait(false);
            var keyCol = new DbIdentifier(nameof(DbUser.NameKey));
            async Task Add(String name, String type)
            {
                if (!cols.Contains(name))
                    await c.ExecuteAsync($"ALTER TABLE {t} ADD COLUMN {new DbIdentifier(name)} {new DbRaw(type)}").ConfigureAwait(false);
            }
            await Add(nameof(DbUser.Rnd), "BLOB NULL").ConfigureAwait(false);
            await Add(nameof(DbUser.NameKey), "VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL").ConfigureAwait(false);
            await Add(nameof(DbUser.NameEnc), "BLOB NULL").ConfigureAwait(false);
            await Add(nameof(DbUser.NickEnc), "BLOB NULL").ConfigureAwait(false);
            var idCol = new DbIdentifier(nameof(DbUser.Id));
            var userNameCol = new DbIdentifier(nameof(DbUser.UserName));
            var nickNameCol = new DbIdentifier(nameof(DbUser.NickName));
            var rndCol = new DbIdentifier(nameof(DbUser.Rnd));
            var nameEncCol = new DbIdentifier(nameof(DbUser.NameEnc));
            var nickEncCol = new DbIdentifier(nameof(DbUser.NickEnc));
            //  The batch size is a literal in the text (as before)
            var limit = new DbRaw(MigrateBatch.ToString(System.Globalization.CultureInfo.InvariantCulture));
            long count = 0;
            for (; ; )
            {
                var rows = new List<DbUser>();
                await using (var r = await c.ReaderAsync($"SELECT {idCol}, {userNameCol}, {nickNameCol} FROM {t} WHERE {keyCol} IS NULL ORDER BY {idCol} LIMIT {limit}").ConfigureAwait(false))
                {
                    //  Read through the ADO.NET reader: the same NULL handling as before
                    var ir = r.Inner;
                    while (await r.ReadAsync().ConfigureAwait(false))
                        rows.Add(new DbUser
                        {
                            Id = ir.GetInt64(0),
                            UserName = ir.IsDBNull(1) ? "" : ir.GetString(1),
                            NickName = ir.IsDBNull(2) ? null : ir.GetString(2),
                        });
                }
                if (rows.Count == 0)
                    break;
                foreach (var u in rows)
                {
                    Protect(u);
                    //  MIGRATION: a null NickEnc is sent as a NULL parameter (was DBNull.Value); the byte[] values are written in their stored form ([DbBinary]: header byte + bytes)
                    await c.ExecuteAsync($"UPDATE {t} SET {rndCol}={Stored(u.Rnd)}, {keyCol}={u.NameKey}, {nameEncCol}={Stored(u.NameEnc)}, {nickEncCol}={Stored(u.NickEnc)} WHERE {idCol}={u.Id}").ConfigureAwait(false);
                    ++count;
                }
            }
            //  Every row must be converted before the plain text columns are dropped
            var left = (await c.QueryScalarAsync<long?>($"SELECT COUNT(*) FROM {t} WHERE {keyCol} IS NULL").ConfigureAwait(false)) ?? 0;
            if (left != 0)
                throw new Exception($"{left} user(s) could not be migrated");
            //  Verify a sample: decrypts to the stored plain text
            await using (var r = await c.ReaderAsync($"SELECT {userNameCol}, {rndCol}, {nameEncCol} FROM {t} LIMIT 10").ConfigureAwait(false))
            {
                var ir = r.Inner;
                while (await r.ReadAsync().ConfigureAwait(false))
                {
                    var plain = ir.IsDBNull(0) ? "" : ir.GetString(0);
                    if (Pii.Decrypt(KindUserName, DbBinaryHeader.Decode((Byte[])ir.GetValue(1)), DbBinaryHeader.Decode((Byte[])ir.GetValue(2))) != plain)
                        throw new Exception("The migrated user names don't match");
                }
            }
            //  The plain text columns are dropped by the table validation (InitProtectedTables), done explicitly here so they are gone even if the validation is off
            await c.ExecuteAsync($"ALTER TABLE {t} DROP COLUMN {userNameCol}, DROP COLUMN {nickNameCol}").ConfigureAwait(false);
            Manager.AddMessage(MessageLevels.Info, $"Migrated {count} user(s)");
        }

        /// <summary>
        /// Migrate a value table (e-mail addresses, phone numbers): the old table is renamed (the primary and partition keys change), the new table is
        /// made, the rows are converted and inserted (rows that are already there are skipped, so it can continue after an interruption), every old row
        /// is checked to be in the new table, then the old table is dropped.
        /// </summary>
        async Task MigrateValues<T>(Database db, DbSession c, String table, String plainColumn, Func<String, long, T> make) where T : class, IDbProtectedValue, new()
        {
            var old = table + OldTableSuffix;
            //  Raw statements on the plain names (DbIdentifier: quoted, never bound / adopted as a typed table)
            var oldT = new DbIdentifier(old);
            if (!await TableExists(c, old).ConfigureAwait(false))
                await c.ExecuteAsync($"RENAME TABLE {new DbIdentifier(table)} TO {oldT}").ConfigureAwait(false);
            await InitTable<T>(db).ConfigureAwait(false);
            var newT = new DbIdentifier(table);
            var keyCol = new DbIdentifier(nameof(IDbProtectedValue.Key));
            var plain = new DbIdentifier(plainColumn);
            var uidCol = new DbIdentifier(nameof(IDbProtectedValue.UserId));
            //  The batch size and offset are literals in the text (as before)
            var limit = new DbRaw(MigrateBatch.ToString(System.Globalization.CultureInfo.InvariantCulture));
            long offset = 0;
            long count = 0;
            long total = 0;
            for (; ; )
            {
                var rows = new List<Tuple<String, long>>();
                await using (var r = await c.ReaderAsync($"SELECT {plain}, {uidCol} FROM {oldT} ORDER BY {plain} LIMIT {limit} OFFSET {new DbRaw(offset.ToString(System.Globalization.CultureInfo.InvariantCulture))}").ConfigureAwait(false))
                {
                    //  Read through the ADO.NET reader: the same NULL handling as before
                    var ir = r.Inner;
                    while (await r.ReadAsync().ConfigureAwait(false))
                        rows.Add(Tuple.Create(ir.GetString(0), ir.GetInt64(1)));
                }
                if (rows.Count == 0)
                    break;
                offset += rows.Count;
                foreach (var x in rows)
                {
                    ++total;
                    var row = make(x.Item1, x.Item2);
                    var exists = await c.QueryScalarAsync<long?>($"SELECT COUNT(*) FROM {newT} WHERE {keyCol}={row.Key}").ConfigureAwait(false);
                    if ((exists ?? 0) != 0)
                        continue;
                    await c.InsertAsync(row).ConfigureAwait(false);
                    ++count;
                }
            }
            //  Every old value must be in the new table before the old table is dropped
            offset = 0;
            for (; ; )
            {
                var keys = new List<String>();
                await using (var r = await c.ReaderAsync($"SELECT {plain}, {uidCol} FROM {oldT} ORDER BY {plain} LIMIT {limit} OFFSET {new DbRaw(offset.ToString(System.Globalization.CultureInfo.InvariantCulture))}").ConfigureAwait(false))
                {
                    var ir = r.Inner;
                    while (await r.ReadAsync().ConfigureAwait(false))
                        keys.Add(make(ir.GetString(0), ir.GetInt64(1)).Key);
                }
                if (keys.Count == 0)
                    break;
                offset += keys.Count;
                foreach (var k in keys)
                {
                    var n = (await c.QueryScalarAsync<long?>($"SELECT COUNT(*) FROM {newT} WHERE {keyCol}={k}").ConfigureAwait(false)) ?? 0;
                    if (n != 1)
                        throw new Exception($"The migration of {table} failed, a value is missing in the new table (the old table {old} is kept)");
                }
            }
            await c.ExecuteAsync($"DROP TABLE {oldT}").ConfigureAwait(false);
            Manager.AddMessage(MessageLevels.Info, $"Migrated {table}: {count} row(s) converted ({total} in the old table)");
        }

        #endregion//Start up (secret check, migration)
    }
}
