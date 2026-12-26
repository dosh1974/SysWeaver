using System;

namespace SysWeaver.AI
{

    /// <summary>
    /// A new browser window
    /// </summary>
    public sealed class BrowserOpenWindowArgs
    {
        /// <summary>The url to load (http or https), null or empty for an empty page</summary>
        [AiOptional]
        public String Url;

        /// <summary>The width of the window in css pixels, 0 for the default</summary>
        [AiOptional]
        public int Width;

        /// <summary>The height of the window in css pixels, 0 for the default</summary>
        [AiOptional]
        public int Height;

        /// <summary>Wait this many ms after the page has loaded (for pages that build their content late), 0 for none</summary>
        [AiOptional]
        public int WaitMs;
    }


    /// <summary>
    /// A navigation of a window
    /// </summary>
    public sealed class BrowserNavigateArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The url to load (http or https); leave it out to go "Back", "Forward" or to "Reload" (History)</summary>
        [AiOptional]
        public String Url;

        /// <summary>"Back", "Forward" or "Reload" instead of an url</summary>
        [AiOptional]
        public String History;

        /// <summary>Wait this many ms after the page has loaded, 0 for none</summary>
        [AiOptional]
        public int WaitMs;
    }


    /// <summary>
    /// A window
    /// </summary>
    public sealed class BrowserWindowArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;
    }


    /// <summary>
    /// What to take a snapshot of
    /// </summary>
    public sealed class BrowserSnapshotArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>True for only what is in view (scrolled to) now, false for the whole page (cut when it's long)</summary>
        [AiOptional]
        public bool ViewportOnly;
    }


    /// <summary>
    /// A screenshot to take
    /// </summary>
    public sealed class BrowserScreenshotArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>True for the whole page (its full height), false for what is in view</summary>
        [AiOptional]
        public bool FullPage;
    }


    /// <summary>
    /// A question about what a window shows
    /// </summary>
    public sealed class BrowserLookArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The question about the screenshot, ex: "Is there a cookie banner? Where is the login button (x, y)?"</summary>
        public String Question;

        /// <summary>True to look at the whole page, false for what is in view</summary>
        [AiOptional]
        public bool FullPage;
    }


    /// <summary>
    /// A click on an element or a point
    /// </summary>
    public sealed class BrowserClickArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The ref of the element from the last snapshot (ex: "e12"), or leave it out and give X and Y</summary>
        [AiOptional]
        public String Ref;

        /// <summary>The x coordinate in css pixels of the viewport (from a screenshot), when there is no Ref</summary>
        [AiOptional]
        public double? X;

        /// <summary>The y coordinate in css pixels of the viewport, when there is no Ref</summary>
        [AiOptional]
        public double? Y;

        /// <summary>"Left" (default), "Right" or "Middle"</summary>
        [AiOptional]
        public String Button;

        /// <summary>2 for a double click</summary>
        [AiOptional]
        public int ClickCount;

        /// <summary>Keys held while clicking: "Shift", "Control", "Alt", "Meta"</summary>
        [AiOptional]
        public String[] Modifiers;
    }


    /// <summary>
    /// Text to type
    /// </summary>
    public sealed class BrowserTypeArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The ref of the element to type into (it's clicked first), leave it out to type into the focused element</summary>
        [AiOptional]
        public String Ref;

        /// <summary>The text</summary>
        public String Text;

        /// <summary>True to replace what the element holds, false to add to it</summary>
        [AiOptional]
        public bool Clear;

        /// <summary>True to press Enter after the text (submits a search or a form)</summary>
        [AiOptional]
        public bool Submit;
    }


    /// <summary>
    /// Keys to press
    /// </summary>
    public sealed class BrowserPressArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The keys, pressed one after another, ex: ["Tab", "Enter"], ["Control+A", "Delete"], "ArrowDown", "Escape", "PageDown"</summary>
        public String[] Keys;
    }


    /// <summary>
    /// A low level mouse action
    /// </summary>
    public sealed class BrowserMouseArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>"Move" (to X, Y), "Down" or "Up" (press or release a button where the mouse is), "Wheel" (scroll by DeltaX, DeltaY at X, Y)</summary>
        public String Action;

        /// <summary>The x coordinate in css pixels of the viewport</summary>
        [AiOptional]
        public double X;

        /// <summary>The y coordinate in css pixels of the viewport</summary>
        [AiOptional]
        public double Y;

        /// <summary>"Left" (default), "Right" or "Middle", for Down and Up</summary>
        [AiOptional]
        public String Button;

        /// <summary>The horizontal amount of a Wheel in css pixels</summary>
        [AiOptional]
        public double DeltaX;

        /// <summary>The vertical amount of a Wheel in css pixels (positive scrolls down)</summary>
        [AiOptional]
        public double DeltaY;
    }


    /// <summary>
    /// A scroll of the page or an element
    /// </summary>
    public sealed class BrowserScrollArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The ref of an element to scroll into view, leave it out to scroll the page</summary>
        [AiOptional]
        public String Ref;

        /// <summary>"Down" (a screen), "Up", "Top" or "Bottom", when there is no Ref</summary>
        [AiOptional]
        public String To;
    }


    /// <summary>
    /// Options to select in a select element (a drop down)
    /// </summary>
    public sealed class BrowserSelectArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The ref of the select element</summary>
        public String Ref;

        /// <summary>The options to select, by their text or value (several for a multiple select)</summary>
        public String[] Values;
    }


    /// <summary>
    /// Files to give a file input
    /// </summary>
    public sealed class BrowserUploadArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The ref of the file input (an input of type file)</summary>
        public String Ref;

        /// <summary>The urls of the files (uploads of the chat, other tools' results)</summary>
        public String[] FileUrls;
    }


    /// <summary>
    /// A script to run
    /// </summary>
    public sealed class BrowserRunScriptArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>
        /// The javascript: an expression, or a function that is called, ex: "document.title", "() => [...document.querySelectorAll('h2')].map(x => x.textContent)".
        /// A promise is waited for. The value is returned as json.
        /// </summary>
        public String Script;
    }


    /// <summary>
    /// A file to download
    /// </summary>
    public sealed class BrowserDownloadArgs
    {
        /// <summary>The url of the file</summary>
        public String Url;

        /// <summary>The id of a window whose cookies to use (a site it's signed in to), leave it out for none</summary>
        [AiOptional]
        public String WindowId;

        /// <summary>The name of the file, leave it out for the name the site gives</summary>
        [AiOptional]
        public String FileName;
    }


    /// <summary>
    /// What to wait for
    /// </summary>
    public sealed class BrowserWaitArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>A text to wait for in the page, leave it out to wait for Ms only</summary>
        [AiOptional]
        public String Text;

        /// <summary>The most ms to wait (default 5000, at most 60000)</summary>
        [AiOptional]
        public int Ms;
    }


    /// <summary>
    /// How to answer the dialogs of a page
    /// </summary>
    public sealed class BrowserDialogsArgs
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>True to accept the dialogs (OK), false to dismiss them (Cancel)</summary>
        public bool Accept;

        /// <summary>The text answered to a prompt dialog, leave it out for its default</summary>
        [AiOptional]
        public String PromptText;
    }



    /// <summary>
    /// The state of a window after a tool call
    /// </summary>
    public sealed class BrowserWindowState
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The url of the page</summary>
        public String Url;

        /// <summary>The title of the page</summary>
        public String Title;

        /// <summary>The id of the window that opened this one (a popup), null if none</summary>
        public String OpenerId;

        /// <summary>
        /// What happened since the last call: windows it opened (popups, with their ids), downloads (with the urls of the files), dialogs
        /// (and how they were answered), that the window closed. Null if nothing.
        /// </summary>
        public String[] Events;

        /// <summary>A note about the call (ex: the page didn't load, the element was covered), null if none</summary>
        public String Note;
    }


    /// <summary>
    /// The open windows
    /// </summary>
    public sealed class BrowserWindowList
    {
        /// <summary>The windows</summary>
        public BrowserWindowInfo[] Windows;

        /// <summary>The most windows that can be open at a time</summary>
        public int MaxWindows;
    }


    /// <summary>
    /// An open window
    /// </summary>
    public sealed class BrowserWindowInfo
    {
        /// <summary>The id of the window</summary>
        public String WindowId;

        /// <summary>The url of the page</summary>
        public String Url;

        /// <summary>The title of the page</summary>
        public String Title;

        /// <summary>The id of the window that opened it (a popup), null if none</summary>
        public String OpenerId;

        /// <summary>The files that the window downloaded (in the chat's file store)</summary>
        public BrowserDownloadInfo[] Downloads;

        /// <summary>Events that no call has returned yet, null if none</summary>
        public String[] Events;
    }


    /// <summary>
    /// A downloaded file
    /// </summary>
    public sealed class BrowserDownloadInfo
    {
        /// <summary>The url of the file (in the chat's file store), null if it couldn't be stored</summary>
        public String Url;

        /// <summary>The name of the file</summary>
        public String Name;

        /// <summary>The size in bytes</summary>
        public long Size;

        /// <summary>The url it was downloaded from</summary>
        public String Source;

        /// <summary>Why it failed, null if it didn't</summary>
        public String Error;
    }


    /// <summary>
    /// A snapshot of a page
    /// </summary>
    public sealed class BrowserSnapshot
    {
        /// <summary>The window and what happened</summary>
        public BrowserWindowState Window;

        /// <summary>
        /// The text of the page, one block a line, with its elements to act on as [ref] role "name" (ex: [e12] link "Sign in" -> /login,
        /// [e3] textbox "Search" = "value"): pass a ref to BrowserClick, BrowserType, BrowserSelect or BrowserUpload
        /// </summary>
        public String Content;

        /// <summary>The viewport, the scroll position and the page size ("viewport 1280x800, scrolled to 0,0 of 1280x4210")</summary>
        public String Layout;

        /// <summary>True if the content was cut (snapshot with ViewportOnly, or scroll)</summary>
        public bool Truncated;
    }


    /// <summary>
    /// A screenshot
    /// </summary>
    public sealed class BrowserScreenshot
    {
        /// <summary>The window and what happened</summary>
        public BrowserWindowState Window;

        /// <summary>The url of the png image (in the chat's file store)</summary>
        public String ImageUrl;
    }


    /// <summary>
    /// What was seen in a window
    /// </summary>
    public sealed class BrowserLookResult
    {
        /// <summary>The window and what happened</summary>
        public BrowserWindowState Window;

        /// <summary>The answer to the question</summary>
        public String Answer;

        /// <summary>The url of the screenshot that was looked at</summary>
        public String ImageUrl;
    }


    /// <summary>
    /// The result of a script
    /// </summary>
    public sealed class BrowserScriptResult
    {
        /// <summary>The window and what happened</summary>
        public BrowserWindowState Window;

        /// <summary>True if the script ran without an error</summary>
        public bool Ok;

        /// <summary>The value as json (cut when long), null if none</summary>
        public String Result;

        /// <summary>The error, null if none</summary>
        public String Error;
    }
}
