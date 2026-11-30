using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SysWeaver.Serialization;

namespace SysWeaver.Db
{
    /// <summary>
    /// The JSON of [DbJson] members (_docs/09_Json.md): written and read by the process' "json" serializer
    /// (<c>SerManager.Get("json")</c>: the SysWeaver serializer when it is registered, else System.Text.Json). The paths of queries follow the
    /// names and value formats THAT serializer writes: nothing is configured here.
    /// </summary>
    /// <remarks>
    /// The serializer is read once and kept (register it at startup, before the first [DbJson] use). The bundled ones write the C# member names as
    /// they are, null members as null, DateTime as ISO 8601 with the shortest fraction, Guid "d", enums as numbers.
    /// JsonNode / JsonElement / JsonDocument members are JSON already: written and read as they are.
    /// </remarks>
    public static class DbJson
    {
        static ITextSerializerType TheSerializer;

        /// <summary>
        /// The serializer of [DbJson] members: SerManager.Get("json") (read once)
        /// </summary>
        public static ITextSerializerType Serializer
            => TheSerializer ??= SerManager.Get("json") as ITextSerializerType ?? SerManager.GetText("json")
                ?? throw new InvalidOperationException("No text serializer is registered for \"json\" (SerManager)");

        internal static String Serialize<T>(T value)
        {
            try
            {
                return Serializer.ToString(value);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw new DbValidationException(String.Concat("A ", typeof(T).Name, " can't be serialized as JSON: ", ex.Message), DbValidationRule.Json, null, "?");
            }
        }

        internal static T Deserialize<T>(String json)
        {
            try
            {
                return Serializer.FromString<T>(json);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw new DbValidationException(String.Concat("The stored JSON can't be read as ", typeof(T).Name, ": ", ex.Message), DbValidationRule.Conversion, null, "?");
            }
        }

        internal static T Deserialize<T>(ReadOnlySpan<byte> json)
        {
            try
            {
                return Serializer.Create<T>(json);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw new DbValidationException(String.Concat("The stored JSON can't be read as ", typeof(T).Name, ": ", ex.Message), DbValidationRule.Conversion, null, "?");
            }
        }

        #region Types

        /// <summary>
        /// Types that are JSON already
        /// </summary>
        internal static bool IsDocumentType(Type t) => typeof(JsonNode).IsAssignableFrom(t) || t == typeof(JsonDocument) || (Nullable.GetUnderlyingType(t) ?? t) == typeof(JsonElement);

        /// <summary>
        /// Binary types (raw bytes, never an IN list)
        /// </summary>
        internal static bool IsBinaryType(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t == typeof(byte[]) || t == typeof(ReadOnlyMemory<byte>) || t == typeof(Memory<byte>);
        }

        /// <summary>
        /// True when a value of the type is a JSON scalar (a string, number or boolean): the document of a [DbJson] member of it is no object / array
        /// </summary>
        internal static bool IsScalarType(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return IsQueryable(t) || IsBinaryType(t) || t == typeof(Uri) || t == typeof(Version) || t == typeof(Half) || t == typeof(Int128) || t == typeof(UInt128);
        }

        /// <summary>
        /// The scalar types typed paths can compare
        /// </summary>
        internal static bool IsQueryable(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t.IsPrimitive || t.IsEnum || t == typeof(String) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset)
                || t == typeof(DateOnly) || t == typeof(TimeOnly) || t == typeof(Guid) || t == typeof(TimeSpan);
        }

        /// <summary>
        /// Throws NotSupportedException for types no serializer can store
        /// </summary>
        internal static void ThrowIfNotSerializable(Type type)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (t.IsPointer || t.IsByRef || t.IsByRefLike || t.IsFunctionPointer || t.ContainsGenericParameters || t == typeof(IntPtr) || t == typeof(UIntPtr) || typeof(Delegate).IsAssignableFrom(t)
                || typeof(MemberInfo).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) || typeof(System.IO.Stream).IsAssignableFrom(t)
                || typeof(System.Threading.Tasks.Task).IsAssignableFrom(t) || t == typeof(System.Threading.Tasks.ValueTask) || t == typeof(System.Threading.CancellationToken))
                throw new NotSupportedException(String.Concat("a ", t.Name, " can't be serialized"));
        }

        /// <summary>
        /// Throws NotSupportedException when a type can't be stored as JSON (by kind, or because the serializer refuses an empty value of it)
        /// </summary>
        internal static void ThrowIfNoJson<T>()
        {
            var t = typeof(T);
            ThrowIfNotSerializable(t);
            if (t.IsArray && t.GetArrayRank() > 1)
                throw new NotSupportedException("a multi dimensional array can't be serialized as JSON");
            if (IsDocumentType(t) || IsScalarType(t))
                return;
            T v = default;
            if (v is null)
            {
                if (t.IsAbstract || t.IsInterface || t.GetConstructor(Type.EmptyTypes) == null)
                    return;
                try
                {
                    v = Activator.CreateInstance<T>();
                }
                catch (Exception)
                {
                    return;
                }
            }
            try
            {
                Serializer.ToString(v);
            }
            catch (NotSupportedException)
            {
                throw;
            }
            catch (Exception)
            {
                // only a refused TYPE is an error here (an empty value may be one its own code can't write)
            }
        }

        #endregion//Types

        #region Names

        sealed class Names
        {
            /// <summary>
            /// The member names an empty object was written with (null = it couldn't be written)
            /// </summary>
            public HashSet<String> Written;
        }

        static readonly ConcurrentDictionary<(ITextSerializerType, Type), Names> NameCache = new();

        sealed class NullProbe
        {
            public String A { get; set; }
        }

        static readonly ConditionalWeakTable<ITextSerializerType, Object> WritesNullCache = new();

        /// <summary>
        /// The serializer writes null members (a member that is not in the written names is not stored at all)
        /// </summary>
        static bool WritesNull(ITextSerializerType ser) => (bool)WritesNullCache.GetValue(ser, static s => s.ToString(new NullProbe()).Contains("null", StringComparison.Ordinal));

        /// <summary>
        /// The JSON property name the serializer stores a member under; null when it doesn't store it ([JsonIgnore], get-only ...)
        /// </summary>
        public static String PropertyName(MemberInfo member) => PropertyName(member, Serializer);

        internal static String PropertyName(MemberInfo member, ITextSerializerType ser)
        {
            ArgumentNullException.ThrowIfNull(member);
            var t = member.ReflectedType ?? member.DeclaringType;
            var written = t == null ? null : NameCache.GetOrAdd((ser, t), static k => Probe(k.Item1, k.Item2)).Written;
            var declared = DeclaredName(member, out var ignored);
            if (written == null)
                return ser is NetJsonSerializer ? ignored ? null : declared ?? member.Name : member.Name;
            if (written.Contains(member.Name))
                return member.Name;
            if (declared != null && written.Contains(declared))
                return declared;
            var camel = JsonNamingPolicy.CamelCase.ConvertName(member.Name);
            if (written.Contains(camel))
                return camel;
            return ignored || WritesNull(ser) ? null : declared ?? member.Name;
        }

        /// <summary>
        /// The name an attribute gives the member (JsonPropertyName, JsonProperty, DataMember: a String property Name / PropertyName)
        /// </summary>
        static String DeclaredName(MemberInfo member, out bool ignored)
        {
            ignored = false;
            String name = null;
            foreach (var a in Attribute.GetCustomAttributes(member, true))
            {
                var t = a.GetType();
                if (t.Name is "JsonIgnoreAttribute" or "IgnoreDataMemberAttribute")
                    ignored = true;
                if (name == null && t.Name is "JsonPropertyNameAttribute" or "JsonPropertyAttribute" or "DataMemberAttribute")
                    name = (t.GetProperty("PropertyName") ?? t.GetProperty("Name"))?.GetValue(a) as String;
            }
            return name;
        }

        static readonly MethodInfo ToStringMethod = typeof(ITextSerializer).GetMethod(nameof(ITextSerializer.ToString), 1, [Type.MakeGenericMethodParameter(0), typeof(SerializerOptions)]);

        static Names Probe(ITextSerializerType ser, Type t)
        {
            var r = new Names();
            if (t.IsInterface || t.IsAbstract || t.ContainsGenericParameters || IsScalarType(t))
                return r;
            try
            {
                var o = t.IsValueType || t.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(t) : RuntimeHelpers.GetUninitializedObject(t);
                var text = (String)ToStringMethod.MakeGenericMethod(t).Invoke(ser, [o, SerializerOptions.Compact]);
                using var d = JsonDocument.Parse(text);
                if (d.RootElement.ValueKind != JsonValueKind.Object)
                    return r;
                var w = new HashSet<String>(StringComparer.Ordinal);
                foreach (var p in d.RootElement.EnumerateObject())
                    w.Add(p.Name);
                r.Written = w;
            }
            catch (Exception)
            {
                // a type that can't be created / written empty: names by the rules of the bundled serializers
            }
            return r;
        }

        static readonly ConcurrentDictionary<(ITextSerializerType, Type), bool> EnumNames = new();

        /// <summary>
        /// True when the serializer writes an enum as its name
        /// </summary>
        internal static bool EnumsAsNames(Type t) => EnumNames.GetOrAdd((Serializer, t), static k =>
        {
            try
            {
                var s = (String)ToStringMethod.MakeGenericMethod(k.Item2).Invoke(k.Item1, [Enum.ToObject(k.Item2, 0), SerializerOptions.Compact]);
                return s.Length > 0 && s[0] == '"';
            }
            catch (Exception)
            {
                return false;
            }
        });

        #endregion//Names

        #region Value formats

        /// <summary>
        /// The text a scalar has inside a document (the value of a Set / an element of Contains): what the serializer writes, without the quotes;
        /// a DateTime as UTC; null for null
        /// </summary>
        internal static String StoredText<T>(T value) => value switch
        {
            null => null,
            String s => s,
            DateTime d => Unquote(Serializer.ToString(d.Kind switch
            {
                DateTimeKind.Local => d.ToUniversalTime(),
                DateTimeKind.Unspecified => DateTime.SpecifyKind(d, DateTimeKind.Utc),
                _ => d,
            })),
            DateTimeOffset o => Unquote(Serializer.ToString(o)),
            DateOnly d => Unquote(Serializer.ToString(d)),
            TimeOnly t => Unquote(Serializer.ToString(t)),
            Guid g => Unquote(Serializer.ToString(g)),
            TimeSpan t => Unquote(Serializer.ToString(t)),
            char c => c.ToString(),
            Enum e => Unquote(TextSerTools.ToStringWithoutType(Serializer, e)),
            _ => Unquote(Serializer.ToString(value)),
        };

        /// <summary>
        /// The text a path is compared with: the stored text, a DateTime without the trailing Z (the SQL side removes it too: the shortest
        /// fractions then compare in time order)
        /// </summary>
        internal static String CompareText<T>(T value)
        {
            var s = StoredText(value);
            return s != null && s.Length > 0 && s[^1] == 'Z' && value is DateTime ? s.Substring(0, s.Length - 1) : s;
        }

        /// <summary>
        /// The UTC date time a DateTimeOffset path is compared with
        /// </summary>
        internal static DateTime? Instant(DateTimeOffset? value) => value?.UtcDateTime;

        static String Unquote(String s)
        {
            if (s == null || s.Length < 2 || s[0] != '"')
                return s;
            return s.Contains('\\') ? JsonSerializer.Deserialize<String>(s) : s.Substring(1, s.Length - 2);
        }

        /// <summary>
        /// A scalar from its text inside a document (a projected path); a DateTime is UTC
        /// </summary>
        internal static T FromText<T>(String text)
        {
            var v = Deserialize<T>(JsonSerializer.Serialize(text));
            if (typeof(T) == typeof(DateTime))
                return (T)(Object)ToUtc((DateTime)(Object)v);
            if (typeof(T) == typeof(DateTime?))
                return (T)(Object)(DateTime?)ToUtc((DateTime)(Object)v);
            return v;
        }

        static DateTime ToUtc(DateTime d) => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);

        #endregion//Value formats

        /// <summary>
        /// Client side checks of a raw JSON document ([DbJson(Raw = true)] String) before it is sent: well formed, an object or array at the top
        /// (one rule on every server: the SQL Server json type rejects scalars), no U+0000 in strings (PostgreSql rejects it). Returns the problem,
        /// null when the document is fine. One pass, no allocation for documents up to 64 KB (pooled buffer above).
        /// </summary>
        public static String Check(String json)
        {
            if (json == null)
                return null;
            var max = Encoding.UTF8.GetMaxByteCount(json.Length);
            byte[] rented = null;
            Span<byte> buf = max <= 1024 ? stackalloc byte[1024] : (rented = ArrayPool<byte>.Shared.Rent(max));
            try
            {
                var n = Encoding.UTF8.GetBytes(json, buf);
                var r = new Utf8JsonReader(buf.Slice(0, n), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
                if (!r.Read())
                    return "the document is empty";
                if (r.TokenType != JsonTokenType.StartObject && r.TokenType != JsonTokenType.StartArray)
                    return "a document must be an object or an array (not a " + r.TokenType.ToString() + ")";
                do
                {
                    if (r.TokenType is JsonTokenType.String or JsonTokenType.PropertyName && (r.ValueIsEscaped ? r.GetString().Contains('\0') : r.ValueSpan.IndexOf((byte)0) >= 0))
                        return "a string contains U+0000";
                }
                while (r.Read());
                return null;
            }
            catch (JsonException ex)
            {
                return "invalid JSON: " + ex.Message;
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// [DbJson]: T &lt;-&gt; JSON text, by the process' "json" serializer (<see cref="DbJson.Serializer"/>)
    /// </summary>
    internal sealed class DbJsonConverter<T> : DbValueConverter<T, String>, IDbCodec, IDbUtf8Read<T>
    {
        public static readonly DbJsonConverter<T> Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Json, Custom: DbJson.IsScalarType(typeof(T)) ? DbColumnType.JsonScalar : null);
        public override String ToProvider(T value) => DbJson.Serialize(value);
        public override T FromProvider(String value) => value == null ? default : DbJson.Deserialize<T>(value);
        public T FromUtf8(ReadOnlySpan<byte> utf8) => DbJson.Deserialize<T>(utf8);
        public T FromText(String text) => FromProvider(text);
        public void Resolve() => DbJson.ThrowIfNoJson<T>();
        public bool Opaque => false;
        public String Format => "json";
    }

    /// <summary>
    /// [DbJson] on a memory: the base64 string a byte[] is
    /// </summary>
    internal sealed class DbJsonMemoryConverter : DbValueConverter<ReadOnlyMemory<byte>, String>, IDbCodec
    {
        public static readonly DbJsonMemoryConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Json, Custom: DbColumnType.JsonScalar);
        public override String ToProvider(ReadOnlyMemory<byte> value) => DbJson.Serialize(DbCodecs.Exact(value));
        public override ReadOnlyMemory<byte> FromProvider(String value) => DbJson.Deserialize<byte[]>(value);
        public void Resolve()
        {
        }
        public bool Opaque => false;
        public String Format => "json";
    }

    /// <summary>
    /// [DbJson] on a memory: the base64 string a byte[] is
    /// </summary>
    internal sealed class DbJsonWritableMemoryConverter : DbValueConverter<Memory<byte>, String>, IDbCodec
    {
        public static readonly DbJsonWritableMemoryConverter Instance = new();
        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Json, Custom: DbColumnType.JsonScalar);
        public override String ToProvider(Memory<byte> value) => DbJson.Serialize(DbCodecs.Exact(value));
        public override Memory<byte> FromProvider(String value) => DbJson.Deserialize<byte[]>(value);
        public void Resolve()
        {
        }
        public bool Opaque => false;
        public String Format => "json";
    }

    /// <summary>
    /// [DbJson] on JsonNode / JsonObject / JsonArray / JsonValue / JsonElement / JsonDocument: the document as it is
    /// </summary>
    internal sealed class DbJsonDocumentConverter<T> : DbValueConverter<T, String>, IDbCodec
    {
        public static readonly DbJsonDocumentConverter<T> Instance = new();

        public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Json);

        public override String ToProvider(T value)
        {
            var s = value switch
            {
                JsonNode n => n.ToJsonString(),
                JsonDocument d => d.RootElement.GetRawText(),
                JsonElement e => e.ValueKind == JsonValueKind.Undefined ? throw new DbValidationException("A JsonElement without a value can't be written", DbValidationRule.Json, null, "?") : e.GetRawText(),
                _ => throw new InvalidOperationException(typeof(T).Name),
            };
            if (DbJson.Check(s) is { } problem)
                throw new DbValidationException(String.Concat(typeof(T).Name, ": ", problem), DbValidationRule.Json, null, "?");
            return s;
        }

        public override T FromProvider(String value)
        {
            if (value == null)
                return default;
            if (typeof(T) == typeof(JsonDocument))
                return (T)(Object)JsonDocument.Parse(value);
            if (typeof(T) == typeof(JsonElement))
            {
                using var d = JsonDocument.Parse(value);
                return (T)(Object)d.RootElement.Clone();
            }
            return (T)(Object)JsonNode.Parse(value);
        }

        public void Resolve()
        {
        }

        public bool Opaque => false;

        public String Format => "json";
    }
}
