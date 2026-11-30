using System;
using System.Collections.Concurrent;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// The converters of the SQLite provider: the core's (ticks, char codes, TimeSpan) and the ones for text columns (adopted tables, a native
    /// enum): a Guid in a text column as its 36 ("D") or 32 ("N", a 32 character column) character text, an enum in a text column as its name.
    /// Everything else is bound and read by storage class (SqliteValues, SqliteDbReader).
    /// </summary>
    internal static class SqliteConverters
    {
        static bool IsText(DbTypeKind k) => k is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Enum;

        public static IDbValueConverter Get(Type clrType, in DbColumnType type)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(Guid) && IsText(type.Kind))
                return type.Length == 32 ? GuidText.Compact : GuidText.Dashed;
            if (t == typeof(Guid) && type.Kind is DbTypeKind.Binary or DbTypeKind.FixedBinary or DbTypeKind.Blob)
                return GuidBytes.Instance;
            if (t.IsEnum && IsText(type.Kind))
                return EnumNames.GetOrAdd(t, static e => (IDbValueConverter)typeof(DbConverters).GetMethod(nameof(DbConverters.EnumAsString))!.MakeGenericMethod(e).Invoke(null, null));
            return DbConverters.Builtin(clrType, type, false);
        }

        static readonly ConcurrentDictionary<Type, IDbValueConverter> EnumNames = new();

        /// <summary>
        /// A Guid in a binary column (adopted): the 16 bytes in big endian order, another length is a Conversion error
        /// </summary>
        sealed class GuidBytes : DbValueConverter<Guid, byte[]>
        {
            public static readonly GuidBytes Instance = new();

            public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.FixedBinary, 16);
            public override byte[] ToProvider(Guid value) => value.ToByteArray(true);
            public override Guid FromProvider(byte[] value)
            {
                if (value == null || value.Length != 16)
                    throw new DbValidationException(String.Concat("A Guid column holds ", value?.Length.ToString() ?? "no", " bytes, 16 are needed"), DbValidationRule.Conversion, null, null);
                return new Guid(value, true);
            }
        }

        /// <summary>
        /// A Guid in a text column ("D": lower case with dashes, "N": 32 hex digits)
        /// </summary>
        sealed class GuidText : DbValueConverter<Guid, String>
        {
            public static readonly GuidText Dashed = new("D", 36);
            public static readonly GuidText Compact = new("N", 32);

            GuidText(String format, int length)
            {
                Format = format;
                Length = length;
            }

            readonly String Format;
            readonly int Length;

            public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.FixedString, Length);
            public override String ToProvider(Guid value) => value.ToString(Format);
            public override Guid FromProvider(String value)
            {
                if (Guid.TryParse(value, out var g))
                    return g;
                throw new DbValidationException(String.Concat("The text \"", value, "\" is no Guid"), DbValidationRule.Conversion, null, value);
            }

#if DEBUG
            public override String ToString() => String.Concat("Guid <-> ", Format, " text");
#endif//DEBUG
        }
    }
}
