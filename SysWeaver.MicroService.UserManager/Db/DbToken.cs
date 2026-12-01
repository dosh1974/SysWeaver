using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// A security token that is given to a user
    /// </summary>
    [DbTable("Tokens")]
    [DbPartitionByKey(nameof(Token))]   // MIGRATION: was [PartitionByKey(nameof(Token))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbToken
    {
        /// <summary>
        /// The id of the user that has the token
        /// </summary>
        [DbIndex]
        public long UserId { get; set; }

        /// <summary>
        /// The security token
        /// </summary>
        [DbKey]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(48)]
        public string Token { get; set; }

    }


}
