using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

// https://github.com/SimpleStack/simplestack.orm



namespace SysWeaver
{
    /// <summary>
    /// Service used to change the application information such as display name etc.
    /// Constructing an instance applies the supplied <see cref="AppInfoParams"/> to the process wide <see cref="EnvInfo"/> properties,
    /// logs some environment information and adjusts the minimum number of thread pool threads.
    /// </summary>
    /// <remarks>
    /// The changes are global (static state), so only one instance should be created (typically by the service manager at startup).
    /// <see cref="Dispose"/> restores the thread pool minimums but not the <see cref="EnvInfo"/> values.
    /// </remarks>
    public sealed class AppInfo
    {

        const String LogPrefix = "[AppInfo] ";

        /// <summary>
        /// Apply the application information.
        /// </summary>
        /// <param name="m">Optional message host used for logging (may be null).</param>
        /// <param name="p">The parameters to apply, if null a warning is logged and nothing is changed.
        /// Name, display name, description and language support <see cref="PathTemplate"/> variables.
        /// If the name changes and no display name is given, the display name is derived from the name (camel case split).</param>
        public AppInfo(IMessageHost m, AppInfoParams p = null)
        {
            if (p == null)
            {
                m?.AddMessage(LogPrefix  + "No app info parameters supplied!", MessageLevels.Warning);
                return;
            }
            var name = PathTemplate.Resolve(p.AppName);
            var dispName = PathTemplate.Resolve(p.AppDisplayName);
            var desc = PathTemplate.Resolve(p.AppDescription);
            var lang = PathTemplate.Resolve(p.AppLanguage);
            if (name != null)
            {
                if (name != EnvInfo.AppName)
                {
                    m?.AddMessage(MessageLevels.Debug, $"{LogPrefix}{nameof(EnvInfo)}.{nameof(EnvInfo.AppName)} changed to {name.ToQuoted()}");
                    EnvInfo.AppName = name;
                    dispName = dispName ?? StringTools.RemoveCamelCase(name, ' ', true);
                }
            }
            if (dispName != null)
            {
                if (dispName != EnvInfo.AppDisplayName)
                {
                    m?.AddMessage(MessageLevels.Debug, $"{LogPrefix}{nameof(EnvInfo)}.{nameof(EnvInfo.AppDisplayName)} changed to {dispName.ToQuoted()}");
                    EnvInfo.AppDisplayName = dispName;
                }
            }
            if (desc != null)
            {
                if (desc != EnvInfo.AppDescription)
                {
                    m?.AddMessage(MessageLevels.Debug, $"{LogPrefix}{nameof(EnvInfo)}.{nameof(EnvInfo.AppDescription)} changed to {desc.ToQuoted()}");
                    EnvInfo.AppDescription = desc;
                }
            }
            if (lang != null)
            {
                if (lang != EnvInfo.AppLanguage)
                {
                    m?.AddMessage(MessageLevels.Debug, $"{LogPrefix}{nameof(EnvInfo)}.{nameof(EnvInfo.AppLanguage)} changed to {lang.ToQuoted()}");
                    EnvInfo.AppLanguage = lang;
                }
            }
            //  Data protection (only where the secret is, never the secret)
            DataProtectionSecret = String.IsNullOrWhiteSpace(p.DataProtectionSecret) ? null : PathTemplate.Resolve(p.DataProtectionSecret.Trim());
            DataProtectionSecretFile = String.IsNullOrWhiteSpace(p.DataProtectionSecretFile) ? null : EnvInfo.MakeAbsoulte(PathTemplate.Resolve(p.DataProtectionSecretFile.Trim()));
            if ((DataProtectionSecretFile != null) && (DataProtectionSecret != null))
                m?.AddMessage(MessageLevels.Warning, $"{LogPrefix}Both {nameof(AppInfoParams.DataProtectionSecretFile)} and {nameof(AppInfoParams.DataProtectionSecret)} are set, {nameof(AppInfoParams.DataProtectionSecret)} is ignored");
            EnvInfo.AppSeed = p.AppSeed;
            //  Null or empty restores the executable version
            EnvInfo.AppVersion = PathTemplate.Resolve(p.AppVersion);
            if (m != null)
            {
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}App version:     {EnvInfo.AppVersion}{(EnvInfo.AppVersion != EnvInfo.ExeAppVersion ? $" (executable: {EnvInfo.ExeAppVersion})" : "")}, built: {(String.IsNullOrEmpty(EnvInfo.AppBuildTime) ? "unknown" : EnvInfo.AppBuildTime + " UTC")}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}OS name:         {EnvInfo.OsName}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}OS platform:     {EnvInfo.OsPlatform}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}OS version:      {EnvInfo.OsVersion}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}OS architecture: {RuntimeInformation.OSArchitecture.ToString()}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}Key folder:      {Folders.KeyFolder.ToQuoted()}");
                m.AddMessage(MessageLevels.Info, $"{LogPrefix}Username:        {Environment.UserName}");
                void w(String title, IReadOnlyList<String> folders)
                {
                    m.AddMessage(MessageLevels.Info, $"{LogPrefix}{title}{(folders.Count != 1 ? "s:" : ":")}");
                    using (var t = m.Tab())
                    {
                        foreach (var f in folders)
                            m.AddMessage(MessageLevels.Info, $"{LogPrefix}\"{f}\"");
                    }
                }
                w("Current user application folder", Folders.UserAppFolders);
                w("Current user shared folder", Folders.UserSharedFolders);
                w("All users application folder", Folders.AllAppFolders);
                w("All users shared folder", Folders.AllSharedFolders);
            }

            ThreadPool.GetMinThreads(out int workerThreads, out int ioThreads);
            DefWorkerThreads = workerThreads;
            DefIoThreads = ioThreads;
            var s = p.ThreadPoolWorkerThreads;
            if (s == 0)
            {
                m?.AddMessage(MessageLevels.Info, $"{LogPrefix}Using default minimum number of ThreadPool worker threads: {workerThreads}");
            }
            else
            {
                workerThreads = Math.Max(workerThreads, s > 0 ? s : (Environment.ProcessorCount * -s + 50) / 100);
                m?.AddMessage(MessageLevels.Info, $"{LogPrefix}Setting the minimum number of ThreadPool worker threads to {workerThreads} (default: {DefWorkerThreads})");
            }

            s = p.ThreadPoolIoThreads;
            if (s == 0)
            {
                m?.AddMessage(MessageLevels.Info, $"{LogPrefix}Using default minimum number of ThreadPool IO threads: {ioThreads}");
            }
            else
            {
                ioThreads = Math.Max(ioThreads, s > 0 ? s : (Environment.ProcessorCount * -s + 50) / 100);
                m?.AddMessage(MessageLevels.Info, $"{LogPrefix}Setting the minimum number of ThreadPool IO threads to {ioThreads} (default: {DefIoThreads})");
            }
            if (workerThreads != DefWorkerThreads || ioThreads != DefIoThreads)
                ThreadPool.SetMinThreads(workerThreads, ioThreads);
            UseWorkerThreads = workerThreads;
            UseIoThreads = ioThreads;
        }


        /// <summary>
        /// The name of the configured data protection secret (see <see cref="AppInfoParams.DataProtectionSecret"/>), null if not set.
        /// </summary>
        public static String DataProtectionSecret { get; private set; }

        /// <summary>
        /// The full name of the configured data protection secret file (see <see cref="AppInfoParams.DataProtectionSecretFile"/>), null if not set.
        /// </summary>
        public static String DataProtectionSecretFile { get; private set; }

        readonly int DefWorkerThreads;
        readonly int DefIoThreads;

        readonly int UseWorkerThreads;
        readonly int UseIoThreads;


        /// <summary>
        /// Restore the minimum number of thread pool threads to the values that were in effect before this instance was created.
        /// </summary>
        /// <remarks>Note that this class doesn't implement <see cref="IDisposable"/>, so this must be called explicitly.</remarks>
        public void Dispose()
        {
            var workerThreads = DefWorkerThreads;
            var ioThreads = DefIoThreads;
            if (workerThreads != UseWorkerThreads || ioThreads != UseIoThreads)
                ThreadPool.SetMinThreads(workerThreads, ioThreads);
        }

        /// <summary>
        /// Returns the current (global) application name, display name, version, seed and description.
        /// </summary>
        /// <returns>A display string.</returns>
        public override string ToString() => String.Concat(
            "Name: ", EnvInfo.AppName
            , ", Display name: ", EnvInfo.AppDisplayName
            , ", Version: ", EnvInfo.AppVersion
            , ", Seed: ", EnvInfo.AppSeed
            , ", Description: ", EnvInfo.AppDescription
            );
    }


}
