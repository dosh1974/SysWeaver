namespace SysWeaver.OsApplication
{
    /// <summary>
    /// <see cref="IAppHostFactory"/> for Windows (Win32NT), found by name by <see cref="AppHost.Run"/>.
    /// </summary>
    public sealed class AppHostFactoryWin32NT : IAppHostFactory
    {
        /// <summary>
        /// Create a host that shows the application in a Win32 window with an embedded WebView2 browser.
        /// </summary>
        /// <param name="p">The application parameters.</param>
        /// <returns>The application host.</returns>
        public IAppHost Create(AppParams p) => new AppHostWin32(p);
    }
}
