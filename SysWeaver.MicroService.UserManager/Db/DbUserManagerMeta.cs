using System;
using SysWeaver.Db;

namespace SysWeaver.MicroService.Db
{
    /// <summary>
    /// Name / value pairs about the user database itself (ex: the fingerprint of the data protection secret used for the protected values).
    /// </summary>
    [DbTable("UserManagerMeta")]
    public sealed class DbUserManagerMeta
    {
        /// <summary>
        /// The name of the value
        /// </summary>
        [DbKey]
        [DbLength(64)]
        [DbText(DbTextOptions.Ascii)]
        [DbNotNull]
        public string Name { get; set; }

        /// <summary>
        /// The value
        /// </summary>
        [DbLength(256)]
        public string Value { get; set; }
    }
}
