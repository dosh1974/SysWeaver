using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// The phone number of a user.
    /// The number isn't stored in plain text: <see cref="Key"/> is the lookup hash of the normalized number and
    /// <see cref="Enc"/> the encrypted number (see <see cref="SysWeaver.Security.DataProtection"/>).
    /// </summary>
    [DbTable("PhoneNumbers")]
    [DbPartitionByKey(nameof(Key))]   // MIGRATION: was [PartitionByKey(nameof(Key))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbPhoneNumber : IDbProtectedValue
    {
        /// <summary>
        /// The lookup hash of the normalized phone number, lower case hex (unique)
        /// </summary>
        [DbKey]
        [DbLength(64)]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        public string Key { get; set; }

        /// <summary>
        /// The id of the user that has the phone number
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
        /// The encrypted phone number
        /// </summary>
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Enc { get; set; }

        /// <summary>
        /// The phone number (normalized, prefix and number separated by a space; not stored, filled when the row is read by the user manager)
        /// </summary>
        [DbIgnore]
        [SysWeaver.Data.TableDataPhone]
        public string Phone { get; set; }

        String IDbProtectedValue.Value { get => Phone; set => Phone = value; }
    }
}
