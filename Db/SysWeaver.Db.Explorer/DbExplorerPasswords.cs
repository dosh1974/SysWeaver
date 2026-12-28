using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// Hides stored passwords in the rows of a table, unless they are stored as a salted and iterated verifier (SCRAM, bcrypt, Argon2 ...):
    /// plain text, encrypted text and fast hashes (ex: the unsalted SHA1 of mysql_native_password, MD5) are never sent.
    /// </summary>
    /// <remarks>
    /// The columns are found by their name (and the table's), a hash in a column with another name isn't found. A value that isn't recognized as
    /// a verifier is hidden. The SCRAM keys of the user manager (DbAuthPassword.StoredKey) aren't password columns here: they are always verifiers.
    /// </remarks>
    static class DbExplorerPasswords
    {
        /// <summary>
        /// The text shown instead of a hidden value (says nothing about the value, not even its length)
        /// </summary>
        public const String Hidden = "***";

        /// <summary>
        /// The columns of a table that can hold a password in some form. They can't be sorted, filtered or searched either, that would tell the
        /// value bit by bit.
        /// </summary>
        /// <param name="table">The name of the table</param>
        /// <param name="columns">The columns of the table</param>
        /// <returns>The names of the columns</returns>
        public static String[] GetColumns(String table, IEnumerable<DbColumnInfo> columns)
            => columns.Where(x => IsStored(x) && IsPasswordName(table, x.Name)).Select(x => x.Name).ToArray();

        /// <summary>
        /// Text and binary columns, not the settings (ex: password_expired enum('N','Y'))
        /// </summary>
        static bool IsStored(DbColumnInfo c)
            => (c.ClrType == typeof(String) || c.ClrType == typeof(Byte[]))
                && !(c.RawType ?? "").StartsWith("enum", StringComparison.OrdinalIgnoreCase) && !(c.RawType ?? "").StartsWith("set(", StringComparison.OrdinalIgnoreCase);

        internal static bool IsPasswordName(String table, String column)
        {
            static String Plain(String s) => (s ?? "").Replace("_", "").Replace(" ", "").ToLowerInvariant();
            var c = Plain(column);
            if (c.Contains("password") || c.Contains("passwd") || c.Contains("passphrase") || c.Contains("passhash") || c.Contains("pwdhash") || c.EndsWith("pwd"))
                return true;
            //  MySql: mysql.user (the attributes can have a second password), MariaDb: mysql.global_priv
            if (c == "authenticationstring" || c == "authstring" || c == "userattributes")
                return true;
            var t = Plain(table);
            if (t == "globalpriv" && c == "priv")
                return true;
            //  "Hash" in a table of passwords or users
            return c.Contains("hash") && (t.Contains("password") || t.Contains("passwd") || t.Contains("credential") || t.Contains("login") || t.EndsWith("user") || t.EndsWith("users") || t.EndsWith("account") || t.EndsWith("accounts"));
        }

        /// <summary>
        /// The formats of salted and iterated verifiers
        /// </summary>
        static readonly Regex Verifier = new Regex(
            @"\A(?:"
            //  SysWeaver.Auth.ScramVerifier
            + @"\$s1\$\d{4,8}\$[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]{44}"
            //  PostgreSql, MongoDb ...: SCRAM-SHA-256$iterations:salt$stored key:server key
            + @"|SCRAM-SHA-(?:1|256|512)\$\d{4,8}:[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]+:[A-Za-z0-9+/=]+"
            //  MySql: caching_sha2_password (5000 iterations or more, the salt is 20 bytes of any kind)
            + @"|\$A\$[0-9A-F]{3}\$.{20}[A-Za-z0-9./]{43}"
            //  bcrypt, Argon2, scrypt, yescrypt, PBKDF2, SHA-crypt
            + @"|\$2[abxy]\$\d\d\$[A-Za-z0-9./]{53}"
            + @"|\$argon2(?:id|i|d)\$[^\s]{20,}"
            + @"|\$scrypt\$[^\s]{20,}"
            + @"|\$(?:7|y|gy)\$[^\s]{20,}"
            + @"|\$pbkdf2(?:-sha(?:1|256|512))?\$\d{4,8}\$[^\s]{20,}"
            + @"|pbkdf2_sha(?:1|256|512)\$\d{4,8}\$[^\s]{20,}"
            + @"|\$[56]\$(?:rounds=\d{4,9}\$)?[^\s$]{8,16}\$[A-Za-z0-9./]{43,86}"
            + @")\z", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        /// <summary>
        /// The value of a password column as it's shown
        /// </summary>
        /// <param name="value">The stored value</param>
        /// <returns>The value if it's a verifier (or if there is none), else <see cref="Hidden"/></returns>
        public static Object Mask(Object value) => value switch
        {
            null => null,
            //  (no password: worth to know)
            String s when s.Length <= 0 => s,
            String s when Verifier.IsMatch(s) => s,
            _ => Hidden,
        };
    }
}
