using System;
using SysWeaver.Auth;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{

    /// <summary>
    /// A row in the AuditApiCalls table: one audited API call, its state, input, output, user, session and client
    /// </summary>
    [TableDataPrimaryKey(nameof(Api))] // Additional primary key (only used in Charts)
    [DbTable("AuditApiCalls")]
    [DbPartitionByKey(nameof(Id))]   // MIGRATION: was [PartitionByKey(nameof(Id))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    sealed class DbAuditApiCall
    {
        /// <summary>
        /// Unique id, one for each API call
        /// </summary>
        [DbKey]
        public long Id { get; set; }

        /// <summary>
        /// Name of the API
        /// </summary>
        [DbNotNull]
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(128)]
        [TableDataUrl("{0}", "*api.html?q={0}")]
        public string Api { get; set; }


        /// <summary>
        /// Api Group
        /// </summary>
        [DbNotNull]
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(32)]
        public string Group { get; set; }


        /// <summary>
        /// State, 0 = In progress, 1 = Completed, 2 = Exception
        /// </summary>
        [DbIndex]
        [DbType(DbTypeKind.Int8)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public byte State { get; set; }

        /// <summary>
        /// Time when the execution began
        /// </summary>
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Begin { get; set; }

        /// <summary>
        /// Time when the execution completed
        /// </summary>
        // MIGRATION: a new call (InsertAsync in WriteData) has End = default(DateTime): the old layer stored 0001-01-01, the new one throws
        // DbValidationException (DateTime not set) on typed writes, so that insert is raw SQL (MySqlApiAuditService.InsertCall), storing 0001-01-01 as before
        [DbIndex]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime End { get; set; }

        /// <summary>
        /// The (capped) input data as json, null if the API is a void method
        /// </summary>
        [DbLength(768)]
        [DbIndex]
        [TableDataJson]
        public string Input { get; set; }


        /// <summary>
        /// The (capped) output data as json, null if the API is a void method, the plain text Exception message if State equals 2
        /// </summary>
        [DbLength(768)]
        [DbIndex]
        [TableDataJson]
        public string Output { get; set; }

        /// <summary>
        /// User icon
        /// </summary>
        [TableDataUserIcon]
        [DbIgnore]
        public String Icon => UserGuid.ToHex();

        /// <summary>
        /// The name of the user that performed this action (can be null if the API was called without any user logged in)
        /// </summary>
        [DbLength(AuhorizationLimits.MaxUserNameLength)]
        [DbIndex]
        public string UserName { get; set; }


        /// <summary>
        /// The guid of the user that performed this action (can be null if the API was called without any user logged in)
        /// </summary>
        [DbLength(AuhorizationLimits.MaxGuidLength)]
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        public string UserGuid { get; set; }

        /// <summary>
        /// The session that invoked this API: the session id (<see cref="SysWeaver.Net.HttpSession.TokenHash"/>, 32 chars), rows written by older versions hold a session token (shown redacted)
        /// </summary>
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(32)]
        [TableDataUrl("{0}", "*table.html?q=../Api/debug/ActiveSessions&f={\"Invert\":false,\"CaseSensitive\":false,\"Op\":6,\"Value\":\"{0}\",\"ColName\":\"TokenHash\",\"ColumnIndex\":0}", "Click to show the session if it is still active (or recently ended)")]
        public String Session { get; set; }

        /// <summary>
        /// The client used for the API call
        /// </summary>
        [DbIndex]
        [TableDataUrl("{0}", "*table.html?q=../Api/Audit/ClientTable&n=Client %23{0}&p={0}", "Click to show the first API call")]
        public long ClientId { get; set; }




    }
}
