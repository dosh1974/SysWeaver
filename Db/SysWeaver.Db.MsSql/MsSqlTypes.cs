using System;
using System.Collections.Generic;
using System.Data;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Type mapping helpers of the SQL Server provider: <see cref="DbColumnType"/> -> the declared T-SQL type (DDL), the SqlDbType / Size /
    /// Precision / Scale of a parameter (always explicit: SqlClient would derive them from the VALUE and every length would make another plan
    /// cache entry), and the sys.types description of a column -> <see cref="DbColumnType"/> (schema reader).
    /// </summary>
    /// <remarks>
    /// Text: UTF-8 varchar with a binary UTF-8 collation (<see cref="CodePointCollation"/>: byte order = code point order, the same order as
    /// MySql utf8mb4_0900_bin / PostgreSql "C"; one byte per ASCII character, the smallest full Unicode form). Lengths are CODE POINTS on every
    /// provider (the core checks them before writing): String(n) is declared varchar(4n) (a code point is at most 4 UTF-8 bytes), capped at 8000
    /// bytes (above: varchar(max)); the reader reports a UTF-8 varchar(k) as String(k / 4). Adopted nvarchar columns: String(k / 4) of their
    /// bytes too (2 UTF-16 units per supplementary character). [DbText(Ascii)] is varchar(n).
    /// Parameters of UTF-8 columns are varchar when the database's default collation is UTF-8 (SqlClient encodes varchar parameters with the
    /// database default code page: init creates the databases with <see cref="CaseInsensitiveCollation"/>), else nvarchar (the server converts).
    /// </remarks>
    internal static class MsSqlTypes
    {
        /// <summary>
        /// The collation of case sensitive text (DbTextOrder.CodePoint): binary UTF-8 (code point order, trailing spaces padded: the
        /// TrailingSpacesIgnored deviation)
        /// </summary>
        internal const String CodePointCollation = "Latin1_General_100_BIN2_UTF8";

        /// <summary>
        /// The collation of [DbText(CaseInsensitive)] text and the default collation of the databases init creates (identifiers case
        /// insensitive, varchar parameters encoded as UTF-8): case insensitive, accent sensitive, supplementary character aware, UTF-8
        /// </summary>
        internal const String CaseInsensitiveCollation = "Latin1_General_100_CI_AS_SC_UTF8";

        /// <summary>
        /// The collation of [DbText(Ascii)] text: single byte binary (not UTF-8, so the reader tells it from Unicode text)
        /// </summary>
        internal const String AsciiCollation = "Latin1_General_100_BIN2";

        /// <summary>
        /// The longest nvarchar(n) (above: nvarchar(max))
        /// </summary>
        internal const int MaxNVarChar = 4000;

        /// <summary>
        /// The longest varchar(n) / varbinary(n) (above: (max))
        /// </summary>
        internal const int MaxVarChar = 8000;

        /// <summary>
        /// The declared UTF-8 varchar length (bytes) of a String(n) column: 4n, -1 = varchar(max)
        /// </summary>
        internal static int Utf8Bytes(int chars)
        {
            if (chars <= 0)
                chars = DbMapping.DefaultStringLength;
            if (chars == int.MaxValue || chars > MaxVarChar / 4)
                return -1;
            return chars * 4;
        }

        /// <summary>
        /// The nvarchar length (UTF-16 units) of a String(n) value: 2n (supplementary characters), -1 = nvarchar(max)
        /// </summary>
        internal static int NVarCharUnits(int chars)
        {
            if (chars <= 0)
                chars = DbMapping.DefaultStringLength;
            if (chars == int.MaxValue || chars > MaxNVarChar / 2)
                return -1;
            return chars * 2;
        }

        /// <summary>
        /// True for single byte (code page) text: [DbText(Ascii)] or a column declared non Unicode
        /// </summary>
        internal static bool SingleByte(in DbColumnType t) => (t.Text & DbTextOptions.Ascii) != 0 || !t.Unicode;

        /// <summary>
        /// True for an adopted nvarchar / nchar column (a known collation that isn't UTF-8 on Unicode text): its parameters stay nvarchar
        /// </summary>
        internal static bool Utf16(in DbColumnType t) => t.Unicode && (t.Text & DbTextOptions.Ascii) == 0 && t.Collation != null && !t.Collation.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The parameter description of a value written to / compared with a column of this type: SqlDbType, Size (chars for text, bytes for
        /// binary, -1 = max), Precision, Scale. Null = let SqlClient infer it from the value (DbTypeKind.Default / Custom).
        /// </summary>
        public static (SqlDbType Type, int Size, byte Precision, byte Scale)? Map(in DbColumnType t) => Map(t, false, true);

        /// <summary>
        /// <see cref="Map(in DbColumnType)"/>; utf8Params: the database's default collation is UTF-8, so UTF-8 text columns get varchar
        /// parameters (exactly the column type: no conversion, index seeks), else nvarchar
        /// </summary>
        public static (SqlDbType Type, int Size, byte Precision, byte Scale)? Map(in DbColumnType t, bool utf8Params, bool nativeJson)
        {
            if (t.Kind is DbTypeKind.String or DbTypeKind.Text or DbTypeKind.Enum && !SingleByte(t) && !Utf16(t))
            {
                var max = t.Kind != DbTypeKind.String;
                return utf8Params
                    ? (SqlDbType.VarChar, max ? -1 : Utf8Bytes(t.Length), (byte)0, (byte)0)
                    : (SqlDbType.NVarChar, max ? -1 : NVarCharUnits(t.Length), (byte)0, (byte)0);
            }
            switch (t.Kind)
            {
                case DbTypeKind.Bool:
                    return (SqlDbType.Bit, 0, 0, 0);
                case DbTypeKind.UInt8:
                    return (SqlDbType.TinyInt, 0, 0, 0);
                case DbTypeKind.Int8:
                case DbTypeKind.Int16:
                    return (SqlDbType.SmallInt, 0, 0, 0);
                case DbTypeKind.UInt16:
                case DbTypeKind.Int32:
                    return (SqlDbType.Int, 0, 0, 0);
                case DbTypeKind.UInt32:
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    return (SqlDbType.BigInt, 0, 0, 0);
                case DbTypeKind.UInt64:
                    return (SqlDbType.Decimal, 0, 20, 0);
                case DbTypeKind.Decimal:
                    return (SqlDbType.Decimal, 0, t.Precision == 0 ? (byte)19 : t.Precision, t.Precision == 0 ? (byte)4 : t.Scale);
                case DbTypeKind.Float32:
                    return (SqlDbType.Real, 0, 0, 0);
                case DbTypeKind.Float64:
                    return (SqlDbType.Float, 0, 0, 0);
                case DbTypeKind.String:
                    if (SingleByte(t))
                        return (SqlDbType.VarChar, t.Length <= 0 ? DbMapping.DefaultStringLength : t.Length > MaxVarChar ? -1 : t.Length, 0, 0);
                    return (SqlDbType.NVarChar, NVarCharUnits(t.Length), 0, 0);
                case DbTypeKind.FixedString:
                    if (SingleByte(t))
                        return (SqlDbType.Char, t.Length <= 0 ? 1 : t.Length, 0, 0);
                    return (SqlDbType.NChar, t.Length <= 0 ? 1 : t.Length, 0, 0);
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    // the native json type (2025): SqlDbType.Json; the text form: the text parameter of the database
                    return nativeJson && !t.IsJsonScalar ? (SqlDbType.Json, -1, (byte)0, (byte)0) : (utf8Params ? SqlDbType.VarChar : SqlDbType.NVarChar, -1, (byte)0, (byte)0);
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                    return (SingleByte(t) ? SqlDbType.VarChar : SqlDbType.NVarChar, -1, 0, 0);
                case DbTypeKind.Binary:
                    return (SqlDbType.VarBinary, t.Length <= 0 || t.Length > MaxVarChar ? -1 : t.Length, 0, 0);
                case DbTypeKind.FixedBinary:
                    return (SqlDbType.Binary, t.Length <= 0 ? 1 : t.Length, 0, 0);
                case DbTypeKind.Blob:
                    return (SqlDbType.VarBinary, -1, 0, 0);
                case DbTypeKind.Guid:
                    return (SqlDbType.UniqueIdentifier, 0, 0, 0);
                case DbTypeKind.DateTime:
                case DbTypeKind.DateTimeOffset:
                case DbTypeKind.LocalDateTime:
                    return (t.KeepsOffset ? SqlDbType.DateTimeOffset : SqlDbType.DateTime2, 0, 0, Fraction(t));
                case DbTypeKind.Date:
                    return (SqlDbType.Date, 0, 0, 0);
                case DbTypeKind.Time:
                    return (SqlDbType.Time, 0, 0, Fraction(t));
                case DbTypeKind.Custom when String.Equals(t.Custom, DbRoundtrip.Variant, StringComparison.OrdinalIgnoreCase):
                    // a [DbRoundtrip] decimal: SqlClient sends the value with its own precision and scale inside the sql_variant
                    return (SqlDbType.Variant, 0, 0, 0);
            }
            return null;
        }

        /// <summary>
        /// The fractional second digits of a datetime2 / time column: the declared precision, 6 by default (microseconds, like MySql DATETIME(6)
        /// and PostgreSql timestamptz)
        /// </summary>
        internal static byte Fraction(in DbColumnType t) => t.Precision == 0 ? (byte)6 : Math.Min(t.Precision, (byte)7);

        /// <summary>
        /// The natural CLR type to read a column as (<see cref="DbColumnInfo.ClrType"/>)
        /// </summary>
        public static Type ClrOf(in DbColumnType t)
        {
            switch (t.Kind)
            {
                case DbTypeKind.Bool:
                    return typeof(bool);
                case DbTypeKind.Int8:
                    return typeof(sbyte);
                case DbTypeKind.UInt8:
                    return typeof(byte);
                case DbTypeKind.Int16:
                    return typeof(short);
                case DbTypeKind.UInt16:
                    return typeof(ushort);
                case DbTypeKind.Int32:
                    return typeof(int);
                case DbTypeKind.UInt32:
                    return typeof(uint);
                case DbTypeKind.Int64:
                    return typeof(long);
                case DbTypeKind.UInt64:
                    return typeof(ulong);
                case DbTypeKind.Float32:
                    return typeof(float);
                case DbTypeKind.Float64:
                    return typeof(double);
                case DbTypeKind.Decimal:
                    return typeof(decimal);
                case DbTypeKind.String:
                case DbTypeKind.FixedString:
                case DbTypeKind.Text:
                case DbTypeKind.Json:
                case DbTypeKind.Enum:
                    return typeof(String);
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                    return typeof(byte[]);
                case DbTypeKind.Guid:
                    return typeof(Guid);
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                    return typeof(DateTime);
                case DbTypeKind.DateTimeOffset:
                    return typeof(DateTimeOffset);
                case DbTypeKind.Date:
                    return typeof(DateOnly);
                case DbTypeKind.Time:
                    return typeof(TimeOnly);
                case DbTypeKind.TimeSpan:
                    return typeof(TimeSpan);
            }
            return typeof(Object);
        }

        /// <summary>
        /// A column of sys.columns / sys.types -> <see cref="DbColumnType"/>.
        /// </summary>
        /// <param name="type">The system type name (sys.types.name of the system_type_id: nvarchar, int, datetime2 ...)</param>
        /// <param name="maxLength">sys.columns.max_length (BYTES, -1 = max)</param>
        /// <param name="precision">sys.columns.precision</param>
        /// <param name="scale">sys.columns.scale</param>
        /// <param name="collation">sys.columns.collation_name (null for non text)</param>
        /// <param name="userType">The user type name when the column uses an alias / CLR type (reported as Custom), else null</param>
        public static DbColumnType Parse(String type, int maxLength, int precision, int scale, String collation, String userType = null)
        {
            if (userType != null)
                return new DbColumnType(DbTypeKind.Custom, Custom: userType);
            switch (type)
            {
                case "bit":
                    return new DbColumnType(DbTypeKind.Bool);
                case "tinyint":
                    return new DbColumnType(DbTypeKind.UInt8);
                case "smallint":
                    return new DbColumnType(DbTypeKind.Int16);
                case "int":
                    return new DbColumnType(DbTypeKind.Int32);
                case "bigint":
                    return new DbColumnType(DbTypeKind.Int64);
                case "real":
                    return new DbColumnType(DbTypeKind.Float32);
                case "float":
                    return precision <= 24 ? new DbColumnType(DbTypeKind.Float32) : new DbColumnType(DbTypeKind.Float64);
                case "decimal":
                case "numeric":
                    if (precision == 20 && scale == 0)
                        return new DbColumnType(DbTypeKind.UInt64);
                    return new DbColumnType(DbTypeKind.Decimal, Precision: (byte)Math.Clamp(precision, 0, 255), Scale: (byte)Math.Clamp(scale, 0, 255));
                case "money":
                    return new DbColumnType(DbTypeKind.Decimal, Precision: 19, Scale: 4);
                case "smallmoney":
                    return new DbColumnType(DbTypeKind.Decimal, Precision: 10, Scale: 4);
                case "nvarchar":
                    return Text(maxLength < 0 ? DbTypeKind.Text : DbTypeKind.String, maxLength < 0 ? 0 : maxLength / 4, collation, true);
                case "nchar":
                    return Text(DbTypeKind.FixedString, Math.Max(1, maxLength / 2), collation, true);
                case "varchar":
                    // a UTF-8 collation: full Unicode, 4 bytes per code point at most (what String(n) declares); else code page text
                    if (collation != null && collation.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase))
                        return Text(maxLength < 0 ? DbTypeKind.Text : DbTypeKind.String, maxLength < 0 ? 0 : maxLength / 4, collation, true);
                    return Text(maxLength < 0 ? DbTypeKind.Text : DbTypeKind.String, maxLength < 0 ? 0 : maxLength, collation, false);
                case "char":
                    return Text(DbTypeKind.FixedString, Math.Max(1, maxLength), collation, false);
                case "ntext":
                    return Text(DbTypeKind.Text, 0, collation, true);
                case "text":
                    return Text(DbTypeKind.Text, 0, collation, false);
                case "varbinary":
                    return maxLength < 0 ? new DbColumnType(DbTypeKind.Blob) : new DbColumnType(DbTypeKind.Binary, maxLength);
                case "binary":
                    return new DbColumnType(DbTypeKind.FixedBinary, Math.Max(1, maxLength));
                case "image":
                    return new DbColumnType(DbTypeKind.Blob);
                case "uniqueidentifier":
                    return new DbColumnType(DbTypeKind.Guid);
                case "datetime2":
                    return new DbColumnType(DbTypeKind.DateTime, Precision: (byte)Math.Clamp(scale, 0, 7));
                case "datetime":
                    // 1/300 s resolution: reported with 3 digits (narrower than datetime2(6): adopted as lossy)
                    return new DbColumnType(DbTypeKind.DateTime, Precision: 3);
                case "smalldatetime":
                    return new DbColumnType(DbTypeKind.DateTime, Precision: 0);
                case "datetimeoffset":
                    return new DbColumnType(DbTypeKind.DateTimeOffset, Precision: (byte)Math.Clamp(scale, 0, 7), Custom: DbColumnType.WithOffset);
                case "date":
                    return new DbColumnType(DbTypeKind.Date);
                case "time":
                    return new DbColumnType(DbTypeKind.Time, Precision: (byte)Math.Clamp(scale, 0, 7));
                case "json":
                    return new DbColumnType(DbTypeKind.Json);
            }
            // xml, sql_variant, rowversion / timestamp, hierarchyid, geography, geometry, vector ...
            return new DbColumnType(DbTypeKind.Custom, Custom: Describe(type, maxLength, precision, scale));
        }

        /// <summary>
        /// The T-SQL text of a sys type (for Custom columns and messages): nvarchar(64), decimal(19,4), varbinary(max), datetime2(6)
        /// </summary>
        public static String Describe(String type, int maxLength, int precision, int scale)
        {
            switch (type)
            {
                case "nvarchar":
                case "nchar":
                    return String.Concat(type, "(", maxLength < 0 ? "max" : (maxLength / 2).ToString(System.Globalization.CultureInfo.InvariantCulture), ")");
                case "varchar":
                case "char":
                case "varbinary":
                case "binary":
                    return String.Concat(type, "(", maxLength < 0 ? "max" : maxLength.ToString(System.Globalization.CultureInfo.InvariantCulture), ")");
                case "decimal":
                case "numeric":
                    return String.Concat(type, "(", precision.ToString(System.Globalization.CultureInfo.InvariantCulture), ",", scale.ToString(System.Globalization.CultureInfo.InvariantCulture), ")");
                case "datetime2":
                case "datetimeoffset":
                case "time":
                    return String.Concat(type, "(", scale.ToString(System.Globalization.CultureInfo.InvariantCulture), ")");
            }
            return type;
        }

        static DbColumnType Text(DbTypeKind kind, int length, String collation, bool unicode)
        {
            var ci = collation != null && collation.Contains("_CI", StringComparison.OrdinalIgnoreCase);
            var bin = collation != null && collation.Contains("_BIN", StringComparison.OrdinalIgnoreCase);
            var o = ci ? DbTextOptions.CaseInsensitive : DbTextOptions.CaseSensitive;
            // varchar with a binary collation is what [DbText(Ascii)] declares
            if (!unicode && bin)
                o |= DbTextOptions.Ascii;
            return new DbColumnType(kind, length, Text: o, Collation: collation, Unicode: unicode || bin);
        }

        /// <summary>
        /// The system type names of sys.types (system_type_id = user_type_id) the reader resolves alias types through
        /// </summary>
        internal static readonly HashSet<String> SystemTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "bit", "tinyint", "smallint", "int", "bigint", "real", "float", "decimal", "numeric", "money", "smallmoney", "nvarchar", "nchar", "varchar",
            "char", "ntext", "text", "varbinary", "binary", "image", "uniqueidentifier", "datetime2", "datetime", "smalldatetime", "datetimeoffset",
            "date", "time", "json", "xml", "sql_variant", "timestamp", "hierarchyid", "geography", "geometry", "sysname", "vector",
        };
    }
}
