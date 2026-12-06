using System;

// Attribute model for code driven schemas.
//
// Design rules:
// - Every attribute works on both fields and properties (AttributeTargets.Field | Property).
// - Attributes only describe the *default* table definition of a type.
//   Everything can be overridden per table (DbTableOptions / DbTableDef) since the same type may live in many tables
//   with different partitioning, engines, data directories etc.
// - Names are short and prefixed with "Db" to avoid clashing with System.ComponentModel.DataAnnotations and other attribute sets.

namespace SysWeaver.Db
{
    static class DbAttr
    {
        public const AttributeTargets Member = AttributeTargets.Field | AttributeTargets.Property;
    }

    #region Table level

    /// <summary>
    /// The default table name (and optionally schema) for a type.
    /// If not present the type name is used (after applying the provider naming convention, <see cref="DbNaming"/>).
    /// The default table of a type is the normal path (the type name or this attribute, found by every default table form without a table argument, auto created by AutoEnsure only for [DbTable] types); bind explicitly with db.Table&lt;T&gt;("name") only for a second table of the same type or a computed name.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public sealed class DbTableAttribute : Attribute
    {
        public DbTableAttribute(String name, String schema = null)
        {
            Name = name;
            Schema = schema;
        }
        public readonly String Name;
        public readonly String Schema;
    }

    /// <summary>
    /// Table comment, written to the db (MySql / MariaDB COMMENT, PostgreSql COMMENT ON, SQL Server extended properties) and validated.
    /// Also used on members for column comments. Not on SQLite (no comments: ignored).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "ignored: SQLite has no comments")]
    public sealed class DbCommentAttribute : Attribute
    {
        public DbCommentAttribute(String comment) => Comment = comment;
        public readonly String Comment;
    }

    /// <summary>
    /// Provider specific table options, ex: [DbProviderOption("MySql", "ENGINE", "InnoDB")], [DbProviderOption("MySql", "ROW_FORMAT", "COMPRESSED")].
    /// Unknown providers ignore the option.
    /// Validated if the provider can read the option back from the catalog.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = true)]
    public sealed class DbProviderOptionAttribute : Attribute
    {
        public DbProviderOptionAttribute(String provider, String option, String value)
        {
            Provider = provider;
            Option = option;
            Value = value;
        }
        public readonly String Provider;
        public readonly String Option;
        public readonly String Value;
    }

    /// <summary>
    /// States that an upsert target's OTHER unique keys can't collide, so upserts with IDbUpsert.OnConflict(key) are allowed on a table with
    /// more than one unique key (see the upsert conflict rule on IDbUpsert.OnConflict). Without it such upserts are rejected at bind on every
    /// provider with <see cref="DbUsageException"/> (Rule <see cref="DbUsageRule.UpsertAmbiguousKeys"/>; MySql would match any unique key,
    /// PostgreSql only the named one).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public sealed class DbUpsertTargetAttribute : Attribute
    {
        /// <summary>
        /// The members of the unique key upserts target (nameof), in key order
        /// </summary>
        public DbUpsertTargetAttribute(params String[] members) => Members = members;

        /// <summary>
        /// The members of the unique key upserts target
        /// </summary>
        public readonly String[] Members;
    }

    #endregion//Table level

    #region Column level

    /// <summary>
    /// Override the column name of a member (default is the member name after the naming convention is applied).
    /// Also opts a non public field / property in (only public members are mapped by default). Use [DbColumn(null)] to opt in without renaming.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbColumnAttribute : Attribute
    {
        public DbColumnAttribute(String name) => Name = name;
        public readonly String Name;
    }

    /// <summary>
    /// The member is not a column.
    /// Note: const / static members are never columns. A member is mapped if it is settable (field, property with a setter or init) OR matched
    /// by a parameter of the construction constructor (records, primary constructors, immutable classes), see DbTypeMap. A PUBLIC member that is
    /// dropped by these rules (ex: a readonly field without a constructor parameter) logs a warning when the type is first mapped: add
    /// [DbIgnore] to state it on purpose (silences the warning).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbIgnoreAttribute : Attribute
    {
    }

    /// <summary>
    /// The member is (part of) the primary key.
    /// Multiple members can have this attribute, order is defined by <see cref="Order"/> (then declaration order).
    /// If no member has a [DbKey] a member named "Id" (case insensitive) is used, if no such member exists the table has no primary key (a warning is issued on create).
    /// Partitioned tables: all partition columns MUST be part of the primary key (and every unique index), this is validated at definition time for both MySql and PostgreSql.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbKeyAttribute : Attribute
    {
        public DbKeyAttribute(int order = 0) => Order = order;
        public readonly int Order;
    }

    /// <summary>
    /// The column value is generated by the database on insert (MySql: AUTO_INCREMENT, PostgreSql: GENERATED BY DEFAULT AS IDENTITY).
    /// The generated value is written back to the instance after a single row insert (MySql: LAST_INSERT_ID(), PostgreSql/MariaDB: RETURNING).
    /// Bulk inserts can optionally write back generated ids (MySql: contiguous range assumption with innodb_autoinc_lock_mode check, PostgreSql: RETURNING).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "only as the one column of the primary key (INTEGER PRIMARY KEY AUTOINCREMENT): a composite key with an identity is a definition error")]
    public sealed class DbAutoIncrementAttribute : Attribute
    {
    }

    /// <summary>
    /// Max length of a string or binary column.
    /// Strings: &lt;= provider "short string" limit -> VARCHAR(n), else TEXT-ish types (MySql: TEXT / MEDIUMTEXT / LONGTEXT chosen by size).
    /// Lengths are CODE POINTS on every provider and are always checked before writing (DbValidationRule.TooLong).
    /// Binary: the length of the STORED bytes (compressed by default, see <see cref="DbBinaryAttribute"/>): [DbLength(n)] gives VARBINARY(n) on MySql (BLOB variants above the VARBINARY limit), always BYTEA on PostgreSql (with a CHECK on
    /// length if <see cref="Enforce"/> is true).
    /// Use <see cref="Fixed"/> for CHAR(n) / BINARY(n).
    /// Without [DbLength]: strings are VARCHAR(255) (an unbounded string in code is a design smell in a table, use [DbLength(int.MaxValue)] or [DbText] for TEXT),
    /// byte[] is LONGBLOB / BYTEA (binary data has no natural small limit; VARBINARY(n) only with [DbLength(n)]).
    /// A value longer than the limit is rejected before sending with <see cref="DbValidationException"/> (Kind DataTooLong).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbLengthAttribute : Attribute
    {
        public DbLengthAttribute(int length, bool isFixed = false)
        {
            Length = length;
            Fixed = isFixed;
        }
        /// <summary>
        /// Max length in chars (strings) or bytes (binary), int.MaxValue means "max supported".
        /// </summary>
        public readonly int Length;
        public readonly bool Fixed;
        /// <summary>
        /// PostgreSql only: Add a CHECK constraint to enforce the length on TEXT/BYTEA columns.
        /// </summary>
        public bool Enforce { get; set; }
    }

    /// <summary>
    /// Precision and scale for decimals, or fractional second precision for date/time types.
    /// Without it: Decimal -> DECIMAL(19, 4) (money: more decimals are ROUNDED, a too large number throws, SWDB1209), DateTime -> 6 fractional
    /// digits (microseconds: DATETIME(6) / timestamptz(6)). What round trips on which server: _docs/11_Types.md.
    /// Not for TimeSpan: a TimeSpan is stored as BIGINT ticks on every provider (MySql TIME is limited to +-838 h, PostgreSql interval holds
    /// months and can't round trip), so it keeps full tick precision.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "a REAL: a value with more than 15 significant digits (after rounding to the scale) is rejected, arithmetic and aggregates in SQL compute in double")]
    public sealed class DbPrecisionAttribute : Attribute
    {
        public DbPrecisionAttribute(int precision, int scale = 0)
        {
            Precision = precision;
            Scale = scale;
        }
        public readonly int Precision;
        public readonly int Scale;
    }

    /// <summary>
    /// Store the member in a column type of the active provider that gives back EVERY value of the C# type unchanged (a read compares Equal to
    /// what was written), instead of the default type that is chosen for speed and SQL support. The provider picks the type
    /// (_docs/11_Types.md "[DbRoundtrip]"):
    /// <code>
    ///                 MySql                PostgreSql           SQL Server
    /// decimal         DECIMAL(57,28)       numeric              sql_variant (arithmetic / SUM in SQL: CAST(c AS decimal(38,10)))
    /// DateTime        BIGINT ticks         bigint ticks         datetime2(7)
    /// DateTimeOffset  BIGINT UTC ticks     bigint UTC ticks     datetimeoffset(7) (keeps the offset too)
    /// TimeOnly        BIGINT ticks         bigint ticks         time(7)
    /// char            INT                  integer              int                (the UTF-16 code unit)
    /// float           DOUBLE               real (exact)         real (exact)
    /// </code>
    /// Ticks columns are compared, ordered, grouped and indexed as numbers (the same order as the values); the date functions (Year, Sql.AddDays,
    /// Sql.DiffSeconds, Sql.Truncate ...) are lowered to tick arithmetic or a conversion, so queries are written as for any DateTime.
    /// A DateTime keeps its 100 ns digit and the whole range 0001-01-01 .. 9999-12-31 (default(DateTime) too); it is read back as Utc, Local is
    /// converted on write (the instant round trips, as without the attribute). A DateTimeOffset on MySql / PostgreSql keeps its instant
    /// (DateTimeOffset.Equals is true), the offset is read back as 0.
    /// Not covered (as for every column): NaN, infinity, -0, a decimal's trailing zeros (1.0m reads as 1m or 1.0000m), lone surrogates in a String.
    /// On a type that round trips anyway (integers, bool, double, String, Guid, DateOnly, TimeSpan, enums, binary) the attribute changes nothing
    /// (the analyzer warns: SWDB1220). Can't be combined with an attribute that states the storage itself ([DbPrecision], [DbType], [DbConverter],
    /// [DbJson], [DbBlob], [DbBinary]) or with [DbComputed]: a <see cref="DbDefinitionException"/> when the table is bound (SWDB1202).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "a decimal is a sql_variant: exact, but arithmetic and aggregates in SQL compute with decimal(38,10)")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "a decimal is its exact text, compared, ordered and indexed by value (the SWDB_DECIMAL collation); arithmetic, SUM and AVG in SQL compute in double")]
    public sealed class DbRoundtripAttribute : Attribute
    {
    }

    /// <summary>
    /// Force nullability (overrides what is inferred from the C# type / nullable reference annotations).
    /// Default inference: value types are NOT NULL, Nullable&lt;T&gt; is NULL, reference types are NULL unless they are annotated as non nullable in a #nullable enable context, or [DbNotNull] is used.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "a String can not keep an empty value: '' is NULL")]
    public sealed class DbNullAttribute : Attribute
    {
        public DbNullAttribute(bool isNullable = true) => IsNullable = isNullable;
        public readonly bool IsNullable;
    }

    /// <summary>
    /// Short hand for [DbNull(false)]
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbNotNullAttribute : Attribute
    {
    }

    /// <summary>
    /// A db side default value. PORTABLE forms: [DbDefault(DbDefaultKind.Now)] (CURRENT_TIMESTAMP(6) / now() / SYSUTCDATETIME()),
    /// [DbDefaultValue(0)] for a C# constant rendered as a literal by each provider. RAW forms are provider specific SQL:
    /// [DbDefault("MySql", "(UUID_TO_BIN(UUID()))")], one attribute per provider; they count as raw SQL (DbParams.RawSql policy, RawSqlCallSites)
    /// and a provider without a variant is a bind time error (<see cref="DbUsageException"/>, <see cref="DbUsageRule.MissingProviderVariant"/>). Defaults are compared after normalization (current_timestamp(6) = now()).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = true, Inherited = true)]
    public sealed class DbDefaultAttribute : Attribute
    {
        /// <summary>
        /// A portable default, rendered per provider
        /// </summary>
        public DbDefaultAttribute(DbDefaultKind kind) => Kind = kind;
        /// <summary>
        /// Raw SQL default for ONE provider (repeat per provider)
        /// </summary>
        public DbDefaultAttribute(String provider, String sqlExpression)
        {
            Provider = provider;
            SqlExpression = sqlExpression;
        }
        public readonly DbDefaultKind Kind;
        public readonly String Provider;
        public readonly String SqlExpression;
    }

    public enum DbDefaultKind
    {
        None,
        /// <summary>
        /// The current UTC time (CURRENT_TIMESTAMP(6) with the UTC session / now() / SYSUTCDATETIME(); SQLite: the ticks of the time with
        /// milliseconds)
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the time has milliseconds (the other databases: microseconds)")]
        Now,
        /// <summary>
        /// A new random Guid (UUID_TO_BIN(UUID()) / gen_random_uuid() / NEWID())
        /// </summary>
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "needs MariaDB 11.7+ (UUID_v4)")]
        [DbSupport(DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.Partial, "the server function does not create a random RFC 4122 Guid")]
        NewGuid,
        /// <summary>
        /// The empty value of the type (0, '', false, epoch for dates is NOT used: dates have no empty value)
        /// </summary>
        Empty,
    }


    /// <summary>
    /// A constant default value, rendered as a literal by the provider.
    /// Important when adding a NOT NULL column to an existing table (the auto fix needs a default).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbDefaultValueAttribute : Attribute
    {
        public DbDefaultValueAttribute(Object value) => Value = value;
        public readonly Object Value;
    }

    /// <summary>
    /// Explicit column type, bypasses the type mapping (but not the value conversion).
    /// Can be provider specific, ex: [DbType("MEDIUMBLOB", Provider = "MySql")], [DbType("jsonb", Provider = "PostgreSql")].
    /// Multiple attributes can be used (one per provider), one without a provider acts as a fallback.
    /// Prefer the abstract <see cref="DbTypeKind"/> overload, it's validated in a provider neutral way.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = true, Inherited = true)]
    public sealed class DbTypeAttribute : Attribute
    {
        public DbTypeAttribute(String sqlType) => SqlType = sqlType;
        public DbTypeAttribute(DbTypeKind kind) => Kind = kind;
        public readonly String SqlType;
        public readonly DbTypeKind Kind;
        public String Provider { get; set; }
    }

    /// <summary>
    /// String encoding / collation hints.
    /// MySql: Ascii -> CHARACTER SET ascii (1 byte per char, much smaller indices), CaseSensitive -> *_bin / *_as_cs collation.
    /// PostgreSql: Ascii -> COLLATE "C" (byte order, fast; ascii content optionally enforced by a CHECK), CaseSensitive is the default (an explicit COLLATE "C", never the database default),
    ///   CaseInsensitive -> nondeterministic ICU collation (LIKE / StartsWith on those needs PG 18+: rejected with
    ///   <see cref="DbTranslationException"/> on older servers, never rewritten to ILIKE, whose semantics differ).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbTextAttribute : Attribute
    {
        public DbTextAttribute(DbTextOptions options) => Options = options;
        public readonly DbTextOptions Options;
        /// <summary>
        /// Explicit collation name (provider specific), overrides the options. An existing column with exactly this collation is adopted
        /// without a report, also when its character set isn't full Unicode (legacy latin1 / utf8mb3 tables: the declaration states it).
        /// </summary>
        public String Collation { get; set; }
    }

    [Flags]
    public enum DbTextOptions
    {
        None = 0,
        Ascii = 1,
        CaseSensitive = 2,
        [DbSupport(DbTargets.PostgreSql, DbSupportLevel.Partial, "LIKE / StartsWith on such a column needs PostgreSQL 18+")]
        [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "needs MariaDB 10.10+")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "the provider's collation SWDB_CI (ordinal ignoring case): other SQLite tools can't compare or index such a column")]
        [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "a data bound collation needs MAX_STRING_SIZE = EXTENDED")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.None, "the collation is a property of the database")]
        CaseInsensitive = 4,
        /// <summary>
        /// Accent sensitive comparisons (MySql *_as_* collations)
        /// </summary>
        AccentSensitive = 8,
    }

    /// <summary>
    /// How a BINARY member (<c>Byte[]</c>, <c>Memory&lt;Byte&gt;</c>, <c>ReadOnlyMemory&lt;Byte&gt;</c>) is stored: compressed with <see cref="Compressor"/>.
    /// Optional: a binary member without the attribute is stored with the defaults ("zstd", <see cref="SysWeaver.Compression.CompEncoderLevels.Balanced"/>).
    /// On a <c>String</c> member: its UTF-8 bytes are stored the same way in a binary column (always opaque, also with Compressor = null).
    /// The compression is a property of the DATA and declared with it: there is no per database setting (programs that share a type declaration read
    /// each other's data, _docs/11_Types.md).
    /// </summary>
    /// <remarks>
    /// With a compressor the stored bytes start with a one byte <see cref="DbBinaryHeader"/> (0 empty, 1 uncompressed, 2 deflate, 3 br, 4 zstd,
    /// 5 gzip): reads decode by the header whatever the declared compressor is, and a value that doesn't get smaller is stored uncompressed.
    /// A compressed column is opaque to the server: it can't be compared, ordered, indexed, filtered, searched or be part of a key (a
    /// <see cref="DbDefinitionException"/> / <see cref="DbTranslationException"/>, never a wrong result; IS NULL works). Hashes, tokens and other
    /// binary keys: <c>[DbBinary(Compressor = null)]</c>: never compressed (header 1 + the bytes): ==, IN, order, index and key work (a String: == / != / IN).
    /// [DbLength(n)] limits the STORED bytes (header included); a fixed length (DbLength(n, true)) is the value: the column holds n + 1.
    /// </remarks>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public class DbBinaryAttribute : Attribute
    {
        /// <summary>
        /// The default <see cref="Compressor"/>: always "zstd"
        /// </summary>
        public const String DefaultCompressor = "zstd";

        /// <summary>
        /// The default <see cref="Level"/>
        /// </summary>
        public const SysWeaver.Compression.CompEncoderLevels DefaultLevel = SysWeaver.Compression.CompEncoderLevels.Balanced;

        /// <summary>
        /// The compression method of new values: "zstd", "br", "gzip" or "deflate" (the ones with a <see cref="DbBinaryHeader"/> id). Null or
        /// empty = never compressed (the Uncompressed header + the bytes: comparable). Another name is a <see cref="DbDefinitionException"/>
        /// when the table is bound.
        /// </summary>
        public String Compressor { get; set; } = DefaultCompressor;

        /// <summary>
        /// The compression effort
        /// </summary>
        public SysWeaver.Compression.CompEncoderLevels Level { get; set; } = DefaultLevel;

        /// <summary>
        /// The format of values in an existing column that have no <see cref="DbBinaryHeader"/> (a column written by other code): null = the
        /// plain bytes (they get the Uncompressed header), else the compressor they were compressed with ("br", "zstd", "gzip", "deflate": they
        /// get that header). Used once per column by the header conversion of ensure (_docs/11_Types.md, "Existing binary columns").
        /// </summary>
        public String HeaderlessCompressor { get; set; }
    }

    /// <summary>
    /// The value is stored as a serialized (and compressed: the properties of <see cref="DbBinaryAttribute"/>) binary blob.
    /// The member can be of any type the serializer handles; an object member without [DbBlob] / [DbJson] is not a column.
    /// The column is opaque to the server (not comparable, not queryable): use <see cref="DbJsonAttribute"/> to query the content.
    /// On a binary member the bytes are stored as they are (compressed, not serialized).
    /// </summary>
    public sealed class DbBlobAttribute : DbBinaryAttribute
    {
        /// <summary>
        /// The default <see cref="Serializer"/>
        /// </summary>
        public const String DefaultSerializer = "json";

        /// <summary>
        /// The serializer: the name of SerManager.Get, ex: "json", "msgpack", "swbin". An unknown name is a <see cref="DbDefinitionException"/> when
        /// the table is bound.
        /// </summary>
        public String Serializer { get; set; } = DefaultSerializer;
    }

    /// <summary>
    /// The value is stored as JSON in a native JSON column (MySql JSON, PostgreSql jsonb, SQL Server 2025 json; _docs/09_Json.md), written and read by
    /// the process' "json" serializer (<see cref="DbJson.Serializer"/> = SerManager.Get("json")).
    /// The content is queryable in plain C#: <c>x.Profile.City == "Lund"</c>, <c>x.Tags.Contains("vip")</c>, <c>x.Orders.Any(o =&gt; o.Total &gt; 100)</c>,
    /// partial updates <c>Set(x =&gt; x.Profile.City, "Lund")</c>, and path indexes (<see cref="DbJsonIndexAttribute"/>).
    /// Works on ANY type, also primitives (an int is the document <c>5</c>, a String the document <c>"text"</c>; JsonNode / JsonElement /
    /// JsonDocument are JSON already). A type that can't be serialized is a <see cref="DbDefinitionException"/> when the table is bound, a value that
    /// can't be a <see cref="DbValidationException"/> (<see cref="DbValidationRule.Json"/>) before anything is sent.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "a native type from SQL Server 2025 for objects / arrays, UTF-8 text on 2022 and for scalar documents")]
    [DbSupport(DbTargets.MariaDb, DbSupportLevel.Partial, "LONGTEXT with a json_valid CHECK, path values are lax (the value's text cast to the type: the string \"42\" reads as 42)")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "a text column (JSON TEXT), parsed by every query; checked by the layer before writing")]
    [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "text, no native type")]
    public sealed class DbJsonAttribute : Attribute
    {
        /// <summary>
        /// String members only: the text IS the JSON document (an object or an array, checked before it is sent) instead of a value to serialize
        /// </summary>
        public bool Raw { get; set; }
    }

    /// <summary>
    /// On a member of a JSON document type: an index on that path of every [DbJson] column of the type (scalar: an expression index on the
    /// canonical typed expression; a list of strings: an array index used by Contains). On a String member, <see cref="Length"/> is the most
    /// characters the path is compared as (longer values read as NULL); it also applies to queries on the path without an index.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    [DbSupport(DbTargets.MariaDb, DbSupportLevel.None, "ignored: no functional or multi valued indexes (queries on the path scan)")]
    [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "array paths: the JSON index is not used by Contains (2025 RTM)")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "scalar paths only: an array path is not indexed (Contains scans); a DateTimeOffset path needs the provider's function swdb_iso_ticks")]
    [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "scalar paths only")]
    public sealed class DbJsonIndexAttribute : Attribute
    {
        /// <summary>
        /// An index on this member's path
        /// </summary>
        public DbJsonIndexAttribute()
        {
        }

        /// <summary>
        /// Strings: the most characters (default 100; MySql allows at most 512 in an index)
        /// </summary>
        public int Length { get; set; } = 100;

        /// <summary>
        /// False: only declares <see cref="Length"/> for queries, no index
        /// </summary>
        public bool Index { get; set; } = true;
    }

    /// <summary>
    /// Enums are stored as their underlying integer type by default, use this to store them as strings (VARCHAR) or native enum types (MySql / MariaDB ENUM; PostgreSql, SQL Server and SQLite store Native as text).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbEnumAttribute : Attribute
    {
        public DbEnumAttribute(DbEnumStorage storage) => Storage = storage;
        public readonly DbEnumStorage Storage;
    }

    public enum DbEnumStorage
    {
        Integer,
        String,
        [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "no enum type: stored as text")]
        [DbSupport(DbTargets.PostgreSql, DbSupportLevel.Partial, "stored as text (the provider creates no CREATE TYPE ... AS ENUM)")]
        [DbSupport(DbTargets.Sqlite | DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.Partial, "no enum type: stored as text")]
        Native,
    }

    /// <summary>
    /// A computed (generated) column: MySql "GENERATED ALWAYS AS (...) STORED|VIRTUAL", PostgreSql "GENERATED ALWAYS AS (...) STORED" (virtual from PG 18).
    /// The expression is provider SQL: give one per provider ([DbComputed("MySql", ...)] + [DbComputed("PostgreSql", ...)], PostgreSql needs an
    /// IMMUTABLE expression), counted as raw SQL; a provider without one is a bind time error (<see cref="DbUsageException"/>,
    /// <see cref="DbUsageRule.MissingProviderVariant"/>).
    /// Never written on insert/update, always read.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = true, Inherited = true)]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "a stored computed column can't be added to an existing table (only virtual ones)")]
    public sealed class DbComputedAttribute : Attribute
    {
        public DbComputedAttribute(String provider, String sqlExpression, bool stored = true)
        {
            Provider = provider;
            SqlExpression = sqlExpression;
            Stored = stored;
        }
        public readonly String Provider;
        public readonly String SqlExpression;
        public readonly bool Stored;
    }

    /// <summary>
    /// Optimistic concurrency token: an integer that is incremented on every update made through the layer,
    /// UpdateAsync(row) adds "AND Version = @old" and throws <see cref="DbConcurrencyException"/> (Kind Concurrency) if no row matched.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbVersionAttribute : Attribute
    {
    }

    /// <summary>
    /// Column order in the DDL (lower first), default is declaration order with base class members first.
    /// Only matters for new tables (existing column order is reported as Info when validating, never "fixed").
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbOrderAttribute : Attribute
    {
        public DbOrderAttribute(int order) => Order = order;
        public readonly int Order;
    }

    /// <summary>
    /// How a column is merged when a row is upserted onto an existing row (and how it's aggregated by SelectMerged / GROUP BY selects).
    /// Members without this attribute use <see cref="DbMergeOp.Set"/> (key columns are never updated).
    ///
    /// Generated SQL (new = incoming row, old = existing row):
    ///   MySql 8.0.19+:  INSERT ... VALUES (...) AS new ON DUPLICATE KEY UPDATE c = old.c + new.c   (row alias, VALUES() is deprecated)
    ///   MariaDB:        ... ON DUPLICATE KEY UPDATE c = c + VALUES(c)
    ///   PostgreSql:     ... ON CONFLICT (pk) DO UPDATE SET c = t.c + EXCLUDED.c
    ///
    /// The compare based ops (AddSameResetMax, SetIfNew*) reference another column, the generator always compares against the
    /// OLD value of the compare column (never relies on MySql's left to right assignment order).
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbMergeAttribute : Attribute
    {
        public DbMergeAttribute(DbMergeOp op, String compareMember = null)
        {
            Op = op;
            CompareMember = compareMember;
        }
        public readonly DbMergeOp Op;
        /// <summary>
        /// The member to compare for the compare based ops
        /// </summary>
        public readonly String CompareMember;

        /// <summary>
        /// An incoming "not set" value never wins a merge. "Not set" = NULL, or the CLR default (0, DateTime.MinValue) when IgnoreDefault is true.
        /// Applies to Min / Max / SetIfNew* / AddSameReset* (Add treats NULL as 0, Set always writes). Default true, so
        /// new DbPoolStats { PoolId = 7, Bets = 1 } can't set First (Min) to 0001-01-01 forever. Set it false when 0 is a real value to compare
        /// (ex: Max of a count that can legitimately be 0 when the column is never negative anyway).
        /// On INSERT (no existing row) a not set value is written as NULL when the column is nullable; for a NOT NULL column the write throws
        /// <see cref="DbValidationException"/> naming the member (set it, or use IDbUpsert.Only(...)), never a silent 0001-01-01.
        /// </summary>
        public bool IgnoreDefault { get; init; } = true;
    }

    /// <summary>
    /// Merge (upsert / aggregate) semantics of a column.
    ///
    /// ONE definition, used identically by the upsert SQL (both providers), DbMerger / DbAccumulator (client side) and Merged() aggregates.
    /// NULL rule (a NULL / not set value never wins, an existing NULL loses to any incoming value; MySql LEAST / GREATEST return NULL for a
    /// NULL argument, PostgreSql's ignore NULLs, so MySql gets a COALESCE guard and both give the same results):
    ///   Max MySql:      c = GREATEST(COALESCE(c, new.c), COALESCE(new.c, c))
    ///   Max PostgreSql: c = GREATEST(t.c, EXCLUDED.c)
    ///   Min:            the same with LEAST.
    ///   With IgnoreDefault (the default) the incoming value is NULLIF(new.c, {default literal}) in these expressions, so a not set value
    ///   (0, DateTime.MinValue) is treated as NULL and never wins.
    /// The compare based ops (AddSameReset*, SetIfNew*) are an explicit CASE on every provider (see MySqlDialect.UpsertTail).
    /// Aggregates (Merged / GROUP BY selects): Min -> MIN(NULLIF(c, {default})), Max -> MAX(NULLIF(c, {default})), Add / Sub -> COALESCE(SUM(c), 0)
    /// cast back to the column type (PostgreSql SUM(bigint) is numeric, MySql SUM is DECIMAL), Set / Keep -> ANY_VALUE(c) where it exists
    /// (MySql 5.7+, PostgreSql 16+), else (array_agg(c))[1] on PostgreSql and MAX(c) on MariaDB (no ANY_VALUE there, and the pinned ONLY_FULL_GROUP_BY rejects a plain column):
    /// never MIN as a fallback (PostgreSql has no min(uuid / bool / jsonb / bytea), and MIN isn't "a value").
    /// </summary>
    public enum DbMergeOp
    {
        /// <summary>
        /// Overwrite with the new value (default). Aggregate: ANY_VALUE (pass non grouped Set members as Merged(constant: ...) to get defaults instead)
        /// </summary>
        Set,
        /// <summary>
        /// Keep the existing value (only set on insert). Aggregate: ANY_VALUE
        /// </summary>
        Keep,
        /// <summary>
        /// old + new (NULL counts as 0). Aggregate: COALESCE(SUM, 0)
        /// </summary>
        Add,
        /// <summary>
        /// A running balance that incoming values are subtracted from: insert stores -new, update stores old - new.
        /// So the stored value is always "minus the sum of everything written" and the aggregate is a plain COALESCE(SUM, 0) of the stored values
        /// (upsert, DbMerger and Merged() agree: insert 5 then merge 3 = -8 everywhere).
        /// </summary>
        Sub,
        /// <summary>
        /// Smaller of old and new, not set values ignored (see the NULL rule): MySql LEAST(COALESCE(old, new), COALESCE(new, old)),
        /// PostgreSql LEAST(old, new). Aggregate: MIN(NULLIF(c, default))
        /// </summary>
        Min,
        /// <summary>
        /// Larger of old and new, not set values ignored (see the NULL rule): MySql GREATEST(COALESCE(old, new), COALESCE(new, old)),
        /// PostgreSql GREATEST(old, new). Aggregate: MAX(NULLIF(c, default))
        /// </summary>
        Max,
        /// <summary>
        /// if new.cmp > old.cmp: new, if equal: old + new, else old (ex: count of the biggest win). Compares against the OLD cmp value.
        /// Aggregate: needs a window / group pass, Merged() emits it as a sub select per group (see docs)
        /// </summary>
        AddSameResetMax,
        AddSameResetMin,
        /// <summary>
        /// if new.cmp > old.cmp: new else old (ex: the time of the biggest win). Compares against the OLD cmp value.
        /// </summary>
        SetIfNewMax,
        SetIfNewMin,
        /// <summary>
        /// if new.cmp >= old.cmp: new else old
        /// </summary>
        SetIfNewOrEqualMax,
        SetIfNewOrEqualMin,
    }

    #endregion//Column level

    #region Indices

    /// <summary>
    /// An index.
    /// On a member: a single column index (or part of a named multi column index if <see cref="Name"/> is shared between members, ordered by <see cref="Order"/>).
    /// On a class: a multi column index using member names (nameof), ex: [DbIndex("ByUserTime", nameof(UserId), nameof(Time))].
    ///   Prefix a member name with '-' for a descending column, ex: "-Time".
    ///   MySql prefix lengths: "Name(16)".
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | DbAttr.Member, AllowMultiple = true, Inherited = true)]
    public sealed class DbIndexAttribute : Attribute
    {
        /// <summary>
        /// Member level index
        /// </summary>
        public DbIndexAttribute()
        {
        }

        /// <summary>
        /// Class level (multi column) index
        /// </summary>
        public DbIndexAttribute(String name, params String[] members)
        {
            Name = name;
            Members = members;
        }

        public String Name { get; set; }
        public readonly String[] Members;
        /// <summary>
        /// Order of this member in a named member level index
        /// </summary>
        public int Order { get; set; }
        public bool Unique { get; set; }
        public bool Descending { get; set; }
        /// <summary>
        /// Index method: null = provider default (BTREE), "HASH", "GIN", "GIST", "BRIN" (PostgreSql), "FULLTEXT" / "SPATIAL" (MySql).
        /// </summary>
        [DbSupport(DbTargets.MySql | DbTargets.PostgreSql | DbTargets.MsSql | DbTargets.MariaDb | DbTargets.Sqlite | DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.Partial, "index methods are provider specific, a method the database does not have is an error or ignored")]
        public String Method { get; set; }
        /// <summary>
        /// Partial index predicate, raw SQL, ex: "Deleted = false" (PostgreSql, SQL Server). MySql has no partial indexes and IGNORES it: the
        /// whole table is indexed, and a Unique index is stricter than declared (rows outside the predicate collide too). SWDB1101 marks it.
        /// </summary>
        [DbSupport(DbTargets.MySql | DbTargets.MariaDb, DbSupportLevel.None, "ignored: the whole table is indexed, with Unique the index is stricter than declared")]
        [DbSupport(DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.None, "no partial indexes")]
        public String Where { get; set; }
        /// <summary>
        /// Covering columns (PostgreSql / SQL Server INCLUDE (...)), member names. MySql IGNORES it (only slower). SWDB1101 marks it.
        /// </summary>
        [DbSupport(DbTargets.MySql | DbTargets.MariaDb, DbSupportLevel.None, "ignored: no covering columns")]
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "ignored: no covering columns")]
        [DbSupport(DbTargets.Oracle, DbSupportLevel.None, "no covering columns")]
        [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "unique indexes only")]
        public String[] Include { get; set; }
    }

    /// <summary>
    /// Short hand for [DbIndex(Unique = true)]
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | DbAttr.Member, AllowMultiple = true, Inherited = true)]
    public sealed class DbUniqueAttribute : Attribute
    {
        public DbUniqueAttribute()
        {
        }
        public DbUniqueAttribute(String name, params String[] members)
        {
            Name = name;
            Members = members;
        }
        public String Name { get; set; }
        public readonly String[] Members;
    }

    /// <summary>
    /// A full text index, MySql: FULLTEXT INDEX, PostgreSql: GIN index on to_tsvector(config, col1 || ' ' || col2),
    /// SQL Server: a full text index on a hidden computed column (col1 + ' ' + col2), populated asynchronously, not on partitioned tables.
    /// Queried using Sql.Match(...) in where expressions.
    /// Allowed on the type and on members (fields and properties).
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | DbAttr.Member, AllowMultiple = true, Inherited = true)]
    [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "needs the Full-Text Search feature, populated asynchronously, not on partitioned tables")]
    [DbSupport(DbTargets.MySql | DbTargets.MariaDb, DbSupportLevel.Partial, "not on partitioned tables")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.Partial, "an FTS5 table kept up to date by triggers (unicode61: no stemming, no stop words); a manual VACUUM can renumber the rowids of a table without an INTEGER PRIMARY KEY (then rebuild the index)")]
    [DbSupport(DbTargets.Oracle, DbSupportLevel.Partial, "Oracle Text, not transactional by default")]
    [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "the Text Search add on, updated asynchronously")]
    public sealed class DbFullTextAttribute : Attribute
    {
        public DbFullTextAttribute(String name = null, params String[] members)
        {
            Name = name ?? "FullText";
            Members = members;
        }
        public readonly String Name;
        public readonly String[] Members;
        /// <summary>
        /// PostgreSql text search config, ex: "simple", "english"
        /// </summary>
        public String Config { get; set; }
        /// <summary>
        /// MySql parser, ex: "ngram" (for CJK)
        /// </summary>
        public String Parser { get; set; }
    }

    #endregion//Indices

    #region Partitioning

    /// <summary>
    /// Default partitioning of tables of this type, see <see cref="DbPartitioning"/> for the full model (and for overriding per table).
    /// Only one partition attribute per type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public abstract class DbPartitionAttribute : Attribute
    {
        /// <summary>
        /// Create the partitioning model for this attribute.
        /// </summary>
        public abstract DbPartitioning Create();
    }

    // Time RANGE partitioning (maintained) and fixed KEY / HASH partitioning (created with the table only). Existing tables partitioned
    // another way are adopted as they are (_docs/04_Partitioning.md).

    /// <summary>
    /// Time based RANGE partitioning on a DateTime (or integer epoch) member, with automatic creation of future partitions and optional retention.
    /// Ex: [DbPartitionByTime(nameof(Time), DbTimeInterval.Month, Ahead = 3, Keep = 24)]. With an overflow partition (MySql pmax / PostgreSql
    /// DEFAULT) on every provider, see DbPartitioning.ByTime. The only maintained partitioning kind (see also DbPartitionByKey).
    /// </summary>
    [DbSupport(DbTargets.MsSql, DbSupportLevel.Partial, "overflow: false can not reject rows above the last range")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no partitioning")]
    [DbSupport(DbTargets.Db2, DbSupportLevel.Partial, "a partition is detached asynchronously before it can be dropped")]
    public sealed class DbPartitionByTimeAttribute : DbPartitionAttribute
    {
        public DbPartitionByTimeAttribute(String member, DbTimeInterval interval)
        {
            Member = member;
            Interval = interval;
        }
        public readonly String Member;
        public readonly DbTimeInterval Interval;
        /// <summary>
        /// Number of future partitions to keep created (maintenance adds new ones)
        /// </summary>
        public int Ahead { get; set; } = 2;
        /// <summary>
        /// Number of past partitions to keep, older partitions are dropped by maintenance, 0 = keep all.
        /// </summary>
        public int Keep { get; set; }
        public override DbPartitioning Create() => DbPartitioning.ByTime(Member, Interval, Ahead, Keep);
    }

    /// <summary>
    /// A fixed number of hash partitions on the members (no members = the primary key), created with the table, see DbPartitioning.ByKey.
    /// MySql / MariaDB: PARTITION BY KEY(cols) PARTITIONS n (DATA DIRECTORY per partition from the partition locations), PostgreSql: PARTITION BY
    /// HASH with n child tables. Count = 0 (default): one partition per partition location (MySqlDbParams.Partitions / PostgreSqlDbParams.Tablespaces /
    /// DbTableOptions.PartitionLocations), NOT partitioned when there are fewer than 2. Existing tables are never repartitioned.
    /// Ex: [DbPartitionByKey(nameof(MemberId))]
    /// </summary>
    [DbSupport(DbTargets.MsSql, DbSupportLevel.None, "no hash partitioning: the table is created unpartitioned")]
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no partitioning: the table is created unpartitioned")]
    [DbSupport(DbTargets.Oracle | DbTargets.Db2, DbSupportLevel.None, "not implemented: the table is created unpartitioned")]
    public sealed class DbPartitionByKeyAttribute : DbPartitionAttribute
    {
        public DbPartitionByKeyAttribute(params String[] members)
        {
            Members = members ?? [];
        }
        /// <summary>
        /// The member names (empty = the primary key)
        /// </summary>
        public readonly String[] Members;
        /// <summary>
        /// The number of partitions, 0 = one per partition location (not partitioned with fewer than 2 locations)
        /// </summary>
        public int Count { get; set; }
        public override DbPartitioning Create() => DbPartitioning.ByKey(Members, Count);
    }

    #endregion//Partitioning

}

namespace SysWeaver.Db
{
    /// <summary>
    /// Byte layout of a Guid stored in a 16 byte binary column (MySql BINARY(16)). Only needed to map onto existing data written by other code:
    /// the layer can't detect the layout from the catalog.
    /// </summary>
    public enum DbGuidFormat
    {
        /// <summary>
        /// RFC 4122 big endian (= MySql UUID_TO_BIN(x), BIN_TO_UUID), the default. Guid.CreateVersion7() values sort by time.
        /// </summary>
        Rfc4122,
        /// <summary>
        /// MySql UUID_TO_BIN(x, 1): time fields swapped (v1 uuids sort by time)
        /// </summary>
        TimeSwap,
        /// <summary>
        /// .NET Guid.ToByteArray() (mixed endian), what naive code writes
        /// </summary>
        DotNet,
    }

    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbGuidAttribute : Attribute
    {
        public DbGuidAttribute(DbGuidFormat format) => Format = format;
        public readonly DbGuidFormat Format;
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// The constructor used to create rows when reading (when a type has several), see DbTypeMap "Construction".
    /// </summary>
    [AttributeUsage(AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    public sealed class DbConstructorAttribute : Attribute
    {
    }

    /// <summary>
    /// A previous name of this column (on a member) or table (on a class). Repeat it for every rename over time, newest first:
    /// <code>
    /// [DbRenamedFrom("NickName"), DbRenamedFrom("Alias")]   // Alias -> NickName -> DisplayName
    /// public String DisplayName { get; set; }
    /// </code>
    /// What ensure does when the current name doesn't exist:
    /// - exactly one of the old names exists: the member is ADOPTED onto that column (the code works right away, no table change), and the
    ///   report has an Info with the rename fix (ALTER TABLE ... RENAME COLUMN `NickName` TO `DisplayName`: metadata only on MySql 8 / PostgreSql,
    ///   applied only with DbSchemaPolicy.RenameColumns / RenameTables);
    /// - several old names (or the current and an old one) exist: Incompatible (ambiguous, which one holds the data?), never guessed;
    /// - none exist: the normal "missing column" rules.
    /// Without it a rename looks like "DisplayName missing + NickName extra", and a Migrate policy would add an EMPTY DisplayName column.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = true)]
    public sealed class DbRenamedFromAttribute : Attribute
    {
        public DbRenamedFromAttribute(String oldName) => OldName = oldName;
        public readonly String OldName;
    }

    #region TableData (served pages)

    /// <summary>
    /// DbTableData: users may sort on this member even when no index leads with its column (the sort then reads and sorts every row that
    /// passes the filters). On the class (or struct): every member. Without it only columns that lead an index (or follow equality filtered
    /// index columns) can be sorted. A property of the row TYPE, not of a request: put it only on types whose tables stay small, or on
    /// members users always combine with a selective indexed filter (the plan check, DbTableDataOptions.MaxEstimatedRows, still applies).
    /// Dynamic tables (no row type) are always seek only.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public sealed class DbAllowSortAttribute : Attribute
    {
    }

    /// <summary>
    /// DbTableData: users may filter this member with every operation of its type (Contains, EndsWith, NotEqual ..) and a text search
    /// matches anywhere in it, even when no index can be used (the request then reads every row). On the class (or struct): every member.
    /// Without it a member only accepts the filters that seek (Equals, AnyOf, ranges, StartsWith on a column that leads an index). A property
    /// of the row TYPE, not of a request: put it only on types whose tables stay small, or on members users always combine with a selective
    /// indexed filter (the plan check, DbTableDataOptions.MaxEstimatedRows, still applies). Dynamic tables (no row type) are always seek only.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
    public sealed class DbAllowFilterAttribute : Attribute
    {
    }

    #endregion

    #region Protection

    /// <summary>
    /// The value is stored ENCRYPTED with the data protection secret of the computer (<see cref="SysWeaver.Security.DataProtection"/>, the one the
    /// UserManager uses: <see cref="SysWeaver.Security.DataProtection.GetConfigured"/>, AppInfoParams.DataProtectionSecret / DataProtectionSecretFile
    /// select a shared secret), AES-256-GCM with a key derived from the secret, <see cref="Kind"/> and the table (the default table name of the
    /// type). A leaked database (or backup) doesn't reveal the values without the secret of the machine.
    /// On <c>String</c> (its UTF-8 bytes), <c>byte[]</c>, <c>Memory&lt;byte&gt;</c>, <c>ReadOnlyMemory&lt;byte&gt;</c> and [DbBlob] members: the
    /// value is first stored as usual (compressed with a <see cref="DbBinaryHeader"/>, [DbBinary] / [DbBlob] decide how), then encrypted, in a
    /// binary column. Reads decrypt. The column is opaque: no order, range, LIKE, search or TableData filter; IS NULL works. Typed table pages
    /// show the decrypted value (debugging), unless <see cref="Hidden"/>.
    /// With <see cref="Find"/> equal values are encrypted to equal bytes, so == / != / Contains (IN) find rows (ex: a user by e-mail address).
    /// IMPORTANT: if the secret is lost the values can't be read (see DataProtection). Set <see cref="DbProtection.Protection"/> to use another one.
    /// </summary>
    [AttributeUsage(DbAttr.Member, AllowMultiple = false, Inherited = true)]
    public sealed class DbProtectAttribute : Attribute
    {
        /// <summary>
        /// Equal values are stored as equal bytes (deterministic encryption, a synthetic IV): exact == / != / Contains (IN) lookups work and the
        /// column can have an index or be unique. It reveals which rows have equal values (as a lookup hash does), nothing else. Default false
        /// (a random nonce per value: equal values look different).
        /// </summary>
        public bool Find { get; set; }

        /// <summary>
        /// The kind of value, part of the key (ex: "email"): equal values of different kinds encrypt differently. Default: the member name.
        /// Changing it makes the stored values unreadable.
        /// </summary>
        public String Kind { get; set; }

        /// <summary>
        /// Never served by table pages (DbTableData treats it like [DbSensitive]). Default false: typed table pages show the decrypted value.
        /// </summary>
        public bool Hidden { get; set; }
    }

    #endregion
}
