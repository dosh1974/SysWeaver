using System;
using System.Collections.Generic;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// The details of one managed service: state, process, files, config files and versions (polled by the service page)
    /// </summary>
    public sealed class SmServiceDetail : SmServiceBrief
    {
        /// <summary>
        /// The process id 
        /// </summary>
        public long ProcId;
        
        /// <summary>
        /// The total CPU time spent bny the service since it started
        /// </summary>
        public TimeSpan TotalProcessorTime;

        /// <summary>
        /// The memory use of the service in percent of the memory in use on the computer (total - free), as in the memory chart (GetServiceMemChart).
        /// 0 if the memory of the computer isn't known yet
        /// </summary>
        public double MemUsagePercent;

        /// <summary>
        /// Name of the executable
        /// </summary>
        public String ExeName;

        /// <summary>
        /// True if the executable was selected by a user, false if it was detected automatically
        /// </summary>
        public bool ExeManual;

        /// <summary>
        /// The executables found in the active folder (the candidates for the service executable), best guess first
        /// </summary>
        public SmExecutable[] Executables;

        /// <summary>
        /// Information about the log (if log is at default location)
        /// </summary>
        public SmFileInfo Log;

        /// <summary>
        /// Configuration files that are active
        /// </summary>
        public SmFileInfo[] Configs;

        /// <summary>
        /// Master configuration files
        /// </summary>
        public SmFileInfo[] MasterConfigs;

        /// <summary>
        /// Information about available versions
        /// </summary>
        public SmVersionBrief[] Versions;

        /// <summary>
        /// The folder that contains the actual files
        /// </summary>
        public String CurrentFolder;

        /// <summary>
        /// If true, this the service manager service
        /// </summary>
        public bool IsSm;

        /// <summary>
        /// The logo of the service (its "logo.svg", cached by the server manager so it is shown while the service is offline), null if it has none
        /// </summary>
        public String Logo;

        public SmServiceDetail()
        {
        }

        internal SmServiceDetail(SmServiceInfo info, IReadOnlyList<FolderSyncService.ManagedFolderData> data, String requestHost, String exeName, SmFileInfo log, SmFileInfo[] configs, SmFileInfo[] masterConfigs, SmExecutable[] executables = null, bool exeManual = false) : base(info, data, requestHost)
        {
            Executables = executables;
            Logo = ServerManagerService.GetLogoUrl(info);
            ExeManual = exeManual;
            var p = info.Process;
            var m = p?.Metrics;
            var pid = p?.Id ?? 0;
            ProcId = pid;
            IsSm = pid == EnvInfo.ProcessId;
            TotalProcessorTime = m?.TotalCpuTime ?? TimeSpan.Zero;
            ExeName = exeName;
            Log = log;
            Configs = configs;
            MasterConfigs = masterConfigs;
            Versions = data.Convert(x => new SmVersionBrief(x));
            CurrentFolder = info.Syncher.DiscFolder;
            Array.Sort(Versions);

        }

    }
}
