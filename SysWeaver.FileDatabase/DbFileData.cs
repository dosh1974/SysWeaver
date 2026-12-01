using System;
using SysWeaver.Db;

namespace SysWeaver.FileDatabase
{
    /// <summary>
    /// The base class of a file row in a <see cref="FileDatabase{T}"/>, derive from it to add meta data columns
    /// </summary>
    //  No [DbTable] here (it is inherited: every derived type would get the same name): the table is the default table of the derived
    //  type (its class name, as before), created by FileDatabase.Init (EnsureAsync)
    public abstract class DbFileData
    {
        /// <summary>
        /// The maximum length of the full path, longer file names are ignored
        /// </summary>
        public const int MaxNameLen = 768;
        /// <summary>
        /// The maximum length of the extension (without the '.'), files with longer extensions are ignored
        /// </summary>
        public const int MaxExtLen = 16;

        /// <summary>
        /// The full path of the file (the primary key)
        /// </summary>
        [DbKey]
        [DbNotNull]
        [DbLength(MaxNameLen)]
        public String FullPath { get; set; }

        /// <summary>
        /// The file extension in lower case, without the '.' (empty if none)
        /// </summary>
        [DbIndex]
        [DbNotNull]
        [DbLength(MaxExtLen)]
        public String Ext { get; set; }

        /// <summary>
        /// When the file was last modified as an UTC tick
        /// </summary>
        [DbIndex]
        public long LastModified { get; set; }

        /// <summary>
        /// Size of the file in bytes
        /// </summary>
        [DbIndex]
        public long Size { get; set; }

        /// <summary>
        /// Time when this file was added to (updated in) the db
        /// </summary>
        [DbIndex]
        public long Changed { get; set; }
    }


}
