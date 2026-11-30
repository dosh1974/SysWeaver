using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// Values Npgsql can't write as they are: sbyte, unsigned integers, enums, TimeSpan (ticks) and DateTimeOffset (the UTC instant) (and T[] / List&lt;T&gt; of them, the unnest / = ANY lists).
    /// They are converted to the CLR type of the parameter's NpgsqlDbType (smallint short, integer int, bigint long, numeric decimal, text the
    /// enum NAME / the number's invariant text). Everything else is written typed by NpgsqlParameter&lt;T&gt; (no boxing).
    /// </summary>
    internal static class PostgreSqlWrite
    {
        /// <summary>
        /// NpgsqlParameter.SourceColumn marker of a Guid written to a CHAR(32) column (the "N" format)
        /// </summary>
        public const String GuidCompact = "guid:N";

        /// <summary>
        /// True if values of this CLR type need a conversion (nullable / list element types unwrapped)
        /// </summary>
        public static bool Needs(Type t)
        {
            var e = PostgreSqlTypes.ListElement(t);
            if (e != null)
                t = e;
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsEnum || t == typeof(TimeSpan) || t == typeof(DateTimeOffset))
                return true;
            var c = Type.GetTypeCode(t);
            return c == TypeCode.SByte || c == TypeCode.UInt16 || c == TypeCode.UInt32 || c == TypeCode.UInt64;
        }

        /// <summary>
        /// True if a value of a type Npgsql writes natively still needs a conversion for the column type of the parameter (an ADOPTED column
        /// of another type, what MySqlValues.ToValue does for MySql): Guid in text / bytea, DateOnly in timestamp(tz), DateTime in date,
        /// bool in an integer column. Called when a parameter is created (not per value).
        /// </summary>
        public static bool Mismatch(Type t, NpgsqlDbType db)
        {
            var e = PostgreSqlTypes.ListElement(t);
            if (e != null)
                t = e;
            t = Nullable.GetUnderlyingType(t) ?? t;
            db &= ~NpgsqlDbType.Array;
            if (t == typeof(Guid))
                return db != NpgsqlDbType.Uuid;
            if (t == typeof(DateOnly))
                return db == NpgsqlDbType.Timestamp || db == NpgsqlDbType.TimestampTz;
            if (t == typeof(DateTime))
                return db == NpgsqlDbType.Date;
            if (t == typeof(bool))
                return db == NpgsqlDbType.Smallint || db == NpgsqlDbType.Integer || db == NpgsqlDbType.Bigint;
            return false;
        }

        /// <summary>
        /// The value to write for the parameter type (null = DBNull)
        /// </summary>
        public static Object Value<T>(T value, NpgsqlDbType? db, bool compactGuid = false, Object had = null)
        {
            if (value is null)
                return DBNull.Value;
            if (db != null && (db.Value & NpgsqlDbType.Array) != 0)
                return List(value, db.Value & ~NpgsqlDbType.Array, compactGuid, had);
            if (value is IList l && PostgreSqlTypes.ListElement(typeof(T)) != null)
                return List(l, null, compactGuid);
            return Scalar(value, db, compactGuid);
        }

        /// <summary>
        /// NpgsqlParameter.SourceColumn marker of a DateTime written to a timestamp (without time zone) column
        /// </summary>
        public const String NoZone = "timestamp";

        /// <summary>
        /// A typed parameter for a converted value (integers and enums as short / int / long, TimeSpan as ticks, DateTimeOffset as the UTC
        /// instant: no boxing per value), null = the boxed form
        /// </summary>
        public static NpgsqlParameter Typed<T>(NpgsqlDbType? db)
        {
            var n = Nullable.GetUnderlyingType(typeof(T)) != null;
            if (DbIntegral<T>.Is)
            {
                switch (db ?? (DbIntegral<T>.IsUInt64 ? null : Natural(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T))))
                {
                    case NpgsqlDbType.Smallint:
                        return n ? new NpgsqlParameter<short?>() : new NpgsqlParameter<short>();
                    case NpgsqlDbType.Integer:
                        return n ? new NpgsqlParameter<int?>() : new NpgsqlParameter<int>();
                    case NpgsqlDbType.Bigint:
                        return n ? new NpgsqlParameter<long?>() : new NpgsqlParameter<long>();
                }
                return null;
            }
            if ((typeof(T) == typeof(TimeSpan) || typeof(T) == typeof(TimeSpan?)) && db is null or NpgsqlDbType.Bigint)
                return n ? new NpgsqlParameter<long?>() : new NpgsqlParameter<long>();
            if ((typeof(T) == typeof(DateTimeOffset) || typeof(T) == typeof(DateTimeOffset?)) && db is null or NpgsqlDbType.TimestampTz or NpgsqlDbType.Timestamp)
                return n ? new NpgsqlParameter<DateTime?>() : new NpgsqlParameter<DateTime>();
            return null;
        }

        /// <summary>
        /// Set the value of a parameter made by <see cref="Typed{T}"/> (false = it isn't one)
        /// </summary>
        public static bool SetTyped<T>(System.Data.Common.DbParameter target, T value)
        {
            if (DbIntegral<T>.Is)
            {
                switch (target)
                {
                    case NpgsqlParameter<int> p:
                        p.TypedValue = checked((int)DbIntegral<T>.ToInt64(ref value));
                        return true;
                    case NpgsqlParameter<long> p:
                        p.TypedValue = DbIntegral<T>.ToInt64(ref value);
                        return true;
                    case NpgsqlParameter<short> p:
                        p.TypedValue = checked((short)DbIntegral<T>.ToInt64(ref value));
                        return true;
                    case NpgsqlParameter<int?> p:
                        p.TypedValue = value is null ? null : checked((int)DbIntegral<T>.ToInt64(ref value));
                        return true;
                    case NpgsqlParameter<long?> p:
                        p.TypedValue = value is null ? null : DbIntegral<T>.ToInt64(ref value);
                        return true;
                    case NpgsqlParameter<short?> p:
                        p.TypedValue = value is null ? null : checked((short)DbIntegral<T>.ToInt64(ref value));
                        return true;
                }
                return false;
            }
            if (typeof(T) == typeof(TimeSpan) && target is NpgsqlParameter<long> tl)
            {
                tl.TypedValue = Unsafe.As<T, TimeSpan>(ref value).Ticks;
                return true;
            }
            if (typeof(T) == typeof(TimeSpan?) && target is NpgsqlParameter<long?> tn)
            {
                tn.TypedValue = Unsafe.As<T, TimeSpan?>(ref value)?.Ticks;
                return true;
            }
            if (typeof(T) == typeof(DateTimeOffset) && target is NpgsqlParameter<DateTime> ol)
            {
                ol.TypedValue = Instant(Unsafe.As<T, DateTimeOffset>(ref value), ol);
                return true;
            }
            if (typeof(T) == typeof(DateTimeOffset?) && target is NpgsqlParameter<DateTime?> on)
            {
                var o = Unsafe.As<T, DateTimeOffset?>(ref value);
                on.TypedValue = o.HasValue ? Instant(o.Value, on) : null;
                return true;
            }
            return false;
        }

        static DateTime Instant(DateTimeOffset o, NpgsqlParameter p)
            => p.SourceColumn == NoZone ? DateTime.SpecifyKind(o.UtcDateTime, DateTimeKind.Unspecified) : o.UtcDateTime;

        /// <summary>
        /// Lists of integers, enums and TimeSpans as an array of the column's CLR type, element by element without boxing
        /// </summary>
        abstract class Elements
        {
            /// <summary>
            /// The array (null = not a conversion of this kind). had: the previous array of the parameter, reused when it has the right type and length
            /// </summary>
            public abstract Array Convert(Object list, NpgsqlDbType element, Object had);

            static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Elements> Cache = new();

            /// <summary>
            /// The conversion of an element type (null = none)
            /// </summary>
            public static Elements Of(Type e) => Cache.GetOrAdd(e, static t =>
            {
                var u = Nullable.GetUnderlyingType(t) ?? t;
                return u.IsEnum || u == typeof(TimeSpan) || Type.GetTypeCode(u) is TypeCode.SByte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64
                    ? (Elements)Activator.CreateInstance(typeof(Elements<>).MakeGenericType(t)) : null;
            });
        }

        sealed class Elements<TE> : Elements
        {
            static readonly bool IsNullable = Nullable.GetUnderlyingType(typeof(TE)) != null;

            static long Of(ref TE v)
            {
                if (typeof(TE) == typeof(TimeSpan))
                    return Unsafe.As<TE, TimeSpan>(ref v).Ticks;
                if (typeof(TE) == typeof(TimeSpan?))
                    return Unsafe.As<TE, TimeSpan?>(ref v).GetValueOrDefault().Ticks;
                return DbIntegral<TE>.ToInt64(ref v);
            }

            static TV[] Rent<TV>(Object had, int n) => had is TV[] a && a.GetType() == typeof(TV[]) && a.Length == n ? a : new TV[n];

            public override Array Convert(Object list, NpgsqlDbType element, Object had)
            {
                ReadOnlySpan<TE> s = list is TE[] arr ? arr : list is List<TE> l ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l) : default;
                if (s.IsEmpty)
                    return null;
                switch (element)
                {
                    case NpgsqlDbType.Integer:
                        if (IsNullable)
                        {
                            var a = Rent<int?>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = v is null ? null : checked((int)Of(ref v));
                            }
                            return a;
                        }
                        else
                        {
                            var a = Rent<int>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = checked((int)Of(ref v));
                            }
                            return a;
                        }
                    case NpgsqlDbType.Bigint:
                        if (IsNullable)
                        {
                            var a = Rent<long?>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = v is null ? null : Of(ref v);
                            }
                            return a;
                        }
                        else
                        {
                            var a = Rent<long>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = Of(ref v);
                            }
                            return a;
                        }
                    case NpgsqlDbType.Smallint:
                        if (IsNullable)
                        {
                            var a = Rent<short?>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = v is null ? null : checked((short)Of(ref v));
                            }
                            return a;
                        }
                        else
                        {
                            var a = Rent<short>(had, s.Length);
                            for (var i = 0; i < a.Length; ++i)
                            {
                                var v = s[i];
                                a[i] = checked((short)Of(ref v));
                            }
                            return a;
                        }
                }
                return null;
            }
        }

        /// <summary>
        /// A list value as an array of the element type (the typed conversion where there is one, else element by element boxed). had: the
        /// parameter's previous value
        /// </summary>
        static Object List(Object value, NpgsqlDbType? element, bool compactGuid, Object had = null)
        {
            if (element != null)
            {
                var fast = Elements.Of(PostgreSqlTypes.ListElement(value.GetType()))?.Convert(value, element.Value, had);
                if (fast != null)
                    return fast;
            }
            return ListBoxed(value, element, compactGuid);
        }

        static Object ListBoxed(Object value, NpgsqlDbType? element, bool compactGuid)
        {
            var src = (IList)value;
            var et = PostgreSqlTypes.ListElement(value.GetType());
            var nullable = Nullable.GetUnderlyingType(et) != null || !et.IsValueType;
            var target = ClrOf(element) ?? ClrOf(Natural(Nullable.GetUnderlyingType(et) ?? et)) ?? typeof(Object);
            if (nullable && target.IsValueType)
                target = typeof(Nullable<>).MakeGenericType(target);
            var a = Array.CreateInstance(target, src.Count);
            for (var i = 0; i < a.Length; ++i)
            {
                var v = src[i];
                a.SetValue(v == null ? null : Scalar(v, element, compactGuid), i);
            }
            return a;
        }

        static Object Scalar(Object v, NpgsqlDbType? db, bool compactGuid)
        {
            // TimeSpan: ticks (BIGINT on every provider), an interval column (adopted) takes it as is
            if (v is TimeSpan ts)
                return db == NpgsqlDbType.Interval ? ts : ts.Ticks;
            // DateTimeOffset: the UTC instant (timestamptz takes Kind Utc only, timestamp the plain value)
            if (v is DateTimeOffset dto)
                return db == NpgsqlDbType.Timestamp ? DateTime.SpecifyKind(dto.UtcDateTime, DateTimeKind.Unspecified) : dto.UtcDateTime;
            // Adopted columns of another type (see Mismatch)
            if (v is Guid g)
                return db == NpgsqlDbType.Bytea ? g.ToByteArray(true) : g.ToString(compactGuid ? "N" : "D");
            if (v is DateOnly d)
                return d.ToDateTime(TimeOnly.MinValue, db == NpgsqlDbType.Timestamp ? DateTimeKind.Unspecified : DateTimeKind.Utc);
            if (v is DateTime dt && db == NpgsqlDbType.Date)
                return DateOnly.FromDateTime(dt);
            if (v is bool b && db != NpgsqlDbType.Boolean)
                v = b ? 1 : 0;
            var t = db ?? Natural(v.GetType());
            switch (t)
            {
                case NpgsqlDbType.Text:
                case NpgsqlDbType.Varchar:
                case NpgsqlDbType.Char:
                    return v is Enum ? v.ToString() : Convert.ToString(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Smallint:
                    return Convert.ToInt16(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Integer:
                    return Convert.ToInt32(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Bigint:
                    return Convert.ToInt64(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Numeric:
                    return Convert.ToDecimal(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Real:
                    return Convert.ToSingle(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Double:
                    return Convert.ToDouble(v, CultureInfo.InvariantCulture);
                case NpgsqlDbType.Boolean:
                    return Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0;
            }
            return v;
        }

        /// <summary>
        /// The type a value of this CLR type is sent as without a column type (the smallest signed type holding every value)
        /// </summary>
        static NpgsqlDbType? Natural(Type t)
        {
            if (t == typeof(TimeSpan))
                return NpgsqlDbType.Bigint;
            if (t == typeof(DateTimeOffset))
                return NpgsqlDbType.TimestampTz;
            if (t.IsEnum)
                t = Enum.GetUnderlyingType(t);
            switch (Type.GetTypeCode(t))
            {
                case TypeCode.SByte:
                case TypeCode.Byte:
                case TypeCode.Int16:
                    return NpgsqlDbType.Smallint;
                case TypeCode.UInt16:
                case TypeCode.Int32:
                    return NpgsqlDbType.Integer;
                case TypeCode.UInt32:
                case TypeCode.Int64:
                    return NpgsqlDbType.Bigint;
                case TypeCode.UInt64:
                    return NpgsqlDbType.Numeric;
            }
            return null;
        }

        static Type ClrOf(NpgsqlDbType? t) => t switch
        {
            NpgsqlDbType.Text or NpgsqlDbType.Varchar or NpgsqlDbType.Char => typeof(String),
            NpgsqlDbType.Smallint => typeof(short),
            NpgsqlDbType.Integer => typeof(int),
            NpgsqlDbType.Bigint => typeof(long),
            NpgsqlDbType.Numeric => typeof(decimal),
            NpgsqlDbType.Real => typeof(float),
            NpgsqlDbType.Double => typeof(double),
            NpgsqlDbType.Boolean => typeof(bool),
            NpgsqlDbType.TimestampTz or NpgsqlDbType.Timestamp => typeof(DateTime),
            NpgsqlDbType.Interval => typeof(TimeSpan),
            _ => null,
        };
    }

    /// <summary>
    /// A parameter of a converted value that has no typed form: remembers its type (the NpgsqlDbType getter of Npgsql makes strings per call)
    /// </summary>
    internal sealed class PostgreSqlBoxedParameter(NpgsqlDbType? type) : NpgsqlParameter
    {
        public readonly NpgsqlDbType? Type = type;
    }

    /// <summary>
    /// Per CLR type: does Npgsql need a converted value (a constant after tier 1, the common types take the typed path)
    /// </summary>
    internal static class PostgreSqlWrite<T>
    {
        public static readonly bool Converted = PostgreSqlWrite.Needs(typeof(T));
    }
}
