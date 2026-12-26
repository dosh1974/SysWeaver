using System;
using System.IO;
using System.Reflection;
using SysWeaver.MicroService;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// Entry point for running an application as a native desktop application: an OS window with an embedded web browser,
    /// that shows a loading screen while the services of the manifest load and then the web UI of the services, see <see cref="Run"/>.
    /// The third way to host services, next to an OS service and a command line program (SysWeaver.OsServices).
    /// </summary>
    public static class AppHost
    {
        /// <summary>
        /// Run this from the main entry point of a (windowed) application.
        /// Services are loaded and created from the service manifest file named "ExecutableFile.Services.json" (or "ExecutableFile.Services.[OS].json" when it exists), see <see cref="ServiceManager.GetManifestFileName"/>.
        /// The manifest needs no http server (the OS back-end serves the web UI in process, or on a loopback prefix), the window shows <see cref="AppParams.StartPage"/> when all services are loaded.
        /// </summary>
        /// <param name="p">Optional params, if null defaults are used. Name and display name are resolved and written back.</param>
        /// <param name="onStart">Optional callback to execute after all services in the manifest file have been created (on the loading thread, not the UI thread)</param>
        /// <returns>The process exit code: 0 = success, 1 = failure, 3 = no application host for this OS.
        /// Errors are appended to the file "[<see cref="EnvInfo.ExecutableBase"/>].err" (an application has no console).</returns>
        /// <remarks>
        /// The OS specific <see cref="IAppHost"/> is created by the <see cref="IAppHostFactory"/> named "SysWeaver.OsApplication.AppHostFactory[Platform]", in the assembly "SysWeaver.OsApplication.[Platform]"
        /// (Platform: "Win32NT" on Windows, "Linux" and then "Unix" on Linux).
        /// </remarks>
        public static int Run(AppParams p = null, Action<ServiceManager> onStart = null)
        {
            try
            {
                p = p ?? new AppParams();
                var name = p.Name;
                if (String.IsNullOrEmpty(name))
                    name = EnvInfo.AppName;
                p.Name = name;
                p.DisplayName = String.IsNullOrEmpty(p.DisplayName) ? name : p.DisplayName;
                var host = CreateHost(p);
                if (host == null)
                    return 3;
                return host.Run(new AppLoader(p, onStart));
            }
            catch (Exception ex)
            {
                WriteError("Unhandled exception", ex);
                return 1;
            }
        }

        /// <summary>
        /// The platform names to look for, most specific first (ex: "Linux" then "Unix")
        /// </summary>
        static String[] GetPlatforms()
        {
            var platform = Environment.OSVersion.Platform.ToString();
            if (OperatingSystem.IsLinux())
                return ["Linux", platform];
            if (OperatingSystem.IsMacOS())
                return ["MacOS", platform];
            return [platform];
        }

        static IAppHost CreateHost(AppParams p)
        {
            var platforms = GetPlatforms();
            foreach (var platform in platforms)
            {
                var h = CreateHost(p, platform, platform == platforms[^1]);
                if (h != null)
                    return h;
            }
            return null;
        }

        static IAppHost CreateHost(AppParams p, String platform, bool last)
        {
            var ns = typeof(AppHost).Namespace;
            String dname = String.Concat(ns, ".AppHostFactory", platform);
            String asmName = String.Concat(ns, ".", platform);
            try
            {
                var dtype = TypeFinder.Get(dname) ?? TypeFinder.Get(String.Concat(dname, ", ", asmName));
                if (dtype == null)
                {
                    var dllName = Path.Combine(EnvInfo.ExecutableDir, asmName + ".dll");
                    if (File.Exists(dllName))
                        dtype = Assembly.LoadFrom(dllName).GetType(dname);
                }
                if (dtype == null)
                {
                    if (!last)
                        return null;
                    WriteError("Couldn't find an application host for this OS (" + String.Join(" / ", GetPlatforms()) + "), expected a " + nameof(IAppHostFactory).ToQuoted() + " implementation named " + dname.ToQuoted() + " in the assembly " + asmName.ToQuoted());
                    return null;
                }
                if (Activator.CreateInstance(dtype) is not IAppHostFactory f)
                {
                    WriteError("The application host type " + dtype.FullName.ToQuoted() + " doesn't implement " + typeof(IAppHostFactory).FullName.ToQuoted());
                    return null;
                }
                return f.Create(p);
            }
            catch (Exception ex)
            {
                WriteError("Failed to create the application host " + dname.ToQuoted(), ex);
                return null;
            }
        }

        /// <summary>
        /// The maximum size of the error file, when exceeded the next error replaces the content
        /// </summary>
        const long MaxErrorFileSize = 2 << 20;

        /// <summary>
        /// Append an exception to the error file: "[<see cref="EnvInfo.ExecutableBase"/>].err". Never throws.
        /// </summary>
        /// <param name="what">What failed</param>
        /// <param name="ex">The exception</param>
        public static void WriteError(String what, Exception ex) => WriteError(what + ":" + Environment.NewLine + ex);

        /// <summary>
        /// Append an error line to the error file: "[<see cref="EnvInfo.ExecutableBase"/>].err". Never throws (the folder may not be writable).
        /// </summary>
        /// <param name="text">The error text</param>
        public static void WriteError(String text)
        {
            try
            {
                var fn = EnvInfo.ExecutableBase + ".err";
                text = String.Concat(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture), " [app] ", text, Environment.NewLine, Environment.NewLine);
                var fi = new FileInfo(fn);
                if (fi.Exists && (fi.Length > MaxErrorFileSize))
                    File.WriteAllText(fn, text);
                else
                    File.AppendAllText(fn, text);
            }
            catch
            {
            }
        }
    }
}
