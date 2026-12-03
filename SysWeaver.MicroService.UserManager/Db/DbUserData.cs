using System;
using SysWeaver.Auth;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{

    /// <summary>
    /// Base class for the (key, value) data that is stored per user
    /// </summary>
    /// <remarks>The composite key (UserGuid, DataKey) is declared in this class only: the old order (declaration order) is kept by the explicit key orders</remarks>
    public class DbUserDataBase
    {
        /// <summary>
        /// The guid of the user that owns this data
        /// </summary>
        [DbText(DbTextOptions.Ascii)]
        [DbLength(AuhorizationLimits.MaxGuidLength)]
        [DbKey(0)]
        [DbIndex]
        public String UserGuid { get; set; }

        /// <summary>
        /// The name of the data key
        /// </summary>
        [DbText(DbTextOptions.Ascii)]
        [DbLength(UserManagerTools.MaxDataKeyLength)]
        [DbKey(1)]
        [DbIndex]
        public String DataKey { get; set; }

    }


    /// <summary>
    /// Binary user data (serialized and compressed)
    /// </summary>
    [DbTable("UserDataT")]
    [DbPartitionByKey(nameof(UserGuid))]   // MIGRATION: was [PartitionByKey(nameof(UserGuid))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbUserData : DbUserDataBase
    {
        /// <summary>
        /// The data, serialized and compressed
        /// </summary>
        [DbBinary]   // stored with a DbBinaryHeader (zstd when smaller); values without one (other code) get it on the first ensure
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public Byte[] Data { get; set; }

    }


    /// <summary>
    /// String user data (searchable)
    /// </summary>
    [DbTable("UserDataString")]
    [DbPartitionByKey(nameof(UserGuid))]   // MIGRATION: was [PartitionByKey(nameof(UserGuid))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbUserDataString : DbUserDataBase
    {
        /// <summary>
        /// The string data (at most <see cref="UserManagerTools.MaxDataStringLength"/> characters)
        /// </summary>
        [DbLength(UserManagerTools.MaxDataStringLength)]
        [DbIndex]
        public String Data { get; set; }

    }

}
