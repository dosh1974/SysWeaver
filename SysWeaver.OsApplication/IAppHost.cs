using System;

namespace SysWeaver.OsApplication
{
    /// <summary>
    /// The OS specific part of a native desktop application: creates the window with the embedded web browser, shows the loading screen while
    /// the services load (see <see cref="AppLoader"/>) and the web UI when they are loaded.
    /// Instances are created by an <see cref="IAppHostFactory"/> implementation in an OS specific assembly.
    /// </summary>
    public interface IAppHost
    {
        /// <summary>
        /// The display name of this host (ex: "Win32 window with WebView2")
        /// </summary>
        String Name { get; }

        /// <summary>
        /// Run the application (main function), blocks until the application exits.
        /// Must start the loader (<see cref="AppLoader.Start"/>) and stop it (<see cref="AppLoader.Stop"/>) before returning.
        /// </summary>
        /// <param name="loader">Loads (and disposes) the services of the manifest</param>
        /// <returns>The process exit code</returns>
        int Run(AppLoader loader);
    }

    /// <summary>
    /// Creates the OS specific <see cref="IAppHost"/>.
    /// <see cref="AppHost.Run"/> looks for an implementation named "SysWeaver.OsApplication.AppHostFactory[Platform]" (where Platform is <see cref="Environment.OSVersion"/>.Platform, ex: Win32NT; on Linux "Linux" is tried first, then "Unix"),
    /// in loaded assemblies or in an assembly named "SysWeaver.OsApplication.[Platform]" (next to the executable). Implementations must have a public parameterless constructor.
    /// </summary>
    public interface IAppHostFactory
    {
        /// <summary>
        /// Create the application host for the current OS.
        /// </summary>
        /// <param name="p">The application parameters (name etc is already resolved).</param>
        /// <returns>The application host for this OS.</returns>
        IAppHost Create(AppParams p);
    }

}
