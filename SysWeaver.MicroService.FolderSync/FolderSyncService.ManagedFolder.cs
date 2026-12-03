using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SysWeaver.Auth;
using SysWeaver.Net;

namespace SysWeaver.MicroService
{


    public partial class FolderSyncService
    {
        internal sealed class ManagedFolder
        {


            public FsManagedFolder.ActivationHandler OnActivateAsync;
            public FsManagedFolder.ActivationHandler OnDeactivateAsync;
            public FsManagedFolder.ActivationHandler OnNewFolderAsync;
            public FsManagedFolder.SwapHandler OnSwapAsync;

            public readonly String LockName;
            public readonly String Name;
            public readonly String DestPath;
            public readonly IReadOnlyList<String> Auth;
            public TimeSpan RemoveAfter;
            public readonly FileHttpServerModuleFolder ModFolder;

            /// <summary>
            /// If true, folder versions are compressed.
            /// Activating (swapping) is slower but disc usage is reduced a lot (especially for many versions).
            /// </summary>
            public readonly bool Compress;

            public readonly FsSharedFolder PullFolder;

            public ManagedFolder(string name, string path, string auth, TimeSpan removeAfter, FsManagedFolder fs, FsSharedFolder pullFolder)
            {
                PullFolder = pullFolder;
                Name = name;
                var tp = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                DestPath = tp + Path.DirectorySeparatorChar;
                Auth = Authorization.GetRequiredTokens(auth);
                RemoveAfter = removeAfter;
                LockName = "FolderSync_" + Encoding.UTF8.GetBytes(name.FastToLower()).ToHex();
                ModFolder = new FileHttpServerModuleFolder
                {
                    AssumePreCompressed = true,
                    Auth = Roles.AdminOps,
                    ClientCacheDuration = 5,
                    RequestCacheDuration = 4,
                    WebFolder = String.Concat("FolderSync/", nameof(FolderSyncParams.ManagedFolders), '/', name),
                    DiscFolder = tp,
                };
                OnActivateAsync = fs.OnActivateAsync;
                OnDeactivateAsync = fs.OnDeactivateAsync;
                OnNewFolderAsync = fs.OnNewFolderAsync;
                OnSwapAsync = fs.OnSwapAsync;
                Compress = fs.Compress;
            }

        }
    }

}
