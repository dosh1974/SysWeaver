using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;


namespace SysWeaver.Data
{
    /// <summary>
    /// Shared cell formatting helpers for the text based table exporters (<see cref="HtmlTableDataExporter"/> and <see cref="MarkDownTableDataExporter"/>).
    /// </summary>
    /// <remarks>
    /// Numbers (columns of the built-in numeric types and their nullable versions) are formatted using <c>ToValueString</c>
    /// (with the decimal count from a <see cref="TableDataFormats.Number"/> column format, default 3), other values using <see cref="Object.ToString"/>.
    /// Dates are formatted using the invariant culture as <see cref="DateTimeFormat"/> (UTC by convention, see <see cref="UtcSuffix"/> and <see cref="GetHeader"/>).
    /// Null values are formatted as empty texts.
    /// If the column format is <see cref="TableDataFormats.Default"/> or <see cref="TableDataFormats.Number"/> with a format string part,
    /// the text is formatted using <see cref="TableDataTextFormat.Format(string, object[])"/> (the web client's rules, never throws) with {0} = the value text and {1} = the next column's value.
    /// All spaces in formatted text are replaced with non breaking spaces (U+00A0).
    /// A formatter may return a text starting with char 1 to signal that the rest is already formatted (and escaped) markup that should be emitted as is.
    /// </remarks>
    public static class TableDataExporterTools
    {
        /// <summary>
        /// Formats a cell value to text.
        /// </summary>
        /// <param name="value">The cell value, may be null.</param>
        /// <param name="nextValue">The value of the next column in the same row (used by some formats), may be null.</param>
        /// <param name="col">The column definition, may be null if the table has no column information.</param>
        /// <returns>The formatted text, a text starting with char 1 is pre-formatted markup.</returns>
        public delegate String Formatter(Object value, Object nextValue, TableDataColumn col);

        /// <summary>
        /// A formatter for a special column format (the first ';' separated part of <see cref="TableDataColumn.Format"/>, ex: "Url").
        /// </summary>
        /// <param name="fmt">The default formatter for the column type, used to format the raw value.</param>
        /// <param name="value">The cell value, may be null.</param>
        /// <param name="nextValue">The value of the next column in the same row, may be null.</param>
        /// <param name="col">The column definition.</param>
        /// <returns>The formatted text, a text starting with char 1 is pre-formatted markup.</returns>
        public delegate String SpecialFormatter(Formatter fmt, Object value, Object nextValue, TableDataColumn col);

        static readonly String NumberFmt = TableDataFormats.Number.ToString();

        static readonly IReadOnlyDictionary<String, int> DoFormats = new Dictionary<String, int>(StringComparer.Ordinal)
        {
            {  TableDataFormats.Default.ToString(), 1 },
            {  TableDataFormats.Number.ToString(), 2 },
        }.Freeze();

        /// <summary>
        /// Get an element from an array, falling back to a default value if the index is out of range or the element is null.
        /// </summary>
        /// <param name="vars">The array (typically the ';' separated parts of a column format).</param>
        /// <param name="index">The index of the element, must be non-negative.</param>
        /// <param name="def">The value to return if the element doesn't exist or is null.</param>
        /// <returns>The element or <paramref name="def"/>.</returns>
        public static String GetIndexed(String[] vars, int index, String def)
        {
            if (index >= vars.Length)
                return def;
            var v = vars[index];
            return v ?? def;
        }

        /// <summary>
        /// Check if a link is safe to put in an exported document, i.e. it's relative (no scheme), uses one of the schemes http, https, mailto or file,
        /// or starts with a drive letter ("C:\...").
        /// Prevents links like "javascript:..." or "data:..." (that would run code when clicked).
        /// </summary>
        /// <param name="link">The link to check (as it will be written, before any encoding).</param>
        /// <returns>True if the link is safe to use, false if it uses any other scheme (or is null).</returns>
        public static bool IsSafeLink(String link)
        {
            if (link == null)
                return false;
            //  Browsers ignore leading control chars / spaces and any tab or new line in an url
            //  Only schemes of length 1 (drive letters) or 4 - 6 (http, https, mailto, file) are safe, so only the first chars of the scheme are kept (on the stack)
            Span<Char> scheme = stackalloc Char[MaxSafeSchemeLength];
            int sl = 0;
            var l = link.Length;
            for (int i = 0; i < l; ++i)
            {
                var c = link[i];
                if ((c == '\t') || (c == '\r') || (c == '\n'))
                    continue;
                if ((sl == 0) && (c <= ' '))
                    continue;
                if ((c == '/') || (c == '?') || (c == '#') || (c == '\\'))
                    return true;
                if (c == ':')
                {
                    if (sl > MaxSafeSchemeLength)
                        return false;
                    var s = scheme.Slice(0, sl);
                    if ((sl == 1) && Char.IsAsciiLetter(s[0]))
                        return true;
                    return
                        s.Equals("http", StringComparison.OrdinalIgnoreCase)
                        ||
                        s.Equals("https", StringComparison.OrdinalIgnoreCase)
                        ||
                        s.Equals("mailto", StringComparison.OrdinalIgnoreCase)
                        ||
                        s.Equals("file", StringComparison.OrdinalIgnoreCase);
                }
                if (sl < MaxSafeSchemeLength)
                    scheme[sl] = c;
                ++sl;
            }
            return true;
        }

        /// <summary>
        /// The length of the longest safe scheme ("mailto")
        /// </summary>
        const int MaxSafeSchemeLength = 6;

        /// <summary>
        /// The parts of a column format (<see cref="TableDataColumn.Format"/>), read once per column of an export (they were read twice for every cell).
        /// The formatters of a column are methods of this: a formatter delegate is bound to the format that it was made for (<see cref="Get"/>),
        /// when a formatter is called with a column that has another format, that format is read for the call (as before).
        /// </summary>
        internal sealed class FormatInfo
        {
            /// <summary>
            /// No known format: the format of the column is read for every call
            /// </summary>
            public static readonly FormatInfo None = new FormatInfo();

            FormatInfo()
            {
                Decimals = 3;
            }

            /// <summary>
            /// Read a column format
            /// </summary>
            /// <param name="format">The format, may not be null</param>
            public FormatInfo(String format)
            {
                Format = format;
                var p = format.Split(';');
                Parts = p;
                if (DoFormats.TryGetValue(p[0], out var fi))
                {
                    Kind = fi;
                    //  An amount in a currency (the fifth Number option, see TableDataCurrencyAttribute): the ISO 4217 code is appended ("1 234.50 USD")
                    //  (every space of a formatted text is written as a non breaking space: the spaces of the formats are replaced here, once)
                    if ((fi == 2) && (p.Length > 5) && !String.IsNullOrEmpty(p[5]))
                        Currency = p[5].Replace(' ', Nbsp);
                    var fmt = GetIndexed(p, fi, "{0}");
                    if (!fmt.FastEquals("{0}"))
                        Text = fmt.Replace(' ', Nbsp);
                }
                Decimals = 3;
                if (p[0].FastEquals(NumberFmt))
                {
                    var countText = GetIndexed(p, 1, "3");
                    CountText = countText;
                    //  A plain number is the same in every culture, anything else is parsed when used (as before: with the culture of the thread)
                    var l = countText.Length;
                    int count = -1;
                    if ((l > 0) && (l <= 9))
                    {
                        count = 0;
                        foreach (var c in countText)
                        {
                            if (!Char.IsAsciiDigit(c))
                            {
                                count = -1;
                                break;
                            }
                            count = count * 10 + (c - '0');
                        }
                    }
                    Decimals = count;
                }
            }

            /// <summary>
            /// The format, null for <see cref="None"/>
            /// </summary>
            public readonly String Format;

            /// <summary>
            /// The ';' separated parts of the format (not to be changed), null for <see cref="None"/>
            /// </summary>
            public readonly String[] Parts;

            /// <summary>
            /// 0 = no text format, 1 = <see cref="TableDataFormats.Default"/>, 2 = <see cref="TableDataFormats.Number"/>
            /// </summary>
            readonly int Kind;

            /// <summary>
            /// The format of the currency code of an amount (with non breaking spaces), null if none
            /// </summary>
            readonly String Currency;

            /// <summary>
            /// The text format (with non breaking spaces), null if the text is used as it is ("{0}")
            /// </summary>
            readonly String Text;

            /// <summary>
            /// The decimals of a floating point value, -1 if <see cref="CountText"/> must be parsed for every value
            /// </summary>
            readonly int Decimals;

            /// <summary>
            /// The decimal count text of a <see cref="TableDataFormats.Number"/> format
            /// </summary>
            readonly String CountText;

            /// <summary>
            /// Get the format parts of a column: this (when it's the format of the column), else the format is read
            /// </summary>
            /// <param name="col">The column, may be null</param>
            /// <returns>The parts, null if the column has no format</returns>
            FormatInfo For(TableDataColumn col)
            {
                var f = col?.Format;
                if (f == null)
                    return null;
                var k = Format;
                if (ReferenceEquals(k, f) || String.Equals(k, f, StringComparison.Ordinal))
                    return this;
                return new FormatInfo(f);
            }

            /// <summary>
            /// True if this is the format of a column (the same string)
            /// </summary>
            public bool IsFormatOf(String format) => (format != null) && ReferenceEquals(Format, format);

            /// <summary>
            /// Apply the text format of a column to the text of a value, every space of the result is a non breaking space.
            /// The texts of numbers and the formats already have non breaking spaces (no text is made only to replace them), the spaces that the other
            /// arguments have are replaced at the end: the same text as when everything is replaced at the end.
            /// </summary>
            static String ApplyTextFormat(String s, Object nextValue, FormatInfo info)
            {
                if (String.IsNullOrEmpty(s))
                    return s;
                if ((info == null) || (info.Kind == 0))
                    return s.Replace(' ', (Char)0xa0);
                var cur = info.Currency;
                if (cur != null)
                {
                    try
                    {
                        var code = TableDataTextFormat.Format(cur, s, nextValue, s);
                        if (!String.IsNullOrEmpty(code))
                            s = String.Concat(s, NbspText, code);
                    }
                    catch
                    {
                    }
                }
                var fmt = info.Text;
                if (fmt == null)
                    return s.Replace(' ', (Char)0xa0);
                return TableDataTextFormat.Format(fmt, s, nextValue).Replace(' ', (Char)0xa0);
            }

            static int GetDecimals(FormatInfo info)
            {
                if (info == null)
                    return 3;
                var d = info.Decimals;
                if (d >= 0)
                    return d;
                //  A negative count means that many decimals for the floating point types (only those use the decimals), as in the web client
                return int.TryParse(info.CountText, out var count) ? Math.Abs(count) : 3;
            }

            /// <summary>
            /// The text of a <see cref="Single"/> value: grouped and rounded to the decimals of the column.
            /// A value that isn't a number, an infinity or a value outside the range of a <see cref="Decimal"/> can't be grouped and rounded
            /// (<see cref="ValueFormat.ToValueString(float, int, string, string, int, char, char, char)"/> throws: the export failed), so it's written as its invariant text
            /// ("NaN", "Infinity", "-Infinity", "1E+30"), as the csv exporter and the web client do.
            /// </summary>
            static String FloatText(Single value, FormatInfo info)
            {
                if (Math.Abs(value) < (Single)SafeDecimalBelow)
                    return value.ToValueString(GetDecimals(info), thousandSeparator: Nbsp);
                if (Single.IsFinite(value))
                {
                    try
                    {
                        return value.ToValueString(GetDecimals(info), thousandSeparator: Nbsp);
                    }
                    catch (OverflowException)
                    {
                    }
                }
                return value.ToString(CultureInfo.InvariantCulture);
            }

            /// <summary>
            /// The text of a <see cref="Double"/> value, see <see cref="FloatText(float, FormatInfo)"/>
            /// </summary>
            static String FloatText(Double value, FormatInfo info)
            {
                if (Math.Abs(value) < SafeDecimalBelow)
                    return value.ToValueString(GetDecimals(info), thousandSeparator: Nbsp);
                if (Double.IsFinite(value))
                {
                    try
                    {
                        return value.ToValueString(GetDecimals(info), thousandSeparator: Nbsp);
                    }
                    catch (OverflowException)
                    {
                    }
                }
                return value.ToString(CultureInfo.InvariantCulture);
            }

            public String ObjText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                var s = ApplyTextFormat(data.ToString(), nextData, For(col));
                //  A leading (Char)1 is used by exporters to signal pre-formatted markup, so it may never come from a plain value
                if ((s != null) && (s.Length > 0) && (s[0] == (Char)1))
                    s = s.TrimStart((Char)1);
                return s;
            }

            public String SingleText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                var v = Convert.ToSingle(data);
                var info = For(col);
                return ApplyTextFormat(FloatText(v, info), nextData, info);
            }

            public String DoubleText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                var v = Convert.ToDouble(data);
                var info = For(col);
                return ApplyTextFormat(FloatText(v, info), nextData, info);
            }

            public String DecimalText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                FormatInfo info;
                //  A decimal column can hold a floating point value (ex: table data that came through a serializer), that may not be a number
                if (data is Double d)
                {
                    info = For(col);
                    return ApplyTextFormat(FloatText(d, info), nextData, info);
                }
                if (data is Single f)
                {
                    info = For(col);
                    return ApplyTextFormat(FloatText(f, info), nextData, info);
                }
                var v = Convert.ToDecimal(data);
                info = For(col);
                return ApplyTextFormat(v.ToValueString(GetDecimals(info), thousandSeparator: Nbsp), nextData, info);
            }

            public String SByteText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(((Int32)Convert.ToSByte(data)).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String Int16Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(((Int32)Convert.ToInt16(data)).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String Int32Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(Convert.ToInt32(data).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String Int64Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(Convert.ToInt64(data).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String ByteText(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(((UInt32)Convert.ToByte(data)).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String UInt16Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(((UInt32)Convert.ToUInt16(data)).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String UInt32Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(Convert.ToUInt32(data).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            public String UInt64Text(Object data, Object nextData, TableDataColumn col)
            {
                if (data == null)
                    return "";
                return ApplyTextFormat(Convert.ToUInt64(data).ToValueString(thousandSeparator: Nbsp), nextData, For(col));
            }

            /// <summary>
            /// Get the formatter of a number type that uses this format
            /// </summary>
            /// <param name="type">The type code of the number type</param>
            /// <returns>The formatter</returns>
            public Formatter Number(TypeCode type)
            {
                switch (type)
                {
                    case TypeCode.Single:
                        return SingleText;
                    case TypeCode.Double:
                        return DoubleText;
                    case TypeCode.Decimal:
                        return DecimalText;
                    case TypeCode.SByte:
                        return SByteText;
                    case TypeCode.Int16:
                        return Int16Text;
                    case TypeCode.Int32:
                        return Int32Text;
                    case TypeCode.Int64:
                        return Int64Text;
                    case TypeCode.Byte:
                        return ByteText;
                    case TypeCode.UInt16:
                        return UInt16Text;
                    case TypeCode.UInt32:
                        return UInt32Text;
                    case TypeCode.UInt64:
                        return UInt64Text;
                }
                throw new ArgumentException("Not a number type: " + type, nameof(type));
            }
        }

        /// <summary>
        /// Get the ';' separated parts of the format of a column (not to be changed): the parts that are already read, when they are the parts of the column's format
        /// </summary>
        /// <param name="col">The column</param>
        /// <param name="info">The parts that are read, may be null</param>
        /// <returns>The parts</returns>
        internal static String[] GetParts(TableDataColumn col, FormatInfo info)
        {
            var f = col.Format;
            if ((info != null) && info.IsFormatOf(f))
                return info.Parts;
            return f.Split(';');
        }

        /// <summary>
        /// A non breaking space (every space of a formatted text is written as one)
        /// </summary>
        const Char Nbsp = (Char)0xa0;

        const String NbspText = "\u00a0";

        /// <summary>
        /// <see cref="DateTimeFormat"/> with a non breaking space
        /// </summary>
        const String DateTimeNbspFormat = "yyyy-MM-dd\u00a0HH:mm:ss";

        /// <summary>
        /// Values below this (absolute) can always be converted to a <see cref="Decimal"/>
        /// </summary>
        const double SafeDecimalBelow = 7.9e28;

        static readonly Formatter ObjToString = FormatInfo.None.ObjText;

        /// <summary>
        /// The invariant date and time format used by the exporters for <see cref="DateTime"/> values ("2026-10-19 16:37:00").
        /// </summary>
        public const String DateTimeFormat = "yyyy-MM-dd HH:mm:ss";

        /// <summary>
        /// The invariant date format used by the exporters for <see cref="DateOnly"/> values ("2026-10-19").
        /// </summary>
        public const String DateOnlyFormat = "yyyy-MM-dd";

        /// <summary>
        /// The text appended to the header of date time columns (<see cref="IsUtcColumn"/>): table data date times are UTC by convention,
        /// and servers often run in another time zone than the reader, so the zone is always stated.
        /// </summary>
        public const String UtcSuffix = " (UTC)";

        /// <summary>
        /// Replace the json values of a table (System.Text.Json makes a <see cref="System.Text.Json.JsonElement"/> of every Object typed value) with
        /// plain values: a text, a whole number (long), a number (double), a bool or null; an array or an object becomes its json text.
        /// Table data that was deserialized (the web client's view sent to an export api, or an api's own result after a serializer round trip)
        /// has such values, and the formatters can't convert them (Convert.ToInt32 of a JsonElement throws: the export failed).
        /// </summary>
        /// <param name="tableData">The table (its rows are changed in place), may be null.</param>
        public static void UnwrapJsonValues(BaseTableData tableData)
        {
            var rows = tableData?.Rows;
            if (rows == null)
                return;
            foreach (var r in rows)
            {
                var vals = r?.Values;
                if (vals == null)
                    continue;
                for (int i = 0; i < vals.Length; ++i)
                    if (vals[i] is System.Text.Json.JsonElement e)
                        vals[i] = FromJson(e);
            }
        }

        static Object FromJson(System.Text.Json.JsonElement e)
        {
            switch (e.ValueKind)
            {
                case System.Text.Json.JsonValueKind.String:
                    return e.GetString();
                case System.Text.Json.JsonValueKind.Number:
                    return e.TryGetInt64(out var l) ? l : e.GetDouble();
                case System.Text.Json.JsonValueKind.True:
                    return true;
                case System.Text.Json.JsonValueKind.False:
                    return false;
                case System.Text.Json.JsonValueKind.Null:
                case System.Text.Json.JsonValueKind.Undefined:
                    return null;
                default:
                    return e.GetRawText();
            }
        }

        /// <summary>
        /// Format a date time (UTC by convention) or a date time offset (converted to UTC) using the invariant <see cref="DateTimeFormat"/>,
        /// a <see cref="DateOnly"/> using <see cref="DateOnlyFormat"/>, an ISO 8601 date time text (json) as a UTC date time, null as an empty text
        /// and anything else using <see cref="Object.ToString"/>.
        /// </summary>
        /// <param name="data">The value, may be null.</param>
        /// <returns>The text.</returns>
        public static String DateToText(Object data)
        {
            switch (data)
            {
                case null:
                    return "";
                case DateTime dt:
                    return dt.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
                case DateTimeOffset dto:
                    return dto.UtcDateTime.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
                case DateOnly d:
                    return d.ToString(DateOnlyFormat, CultureInfo.InvariantCulture);
            }
            //  Exported table data is often deserialized from json (the web client's current view, an api), so a date is an ISO 8601 text
            var s = data.ToString();
            if ((s != null) && (s.Length >= 19) && (s[4] == '-') && (s[10] == 'T')
                && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var pdt))
                return pdt.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
            return s;
        }

        static readonly Formatter DateToString = (data, nextData, col) =>
        {
            if (data == null)
                return "";
            //  (date times are formatted with the non breaking space: no text is made only to replace the space)
            switch (data)
            {
                case DateTime dt:
                    return dt.ToString(DateTimeNbspFormat, CultureInfo.InvariantCulture);
                case DateTimeOffset dto:
                    return dto.UtcDateTime.ToString(DateTimeNbspFormat, CultureInfo.InvariantCulture);
            }
            return DateToText(data).Replace(' ', (Char)0xa0);
        };

        static readonly IReadOnlySet<String> DateTypes = ReadOnlyData.Set(StringComparer.Ordinal,
            typeof(DateTime).FullName, typeof(DateTime?).FullName, typeof(DateTimeOffset).FullName, typeof(DateTimeOffset?).FullName,
            typeof(DateOnly).FullName, typeof(DateOnly?).FullName);

        static readonly IReadOnlySet<String> UtcTypes = ReadOnlyData.Set(StringComparer.Ordinal,
            typeof(DateTime).FullName, typeof(DateTime?).FullName, typeof(DateTimeOffset).FullName, typeof(DateTimeOffset?).FullName);

        /// <summary>
        /// True if the column type is a date (<see cref="DateTime"/>, <see cref="DateTimeOffset"/> or <see cref="DateOnly"/>, nullable or not).
        /// </summary>
        /// <param name="typeName">The full type name of the column (<see cref="TableDataBaseColumn.Type"/>), may be null.</param>
        /// <returns>True for date columns.</returns>
        public static bool IsDateType(String typeName) => DateTypes.Contains(typeName ?? "");

        /// <summary>
        /// Get the enum type of a column (an enum or a nullable enum), the values of such a column are written as names, as the web client shows them
        /// (exported table data often comes through a serializer, so the values are numbers, ex: a log level "1" instead of "Debug").
        /// </summary>
        /// <param name="typeName">The full type name of the column (<see cref="TableDataBaseColumn.Type"/>), may be null.</param>
        /// <returns>The enum type, or null if the column isn't an enum (or the type isn't known or allowed here).</returns>
        public static Type GetEnumType(String typeName)
        {
            if (String.IsNullOrEmpty(typeName) || DefToStrings.ContainsKey(typeName) || DateTypes.Contains(typeName) || (typeName == StringTypeName))
                return null;
            return EnumTypes.GetOrAdd(typeName, static tn =>
            {
                try
                {
                    //  The name may come from a client (exported data), so it's resolved as data (type policy applies)
                    var t = TypeFinder.GetForData(tn);
                    if (t == null)
                        return null;
                    t = Nullable.GetUnderlyingType(t) ?? t;
                    return t.IsEnum ? t : null;
                }
                catch
                {
                    return null;
                }
            });
        }

        static readonly String StringTypeName = typeof(String).FullName;

        static readonly System.Collections.Concurrent.ConcurrentDictionary<String, Type> EnumTypes = new(StringComparer.Ordinal);

        /// <summary>
        /// Get the name of an enum value (the names of the flags for a flags enum, ex: "Read, Write").
        /// </summary>
        /// <param name="enumType">The enum type.</param>
        /// <param name="value">The value: an enum, a number (of any type, ex: from a serializer) or a text (returned as is), may be null.</param>
        /// <returns>The name, an empty text for null, the value text if it isn't a number.</returns>
        public static String EnumToText(Type enumType, Object value)
        {
            if (value == null)
                return "";
            if (value is Enum e)
                return e.ToString();
            if (value is String s)
                return s;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if ((enumType == null) || !enumType.IsEnum)
                return text;
            if (Int64.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                return Enum.ToObject(enumType, l).ToString();
            if (UInt64.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul))
                return Enum.ToObject(enumType, ul).ToString();
            return text;
        }

        /// <summary>
        /// Get a value to text conversion for an enum column (see <see cref="GetEnumType"/> and <see cref="EnumToText"/>).
        /// </summary>
        /// <param name="typeName">The full type name of the column (<see cref="TableDataBaseColumn.Type"/>), may be null.</param>
        /// <returns>The conversion, or null if the column isn't an enum.</returns>
        public static Func<Object, String> GetEnumToText(String typeName)
        {
            var t = GetEnumType(typeName);
            return t == null ? null : (v => EnumToText(t, v));
        }

        /// <summary>
        /// True if the column holds date times that are exported as UTC: a <see cref="DateTime"/> or <see cref="DateTimeOffset"/> column (nullable or not)
        /// without a special format (no format, "Default", or the "utc" / "local" display hints).
        /// </summary>
        /// <param name="col">The column, may be null.</param>
        /// <returns>True if the column header should be labeled with <see cref="UtcSuffix"/>.</returns>
        public static bool IsUtcColumn(TableDataColumn col)
        {
            if ((col == null) || !UtcTypes.Contains(col.Type ?? ""))
                return false;
            var f = col.Format;
            if (String.IsNullOrEmpty(f))
                return true;
            var k = f.SplitFirst(';');
            return k.FastEquals("Default") || k.FastEquals("utc") || k.FastEquals("local");
        }

        /// <summary>
        /// The header text of a column in an export: the title (or the name), with <see cref="UtcSuffix"/> appended for date time columns (<see cref="IsUtcColumn"/>).
        /// </summary>
        /// <param name="col">The column.</param>
        /// <returns>The header text.</returns>
        public static String GetHeader(TableDataColumn col)
        {
            //  (an empty title is no title: the name)
            var t = String.IsNullOrEmpty(col.Title) ? (col.Name ?? "") : col.Title;
            return IsUtcColumn(col) ? t + UtcSuffix : t;
        }

        /// <summary>
        /// The number types (and their nullable versions) by full type name
        /// </summary>
        static readonly IReadOnlyDictionary<String, TypeCode> NumberTypes = new Dictionary<String, TypeCode>(StringComparer.Ordinal)
        {
            { typeof(Single).FullName, TypeCode.Single },
            { typeof(Double).FullName, TypeCode.Double },
            { typeof(Decimal).FullName, TypeCode.Decimal },
            { typeof(SByte).FullName, TypeCode.SByte },
            { typeof(Int16).FullName, TypeCode.Int16 },
            { typeof(Int32).FullName, TypeCode.Int32 },
            { typeof(Int64).FullName, TypeCode.Int64 },
            { typeof(Byte).FullName, TypeCode.Byte },
            { typeof(UInt16).FullName, TypeCode.UInt16 },
            { typeof(UInt32).FullName, TypeCode.UInt32 },
            { typeof(UInt64).FullName, TypeCode.UInt64 },
            { typeof(Single?).FullName, TypeCode.Single },
            { typeof(Double?).FullName, TypeCode.Double },
            { typeof(Decimal?).FullName, TypeCode.Decimal },
            { typeof(SByte?).FullName, TypeCode.SByte },
            { typeof(Int16?).FullName, TypeCode.Int16 },
            { typeof(Int32?).FullName, TypeCode.Int32 },
            { typeof(Int64?).FullName, TypeCode.Int64 },
            { typeof(Byte?).FullName, TypeCode.Byte },
            { typeof(UInt16?).FullName, TypeCode.UInt16 },
            { typeof(UInt32?).FullName, TypeCode.UInt32 },
            { typeof(UInt64?).FullName, TypeCode.UInt64 },
        }.Freeze();

        /// <summary>
        /// The formatters of the number types when the format isn't known in advance (shared), by full type name
        /// </summary>
        static readonly IReadOnlyDictionary<String, Formatter> DefToStrings = CreateDefToStrings();

        static IReadOnlyDictionary<String, Formatter> CreateDefToStrings()
        {
            var perCode = new Dictionary<TypeCode, Formatter>();
            var d = new Dictionary<String, Formatter>(StringComparer.Ordinal);
            foreach (var x in NumberTypes)
            {
                if (!perCode.TryGetValue(x.Value, out var f))
                {
                    f = FormatInfo.None.Number(x.Value);
                    perCode.Add(x.Value, f);
                }
                d.Add(x.Key, f);
            }
            return d.Freeze();
        }

        /// <summary>
        /// Get the formatter of a column type, bound to the format of the column (the format is read once, here)
        /// </summary>
        /// <param name="typeName">The full type name of the column, may be null</param>
        /// <param name="headerFormat">The column format, may be null</param>
        /// <param name="rightAlign">True if the column is numeric</param>
        /// <param name="info">The parts of the column format (<see cref="FormatInfo.None"/> if the format is null)</param>
        /// <returns>The formatter</returns>
        static Formatter GetTyped(String typeName, String headerFormat, out bool rightAlign, out FormatInfo info)
        {
            var known = headerFormat == null ? FormatInfo.None : new FormatInfo(headerFormat);
            info = known;
            var tn = typeName ?? "";
            rightAlign = NumberTypes.TryGetValue(tn, out var code);
            if (rightAlign)
                return headerFormat == null ? DefToStrings[tn] : known.Number(code);
            if (IsDateType(typeName))
                return DateToString;
            //  Enums: the name (exported data is often serialized, so the value is a number)
            var et = GetEnumToText(typeName);
            if (et != null)
                return (c, n, h) => known.ObjText(c == null ? null : et(c), n, h);
            return headerFormat == null ? ObjToString : known.ObjText;
        }

        /// <summary>
        /// Get the formatter to use for a column.
        /// </summary>
        /// <param name="typeName">The full type name of the column (<see cref="TableDataBaseColumn.Type"/>), may be null (formatted using <see cref="Object.ToString"/>).</param>
        /// <param name="headerFormat">The column format (<see cref="TableDataColumn.Format"/>), may be null.</param>
        /// <param name="specials">Optional special formatters keyed on the first ';' separated part of the format, wrapping the type formatter.</param>
        /// <returns>The formatter, and true if the column is numeric (should be right aligned).</returns>
        /// <remarks>The formatter is made for the column format: the format is read once, here, when the formatter is used for columns with that format
        /// (it can be used for any column: the format of another column is read for every value).</remarks>
        public static ValueTuple<Formatter, bool> Get(String typeName, String headerFormat, IReadOnlyDictionary<String, SpecialFormatter> specials = null)
        {
            var fmt = GetTyped(typeName, headerFormat, out var rightAlign, out _);
            if ((specials != null) && (!String.IsNullOrEmpty(headerFormat)))
            {
                var special = headerFormat.SplitFirst(';');
                if (specials.TryGetValue(special, out var sf))
                {
                    var f = fmt;
                    fmt = (c, n, h) => sf(f, c, n, h);
                }
            }
            return (fmt, rightAlign);
        }

        /// <summary>
        /// A formatter for a special column format that gets the parts of the column format (see <see cref="SpecialFormatter"/> and <see cref="GetParts"/>)
        /// </summary>
        internal delegate String SpecialInfoFormatter(Formatter fmt, Object value, Object nextValue, TableDataColumn col, FormatInfo info);

        /// <summary>
        /// Get the formatter to use for a column, see <see cref="Get"/>. The special formatters get the parts of the column format (read once).
        /// </summary>
        /// <param name="typeName">The full type name of the column, may be null</param>
        /// <param name="headerFormat">The column format, may be null</param>
        /// <param name="specials">Special formatters keyed on the first ';' separated part of the format, wrapping the type formatter</param>
        /// <returns>The formatter, and true if the column is numeric (should be right aligned)</returns>
        internal static ValueTuple<Formatter, bool> GetWithInfo(String typeName, String headerFormat, IReadOnlyDictionary<String, SpecialInfoFormatter> specials)
        {
            var fmt = GetTyped(typeName, headerFormat, out var rightAlign, out var info);
            if (!String.IsNullOrEmpty(headerFormat))
            {
                var special = headerFormat.SplitFirst(';');
                if (specials.TryGetValue(special, out var sf))
                {
                    var f = fmt;
                    fmt = (c, n, h) => sf(f, c, n, h, info);
                }
            }
            return (fmt, rightAlign);
        }

        /// <summary>
        /// Get the formatter to use for a value when no column information is available, based on the runtime type of the value.
        /// </summary>
        /// <param name="value">The value, may be null.</param>
        /// <returns>The formatter, and true if the value is numeric (should be right aligned).</returns>
        public static ValueTuple<Formatter, bool> GetDefault(Object value)
        {
            if (value == null)
                return (ObjToString, false);
            var tn = value.GetType().FullName;
            var rightAlign = DefToStrings.TryGetValue(tn, out var fmt);
            if ((fmt == null) && IsDateType(tn))
                fmt = DateToString;
            return (fmt ?? ObjToString, rightAlign);
        }


        /// <summary>
        /// Get the UTF-8 bytes of the text in a string builder, the same bytes as Encoding.UTF8.GetBytes(sb.ToString()) (invalid surrogates are replaced with U+FFFD),
        /// without creating the string (the chunks are counted, then encoded into an exactly sized array).
        /// </summary>
        /// <param name="sb">The string builder</param>
        /// <returns>The UTF-8 bytes</returns>
        internal static Byte[] GetUtf8Bytes(StringBuilder sb)
        {
            var enc = Encoding.UTF8;
            //  Count, a surrogate pair split between two chunks is counted as 3 + 3 bytes (two replacement chars) instead of 4
            long count = 0;
            bool prevHigh = false;
            foreach (var c in sb.GetChunks())
            {
                var s = c.Span;
                var sl = s.Length;
                if (sl <= 0)
                    continue;
                count += enc.GetByteCount(s);
                if (prevHigh && Char.IsLowSurrogate(s[0]))
                    count -= 2;
                prevHigh = Char.IsHighSurrogate(s[sl - 1]);
            }
            if (count > Array.MaxLength)
                return enc.GetBytes(sb.ToString());
            var data = GC.AllocateUninitializedArray<Byte>((int)count);
            //  Encode, the encoder keeps a high surrogate at the end of a chunk until the next chunk
            var encoder = enc.GetEncoder();
            var d = data.AsSpan();
            foreach (var c in sb.GetChunks())
            {
                var w = encoder.GetBytes(c.Span, d, false);
                d = d.Slice(w);
            }
            var e = encoder.GetBytes(ReadOnlySpan<Char>.Empty, d, true);
            d = d.Slice(e);
            if (d.Length != 0)
                return enc.GetBytes(sb.ToString());
            return data;
        }

        /// <summary>
        /// The text of a document is encoded when it has this many chars (see <see cref="Utf8Rows"/>)
        /// </summary>
        internal const int FlushChars = 16 * 1024;

        /// <summary>
        /// The UTF-8 bytes of the document so far, used by the text exporters (HTML, CSV and Markdown). The rows are encoded as they are made (in parts of about <see cref="FlushChars"/> chars),
        /// so the document isn't kept as text (2 bytes per char in a <see cref="StringBuilder"/>, in chunks that live as long as the export),
        /// only as bytes in a rented buffer. The bytes are the same as <see cref="GetUtf8Bytes"/> of the whole text
        /// (one encoder is used for all parts, so a surrogate pair is never split).
        /// </summary>
        internal sealed class Utf8Rows : IDisposable
        {
            /// <summary>
            /// The size of the whole file is estimated from the rows so far: the estimate is used up to this many bytes (or 8 times the bytes needed so far, if that is more)
            /// </summary>
            const int MaxFirstEstimate = 16 * 1024 * 1024;

            Byte[] Buffer;
            int Length;
            readonly Encoder Enc = Encoding.UTF8.GetEncoder();

            /// <summary>
            /// The number of chars that are encoded (removed from the start of the text)
            /// </summary>
            public long Chars;

            /// <summary>
            /// Encode the first chars of a text
            /// </summary>
            /// <param name="sb">The text</param>
            /// <param name="count">The number of chars to encode</param>
            /// <param name="last">True if this is the end of the document</param>
            /// <param name="rowsDone">The number of rows that are in the text and the bytes</param>
            /// <param name="rowCount">The number of rows of the table</param>
            void Encode(StringBuilder sb, int count, bool last, int rowsDone, int rowCount)
            {
                //  At most 3 bytes per char (and a kept surrogate)
                var need = Length + ((long)count + 2) * 3;
                var buffer = Buffer;
                if ((buffer == null) || (need > buffer.Length))
                {
                    //  Room for the rest of the rows (as large as the rows so far), else twice the size
                    long size = Math.Max(need, 64 * 1024);
                    if (buffer != null)
                        size = Math.Max(size, buffer.Length * 2L);
                    //  (trusted up to 8 times what is needed so far, or 16 MB: the first rows can be much larger than the rest, ex: one huge cell in the first row of 100,000 rows
                    //  asked for 2 GB. Most files get their buffer at once: growing it is a copy of megabytes)
                    if ((rowsDone > 0) && (rowsDone < rowCount))
                        size = Math.Max(size, (long)Math.Min(need * ((rowCount + 1.0) / rowsDone) * 1.05 + 4096, Math.Max(need * 8.0, MaxFirstEstimate)));
                    if (size > Array.MaxLength)
                        size = Array.MaxLength;
                    if (need > size)
                        throw new OutOfMemoryException();
                    var n = ArrayPool<Byte>.Shared.Rent((int)size);
                    if (buffer != null)
                    {
                        buffer.AsSpan(0, Length).CopyTo(n);
                        ArrayPool<Byte>.Shared.Return(buffer);
                    }
                    Buffer = buffer = n;
                }
                var enc = Enc;
                var len = Length;
                foreach (var chunk in sb.GetChunks())
                {
                    var s = chunk.Span;
                    if (s.Length > count)
                        s = s.Slice(0, count);
                    len += enc.GetBytes(s, buffer.AsSpan(len), false);
                    count -= s.Length;
                    if (count <= 0)
                        break;
                }
                if (last)
                    len += enc.GetBytes(ReadOnlySpan<Char>.Empty, buffer.AsSpan(len), true);
                Length = len;
            }

            /// <summary>
            /// Encode the text so far, but the white space at the end (it can be removed later: it's kept as the new text)
            /// </summary>
            /// <param name="sb">The text: the document after the encoded chars, ends with a row</param>
            /// <param name="rowsDone">The number of rows that are in the text and the bytes</param>
            /// <param name="rowCount">The number of rows of the table</param>
            public void Add(StringBuilder sb, int rowsDone, int rowCount)
            {
                var len = sb.Length;
                int keep = 0;
                while ((keep < len) && Char.IsWhiteSpace(sb[len - 1 - keep]))
                    ++keep;
                var count = len - keep;
                if (count <= 0)
                    return;
                Span<Char> tail = keep <= 256 ? stackalloc Char[256] : new Char[keep];
                tail = tail.Slice(0, keep);
                sb.CopyTo(count, tail, keep);
                Encode(sb, count, false, rowsDone, rowCount);
                Chars += count;
                sb.Clear();
                sb.Append(tail);
            }

            /// <summary>
            /// Encode all of the text so far (for documents where nothing at the end is removed later, ex: the CSV exporter)
            /// </summary>
            /// <param name="sb">The text: the document after the encoded chars, ends with a row. Empty after the call.</param>
            /// <param name="rowsDone">The number of rows that are in the text and the bytes</param>
            /// <param name="rowCount">The number of rows of the table</param>
            public void AddAll(StringBuilder sb, int rowsDone, int rowCount)
            {
                var count = sb.Length;
                if (count <= 0)
                    return;
                Encode(sb, count, false, rowsDone, rowCount);
                Chars += count;
                sb.Clear();
            }

            /// <summary>
            /// Encode the rest of the document and get the bytes
            /// </summary>
            /// <param name="sb">The text: the document after the encoded chars</param>
            /// <returns>The UTF-8 bytes of the document</returns>
            public Byte[] End(StringBuilder sb)
            {
                Encode(sb, sb.Length, true, 0, 0);
                var data = GC.AllocateUninitializedArray<Byte>(Length);
                Buffer.AsSpan(0, Length).CopyTo(data);
                return data;
            }

            /// <summary>
            /// Return the rented buffer
            /// </summary>
            public void Dispose()
            {
                var b = Buffer;
                Buffer = null;
                if (b != null)
                    ArrayPool<Byte>.Shared.Return(b);
            }
        }

    }

}
