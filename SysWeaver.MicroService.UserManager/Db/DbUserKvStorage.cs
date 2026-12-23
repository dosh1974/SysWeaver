using SysWeaver.Auth;
using SysWeaver.Db;


namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// A value of a user in the key value storage of the user manager (<see cref="IUserKeyValueStore"/>)
    /// </summary>
    [DbTable("UserKvStorage")]
    [DbPartitionByKey(nameof(UserGuid))]
    public sealed class DbUserKvStorage
    {
        /// <summary>
        /// The guid of the user that owns the value
        /// </summary>
        [DbKey]
        [DbIndex]
        [DbLength(AuhorizationLimits.MaxGuidLength)]
        [DbNotNull]
        [DbText(DbTextOptions.Ascii)]
        public string UserGuid { get; set; }

        /// <summary>
        /// The most chars of a <see cref="Key"/>
        /// </summary>
        public const int MaxKeyLength = 128;

        /// <summary>
        /// The key of the value (case sensitive)
        /// </summary>
        [DbKey]
        [DbLength(MaxKeyLength)]
        [DbNotNull]
        public string Key { get; set; }

        /// <summary>
        /// The value as json. Stored as a binary blob: the UTF-8 text is compressed (zstd, unless that makes it larger), then encrypted with the data protection secret
        /// (see <see cref="DbProtectAttribute"/>)
        /// </summary>
        [DbBlob]
        [DbSensitive]
        [DbProtect]
        public string Value { get; set; }

    }


}
