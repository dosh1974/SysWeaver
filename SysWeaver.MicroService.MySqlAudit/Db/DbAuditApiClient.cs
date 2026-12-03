using System;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{

    /// <summary>
    /// A row in the AuditApiClients table: one client (ip address, device id, user agent, language and time zone), with the number of audited calls it made and the first and last of them
    /// </summary>
    [TableDataPrimaryKey(nameof(Ip), nameof(DeviceId))] // Additional primary key (only used in Charts)
    [DbTable("AuditApiClients")]
    [DbPartitionByKey(nameof(Id))]   // MIGRATION: was [PartitionByKey(nameof(Id))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    sealed class DbAuditApiClient
    {
        /// <summary>
        /// Unique id of the client (referenced by the ClientId of the API calls)
        /// </summary>
        [DbKey]
        [DbAutoIncrement]
        public long Id { get; set; }

        /// <summary>
        /// Ip address of the client
        /// </summary>
        [DbIndex]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(40)]
        [TableDataIp]
        public string Ip { get; set; }

        /// <summary>
        /// Country flag associated with the language
        /// </summary>
        [TableDataIsoLanguageImage]
        [DbIgnore]
        [TableDataHide]
        public string Country => Language;


        /// <summary>
        /// Language code of the client
        /// </summary>
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(8)]
        [TableDataIsoLanguage]
        public string Language { get; set; }

        /// <summary>
        /// Time zone used by the client
        /// </summary>
        [DbIndex]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(32)]
        [TableDataGoogleSearch("{0}", "Information about \"{0}\" time zone")]
        public string TimeZone { get; set; }


        /// <summary>
        /// The device Id
        /// </summary>
        [DbIndex]
        [DbLength(40)]
        [DbText(DbTextOptions.Ascii)]
        [DbNotNull]
        public string DeviceId { get; set; }


        /// <summary>
        /// Number of times an API was called
        /// </summary>
        [DbIndex]
        [DbMerge(DbMergeOp.Add, IgnoreDefault = false)]
        public long Count { get; set; }

        /// <summary>
        /// Id of the last API call made
        /// </summary>
        //  Old [UpdateAggregate(Set)]: the default merge (no attribute)
        [TableDataUrl("{0}", "*table.html?q=../Api/Audit/ApiCallTable&p={1}&n=Api Calls for client %23{1}&s={\"RequestParams\":{\"Order\":[\"-" + nameof(DbAuditApiCall.Id) + "\"]}}", "Click to show the last API calls made by this client")]
        public long LastId { get; set; }

        /// <summary>
        /// Not stored: the client id as the next value ({1}) of the <see cref="LastId"/> link
        /// </summary>
        [TableDataHide]
        [DbIgnore]
        public long Id3 => Id;

        /// <summary>
        /// Last used an API time stamp
        /// </summary>
        [DbIndex]
        [DbMerge(DbMergeOp.Max, IgnoreDefault = false)]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime Last { get; set; }


        /// <summary>
        /// Id of the first API call made
        /// </summary>
        //  Old [UpdateAggregate(None)]: the same as Set in the old upsert, the default merge (no attribute)
        [TableDataUrl("{0}", "*table.html?q=../Api/Audit/ApiCallTable&p={1}&n=Api Calls for client %23{1}&s={\"RequestParams\":{\"Order\":[\"" + nameof(DbAuditApiCall.Id) + "\"]}}", "Click to show the first API calls made by this client")]
        public long FirstId { get; set; }


        /// <summary>
        /// Not stored: the client id as the next value ({1}) of the <see cref="FirstId"/> link
        /// </summary>
        [TableDataHide]
        [DbIgnore]
        public long Id2 => Id;



        /// <summary>
        /// First used an API time stamp
        /// </summary>
        [DbIndex]
        [DbMerge(DbMergeOp.Min, IgnoreDefault = false)]
        [DbPrecision(0)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public DateTime First { get; set; }


        /// <summary>
        /// User agent string
        /// </summary>
        [DbLength(4096)]
        [DbNotNull]
        [TableDataUserAgent]
        public string UserAgent { get; set; }




    }
}
