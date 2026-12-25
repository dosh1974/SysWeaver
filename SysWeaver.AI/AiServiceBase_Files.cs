using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Data;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        #region File store tools

        /// <summary>
        /// The longest text GetDocument answers in one call (chars)
        /// </summary>
        const int MaxReadChars = 200_000;

        /// <summary>
        /// The most lines that the Changed excerpt of a document result has
        /// </summary>
        const int MaxChangedLines = 40;

        /// <summary>
        /// The most chars of a line that the Changed excerpt of a document result shows (a minified line can be the whole document)
        /// </summary>
        const int MaxChangedLineChars = 300;

        /// <summary>
        /// The most problems a document result lists
        /// </summary>
        const int MaxProblems = 20;

        /// <summary>
        /// The tool context and file store of a tool call
        /// </summary>
        static (IAiToolContext Context, AiFileStore Store) GetStore(HttpServerRequest request)
        {
            var c = request?.Properties[RequestAiToolContext] as IAiToolContext;
            var s = c?.FileStore as AiFileStore;
            if (s == null)
                throw new Exception("There is no file store in this chat");
            return (c, s);
        }

        /// <summary>
        /// What made a file: the agent's name in an agent's chat, else null
        /// </summary>
        internal static String CreatedBy(IAiToolContext c)
            => (c as AiToolContext)?.Session is AiChatSessionBase s && (s.ParentChat != null) ? s.AgentName : null;

        /// <summary>
        /// The extension of a file name (lower case, without the dot)
        /// </summary>
        static String ExtOf(String name)
            => Path.GetExtension(name ?? "").TrimStart('.').ToLowerInvariant();

        /// <summary>
        /// The line starts of a text (a text that ends with a line break has no empty line after it)
        /// </summary>
        static List<int> LineStarts(String text)
        {
            var l = new List<int>();
            if (text.Length <= 0)
                return l;
            l.Add(0);
            for (int i = text.IndexOf('\n'); (i >= 0) && (i + 1 < text.Length); i = text.IndexOf('\n', i + 1))
                l.Add(i + 1);
            return l;
        }

        static int CountLines(String text) => LineStarts(text).Count;

        /// <summary>
        /// The line break of a text ("\r\n" if its first line break is one)
        /// </summary>
        static String LineBreak(String text)
        {
            var i = text.IndexOf('\n');
            return (i > 0) && (text[i - 1] == '\r') ? "\r\n" : "\n";
        }

        /// <summary>
        /// Count the (not overlapping) occurrences of a text
        /// </summary>
        static int Count(String text, String find)
        {
            int n = 0;
            for (int i = text.IndexOf(find, StringComparison.Ordinal); i >= 0; i = text.IndexOf(find, i + find.Length, StringComparison.Ordinal))
                ++n;
            return n;
        }

        /// <summary>
        /// Where a text occurs when white space doesn't count (only the characters that aren't white space have to match, in order, with any
        /// white space between them)
        /// </summary>
        /// <param name="text">The text to look in</param>
        /// <param name="find">The text to find</param>
        /// <returns>Where each (not overlapping) occurrence starts in the text and its length, from the first non white space character to the last</returns>
        static List<(int At, int Length)> FindLoose(String text, String find)
        {
            var res = new List<(int, int)>();
            var f = String.Concat(find.Where(c => !Char.IsWhiteSpace(c)));
            if (f.Length <= 0)
                return res;
            var pos = new List<int>(text.Length);
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; ++i)
                if (!Char.IsWhiteSpace(text[i]))
                {
                    pos.Add(i);
                    sb.Append(text[i]);
                }
            var dense = sb.ToString();
            for (int d = dense.IndexOf(f, StringComparison.Ordinal); d >= 0; d = dense.IndexOf(f, d + f.Length, StringComparison.Ordinal))
            {
                int from = pos[d], to = pos[d + f.Length - 1] + 1;
                res.Add((from, to - from));
            }
            return res;
        }

        /// <summary>
        /// The text of a document to put into another one (<see cref="AiDocumentEdit.TextOf"/>): json compact and without comments
        /// </summary>
        /// <param name="store">The store of the documents</param>
        /// <param name="url">The url of the document</param>
        /// <returns>The text</returns>
        static String TextOfDocument(AiFileStore store, String url)
        {
            var e = store.GetDocument(url);
            var (text, _) = store.GetDocumentText(e);
            if (!JsonTextFormat.Instance.Extensions.Contains(ExtOf(e.Name)))
                return text;
            try
            {
                return JsonTextFormat.Compact(text);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new ArgumentException("The document " + url.ToQuoted() + " isn't valid json: " + ex.Message);
            }
        }

        /// <summary>
        /// The longest text that is told with an edit that failed (it saves the request that reads it)
        /// </summary>
        const int MaxTextNow = 4000;

        /// <summary>
        /// The text as it is now, for an edit that failed: with line numbers, empty for a long one
        /// </summary>
        static String TextNow(String text)
        {
            if (text.Length > MaxTextNow)
                return "";
            var lines = text.TrimEnd('\n').Split('\n');
            return "\nThe document as it is now:\n" + String.Join('\n', lines.Select((x, i) => (i + 1) + "\t" + x.TrimEnd('\r')));
        }

        /// <summary>
        /// A text of an edit whose every quote is escaped (\"), copied from the json of a tool's answer: unescaped. Others as they are.
        /// </summary>
        static String Unescaped(String text)
        {
            if ((text == null) || !text.Contains("\\\"", StringComparison.Ordinal))
                return text;
            for (int i = 0; i < text.Length; ++i)
                if ((text[i] == '"') && ((i == 0) || (text[i - 1] != '\\')))
                    return text;
            return text.Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        /// <summary>
        /// Apply edits to a text
        /// </summary>
        /// <returns>The new text</returns>
        /// <exception cref="ArgumentException">An edit can't be applied (nothing is changed)</exception>
        /// <param name="text">The text</param>
        /// <param name="edits">The edits</param>
        /// <param name="textOf">Gets the text of a document by its url (<see cref="AiDocumentEdit.TextOf"/>), null if there are no documents</param>
        static String ApplyEdits(String text, AiDocumentEdit[] edits, Func<String, String> textOf = null)
        {
            if ((edits == null) || (edits.Length <= 0))
                throw new ArgumentException("No edits");
            for (int i = 0; i < edits.Length; ++i)
            {
                var e = edits[i] ?? throw new ArgumentException("Edit " + (i + 1) + " is empty");
                var no = "Edit " + (i + 1) + ": ";
                String insert = null;
                if (!String.IsNullOrWhiteSpace(e.TextOf))
                {
                    if (textOf == null)
                        throw new ArgumentException(no + "TextOf needs a file store, nothing was changed");
                    try
                    {
                        insert = textOf(e.TextOf.Trim());
                    }
                    catch (Exception ex) when (ex is not ArgumentException)
                    {
                        throw new ArgumentException(no + ex.Message + ", nothing was changed");
                    }
                }
                if (!String.IsNullOrEmpty(e.Find))
                {
                    var rep = insert ?? e.Replace ?? "";
                    var find = e.Find;
                    var n = Count(text, find);
                    if ((n <= 0) && (Unescaped(find) is { } plain) && (plain != find) && (FindLoose(text, plain).Count > 0))
                    {
                        find = plain;
                        rep = insert ?? Unescaped(rep);
                        n = Count(text, find);
                    }
                    if ((n > 1) && !e.All)
                        throw new ArgumentException(no + "the Find text occurs " + n + " times, add more of the text around it to make it unique (or set All to replace all), nothing was changed");
                    if (n > 0)
                    {
                        if (e.All)
                        {
                            text = text.Replace(find, rep, StringComparison.Ordinal);
                        }
                        else
                        {
                            var p = text.IndexOf(find, StringComparison.Ordinal);
                            text = String.Concat(text.AsSpan(0, p), rep, text.AsSpan(p + find.Length));
                        }
                        continue;
                    }
                    //  Not as it is: with any white space (the AI's copy of a text is often indented or wrapped differently)
                    var loose = FindLoose(text, find);
                    if (loose.Count <= 0)
                        throw new ArgumentException(no + "the Find text isn't in the document (GetDocument shows the text as it is now), nothing was changed");
                    if ((loose.Count > 1) && !e.All)
                        throw new ArgumentException(no + "the Find text occurs " + loose.Count + " times, add more of the text around it to make it unique (or set All to replace all), nothing was changed");
                    for (int j = loose.Count - 1; j >= 0; --j)
                        text = String.Concat(text.AsSpan(0, loose[j].At), rep, text.AsSpan(loose[j].At + loose[j].Length));
                    continue;
                }
                if (e.FromLine <= 0)
                    throw new ArgumentException(no + "give Find (and Replace), or FromLine (and LineCount and Text), nothing was changed");
                var starts = LineStarts(text);
                var lines = starts.Count;
                if (e.FromLine > lines + 1)
                    throw new ArgumentException(no + "FromLine " + e.FromLine + " is after the end, the document has " + lines + " lines (" + (lines + 1) + " appends), nothing was changed");
                if (e.LineCount < 0)
                    throw new ArgumentException(no + "LineCount can't be negative, nothing was changed");
                var last = e.FromLine - 1 + e.LineCount;
                if (last > lines)
                    throw new ArgumentException(no + "lines " + e.FromLine + " to " + last + " don't exist, the document has " + lines + " lines, nothing was changed");
                var start = e.FromLine <= lines ? starts[e.FromLine - 1] : text.Length;
                var end = last < lines ? starts[last] : text.Length;
                var ins = insert ?? e.Text ?? "";
                //  (json lines with every quote escaped, between lines whose quotes aren't)
                if ((insert == null) && !text.Contains("\\\"", StringComparison.Ordinal))
                    ins = Unescaped(ins);
                var nl = LineBreak(text);
                if (ins.Length > 0)
                {
                    //  Lines end with a line break, unless they are the end of a text that doesn't
                    if (!ins.EndsWith('\n') && ((end < text.Length) || ((text.Length > 0) && (text[^1] == '\n'))))
                        ins += nl;
                    //  Appended after a last line without a line break
                    if ((start == text.Length) && (start > 0) && (text[start - 1] != '\n'))
                        ins = nl + ins;
                }
                text = String.Concat(text.AsSpan(0, start), ins, text.AsSpan(end));
            }
            return text;
        }

        /// <summary>
        /// The changed lines of a new text: their range ("12-15", "12" for one line) and, when asked for, the lines with their numbers and 2 lines
        /// around them (long lines are cut). Both are null if nothing changed.
        /// </summary>
        static (String Range, String Lines) Excerpt(String prev, String next, bool lines)
        {
            if (String.Equals(prev, next, StringComparison.Ordinal))
                return (null, null);
            var d = AiDocumentDelta.Make(0, prev ?? "", next);
            var starts = LineStarts(next);
            if (starts.Count <= 0)
                return ("0", lines ? "(the document is empty)" : null);
            int LineOf(int pos)
            {
                var i = starts.BinarySearch(pos);
                return i >= 0 ? i : (~i) - 1;
            }
            var firstChanged = LineOf(Math.Min(d.Start, Math.Max(0, next.Length - 1)));
            var lastPos = Math.Max(d.Start, d.Start + d.NewLength - 1);
            var lastChanged = LineOf(Math.Min(lastPos, Math.Max(0, next.Length - 1)));
            var range = firstChanged == lastChanged
                ? (firstChanged + 1).ToString(CultureInfo.InvariantCulture)
                : String.Concat((firstChanged + 1).ToString(CultureInfo.InvariantCulture), "-", (lastChanged + 1).ToString(CultureInfo.InvariantCulture));
            if (!lines)
                return (range, null);
            var first = Math.Max(0, firstChanged - 2);
            var last = Math.Min(starts.Count - 1, lastChanged + 2);
            var sb = new StringBuilder();
            void Add(int i)
            {
                var s = starts[i];
                var e = i + 1 < starts.Count ? starts[i + 1] : next.Length;
                var line = next.AsSpan(s, e - s).TrimEnd("\r\n");
                sb.Append(i + 1).Append('\t');
                if (line.Length <= MaxChangedLineChars)
                    sb.Append(line);
                else
                    sb.Append(line[..MaxChangedLineChars]).Append(" ... (").Append(line.Length - MaxChangedLineChars).Append(" more chars)");
                sb.Append('\n');
            }
            if ((last - first + 1) <= MaxChangedLines)
            {
                for (int i = first; i <= last; ++i)
                    Add(i);
            }
            else
            {
                var half = MaxChangedLines / 2;
                for (int i = first; i < first + half; ++i)
                    Add(i);
                sb.Append("... (").Append(last - first + 1 - MaxChangedLines).Append(" more changed lines) ...\n");
                for (int i = last - half + 1; i <= last; ++i)
                    Add(i);
            }
            return (range, sb.ToString());
        }

        /// <summary>
        /// Validate a text with the validators of the chat (<see cref="IAiChatSession.AddValidator"/>) and of the service manager for its file name
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="name">The file name</param>
        /// <param name="c">The tool context (its chat's validators), may be null</param>
        /// <param name="type">The document's type (its validator), null for none</param>
        async Task<(bool Checked, bool HasErrors, String[] Problems)> ValidateText(String text, String name, IAiToolContext c, AiDocumentType type = null)
        {
            var chat = ChatOf(c);
            var replace = false;
            List<IValidator> vs;
            if (type?.ReplaceValidators ?? false)
            {
                vs = [];
                replace = true;
            }
            else
                vs = chat == null ? [] : chat.GetValidators(name, out replace);
            if (type?.Validator != null)
                vs.Insert(0, type.Validator);
            var sm = Manager;
            if (!replace && (sm != null))
                vs.AddRange(sm.GetValidators(ExtOf(name)));
            //  (a validator that loads the text, ex: a browser, can't read the file store: its files are put into the text, on the same lines)
            if ((vs.Count > 0) && (c?.FileStore is AiFileStore store) && (ExtOf(name) is "html" or "htm" or "css" or "svg"))
                (text, _) = await AiFileInliner.Inline(store, text).ConfigureAwait(false);
            var p = await MicroService.ServiceManager.RunValidators(vs, text, ExtOf(name)).ConfigureAwait(false);
            if (p == null)
                return (false, false, null);
            var errors = p.Any(x => x.Severity == ValidationSeverity.Error);
            var list = p.Take(MaxProblems).Select(x => x.ToString()).ToList();
            if (p.Count > MaxProblems)
                list.Add("... and " + (p.Count - MaxProblems) + " more");
            return (true, errors, list.Count > 0 ? list.ToArray() : null);
        }

        /// <summary>
        /// The chat of a tool call, null if it isn't one
        /// </summary>
        static AiChatSessionBase ChatOf(IAiToolContext c) => (c as AiToolContext)?.Session as AiChatSessionBase;

        /// <summary>
        /// Tell a document's type about a change made by a tool (<see cref="AiDocumentType.Changed"/>)
        /// </summary>
        /// <returns>The type's note, null for none</returns>
        static String Notify(AiFileStore store, AiFileEntry e, AiDocumentChanges kind, String text, int version, HttpServerRequest request)
        {
            var f = e?.Type?.Changed;
            if (f == null)
                return null;
            return f(new AiDocumentChange
            {
                Kind = kind,
                Url = e.Url,
                Name = e.Name,
                Text = text,
                Version = version,
                Store = store,
                Request = request,
            });
        }

        /// <summary>
        /// Two notes as one (null if both are null)
        /// </summary>
        static String Join(String a, String b)
            => String.IsNullOrEmpty(a) ? b : String.IsNullOrEmpty(b) ? a : String.Concat(a, "\n", b);

        /// <summary>
        /// A new document with errors is kept from this length (chars), to be corrected with small edits: writing a long text again costs the model far more
        /// than the edits. A shorter one is refused.
        /// </summary>
        const int MinKeptChars = 4000;

        /// <summary>
        /// Add a new document of a tool call: its type (of the chat, for its name) prepares its text, it is checked, added and its type is told
        /// </summary>
        async Task<AiDocumentResult> NewDocument(IAiToolContext c, AiFileStore store, String name, String text, bool validate, AiDocumentType type, HttpServerRequest request)
        {
            type ??= ChatOf(c)?.GetDocumentType(name);
            var prepare = type?.Prepare;
            if (prepare != null)
            {
                try
                {
                    text = prepare(text) ?? text;
                }
                catch
                {
                }
            }
            var (isChecked, errors, problems) = await ValidateText(text, name, c, type).ConfigureAwait(false);
            if (errors && validate && (text.Length < MinKeptChars))
                return Result(null, text, 0, false, isChecked, problems, default, "Not created: fix the errors, or create it with Validate false");
            var e = store.AddDocument(name, text, null, CreatedBy(c));
            e.Type = type;
            var note = Notify(store, e, AiDocumentChanges.Created, text, e.Version, request);
            if (errors && validate)
                note = Join("Created WITH ERRORS (see Problems), so that you don't have to write the text again: correct them with UpdateDocument on this url, all in one call "
                    + "(one that leaves an error needs Validate false). Don't send the whole text again.", note);
            return Result(e, text, e.Version, true, isChecked, problems, default, note);
        }

        /// <summary>
        /// Add a text that a tool made as a document of the chat's file store, as CreateDocument does. Problems don't stop it: they are in the answer.
        /// </summary>
        /// <param name="request">The request of the tool call</param>
        /// <param name="name">The name of the document, ex: "Logo.svg"</param>
        /// <param name="text">The text</param>
        /// <returns>The url, version, lines and problems of the document</returns>
        internal Task<AiDocumentResult> AddToolDocument(HttpServerRequest request, String name, String text)
        {
            var (c, store) = GetStore(request);
            return NewDocument(c, store, AiFileStore.CleanName(name, null), text, false, null, request);
        }

        static AiDocumentResult Result(AiFileEntry e, String text, int version, bool applied, bool isChecked, String[] problems, (String Range, String Lines) changed, String notice = null)
            => new AiDocumentResult
            {
                Url = e?.Url,
                Applied = applied,
                Version = version,
                Lines = CountLines(text ?? ""),
                Bytes = Encoding.UTF8.GetByteCount(text ?? ""),
                Checked = isChecked,
                Problems = problems,
                ChangedLines = changed.Range,
                Changed = changed.Lines,
                Notice = notice,
            };

        /// <summary>
        /// Create a text document (svg, html, json, js, css, md, txt, csv, source code ...) in the file store of this chat, to build and change it
        /// with UpdateDocument instead of writing it again. The answer has its url (use it for every other tool) and any problems the validator of
        /// its type found.
        /// </summary>
        /// <param name="args">The name and text</param>
        /// <param name="request"></param>
        /// <returns>The url, version, lines and problems (when Validate found errors: a long text is kept with a url to correct it with UpdateDocument, of a short one Applied is false and
        /// nothing is created)</returns>
        [AiTool("📝✨")]
        [AiHideMcp]
        async Task<AiDocumentResult> CreateDocument(AiCreateDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (c, store) = GetStore(request);
            return await NewDocument(c, store, AiFileStore.CleanName(args.Name, null), args.Text ?? "", args.Validate, null, request).ConfigureAwait(false);
        }

        /// <summary>
        /// The longest text file that OpenDocument opens (bytes)
        /// </summary>
        const int MaxOpenBytes = 4 << 20;

        /// <summary>
        /// Open a text file that isn't a document of the file store (a file of the user, of a message or that a tool made) as a document, to read
        /// it with GetDocument and change it with UpdateDocument. A document of the file store is answered as it is.
        /// </summary>
        /// <param name="args">The url of the file and the name of the document</param>
        /// <param name="request"></param>
        /// <returns>The url, version, lines and problems of the document</returns>
        [AiTool("📝📂")]
        [AiHideMcp]
        async Task<AiDocumentResult> OpenDocument(AiOpenDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            return await OpenAsDocument(args, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Open a text file as a document of the chat's file store, see <see cref="OpenDocument"/>
        /// </summary>
        async Task<AiDocumentResult> OpenAsDocument(AiOpenDocument args, HttpServerRequest request)
        {
            var (c, store) = GetStore(request);
            var url = args.Url?.Trim().Trim('"') ?? throw AiTool.MissingArgument(nameof(args.Url));
            var have = store.Find(url);
            if ((have?.Location == AiFileLocations.Document) && String.IsNullOrWhiteSpace(args.Name))
            {
                var (t, v) = store.GetDocumentText(have);
                return Result(have, t, v, true, false, null, default, "It is a document already");
            }
            var f = await AiImageTools.LoadImage(url, request).ConfigureAwait(false);
            if ((f?.Data == null) || (f.Data.Length > MaxOpenBytes))
                throw new ArgumentException(f?.Data == null ? "The file can't be read" : "The file is larger than " + (MaxOpenBytes >> 20) + " MB");
            var text = Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF');
            if (text.Contains('\0'))
                throw new ArgumentException("It isn't a text file");
            var name = AiFileStore.CleanName(String.IsNullOrWhiteSpace(args.Name) ? Path.GetFileName((f.Name ?? url).Split('?', '#')[0]) : args.Name, f.Mime);
            return await NewDocument(c, store, name, text, false, null, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Copy a document of the file store (to try changes and keep the original, or to start from it) without writing it out again
        /// </summary>
        /// <param name="args">The url of the document and the name of the copy</param>
        /// <param name="request"></param>
        /// <returns>The url, version, lines and problems of the copy</returns>
        [AiTool("📝📑")]
        [AiHideMcp]
        async Task<AiDocumentResult> CopyDocument(AiCopyDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (c, store) = GetStore(request);
            var e = store.GetDocument(args.Url);
            var (text, _) = store.GetDocumentText(e);
            var name = String.IsNullOrWhiteSpace(args.Name) ? e.Name : AiFileStore.CleanName(args.Name, null);
            //  (a copy with another kind of name gets the type of that name)
            var type = String.IsNullOrWhiteSpace(args.Name) ? e.Type : ChatOf(c)?.GetDocumentType(name) ?? e.Type;
            return await NewDocument(c, store, name, text, false, type, request).ConfigureAwait(false);
        }

        /// <summary>
        /// Change a document of the file store with small edits instead of writing it again: Find (exact text, must be unique) with Replace, or
        /// FromLine/LineCount with Text (line edits). Edits are applied in order and all or none are applied. The answer has the range of the
        /// changed lines and any problems the validator found; with GetChanges, also the changed lines with their numbers.
        /// </summary>
        /// <param name="args">The url and the edits</param>
        /// <param name="request"></param>
        /// <returns>The new version, the changed lines and problems (Applied is false and nothing is changed when an edit fails or Validate found errors)</returns>
        [AiTool("📝✏️")]
        [AiHideMcp]
        async Task<AiDocumentResult> UpdateDocument(AiUpdateDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (c, store) = GetStore(request);
            var e = store.GetDocument(args.Url);
            var (prev, version) = store.GetDocumentText(e);
            String text;
            try
            {
                text = ApplyEdits(prev, args.Edits, u => TextOfDocument(store, u));
            }
            catch (ArgumentException ex)
            {
                return Result(e, prev, version, false, false, [ex.Message + TextNow(prev)], default);
            }
            var (isChecked, errors, problems) = await ValidateText(text, e.Name, c, e.Type).ConfigureAwait(false);
            if (errors && args.Validate)
                return Result(e, prev, version, false, isChecked, problems, default, "Not changed: fix the errors in the edits, or update with Validate false (ex: while a part is being written)");
            var nv = store.SetDocumentText(e, version, text);
            var note = Notify(store, e, AiDocumentChanges.Changed, text, nv, request);
            return Result(e, text, nv, true, isChecked, problems, Excerpt(prev, text, args.GetChanges), note);
        }

        /// <summary>
        /// Read a document of the file store (or a range of its lines, or an earlier version). Line numbers are put in front of the lines by default:
        /// they aren't part of the text, leave them out of Find texts. Any other text file (one the user attached, a tool's result) is opened as a document
        /// first: the answer has the url to change it by.
        /// </summary>
        /// <param name="args">The url and what to read</param>
        /// <param name="request"></param>
        /// <returns>The text</returns>
        [AiTool("📝📖")]
        [AiHideMcp]
        async Task<AiDocumentText> GetDocument(AiGetDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (_, store) = GetStore(request);
            var url = args.Url?.Trim().Trim('"');
            if (!String.IsNullOrEmpty(url) && !store.IsStoreUrl(url) && (store.Find(url) == null))
                url = (await OpenAsDocument(new AiOpenDocument { Url = url }, request).ConfigureAwait(false)).Url;
            var e = store.GetDocument(url);
            var (text, version) = store.GetDocumentText(e, args.Version);
            var starts = LineStarts(text);
            var lines = starts.Count;
            var from = Math.Max(1, args.FromLine);
            var res = new AiDocumentText { Url = e.Url, Version = version, Lines = lines, FromLine = from };
            if (from > lines)
            {
                res.Text = "";
                res.Notice = lines <= 0 ? "The document is empty" : "FromLine is after the last line (" + lines + ")";
                return res;
            }
            var to = args.LineCount > 0 ? Math.Min(lines, from - 1 + args.LineCount) : lines;
            var sb = new StringBuilder();
            int i = from - 1;
            for (; i < to; ++i)
            {
                var s = starts[i];
                var end = i + 1 < lines ? starts[i + 1] : text.Length;
                var line = text.AsSpan(s, end - s).TrimEnd("\r\n");
                if ((sb.Length + line.Length) > MaxReadChars)
                    break;
                if (args.LineNumbers)
                    sb.Append(i + 1).Append('\t');
                sb.Append(line).Append('\n');
            }
            res.LineCount = i - (from - 1);
            res.Text = sb.ToString();
            if (i < to)
                res.Notice = "Cut at line " + i + " (the answer is limited to " + MaxReadChars + " chars), read the rest with FromLine " + (i + 1);
            return res;
        }

        /// <summary>
        /// Reformat a whole document for people to read (indents json, xml, svg ...). Only use it right before the document is shown to the user or
        /// saved, NEVER while building or changing it: every line changes, so the text, line numbers and Find texts you know are WRONG afterwards
        /// (read it again with GetDocument before any further edit).
        /// </summary>
        /// <param name="url">The url of the document</param>
        /// <param name="request"></param>
        /// <returns>The new version</returns>
        [AiTool("📝💅")]
        [AiHideMcp]
        async Task<AiDocumentResult> BeautifyDocument(String url, HttpServerRequest request)
        {
            var (_, store) = GetStore(request);
            var e = store.GetDocument(url);
            var (prev, version) = store.GetDocumentText(e);
            var ext = ExtOf(e.Name);
            var sm = Manager;
            String text;
            try
            {
                text = sm == null ? null : await sm.Beautify(prev, ext).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Result(e, prev, version, false, false, ["Can't be reformatted: " + ex.Message], default);
            }
            if (text == null)
                return Result(e, prev, version, false, false, null, default, "There is no beautifier for ." + ext + " files, the document wasn't changed");
            if (String.Equals(text, prev, StringComparison.Ordinal))
                return Result(e, prev, version, true, false, null, default, "The document was already formatted, it wasn't changed");
            var nv = store.SetDocumentText(e, version, text);
            var note = Notify(store, e, AiDocumentChanges.Changed, text, nv, request);
            return Result(e, text, nv, true, false, null, default,
                Join("The whole document was reformatted: the text, line numbers and Find texts you know are no longer valid. Read it again (GetDocument) before any further edit", note));
        }

        /// <summary>
        /// Check a document or text file with the validators of its type (the same checks as every change gets): ex: after changes made with
        /// Validate false, or a file that isn't a document
        /// </summary>
        /// <param name="url">The url of the document or file</param>
        /// <param name="request"></param>
        /// <returns>The document and its problems (Checked is false when there is no validator for its type)</returns>
        [AiTool("📝🔍")]
        [AiHideMcp]
        async Task<AiDocumentResult> ValidateDocument(String url, HttpServerRequest request)
        {
            var (c, store) = GetStore(request);
            var e = store.Find(url) ?? throw new Exception("There is no file " + url.ToQuoted() + " in the file store");
            String text;
            int version = 0;
            if (e.Location == AiFileLocations.Document)
                (text, version) = store.GetDocumentText(e);
            else
            {
                var f = await store.TryRead(url).ConfigureAwait(false) ?? throw new Exception("The file can't be read");
                text = Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF');
            }
            var (isChecked, _, problems) = await ValidateText(text, e.Name, c, e.Type).ConfigureAwait(false);
            return Result(e, text, version, true, isChecked, problems, default,
                isChecked ? (problems == null ? "No problems found" : null) : "There is no validator for ." + ExtOf(e.Name) + " files");
        }

        /// <summary>
        /// The time a conversion may take
        /// </summary>
        static readonly TimeSpan ConvertTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Convert a document or file to another format with the converters of the app (ex: md to html, svg or html to png); the result is a new
        /// file. Files of the file store that it links to are included.
        /// </summary>
        /// <param name="args">The url, the format, the converter's options and the name of the result</param>
        /// <param name="request"></param>
        /// <returns>The url of the new file</returns>
        [AiTool("📝🔄")]
        [AiHideMcp]
        async Task<AiConvertResult> ConvertDocument(AiConvertDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (c, store) = GetStore(request);
            var e = store.Find(args.Url) ?? throw new Exception("There is no file " + args.Url.ToQuoted() + " in the file store");
            if (e.Location == AiFileLocations.Folder)
                throw new Exception("A folder can't be converted");
            var to = (args.To ?? "").Trim().TrimStart('.').ToLowerInvariant();
            var sm = Manager ?? throw new Exception("There are no format converters");
            //  (a name with two extensions, ex: "Ring.paint.json", uses a converter of both when there is one, else of the last)
            var from = ExtOf(e.Name);
            var both = ExtOf(Path.GetFileNameWithoutExtension(e.Name ?? ""));
            if (both.Length > 0 && sm.GetFormatConversions().Any(x => x.StartsWith(both + "." + from + ">", StringComparison.Ordinal)))
                from = both + "." + from;
            if (sm.GetFormatConverter(from, to) == null)
            {
                var can = sm.GetFormatConversions().Where(x => x.StartsWith(from + ">", StringComparison.Ordinal)).Select(x => x[(from.Length + 1)..]).ToList();
                throw new Exception("There is no converter from ." + from + " to ." + to + (can.Count > 0 ? " (." + from + " converts to: " + String.Join(", ", can) + ")" : " (." + from + " files can't be converted)"));
            }
            var f = await store.TryRead(args.Url).ConfigureAwait(false) ?? throw new Exception("The file can't be read");
            ReadOnlyMemory<Byte> data = f.Data;
            String notice = null;
            if (AiFileStore.IsTextMime(e.Mime) || (e.Location == AiFileLocations.Document))
            {
                var (t, n) = await AiFileInliner.Inline(store, Encoding.UTF8.GetString(f.Data).TrimStart('\uFEFF')).ConfigureAwait(false);
                if (n > 0)
                {
                    data = Encoding.UTF8.GetBytes(t);
                    notice = n + " linked file(s) of the file store included";
                }
            }
            var options = String.IsNullOrWhiteSpace(args.Options) ? null : args.Options;
            var res = await sm.Convert(data, from, to, options, ConvertTimeout).ConfigureAwait(false) ?? throw new Exception("There is no converter from ." + from + " to ." + to);
            var name = Path.GetFileNameWithoutExtension(String.IsNullOrWhiteSpace(args.Name) ? e.Name : args.Name) + "." + to;
            var url = await StoreAgentFile(request, name, null, res).ConfigureAwait(false);
            return new AiConvertResult { Url = url, Bytes = res.Length, Notice = notice };
        }

        /// <summary>
        /// Make an earlier version of a document the current one (as a new version, so it can be undone too)
        /// </summary>
        /// <param name="args">The url and the version</param>
        /// <param name="request"></param>
        /// <returns>The new version</returns>
        [AiTool("📝⏪")]
        [AiHideMcp]
        AiDocumentResult RevertDocument(AiRevertDocument args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var version = args.Version;
            var (_, store) = GetStore(request);
            var e = store.GetDocument(args.Url);
            var (cur, cv) = store.GetDocumentText(e);
            String old;
            try
            {
                (old, _) = store.GetDocumentText(e, version);
            }
            catch (ArgumentException ex)
            {
                return Result(e, cur, cv, false, false, [ex.Message], default);
            }
            var nv = store.SetDocumentText(e, cv, old);
            var note = Notify(store, e, AiDocumentChanges.Changed, old, nv, request);
            return Result(e, old, nv, true, false, null, Excerpt(cur, old, false), Join("Version " + version + " is now version " + nv, note));
        }

        /// <summary>
        /// The most files ListFiles answers when the model doesn't say how many
        /// </summary>
        const int MaxListedFiles = 50;

        /// <summary>
        /// The row count of a request that doesn't say it
        /// </summary>
        static readonly long DefaultTableRows = new TableDataRequest().MaxRowCount;

        /// <summary>
        /// List the files of the file store of this chat (documents, images, renders, models, sounds ... that tools made here or in your agents),
        /// the last changed first. Tools and agents answer the urls of what they make: list only when you have lost one, or to clean up.
        /// </summary>
        /// <param name="r">Optional filters and order on the columns Url, Name, Mime, Size, Version, CreatedBy, Created, Modified, Temporary; 50 files unless MaxRowCount says more</param>
        /// <param name="request"></param>
        /// <returns>The files</returns>
        [AiTool("🗂️📋")]
        [AiHideMcp]
        AiListedFiles ListFiles(TableDataRequest r, HttpServerRequest request)
        {
            var (_, store) = GetStore(request);
            var rows = store.GetEntries().OrderByDescending(x => x.Modified).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => new AiStoredFileInfo
            {
                Url = x.Url,
                Name = x.Name,
                Location = x.Location,
                Mime = x.Mime,
                Size = x.Size,
                Version = x.Version,
                CreatedBy = x.CreatedBy,
                Created = x.Created,
                Modified = x.Modified,
                Temporary = x.Temporary,
            });
            r ??= new TableDataRequest();
            //  (the default of the request is for a page, not for a model's context)
            var max = r.MaxRowCount <= 0 || r.MaxRowCount == DefaultTableRows ? MaxListedFiles : r.MaxRowCount;
            r.MaxRowCount = 0;
            var found = TableDataTools.GetTyped(r, rows, "Files").Rows ?? [];
            return new AiListedFiles
            {
                Files = found.Take((int)Math.Min(max, int.MaxValue)).Select(x => new AiListedFile
                {
                    Url = x.Url,
                    Size = x.Size,
                    Version = x.Version > 1 ? x.Version : null,
                    CreatedBy = x.CreatedBy,
                }).ToArray(),
                Notice = found.Length > max ? String.Concat(max.ToString(), " of ", found.Length.ToString(), " files: filter on Name or CreatedBy, or ask for more with Row and MaxRowCount") : null,
            };
        }

        /// <summary>
        /// Delete files of the file store of this chat that aren't needed (drafts, failed attempts, intermediate results); a file of a folder
        /// deletes the whole folder. Files that the user should keep can be saved first (SaveFile).
        /// </summary>
        /// <param name="args">The urls and/or a name pattern</param>
        /// <param name="request"></param>
        /// <returns>What was deleted</returns>
        [AiTool("🗂️🗑️")]
        [AiHideMcp]
        AiDeleteFilesResult DeleteFiles(AiDeleteFiles args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var (_, store) = GetStore(request);
            List<String> deleted = new();
            List<String> notFound = new();
            List<String> kept = new();
            //  (the work itself isn't a temporary file)
            bool Keep(String url)
            {
                var why = store.GetDocumentType(url)?.InUse?.Invoke(store, store.GetUrl(url));
                if (why == null)
                    return false;
                kept.Add(url + ": " + why);
                return true;
            }
            foreach (var u in args.Urls ?? [])
            {
                if (String.IsNullOrWhiteSpace(u) || Keep(u))
                    continue;
                if (store.Delete(u))
                    deleted.Add(u);
                else
                    notFound.Add(u);
            }
            if (!String.IsNullOrWhiteSpace(args.Pattern))
                deleted.AddRange(store.DeleteMatching(args.Pattern, Keep));
            return new AiDeleteFilesResult
            {
                Deleted = deleted.ToArray(),
                NotFound = notFound.Count > 0 ? notFound.ToArray() : null,
                Kept = kept.Count > 0 ? kept.ToArray() : null,
            };
        }

        /// <summary>
        /// Save a file of the file store of this chat to the user's own storage, so it's kept after the chat (the files of the chat are removed when
        /// it's cleared or closed). Only for files the user wants to keep.
        /// </summary>
        /// <param name="args">The url and an optional name</param>
        /// <param name="request"></param>
        /// <returns>The url of the saved file</returns>
        [AiTool("🗂️💾")]
        [AiHideMcp]
        async Task<String> SaveFile(AiSaveFile args, HttpServerRequest request)
        {
            ArgumentNullException.ThrowIfNull(args);
            var us = UserStorage ?? throw new Exception("There is no user storage");
            if (request.Session?.Auth == null)
                throw new Exception("Only a signed in user can save files");
            var (_, store) = GetStore(request);
            var e = store.Find(args.Url) ?? throw new Exception("There is no file " + args.Url.ToQuoted() + " in the file store");
            if (e.Location == AiFileLocations.Folder)
                throw new Exception("A folder can't be saved, save its files one by one");
            var f = await store.TryRead(args.Url).ConfigureAwait(false) ?? throw new Exception("The file can't be read");
            var name = String.IsNullOrWhiteSpace(args.Name) ? Path.GetFileName(e.Name) : AiFileStore.CleanName(args.Name, e.Mime);
            return "../" + await us.StorePrivateFile(request, name, f.Data).ConfigureAwait(false);
        }

        /// <summary>
        /// The files of the file store can only be opened by the user in this session. In a chat with other users, get a url of a copy that
        /// every user of the chat can open (when you link to a file in your answer). Files shown with DisplayUrl are visible to everyone already.
        /// </summary>
        /// <param name="url">The url of the file</param>
        /// <param name="request"></param>
        /// <returns>The url to use in the answer</returns>
        [AiTool("🗂️👥")]
        [AiHideMcp]
        async Task<String> GetVisibleUrl(String url, HttpServerRequest request)
        {
            var (c, store) = GetStore(request);
            var e = store.Find(url) ?? throw new Exception("There is no file " + url.ToQuoted() + " in the file store");
            var chat = (c as AiToolContext)?.Session;
            if ((chat == null) || chat.IsPrivate)
                return e.Url;
            if (e.Location == AiFileLocations.Folder)
                throw new Exception("A folder can't be copied, use the urls of its files");
            var shared = store.GetSharedCopies(chat.JoinAuth ?? []);
            var name = Path.GetFileName(e.Name);
            if (e.Location == AiFileLocations.Disc)
                return await shared.AddDiscFile(name, e.DiscPath, false, e.Temporary, e.CreatedBy).ConfigureAwait(false);
            var f = await store.TryRead(url).ConfigureAwait(false) ?? throw new Exception("The file can't be read");
            return await shared.AddFile(name, e.Mime, f.Data, e.Temporary, e.CreatedBy).ConfigureAwait(false);
        }

        static readonly MethodInfo Method_CreateDocument = typeof(AiServiceBase).GetMethod(nameof(CreateDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_UpdateDocument = typeof(AiServiceBase).GetMethod(nameof(UpdateDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_OpenDocument = typeof(AiServiceBase).GetMethod(nameof(OpenDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_CopyDocument = typeof(AiServiceBase).GetMethod(nameof(CopyDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_GetDocument = typeof(AiServiceBase).GetMethod(nameof(GetDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_BeautifyDocument = typeof(AiServiceBase).GetMethod(nameof(BeautifyDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_ValidateDocument = typeof(AiServiceBase).GetMethod(nameof(ValidateDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_ConvertDocument = typeof(AiServiceBase).GetMethod(nameof(ConvertDocument), BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// The name of the ConvertDocument tool (an agent with converting tools of its own removes it: <see cref="AiQuerySessionBase.RemoveTool"/>)
        /// </summary>
        public static readonly String ConvertDocumentToolName = AiTool.GetToolName(Method_ConvertDocument);

        static readonly MethodInfo Method_RevertDocument = typeof(AiServiceBase).GetMethod(nameof(RevertDocument), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_ListFiles = typeof(AiServiceBase).GetMethod(nameof(ListFiles), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_DeleteFiles = typeof(AiServiceBase).GetMethod(nameof(DeleteFiles), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_SaveFile = typeof(AiServiceBase).GetMethod(nameof(SaveFile), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_GetVisibleUrl = typeof(AiServiceBase).GetMethod(nameof(GetVisibleUrl), BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>
        /// Add the file store tools to a chat session: the document tools (<see cref="AddTool_AddDocumentEditing"/>: text documents that are built
        /// with small edits) and the file tools (<see cref="AddTool_AddFileSupport"/>).
        /// The files are kept in the store of the chat (shared with its agents, <see cref="AiChatSessionBase.GetFileStore"/>).
        /// Default tools of every chat; an agent gets them when its template edits documents (<see cref="AiAgentTemplate.EditsDocuments"/>).
        /// </summary>
        /// <param name="s">The chat session</param>
        public void AddTool_AddDocumentSupport(IAiChatSession s)
        {
            AddTool_AddDocumentEditing(s);
            AddTool_AddFileSupport(s);
        }

        /// <summary>
        /// Add the document tools to a chat session: CreateDocument, UpdateDocument, GetDocument, OpenDocument, CopyDocument, RevertDocument, and the
        /// tools of the text formats of the service manager: ValidateDocument (validators), BeautifyDocument (beautifiers) and ConvertDocument (format
        /// converters). An agent that edits documents gets these (<see cref="AiAgentTemplate.EditsDocuments"/>).
        /// </summary>
        /// <param name="s">The chat session</param>
        public void AddTool_AddDocumentEditing(IAiChatSession s)
        {
            s.AddTool(this, Method_CreateDocument, null, PerfMon);
            s.AddTool(this, Method_UpdateDocument, null, PerfMon);
            s.AddTool(this, Method_GetDocument, null, PerfMon);
            s.AddTool(this, Method_OpenDocument, null, PerfMon);
            s.AddTool(this, Method_CopyDocument, null, PerfMon);
            s.AddTool(this, Method_RevertDocument, null, PerfMon);
            s.AddTool(this, Method_ValidateDocument, null, PerfMon);
            s.AddTool(this, Method_BeautifyDocument, null, PerfMon);
            s.AddTool(this, Method_ConvertDocument, null, PerfMon);
        }

        /// <summary>
        /// Add the file tools to a chat session: ListFiles and DeleteFiles, and in a chat that isn't an agent's SaveFile (when there is a user
        /// storage) and GetVisibleUrl (shared chats). Every agent gets ListFiles and DeleteFiles.
        /// </summary>
        /// <param name="s">The chat session</param>
        public void AddTool_AddFileSupport(IAiChatSession s)
        {
            s.AddTool(this, Method_ListFiles, null, PerfMon);
            s.AddTool(this, Method_DeleteFiles, null, PerfMon);
            if ((s as AiChatSessionBase)?.ParentChat != null)
                return;
            if (UserStorage != null)
                s.AddTool(this, Method_SaveFile, null, PerfMon);
            if (!s.IsPrivate)
                s.AddTool(this, Method_GetVisibleUrl, null, PerfMon);
        }

        /// <summary>
        /// Remove the file tools that every agent gets (<see cref="AddTool_AddFileSupport"/>) from an agent that doesn't work with files
        /// </summary>
        /// <param name="s">The chat session of the agent</param>
        public void RemoveTool_FileSupport(IAiChatSession s)
        {
            s.RemoveTool(GetToolName(Method_ListFiles));
            s.RemoveTool(GetToolName(Method_DeleteFiles));
        }

        #endregion//File store tools
    }
}
