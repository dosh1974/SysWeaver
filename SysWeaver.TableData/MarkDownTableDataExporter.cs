using System;
using System.Buffers;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Linq;


namespace SysWeaver.Data
{

    /// <summary>
    /// Export table data as a UTF-8 Markdown (GitHub flavored) table, with padded columns for readability in plain text.
    /// </summary>
    /// <remarks>
    /// Values are Markdown escaped, line breaks in values are replaced with &lt;br&gt;.
    /// Numeric columns are right aligned, columns without <see cref="TableDataColumnProps.WordWrap"/> use non breaking spaces.
    /// Hidden columns (<see cref="TableDataColumnProps.Hide"/>) are omitted. Columns with a "Url" format are rendered as links (unless the link uses an unsafe scheme, see <see cref="TableDataExporterTools.IsSafeLink(string)"/>).
    /// The exporter is stateless and thread safe.
    /// </remarks>
    public sealed class MarkDownTableDataExporter : ITableDataExporter
    {


        /// <summary>
        /// The shared instance.
        /// </summary>
        public static readonly MarkDownTableDataExporter Instance = new MarkDownTableDataExporter();

        /// <summary>
        /// Returns the <see cref="Name"/>.
        /// </summary>
        /// <returns>The name of the exporter.</returns>
        public override string ToString() => Name;

        /// <summary>
        /// Create a Markdown exporter, prefer using the shared <see cref="Instance"/>.
        /// </summary>
        public MarkDownTableDataExporter()
        {
        }




        /// <inheritdoc/>
        public String Name => "Mark down";

        /// <inheritdoc/>
        public String Desc => "A Markdown (MD) formatted text file";

        /// <inheritdoc/>
        public String Icon => "IconFileMD";

        /// <inheritdoc/>
        public double Order => 1000;

        /// <summary>
        /// Markdown emphasis wrapped around each column header (bold italic), not used when <see cref="TableDataExportOptions.NoHeaders"/> is set.
        /// </summary>
        public const String ColHeaderStyle = "***";

        /// <summary>
        /// Prefix of the line containing the table title (a level 3 heading), only written if the table has a title.
        /// </summary>
        public const String TitlePrefix = "### ";

        /// <summary>
        /// Always false, Markdown export doesn't require a signed in user.
        /// </summary>
        public bool RequireUser => false;

        static String FormatUrl(TableDataExporterTools.Formatter f, Object value, Object nextValue, TableDataColumn col, TableDataExporterTools.FormatInfo info)
        {
            if (value == null)
                return "";
            // Url;{0};{1}/README.md;Click to open "{3}".
            var valueText = f(value, nextValue, col);
            //  (the parts of the format are read once per column)
            var t = TableDataExporterTools.GetParts(col, info);
            var text = TableDataTextFormat.Format(TableDataExporterTools.GetIndexed(t, 1, "{0}"), valueText, nextValue);
            var link = TableDataTextFormat.Format(TableDataExporterTools.GetIndexed(t, 2, "{2}"), value, nextValue, text);
            if (String.IsNullOrEmpty(link))
                return text;
            switch (link[0])
            {
                case '*':
                case '^':
                case '-':
                    if (link.IndexOf("://", StringComparison.Ordinal) < 0)
                        return text;
                    link = link.Substring(1);
                    break;
                case '+':
                    link = link.Substring(1);
                    break;
            }
            if (!TableDataExporterTools.IsSafeLink(link))
                return text;
            var title = TableDataTextFormat.Format(TableDataExporterTools.GetIndexed(t, 3, "Click to open \"{3}\"."), value, nextValue, text, link);
            if (!String.IsNullOrEmpty(title))
                return String.Concat("\u0001[", StringTools.EscapeMD(text, true), "](", StringTools.EscapeMD(link), " \"", StringTools.EscapeMD(title).Replace("\"", "\\\""), "\")");
            return String.Concat("\u0001[", StringTools.EscapeMD(text, true), "](", StringTools.EscapeMD(link), ")");
        }

        static readonly IReadOnlyDictionary<String, TableDataExporterTools.SpecialInfoFormatter> Formatters = new Dictionary<String, TableDataExporterTools.SpecialInfoFormatter>(StringComparer.Ordinal)
        {
            { "Url", FormatUrl }

        }.Freeze();


        /// <summary>
        /// Get the Markdown text for a table.
        /// </summary>
        /// <param name="tableData">The table to convert. Without columns, the column count is taken from the first row and the headers are numbered.</param>
        /// <param name="context">Not used.</param>
        /// <param name="options">Export options.
        /// <see cref="TableDataExportOptions.Custom"/> is used as a prefix for every line (ex: for indentation or quoting),
        /// <see cref="TableDataExportOptions.NoHeaders"/> only removes the header emphasis, a header line is always written (required by Markdown).</param>
        /// <returns>The Markdown text.</returns>
        /// <remarks>Missing values (rows shorter than the column count, or rows without values) are written as empty cells, values beyond the column count are ignored.
        /// Every cell is formatted once (the text used to measure the column width is the text written).</remarks>
        public String GetMarkDownText(BaseTableData tableData, Object context = null, TableDataExportOptions options = null)
            => Build(tableData, options, null).ToString();

        /// <summary>
        /// Append a text padded with spaces to a width (as PadLeft / PadRight)
        /// </summary>
        static void AppendPadded(StringBuilder sb, String text, int width, bool rightAlign)
        {
            var pad = width - text.Length;
            if (pad <= 0)
            {
                sb.Append(text);
                return;
            }
            if (rightAlign)
                sb.Append(' ', pad).Append(text);
            else
                sb.Append(text).Append(' ', pad);
        }

        /// <summary>
        /// Build the Markdown text (see GetMarkDownText).
        /// Every cell is formatted once: the texts of the measure pass are kept and written (with formatters that return the same text for the same value, the result is the same as formatting twice).
        /// </summary>
        /// <param name="tableData">The table</param>
        /// <param name="options">The options, may be null</param>
        /// <param name="utf8">If not null, the text is encoded as the rows are written (when it has <see cref="TableDataExporterTools.FlushChars"/> chars):
        /// the returned text is then only the text after the encoded chars (see <see cref="TableDataExporterTools.Utf8Rows"/>)</param>
        /// <returns>The text (the rest of it when <paramref name="utf8"/> has encoded chars)</returns>
        static StringBuilder Build(BaseTableData tableData, TableDataExportOptions options, TableDataExporterTools.Utf8Rows utf8)
        {
            //  Measure and get data
            options = options ?? new TableDataExportOptions();
            String linePrefix = options?.Custom ?? "";
            var cols = tableData.Cols;
            var hs = options.NoHeaders ? "" : ColHeaderStyle;
            ValueTuple<TableDataExporterTools.Formatter, bool>[] colToStrings;
            bool[] hide;
            String[] colTitles;
            bool[] colNbsps;
            int coll;
            int visible = 0;
            //  Get column titles, functions and son
            if (cols != null)
            {
                //  With meta data
                coll = cols.Length;
                colNbsps = new bool[coll];
                colToStrings = new ValueTuple<TableDataExporterTools.Formatter, bool>[coll];
                hide = new bool[coll];
                colTitles = new String[coll];
                for (int i = 0; i < coll; ++i)
                {
                    var col = cols[i];
                    colToStrings[i] = TableDataExporterTools.GetWithInfo(col.Type, col.Format, Formatters);
                    if ((col.Props & TableDataColumnProps.Hide) != 0)
                    {
                        hide[i] = true;
                        continue;
                    }
                    //  (the same header as the other exporters: the title, else the name, with the UTC suffix of date columns; the condition was
                    //  inverted: a column without a title got a number instead of its name)
                    var title = TableDataExporterTools.GetHeader(col);
                    if (String.IsNullOrEmpty(title))
                        title = (visible + 1).ToString();
                    colTitles[visible] = title;
                    ++visible;
                    colNbsps[i] = (col.Props & TableDataColumnProps.WordWrap) == 0;
                }
            }
            else
            {
                //  Without meta data
                coll = tableData.Rows?.FirstOrDefault()?.Values?.Length ?? 0;
                colNbsps = new bool[coll];
                colToStrings = new ValueTuple<TableDataExporterTools.Formatter, bool>[coll];
                hide = new bool[coll];
                colTitles = new String[coll];
                for (int i = 0; i < coll; ++i)
                {
                    colTitles[i] = (i + 1).ToString();
                    colNbsps[i] = true;
                }
                visible = coll;
            }

            // Measure columns widths, keep the cell texts
            var rows = tableData.Rows;
            var rowCount = rows?.Length ?? 0;
            //  (the array is rented: for more than 10,000 cells a new one is a large object for every export)
            var cellCount = (long)rowCount * visible;
            var rentCells = cellCount <= MaxRentedCells;
            var cells = rentCells ? ArrayPool<String>.Shared.Rent((int)cellCount) : new String[cellCount];
            Span<int> colWidths = stackalloc int[coll];
            int ci = 0;
            for (int r = 0; r < rowCount; ++r)
            {
                var rowValues = rows[r].Values;
                var rowLen = rowValues?.Length ?? 0;
                for (int i = 0; i < coll; ++i)
                {
                    if (hide[i])
                        continue;

                    var ni = i + 1;
                    var value = i < rowLen ? rowValues[i] : null;
                    var nextValue = (ni < coll) && (ni < rowLen) ? rowValues[ni] : null;
                    var (fmt, rightAlign) = colToStrings[i];
                    if (fmt == null)
                        (fmt, rightAlign) = TableDataExporterTools.GetDefault(value);
                    var valueText = StringTools.EscapeMD(fmt(value, nextValue, cols == null ? null : cols[i]), colNbsps[i]);
                    //  (one search for the two chars, most cells have neither)
                    if (valueText.AsSpan().IndexOfAny('\r', '\n') >= 0)
                        valueText = valueText.Replace("\r", "").Replace("\n", "<br>");
                    cells[ci] = valueText;
                    ++ci;
                    var strLen = valueText.Length;
                    if (strLen > colWidths[i])
                        colWidths[i] = strLen;
                }
            }

            //  Build text

            StringBuilder sb = null;
            if (utf8 != null)
            {
                //  The text is encoded in parts: when the rows are more than a part, the builder has room for a part and a row at once (it's emptied after every part)
                long rowChars = linePrefix.Length + 1 + Environment.NewLine.Length;
                for (int i = 0; i < coll; ++i)
                    if (!hide[i])
                        rowChars += colWidths[i] + 3L;
                if ((rowChars * rowCount) >= TableDataExporterTools.FlushChars)
                    sb = new StringBuilder(TableDataExporterTools.FlushChars + (int)Math.Min(rowChars, 64 * 1024) + 256);
            }
            sb ??= new StringBuilder();

            //  Title
            if (!String.IsNullOrEmpty(tableData.Title))
                sb.Append(linePrefix).Append(TitlePrefix).Append(StringTools.EscapeMD(tableData.Title, true)).AppendLine("  ");

            //  Headers
            sb.Append(linePrefix);
            for (int i = 0, t = 0; i < coll; ++i)
            {
                if (hide[i])
                    continue;
                var title = String.Concat(hs, StringTools.EscapeMD(colTitles[t], true), hs);
                ++t;
                var mxLen = Math.Max(colWidths[i], title.Length);
                colWidths[i] = mxLen;
                var rightAlign = colToStrings[i].Item2;
                sb.Append("| ");
                AppendPadded(sb, title, mxLen, rightAlign);
                sb.Append(' ');
            }
            sb.AppendLine("|");

            //  Header underline and alignment
            sb.Append(linePrefix);
            for (int i = 0; i < coll; ++i)
            {
                if (hide[i])
                    continue;
                var mxLen = colWidths[i] + 2;
                var rightAlign = colToStrings[i].Item2;
                sb.Append('|');
                if (rightAlign)
                    sb.Append('-', mxLen - 1).Append(':');
                else
                    sb.Append(':').Append('-', mxLen - 1);
            }
            sb.AppendLine("|");

            //  Rows
            ci = 0;
            for (int r = 0; r < rowCount; ++r)
            {
                var rowValues = rows[r].Values;
                var rowLen = rowValues?.Length ?? 0;
                sb.Append(linePrefix);
                for (int i = 0; i < coll; ++i)
                {
                    if (hide[i])
                        continue;
                    var (fmt, rightAlign) = colToStrings[i];
                    //  The alignment of a cell without a column formatter depends on the value type
                    if (fmt == null)
                        rightAlign = TableDataExporterTools.GetDefault(i < rowLen ? rowValues[i] : null).Item2;
                    sb.Append("| ");
                    AppendPadded(sb, cells[ci], colWidths[i], rightAlign);
                    ++ci;
                    sb.Append(' ');
                }
                sb.AppendLine("|");
                //  The text so far is encoded (the same bytes as encoding the whole text at the end), so the text of a large file is not kept
                if ((utf8 != null) && (sb.Length >= TableDataExporterTools.FlushChars))
                    utf8.AddAll(sb, r + 1, rowCount);
            }
            if (rentCells)
            {
                Array.Clear(cells, 0, (int)cellCount);
                ArrayPool<String>.Shared.Return(cells);
            }
            return sb;
        }

        /// <summary>
        /// The array of the cell texts is rented for tables of up to this many cells
        /// </summary>
        const int MaxRentedCells = 1024 * 1024;

        /// <summary>
        /// Export the table as a Markdown file (completes synchronously), see <see cref="GetMarkDownText(BaseTableData, object, TableDataExportOptions)"/>.
        /// </summary>
        /// <param name="tableData">The table to export.</param>
        /// <param name="context">Not used.</param>
        /// <param name="options">Export options, see <see cref="GetMarkDownText(BaseTableData, object, TableDataExportOptions)"/>.</param>
        /// <returns>A file named "[Filename].md" (default "Table.md") with the <see cref="Mimes.MarkdownText"/> mime type.</returns>
        public Task<MemoryFile> Export(BaseTableData tableData, Object context = null, TableDataExportOptions options = null)
        {
            options = options ?? new TableDataExportOptions();
            //  The rows of a table with many rows are encoded as they are written (a small table: the whole text at the end, as before)
            var utf8 = (tableData.Rows?.Length ?? 0) >= EncodeRowsFrom ? new TableDataExporterTools.Utf8Rows() : null;
            Byte[] data;
            try
            {
                var text = Build(tableData, options, utf8);
                data = (utf8 != null) && (utf8.Chars > 0) ? utf8.End(text) : TableDataExporterTools.GetUtf8Bytes(text);
            }
            finally
            {
                utf8?.Dispose();
            }
            var name = String.IsNullOrEmpty(options.Filename) ? "Table" : options.Filename;
            return Task.FromResult(new MemoryFile(name + ".md", Mimes.MarkdownText, data));
        }

        /// <summary>
        /// The rows of a table with this many rows are encoded as they are written (see <see cref="TableDataExporterTools.Utf8Rows"/>)
        /// </summary>
        const int EncodeRowsFrom = 64;
    }

}
