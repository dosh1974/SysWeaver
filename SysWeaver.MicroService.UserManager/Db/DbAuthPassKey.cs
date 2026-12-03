using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// A passkey (FIDO2 credential) of a user
    /// </summary>
    [DbTable("AuthPasskeys")]
    [DbPartitionByKey(nameof(CredentialId))]   // MIGRATION: was [PartitionByKey(nameof(CredentialId))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbAuthPassKey : DbAuthMethod
    {
        /// <summary>
        /// The pass key credential id
        /// </summary>
        [DbKey]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(1368)]
        [DbNotNull]
        public string CredentialId { get; set; }


        /// <summary>
        /// An optional device id for this credential, used where discoverable credentials isn't available
        /// </summary>
        [DbLength(64)]
        [DbText(DbTextOptions.Ascii)]
        [DbIndex]
        public string DeviceId { get; set; }


        /// <summary>
        /// An optional device name for this credential
        /// </summary>
        [DbLength(64)]
        public string DeviceName { get; set; }

        /// <summary>
        /// The public key
        /// </summary>
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] PublicKey { get; set; }

        /// <summary>
        /// The user handle (user.id) that the credential was created with, null for credentials created before this was stored (the handle is then the user guid)
        /// </summary>
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] UserHandle { get; set; }

        /// <summary>
        /// The relying party id that the credential was created for, null if unknown
        /// </summary>
        [DbLength(253)]
        [DbText(DbTextOptions.Ascii)]
        public string RpId { get; set; }

        /// <summary>
        /// The last seen signature counter (0 if the authenticator doesn't use a counter)
        /// </summary>
        // MIGRATION: missing in first version passkey tables: added by EnsureAsync (DbSchemaPolicy.AddMissing: NOT NULL without a default, existing rows get 0 / false, as the old ValidateTable did), not with a default here
        public long SignCount { get; set; }

        /// <summary>
        /// Comma separated list of transports reported by the authenticator (ex: "internal,hybrid"), null if unknown
        /// </summary>
        [DbLength(128)]
        [DbText(DbTextOptions.Ascii)]
        public string Transports { get; set; }

        /// <summary>
        /// True if the credential may be backed up (synced passkey)
        /// </summary>
        // MIGRATION: see SignCount
        public bool BackupEligible { get; set; }

        /// <summary>
        /// True if the credential is backed up (synced passkey)
        /// </summary>
        // MIGRATION: see SignCount
        public bool BackedUp { get; set; }

        /// <summary>
        /// The authenticator attestation guid (identifies the passkey provider), null if unknown
        /// </summary>
        [DbLength(36)]
        [DbText(DbTextOptions.Ascii)]
        public string AaGuid { get; set; }

    }


}
