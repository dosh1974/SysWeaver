using System;
using System.Data;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// The value to bind for a SqlParameter of a column type: SqlClient's parameters take an Object (boxing, like MySqlConnector), and it can't
    /// send sbyte / ushort / uint / ulong / enums / char / TimeSpan into the columns the dialect declares for them, so those are converted by
    /// the parameter's SqlDbType (MySqlValues.ToValue does the same for MySql).
    /// </summary>
    /// <remarks>
    /// Boxes are reused: a cached command's parameter (a bulk column reader) passes its last value as box, a box of the same type is overwritten
    /// in place. That needs every box in a parameter to be the layer's own: a value type is always boxed here, never a box the application
    /// handed in (<see cref="Boxed"/>); bool uses two shared boxes that are never written.
    /// </remarks>
    internal static class MsSqlValues
    {
        static readonly Object True = true;
        static readonly Object False = false;

        static bool IsText(SqlDbType t) => t is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.NChar or SqlDbType.Char or SqlDbType.NText or SqlDbType.Text;

        static bool IsBinary(SqlDbType t) => t is SqlDbType.VarBinary or SqlDbType.Binary or SqlDbType.Image;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static TV Get<T, TV>(ref T value) where TV : struct
            => typeof(T) == typeof(TV) ? Unsafe.As<T, TV>(ref value) : Unsafe.As<T, TV?>(ref value).GetValueOrDefault();

        /// <summary>
        /// The value in the box of the previous value (same type: overwritten in place), else in a new one
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Object Put<TV>(Object box, TV value) where TV : struct
        {
            if (box is TV)
            {
                Unsafe.Unbox<TV>(box) = value;
                return box;
            }
            return value;
        }

        /// <summary>
        /// The value of a parameter of this SqlDbType (null = inferred from the value). size: the column length of a text column (32 = a
        /// CHAR(32) "N" guid). box: the previous value of the parameter (reused, see remarks of the class). Null (and a Nullable without
        /// value) is DBNull.Value.
        /// </summary>
        public static Object ToValue<T>(T value, SqlDbType? type, int size, Object box = null)
        {
            if (value is null)
                return DBNull.Value;
            if (!typeof(T).IsValueType)
            {
                if (typeof(T) == typeof(String))
                    return type == SqlDbType.Json ? MsSqlJson.PlainNumbers((String)(Object)value) : value;
                if (typeof(T) == typeof(byte[]))
                    return value;
                return Boxed(value, type, size);
            }
            if (typeof(T) == typeof(int) || typeof(T) == typeof(int?))
            {
                var i = Get<T, int>(ref value);
                return type is null or SqlDbType.Int ? Put(box, i) : Narrow(i, type, box);
            }
            if (typeof(T) == typeof(long) || typeof(T) == typeof(long?))
                return Narrow(Get<T, long>(ref value), type, box);
            if (typeof(T) == typeof(decimal) || typeof(T) == typeof(decimal?))
                return Put(box, Get<T, decimal>(ref value));
            if (typeof(T) == typeof(double) || typeof(T) == typeof(double?))
                return Put(box, Get<T, double>(ref value));
            if (typeof(T) == typeof(float) || typeof(T) == typeof(float?))
                return Put(box, Get<T, float>(ref value));
            if (typeof(T) == typeof(short) || typeof(T) == typeof(short?))
                return Put(box, Get<T, short>(ref value));
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(byte?))
                return Put(box, Get<T, byte>(ref value));
            if (typeof(T) == typeof(Guid) || typeof(T) == typeof(Guid?))
                return Guid(Get<T, Guid>(ref value), type, size, box);
            if (typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTime?))
                return Put(box, Utc(Get<T, DateTime>(ref value)));
            if (typeof(T) == typeof(DateTimeOffset) || typeof(T) == typeof(DateTimeOffset?))
                return type == SqlDbType.DateTimeOffset ? Put(box, Get<T, DateTimeOffset>(ref value)) : Put(box, Get<T, DateTimeOffset>(ref value).UtcDateTime);
            if (typeof(T) == typeof(bool) || typeof(T) == typeof(bool?))
            {
                var b = Get<T, bool>(ref value);
                return type is null or SqlDbType.Bit ? b ? True : False : Narrow(b ? 1L : 0L, type, box);
            }
            if (typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(TimeSpan?))
            {
                var ts = Get<T, TimeSpan>(ref value);
                return type == SqlDbType.Time ? Put(box, ts) : Narrow(ts.Ticks, type, box);
            }
            if (typeof(T) == typeof(DateOnly) || typeof(T) == typeof(DateOnly?))
                return Put(box, Get<T, DateOnly>(ref value).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            if (typeof(T) == typeof(TimeOnly) || typeof(T) == typeof(TimeOnly?))
                return Put(box, Get<T, TimeOnly>(ref value).ToTimeSpan());
            if (typeof(T) == typeof(sbyte) || typeof(T) == typeof(sbyte?))
                return Narrow(Get<T, sbyte>(ref value), type, box);
            if (typeof(T) == typeof(ushort) || typeof(T) == typeof(ushort?))
                return Narrow(Get<T, ushort>(ref value), type, box);
            if (typeof(T) == typeof(uint) || typeof(T) == typeof(uint?))
                return Narrow(Get<T, uint>(ref value), type, box);
            if ((typeof(T) == typeof(ulong) || typeof(T) == typeof(ulong?)) && type is null or SqlDbType.Decimal)
                return Put(box, (decimal)Get<T, ulong>(ref value));
            if (DbIntegral<T>.IsEnum && !(type != null && IsText(type.Value)))
                return Narrow(DbIntegral<T>.ToInt64(ref value), type, box);
            return Boxed(value, type, size);
        }

        /// <summary>
        /// A value of any other type (raw SQL holes, rare member types): the conversions by its runtime type
        /// </summary>
        public static Object Boxed(Object value, SqlDbType? type, int size)
        {
            switch (value)
            {
                case null:
                    return DBNull.Value;
                case DBNull:
                    return value;
                case Guid g:
                    return Guid(g, type, size, null);
                case DateTime d:
                    return Utc(d);
                case DateTimeOffset o when type == SqlDbType.DateTimeOffset:
                    return o;
                case DateTimeOffset o:
                    return o.UtcDateTime;
                case TimeSpan ts:
                    return type == SqlDbType.Time ? ts : Narrow(ts.Ticks, type, null);
                case DateOnly d:
                    // SqlClient converts no DateOnly into a datetime2 / datetime parameter; a DateTime fits date columns too
                    return d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                case TimeOnly t:
                    return t.ToTimeSpan();
                case bool b:
                    return type is null or SqlDbType.Bit ? b ? True : False : Narrow(b ? 1L : 0L, type, null);
                case char c:
                    return c.ToString();
                case sbyte sb:
                    return Narrow(sb, type, null);
                case ushort us:
                    return Narrow(us, type, null);
                case uint ui:
                    return Narrow(ui, type, null);
                case ulong ul:
                    return type is null or SqlDbType.Decimal ? (decimal)ul : (Object)(type == SqlDbType.BigInt ? checked((long)ul) : ul.ToString(System.Globalization.CultureInfo.InvariantCulture));
                case Enum e:
                    if (type != null && IsText(type.Value))
                        return e.ToString();
                    return Narrow(Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture), type, null);
                case int i:
                    return type is null or SqlDbType.Int ? i : Narrow(i, type, null);
                case long l:
                    return Narrow(l, type, null);
                // boxed again: a box of the application must never be overwritten by the next value (see the remarks of the class)
                case decimal m:
                    return m;
                case double d:
                    return d;
                case float f:
                    return f;
                case short s:
                    return s;
                case byte b:
                    return b;
            }
            return value;
        }

        static Object Guid(Guid g, SqlDbType? type, int size, Object box)
        {
            if (type != null && IsText(type.Value))
                return g.ToString(size == 32 ? "N" : "D");
            if (type != null && IsBinary(type.Value))
                return g.ToByteArray(true);
            return Put(box, g);
        }

        static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d;

        /// <summary>
        /// An integer as the CLR type of the parameter's SqlDbType (SqlClient converts a boxed Int64 into an int parameter only through
        /// IConvertible; exact types avoid the conversion and its overflow surprises)
        /// </summary>
        static Object Narrow(long v, SqlDbType? type, Object box)
        {
            switch (type)
            {
                case null:
                case SqlDbType.BigInt:
                    return Put(box, v);
                case SqlDbType.Int:
                    return Put(box, checked((int)v));
                case SqlDbType.SmallInt:
                    return Put(box, checked((short)v));
                case SqlDbType.TinyInt:
                    return Put(box, checked((byte)v));
                case SqlDbType.Bit:
                    return v != 0 ? True : False;
                case SqlDbType.Decimal:
                    return Put(box, (decimal)v);
                case SqlDbType.Float:
                    return Put(box, (double)v);
                case SqlDbType.Real:
                    return Put(box, (float)v);
            }
            if (IsText(type.Value))
                return v.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Put(box, v);
        }
    }
}
