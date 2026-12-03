using System;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// The e-mail address of a user.
    /// The address isn't stored in plain text: <see cref="Key"/> is the lookup hash of the normalized (trimmed, lower case) address and
    /// <see cref="IDbProtectedValue.Enc"/> the encrypted address (see <see cref="SysWeaver.Security.DataProtection"/>).
    /// </summary>
    [DbTable("Emails")]
    [DbPartitionByKey(nameof(Key))]   // MIGRATION: was [PartitionByKey(nameof(Key))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbEmailAddress : IDbProtectedValue
    {
        /// <summary>
        /// The lookup hash of the normalized e-mail address, lower case hex (unique)
        /// </summary>
        [DbKey]
        [DbLength(64)]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        public string Key { get; set; }

        /// <summary>
        /// The id of the user that has the address
        /// </summary>
        [DbIndex]
        public long UserId { get; set; }

        /// <summary>
        /// The random value of the row (replaced on every change)
        /// </summary>
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Rnd { get; set; }

        /// <summary>
        /// The encrypted e-mail address (original casing)
        /// </summary>
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Enc { get; set; }

        /// <summary>
        /// The e-mail address (not stored, filled when the row is read by the user manager)
        /// </summary>
        [DbIgnore]
        public string Email { get; set; }

        String IDbProtectedValue.Value { get => Email; set => Email = value; }
    }
}
