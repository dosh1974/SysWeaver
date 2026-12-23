using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{

    /// <summary>
    /// A pending action (a link or code that was sent to a user), the table is cleaned of expired actions at start
    /// </summary>
    [DbTable("Actions")]
    [DbPartitionByKey(nameof(Token))]   // MIGRATION: was [PartitionByKey(nameof(Token))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbAction
    {
        /// <summary>
        /// The stored key of the action token (the key): a keyed hash of the token, never the token itself (see UserManagerService.ActionKey),
        /// so a copy of the database has no working links
        /// </summary>
        [DbKey]
        [DbLength(48)]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        public string Token { get; set; }

        /// <summary>
        /// The type of action (one of the constants of this class)
        /// </summary>
        [DbLength(8)]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        public string Type { get; set; }

        /// <summary>
        /// When the action expires (UTC)
        /// </summary>
        // MIGRATION: default(DateTime) is rejected on write now (old: stored 0001-01-01); set by every AddAction caller
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Expiration { get; set; }

        /// <summary>
        /// The data of the action (depends on <see cref="Type"/>), encrypted and bound to <see cref="Token"/> and <see cref="Type"/> (see UserManagerService.ProtectActionData)
        /// </summary>
        [DbNotNull]
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte[] Data { get; set; }



        /// <summary>
        /// Action type: reset the password
        /// </summary>
        public const string ResetPassword = "RstPwd";

        /// <summary>
        /// Action type: delete the user
        /// </summary>
        public const string DeleteUser = "DelUsr";

        /// <summary>
        /// Action type: add a password
        /// </summary>
        public const string AddPassword = "AddPwd";

        /// <summary>
        /// Action type: create a user
        /// </summary>
        public const string CreateUser = "NewUsr";

        /// <summary>
        /// Action type: delete the password
        /// </summary>
        public const string DeletePassword = "DelPwd";


        /// <summary>
        /// Action type: add an e-mail address
        /// </summary>
        public const string AddEmail = "AddEmail";

        /// <summary>
        /// Action type: add a phone number
        /// </summary>
        public const string AddPhone = "AddPhone";
        /// <summary>Undo an e-mail address change (the link in the notice to the old address)</summary>
        public const string UndoEmail = "UndoMail";
    }


}
