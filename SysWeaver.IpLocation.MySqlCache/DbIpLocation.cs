using System;
using System.Globalization;
using SysWeaver.Data;
using SysWeaver.Db;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.IpLocation.Caches
{
    /// <summary>
    /// A cached ip location (a row in the database)
    /// </summary>
    [DbTable("IpLocations")]
    [DbPartitionByKey(nameof(Ip))]   // MIGRATION: was [PartitionByKey(nameof(Ip))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbIpLocation
    {
        /// <summary>
        /// Geo located IP address
        /// </summary>
        [DbKey]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        [DbLength(40)]
        [TableDataIp]
        public String Ip { get; set; }

        /// <summary>
        /// When it was added to the cache
        /// </summary>
        [DbIndex]
        public DateTime Added { get; set; }

        /// <summary>
        /// The max length of <see cref="Data"/> (a longer location is not cached)
        /// </summary>
        public const int MaxDataLength = 16384;

        /// <summary>
        /// The location as json, null if no location was found for the ip address
        /// </summary>
        [DbLength(MaxDataLength)]
        [TableDataOrder(100)]
        [TableDataJson]
        public String Data { get; set; }

        /// <summary>
        /// The position as "latitude,longitude" (used to show a map image)
        /// </summary>
        [TableDataGoogleMapsPlaceImage]
        [DbIgnore]
        public String Map
        {
            get
            {
                var l = Loc;
                if (l == null)
                    return null;
                return String.Create(CultureInfo.InvariantCulture, $"{l.Latitude},{l.Longitude}");
            }
        }

        /// <summary>
        /// The ISO country code (shown as a flag)
        /// </summary>
        [DbIgnore]
        [TableDataIsoCountry]
        public String Flag => Loc?.IsoCountry;

        /// <summary>
        /// Address
        /// </summary>
        [DbIgnore]
        [TableDataText(60)]
        public String Address => Loc?.Address;


        /// <summary>
        /// City
        /// </summary>
        [DbIgnore]
        [TableDataText(60)]
        public String City => Loc?.City;


        /// <summary>
        /// What Autonomous System provided this information
        /// </summary>
        [DbIgnore]
        public String AS => Loc?.AutonomousSystem;

        /// <summary>
        /// What source provided this information
        /// </summary>
        [DbIgnore]
        public String Source => Loc?.Source;


        Location Loc
        {
            get
            {
                var l = _Loc;
                if (l != null)
                    return l;
                var d = Data;
                if (d == null)
                    return null;
                l = SerManager.GetText("json").FromString<Location>(d);
                _Loc = l;
                return l;
            }
        }

        Location _Loc;

    }
}
