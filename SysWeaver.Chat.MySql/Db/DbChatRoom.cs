using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Db;

namespace SysWeaver.Chat.MySql
{

    [DbTable("Rooms")]
    [DbPartitionByKey(nameof(Id))]   // MIGRATION: was [PartitionByKey(nameof(Id))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    class DbChatRoom
    {
        /// <summary>
        /// Unqiue chat id
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }

        /// <summary>
        /// Name of the room
        /// </summary>
        [DbText(DbTextOptions.Ascii)]
        [DbNotNull]
        [DbIndex]
        [DbLength(64)]
        public String Name { get; set; }

        /// <summary>
        /// When the room was created
        /// </summary>
        [DbIndex]
        [DbDefaultValue("1974-11-18")] // MIGRATION: old [Default("1974-11-18")], check the adopted default (old DATETIME default '1974-11-18 00:00:00')
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Created { get; set; }

        /// <summary>
        /// When the room was used
        /// </summary>
        [DbIndex]
        [DbDefaultValue("1974-11-18")] // MIGRATION: old [Default("1974-11-18")], check the adopted default (old DATETIME default '1974-11-18 00:00:00')
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Used { get; set; }


    }


}
