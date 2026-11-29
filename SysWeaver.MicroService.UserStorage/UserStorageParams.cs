using System;
using SysWeaver.Compression;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// Parameters for the <see cref="UserStorageService"/>
    /// </summary>
    public sealed class UserStorageParams
    {

        /// <summary>
        /// The base url (relative to the site root) that stored files and links are served below, default = null = "storage" ("" serves them at the root)
        /// </summary>
        public String BaseUrl;

        /// <summary>
        /// The storage folders, files are spread over them (the index of the folder is part of the url, so don't remove or reorder folders that hold data).
        /// Can use path variables, ex: "$(CommonApplicationData)".
        /// Null or empty uses a "UserStorage" sub folder in each of the application data folders (shared by all OS users).
        /// </summary>
        public String[] Folders;

        /// <summary>
        /// The compression method to use, default is "br" (can be null to disable compression, can be useful for small data or incompressible data)
        /// </summary>
        public String Comp = "br";

        /// <summary>
        /// The compression level to use (default is balanced)
        /// </summary>
        public CompEncoderLevels Level = CompEncoderLevels.Balanced;

        /// <summary>
        /// Default data retention plan (days to keep per scope after the last access and the disc quota), null uses the <see cref="UserStorageDataRetention"/> defaults.
        /// An <see cref="IUserStoragePerUserHandler"/> service can return another plan per user.
        /// </summary>
        public UserStorageDataRetention Retention;

        /// <summary>
        /// The serializer to use for links, default is "json"
        /// </summary>
        public String Ser = "json";

        /// <summary>
        /// Use this to enable uploading of public files.
        /// null = disabled uploading of public files (the default).
        /// </summary>
        public UserStorageUpload UploadPublic;

        /// <summary>
        /// Use this to enable uploading of protected files.
        /// null = disabled uploading of protected files (default is enabled with default settings).
        /// </summary>
        public UserStorageUpload UploadProtected = new UserStorageUpload();

        /// <summary>
        /// Use this to enable uploading of private files.
        /// null = disabled uploading of private files (the default).
        /// </summary>
        public UserStorageUpload UploadPrivate;

        /// <summary>
        /// The maximum number of files in one "Download as .zip" of the file browser (<see cref="UserStorageService.PrepareZipDownload"/>), default is 500 (minimum 1)
        /// </summary>
        public int ZipMaxFiles = 500;

        /// <summary>
        /// The maximum total size in MB of the files in one "Download as .zip" (counted as the files are read, uncompressed), default is 256 (minimum 1)
        /// </summary>
        public int ZipMaxMb = 256;

        /// <summary>
        /// The maximum number of zip downloads that one user may have streaming at the same time (on top of the service wide limit of 4), default is 2 (minimum 1).
        /// A further "Download as .zip" is refused with 503 until one of them ends.
        /// </summary>
        public int ZipMaxPerUser = 2;

        /// <summary>
        /// A zip download that the client doesn't read for this many seconds (the writer stays paused) is aborted and its slots are freed, default is 60 (minimum 1)
        /// </summary>
        public int ZipStallSeconds = 60;

        /// <summary>
        /// The maximum number of links a user may have when creating one with <see cref="UserStorageService.CreateStoredLink"/> (the file browser), default is 1000 (minimum 1).
        /// All links of the user are counted (read from disc), when the limit is reached the user has to delete a link first (409).
        /// Links that features create (<see cref="UserStorageService.StorePrivateLink"/> / <see cref="UserStorageService.StorePublicLink"/>, ex: chat, chart and table exporters) are not capped,
        /// they are bounded by the quota and the retention instead.
        /// </summary>
        public int MaxLinksPerUser = 1000;
    }

}
