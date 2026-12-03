using System;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// A user
    /// </summary>
    [DbTable("Users")]
    public sealed class DbUser
    {
        /// <summary>
        /// Unqiue user id
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }

        /// <summary>
        /// When the user was created
        /// </summary>
        // MIGRATION: default(DateTime) is rejected on write now (old: stored 0001-01-01); set by CreateUser / TryAddUser
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Created { get; set; }


        /// <summary>
        /// Icon, this only works if the UserManasger instance is the default "UM"
        /// </summary>
        [DbIgnore]
        [TableDataUserIcon]
        public String Icon => UserManagerService.MakeGuid(Id, "UM").ToHex();


        /// <summary>
        /// The user name (not stored in plain text: protected in <see cref="NameKey"/> and <see cref="NameEnc"/>, filled when the row is read by the user manager)
        /// </summary>
        [DbIgnore]
        public string UserName { get; set; }

        /// <summary>
        /// The domain that the user belongs to (the meaning may be application specific)
        /// </summary>
        [DbIndex]
        [DbLength(AuhorizationLimits.MaxDomainName)]
        public string Domain { get; set; }

        /// <summary>
        /// The language preference for the user
        /// </summary>
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(8)]
        public string Language { get; set; }


        /// <summary>
        /// Nick name (not stored in plain text: protected in <see cref="NickEnc"/>, filled when the row is read by the user manager)
        /// </summary>
        [DbIgnore]
        public string NickName { get; set; }

        /// <summary>
        /// The random value of the row, used to encrypt the user name and nick name (replaced on every change), see <see cref="SysWeaver.Security.DataProtection"/>
        /// </summary>
        [TableDataIgnore]
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Rnd { get; set; }

        /// <summary>
        /// The lookup hash of the normalized (trimmed, lower case) user name as lower case hex (unique, used to find a user by name)
        /// </summary>
        [TableDataIgnore]
        [DbUnique]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(64)]
        public string NameKey { get; set; }

        /// <summary>
        /// The encrypted user name (original casing)
        /// </summary>
        [TableDataIgnore]
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] NameEnc { get; set; }

        /// <summary>
        /// The encrypted nick name, null if none
        /// </summary>
        [TableDataIgnore]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] NickEnc { get; set; }
    }

}
