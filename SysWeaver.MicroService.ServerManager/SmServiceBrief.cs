using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SysWeaver.Data;
using SysWeaver.OsServices;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// A row of the managed services table: one managed service and its state
    /// </summary>
    [TableDataPrimaryKey(nameof(Name))]
    [TableDataCard("+service@ServerManager/cards")]
    public class SmServiceBrief
    {
        /// <summary>
        /// The icon of the service (its "icon.svg", cached by the server manager so it's shown while the service is offline), null if it has none
        /// </summary>
        [TableDataNoTitle]
        [TableDataImg("{0}", "", "Icon", 24, 24)]
        public String Icon;

        /// <summary>
        /// Name of the repo, use this when synchronizing a local folder.
        /// </summary>
        //[TableDataUrl("{0}", "*../FolderSync/Folders/{0}/explore", "Click to explore \"{3}\".")]
        [TableDataUrl("{0}", "*../ServerManager/serviceInfo.html?p={0}", "Click to view service details \"{3}\".")]
        public String Name;

        /// <summary>
        /// Status of the service
        /// </summary>
        public String Status;

        /// <summary>
        /// The web address of the service (the best end point its http server listens on, read from its service manifest "*.Services.json"), null if it has none
        /// </summary>
        [TableDataUrl("{0}", "+{0}", "Open \"{0}\" in a new tab.")]
        public String Address;

        /// <summary>
        /// Amount of RAM used
        /// </summary>
        [TableDataByteSize]
        public long MemUsage;

        /// <summary>
        /// The current CPU usage
        /// </summary>
        [TableDataNumber(-2, "{0} %")]
        public double CpuUsage;

        /// <summary>
        /// Number of versions that this service have
        /// </summary>
        public int VersionCount;

        /// <summary>
        /// The time when the current version was uploaded
        /// </summary>
        public DateTime Uploaded;

        /// <summary>
        /// The user that uploaded the current version
        /// </summary>
        public String User;

        /// <summary>
        /// The name of the source machine that the current version originated from
        /// </summary>
        public String Machine;

        /// <summary>
        /// Optional comment supplied when uploading the current version
        /// </summary>
        [TableDataText]
        public String Comment;

        /// <summary>
        /// The base folder on disc
        /// </summary>
        [TableDataText(30, "{0}", "{0}", true)]
        public String Folder;

        /// <summary>
        /// Required auth
        /// </summary>
        [TableDataTags]
        public String Auth;

        public SmServiceBrief()
        {
        }

        public void CopyTo(SmServiceBrief to)
        {
            to.Icon = Icon;
            to.Name = Name;
            to.Status = Status;
            to.Address = Address;
            to.MemUsage = MemUsage;
            to.CpuUsage = CpuUsage;
            to.VersionCount = VersionCount;
            to.Uploaded = Uploaded;
            to.User = User;
            to.Machine = Machine;
            to.Comment = Comment;
            to.Folder = Folder;
            to.Auth = Auth;
        }

        internal SmServiceBrief(SmServiceInfo info, IReadOnlyList<FolderSyncService.ManagedFolderData> data, String requestHost)
        {
            var s = info.Service;
            var f = info.Syncher;
            Name = s.Name;
            Icon = ServerManagerService.GetIconUrl(info);
            Address = info.Site?.GetAddress(requestHost);
            VersionCount = data.Count;
            var x = data.FirstOrDefault(x => x.IsActive);
            Folder = Path.GetDirectoryName(f.DiscFolder);
            Uploaded = x?.Uploaded ?? DateTime.MinValue;
            User = x?.User;
            Machine = x?.Machine;
            Comment = x?.Comment;
            Auth = x?.Auth;
            Status = info.Status.ToString();
            var m = info.Process?.Metrics;
            if (m != null)
            {
                MemUsage = m.MemUsage;
                CpuUsage = m.CpuUsage;
            }
        }

        /// <summary>
        /// The value of the "Actions" column: "name,stop,start,restart,stopTitle,startTitle,restartTitle" where a request is empty when the
        /// verb isn't possible in the current state (the action is shown disabled, with its title as the reason).
        /// The table shows Stop when the service runs, is paused or is starting, else Start (both are main actions, TableDataActionFlags.Main);
        /// the row menu always lists Stop, Start and Restart.
        /// </summary>
        /// <param name="isSm">True if this is the server manager itself (it can only restart)</param>
        /// <returns>The value</returns>
        internal String GetVerbActions(bool isSm)
        {
            Enum.TryParse<ServiceStatus>(Status, out var s);
            var running = s == ServiceStatus.Running;
            //  (running, paused or starting: Stop is the row's button)
            var stoppable = running || (s == ServiceStatus.Paused) || (s == ServiceStatus.PausePending) || (s == ServiceStatus.StartPending) || (s == ServiceStatus.ContinuePending);
            var startable = (s == ServiceStatus.Stopped) || (s == ServiceStatus.NotInstalled) || (s == ServiceStatus.Unknown);
            var arg = "?\"" + Name + "\"";
            //  (the reasons are values of a comma separated list: no commas)
            var why = s == ServiceStatus.StopPending ? "Not possible while the service is stopping" : ("Not possible while the service is " + Status);
            var smWhy = "The server manager can't do this to itself";
            var canStop = !isSm && stoppable;
            var canStart = !isSm && startable;
            var canRestart = running;
            return String.Join(',',
                Name,
                canStop ? "../ServerManager/Stop" + arg : "",
                canStart ? "../ServerManager/Start" + arg : "",
                canRestart ? "../ServerManager/Restart" + arg : "",
                canStop ? "Stop the service" : (isSm ? smWhy : why),
                canStart ? "Start the service" : (isSm ? smWhy : why),
                canRestart ? "Restart the service" : why);
        }
    }


    /// <summary>
    /// A row of the managed services table with the row actions Stop, Start and Restart (no confirmation; the table shows Stop or Start, the row menu all three)
    /// </summary>
    public class SmServiceBriefVerbs : SmServiceBrief
    {
        /// <summary>
        /// Create a row with actions from a row without
        /// </summary>
        /// <param name="b">The row to copy</param>
        /// <param name="isSm">True if the service is the server manager itself</param>
        internal SmServiceBriefVerbs(SmServiceBrief b, bool isSm)
        {
            b.CopyTo(this);
            ActionsValue = GetVerbActions(isSm);
        }

        readonly String ActionsValue;

        /// <summary>
        /// Actions that can be performed
        /// </summary>
        [TableDataActionsFull(new[] { TableDataActionFlags.Main, TableDataActionFlags.Main, TableDataActionFlags.None },
            "Stop", "{5}", "{2}", "../icons/preview_stop.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was stopped",
            "Start", "{6}", "{3}", "../icons/preview_play.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was started",
            "Restart", "{7}", "{4}", "../icons/reload.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was restarted"
            )]
        [TableDataOrder(10)]
        public String Actions => ActionsValue;
    }


    /// <summary>
    /// A row of the managed services table with the row actions Stop, Start, Restart and Remove, sent to administrators
    /// </summary>
    public class SmServiceBriefActions : SmServiceBrief
    {
        /// <summary>
        /// Create a row with actions from a row without
        /// </summary>
        /// <param name="b">The row to copy</param>
        /// <param name="isSm">True if the service is the server manager itself</param>
        internal SmServiceBriefActions(SmServiceBrief b, bool isSm)
        {
            b.CopyTo(this);
            ActionsValue = GetVerbActions(isSm);
        }

        readonly String ActionsValue;

        /// <summary>
        /// Actions that can be performed
        /// </summary>
        //  Remove is final (G47, declared, never guessed from the words): the service leaves the list
        [TableDataActionsFull(new[] { TableDataActionFlags.Main, TableDataActionFlags.Main, TableDataActionFlags.None, TableDataActionFlags.Final },
            "Stop", "{5}", "{2}", "../icons/preview_stop.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was stopped",
            "Start", "{6}", "{3}", "../icons/preview_play.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was started",
            "Restart", "{7}", "{4}", "../icons/reload.svg", TableDataActionsExAttribute.NoConfirm, "", "{0} was restarted",
            "Remove",
            "Remove management of the service, this will not Stop or Disable the service, nor remove any files",
            "../ServerManager/RemoveService?\"{0}\"", "../icons/close.svg",
            "", "", ""
            )]
        [TableDataOrder(10)]
        public String Actions => ActionsValue;

    }
}
