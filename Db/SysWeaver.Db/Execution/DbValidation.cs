using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// The value checks of a write, typed per member type (the type tests are JIT constants: no boxing, no type switch per value).
    /// Everything is checked BEFORE anything is sent (so INSERT IGNORE can never turn an error into a silent truncation):
    /// DateTime not set / before year 1000, NaN / Infinity, NUL characters, too long strings / binaries, NULL into NOT NULL, non ASCII text in
    /// an Ascii column, a decimal / double too large for its column (a decimal is ROUNDED to the scale of the column, that is no error).
    /// </summary>
    internal static class DbValueChecks<TV>
    {
        /// <summary>
        /// Only NULL is checked (a codec member: the value is stored in another form, the codec checks its length)
        /// </summary>
        public static void CheckNullOnly(TV value, DbColumnDef c, Type rowType)
        {
            if (value is null)
                CheckNull(c, rowType);
        }

        static readonly bool IsRef = !typeof(TV).IsValueType;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Check(TV value, DbColumnDef c, Type rowType, bool logValues)
        {
            if (typeof(TV) == typeof(DateTime))
            {
                CheckDate(Unsafe.As<TV, DateTime>(ref value), c, rowType, logValues);
                return;
            }
            if (typeof(TV) == typeof(DateTime?))
            {
                var d = Unsafe.As<TV, DateTime?>(ref value);
                if (d.HasValue)
                    CheckDate(d.Value, c, rowType, logValues);
                else
                    CheckNull(c, rowType);
                return;
            }
            if (typeof(TV) == typeof(decimal))
            {
                CheckDecimal(Unsafe.As<TV, decimal>(ref value), c, rowType, logValues);
                return;
            }
            if (typeof(TV) == typeof(decimal?))
            {
                var d = Unsafe.As<TV, decimal?>(ref value);
                if (d.HasValue)
                    CheckDecimal(d.Value, c, rowType, logValues);
                else
                    CheckNull(c, rowType);
                return;
            }
            if (typeof(TV) == typeof(double))
            {
                var d = Unsafe.As<TV, double>(ref value);
                if (!Double.IsFinite(d))
                    DbValidation.Fail(DbValidationRule.NotANumber, c, rowType, logValues, value, "NaN / Infinity can't be written");
                CheckSingle(d, c, rowType, logValues);
                return;
            }
            if (typeof(TV) == typeof(float))
            {
                if (!Single.IsFinite(Unsafe.As<TV, float>(ref value)))
                    DbValidation.Fail(DbValidationRule.NotANumber, c, rowType, logValues, value, "NaN / Infinity can't be written");
                return;
            }
            if (typeof(TV) == typeof(double?))
            {
                var d = Unsafe.As<TV, double?>(ref value);
                if (d.HasValue && !Double.IsFinite(d.Value))
                    DbValidation.Fail(DbValidationRule.NotANumber, c, rowType, logValues, value, "NaN / Infinity can't be written");
                if (d.HasValue)
                    CheckSingle(d.Value, c, rowType, logValues);
                else
                    CheckNull(c, rowType);
                return;
            }
            if (typeof(TV) == typeof(float?))
            {
                var d = Unsafe.As<TV, float?>(ref value);
                if (d.HasValue && !Single.IsFinite(d.Value))
                    DbValidation.Fail(DbValidationRule.NotANumber, c, rowType, logValues, value, "NaN / Infinity can't be written");
                if (!d.HasValue)
                    CheckNull(c, rowType);
                return;
            }
            if (typeof(TV) == typeof(String))
            {
                CheckString(Unsafe.As<TV, String>(ref value), c, rowType, logValues);
                return;
            }
            if (typeof(TV) == typeof(byte[]))
            {
                CheckBytes(Unsafe.As<TV, byte[]>(ref value), c, rowType, logValues);
                return;
            }
            if (IsRef || Nullable.GetUnderlyingType(typeof(TV)) != null)
            {
                if (value is null)
                    CheckNull(c, rowType);
                return;
            }
            if (typeof(TV) == typeof(long) || typeof(TV) == typeof(int))
                CheckRange(typeof(TV) == typeof(long) ? Unsafe.As<TV, long>(ref value) : Unsafe.As<TV, int>(ref value), c, rowType, logValues);
        }

        static void CheckNull(DbColumnDef c, Type rowType)
        {
            if (!c.Nullable && !c.Identity && c.Default == null)
                DbValidation.Fail(DbValidationRule.NullNotAllowed, c, rowType, true, "NULL", "NULL can't be written into a NOT NULL column");
        }

        static void CheckDate(DateTime d, DbColumnDef c, Type rowType, bool logValues)
        {
            // [DbRoundtrip]: every DateTime is a value (default and years before 1000 too: ticks / datetime2(7))
            if (c.Roundtrip)
                return;
            if (d == default)
                DbValidation.Fail(DbValidationRule.NotSet, c, rowType, logValues, d, "DateTime not set (use DateTime? for \"no value\")");
            if (d.Year < 1000)
                DbValidation.Fail(DbValidationRule.OutOfRange, c, rowType, logValues, d, "DateTime before 1000-01-01 can't be written (the portable range is 1000-01-01 .. 9999-12-31)");
        }

        /// <summary>
        /// The number of code points (a surrogate pair counts once; a lone surrogate counts as one)
        /// </summary>
        internal static int CodePoints(String s)
        {
            var n = s.Length;
            for (var i = 1; i < s.Length; ++i)
                if (Char.IsLowSurrogate(s[i]) && Char.IsHighSurrogate(s[i - 1]))
                    --n;
            return n;
        }

        static void CheckString(String s, DbColumnDef c, Type rowType, bool logValues)
        {
            if (s == null)
            {
                CheckNull(c, rowType);
                return;
            }
            if (s.Contains('\0'))
                DbValidation.Fail(DbValidationRule.NulCharacter, c, rowType, logValues, s, "a NUL character can't be written");
            var t = c.Type;
            // a raw JSON document: well formed, an object / array, no U+0000 (one rule on every server, _docs/09_Json.md)
            if (t.Kind == DbTypeKind.Json && DbJson.Check(s) is { } problem)
                DbValidation.Fail(DbValidationRule.Json, c, rowType, logValues, s, problem);
            // lengths are CODE POINTS on every provider (MySql / PostgreSql count them; SQL Server declares nvarchar wide enough for the
            // surrogate pairs): only a value with more UTF-16 units than the limit can be too long, then its code points are counted
            if ((t.Kind == DbTypeKind.String || t.Kind == DbTypeKind.FixedString || t.Kind == DbTypeKind.Text) && t.Length > 0 && t.Length != int.MaxValue && s.Length > t.Length
                && CodePoints(s) is var n && n > t.Length)
                DbValidation.Fail(DbValidationRule.TooLong, c, rowType, logValues, s, String.Concat("the value has ", n.ToString(CultureInfo.InvariantCulture), " characters, the column allows ", t.Length.ToString(CultureInfo.InvariantCulture)));
            if ((t.Text & DbTextOptions.Ascii) != 0)
                foreach (var ch in s)
                    if (ch > 127)
                    {
                        DbValidation.Fail(DbValidationRule.Charset, c, rowType, logValues, s, "a non ASCII character can't be written into an ASCII column");
                        break;
                    }
            // a column without full Unicode (adopted utf8mb3 / latin1): a 4 byte character (surrogate pair: emoji ...) can't be stored
            if (!t.Unicode && (t.Kind == DbTypeKind.String || t.Kind == DbTypeKind.FixedString || t.Kind == DbTypeKind.Text))
                foreach (var ch in s)
                    if (Char.IsSurrogate(ch))
                    {
                        DbValidation.Fail(DbValidationRule.Charset, c, rowType, logValues, s, "a 4 byte character (emoji, supplementary plane) can't be written into a column without full Unicode (utf8mb3 / latin1)");
                        break;
                    }
        }

        static void CheckBytes(byte[] b, DbColumnDef c, Type rowType, bool logValues)
        {
            if (b == null)
            {
                CheckNull(c, rowType);
                return;
            }
            var t = c.Type;
            if (t.Kind == DbTypeKind.FixedBinary && t.Length > 0 && b.Length != t.Length)
                DbValidation.Fail(DbValidationRule.TooLong, c, rowType, logValues, b, String.Concat("the value has ", b.Length.ToString(CultureInfo.InvariantCulture), " bytes, the column holds exactly ", t.Length.ToString(CultureInfo.InvariantCulture)));
            if ((t.Kind == DbTypeKind.Binary || t.Kind == DbTypeKind.Blob) && t.Length > 0 && t.Length != int.MaxValue && b.Length > t.Length)
                DbValidation.Fail(DbValidationRule.TooLong, c, rowType, logValues, b, String.Concat("the value has ", b.Length.ToString(CultureInfo.InvariantCulture), " bytes, the column allows ", t.Length.ToString(CultureInfo.InvariantCulture)));
        }

        /// <summary>
        /// A double in a 4 byte column (adopted, [DbType(Float32)]): PostgreSql would store Infinity
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void CheckSingle(double d, DbColumnDef c, Type rowType, bool logValues)
        {
            if (c.Type.Kind == DbTypeKind.Float32 && !Single.IsFinite((float)d))
                DbValidation.Fail(DbValidationRule.OutOfRange, c, rowType, logValues, d, "the value is outside the range of the 4 byte float column");
        }

        /// <summary>
        /// The magnitude of a decimal (one comparison for every value that clearly fits), the decimals are rounded by the server
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void CheckDecimal(decimal d, DbColumnDef c, Type rowType, bool logValues)
        {
            var t = c.Type;
            if (t.Kind != DbTypeKind.Decimal || t.Precision == 0)
                return;
            var digits = t.Precision - t.Scale;
            var safe = DbValidation.SafeDecimal;
            if ((uint)digits >= (uint)safe.Length)
                return;
            var max = safe[digits];
            if (d > max || d < -max)
                CheckDecimalSlow(d, digits, c, rowType, logValues);
        }

        static void CheckDecimalSlow(decimal d, int digits, DbColumnDef c, Type rowType, bool logValues)
        {
            // a converter stores another value
            if (c.Member?.Converter != null)
                return;
            // the server rounds first: 9.99996 doesn't fit a DECIMAL(5, 4)
            if (Math.Round(Math.Abs(d), Math.Min((int)c.Type.Scale, 28), MidpointRounding.AwayFromZero) < DbValidation.SafeDecimal[digits] + 1m)
                return;
            DbValidation.Fail(DbValidationRule.OutOfRange, c, rowType, logValues, d, String.Concat("the value doesn't fit the column DECIMAL(", c.Type.Precision.ToString(CultureInfo.InvariantCulture), ", ",
                c.Type.Scale.ToString(CultureInfo.InvariantCulture), "): at most ", digits.ToString(CultureInfo.InvariantCulture), " digits before the decimal point"));
        }

        static void CheckRange(long v, DbColumnDef c, Type rowType, bool logValues)
        {
            long min, max;
            switch (c.Type.Kind)
            {
                case DbTypeKind.Int8:
                    min = SByte.MinValue;
                    max = SByte.MaxValue;
                    break;
                case DbTypeKind.UInt8:
                    min = 0;
                    max = Byte.MaxValue;
                    break;
                case DbTypeKind.Int16:
                    min = Int16.MinValue;
                    max = Int16.MaxValue;
                    break;
                case DbTypeKind.UInt16:
                    min = 0;
                    max = UInt16.MaxValue;
                    break;
                case DbTypeKind.Int32:
                    min = Int32.MinValue;
                    max = Int32.MaxValue;
                    break;
                case DbTypeKind.UInt32:
                    min = 0;
                    max = UInt32.MaxValue;
                    break;
                default:
                    return;
            }
            if (v < min || v > max)
                DbValidation.Fail(DbValidationRule.OutOfRange, c, rowType, logValues, v, String.Concat("the value is outside the range of the ", c.Type.Kind.ToString(), " column"));
        }
    }

    /// <summary>
    /// Builds the validation exceptions (value text masked per DbParams.LogValues / sensitive columns)
    /// </summary>
    internal static class DbValidation
    {
        /// <summary>
        /// 10^n - 1 for n = 0 .. 28: every decimal up to it has at most n digits before the decimal point after rounding
        /// </summary>
        internal static readonly decimal[] SafeDecimal = MakeSafeDecimal();

        static decimal[] MakeSafeDecimal()
        {
            var a = new decimal[29];
            var p = 1m;
            for (var i = 0; i < a.Length; ++i)
            {
                a[i] = p - 1m;
                if (i < a.Length - 1)
                    p *= 10m;
            }
            return a;
        }

        public static void Fail<TV>(DbValidationRule rule, DbColumnDef c, Type rowType, bool logValues, TV value, String reason)
        {
            var member = c.Member?.Name ?? c.Name;
            var text = c.Sensitive ? "***" : !logValues ? "?" : DbValueText.Text(value);
            if (text.Length > 200)
                text = String.Concat(text.Substring(0, 100), "...[", text.Length.ToString(CultureInfo.InvariantCulture), " chars]...", text.Substring(text.Length - 100));
            throw new DbValidationException(String.Concat(rowType?.Name, rowType == null ? "" : ".", member, ": ", reason, " (value ", text, ")"), rule, member, text);
        }
    }
}
