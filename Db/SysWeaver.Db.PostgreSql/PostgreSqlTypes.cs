using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using NpgsqlTypes;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// Type mapping helpers of the PostgreSql provider: <see cref="DbColumnType"/> -> NpgsqlDbType (parameters and binary COPY) and the
    /// catalog text of format_type() -> <see cref="DbColumnType"/> (schema reader).
    /// </summary>
    internal static class PostgreSqlTypes
    {
        /// <summary>
        /// The NpgsqlDbType to send a value of this column type as (null = let Npgsql infer it from the CLR type).
        /// Explicit where inference is wrong or ambiguous for the column: small / unsigned integers, jsonb written from a string,
        /// timestamptz vs timestamp, numeric.
        /// </summary>
        public static NpgsqlDbType? Map(in DbColumnType t)
        {
            switch (t.Kind)
            {
                case DbTypeKind.Bool:
                    return NpgsqlDbType.Boolean;
                case DbTypeKind.Int8:
                case DbTypeKind.UInt8:
                case DbTypeKind.Int16:
                    return NpgsqlDbType.Smallint;
                case DbTypeKind.UInt16:
                case DbTypeKind.Int32:
                    return NpgsqlDbType.Integer;
                case DbTypeKind.UInt32:
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    return NpgsqlDbType.Bigint;
                case DbTypeKind.UInt64:
                case DbTypeKind.Decimal:
                    return NpgsqlDbType.Numeric;
                case DbTypeKind.Float32:
                    return NpgsqlDbType.Real;
                case DbTypeKind.Float64:
                    return NpgsqlDbType.Double;
                case DbTypeKind.String:
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                    return NpgsqlDbType.Text;
                case DbTypeKind.FixedString:
                    return NpgsqlDbType.Char;
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                    return NpgsqlDbType.Bytea;
                case DbTypeKind.Guid:
                    return NpgsqlDbType.Uuid;
                case DbTypeKind.DateTime:
                case DbTypeKind.DateTimeOffset:
                    return NpgsqlDbType.TimestampTz;
                case DbTypeKind.LocalDateTime:
                    return NpgsqlDbType.Timestamp;
                case DbTypeKind.Date:
                    return NpgsqlDbType.Date;
                case DbTypeKind.Time:
                    return NpgsqlDbType.Time;
                case DbTypeKind.Json:
                    return NpgsqlDbType.Jsonb;
            }
            return null;
        }

        /// <summary>
        /// The element type of a CLR list parameter (T[] or List&lt;T&gt;), null when T is no list (a string and byte[] are values, never lists)
        /// </summary>
        public static Type ListElement(Type t)
        {
            if (t == typeof(String) || t == typeof(byte[]))
                return null;
            if (t.IsArray)
                return t.GetElementType();
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
                return t.GetGenericArguments()[0];
            return null;
        }

        /// <summary>
        /// DateTime values must match the kind of the column: timestamptz takes UTC instants only, timestamp takes the plain (unspecified) value.
        /// The core already normalizes, this keeps a stray Local / Unspecified value from failing inside Npgsql.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static T FixKind<T>(T value, NpgsqlDbType? type)
        {
            if (typeof(T) != typeof(DateTime) || type == null)
                return value;
            ref var d = ref Unsafe.As<T, DateTime>(ref value);
            if (type == NpgsqlDbType.TimestampTz)
            {
                if (d.Kind == DateTimeKind.Utc)
                    return value;
                d = d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);
            }
            else if (type == NpgsqlDbType.Timestamp)
            {
                if (d.Kind == DateTimeKind.Unspecified)
                    return value;
                d = DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
            }
            return value;
        }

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
        /// Normalize the text of <c>format_type(atttypid, atttypmod)</c> to a <see cref="DbColumnType"/>:
        /// "character varying(64)" -> String(64), "timestamp(3) with time zone" -> DateTime (precision 3), "numeric(20,0)" -> UInt64
        /// (the type the dialect writes for ulong), "text" -> Text, "bytea" -> Blob, "jsonb" / "json" -> Json, "integer[]" -> Array, everything
        /// else (enums, domains, interval, citext ...) -> Custom with the catalog text.
        /// </summary>
        /// <param name="formatType">The text of format_type()</param>
        /// <param name="collation">The collation name of the column (null = the database default)</param>
        /// <param name="deterministic">False for a nondeterministic (case / accent insensitive ICU) collation</param>
        public static DbColumnType Parse(String formatType, String collation, bool deterministic)
        {
            var s = formatType.Trim();
            if (s.EndsWith("[]", StringComparison.Ordinal))
                return new DbColumnType(DbTypeKind.Array, Custom: s);
            var (name, args) = Split(s);
            switch (name)
            {
                case "boolean":
                    return new DbColumnType(DbTypeKind.Bool);
                case "smallint":
                    return new DbColumnType(DbTypeKind.Int16);
                case "integer":
                    return new DbColumnType(DbTypeKind.Int32);
                case "bigint":
                    return new DbColumnType(DbTypeKind.Int64);
                case "real":
                    return new DbColumnType(DbTypeKind.Float32);
                case "double precision":
                    return new DbColumnType(DbTypeKind.Float64);
                case "numeric":
                    {
                        // numeric without a precision: any number (every C# decimal, [DbRoundtrip])
                        if (args == null || args.Length == 0)
                            return new DbColumnType(DbTypeKind.Decimal, Custom: DbColumnType.Unbounded);
                        var p = Arg(args, 0);
                        var sc = Arg(args, 1);
                        if (p == 20 && sc == 0)
                            return new DbColumnType(DbTypeKind.UInt64);
                        return new DbColumnType(DbTypeKind.Decimal, Precision: (byte)Math.Clamp(p, 0, 255), Scale: (byte)Math.Clamp(sc, 0, 255));
                    }
                case "character varying":
                    return Text(DbTypeKind.String, args == null ? int.MaxValue : Arg(args, 0), collation, deterministic);
                case "character":
                    return Text(DbTypeKind.FixedString, args == null ? 1 : Arg(args, 0), collation, deterministic);
                case "text":
                    return Text(DbTypeKind.Text, 0, collation, deterministic);
                case "bytea":
                    return new DbColumnType(DbTypeKind.Blob);
                case "uuid":
                    return new DbColumnType(DbTypeKind.Guid);
                case "jsonb":
                case "json":
                    return new DbColumnType(DbTypeKind.Json);
                case "date":
                    return new DbColumnType(DbTypeKind.Date);
                case "timestamp with time zone":
                    return new DbColumnType(DbTypeKind.DateTime, Precision: Prec(args));
                case "timestamp without time zone":
                    return new DbColumnType(DbTypeKind.LocalDateTime, Precision: Prec(args));
                case "time without time zone":
                    return new DbColumnType(DbTypeKind.Time, Precision: Prec(args));
            }
            return new DbColumnType(DbTypeKind.Custom, Custom: s);
        }

        static DbColumnType Text(DbTypeKind kind, int length, String collation, bool deterministic)
        {
            var o = deterministic ? DbTextOptions.CaseSensitive : DbTextOptions.CaseInsensitive;
            return new DbColumnType(kind, length, Text: o, Collation: collation);
        }

        static byte Prec(int[] args) => args == null ? (byte)6 : (byte)Math.Clamp(args[0], 0, 6);

        static int Arg(int[] args, int i) => args != null && i < args.Length ? args[i] : 0;

        /// <summary>
        /// "timestamp(3) with time zone" -> ("timestamp with time zone", [3]), "numeric(19,4)" -> ("numeric", [19, 4]), "text" -> ("text", null)
        /// </summary>
        static (String Name, int[] Args) Split(String s)
        {
            var a = s.IndexOf('(');
            if (a < 0)
                return (s, null);
            var b = s.IndexOf(')', a);
            if (b < 0)
                return (s, null);
            var parts = s.Substring(a + 1, b - a - 1).Split(',', StringSplitOptions.TrimEntries);
            var args = new int[parts.Length];
            for (var i = 0; i < parts.Length; ++i)
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out args[i]))
                    return (s, null);
            return (String.Concat(s.AsSpan(0, a), s.AsSpan(b + 1)).Trim().Replace("  ", " "), args);
        }
    }
}
