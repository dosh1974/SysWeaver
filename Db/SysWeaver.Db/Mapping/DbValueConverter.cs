using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// Untyped view of a converter (used for discovery, the generated code uses the typed form).
    /// </summary>
    /// <remarks>
    /// Implement <see cref="DbValueConverter{TClr, TProvider}"/> instead of this interface. Converters are looked up per member (from
    /// <see cref="DbConverterAttribute"/>, then the Database's <c>DbParams.Converters</c>, then the built ins) and kept in the column binding
    /// (<see cref="DbColumnBinding.Converter"/>), so a converter must be thread safe (stateless, or immutable state).
    /// </remarks>
    public interface IDbValueConverter
    {
        /// <summary>
        /// The member (code) type
        /// </summary>
        Type ClrType { get; }
        /// <summary>
        /// The type the connector reads / writes natively (GetFieldValue&lt;TProvider&gt; / typed parameter)
        /// </summary>
        Type ProviderType { get; }
        /// <summary>
        /// The column type to create for new tables, and to compare against when validating / adopting
        /// </summary>
        DbColumnType ColumnType { get; }
    }

    /// <summary>
    /// A (provider) converter that reads its member value straight from the reader, without the provider value object per row (MySql guids:
    /// BINARY(16) without a byte[16], CHAR(36) / CHAR(32) without a string). The compiled row readers call
    /// <c>TClr ReadDirect(DbDataReader r, int ordinal)</c> (an instance method of the converter, the value is not NULL) instead of
    /// <c>FromProvider(r.GetFieldValue&lt;TProvider&gt;(ordinal))</c> when the reader's field type is the provider type; it must give the same
    /// value (and the same exceptions) as FromProvider of the provider value.
    /// </summary>
    internal interface IDbDirectRead
    {
    }

    /// <summary>
    /// A (JSON) converter that reads its member value from UTF-8 text: the compiled row readers give it the bytes of the reader's buffer where the
    /// dialect can (<c>DbDialect.Utf8Read</c>), so a document makes no string.
    /// </summary>
    internal interface IDbUtf8Read<T>
    {
        T FromUtf8(ReadOnlySpan<byte> utf8);
        T FromText(String text);
    }

    /// <summary>
    /// Convert between a member type and a provider type, without boxing.
    /// Converters are stateless singletons or per column instances (blob converters carry serializer + compressor).
    ///
    /// Nullable: a converter for TClr also handles TClr? (null &lt;-&gt; DB NULL, ToProvider / FromProvider are never called with null).
    ///
    /// Built in converters (in the core):
    /// - Enum &lt;-&gt; underlying integer, or name (VARCHAR / MySql ENUM labels)
    /// - DateTime: normalize to UTC on write (Local -> ToUniversalTime, Unspecified -> SpecifyKind Utc), SpecifyKind Utc on read
    ///   (a stored value is always UTC)
    /// - byte[] / Memory / ReadOnlyMemory of byte: compressed bytes ([DbBinary], default zstd)
    /// - [DbBlob]: T &lt;-&gt; byte[] (serializer + compressor of the attribute)
    /// - [DbJson]: T &lt;-&gt; JSON text (the process' "json" serializer)
    /// - Guid &lt;-&gt; byte[16] (MySql BINARY(16), [DbGuid] layouts), Guid &lt;-&gt; CHAR(36) for adopted columns
    /// - bool &lt;-&gt; BIT(1)
    /// - UInt64 &lt;-&gt; decimal (PostgreSql has no unsigned types)
    /// </summary>
    /// <remarks>
    /// Lifetime: registered once per Database (<c>DbParams.Converters</c>, frozen by <c>Database.Start</c>) or named by [DbConverter]; the instance
    /// lives as long as the bindings that use it and is called concurrently from many sessions: it must be thread safe and must not keep per call
    /// state. Both directions must round trip every legal value (the schema checks rely on it); a value that can't be represented must throw, never
    /// be truncated silently (the layer reports it as <see cref="DbValidationException"/> with <see cref="DbValidationRule.Conversion"/>).
    /// </remarks>
    /// <typeparam name="TClr">The member type in code</typeparam>
    /// <typeparam name="TProvider">The type the connector reads and writes natively</typeparam>
    public abstract class DbValueConverter<TClr, TProvider> : IDbValueConverter
    {
        /// <inheritdoc/>
        public Type ClrType => typeof(TClr);
        /// <inheritdoc/>
        public Type ProviderType => typeof(TProvider);
        /// <inheritdoc/>
        public abstract DbColumnType ColumnType { get; }

        /// <summary>
        /// Member value to the value that is sent to the server. Never called with null (a nullable member maps null to DB NULL itself).
        /// </summary>
        public abstract TProvider ToProvider(TClr value);
        /// <summary>
        /// Value read from the server to the member value. Never called for DB NULL.
        /// </summary>
        public abstract TClr FromProvider(TProvider value);

        /// <summary>
        /// Literal text for debug output and the Statements bulk strategy (MySql literals). Default: the dialect's literal of the provider value
        /// (so a custom type shows as its stored value in ToDebugString).
        /// </summary>
        public virtual void FormatLiteral(TProvider value, DbDialect dialect, ref DbSqlWriter w) => dialect.Literal(ref w, value);
    }

    /// <summary>
    /// Application converters, registered PER DATABASE (no global state: two Database instances and parallel tests don't collide):
    /// <code>
    /// var p = new MySqlDbParams { ... };
    /// p.Converters.Add(new UserIdConverter());          // UserId (struct wrapping a long) &lt;-&gt; BIGINT
    /// p.Converters.Add(DbConverters.Json&lt;Settings&gt;());   // Settings &lt;-&gt; JSON column
    /// </code>
    /// Lookup order for a member: [DbConverter(typeof(X))] on the member, then the Database's converters by type, then built ins.
    /// </summary>
    public sealed class DbConverterList : List<IDbValueConverter>
    {
        /// <summary>
        /// Add a converter. Throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.ParamsFrozen"/>) on the frozen copy a started
        /// Database keeps (register converters before Database.Start).
        /// </summary>
        public new void Add(IDbValueConverter converter)
        {
            ArgumentNullException.ThrowIfNull(converter);
            if (Frozen)
                throw new DbUsageException("The converters of a started Database are frozen: add them before Database.Start", DbUsageRule.ParamsFrozen);
            base.Add(converter);
        }

        /// <summary>
        /// The list belongs to frozen params
        /// </summary>
        internal bool Frozen;

        internal void AddUnchecked(IDbValueConverter converter) => base.Add(converter);

        /// <summary>
        /// The first converter for a member type (null = none)
        /// </summary>
        internal IDbValueConverter Find(Type clrType)
        {
            foreach (var c in this)
                if (c.ClrType == clrType)
                    return c;
            return null;
        }
    }

    /// <summary>
    /// Factories for common converters
    /// </summary>
    public static class DbConverters
    {
        /// <summary>
        /// A converter that stores <typeparamref name="T"/> as JSON text (a JSON column where the server has one).
        /// </summary>
        public static DbValueConverter<T, String> Json<T>() => DbJsonConverter<T>.Instance;
        /// <summary>
        /// A converter that stores an enum as its NAME (a VARCHAR column), the same as [DbEnum(AsString)].
        /// </summary>
        public static DbValueConverter<T, String> EnumAsString<T>() where T : struct, Enum => DbEnumNameConverter<T>.Instance;

        /// <summary>
        /// The built in converter a dialect needs for a member type and column type (null = none): TimeSpan &lt;-&gt; BIGINT ticks on every
        /// provider, UInt64 &lt;-&gt; decimal where the server has no unsigned 64 bit integer, the stored forms of [DbRoundtrip] (DateTime /
        /// DateTimeOffset / TimeOnly &lt;-&gt; BIGINT ticks, char &lt;-&gt; its code unit)
        /// </summary>
        internal static IDbValueConverter Builtin(Type clrType, in DbColumnType type, bool noUnsigned)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(TimeSpan) && (type.Kind == DbTypeKind.Int64 || type.Kind == DbTypeKind.TimeSpan))
                return DbTicksConverter.Instance;
            if (noUnsigned && t == typeof(UInt64))
                return DbUInt64DecimalConverter.Instance;
            // a stored form ([DbRoundtrip]: ticks, char codes; also an adopted BIGINT column of a DateTime member)
            if (DbRoundtrip.Converter(clrType, DbRoundtrip.Form(clrType, type)) is { } stored)
                return stored;
            // (a datetimeoffset column keeps the offset: the connector reads / writes the value as it is)
            if (t == typeof(DateTimeOffset) && !type.KeepsOffset && (type.Kind == DbTypeKind.DateTime || type.Kind == DbTypeKind.DateTimeOffset || type.Kind == DbTypeKind.LocalDateTime))
                return DbDateTimeOffsetConverter.Instance;
            return null;
        }
    }

    /// <summary>
    /// enum &lt;-&gt; its name (a text column); a stored text that is no name of the enum throws (numbers are no label)
    /// </summary>
    internal sealed class DbEnumNameConverter<T> : DbValueConverter<T, String> where T : struct, Enum
    {
        public static readonly DbEnumNameConverter<T> Instance = new();
        public override DbColumnType ColumnType
        {
            get
            {
                var max = 1;
                foreach (var n in Enum.GetNames<T>())
                    max = Math.Max(max, n.Length);
                return new DbColumnType(DbTypeKind.String, max);
            }
        }
        public override String ToProvider(T value) => value.ToString();
        public override T FromProvider(String value)
        {
            if (value != null && value.Length > 0 && !(value[0] >= '0' && value[0] <= '9') && value[0] != '-' && Enum.TryParse<T>(value, true, out var e))
                return e;
            throw new DbValidationException(String.Concat("\"", value, "\" is no name of ", typeof(T).Name), DbValidationRule.Conversion, null, value);
        }
    }

    /// <summary>
    /// DateTimeOffset &lt;-&gt; UTC DateTime (DATETIME(6) / timestamptz store the instant, the offset is lost: read back with offset 0)
    /// </summary>
    internal sealed class DbDateTimeOffsetConverter : DbValueConverter<DateTimeOffset, DateTime>
    {
        public static readonly DbDateTimeOffsetConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.DateTime, Precision: 6);
        public override DateTime ToProvider(DateTimeOffset value) => value.UtcDateTime;
        public override DateTimeOffset FromProvider(DateTime value) => new DateTimeOffset(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);
    }

    /// <summary>
    /// Guid &lt;-&gt; 16 bytes in a [DbGuid] layout other than RFC 4122 (TimeSwap: MySql UUID_TO_BIN(x, 1), DotNet: Guid.ToByteArray())
    /// </summary>
    internal sealed class DbGuidBytesConverter : DbValueConverter<Guid, byte[]>
    {
        public static readonly DbGuidBytesConverter TimeSwap = new(DbGuidFormat.TimeSwap);
        public static readonly DbGuidBytesConverter DotNet = new(DbGuidFormat.DotNet);

        public static DbGuidBytesConverter Of(DbGuidFormat f) => f == DbGuidFormat.DotNet ? DotNet : f == DbGuidFormat.TimeSwap ? TimeSwap : null;

        DbGuidBytesConverter(DbGuidFormat format) => Format = format;

        /// <summary>
        /// The byte layout
        /// </summary>
        public readonly DbGuidFormat Format;

        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.FixedBinary, 16);

        public override byte[] ToProvider(Guid value)
        {
            if (Format == DbGuidFormat.DotNet)
                return value.ToByteArray();
            var b = value.ToByteArray(true);
            return [b[6], b[7], b[4], b[5], b[0], b[1], b[2], b[3], b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]];
        }

        public override Guid FromProvider(byte[] value)
        {
            if (value == null || value.Length != 16)
                throw new DbValidationException(String.Concat("A Guid column holds ", value?.Length.ToString() ?? "no", " bytes, 16 are needed"), DbValidationRule.Conversion, null, null);
            if (Format == DbGuidFormat.DotNet)
                return new Guid(value);
            byte[] b = [value[4], value[5], value[6], value[7], value[2], value[3], value[0], value[1], value[8], value[9], value[10], value[11], value[12], value[13], value[14], value[15]];
            return new Guid(b, true);
        }

#if DEBUG
        /// <summary>
        /// Debug only: the layout
        /// </summary>
        public override String ToString() => String.Concat("Guid <-> BINARY(16) ", Format.ToString());
#endif//DEBUG
    }

    /// <summary>
    /// TimeSpan &lt;-&gt; ticks (BIGINT on every provider: MySql TIME is limited to +-838 h, interval can't round trip)
    /// </summary>
    internal sealed class DbTicksConverter : DbValueConverter<TimeSpan, long>
    {
        public static readonly DbTicksConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.TimeSpan);
        public override long ToProvider(TimeSpan value) => value.Ticks;
        public override TimeSpan FromProvider(long value) => new TimeSpan(value);
    }

    /// <summary>
    /// UInt64 &lt;-&gt; decimal (numeric(20,0) where the server has no unsigned BIGINT)
    /// </summary>
    internal sealed class DbUInt64DecimalConverter : DbValueConverter<UInt64, decimal>
    {
        public static readonly DbUInt64DecimalConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.UInt64);
        public override decimal ToProvider(UInt64 value) => value;
        public override UInt64 FromProvider(decimal value) => (UInt64)value;
    }

    /// <summary>
    /// Use a specific converter for one member (type with a public parameterless constructor)
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public sealed class DbConverterAttribute : Attribute
    {
        /// <param name="converterType">A <see cref="DbValueConverter{TClr, TProvider}"/> with a public parameterless constructor</param>
        public DbConverterAttribute(Type converterType) => ConverterType = converterType;
        /// <summary>
        /// The converter type.
        /// </summary>
        public readonly Type ConverterType;
    }
}
