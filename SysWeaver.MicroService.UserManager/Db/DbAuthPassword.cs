using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{


    /// <summary>
    /// The password of a user
    /// </summary>
    [DbTable("AuthPasswords")]
    [DbPartitionByKey(nameof(Id))]   // MIGRATION: was [PartitionByKey(nameof(Id))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbAuthPassword : DbAuthMethod
    {
        /// <summary>
        /// Unique ID for this password
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }


        /// <summary>
        /// The password salt
        /// </summary>
        [DbNotNull]
        [DbLength(48)]
        [DbText(DbTextOptions.Ascii)]
        public string Salt { get; set; }

        /// <summary>
        /// The SCRAM salt (base64), null if the password isn't stored as a verifier
        /// </summary>
        [DbLength(48)]
        [DbText(DbTextOptions.Ascii)]
        public string ScramSalt { get; set; }

        /// <summary>
        /// The SCRAM (PBKDF2) iteration count
        /// </summary>
        // MIGRATION: missing in pre-SCRAM tables: added by EnsureAsync (DbSchemaPolicy.AddMissing: NOT NULL without a default, existing rows get 0, as the old ValidateTable did), not with a default here
        public int ScramIterations { get; set; }

        /// <summary>
        /// The SCRAM stored key: ToBase64(SHA256(ClientKey)), null if the password isn't stored as a verifier.
        /// Can't be used to sign in.
        /// </summary>
        [DbLength(48)]
        [DbText(DbTextOptions.Ascii)]
        public string StoredKey { get; set; }

        /// <summary>
        /// True if the password may only be used once
        /// </summary>
        public bool MustResetPassword { get; set; }
    }


}
