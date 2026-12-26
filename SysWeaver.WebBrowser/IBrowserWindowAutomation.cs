using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.WebBrowser
{
    /// <summary>
    /// Optional automation of a browser window (implemented by browsers that can, ex: Playwright), beyond <see cref="IBrowserWindowInput"/>:
    /// the history, all mouse buttons and the wheel, key down / up, file inputs, a request with the window's cookies, and the events of a
    /// page: windows it opens (popups), files it downloads, its dialogs (alert, confirm, prompt) and closing itself.
    /// Coordinates are css pixels of the window's viewport.
    /// </summary>
    public interface IBrowserWindowAutomation : IBrowserWindowInput
    {
        /// <summary>The title of the page</summary>
        Task<String> GetTitle();

        /// <summary>The url of the page now (after redirects and links that were followed, unlike <see cref="IBrowserWindow.Url"/>)</summary>
        String CurrentUrl { get; }

        /// <summary>Go back in the history</summary>
        /// <returns>False if there is nothing to go back to</returns>
        Task<bool> GoBack();

        /// <summary>Go forward in the history</summary>
        /// <returns>False if there is nothing to go forward to</returns>
        Task<bool> GoForward();

        /// <summary>Load the page again</summary>
        Task Reload();

        /// <summary>Click at a point</summary>
        /// <param name="x">The x coordinate</param>
        /// <param name="y">The y coordinate</param>
        /// <param name="button">The button</param>
        /// <param name="clickCount">The number of clicks (2 for a double click)</param>
        /// <param name="modifiers">Keys held down while clicking ("Shift", "Control", "Alt", "Meta"), null for none</param>
        Task Click(double x, double y, BrowserMouseButtons button, int clickCount = 1, IReadOnlyList<String> modifiers = null);

        /// <summary>Press a mouse button at the mouse's position (move it first)</summary>
        Task MouseDown(BrowserMouseButtons button = BrowserMouseButtons.Left);

        /// <summary>Release a mouse button at the mouse's position</summary>
        Task MouseUp(BrowserMouseButtons button = BrowserMouseButtons.Left);

        /// <summary>Turn the mouse wheel at a point (scrolls what is under it)</summary>
        /// <param name="x">The x coordinate</param>
        /// <param name="y">The y coordinate</param>
        /// <param name="deltaX">The horizontal amount in css pixels</param>
        /// <param name="deltaY">The vertical amount in css pixels (positive scrolls down)</param>
        Task Wheel(double x, double y, double deltaX, double deltaY);

        /// <summary>Hold a key down (names as in <see cref="IBrowserWindowInput.Press"/>)</summary>
        Task KeyDown(String key);

        /// <summary>Release a key</summary>
        Task KeyUp(String key);

        /// <summary>Insert text into the focused element at once (no key events, fast for long texts)</summary>
        Task InsertText(String text);

        /// <summary>
        /// Capture the page as an image
        /// </summary>
        /// <param name="fullPage">True for the whole page (its full height), false for the viewport</param>
        /// <param name="jpegQuality">0 for a png, else the jpeg quality [1, 100]</param>
        /// <returns>The image data</returns>
        Task<Byte[]> Capture(bool fullPage, int jpegQuality = 0);

        /// <summary>
        /// Set the files of a file input (an &lt;input type="file"&gt;), as if the user picked them
        /// </summary>
        /// <param name="cssSelector">A css selector of the input element</param>
        /// <param name="files">The local paths of the files</param>
        Task SetInputFiles(String cssSelector, IReadOnlyList<String> files);

        /// <summary>
        /// Get an url with the cookies of the window (the session of a site that the window is signed in to), without showing it
        /// </summary>
        /// <param name="url">The url</param>
        /// <param name="maxBytes">The most bytes to read</param>
        /// <param name="timeoutMs">The most time to take</param>
        /// <returns>The response</returns>
        Task<BrowserFetchResult> Fetch(String url, long maxBytes, int timeoutMs);

        /// <summary>
        /// The page opened a new window (window.open, a link with target="_blank"); the event's window is the new one: its owner is the
        /// handler, it's closed if nobody handles the event (<see cref="BrowserPopupEventArgs.Handled"/>)
        /// </summary>
        event EventHandler<BrowserPopupEventArgs> Popup;

        /// <summary>
        /// The page started a download; a handler saves the file (<see cref="IBrowserDownload.SaveAs"/>) or cancels it, it's cancelled if
        /// nobody handles it (<see cref="IBrowserDownload.Handled"/>)
        /// </summary>
        event EventHandler<IBrowserDownload> Download;

        /// <summary>
        /// The page shows a dialog (alert, confirm, prompt, beforeunload): the page waits until it's accepted or dismissed, it's dismissed if
        /// nobody handles it
        /// </summary>
        event EventHandler<IBrowserDialog> Dialog;

        /// <summary>
        /// The page was closed by itself (window.close()) or by the browser
        /// </summary>
        event EventHandler Closed;
    }


    /// <summary>
    /// The mouse buttons
    /// </summary>
    public enum BrowserMouseButtons
    {
        /// <summary>The left (primary) button</summary>
        Left,
        /// <summary>The right button (a context menu)</summary>
        Right,
        /// <summary>The middle button (the wheel)</summary>
        Middle,
    }


    /// <summary>
    /// A window that a page opened (<see cref="IBrowserWindowAutomation.Popup"/>)
    /// </summary>
    public sealed class BrowserPopupEventArgs : EventArgs
    {
        /// <summary>
        /// Create the event arguments
        /// </summary>
        /// <param name="window">The new window</param>
        public BrowserPopupEventArgs(IBrowserWindow window)
        {
            Window = window;
        }

        /// <summary>
        /// The new window (it shares the cookies of the window that opened it, and is closed with it)
        /// </summary>
        public readonly IBrowserWindow Window;

        /// <summary>
        /// Set to true by the handler that keeps the window (it disposes it when done), else the window is closed
        /// </summary>
        public bool Handled;
    }


    /// <summary>
    /// A download that a page started (<see cref="IBrowserWindowAutomation.Download"/>)
    /// </summary>
    public interface IBrowserDownload
    {
        /// <summary>The url of the download</summary>
        String Url { get; }

        /// <summary>The file name that the site suggests (from the url or its Content-Disposition header)</summary>
        String SuggestedFileName { get; }

        /// <summary>Set to true by the handler that saves or cancels the download, else it's cancelled</summary>
        bool Handled { get; set; }

        /// <summary>
        /// Wait for the download to complete and save it to a file
        /// </summary>
        /// <param name="path">The local path of the file</param>
        /// <exception cref="Exception">The download failed or was cancelled</exception>
        Task SaveAs(String path);

        /// <summary>Cancel the download</summary>
        Task Cancel();
    }


    /// <summary>
    /// A dialog that a page shows (<see cref="IBrowserWindowAutomation.Dialog"/>)
    /// </summary>
    public interface IBrowserDialog
    {
        /// <summary>"alert", "confirm", "prompt" or "beforeunload"</summary>
        String Type { get; }

        /// <summary>The message of the dialog</summary>
        String Message { get; }

        /// <summary>The default text of a prompt</summary>
        String DefaultValue { get; }

        /// <summary>Set to true by the handler that accepts or dismisses the dialog, else it's dismissed</summary>
        bool Handled { get; set; }

        /// <summary>Accept the dialog (OK)</summary>
        /// <param name="promptText">The text answered to a prompt, null for its default</param>
        Task Accept(String promptText = null);

        /// <summary>Dismiss the dialog (Cancel)</summary>
        Task Dismiss();
    }


    /// <summary>
    /// The response of <see cref="IBrowserWindowAutomation.Fetch"/>
    /// </summary>
    public sealed class BrowserFetchResult
    {
        /// <summary>The http status code</summary>
        public int Status;

        /// <summary>The url of the response (after redirects)</summary>
        public String Url;

        /// <summary>The mime type (Content-Type without its parameters), null if none</summary>
        public String Mime;

        /// <summary>The file name of a Content-Disposition header, null if none</summary>
        public String FileName;

        /// <summary>The body</summary>
        public Byte[] Data;
    }
}
