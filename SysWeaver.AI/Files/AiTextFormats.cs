using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SysWeaver.AI
{
    /// <summary>
    /// Validates json and formats it with indents. Like the json readers of SysWeaver, comments (// and /* */) and trailing commas are allowed;
    /// the beautifier keeps the comments and leaves out the trailing commas. Registered by the <see cref="AiFileStoreService"/>.
    /// </summary>
    public sealed class JsonTextFormat : IValidator, IBeautifier
    {
        JsonTextFormat()
        {
        }

        /// <summary>
        /// The instance
        /// </summary>
        public static readonly JsonTextFormat Instance = new();

        /// <inheritdoc />
        public String Name => "Json";

        /// <inheritdoc />
        public IReadOnlyList<String> Extensions { get; } = ["json", "jsonc", "geojson", "webmanifest"];

        /// <summary>
        /// How SysWeaver reads json: comments and trailing commas are allowed
        /// </summary>
        public static readonly JsonDocumentOptions ReadOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 256,
        };

        /// <inheritdoc />
        public ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            var p = Check(text);
            return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>(p == null ? [] : [p]);
        }

        /// <summary>
        /// Check that a text is json (comments and trailing commas are allowed)
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The error, null if it is json</returns>
        internal static ValidationProblem Check(String text)
        {
            try
            {
                using var d = JsonDocument.Parse(text ?? "", ReadOptions);
                return null;
            }
            catch (JsonException ex)
            {
                var line = (int)((ex.LineNumber ?? -1) + 1);
                var col = (int)((ex.BytePositionInLine ?? -1) + 1);
                return ValidationProblem.Error(Instance.Name, CleanMessage(ex.Message), line, col);
            }
        }

        /// <summary>
        /// The message without the position (it's in the problem)
        /// </summary>
        static String CleanMessage(String m)
        {
            var i = m.IndexOf(" LineNumber:", StringComparison.Ordinal);
            return (i > 0 ? m.Substring(0, i) : m).Trim().TrimEnd('.');
        }

        /// <inheritdoc />
        public ValueTask<String> Beautify(String text, String extension, CancellationToken cancel)
            => ValueTask.FromResult(Format(text));

        /// <summary>
        /// Make json compact: no white space, comments or trailing commas (numbers are kept as written, strings keep their characters)
        /// </summary>
        /// <param name="text">The json (comments and trailing commas are allowed)</param>
        /// <returns>The compact json</returns>
        /// <exception cref="JsonException">The text isn't json</exception>
        public static String Compact(String text)
        {
            using var d = JsonDocument.Parse(text ?? "", ReadOptions);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = false }))
                d.RootElement.WriteTo(w);
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        /// <summary>
        /// Format json with an indent of 2 spaces: strings, numbers and comments are kept exactly as written, a comment stays on the line of
        /// the value before it when it was written there, trailing commas are left out
        /// </summary>
        /// <param name="text">The json</param>
        /// <returns>The formatted json</returns>
        /// <exception cref="JsonException">The text isn't json</exception>
        public static String Format(String text)
        {
            var src = Encoding.UTF8.GetBytes(text ?? "");
            var r = new Utf8JsonReader(src, new JsonReaderOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Allow,
                MaxDepth = 256,
            });
            var sb = new StringBuilder(src.Length + (src.Length >> 1));
            //  The state of each open container: true when something was written in it
            var used = new Stack<bool>();
            //  True when a value ended and the next element needs a comma before it
            bool needComma = false;
            bool afterName = false;
            List<String> sameLine = new();
            List<String> ownLine = new();
            long prevEnd = 0;
            //  True when the last token was a // comment (what follows it is on a new line)
            bool prevLineComment = false;

            void Indent(int depth)
            {
                sb.Append('\n');
                sb.Append(' ', depth * 2);
            }

            //  Before an element (a value or a property) of the open container: the comma, the comments, a new line
            void BeginElement()
            {
                if (used.Count <= 0)
                {
                    foreach (var c in ownLine)
                        sb.Append(c).Append('\n');
                    ownLine.Clear();
                    return;
                }
                if (needComma)
                    sb.Append(',');
                FlushComments(used.Count);
                Indent(used.Count);
                used.Pop();
                used.Push(true);
                needComma = false;
            }

            void FlushComments(int depth)
            {
                foreach (var c in sameLine)
                    sb.Append(' ').Append(c);
                sameLine.Clear();
                foreach (var c in ownLine)
                {
                    Indent(depth);
                    sb.Append(c);
                }
                if (ownLine.Count > 0)
                {
                    used.Pop();
                    used.Push(true);
                }
                ownLine.Clear();
            }

            void Value(String v)
            {
                if (afterName)
                    afterName = false;
                else
                    BeginElement();
                sb.Append(v);
                needComma = true;
            }

            while (r.Read())
            {
                var start = (int)r.TokenStartIndex;
                switch (r.TokenType)
                {
                    case JsonTokenType.Comment:
                        {
                            var isLine = (start + 1 < src.Length) && (src[start + 1] == (Byte)'/');
                            var body = Encoding.UTF8.GetString(r.ValueSpan);
                            var c = isLine ? "//" + body.TrimEnd() : "/*" + body + "*/";
                            if (afterName)
                            {
                                //  (between a name and its value, on one line: a // comment would hide the value)
                                sb.Append(isLine ? "/*" + body.Trim().Replace("*/", "* /") + "*/" : c).Append(' ');
                                break;
                            }
                            var gap = src.AsSpan((int)prevEnd, Math.Max(0, start - (int)prevEnd));
                            if (needComma && !prevLineComment && (ownLine.Count == 0) && (gap.IndexOf((Byte)'\n') < 0))
                                sameLine.Add(c);
                            else
                                ownLine.Add(c);
                            prevEnd = r.BytesConsumed;
                            prevLineComment = isLine;
                            continue;
                        }
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        Value(r.TokenType == JsonTokenType.StartObject ? "{" : "[");
                        used.Push(false);
                        needComma = false;
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        {
                            var depth = used.Count;
                            FlushComments(depth);
                            var had = used.Pop();
                            if (had)
                                Indent(depth - 1);
                            sb.Append(r.TokenType == JsonTokenType.EndObject ? '}' : ']');
                            needComma = true;
                            break;
                        }
                    case JsonTokenType.PropertyName:
                        BeginElement();
                        sb.Append('"').Append(Encoding.UTF8.GetString(r.ValueSpan)).Append("\": ");
                        afterName = true;
                        break;
                    case JsonTokenType.String:
                        Value(String.Concat("\"", Encoding.UTF8.GetString(r.ValueSpan), "\""));
                        break;
                    case JsonTokenType.Number:
                        Value(Encoding.UTF8.GetString(r.ValueSpan));
                        break;
                    case JsonTokenType.True:
                        Value("true");
                        break;
                    case JsonTokenType.False:
                        Value("false");
                        break;
                    case JsonTokenType.Null:
                        Value("null");
                        break;
                }
                prevEnd = r.BytesConsumed;
                prevLineComment = false;
            }
            //  Comments after the root value
            foreach (var c in sameLine)
                sb.Append(' ').Append(c);
            foreach (var c in ownLine)
                sb.Append('\n').Append(c);
            return sb.ToString();
        }
    }

    /// <summary>
    /// Validates that xml (and the xml based formats: svg, xhtml, xsl ...) is well formed, and formats it with indents.
    /// Registered by the <see cref="AiFileStoreService"/>.
    /// </summary>
    public sealed class XmlTextFormat : IValidator, IBeautifier
    {
        XmlTextFormat()
        {
        }

        /// <summary>
        /// The instance
        /// </summary>
        public static readonly XmlTextFormat Instance = new();

        /// <inheritdoc />
        public String Name => "Xml";

        /// <inheritdoc />
        public IReadOnlyList<String> Extensions { get; } = ["xml", "svg", "xhtml", "xsd", "xsl", "xslt", "rss", "atom", "kml", "gpx", "plist", "resx", "csproj", "props", "targets", "config"];

        static readonly XmlReaderSettings ReadSettings = new()
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = false,
        };

        /// <inheritdoc />
        public ValueTask<IReadOnlyList<ValidationProblem>> Validate(String text, String extension, CancellationToken cancel)
        {
            try
            {
                using var r = XmlReader.Create(new StringReader(text), ReadSettings);
                int n = 0;
                while (r.Read())
                {
                    if (((++n) & 4095) == 0)
                        cancel.ThrowIfCancellationRequested();
                }
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>([]);
            }
            catch (XmlException ex)
            {
                return ValueTask.FromResult<IReadOnlyList<ValidationProblem>>([ValidationProblem.Error(Name, CleanMessage(ex.Message), ex.LineNumber, ex.LinePosition)]);
            }
        }

        /// <summary>
        /// The message without the position (it's in the problem)
        /// </summary>
        static String CleanMessage(String m)
        {
            var i = m.IndexOf(" Line ", StringComparison.Ordinal);
            return (i > 0 ? m.Substring(0, i) : m).Trim().TrimEnd(',', '.');
        }

        /// <inheritdoc />
        public ValueTask<String> Beautify(String text, String extension, CancellationToken cancel)
        {
            using var r = XmlReader.Create(new StringReader(text), ReadSettings);
            var d = XDocument.Load(r, LoadOptions.None);
            var sb = new StringBuilder(text.Length + (text.Length >> 2));
            var ws = new XmlWriterSettings
            {
                Indent = true,
                IndentChars = "  ",
                NewLineChars = "\n",
                OmitXmlDeclaration = d.Declaration == null,
                Encoding = new UTF8Encoding(false),
            };
            using (var w = XmlWriter.Create(new StringWriter(sb), ws))
                d.Save(w);
            var s = sb.ToString();
            //  A StringWriter is UTF-16, the declaration of the document is kept as written
            if (d.Declaration != null)
            {
                var e = s.IndexOf("?>", StringComparison.Ordinal);
                if (e > 0)
                    s = String.Concat(d.Declaration.ToString(), s.AsSpan(e + 2));
            }
            return ValueTask.FromResult(s);
        }
    }
}
