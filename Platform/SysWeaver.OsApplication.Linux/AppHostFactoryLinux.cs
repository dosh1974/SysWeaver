namespace SysWeaver.OsApplication
{
    /// <summary>
    /// <see cref="IAppHostFactory"/> for Linux, found by name by <see cref="AppHost.Run"/>.
    /// </summary>
    public sealed class AppHostFactoryLinux : IAppHostFactory
    {
        /// <summary>
        /// Create a host that shows the application in a GTK window with an embedded WebKitGTK web view.
        /// </summary>
        /// <param name="p">The application parameters.</param>
        /// <returns>The application host.</returns>
        public IAppHost Create(AppParams p) => new AppHostLinux(p);
    }
}
