using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver
{
    /// <summary>
    /// Converts markdown (GitHub flavored, <see cref="WebTools.MarkdownToHtml"/>) to html: a fragment, or a stand alone document (<see cref="MarkdownConvertOptions.Document"/>).
    /// Add it to a service manifest (or register an instance) to make it available through the service manager.
    /// </summary>
    public sealed class MarkdownFormatConverter : IFormatConverter
    {
        /// <inheritdoc />
        public String Name => "Markdown";

        /// <inheritdoc />
        public IReadOnlyList<String> From { get; } = ["md", "markdown"];

        /// <inheritdoc />
        public IReadOnlyList<String> To { get; } = ["html", "htm"];

        /// <summary>
        /// Convert markdown to html
        /// </summary>
        /// <param name="data">The markdown (UTF-8)</param>
        /// <param name="from">"md" or "markdown"</param>
        /// <param name="to">"html" or "htm"</param>
        /// <param name="options">A <see cref="MarkdownConvertOptions"/> (or the same as json), null for an html fragment</param>
        /// <param name="cancel">Not used (the conversion is fast)</param>
        /// <returns>The html (UTF-8)</returns>
        public ValueTask<ReadOnlyMemory<Byte>> Convert(ReadOnlyMemory<Byte> data, String from, String to, Object options, CancellationToken cancel)
        {
            var o = FormatConvertOptions.Of<MarkdownConvertOptions>(options);
            var md = FormatConvertOptions.Text(data);
            var html = o.Document ? WebTools.MarkdownToHtmlDocument(md, o.Title, null, o.Language) : WebTools.MarkdownToHtml(md);
            return ValueTask.FromResult<ReadOnlyMemory<Byte>>(Encoding.UTF8.GetBytes(html));
        }
    }

    /// <summary>
    /// The options of <see cref="MarkdownFormatConverter"/>
    /// </summary>
    public sealed class MarkdownConvertOptions
    {
        /// <summary>
        /// True for a stand alone html document (<see cref="WebTools.MarkdownToHtmlDocument"/>, inline styles), false for an html fragment
        /// </summary>
        public bool Document;

        /// <summary>
        /// The title of the document, null for the text of the first heading
        /// </summary>
        public String Title;

        /// <summary>
        /// The language of the document (the lang attribute)
        /// </summary>
        public String Language = "en";
    }
}
