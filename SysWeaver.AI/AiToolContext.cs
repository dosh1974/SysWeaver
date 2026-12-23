using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using SysWeaver.Net;

namespace SysWeaver.AI
{



    /// <summary>
    /// The context of a tool call in a chat session (properties of the session, links and files attached to the response message)
    /// </summary>
    public sealed class AiToolContext : IAiToolContext
    {
        /// <summary>
        /// The chat session that the tool is called from
        /// </summary>
        public readonly IAiChatSession Session;


        /// <inheritdoc />
        public void SetProperty<T>(String key, T value)
            => Session.SetProperty(key, value);

        /// <inheritdoc />
        public bool TryGetProperty<T>(String key, out T value)
            => Session.TryGetProperty(key, out value);

        /// <inheritdoc />
        public bool TryRemoveProperty<T>(String key, out T value)
            => Session.TryRemoveProperty(key, out value);


        /// <summary>
        /// Add a link to something (displayed in chat)
        /// </summary>
        /// <param name="url">The local or absolute url to the file</param>
        public void AddLink(String url)
        {
            url = ToSiteRelative(url);
            var link = Link;
            lock (link)
            {
                if (link.Length > 0)
                    link.Append(';');
                link.Append(url);
            }
        }

        /// <summary>
        /// Add a link that shows a copy of another url (ex: a file of the file store copied to the message), so that a link stored of that url
        /// replaces it (<see cref="ReplaceLink(String, String)"/>)
        /// </summary>
        /// <param name="url">The url of the copy, that is displayed</param>
        /// <param name="source">The url that the AI displayed</param>
        internal void AddLink(String url, String source)
        {
            url = ToSiteRelative(url);
            var link = Link;
            lock (link)
            {
                Sources.GetOrCreateValue(link)[LinkKey(url)] = LinkKey(source);
                if (link.Length > 0)
                    link.Append(';');
                link.Append(url);
            }
        }

        /// <summary>
        /// The urls that the displayed copies show (by the link builder of a message: the tool calls of an answer share it), by site local url
        /// </summary>
        static readonly ConditionalWeakTable<StringBuilder, Dictionary<String, String>> Sources = new();

        /// <summary>
        /// Replace a displayed url by another one (ex: a stored link of the url), so that the message shows the file once
        /// </summary>
        /// <param name="url">The displayed url, or the url that a displayed copy shows (relative or absolute, escaped or not)</param>
        /// <param name="with">The url to show instead</param>
        /// <returns>True if the url was displayed (and is replaced)</returns>
        internal bool ReplaceLink(String url, String with)
        {
            with = ToSiteRelative(with);
            var key = LinkKey(url);
            var withKey = LinkKey(with);
            if ((key.Length <= 0) || (withKey.Length <= 0))
                return false;
            var link = Link;
            lock (link)
            {
                var parts = link.ToString().Split(';', StringSplitOptions.RemoveEmptyEntries);
                Sources.TryGetValue(link, out var sources);
                bool found = false;
                for (int i = 0; i < parts.Length; ++i)
                {
                    var partKey = LinkKey(parts[i]);
                    //  (the url itself, or a copy of it)
                    if ((partKey != key) && ((sources == null) || !sources.TryGetValue(partKey, out var source) || (source != key)))
                        continue;
                    parts[i] = with;
                    found = true;
                }
                if (!found)
                    return false;
                //  (shown once, also when it was displayed already)
                var seen = new HashSet<String>(StringComparer.Ordinal);
                link.Clear();
                foreach (var x in parts)
                {
                    if (!seen.Add(LinkKey(x)))
                        continue;
                    if (link.Length > 0)
                        link.Append(';');
                    link.Append(x);
                }
                return true;
            }
        }

        /// <summary>
        /// An absolute url of this site as an url relative to the chat page ("../storage/..."), any other url as it is.
        /// The chat shows a site relative url in the viewer of its file type (ex: the media player), an absolute url counts as another site's.
        /// </summary>
        String ToSiteRelative(String url)
        {
            var prefix = Request?.Prefix;
            if (String.IsNullOrEmpty(prefix) || (url == null))
                return url;
            if (!prefix.EndsWith('/'))
                prefix += "/";
            var u = url.Trim();
            return (u.Length > prefix.Length) && u.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? String.Concat("../", u.AsSpan(prefix.Length)) : url;
        }

        /// <summary>
        /// The site local, unescaped form of an url (to compare urls)
        /// </summary>
        String LinkKey(String url)
        {
            var u = Uri.UnescapeDataString(url?.Trim() ?? "");
            var prefix = Request?.Prefix;
            if (!String.IsNullOrEmpty(prefix) && u.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                u = u.Substring(prefix.Length);
            while (u.StartsWith("../", StringComparison.Ordinal))
                u = u.Substring(3);
            return u.TrimStart('/');
        }

        /// <summary>
        /// Attach some data as a file to a message
        /// </summary>
        /// <param name="mime">The mimetype of the file</param>
        /// <param name="data">The file as a data url ("data:" + mime + ";base64," + base64 data); for the bytes of a file (a text too) use
        /// <see cref="AddMessageFile(String, ReadOnlyMemory{Byte}, String)"/></param>
        /// <param name="filename">The name of the file</param>
        /// <returns>The local url to the file</returns>
        public String AddMessageFile(String mime, String data, String filename)
            => SaveFile(mime, data, filename);


        /// <summary>
        /// Attach some data as a file to a message
        /// </summary>
        /// <param name="mime">The mimetype of the file</param>
        /// <param name="data">The data of the file</param>
        /// <param name="filename">The name of the file</param>
        /// <returns>The local url to the file</returns>
        public String AddMessageFile(String mime, ReadOnlyMemory<Byte> data, String filename)
        {
            //  Without a data url (base64 encoding and decoding) if the save function can save bytes
            var saveBytes = SaveBytes;
            if (saveBytes != null)
                return saveBytes(mime, data, filename);
            return SaveFile(mime, ToDataUrl(mime, data), filename);
        }

        const String DataUrlPrefix = "data:";
        const String DataUrlBase64 = ";base64,";

        /// <summary>
        /// Same as String.Concat("data:", mime, ";base64," + Convert.ToBase64String(data.Span)) using a single allocation (the data can be large)
        /// </summary>
        /// <param name="mime">The mime type (null is treated as empty)</param>
        /// <param name="data">The data</param>
        /// <returns>A data url</returns>
        static String ToDataUrl(String mime, ReadOnlyMemory<Byte> data)
        {
            mime ??= "";
            var len = (long)DataUrlPrefix.Length + mime.Length + DataUrlBase64.Length + ((data.Length + 2L) / 3) * 4;
            //  Convert.ToBase64String throws an OutOfMemoryException if the result is too large
            if (len > int.MaxValue)
                throw new OutOfMemoryException();
            return String.Create((int)len, (mime, data), static (d, s) =>
            {
                DataUrlPrefix.CopyTo(d);
                var p = DataUrlPrefix.Length;
                s.mime.CopyTo(d.Slice(p));
                p += s.mime.Length;
                DataUrlBase64.CopyTo(d.Slice(p));
                p += DataUrlBase64.Length;
                Convert.TryToBase64Chars(s.data.Span, d.Slice(p), out _);
            });
        }

        /// <summary>
        /// Attach some data to a message
        /// </summary>
        /// <param name="data">The data object to attach</param>
        /// <returns>The local url to the data</returns>
        public String AddMessageData(Object data)
            => SaveData(data);

        /// <summary>
        /// The temporary file store of the chat (the store of the chat that its agents belong to), null if there is none
        /// </summary>
        public IAiFileStore FileStore => (Session as AiChatSessionBase)?.GetFileStore(Request?.Session);

        /// <summary>
        /// The request of the tool call, may be null
        /// </summary>
        readonly HttpServerRequest Request;

        readonly StringBuilder Link;
        readonly Func<String, String, String, String> SaveFile;
        readonly Func<String, ReadOnlyMemory<Byte>, String, String> SaveBytes;
        readonly Func<Object, String> SaveData;
        internal AiToolContext(IAiChatSession session, StringBuilder link, Func<String, String, String, String> saveFile, Func<Object, String> saveData, HttpServerRequest request)
        {
            Session = session;
            Link = link;
            SaveFile = saveFile;
            SaveBytes = (saveFile?.Target as AiFileSaver)?.SaveBytes;
            SaveData = saveData;
            Request = request;
        }

    }

    /// <summary>
    /// A file save function that can also save bytes.
    /// The <see cref="Save"/> method is passed as the (data url or text based) save file delegate (ex: to <see cref="IAiChatSession.CompleteUpdate"/>),
    /// the <see cref="AiToolContext"/> uses <see cref="SaveBytes"/> for binary data (no base64 encoding and decoding).
    /// </summary>
    /// <remarks>
    /// The save file delegate must be the <see cref="Save"/> method itself (<c>saveFile: saver.Save</c>), the saver is found through the target of the delegate:
    /// a delegate that wraps it (ex: a lambda that calls <see cref="Save"/>) saves binary data as a data url.
    /// </remarks>
    /// <example>
    /// <code>
    /// var saver = new AiFileSaver(
    ///     (mime, data, filename) => message.AddFileData(mime, data, ..),     // a data url or text
    ///     (mime, bytes, filename) => message.AddFileData(mime, bytes, ..));  // the same file from bytes
    /// await session.CompleteUpdate(text, extraData, request, onUpdate, saver.Save, saveData, onTools, debug, from, onUsage);
    /// </code>
    /// </example>
    public sealed class AiFileSaver
    {
        /// <summary>
        /// Create a file saver
        /// </summary>
        /// <param name="saveText">Save a file from a data url or text (mime, data, filename), returns an url</param>
        /// <param name="saveBytes">Save a file from bytes (mime, data, filename), returns an url, must give the same result as saving the data url of the bytes.
        /// Null saves binary data as a data url using <paramref name="saveText"/></param>
        /// <exception cref="ArgumentNullException"><paramref name="saveText"/> is null (DEBUG builds only).</exception>
        public AiFileSaver(Func<String, String, String, String> saveText, Func<String, ReadOnlyMemory<Byte>, String, String> saveBytes)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(saveText);
#endif//DEBUG
            SaveText = saveText;
            SaveBytes = saveBytes;
        }

        readonly Func<String, String, String, String> SaveText;

        /// <summary>
        /// Save a file from bytes (mime, data, filename), returns an url
        /// </summary>
        public readonly Func<String, ReadOnlyMemory<Byte>, String, String> SaveBytes;

        /// <summary>
        /// Save a file from a data url or text
        /// </summary>
        /// <param name="mime">The mime type</param>
        /// <param name="data">A data url or text</param>
        /// <param name="filename">The file name</param>
        /// <returns>The url</returns>
        public String Save(String mime, String data, String filename) => SaveText(mime, data, filename);
    }

}
