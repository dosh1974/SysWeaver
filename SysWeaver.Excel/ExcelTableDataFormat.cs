using GemBox.Spreadsheet;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SysWeaver.Data;


namespace SysWeaver.Excel
{
    /// <summary>
    /// Maps table data column formats (<see cref="TableDataFormats"/>) to Excel cell formatters
    /// </summary>
    public static class ExcelTableDataFormat
    {

        /// <summary>
        /// Formats a value into an Excel cell
        /// </summary>
        /// <param name="cell">The cell to write the value (and style) to</param>
        /// <param name="value">The value for the cell</param>
        /// <param name="nextValue">The value of the next column in the same row (used by formats that take their data from a neighbour column)</param>
        public delegate void FormatCellDelegate(ExcelCell cell, Object value, Object nextValue);

        /// <summary>
        /// Get a cell formatter for a column
        /// </summary>
        /// <param name="type">The column data type</param>
        /// <param name="attr">The raw column format (null for default), see <see cref="GetCellFormatter(Type, String)"/></param>
        /// <returns>The formatter, or null if the format isn't supported (the column is then skipped by the exporter)</returns>
        public static FormatCellDelegate GetCellFormatter(Type type, TableDataRawFormatAttribute attr)
            => GetCellFormatter(type, attr?.Value);


        /// <summary>
        /// Get a cell formatter for a column
        /// </summary>
        /// <param name="type">The column data type</param>
        /// <param name="options">The column format, ';' separated, the first part is the name of a <see cref="TableDataFormats"/> value, null for the default format</param>
        /// <returns>The formatter, or null if the format isn't supported (the column is then skipped by the exporter)</returns>
        /// <exception cref="ArgumentException">The first part of <paramref name="options"/> isn't a <see cref="TableDataFormats"/> value</exception>
        public static FormatCellDelegate GetCellFormatter(Type type, String options = null)
        {
            TableDataFormats fmt = default;
            var o = options?.Split(';');
            var ol = o?.Length;
            if (ol > 0)
                fmt = Enum.Parse<TableDataFormats>(o[0]);
            if (FmtStyles.TryGetValue(fmt, out var format))
                return format(type, fmt, o);
            return null;
        }
        
        /// <summary>
        /// A formatter that just assigns the value to the cell
        /// </summary>
        public static readonly FormatCellDelegate DefaultFormatter = (cell, value, next) => cell.Value = value;

        /// <summary>
        /// True if a column holds date times that are UTC by convention (a <see cref="DateTime"/> or <see cref="DateTimeOffset"/> column, nullable or not,
        /// without a special format), so an export should state the time zone in the header.
        /// </summary>
        /// <param name="type">The column type, may be null.</param>
        /// <param name="options">The column format, may be null.</param>
        /// <returns>True for UTC date time columns.</returns>
        public static bool IsUtcColumn(Type type, String options)
        {
            if (type == null)
                return false;
            type = Nullable.GetUnderlyingType(type) ?? type;
            if ((type != typeof(DateTime)) && (type != typeof(DateTimeOffset)))
                return false;
            if (String.IsNullOrEmpty(options))
                return true;
            var k = options.Split(';')[0];
            return (k == "Default") || (k == "utc") || (k == "local");
        }


        /// <summary>
        /// Format a column text format as the web client does (<see cref="TableDataTextFormat.Format(string, object[])"/>: "{n}", "{_n}" lower case, "{^n}" upper case,
        /// "{$n}", "{#n}" digits only; never throws). Before 2026-11-28 the case modifiers were ignored and the rest went through String.Format
        /// (a brace or a missing argument threw).
        /// </summary>
        /// <param name="fmt">The format string</param>
        /// <param name="ps">The format arguments</param>
        /// <returns>The formatted string</returns>
        public static String Format(String fmt, params Object[] ps)
            => TableDataTextFormat.Format(fmt, ps);

        /// <summary>
        /// Escape text so that it is shown literally in an Excel number format (a backslash is placed in front of every character)
        /// </summary>
        /// <param name="text">The text to escape</param>
        /// <returns>The escaped text, or <paramref name="text"/> if it is null or empty</returns>
        public static String EscapeNumberFormat(String text)
        {
            if (String.IsNullOrEmpty(text))
                return text;
            var tl = text.Length;
            //  Written directly into the new string (no temporary char array)
            return String.Create(tl + tl, text, static (o, src) =>
            {
                var tl = src.Length;
                for (int i = 0, d = 0; i < tl; ++i)
                {
                    o[d] = '\\';
                    ++d;
                    o[d] = src[i];
                    ++d;
                }
            });
        }

        delegate FormatCellDelegate FormatDelegate(Type dataType, TableDataFormats fmt, String[] options);

        #region Format


        static readonly FormatCellDelegate PerRowFormatter = (cell, value, next) =>
        {
            //  The same contract as the web client (ui/cells.js PerRowFormat): "TypeName|Format|NextValue", the format and next value are optional
            //  (Stats writes "TypeName|Format"). The type was looked up from "|Format..." (never a type), a third part was parsed as part of the
            //  format (an exception), and the formatter got the whole text as its next value.
            var valType = value?.GetType();
            var data = next as String;
            Object nextValue = null;
            if (data != null)
            {
                var si = data.IndexOf('|');
                if (si < 0)
                {
                    valType = valType ?? TypeFinder.GetForData(data);
                    data = null;
                }else
                {
                    valType = valType ?? TypeFinder.GetForData(data.Substring(0, si));     //  (the data type policy: the name is cell data)
                    var si2 = data.IndexOf('|', si + 1);
                    if (si2 >= 0)
                        nextValue = data.Substring(si2 + 1);
                    data = si2 < 0 ? data.Substring(si + 1) : data.Substring(si + 1, si2 - si - 1);
                }
            }
            var fmt = GetCellFormatter(valType, String.IsNullOrEmpty(data) ? null : data) ?? DefaultFormatter;
            fmt(cell, value, nextValue);
        };

        /// <summary>
        /// The name of an enum value (an enum, or a number from a serializer), null stays null, other texts are kept.
        /// </summary>
        /// <param name="enumType">The enum type</param>
        /// <param name="value">The value</param>
        /// <returns>The name (the flag names for a flags enum), or the value</returns>
        static Object EnumToText(Type enumType, Object value)
        {
            if ((value == null) || (value is String))
                return value;
            if (value is Enum e)
                return e.ToString();
            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            if (Int64.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                return Enum.ToObject(enumType, l).ToString();
            if (UInt64.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul))
                return Enum.ToObject(enumType, ul).ToString();
            return text;
        }

        static FormatCellDelegate GetDefaultFormatter(Type dataType, TableDataFormats fmt, String[] options)
        {
            var fmtStr = TypeGeneric;
            if (dataType != null)
            {
                //  Enums (also nullable): the name, as the web client and the CSV export show it (exported data is often serialized, so the value is a number)
                var enumType = Nullable.GetUnderlyingType(dataType) ?? dataType;
                if (enumType.IsEnum)
                    return (cell, value, next) => cell.Value = EnumToText(enumType, value);
                if (TypeFormatters.TryGetValue(dataType, out var tf))
                    return tf.Item1(dataType, tf.Item2, tf.Item3);
                if (TypeStyle.TryGetValue(dataType, out var temp))
                    fmtStr = temp;
            }
            var ol = options?.Length ?? 0;
            String prefix = "";
            String suffix = "";
            if (ol > 2)
            {
                var textFmt = (options[2] ?? "{0}").Replace("{1}", "{0}");
                var sp = textFmt.FastIndexOf("{0}");
                if (sp >= 0)
                {
                    prefix = EscapeNumberFormat(textFmt.Substring(0, sp));
                    suffix = EscapeNumberFormat(textFmt.Substring(sp + 3));
                    var p = fmtStr.Split(';');
                    var pl = p.Length;
                    for (int i = 0; i < pl; ++i)
                    {
                        var text = p[i];
                        var li = text.LastIndexOf(']');
                        if (li < 0)
                        {
                            p[i] = String.Join(text, prefix, suffix);
                        }else
                        {
                            ++li;
                            p[i] = String.Concat(text.Substring(0, li), prefix, text.Substring(li), suffix);
                        }
                    }
                    fmtStr = String.Join(';', p);
                }
            }
            //  Exported table data is often deserialized from json (the web client's current view, an api), so a date time is an ISO 8601 text:
            //  make it a real (UTC) date cell
            if (dataType == typeof(DateTime))
            {
                var dfmt = fmtStr;
                return (cell, value, next) =>
                {
                    if ((value is String s) && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                        value = dt;
                    cell.Value = value;
                    cell.Style.NumberFormat = dfmt;
                };
            }
            return (cell, value, next) =>
            {
                cell.Value = value;
                cell.Style.NumberFormat = fmtStr;
            };
        }

        const ulong MaxLongU = (1UL << 53);
        const long MaxLong = (1L << 53);

        static FormatCellDelegate GetUrlFormatter(Type dataType, TableDataFormats fmt, String[] options)
        {
            var ol = options?.Length;
            var fmtText = ol > 1 ? options[1] : "{0}";
            var urlFmt = ol > 2 ? options[2] : "{2}";
            var titleFmt = ol > 3 ? options[3] : "Click to open \"{3}\".";
            return (cell, value, next) =>
            {
                try
                {
                    next = next ?? value;
                    var text = Format(fmtText, value, next);
                    var url = Format(urlFmt, value, next, text);
                    var title = Format(titleFmt, value, next, text, url);
                    cell.Value = text;
                    if (!String.IsNullOrEmpty(url))
                    {
                        cell.Hyperlink.Location = url;
                        cell.Hyperlink.IsExternal = true;
                        if (!String.IsNullOrEmpty(title))
                            cell.Hyperlink.ToolTip = title;
                    }
                }
                catch
                {
                    cell.Value = value;
                }
            };
        }

        static FormatCellDelegate GetTagsFormatter(Type dataType, TableDataFormats fmt, String[] options)
        {
            var ol = options?.Length;
            var fmtText = ol > 1 ? options[1] : "{0}";
            return (cell, value, next) =>
            {
                try
                {
                    var vals = (value?.ToString() ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    var text = string.Join(", ", vals.Select(x =>
                    {
                        var k = x.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                        return Format(fmtText, x, k[0], k.Length > 1 ? k[1] : fmtText);
                    }));
                    cell.Value = text;
                }
                catch
                {
                    cell.Value = value;
                }
            };
        }

        static FormatCellDelegate GetNumberFormatter(Type dataType, TableDataFormats fmt, params String[] options)
        {
            var ol = options?.Length;
            int decimals = 2;
            if (ol > 1 && int.TryParse(options[1], out var temp))
                decimals = temp < 0 ? (DecimalTypes.Contains(dataType) ? -temp : 0) : temp;
            var dec = decimals > 0 ? "." + new String('0', decimals) : "";
            String prefix = "";
            String suffix = "";
            if (ol > 2)
            {
                var textFmt = (options[2] ?? "{0}").Replace("{1}", "{0}");
                var sp = textFmt.FastIndexOf("{0}");
                if (sp >= 0)
                {
                    prefix = EscapeNumberFormat(textFmt.Substring(0, sp));
                    suffix = EscapeNumberFormat(textFmt.Substring(sp + 3));
                }
            }
            dec += suffix;
            var fmtStr = String.Concat(prefix, "#,##0", dec, ";[Red]", prefix, "-#,##0", dec, ";[Blue]", prefix, "0", dec);
            var fmtStrText = String.Join("@", prefix, suffix);
            //  An amount in a currency (the fifth option, see TableDataCurrencyAttribute): a number cell with the ISO 4217 code in the number format ("1,234.50 USD")
            var curFmt = ol > 5 ? options[5] : null;
            if (!String.IsNullOrEmpty(curFmt))
            {
                return (cell, value, next) =>
                {
                    String code = null;
                    try
                    {
                        code = Format(curFmt, value, next, value);
                    }
                    catch
                    {
                    }
                    cell.Value = value;
                    if (String.IsNullOrEmpty(code))
                    {
                        cell.Style.NumberFormat = fmtStr;
                        return;
                    }
                    var d = dec + EscapeNumberFormat(" " + code);
                    cell.Style.NumberFormat = String.Concat(prefix, "#,##0", d, ";[Red]", prefix, "-#,##0", d, ";[Blue]", prefix, "0", d);
                };
            }
            if (dataType == typeof(long))
            {
                return (cell, value, next) =>
                {
                    try
                    {
                        var v = (long)value;
                        var max = MaxLong;
                        if ((v > max) || (v < -max))
                        {
                            cell.Value = value;
                            cell.Style.NumberFormat = fmtStrText;
                            return;
                        }
                        cell.Value = (double)v;
                        cell.Style.NumberFormat = fmtStr;
                    }
                    catch
                    {
                        cell.Value = value;
                        cell.Style.NumberFormat = fmtStrText;
                    }
                };
            }
            if (dataType == typeof(ulong))
            {
                return (cell, value, next) =>
                {
                    try
                    {
                        var v = (ulong)value;
                        if (v > MaxLong)
                        {
                            cell.Value = value;
                            cell.Style.NumberFormat = fmtStrText;
                            return;
                        }
                        cell.Value = (double)v;
                        cell.Style.NumberFormat = fmtStr;
                    }
                    catch
                    {
                        cell.Value = value;
                        cell.Style.NumberFormat = fmtStrText;
                    }
                };
            }

            return (cell, value, next) =>
            {
                cell.Value = value;
                cell.Style.NumberFormat = fmtStr;
            };
        }

        static FormatCellDelegate GetByteSizeFormatter(Type dataType, TableDataFormats fmt, String[] options)
            => GetNumberFormatter(dataType, TableDataFormats.Number, null, "0", "{0} bytes");

        static FormatCellDelegate GetByteSpeedFormatter(Type dataType, TableDataFormats fmt, String[] options)
            => GetNumberFormatter(dataType, TableDataFormats.Number, null, "0", "{0} bytes/s");


        static FormatCellDelegate GetPerRowFormatter(Type dataType, TableDataFormats fmt, String[] options)
            => PerRowFormatter;

        static readonly Dictionary<TableDataFormats, FormatDelegate> FmtStyles = new Dictionary<TableDataFormats, FormatDelegate>()
        {
            { TableDataFormats.Default, GetDefaultFormatter },
            { TableDataFormats.Url, GetUrlFormatter },
            { TableDataFormats.Tags, GetTagsFormatter },
            { TableDataFormats.Number, GetNumberFormatter },
            { TableDataFormats.ByteSize, GetByteSizeFormatter },
            { TableDataFormats.ByteSpeed, GetByteSpeedFormatter },
            { TableDataFormats.Duration, GetDuration },
            { TableDataFormats.PerRowFormat, GetPerRowFormatter },
        };


        static readonly IReadOnlySet<Type> DecimalTypes = ReadOnlyData.Set(
            typeof(Single),
            typeof(Double),
            typeof(Decimal)
        );




        const int SecondsPerDay = 86400;

        /// <summary>
        /// A numeric duration is in seconds (the same as the web table's Duration format), Excel durations are in days
        /// </summary>
        static double ToDays(Decimal v) => (Double)(v / SecondsPerDay);

        static readonly Dictionary<Type, Func<Object, double>> TypeToDays = new Dictionary<Type, Func<object, double>>()
        {
            { typeof(TimeSpan), value => value.GetType() == typeof(String) ? TimeSpan.Parse((String)value).TotalDays : ((TimeSpan)value).TotalDays },
            { typeof(Double), value => ToDays((Decimal)(Double)value) },
            { typeof(Decimal), value => ToDays((Decimal)value) },
            { typeof(Single), value => ToDays((Decimal)(Single)value) },
            { typeof(SByte), value => ToDays((Decimal)(SByte)value) },
            { typeof(Int16), value => ToDays((Decimal)(Int16)value) },
            { typeof(Int32), value => ToDays((Decimal)(Int32)value) },
            { typeof(Int64), value => ToDays((Decimal)(Int64)value) },
            { typeof(Byte), value => ToDays((Decimal)(Byte)value) },
            { typeof(UInt16), value => ToDays((Decimal)(UInt16)value) },
            { typeof(UInt32), value => ToDays((Decimal)(UInt32)value) },
            { typeof(UInt64), value => ToDays((Decimal)(UInt64)value) },
        };


        /// <summary>
        /// Replace the conditional duration number format (used while formatting) of a cell with a plain "[hh]:mm:ss.0000" format, other formats are left as is.
        /// Used when exporting to PDF.
        /// </summary>
        /// <param name="cell">The cell to normalize</param>
        public static void NormalizeDuration(ExcelCell cell)
        {
            if (cell.Style.NumberFormat != FmtDuration)
                return;
            cell.Style.NumberFormat = "[hh]:mm:ss.0000";
        }

        static readonly String FmtDuration = String.Concat(
            "[<", (60.0 / SecondsPerDay).ToString(CultureInfo.InvariantCulture), @"]s.000\ \s;",
            "[>3", (10.0 / SecondsPerDay).ToString(CultureInfo.InvariantCulture), @"][Red]#,##0.00\ \d\a\y\s;",
            "[Blue][hh]:mm:ss");

        static FormatCellDelegate GetDuration(Type dataType, TableDataFormats fmt, String[] options)
        {
            if ((dataType != null) && TypeToDays.TryGetValue(dataType, out var td))
            {
                return (cell, value, next) =>
                {
                    try
                    {
                        double days = 0;
                        if (value != null)
                            days = td(value);
                        cell.Value = days;
                        cell.Style.NumberFormat = FmtDuration;
                    }
                    catch
                    {
                        cell.Value = value;
                    }
                };
            }
            return DefaultFormatter;
        }


        #endregion// Format

        #region Type 


        /// <summary>
        /// Excel number format for integers (thousand separators, negative values in red, zero in blue)
        /// </summary>
        public const String TypeInteger = @"#,##0;[Red]-#,##0;[Blue]0";

        /// <summary>
        /// Excel number format for decimal numbers (two decimals, thousand separators, negative values in red, zero in blue)
        /// </summary>
        public const String TypeDecimal = @"#,##0.00;[Red]-#,##0.00;[Blue]0.00";

        /// <summary>
        /// Excel number format for date and time values
        /// </summary>
        public const String TypeDateTime = @"YYYY-MM-DD hh:mm:ss;[Red]\-";

        /// <summary>
        /// Excel number format for date only values
        /// </summary>
        public const String TypeDateOnly = @"YYYY-MM-DD;[Red]\-";
        /// <summary>
        /// Excel number format for time only values
        /// </summary>
        public const String TypeTimeOnly = @"hh:mm:ss;[Red]\-";

        /// <summary>
        /// Excel number format for text ("@")
        /// </summary>
        public const String TypeGeneric = "@";


        static readonly Dictionary<Type, Tuple<FormatDelegate, TableDataFormats, String[]>> TypeFormatters = new Dictionary<Type, Tuple<FormatDelegate, TableDataFormats, String[]>>()
        {
            { typeof(Int64), Tuple.Create((FormatDelegate)GetNumberFormatter, TableDataFormats.Number, new String[] { null, "0" })},
            { typeof(UInt64), Tuple.Create((FormatDelegate)GetNumberFormatter, TableDataFormats.Number, new String[] { null, "0" })},
            { typeof(TimeSpan), Tuple.Create((FormatDelegate)GetDuration, TableDataFormats.Duration, Array.Empty<String>()) },
        };



        static readonly Dictionary<Type, String> TypeStyle = new Dictionary<Type, String>()
        {
            { typeof(SByte), TypeInteger },
            { typeof(Int16), TypeInteger },
            { typeof(Int32), TypeInteger },

            { typeof(Byte), TypeInteger },
            { typeof(UInt16), TypeInteger },
            { typeof(UInt32), TypeInteger },

            { typeof(Single), TypeDecimal },
            { typeof(Double), TypeDecimal },
            { typeof(Decimal), TypeDecimal },

            { typeof(DateTime), TypeDateTime },
            { typeof(DateOnly), TypeDateOnly },
            { typeof(TimeOnly), TypeTimeOnly },

        };

        #endregion//Type 

    }

}
