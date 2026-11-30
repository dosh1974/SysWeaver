using System;
using System.Collections.Concurrent;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// The value converters the MySql dialect hands out for ADOPTED column types (MySqlDialect.GetConverter), so one row type works on old and new
    /// tables at the same time:
    /// - Guid &lt;-&gt; BINARY(16): RFC 4122 big endian bytes (the bytes of UUID_TO_BIN(x, 0) and of PostgreSql uuid), the type of new columns
    /// - Guid &lt;-&gt; CHAR(36) ("D" text) / CHAR(32) ("N" text): legacy columns, adopted as they are
    /// - bool &lt;-&gt; BIT(1) (the connector reads BIT as UInt64); TINYINT(1) needs none (read as bool, any non zero value is true)
    /// - enum &lt;-&gt; VARCHAR / CHAR / TEXT / ENUM(...): the NAME (MySql ENUM labels are the C# names; an unknown label throws on read)
    /// - TimeSpan &lt;-&gt; BIGINT ticks: the core's DbTicksConverter (DbConverters.Builtin)
    /// DateTime needs no converter: the connection runs with DateTimeKind=Utc (reads are Kind Utc) and the provider normalizes writes (Local is
    /// converted with ToUniversalTime, Unspecified is taken as UTC) when binding the parameter.
    /// Every converter is a stateless, thread safe singleton (the enum ones one per enum type).
    /// </summary>
    internal static class MySqlConverters
    {
        /// <summary>
        /// The converter for a member type stored in an (adopted) column type, null if the connector handles it natively
        /// </summary>
        /// <param name="clrType">The member type (nullable value types are unwrapped)</param>
        /// <param name="type">The actual column type (adopted) or the declared one</param>
        /// <returns>A converter or null</returns>
        public static IDbValueConverter Get(Type clrType, in DbColumnType type)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(Guid))
            {
                switch (type.Kind)
                {
                    case DbTypeKind.Default:
                    case DbTypeKind.Guid:
                    case DbTypeKind.FixedBinary:
                    case DbTypeKind.Binary:
                        return MySqlGuidBinaryConverter.Instance;
                    case DbTypeKind.FixedString:
                    case DbTypeKind.String:
                        return type.Length == 32 ? MySqlGuidTextConverter.Compact : MySqlGuidTextConverter.Dashed;
                }
                return null;
            }
            if (t == typeof(bool))
                return IsBit(type) ? MySqlBitBoolConverter.Instance : null;
            if (t.IsEnum)
            {
                switch (type.Kind)
                {
                    case DbTypeKind.String:
                    case DbTypeKind.FixedString:
                    case DbTypeKind.Text:
                    case DbTypeKind.Enum:
                        return EnumNames.GetOrAdd(t, static e => (IDbValueConverter)Activator.CreateInstance(typeof(MySqlEnumNameConverter<>).MakeGenericType(e)));
                }
                return null;
            }
            return DbConverters.Builtin(clrType, type, false);
        }

        static readonly ConcurrentDictionary<Type, IDbValueConverter> EnumNames = new();

        /// <summary>
        /// True for a BIT(n) column (the schema reader reports BIT(1) as Bool with Custom = "bit(1)", wider ones as Custom "bit(n)")
        /// </summary>
        public static bool IsBit(in DbColumnType type) => type.Custom != null && type.Custom.StartsWith("bit", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Guid to BINARY(16) bytes: RFC 4122 big endian (Guid.CreateVersion7() keys are time ordered in the clustered index)
        /// </summary>
        public static byte[] GuidToBytes(Guid g)
        {
            var b = new byte[16];
            g.TryWriteBytes(b, true, out _);
            return b;
        }

        /// <summary>
        /// BINARY(16) bytes to a Guid (RFC 4122 big endian), throws for any other length
        /// </summary>
        public static Guid BytesToGuid(ReadOnlySpan<byte> b)
        {
            if (b.Length != 16)
                throw new DbValidationException(String.Concat("A BINARY(16) guid must have 16 bytes, got ", b.Length.ToString()), DbValidationRule.Conversion, null, null);
            return new Guid(b, true);
        }
    }

    /// <summary>
    /// Guid &lt;-&gt; BINARY(16), RFC 4122 big endian byte order (UUID_TO_BIN(x, 0), PostgreSql uuid)
    /// </summary>
    internal sealed class MySqlGuidBinaryConverter : DbValueConverter<Guid, byte[]>, IDbDirectRead
    {
        public static readonly MySqlGuidBinaryConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Guid);
        public override byte[] ToProvider(Guid value) => MySqlConverters.GuidToBytes(value);
        public override Guid FromProvider(byte[] value) => MySqlConverters.BytesToGuid(value);

        /// <summary>
        /// The per thread buffer of ReadDirect
        /// </summary>
        [ThreadStatic]
        static byte[] Buffer;

        /// <summary>
        /// The guid of a non NULL BINARY(16) column without a byte[16] per row: MySqlDataReader.GetBytes copies the 16 bytes from the row buffer
        /// (any other length / reader: FromProvider of the byte[], which throws for a wrong length as before)
        /// </summary>
        public Guid ReadDirect(System.Data.Common.DbDataReader r, int ordinal)
        {
            if (r is MySqlConnector.MySqlDataReader && r.GetBytes(ordinal, 0, null, 0, 0) == 16)
            {
                var b = Buffer ??= new byte[16];
                if (r.GetBytes(ordinal, 0, b, 0, 16) == 16)
                    return new Guid(b, true);
            }
            return FromProvider(r.GetFieldValue<byte[]>(ordinal));
        }
#if DEBUG
        public override String ToString() => "Guid <-> BINARY(16) big endian";
#endif//DEBUG
    }

    /// <summary>
    /// Guid &lt;-&gt; CHAR(36) ("D": with dashes) or CHAR(32) ("N": hex only), lower case on write, any case on read
    /// </summary>
    internal sealed class MySqlGuidTextConverter : DbValueConverter<Guid, String>, IDbDirectRead
    {
        public static readonly MySqlGuidTextConverter Dashed = new("D", 36);
        public static readonly MySqlGuidTextConverter Compact = new("N", 32);

        MySqlGuidTextConverter(String format, int length)
        {
            Format = format;
            Length = length;
        }

        readonly String Format;
        readonly int Length;

        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.FixedString, Length, Text: DbTextOptions.Ascii);
        public override String ToProvider(Guid value) => value.ToString(Format);
        public override Guid FromProvider(String value)
        {
            if (Guid.TryParse(value, out var g))
                return g;
            throw new DbValidationException("A text guid column holds a value that isn't a guid", DbValidationRule.Conversion, null, null);
        }

        /// <summary>
        /// The guid of a non NULL CHAR(36) / CHAR(32) column without a string per row: parsed from the row's UTF-8 bytes (MySqlText.TryUtf8,
        /// ASCII up to 64 bytes: the same Guid.TryParse on the chars), else FromProvider of the string
        /// </summary>
        public Guid ReadDirect(System.Data.Common.DbDataReader r, int ordinal)
        {
            if (MySqlText.TryUtf8(r, ordinal, out var utf8) && utf8.Length <= 64 && System.Text.Ascii.IsValid(utf8))
            {
                Span<char> chars = stackalloc char[64];
                var n = System.Text.Encoding.ASCII.GetChars(utf8, chars);
                if (Guid.TryParse(chars.Slice(0, n), out var g))
                    return g;
                throw new DbValidationException("A text guid column holds a value that isn't a guid", DbValidationRule.Conversion, null, null);
            }
            return FromProvider(r.GetString(ordinal));
        }
#if DEBUG
        public override String ToString() => String.Concat("Guid <-> CHAR(", Length.ToString(), ") \"", Format, "\"");
#endif//DEBUG
    }

    /// <summary>
    /// bool &lt;-&gt; BIT(1) (MySqlConnector reads BIT columns as UInt64, any non zero value is true)
    /// </summary>
    internal sealed class MySqlBitBoolConverter : DbValueConverter<bool, UInt64>
    {
        public static readonly MySqlBitBoolConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Bool, Custom: "bit(1)");
        public override UInt64 ToProvider(bool value) => value ? 1UL : 0UL;
        public override bool FromProvider(UInt64 value) => value != 0;
#if DEBUG
        public override String ToString() => "bool <-> BIT(1)";
#endif//DEBUG
    }

    /// <summary>
    /// enum &lt;-&gt; its name (VARCHAR / CHAR / TEXT / MySql ENUM labels). Read: exact name first, then case insensitive (MySql compares ENUM
    /// labels and *_ci text case insensitively); a value that is no member name throws (never a silent default)
    /// </summary>
    internal sealed class MySqlEnumNameConverter<T> : DbValueConverter<T, String> where T : struct, Enum
    {
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.String, 64);
        public override String ToProvider(T value) => value.ToString();
        public override T FromProvider(String value)
        {
            // a number is no label (Enum.TryParse would accept "5")
            if (value.Length > 0 && !Char.IsDigit(value[0]) && value[0] != '-' && value[0] != '+'
                && (Enum.TryParse<T>(value, false, out var v) || Enum.TryParse(value, true, out v)))
                return v;
            throw new DbValidationException(String.Concat("A stored value isn't a name of ", typeof(T).Name), DbValidationRule.Conversion, null, null);
        }
#if DEBUG
        public override String ToString() => String.Concat(typeof(T).Name, " <-> name");
#endif//DEBUG
    }
}
