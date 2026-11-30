using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Parameter binding for MySqlConnector: the MySqlDbType of a column type, and the value as the connector wants it for that type.
    /// MySqlParameter.Value is an object, so value types box here (the one boxing point of the MySql pipeline); the type is set explicitly
    /// so the connector never infers it per execution. Values arrive either raw (the member value) or already converted by a
    /// DbValueConverter (byte[] for BINARY(16) guids, String for enum names ...): both are bound correctly.
    /// </summary>
    internal static class MySqlValues
    {
        /// <summary>
        /// The MySqlDbType for a parameter compared to / written into a column of this (adopted) type; Default kinds use the CLR type
        /// </summary>
        public static MySqlDbType DbTypeOf(in DbColumnType type, Type clr)
        {
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                    return MySqlConverters.IsBit(type) ? MySqlDbType.Bit : MySqlDbType.Bool;
                case DbTypeKind.Int8: return MySqlDbType.Byte;
                case DbTypeKind.UInt8: return MySqlDbType.UByte;
                case DbTypeKind.Int16: return MySqlDbType.Int16;
                case DbTypeKind.UInt16: return MySqlDbType.UInt16;
                case DbTypeKind.Int32: return MySqlDbType.Int32;
                case DbTypeKind.UInt32: return MySqlDbType.UInt32;
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    return MySqlDbType.Int64;
                case DbTypeKind.UInt64: return MySqlDbType.UInt64;
                case DbTypeKind.Float32: return MySqlDbType.Float;
                case DbTypeKind.Float64: return MySqlDbType.Double;
                case DbTypeKind.Decimal: return MySqlDbType.NewDecimal;
                case DbTypeKind.String:
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                    return MySqlDbType.VarChar;
                case DbTypeKind.FixedString:
                    return MySqlDbType.String;
                case DbTypeKind.Binary:
                    return MySqlDbType.VarBinary;
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Guid:
                    return MySqlDbType.Binary;
                case DbTypeKind.Blob:
                    return MySqlDbType.Blob;
                case DbTypeKind.DateTime:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.DateTimeOffset:
                    return MySqlDbType.DateTime;
                case DbTypeKind.Date:
                    return MySqlDbType.Date;
                case DbTypeKind.Time:
                    return MySqlDbType.Time;
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    return MySqlDbType.JSON;
            }
            return OfClr(clr);
        }

        static MySqlDbType OfClr(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsEnum)
                t = Enum.GetUnderlyingType(t);
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.Boolean: return MySqlDbType.Bool;
                case TypeCode.SByte: return MySqlDbType.Byte;
                case TypeCode.Byte: return MySqlDbType.UByte;
                case TypeCode.Int16: return MySqlDbType.Int16;
                case TypeCode.UInt16: return MySqlDbType.UInt16;
                case TypeCode.Int32: return MySqlDbType.Int32;
                case TypeCode.UInt32: return MySqlDbType.UInt32;
                case TypeCode.Int64: return MySqlDbType.Int64;
                case TypeCode.UInt64: return MySqlDbType.UInt64;
                case TypeCode.Single: return MySqlDbType.Float;
                case TypeCode.Double: return MySqlDbType.Double;
                case TypeCode.Decimal: return MySqlDbType.NewDecimal;
                case TypeCode.DateTime: return MySqlDbType.DateTime;
                case TypeCode.String:
                case TypeCode.Char:
                    return MySqlDbType.VarChar;
            }
            if (t == typeof(Guid) || t == typeof(byte[]) || t == typeof(ReadOnlyMemory<byte>) || t == typeof(Memory<byte>))
                return MySqlDbType.VarBinary;
            if (t == typeof(TimeSpan))
                return MySqlDbType.Int64;
            if (t == typeof(DateOnly))
                return MySqlDbType.Date;
            if (t == typeof(TimeOnly))
                return MySqlDbType.Time;
            if (t == typeof(DateTimeOffset))
                return MySqlDbType.DateTime;
            return MySqlDbType.VarChar;
        }

        static bool IsText(MySqlDbType t) => t == MySqlDbType.VarChar || t == MySqlDbType.String || t == MySqlDbType.VarString || t == MySqlDbType.Text
            || t == MySqlDbType.TinyText || t == MySqlDbType.MediumText || t == MySqlDbType.LongText || t == MySqlDbType.Enum || t == MySqlDbType.Set
            || t == MySqlDbType.JSON;

        /// <summary>
        /// DateTime as stored: UTC (Local is converted, Unspecified is taken as UTC), the connection reads them back as Kind Utc
        /// </summary>
        public static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);

        static readonly Object BoxTrue = true, BoxFalse = false, BoxOne = 1UL, BoxZero = 0UL;

        const int SmallMin = -128;
        const int SmallCount = 1152;

        /// <summary>
        /// Shared boxes of small int / long values (-128 to 1023: counters, flags, enum values, small ids), filled on first use. A box is never
        /// written to, so MySqlParameter.Value can share it; bounded (2 x 1152 boxes at most).
        /// </summary>
        static readonly Object[] SmallInts = new Object[SmallCount], SmallLongs = new Object[SmallCount];

        static Object BoxInt(int v)
        {
            var i = (uint)(v - SmallMin);
            if (i >= SmallCount)
                return v;
            return SmallInts[i] ??= v;
        }

        static Object BoxLong(long v)
        {
            var i = (ulong)(v - SmallMin);
            if (i >= SmallCount)
                return v;
            return SmallLongs[i] ??= v;
        }

        /// <summary>
        /// True when a parameter already holds this value (plain numbers): the boxed value is kept, nothing is allocated
        /// </summary>
        public static bool Holds<T>(Object current, T value) => Info<T>.Reusable && current is T old && EqualityComparer<T>.Default.Equals(old, value);

        /// <summary>
        /// The value of a T that is TV or TV? (known not null), without boxing
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static TV Get<T, TV>(ref T value) where TV : struct => typeof(T) == typeof(TV) ? Unsafe.As<T, TV>(ref value) : Unsafe.As<T, TV?>(ref value).GetValueOrDefault();

        /// <summary>
        /// Writes the new value into the parameter's current box instead of boxing it again (true = done, nothing allocated).
        /// Only for the types whose box (or Guid byte array) ToValue creates fresh for ONE parameter: DateTime (also from DateTimeOffset), decimal,
        /// double, float, Guid as BINARY(16) bytes, the small integers, DateOnly, TimeOnly, TimeSpan (TIME), and int / long / enums whose box is
        /// not one of the shared ones (see BoxInt, Own). Never bool and never values bound as Object or byte[] (that box / array may be the
        /// caller's). The slot type of a cached command never changes (DbParamValues slots are typed),
        /// so a parameter of T always holds a box ToValue&lt;T&gt; made. The connector reads the value only while the command executes (one
        /// operation at a time per session), and nothing else reads the cached command's parameters.
        /// </summary>
        public static bool Overwrite<T>(Object current, T value, MySqlDbType dbType)
        {
            if (current == null || value is null)
                return false;
            if (typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTime?))
            {
                if (current is not DateTime)
                    return false;
                Unsafe.Unbox<DateTime>(current) = Utc(Get<T, DateTime>(ref value));
                return true;
            }
            if (typeof(T) == typeof(DateTimeOffset) || typeof(T) == typeof(DateTimeOffset?))
            {
                if (current is not DateTime)
                    return false;
                Unsafe.Unbox<DateTime>(current) = Get<T, DateTimeOffset>(ref value).UtcDateTime;
                return true;
            }
            if (typeof(T) == typeof(decimal) || typeof(T) == typeof(decimal?))
            {
                if (current is not decimal)
                    return false;
                Unsafe.Unbox<decimal>(current) = Get<T, decimal>(ref value);
                return true;
            }
            if (typeof(T) == typeof(double) || typeof(T) == typeof(double?))
            {
                if (current is not double)
                    return false;
                Unsafe.Unbox<double>(current) = Get<T, double>(ref value);
                return true;
            }
            if (typeof(T) == typeof(float) || typeof(T) == typeof(float?))
            {
                if (current is not float)
                    return false;
                Unsafe.Unbox<float>(current) = Get<T, float>(ref value);
                return true;
            }
            if (typeof(T) == typeof(Guid) || typeof(T) == typeof(Guid?))
            {
                if (current is not byte[] { Length: 16 } b || IsText(dbType))
                    return false;
                Get<T, Guid>(ref value).TryWriteBytes(b, true, out _);
                return true;
            }
            if (typeof(T) == typeof(long) || typeof(T) == typeof(long?))
                return OverwriteLong(current, Get<T, long>(ref value));
            if (typeof(T) == typeof(int) || typeof(T) == typeof(int?))
                return OverwriteInt(current, Get<T, int>(ref value));
            if (typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(TimeSpan?))
            {
                var ts = Get<T, TimeSpan>(ref value);
                return dbType == MySqlDbType.Time ? Put(current, ts) : OverwriteLong(current, ts.Ticks);
            }
            if (typeof(T) == typeof(short) || typeof(T) == typeof(short?))
                return Put(current, Get<T, short>(ref value));
            if (typeof(T) == typeof(byte) || typeof(T) == typeof(byte?))
                return Put(current, Get<T, byte>(ref value));
            if (typeof(T) == typeof(sbyte) || typeof(T) == typeof(sbyte?))
                return Put(current, Get<T, sbyte>(ref value));
            if (typeof(T) == typeof(ushort) || typeof(T) == typeof(ushort?))
                return Put(current, Get<T, ushort>(ref value));
            if (typeof(T) == typeof(uint) || typeof(T) == typeof(uint?))
                return Put(current, Get<T, uint>(ref value));
            if (typeof(T) == typeof(ulong) || typeof(T) == typeof(ulong?))
                return Put(current, Get<T, ulong>(ref value));
            if (typeof(T) == typeof(DateOnly) || typeof(T) == typeof(DateOnly?))
                return Put(current, Get<T, DateOnly>(ref value));
            if (typeof(T) == typeof(TimeOnly) || typeof(T) == typeof(TimeOnly?))
                return Put(current, Get<T, TimeOnly>(ref value));
            if (Info<T>.Enum == typeof(int) && !IsText(dbType))
                return OverwriteInt(current, (int)DbIntegral<T>.ToInt64(ref value));
            if (Info<T>.Enum == typeof(long) && !IsText(dbType))
                return OverwriteLong(current, DbIntegral<T>.ToInt64(ref value));
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool Put<TV>(Object box, TV value) where TV : struct
        {
            if (box is not TV)
                return false;
            Unsafe.Unbox<TV>(box) = value;
            return true;
        }

        /// <summary>
        /// The new value in the parameter's own long box (false = no long, or a shared box)
        /// </summary>
        static bool OverwriteLong(Object current, long value)
        {
            if (current is not long old)
                return false;
            var i = (ulong)(old - SmallMin);
            if (i < SmallCount && ReferenceEquals(SmallLongs[i], current))
                return false;
            Unsafe.Unbox<long>(current) = value;
            return true;
        }

        static bool OverwriteInt(Object current, int value)
        {
            if (current is not int old)
                return false;
            var i = (uint)(old - SmallMin);
            if (i < SmallCount && ReferenceEquals(SmallInts[i], current))
                return false;
            Unsafe.Unbox<int>(current) = value;
            return true;
        }

        /// <summary>
        /// The value to bind for a parameter of this MySqlDbType (size = the column length of text columns: 32 = a CHAR(32) guid).
        /// Null (and a Nullable without value) is DBNull.Value.
        /// </summary>
        public static Object ToValue<T>(T value, MySqlDbType dbType, int size)
        {
            if (value is null)
                return DBNull.Value;
            // Get<T, TV>: the value of T = TV or TV? without the box + unbox a (TV)(Object)value of a Nullable costs
            if (typeof(T) == typeof(Guid) || typeof(T) == typeof(Guid?))
            {
                var g = Get<T, Guid>(ref value);
                if (IsText(dbType))
                    return g.ToString(size == 32 ? "N" : "D");
                return MySqlConverters.GuidToBytes(g);
            }
            if (typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTime?))
                return Utc(Get<T, DateTime>(ref value));
            if (typeof(T) == typeof(DateTimeOffset) || typeof(T) == typeof(DateTimeOffset?))
                return Get<T, DateTimeOffset>(ref value).UtcDateTime;
            if (typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(TimeSpan?))
            {
                var ts = Get<T, TimeSpan>(ref value);
                if (dbType == MySqlDbType.Time)
                    return ts;
                return BoxLong(ts.Ticks);
            }
            if (typeof(T) == typeof(bool) || typeof(T) == typeof(bool?))
            {
                var b = Get<T, bool>(ref value);
                if (dbType == MySqlDbType.Bit)
                    return b ? BoxOne : BoxZero;
                return b ? BoxTrue : BoxFalse;
            }
            if (typeof(T) == typeof(int) || typeof(T) == typeof(int?))
                return BoxInt(Get<T, int>(ref value));
            if (typeof(T) == typeof(long) || typeof(T) == typeof(long?))
                return BoxLong(Get<T, long>(ref value));
            if (typeof(T) == typeof(char) || typeof(T) == typeof(char?))
                return Get<T, char>(ref value).ToString();
            if (typeof(T) == typeof(Object))
                return Boxed(value, dbType, size);
            if (Info<T>.Enum != null)
            {
                if (!IsText(dbType))
                {
                    if (Info<T>.Enum == typeof(int))
                        return BoxInt((int)DbIntegral<T>.ToInt64(ref value));
                    if (Info<T>.Enum == typeof(long))
                        return BoxLong(DbIntegral<T>.ToInt64(ref value));
                }
                else if (!Info<T>.Nullable)
                {
                    var name = Info<T>.Name(value);
                    if (name != null)
                        return name;
                }
                Object o = value;
                if (IsText(dbType))
                    return o.ToString();
                return Convert.ChangeType(o, Info<T>.Enum, System.Globalization.CultureInfo.InvariantCulture);
            }
            return value;
        }

        /// <summary>
        /// A value typed as Object (raw SQL holes of unknown type): the same conversions by its runtime type
        /// </summary>
        static Object Boxed(Object value, MySqlDbType dbType, int size)
        {
            switch (value)
            {
                case Guid g:
                    return ToValue(g, dbType, size);
                case DateTime d:
                    return Utc(d);
                case DateTimeOffset o:
                    return o.UtcDateTime;
                case TimeSpan ts:
                    return ToValue(ts, dbType, size);
                case bool b:
                    return ToValue(b, dbType, size);
                case char c:
                    return c.ToString();
                case Enum e:
                    if (IsText(dbType))
                        return e.ToString();
                    return Convert.ChangeType(e, System.Enum.GetUnderlyingType(e.GetType()), System.Globalization.CultureInfo.InvariantCulture);
            }
            return value;
        }

        /// <summary>
        /// Per type facts computed once (no reflection per parameter)
        /// </summary>
        static class Info<T>
        {
            /// <summary>
            /// T is a Nullable
            /// </summary>
            public static readonly bool Nullable = System.Nullable.GetUnderlyingType(typeof(T)) != null;

            /// <summary>
            /// A parameter of this type keeps its boxed value when the next value is equal (integers: ToValue returns them unchanged; not floating point / decimal, where equal values can differ: -0.0, 1.0m and 1.00m)
            /// </summary>
            public static readonly bool Reusable = typeof(T) == typeof(int) || typeof(T) == typeof(long) || typeof(T) == typeof(short) || typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte)
                || typeof(T) == typeof(ushort) || typeof(T) == typeof(uint) || typeof(T) == typeof(ulong);

            /// <summary>
            /// Enum.GetName&lt;T&gt; of a (non nullable) enum T: the cached name, no boxing (null for values without a name, ex: flag combinations)
            /// </summary>
            public static readonly Func<T, String> Name = NameOf();

            static Func<T, String> NameOf()
            {
                if (!typeof(T).IsEnum)
                    return null;
                var m = typeof(System.Enum).GetMethod(nameof(System.Enum.GetName), 1, [Type.MakeGenericMethodParameter(0)]).MakeGenericMethod(typeof(T));
                return m.CreateDelegate<Func<T, String>>();
            }

            /// <summary>
            /// The underlying integer type of an enum T / T?, else null
            /// </summary>
            public static readonly Type Enum = EnumOf();

            static Type EnumOf()
            {
                var t = System.Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                return t.IsEnum ? System.Enum.GetUnderlyingType(t) : null;
            }
        }
    }
}
