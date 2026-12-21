
using System;
using System.Threading.Tasks;

namespace SysWeaver.WebBrowser
{

    /// <summary>
    /// A service that can open browser windows, and with them render html to images (<see cref="IFormatConverter"/>), validate html by loading it as a
    /// page (<see cref="IValidator"/>) and beautify html (<see cref="IBeautifier"/>). Implementations derive from <see cref="BrowserService"/>, which
    /// does the rest with the windows they open.
    /// </summary>
    public interface IBrowserService : IFormatConverter, IValidator, IBeautifier
    {
        /// <summary>
        /// Open a new browser window (dispose it when done)
        /// </summary>
        /// <returns>The window</returns>
        Task<IBrowserWindow> OpenWindow();

        /// <summary>
        /// Open a page of a url in a window and evaluate a javascript expression in it that answers a value or a promise of one (ex: a page's own
        /// export of an image as a data url); limited like the html documents (<see cref="BrowserService.DefaultMaxHtmlWindows"/>)
        /// </summary>
        /// <param name="url">The url of the page</param>
        /// <param name="width">The width of the window in css pixels</param>
        /// <param name="height">The height of the window in css pixels</param>
        /// <param name="expression">The javascript expression; no "=&gt;" (some browsers take a script with one for a function): use function () { }</param>
        /// <param name="timeout">The most time the page and the expression may take</param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The value as a string</returns>
        Task<String> EvaluateInPage(String url, int width, int height, String expression, TimeSpan timeout, System.Threading.CancellationToken cancel = default);
    }


}
