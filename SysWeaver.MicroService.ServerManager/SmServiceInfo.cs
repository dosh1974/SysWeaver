using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using SysWeaver.Auth;
using SysWeaver.Net;
using SysWeaver.OsServices;

namespace SysWeaver.MicroService
{
    sealed class SmServiceInfo
    {
        public readonly ManagedService Service;
        public readonly FsManagedFolder Syncher;
        public readonly IReadOnlyList<string> Auth;
        public readonly RequestOptions Options;
        public readonly IFileRepo Current;
        public readonly IFileRepo Master;

#pragma warning disable CS0649
        public readonly FileHttpServerModuleFolder Bak;

#pragma warning restore CS0649

        public SmServiceInfo(ManagedService service, FsManagedFolder syncher, ServerManagerParams p, IFileRepo current, IFileRepo master, FileHttpServerModuleFolder bak)
        {
            Service = service;
            Syncher = syncher;
            Auth = Authorization.GetRequiredTokens(service.SyncAuth ?? p.SyncAuth ?? Roles.Debug);
            Options = new RequestOptions(5, 4, 32, WebDefaults.CachedCompression, String.Join(',', Auth));
            Current = current;
            Master = master;
        }

        //public long LastCpu;
        //        public TimeSpan LastTotCpu;
        public volatile ServiceStatus Status;

        public volatile SmProcess Process;

        /// <summary>
        /// The service executable that is used (see ServerManagerService.GetServiceExe), null until detected.
        /// </summary>
        public volatile SmExeState Exe;

        /// <summary>
        /// The cached list of executables in the active folder.
        /// </summary>
        public volatile SmExeCandidates Candidates;

        /// <summary>
        /// Serializes the detection / selection of the executable.
        /// </summary>
        public readonly Object ExeLock = new Object();

        /// <summary>
        /// When a fallback to another executable was last tried (UTC ticks, rate limited).
        /// </summary>
        public long LastExeFallback;

        /// <summary>
        /// The web site of the service, found in its service manifest (see ServerManagerService.Site), null if it has none (or not checked yet).
        /// </summary>
        public volatile SmServiceSite Site;

        /// <summary>
        /// The manifest file and its last write time that <see cref="Site"/> was read from ("" = no manifest), re-read when they change.
        /// </summary>
        public volatile String SiteKey;

        /// <summary>
        /// The version stamp of the cached "icon.svg" of the service (the last write time of the cache file), null if none is cached.
        /// </summary>
        public volatile String IconStamp;

        /// <summary>
        /// The version stamp of the cached "logo.svg" of the service (the last write time of the cache file), null if none is cached.
        /// </summary>
        public volatile String LogoStamp;

        /// <summary>
        /// When the icon and logo were last fetched (UTC ticks), 0 = never.
        /// </summary>
        public long BrandChecked;

        /// <summary>
        /// True if the last fetch of the icon and logo got an answer from the service (it was online).
        /// </summary>
        public volatile bool BrandOk;

        /// <summary>
        /// Non zero while the icon and logo are being fetched.
        /// </summary>
        public int BrandBusy;
        //public readonly BucketValueHistory<SmServiceData> History = new (TimeSpan.FromMinutes(15), TimeSpan.FromHours(24), SmServiceData.Add);
        //public readonly BucketValueHistory<SmServiceData> HistoryShort = new(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(3), SmServiceData.Add);
    }

    /// <summary>
    /// The web site (end point) of a managed service, the best of the prefixes its service manifest listens on.
    /// </summary>
    sealed class SmServiceSite
    {
        /// <summary>
        /// The address to show (ex: "https://www.example.com/"), the host is <see cref="WildcardHost"/> when the service listens on any host name
        /// (it is replaced with the host name the user browsed the server manager with).
        /// </summary>
        public String Address;

        /// <summary>
        /// The base url to download the icon and logo from (ends with '/').
        /// </summary>
        public String FetchUrl;

        /// <summary>
        /// An optional base url to try when <see cref="FetchUrl"/> doesn't answer (the same port on localhost), null if none.
        /// </summary>
        public String FallbackUrl;

        /// <summary>
        /// The host of <see cref="Address"/> when the service listens on any host name.
        /// </summary>
        public const String WildcardHost = "*";

        /// <summary>
        /// Get the address to show to a user.
        /// </summary>
        /// <param name="requestHost">The host name that the user browsed the server manager with (replaces a wildcard host), null for "localhost"</param>
        /// <returns>The address</returns>
        public String GetAddress(String requestHost)
        {
            var a = Address;
            const String w = "://" + WildcardHost;
            var i = a.IndexOf(w, StringComparison.Ordinal);
            if (i < 0)
                return a;
            return String.Concat(a.AsSpan(0, i + 3), String.IsNullOrEmpty(requestHost) ? "localhost" : requestHost, a.AsSpan(i + w.Length));
        }
    }

    /// <summary>
    /// The executable that is used for a service.
    /// </summary>
    sealed class SmExeState
    {
        /// <summary>
        /// The full path of the executable, null if none was found.
        /// </summary>
        public String FullName;

        /// <summary>
        /// True if selected by a user.
        /// </summary>
        public bool Manual;

        /// <summary>
        /// When it was resolved (a missing executable is re-detected after a while, not on every status poll).
        /// </summary>
        public DateTime Resolved;
    }

    /// <summary>
    /// The executables found in a folder (cached, the folder is re-scanned when it's last write time changes or after a while).
    /// </summary>
    sealed class SmExeCandidates
    {
        public String Folder;
        public DateTime FolderTime;
        public DateTime Scanned;
        public IReadOnlyList<ExecutableFile> Files;
    }

    sealed class SmServiceData
    {

        public static SmServiceData Add(SmServiceData a, SmServiceData b)
        {
            return new SmServiceData
            {
                MemUsage = a.MemUsage + b.MemUsage,
                CpuUsage = a.CpuUsage + b.CpuUsage,
            };
        }

        public long MemUsage;
        public double CpuUsage;
    }
/*
    sealed class SmServiceMetrics
    {
        public readonly DateTime Time = DateTime.UtcNow;
        public ServiceStatus Status;
        public long ProcessHandle;
        public long MemUsage;
        public TimeSpan TotalProcessorTime;
        public double CpuUsage;


    }
*/
}
