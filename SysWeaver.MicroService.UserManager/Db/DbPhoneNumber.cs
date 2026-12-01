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
        [DbBinary(Compressor = null)]
        public byte[] Rnd { get; set; }

        /// <summary>
        /// The encrypted phone number
        /// </summary>
        [DbNotNull]
        [DbBinary(Compressor = null)]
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
