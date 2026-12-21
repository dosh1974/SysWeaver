using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.WebBrowser
{
    /// <summary>
    /// The base of a browser service: an implementation only opens windows (<see cref="OpenWindow"/>), this class uses them to
    /// <list type="bullet">
    /// <item>render html to png or jpeg images (<see cref="IFormatConverter"/>: size, zoom, scroll position or the whole page, a delay, a base url; <see cref="HtmlRenderOptions"/>),</item>
    /// <item>validate html by loading it as a page (<see cref="IValidator"/>: script errors and unhandled promise rejections are errors, files that can't be
    /// loaded, content security policy violations and console errors are warnings),</item>
    /// <item>beautify html (<see cref="IBeautifier"/>: the browser parses it without running its scripts and it's written again with an element a line where
    /// that doesn't change how it's shown; text, inline elements, pre, textarea, script, style, svg and math stay as they are).</item>
    /// </list>
    /// Registered with the service manager, a browser service is found by these formats (ex: "html" to "png").
    /// </summary>
    /// <remarks>Every call opens a window of its own and disposes it, at most a number of them at the same time (the others wait), the html runs in the browser of the server (its scripts can reach what the server can reach).</remarks>
    public abstract class BrowserService : IBrowserService
    {
        /// <summary>
        /// Create the base of a browser service
        /// </summary>
        /// <param name="maxHtmlWindows">The most html documents that are rendered, validated or beautified at the same time (each uses a window,
        /// the others wait), at least 1</param>
        protected BrowserService(int maxHtmlWindows = DefaultMaxHtmlWindows)
        {
            HtmlLock = new AsyncLock(Math.Max(1, maxHtmlWindows));
        }

        /// <summary>
        /// The default of the most html documents that are rendered, validated or beautified at the same time
        /// </summary>
        public const int DefaultMaxHtmlWindows = 2;

        /// <summary>
        /// Limits the windows of html documents
        /// </summary>
        readonly AsyncLock HtmlLock;

        /// <summary>
        /// Open a window for an html document: wait until there is room for one (<see cref="DefaultMaxHtmlWindows"/>), the window frees the room when it's disposed
        /// </summary>
        async Task<HtmlWindow> OpenHtmlWindow(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var l = await HtmlLock.Lock().ConfigureAwait(false);
            try
            {
                cancel.ThrowIfCancellationRequested();
                return new HtmlWindow(await OpenWindow().ConfigureAwait(false), l);
            }
            catch
            {
                l.Dispose();
                throw;
            }
        }

        /// <summary>
        /// A window and its room
        /// </summary>
        sealed class HtmlWindow(IBrowserWindow window, IDisposable room) : IDisposable
        {
            public readonly IBrowserWindow W = window;

            public void Dispose()
            {
                try
                {
                    W.Dispose();
                }
                finally
                {
                    room.Dispose();
                }
            }
        }

        /// <inheritdoc />
        public abstract Task<IBrowserWindow> OpenWindow();

        /// <summary>
        /// The name of the browser service (shown with its validation problems)
        /// </summary>
        public virtual String Name => GetType().Name;

        static readonly String[] HtmlExtensions = ["html", "htm"];

        /// <inheritdoc cref="IFormatConverter.From" />
        public IReadOnlyList<String> From => HtmlExtensions;

        /// <inheritdoc cref="IFormatConverter.To" />
        public IReadOnlyList<String> To { get; } = ["png", "jpg", "jpeg"];

        /// <inheritdoc cref="IValidator.Extensions" />
        public IReadOnlyList<String> Extensions => HtmlExtensions;

        #region Render

        /// <summary>
        /// Render html to an image
        /// </summary>
        /// <param name="data">The html (UTF-8)</param>
        /// <param name="from">"html" or "htm"</param>
        /// <param name="to">"png", "jpg" or "jpeg"</param>
        /// <param name="options">A <see cref="HtmlRenderOptions"/>, an <see cref="ImageConvertOptions"/>, the same as json, or null for the defaults</param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The image</returns>
        public async ValueTask<ReadOnlyMemory<Byte>> Convert(ReadOnlyMemory<Byte> data, String from, String to, Object options, CancellationToken cancel)
        {
            var o = HtmlRenderOptions.Of(options);
            var jpeg = FormatConvertOptions.Extension(to) != "png";
            var width = Math.Clamp(o.Width, 1, 16384);
            var height = Math.Clamp(o.Height, 1, 16384);
            var zoom = Double.IsFinite(o.Zoom) && (o.Zoom > 0) ? Math.Clamp(o.Zoom, 0.1, 10) : 1;
            using var hw = await OpenHtmlWindow(cancel).ConfigureAwait(false);
            var w = hw.W;
            //  (the scale can only be changed before a page is loaded in some browsers)
            await w.Resize(width, height, zoom).ConfigureAwait(false);
            await Load(w, FormatConvertOptions.Text(data), o.BaseUrl, false, cancel).ConfigureAwait(false);
            await WaitReady(w, o.NetworkIdle, o.LoadTimeout, cancel).ConfigureAwait(false);
            if (o.FullPage)
            {
                var h = Number(await w.RunJs("Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0)").ConfigureAwait(false));
                var full = Math.Clamp((int)Math.Ceiling(h), 1, Math.Clamp(o.MaxHeight, 1, 16384));
                if (full != height)
                {
                    await w.Resize(width, full, zoom).ConfigureAwait(false);
                    await Task.Delay(100, cancel).ConfigureAwait(false);
                }
            }
            else if ((o.ScrollX != 0) || (o.ScrollY != 0))
            {
                Text(await w.RunJs(String.Concat("window.scrollTo(", o.ScrollX.ToString(CultureInfo.InvariantCulture), ", ", o.ScrollY.ToString(CultureInfo.InvariantCulture), "); 1")).ConfigureAwait(false));
                //  (a frame to draw the scrolled page)
                await Task.Delay(50, cancel).ConfigureAwait(false);
            }
            if (o.Delay > 0)
                await Task.Delay(Math.Min(o.Delay, 60000), cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            return jpeg
                ? await w.CaptureJpeg(Math.Clamp(o.Quality, 1, 100)).ConfigureAwait(false)
                : await w.CapturePng().ConfigureAwait(false);
        }

        #endregion//Render

        #region Page scripts

        /// <summary>
        /// Open a page of a url in a window (it counts as an html document: <see cref="DefaultMaxHtmlWindows"/>) and evaluate a javascript
        /// expression in it that answers a value or a promise of one (ex: a page's own export of an image as a data url). Works with every browser
        /// (some don't wait for a promise: the answer is polled).
        /// </summary>
        /// <param name="url">The url of the page</param>
        /// <param name="width">The width of the window in css pixels</param>
        /// <param name="height">The height of the window in css pixels</param>
        /// <param name="expression">The javascript expression; no "=&gt;" (some browsers take a script with one for a function): use function () { }</param>
        /// <param name="timeout">The most time the page and the expression may take</param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The value as a string</returns>
        /// <exception cref="InvalidOperationException">The expression threw or its promise was rejected (the message)</exception>
        /// <exception cref="TimeoutException">The page or the expression took too long</exception>
        public async Task<String> EvaluateInPage(String url, int width, int height, String expression, TimeSpan timeout, CancellationToken cancel = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(url);
            ArgumentException.ThrowIfNullOrWhiteSpace(expression);
            var end = Environment.TickCount64 + (long)Math.Clamp(timeout.TotalMilliseconds, 0, 600000);
            using var hw = await OpenHtmlWindow(cancel).ConfigureAwait(false);
            var w = hw.W;
            await w.Resize(Math.Clamp(width, 1, 16384), Math.Clamp(height, 1, 16384), 1).ConfigureAwait(false);
            await w.LoadUrl(url, false).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            Text(await w.RunJs(String.Concat(
                "(function () { window.__swResult = undefined; window.__swError = undefined; ",
                "Promise.resolve().then(function () { return (", expression, "); }).then(",
                "function (r) { window.__swResult = (r === undefined || r === null) ? '' : String(r); }, ",
                "function (e) { window.__swError = String((e && e.message) || e || 'Failed'); }); return 1; })()")).ConfigureAwait(false));
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                var json = Text(await w.RunJs("JSON.stringify({ r: window.__swResult === undefined ? null : window.__swResult, e: window.__swError === undefined ? null : window.__swError })").ConfigureAwait(false));
                using (var d = JsonDocument.Parse(json ?? "{}"))
                {
                    var root = d.RootElement;
                    if (root.TryGetProperty("e", out var e) && (e.ValueKind == JsonValueKind.String))
                        throw new InvalidOperationException(e.GetString());
                    if (root.TryGetProperty("r", out var r) && (r.ValueKind == JsonValueKind.String))
                        return r.GetString();
                }
                if (Environment.TickCount64 >= end)
                    throw new TimeoutException("The page " + url + " didn't answer in time");
                await Task.Delay(50, cancel).ConfigureAwait(false);
            }
        }

        #endregion//Page scripts

        #region Validate

        /// <summary>
        /// Validate html by loading it as a page: script errors (with their line and column) and unhandled promise rejections are errors, files that can't
        /// be loaded (relative urls can't: there is no base url), content security policy violations and console errors are warnings. The page has no
        /// origin and no session, so its api calls (fetch) fail: each is one warning that says so, and the errors that follow from it are left out.
        /// </summary>
        /// <param name="text">The html</param>
        /// <param name="extension">"html" or "htm"</param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The problems (at most 100)</returns>
        public async ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            using var hw = await OpenHtmlWindow(cancel).ConfigureAwait(false);
            var w = hw.W;
            await w.Resize(1280, 800, 1).ConfigureAwait(false);
            await Load(w, text ?? "", null, true, cancel).ConfigureAwait(false);
            await WaitReady(w, 200, 3000, cancel).ConfigureAwait(false);
            var json = Text(await w.RunJs("JSON.stringify({ r: window.__swProblems || [] })").ConfigureAwait(false));
            var res = new List<ValidationProblem>();
            using var d = JsonDocument.Parse(json ?? "{}");
            if (d.RootElement.TryGetProperty("r", out var r) && (r.ValueKind == JsonValueKind.Array))
                foreach (var p in r.EnumerateArray())
                {
                    var message = p.TryGetProperty("m", out var m) ? m.GetString() : "?";
                    var line = p.TryGetProperty("l", out var l) && l.TryGetInt32(out var li) ? li : 0;
                    var column = p.TryGetProperty("c", out var c) && c.TryGetInt32(out var ci) ? ci : 0;
                    res.Add(p.TryGetProperty("s", out var s) && s.GetInt32() >= 2
                        ? ValidationProblem.Error(Name, message, line, column)
                        : ValidationProblem.Warning(Name, message, line, column));
                }
            return res;
        }

        /// <summary>
        /// The script that collects the problems of a page into window.__swProblems (s: 2 error, 1 warning; m: the message; l, c: the line and column).
        /// It's put in front of the page's html on the same line (the lines of the page's scripts stay the same).
        /// No "=>" anywhere: some browsers take a script with one for a function.
        /// </summary>
        const String ProblemsScript =
            "<script>(function(){var p=window.__swProblems=[];function add(s,m,l,c){if(p.length<100)p.push({s:s,m:String(m).slice(0,500),l:l||0,c:c||0});}" +
            "window.addEventListener('error',function(e){var t=e.target;if(t&&t!==window&&t.tagName){add(1,'Can\\'t load the '+t.tagName.toLowerCase()+' '+(t.currentSrc||t.src||t.href||''));}" +
            "else{add(2,e.message||'Script error',e.lineno,e.colno);}},true);" +
            "window.addEventListener('unhandledrejection',function(e){var r=e.reason,t=String((r&&r.message)||r);if(!fromFetch(t))add(2,'Unhandled promise rejection: '+t);});" +
            "var f=window.fetch,nf=0;if(f)window.fetch=function(u){return f.apply(this,arguments).catch(function(e){nf=1;add(1,'Can\\'t fetch '+String((u&&u.url)||u).slice(0,200)+' here (the check loads the page without its site or a session, so api calls fail): it isn\\'t an error of the page, check the api in another way');throw e;});};" +
            "function fromFetch(t){return nf&&/Failed to fetch|NetworkError|Load failed/.test(t);}" +
            "document.addEventListener('securitypolicyviolation',function(e){add(1,'Blocked by the content security policy: '+e.violatedDirective+' '+e.blockedURI);});" +
            "var ce=console.error;console.error=function(){var t=Array.prototype.map.call(arguments,String).join(' ');if(!fromFetch(t))add(1,'console.error: '+t);return ce.apply(console,arguments);};})();</script>";

        #endregion//Validate

        #region Beautify

        /// <summary>
        /// Beautify html: the browser parses it (its scripts don't run) and it's written again with an element a line, indented by two spaces, where that
        /// doesn't change how it's shown (an element whose content is only elements that aren't inline); text, inline elements, pre, textarea, script,
        /// style, svg and math are written as the browser serializes them. A text without html, head or body element stays a fragment.
        /// </summary>
        /// <param name="text">The html</param>
        /// <param name="extension">"html" or "htm"</param>
        /// <param name="cancel">Stop when cancelled</param>
        /// <returns>The beautified html (the same document)</returns>
        public async ValueTask<String> Beautify(String text, String extension, CancellationToken cancel)
        {
            text ??= "";
            var fragment = !DocumentRegex.IsMatch(text);
            using var hw = await OpenHtmlWindow(cancel).ConfigureAwait(false);
            var w = hw.W;
            await w.LoadUrl("about:blank").ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            var json = Text(await w.RunJs(String.Concat(BeautifyScript, "(", Js(text), ", ", fragment ? "true" : "false", ")")).ConfigureAwait(false));
            using var d = JsonDocument.Parse(json ?? "{}");
            return d.RootElement.TryGetProperty("r", out var r) && (r.ValueKind == JsonValueKind.String)
                ? r.GetString()
                : throw new InvalidOperationException("The browser didn't beautify the html");
        }

        /// <summary>
        /// A document (not a fragment): a doctype, an html, head or body element
        /// </summary>
        static readonly Regex DocumentRegex = new(@"<(!doctype|html|head|body)[\s>/]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>
        /// The function that beautifies html (the html and whether it is a fragment), it answers JSON.stringify({ r: html }).
        /// No "=>" anywhere: some browsers take a script with one for a function.
        /// </summary>
        const String BeautifyScript = """
            (function (src, fragment) {
                var doc = new DOMParser().parseFromString(src, 'text/html');
                var html = 'http://www.w3.org/1999/xhtml';
                function set(names) { var s = {}; names.split(' ').forEach(function (n) { s[n] = 1; }); return s; }
                //  As the browser serializes them: their content is text or raw
                var raw = set('pre textarea script style title xmp plaintext listing noscript template iframe');
                //  Inline: white space around them is shown
                var inline = set('a abbr acronym audio b bdi bdo big br button canvas cite code data del dfn em embed font i img input ins kbd label map mark meter object output picture progress q rp rt ruby s samp select small span strike strong sub sup svg math time tt u var video wbr');
                function blockOnly(e) {
                    if (e.namespaceURI !== html || raw[e.localName] || inline[e.localName] || !e.firstChild)
                        return false;
                    for (var n = e.firstChild; n; n = n.nextSibling) {
                        if (n.nodeType === 3) { if (/[^ \t\n\f\r]/.test(n.data)) return false; }
                        else if (n.nodeType === 1) { if (n.namespaceURI !== html || inline[n.localName]) return false; }
                        else if (n.nodeType !== 8) return false;
                    }
                    return true;
                }
                function attr(v) { return v.replace(/&/g, '&amp;').replace(/"/g, '&quot;').replace(/\u00a0/g, '&nbsp;'); }
                function start(e) {
                    var s = '<' + e.localName;
                    for (var i = 0; i < e.attributes.length; ++i) {
                        var a = e.attributes[i];
                        s += ' ' + a.name + (a.value === '' ? '' : '="' + attr(a.value) + '"');
                    }
                    return s + '>';
                }
                var out = [];
                function write(n, indent) {
                    if (n.nodeType === 8) { out.push(indent + '<!--' + n.data + '-->'); return; }
                    if (n.nodeType === 3) { var t = n.data.trim(); if (t) out.push(indent + n.data.replace(/^[ \t\n\f\r]+|[ \t\n\f\r]+$/g, '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/\u00a0/g, '&nbsp;')); return; }
                    if (n.nodeType !== 1) return;
                    if (!blockOnly(n)) { out.push(indent + n.outerHTML); return; }
                    out.push(indent + start(n));
                    for (var c = n.firstChild; c; c = c.nextSibling)
                        write(c, indent + '  ');
                    out.push(indent + '</' + n.localName + '>');
                }
                var dt = doc.doctype;
                if (dt && !fragment)
                    out.push('<!DOCTYPE ' + dt.name + (dt.publicId ? ' PUBLIC "' + dt.publicId + '"' + (dt.systemId ? ' "' + dt.systemId + '"' : '') : dt.systemId ? ' SYSTEM "' + dt.systemId + '"' : '') + '>');
                if (fragment) {
                    [doc.head, doc.body].forEach(function (p) { for (var c = p.firstChild; c; c = c.nextSibling) write(c, ''); });
                } else {
                    for (var c = doc.firstChild; c; c = c.nextSibling)
                        if (c.nodeType !== 10) write(c, '');
                }
                return JSON.stringify({ r: out.join('\n') + '\n' });
            })
            """;

        #endregion//Beautify

        #region Helpers

        /// <summary>
        /// A text as a javascript string literal (json; "&lt;", "&gt;" and "&amp;" escaped: no "=>" or "&lt;/script" in the script)
        /// </summary>
        static String Js(String text) => JsonSerializer.Serialize(text ?? "");

        /// <summary>
        /// Show html in a window: as a data url (the page's lines are the lines of its scripts' errors), a large one is written into an empty page
        /// (no url length limit; script errors are then numbered from the start of their script)
        /// </summary>
        /// <param name="w">The window</param>
        /// <param name="html">The html</param>
        /// <param name="baseUrl">The url that relative urls are relative to, null for none</param>
        /// <param name="problems">True to collect the page's problems (<see cref="ProblemsScript"/>)</param>
        /// <param name="cancel">Stop when cancelled</param>
        static async Task Load(IBrowserWindow w, String html, String baseUrl, bool problems, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var front = (problems ? ProblemsScript : "")
                + (String.IsNullOrWhiteSpace(baseUrl) ? "" : "<base href=\"" + baseUrl.Trim().Replace("&", "&amp;").Replace("\"", "&quot;") + "\">");
            if (front.Length > 0)
            {
                //  (after a doctype, so the page isn't in quirks mode)
                var m = DoctypeRegex.Match(html);
                var at = m.Success ? m.Length : 0;
                html = String.Concat(html.AsSpan(0, at), front, html.AsSpan(at));
            }
            var bytes = Encoding.UTF8.GetBytes(html);
            if (bytes.Length <= MaxDataUrlBytes)
            {
                await w.LoadUrl("data:text/html;charset=utf-8;base64," + System.Convert.ToBase64String(bytes), false).ConfigureAwait(false);
                return;
            }
            await w.LoadUrl("about:blank").ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            Text(await w.RunJs(String.Concat("(function (h) { document.open(); document.write(h); document.close(); return 1; })(", Js(html), ")")).ConfigureAwait(false));
        }

        /// <summary>
        /// The largest html that is shown as a data url (WebView2 takes urls up to 2 MB)
        /// </summary>
        const int MaxDataUrlBytes = 1400 * 1024;

        /// <summary>
        /// A doctype at the start of html (after white space and comments)
        /// </summary>
        static readonly Regex DoctypeRegex = new(@"^\uFEFF?\s*(<!--.*?-->\s*)*<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// Wait until the page has loaded (its readyState is "complete") and then for the network to be idle, at most a time
        /// </summary>
        static async Task WaitReady(IBrowserWindow w, int networkIdle, int timeout, CancellationToken cancel)
        {
            var end = Environment.TickCount64 + Math.Clamp(timeout, 0, 120000);
            while (Environment.TickCount64 < end)
            {
                cancel.ThrowIfCancellationRequested();
                var r = await w.RunJs("document.readyState").ConfigureAwait(false);
                if (r.Ok && (r.Value?.ToString()?.Contains("complete", StringComparison.Ordinal) ?? false))
                    break;
                await Task.Delay(30, cancel).ConfigureAwait(false);
            }
            var left = (int)Math.Max(0, end - Environment.TickCount64);
            if ((networkIdle > 0) && (left > 0))
                await w.WaitNetworkIdle(Math.Min(networkIdle, left), left).WaitAsync(cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// The text a script answered: a string as it is (some browsers answer it as json: it's read)
        /// </summary>
        /// <exception cref="InvalidOperationException">The script failed</exception>
        static String Text(BrowserJsResponse r)
        {
            if (!r.Ok)
                throw new InvalidOperationException("The browser failed to run a script: " + r.Message);
            var v = r.Value?.ToString();
            if ((v != null) && (v.Length >= 2) && (v[0] == '"'))
                v = JsonSerializer.Deserialize<String>(v);
            return v;
        }

        /// <summary>
        /// The number a script answered, 0 if it isn't one
        /// </summary>
        static double Number(BrowserJsResponse r)
            => Double.TryParse(Text(r), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

        #endregion//Helpers
    }
}
