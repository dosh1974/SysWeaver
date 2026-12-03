using System;
using System.Reflection;

namespace SysWeaver.Db
{
    // How a member is stored (_docs/11_Types.md): primitives natively, binary data compressed, objects only with an attribute ([DbJson] / [DbBlob])
    internal static partial class DbMapping
    {
        /// <summary>
        /// The column type of binary data: [DbLength(n)] is the stored size (header included), a fixed length is the value: n + 1 with the header
        /// </summary>
        static DbColumnType Binary(DbLengthAttribute len, bool headered = true) => len == null || len.Length == int.MaxValue
            ? new DbColumnType(DbTypeKind.Blob, len?.Length ?? 0)
            : len.Fixed ? new DbColumnType(DbTypeKind.FixedBinary, headered ? len.Length + 1 : len.Length) : new DbColumnType(DbTypeKind.Binary, len.Length);

        /// <summary>
        /// The column type of a [DbJson] member (null = it has no [DbJson])
        /// </summary>
        static DbColumnType? Json(MemberInfo info, Type t)
        {
            var json = (DbJsonAttribute)Attribute.GetCustomAttribute(info, typeof(DbJsonAttribute), true);
            if (json == null)
                return null;
            return new DbColumnType(DbTypeKind.Json, Custom: !json.Raw && DbJson.IsScalarType(t) ? DbColumnType.JsonScalar : null);
        }

        /// <summary>
        /// A type the servers store as it is (numbers, text, dates, Guid, enums) or binary data
        /// </summary>
        public static bool IsNative(Type t) => OfClr(t).Kind != DbTypeKind.Default;

        /// <summary>
        /// The member is a column by its type, or because an attribute says how it is stored: an object without one is no column
        /// </summary>
        public static bool IsColumn(MemberInfo info, Type type)
        {
            if (IsNative(type))
                return true;
            foreach (var a in Attribute.GetCustomAttributes(info, true))
                if (a is DbJsonAttribute or DbBinaryAttribute or DbConverterAttribute or DbTypeAttribute or DbColumnAttribute or DbKeyAttribute or DbComputedAttribute)
                    return true;
            return false;
        }

        /// <summary>
        /// The converter of how a member is stored: [DbConverter], [DbJson], binary data (default zstd), [DbBlob]; conv for the rest
        /// </summary>
        public static IDbValueConverter Codec(MemberInfo info, Type type, in DbColumnType dbType, IDbValueConverter conv)
        {
            var a = (DbConverterAttribute)Attribute.GetCustomAttribute(info, typeof(DbConverterAttribute), true);
            if (a != null)
                return (IDbValueConverter)Activator.CreateInstance(a.ConverterType);
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (dbType.Kind == DbTypeKind.Json)
            {
                // a String is the raw document when stated (also [DbType(DbTypeKind.Json)] without [DbJson])
                if (t == typeof(String) && ((DbJsonAttribute)Attribute.GetCustomAttribute(info, typeof(DbJsonAttribute), true))?.Raw != false)
                    return conv;
                if (t == typeof(ReadOnlyMemory<byte>))
                    return DbJsonMemoryConverter.Instance;
                if (t == typeof(Memory<byte>))
                    return DbJsonWritableMemoryConverter.Instance;
                var ct = DbJson.IsDocumentType(t) ? typeof(DbJsonDocumentConverter<>) : typeof(DbJsonConverter<>);
                return (IDbValueConverter)ct.MakeGenericType(t).GetField("Instance").GetValue(null);
            }
            // (both [DbBlob] and [DbBinary]: an error when the table is bound, see Problem)
            var bins = Attribute.GetCustomAttributes(info, typeof(DbBinaryAttribute), true);
            var bin = bins.Length == 0 ? null : (DbBinaryAttribute)bins[0];
            // a computed column is written by the server: its raw bytes (no header, never compressed)
            var computed = Attribute.IsDefined(info, typeof(DbComputedAttribute), true);
            var comp = bin != null ? bin.Compressor : computed ? null : DbBinaryAttribute.DefaultCompressor;
            var level = bin?.Level ?? DbBinaryAttribute.DefaultLevel;
            var prot = (DbProtectAttribute)Attribute.GetCustomAttribute(info, typeof(DbProtectAttribute), true);
            IDbValueConverter codec = null;
            if (t == typeof(byte[]))
                codec = computed ? null : new DbArrayCodec(info.Name, dbType, comp, level);
            else if (t == typeof(ReadOnlyMemory<byte>))
                codec = new DbReadOnlyMemoryCodec(info.Name, dbType, comp, level, computed);
            else if (t == typeof(Memory<byte>))
                codec = new DbMemoryCodec(info.Name, dbType, comp, level, computed);
            else if (t == typeof(String) && ((bin != null && bin is not DbBlobAttribute) || prot != null))
                codec = new DbStringCodec(info.Name, dbType, comp, level);
            else if (bin is DbBlobAttribute blob)
                codec = (IDbValueConverter)Activator.CreateInstance(typeof(DbBlobCodec<>).MakeGenericType(t), info.Name, dbType, blob.Serializer, comp, level);
            if (codec == null)
                return conv;
            // [DbProtect]: the stored form is encrypted, the key from the kind and the default table name of the type (stable for every table of it)
            if (prot != null && codec is IDbProtectable p)
                p.Protect(String.IsNullOrEmpty(prot.Kind) ? info.Name : prot.Kind, ProtectTable(info.ReflectedType ?? info.DeclaringType), prot.Find, prot.Hidden);
            return codec;
        }

        /// <summary>
        /// The table part of the key of a [DbProtect] member: the [DbTable] name of the type (no schema), else the type name
        /// </summary>
        static String ProtectTable(Type t)
        {
            var a = (DbTableAttribute)Attribute.GetCustomAttribute(t, typeof(DbTableAttribute), true);
            return String.IsNullOrEmpty(a?.Name) ? t.Name : a.Name;
        }

        /// <summary>
        /// What is wrong with how a member is stored (null = nothing): reported when a table of the type is bound
        /// </summary>
        public static String Problem(DbMember m)
        {
            var info = m.Info;
            var t = m.UnderlyingType;
            var json = (DbJsonAttribute)Attribute.GetCustomAttribute(info, typeof(DbJsonAttribute), true);
            var bins = Attribute.GetCustomAttributes(info, typeof(DbBinaryAttribute), true);
            if (json != null && bins.Length > 0)
                return "has both [DbJson] and [DbBlob] / [DbBinary]: use one";
            if (bins.Length > 1)
                return "has both [DbBlob] and [DbBinary]: use one";
            if (json != null && json.Raw && t != typeof(String))
                return "has [DbJson(Raw = true)]: only a String can hold a raw document";
            if (Attribute.IsDefined(info, typeof(DbRoundtripAttribute), true))
            {
                if (DbRoundtrip.Conflict(info) is { } other)
                    return String.Concat("has [DbRoundtrip] and ", other, ": both state how the value is stored, use one");
                if (Attribute.IsDefined(info, typeof(DbComputedAttribute), true))
                    return "has [DbRoundtrip] and [DbComputed]: the server computes the value in its own type, remove [DbRoundtrip]";
            }
            if (bins.Length == 1 && bins[0] is not DbBlobAttribute && !DbJson.IsBinaryType(t) && t != typeof(String))
                return String.Concat("has [DbBinary] but is a ", t.Name, ": it is for byte[], Memory<byte>, ReadOnlyMemory<byte> and String (its UTF-8 bytes) (use [DbBlob] or [DbJson])");
            if (Attribute.IsDefined(info, typeof(DbProtectAttribute), true))
            {
                if (json != null)
                    return "has [DbProtect] and [DbJson]: an encrypted document can't be queried, use [DbBlob] (or drop [DbProtect])";
                if (Attribute.IsDefined(info, typeof(DbComputedAttribute), true))
                    return "has [DbProtect] and [DbComputed]: the server computes the value, it can't be encrypted";
                if (!(m.Converter is IDbProtectable { Protected: true }))
                    return String.Concat("has [DbProtect] but is a ", t.Name, ": it is for String, byte[], Memory<byte>, ReadOnlyMemory<byte> and [DbBlob] members");
            }
            if (m.Converter is not IDbCodec codec)
                return null;
            try
            {
                codec.Resolve();
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is InvalidOperationException)
            {
                return String.Concat("can't be stored: ", ex.Message);
            }
            if (!codec.Opaque)
                return null;
            if (m.IsKey)
                return String.Concat("is a key but stored as ", codec.Format, ": such bytes can't be compared (a binary key: [DbBinary(Compressor = null)])");
            if (m.DbType.Kind == DbTypeKind.FixedBinary)
                return String.Concat("has a fixed length but is stored as ", codec.Format, ": such bytes have no fixed length (use [DbBinary(Compressor = null)] or no fixed length)");
            return null;
        }
    }
}
