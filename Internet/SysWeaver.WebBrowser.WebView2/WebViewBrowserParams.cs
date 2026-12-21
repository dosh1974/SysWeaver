namespace SysWeaver.WebBrowser
{
    /// <summary>
    /// Parameters for the <see cref="WebViewBrowser"/>
    /// </summary>
    public sealed class WebViewBrowserParams
    {

        /// <summary>
        /// Cache at most this many free (unused) windows
        /// </summary>
        public int MaxFreeWindows = 16;

        /// <summary>
        /// Ignore any certificate errors, this is dangerous!
        /// </summary>
        public bool IgnoreCertErrors;

        /// <summary>
        /// If true, gpu is disabled, note that this is a global setting, multiple instances with different values can't be created within the same process.
        /// </summary>
        public bool DisableGPU;

        /// <summary>
        /// The most html documents that are rendered, validated or beautified at the same time (each uses a window, the others wait), at least 1
        /// </summary>
        public int MaxHtmlWindows = BrowserService.DefaultMaxHtmlWindows;
    }

}
