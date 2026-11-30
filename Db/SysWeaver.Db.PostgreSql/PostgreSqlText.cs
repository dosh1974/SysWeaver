using System;
using System.Data.Common;
using System.Reflection;
using Npgsql;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// Text column reads without a string per row for repeating values: the UTF-8 bytes of the current row's column are copied into a small
    /// per thread buffer and looked up in the column's <see cref="DbTextCache"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike MySqlConnector, Npgsql needs no internals here: <see cref="NpgsqlDataReader.GetBytes"/> copies the raw value of ANY column (no type
    /// check), and the value of text / varchar / bpchar / name is its text in the client encoding, which is always UTF-8 (the provider never sets
    /// another <c>Encoding</c>; the text and binary formats of these types are the same bytes). The column type is checked by OID per read (a field
    /// of the row description, no allocation): jsonb (a version byte first), citext (an extension type without a fixed OID) and every other type
    /// that reads as a string go through <c>GetString</c>.
    /// </para>
    /// <para>
    /// A NULL value throws (GetBytes on NULL is an InvalidCastException), like GetString: the NOT NULL fast path of the compiled readers relies on it.
    /// </para>
    /// </remarks>
    internal static class PostgreSqlText
    {
        /// <summary>
        /// Type OIDs whose value bytes are the UTF-8 text: name, text, bpchar, varchar
        /// </summary>
        const uint Name = 19, Text = 25, BpChar = 1042, VarChar = 1043;

        /// <summary>
        /// The longest value looked up (DbTextCache never caches longer values: GetString reads them)
        /// </summary>
        const int MaxBytes = SpanStringCache.MaxLength * 4;

        /// <summary>
        /// json (the text), jsonb (binary format: a version byte, then the text)
        /// </summary>
        const uint Json = 114, Jsonb = 3802;

        /// <summary>
        /// Documents up to this size are read through a pooled buffer
        /// </summary>
        const int MaxPooled = 1 << 20;

        /// <summary>
        /// <see cref="ReadUtf8"/> for the compiled row readers
        /// </summary>
        internal static readonly MethodInfo Utf8Method = typeof(PostgreSqlText).GetMethod(nameof(ReadUtf8), BindingFlags.Public | BindingFlags.Static);

        /// <summary>
        /// A non NULL json / jsonb / text column from its UTF-8 bytes
        /// </summary>
        public static T ReadUtf8<T>(DbDataReader r, int ordinal, IDbUtf8Read<T> conv)
        {
            if (r is NpgsqlDataReader n && n.GetDataTypeOID(ordinal) is var oid && oid is Jsonb or Json or Text or VarChar)
            {
                var len = n.GetBytes(ordinal, 0, null, 0, 0);
                var skip = oid == Jsonb ? 1 : 0;
                if (len > skip && len <= MaxPooled)
                {
                    var b = System.Buffers.ArrayPool<byte>.Shared.Rent((int)len);
                    try
                    {
                        var got = (int)n.GetBytes(ordinal, 0, b, 0, (int)len);
                        if (got == len && (skip == 0 || b[0] == 1))
                            return conv.FromUtf8(new ReadOnlySpan<byte>(b, skip, got - skip));
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(b);
                    }
                }
            }
            return conv.FromText(r.GetString(ordinal));
        }

        [ThreadStatic]
        static byte[] Buffer;

        /// <summary>
        /// <see cref="Read"/> for the compiled row readers
        /// </summary>
        internal static readonly MethodInfo ReadMethod = typeof(PostgreSqlText).GetMethod(nameof(Read), BindingFlags.Public | BindingFlags.Static);

        /// <summary>
        /// The string of a non NULL text column (the compiled readers test IsDBNull first, or rely on the throw of a NULL value)
        /// </summary>
        public static String Read(DbDataReader r, int ordinal, DbTextCache cache)
        {
            if (r is NpgsqlDataReader n && n.GetDataTypeOID(ordinal) is Text or VarChar or BpChar or Name)
            {
                var len = n.GetBytes(ordinal, 0, null, 0, 0);
                if (len <= MaxBytes)
                {
                    var b = Buffer ??= new byte[MaxBytes];
                    var got = (int)n.GetBytes(ordinal, 0, b, 0, (int)len);
                    return cache.Get(new ReadOnlySpan<byte>(b, 0, got));
                }
            }
            return r.GetString(ordinal);
        }
    }
}
