using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using SysWeaver.Compression;
using SysWeaver.Serialization;

namespace SysWeaver.Db
{
    /// <summary>
    /// The one byte header of stored binary data ([DbBinary] with a compressor, [DbBlob], a String with [DbBinary]): how the bytes after it are
    /// stored. A read decodes by the header, whatever compressor the member declares (the declaration only decides how new values are written),
    /// so the compressor of a member can change without rewriting the table. A value that doesn't get smaller when compressed is stored
    /// uncompressed (faster to read). [DbBinary(Compressor = null)] is never compressed: header 1 + the bytes (comparable: keys, hashes, order).
    /// </summary>
    public static class DbBinaryHeader
    {
        /// <summary> An empty value (the header is the only byte) </summary>
        public const byte Empty = 0;
        /// <summary> The bytes after the header are the value </summary>
        public const byte Uncompressed = 1;
        /// <summary> deflate (raw, RFC 1951) </summary>
        public const byte Deflate = 2;
        /// <summary> brotli ("br") </summary>
        public const byte Brotli = 3;
        /// <summary> zstd </summary>
        public const byte Zstd = 4;
        /// <summary> gzip </summary>
        public const byte Gzip = 5;

        /// <summary>
        /// The header of a compressor name ("deflate", "br", "zstd", "gzip"); ArgumentException for any other
        /// </summary>
        public static byte Of(String compressor) => compressor switch
        {
            "deflate" => Deflate,
            "br" => Brotli,
            "zstd" => Zstd,
            "gzip" => Gzip,
            _ => throw new ArgumentException(String.Concat("The compressor \"", compressor, "\" has no binary header id (use \"zstd\", \"br\", \"gzip\" or \"deflate\", or Compressor = null for raw bytes)")),
        };

        /// <summary>
        /// The compressor name of a header (null for Empty / Uncompressed / an unknown value)
        /// </summary>
        public static String NameOf(byte header) => header switch
        {
            Deflate => "deflate",
            Brotli => "br",
            Zstd => "zstd",
            Gzip => "gzip",
            _ => null,
        };

        /// <summary>
        /// The stored form of bytes: the header and the compressed bytes, or the uncompressed bytes when compressing doesn't make them smaller
        /// </summary>
        public static byte[] Encode(ReadOnlySpan<byte> data, String compressor = DbBinaryAttribute.DefaultCompressor, CompEncoderLevels level = DbBinaryAttribute.DefaultLevel)
            => DbCodecs.Encode(data, String.IsNullOrEmpty(compressor) ? null : DbCodecs.Compressor(compressor), String.IsNullOrEmpty(compressor) ? Uncompressed : Of(compressor), level);

        /// <summary>
        /// The bytes of a stored form (any header)
        /// </summary>
        public static byte[] Decode(ReadOnlySpan<byte> stored) => DbCodecs.Decode(stored);
    }

    /// <summary>
    /// The data protection of [DbProtect] members (one per process, like the secrets themselves)
    /// </summary>
    public static class DbProtection
    {
        static SysWeaver.Security.DataProtection TheProtection;
        static readonly Object Lock = new();

        /// <summary>
        /// The data protection [DbProtect] members are encrypted with. Default (on first use): <see cref="SysWeaver.Security.DataProtection.GetConfigured"/>,
        /// the secret the UserManager uses (AppInfoParams.DataProtectionSecret / DataProtectionSecretFile select a shared one, created when missing).
        /// Set it at startup to use another one (ex: tests: <c>new DataProtection(secretBytes)</c>); every Database of the process uses it.
        /// </summary>
        public static SysWeaver.Security.DataProtection Protection
        {
            get
            {
                var p = Volatile.Read(ref TheProtection);
                if (p != null)
                    return p;
                lock (Lock)
                    return TheProtection ??= SysWeaver.Security.DataProtection.GetConfigured(true);
            }
            set
            {
                lock (Lock)
                    TheProtection = value;
            }
        }
    }

    /// <summary>
    /// The compressors and serializers members are stored with, by name: resolved through CompManager / SerManager on first use and kept for the
    /// life of the process (register plug-ins at startup).
    /// </summary>
    internal static class DbCodecs
    {
        /// <summary>
        /// The stored form of bytes with the header (see <see cref="DbBinaryHeader"/>): empty = the header only, compressed when that is smaller
        /// </summary>
        public static byte[] Encode(ReadOnlySpan<byte> data, ICompType comp, byte header, CompEncoderLevels level)
        {
            if (data.IsEmpty)
                return [DbBinaryHeader.Empty];
            if (comp != null)
            {
                var c = comp.GetCompressed(data, level).Span;
                if (c.Length < data.Length)
                {
                    var r = GC.AllocateUninitializedArray<byte>(c.Length + 1);
                    r[0] = header;
                    c.CopyTo(r.AsSpan(1));
                    return r;
                }
            }
            var u = GC.AllocateUninitializedArray<byte>(data.Length + 1);
            u[0] = DbBinaryHeader.Uncompressed;
            data.CopyTo(u.AsSpan(1));
            return u;
        }

        /// <summary>
        /// The compressor of a header (null for Empty / Uncompressed); InvalidDataException for an unknown header
        /// </summary>
        static ICompType HeaderComp(byte header) => header switch
        {
            DbBinaryHeader.Empty or DbBinaryHeader.Uncompressed => null,
            _ => DbBinaryHeader.NameOf(header) is { } n ? Compressor(n) : throw new System.IO.InvalidDataException(String.Concat("unknown binary header ", header.ToString(CultureInfo.InvariantCulture))),
        };

        /// <summary>
        /// The bytes of a stored form with a header (zero stored bytes: empty)
        /// </summary>
        public static byte[] Decode(ReadOnlySpan<byte> stored)
        {
            if (stored.Length <= 1)
            {
                if (stored.IsEmpty || stored[0] == DbBinaryHeader.Empty)
                    return Array.Empty<byte>();
                throw new System.IO.InvalidDataException(String.Concat("a single byte of header ", stored[0].ToString(CultureInfo.InvariantCulture), " (only an empty value has no data)"));
            }
            var h = stored[0];
            if (h == DbBinaryHeader.Empty)
                throw new System.IO.InvalidDataException("an empty value with data after the header");
            var comp = HeaderComp(h);
            return comp == null ? stored.Slice(1).ToArray() : Decompress(stored.Slice(1), comp);
        }

        /// <summary>
        /// The text of a stored form with a header (UTF-8, decompressed through pooled memory)
        /// </summary>
        public static String DecodeString(ReadOnlySpan<byte> stored)
        {
            if (stored.Length <= 1)
            {
                Decode(stored);
                return String.Empty;
            }
            var h = stored[0];
            if (h == DbBinaryHeader.Empty)
                throw new System.IO.InvalidDataException("an empty value with data after the header");
            var comp = HeaderComp(h);
            var data = stored.Slice(1);
            if (comp == null)
                return System.Text.Encoding.UTF8.GetString(data);
            if (ZstdSize(data, out var size))
            {
                var b = RentScratch(size, ref Scratch2);
                try
                {
                    if (DecompressExact(data, comp, b.AsSpan(0, size)))
                        return System.Text.Encoding.UTF8.GetString(b, 0, size);
                }
                finally
                {
                    ReturnScratch(b, ref Scratch2);
                }
            }
            using var mem = comp.GetUnmanagedDecompressed(data);
            return System.Text.Encoding.UTF8.GetString(mem.Memory.Span);
        }

        /// <summary>
        /// Deserialize a stored form with a header
        /// </summary>
        public static T DeserializeHeadered<T>(ReadOnlySpan<byte> stored, ISerializerType ser)
        {
            if (stored.Length <= 1)
            {
                Decode(stored);
                return ser.Create<T>(ReadOnlySpan<byte>.Empty);
            }
            var h = stored[0];
            if (h == DbBinaryHeader.Empty)
                throw new System.IO.InvalidDataException("an empty value with data after the header");
            var comp = HeaderComp(h);
            return comp == null ? ser.Create<T>(stored.Slice(1)) : Deserialize<T>(stored.Slice(1), comp, ser);
        }

        static readonly ConcurrentDictionary<String, ICompType> Compressors = new(StringComparer.Ordinal);
        static readonly ConcurrentDictionary<String, ISerializerType> Serializers = new(StringComparer.Ordinal);

        /// <summary>
        /// CompManager.GetFromHttp, else CompManager.GetFromExt; null for null / empty (uncompressed); ArgumentException for an unknown name
        /// </summary>
        public static ICompType Compressor(String name)
        {
            if (String.IsNullOrEmpty(name))
                return null;
            if (Compressors.TryGetValue(name, out var c))
                return c;
            c = CompManager.GetFromHttp(name) ?? CompManager.GetFromExt(name)
                ?? throw new ArgumentException(String.Concat("Unknown compressor \"", name, "\" (no CompManager type has that http code or file extension)"));
            return Compressors.GetOrAdd(name, c);
        }

        /// <summary>
        /// SerManager.Get; ArgumentException for an unknown name
        /// </summary>
        public static ISerializerType Serializer(String name)
        {
            if (String.IsNullOrEmpty(name))
                throw new ArgumentException("A blob needs a serializer name, ex: \"json\"");
            if (Serializers.TryGetValue(name, out var s))
                return s;
            s = SerManager.Get(name) ?? throw new ArgumentException(String.Concat("Unknown serializer \"", name, "\" (not registered in SerManager)"));
            return Serializers.GetOrAdd(name, s);
        }

        /// <summary>
        /// Compressed bytes as an array of the exact size (an empty value is stored as zero bytes)
        /// </summary>
        public static byte[] Compress(ReadOnlySpan<byte> data, ICompType comp, CompEncoderLevels level)
        {
            if (data.IsEmpty)
                return Array.Empty<byte>();
            return Exact(comp.GetCompressed(data, level));
        }

        /// <summary>
        /// The array of a memory when it is exactly the array, else a copy
        /// </summary>
        public static byte[] Exact(ReadOnlyMemory<byte> m)
        {
            if (m.IsEmpty)
                return Array.Empty<byte>();
            if (MemoryMarshal.TryGetArray(m, out var seg) && seg.Offset == 0 && seg.Count == seg.Array.Length)
                return seg.Array;
            return m.ToArray();
        }

        /// <summary>
        /// The decompressed bytes as an array of the exact size
        /// </summary>
        public static byte[] Decompress(ReadOnlySpan<byte> data, ICompType comp)
        {
            if (data.IsEmpty)
                return Array.Empty<byte>();
            if (ZstdSize(data, out var size))
            {
                var r = GC.AllocateUninitializedArray<byte>(size);
                if (DecompressExact(data, comp, r))
                    return r;
            }
            return comp.GetDecompressedArray(data);
        }

        /// <summary>
        /// Decompress and deserialize (through pooled memory)
        /// </summary>
        public static T Deserialize<T>(ReadOnlySpan<byte> data, ICompType comp, ISerializerType ser)
        {
            if (comp == null || data.IsEmpty)
                return ser.Create<T>(data);
            if (ZstdSize(data, out var size))
            {
                var b = RentScratch(size, ref Scratch2);
                try
                {
                    if (DecompressExact(data, comp, b.AsSpan(0, size)))
                        return ser.Create<T>(new ReadOnlySpan<byte>(b, 0, size));
                }
                finally
                {
                    ReturnScratch(b, ref Scratch2);
                }
            }
            using var mem = comp.GetUnmanagedDecompressed(data);
            return ser.Create<T>(mem.Memory);
        }

        /// <summary>
        /// Buffers of this thread for the values of a row (used within one call: never across an await); larger values and nested uses are pooled
        /// </summary>
        [ThreadStatic]
        internal static byte[] Scratch1;

        [ThreadStatic]
        static byte[] Scratch2;

        const int MaxScratch = 64 * 1024;

        internal static byte[] RentScratch(int size, ref byte[] scratch)
        {
            var b = scratch;
            if (b != null && b.Length >= size)
            {
                scratch = null;
                return b;
            }
            return size <= MaxScratch ? GC.AllocateUninitializedArray<byte>(Math.Max(1024, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)size))) : ArrayPool<byte>.Shared.Rent(size);
        }

        internal static void ReturnScratch(byte[] b, ref byte[] scratch)
        {
            if (b.Length > MaxScratch)
                ArrayPool<byte>.Shared.Return(b);
            else if (scratch == null || scratch.Length < b.Length)
                scratch = b;
        }

        static bool DecompressExact(ReadOnlySpan<byte> data, ICompType comp, Span<byte> to)
        {
            try
            {
                return comp.Decompress(data, to) == to.Length;
            }
            catch (ArgumentException)
            {
                // more data than the first frame says (concatenated frames)
                return false;
            }
        }

        /// <summary>
        /// The largest size taken from a frame header (a corrupt header must not allocate gigabytes: larger values grow as they decompress)
        /// </summary>
        const int MaxTrustedSize = 64 << 20;

        /// <summary>
        /// The content size a zstd frame header states (false: not zstd, no size in the header, too large)
        /// </summary>
        internal static bool ZstdSize(ReadOnlySpan<byte> d, out int size)
        {
            size = 0;
            if (d.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(d) != 0xFD2FB528)
                return false;
            var f = d[4];
            var single = (f & 0x20) != 0;
            var pos = 5 + (single ? 0 : 1) + ((f & 3) == 3 ? 4 : f & 3);
            ulong v;
            switch (f >> 6)
            {
                case 0:
                    if (!single || d.Length < pos + 1)
                        return false;
                    v = d[pos];
                    break;
                case 1:
                    if (d.Length < pos + 2)
                        return false;
                    v = BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(pos)) + 256UL;
                    break;
                case 2:
                    if (d.Length < pos + 4)
                        return false;
                    v = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(pos));
                    break;
                default:
                    if (d.Length < pos + 8)
                        return false;
                    v = BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(pos));
                    break;
            }
            if (v == 0 || v > MaxTrustedSize)
                return false;
            size = (int)v;
            return true;
        }
    }

    /// <summary>
    /// A converter of a member that is stored in another form than its CLR type (bytes with a header, a serialized blob, JSON): the value checks
    /// of the CLR type don't apply to the column; what the server can compare is stated by <see cref="Opaque"/> / <see cref="EqualityOnly"/>
    /// </summary>
    internal interface IDbCodec
    {
        /// <summary>
        /// Resolve the names (compressor, serializer) and check the type; throws when one is unknown / the type can't be stored
        /// </summary>
        void Resolve();

        /// <summary>
        /// The stored bytes are only meaningful to the client (compressed / serialized / encrypted with a random nonce): no comparison, order,
        /// index or key (IS NULL works)
        /// </summary>
        bool Opaque { get; }

        /// <summary>
        /// Equal values are equal stored bytes, but their order means nothing (an uncompressed String, [DbProtect(Find = true)]): ==, != and
        /// IN (the value in its stored form), an index, a key; no order, range or string function
        /// </summary>
        bool EqualityOnly => false;

        /// <summary>
        /// How the value is stored, ex: "zstd Balanced", "json + zstd Balanced", "uncompressed" (two members of one column must agree)
        /// </summary>
        String Format { get; }

        /// <summary>
        /// The stored bytes start with a <see cref="DbBinaryHeader"/>
        /// </summary>
        bool Headered => false;
    }

    /// <summary>
    /// A codec that can encrypt its stored form ([DbProtect])
    /// </summary>
    internal interface IDbProtectable
    {
        void Protect(String kind, String table, bool find, bool hidden);

        bool Protected { get; }

        /// <summary>
        /// [DbProtect(Hidden = true)]: never served by table pages
        /// </summary>
        bool Hidden { get; }
    }

    /// <summary>
    /// The value of stored bytes as an object (table pages show the decoded / decrypted values of typed tables)
    /// </summary>
    internal interface IDbBoxedDecode
    {
        Object DecodeBoxed(byte[] stored);
    }

    /// <summary>
    /// What all binary codecs share: the <see cref="DbBinaryHeader"/>, compression, encryption ([DbProtect]), the length check of the stored
    /// bytes, reading from the reader's buffer. Raw (no header) only for a [DbComputed] column (written by the server).
    /// </summary>
    internal abstract class DbBytesCodec<T> : DbValueConverter<T, byte[]>, IDbCodec, IDbDirectRead, IDbProtectable, IDbBoxedDecode
    {
        protected readonly String CompName;
        protected readonly CompEncoderLevels Level;
        protected readonly bool Raw;
        readonly DbColumnType Type;
        readonly String Member;
        ICompType TheComp;
        byte Header;

        protected DbBytesCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level, bool raw = false)
        {
            Member = member;
            Type = type;
            CompName = String.IsNullOrEmpty(compressor) ? null : compressor;
            Level = level;
            Raw = raw;
        }

        public override DbColumnType ColumnType => Type;

        /// <summary>
        /// New values are compressed (when that is smaller): a compressor is declared, the value isn't raw and not [DbProtect(Find = true)]
        /// (compressed bytes of equal values may differ between versions of a compressor: no promise of equal bytes)
        /// </summary>
        protected bool Compressed => CompName != null && !Raw && !ProtectFind;

        public virtual bool Opaque => Compressed || (Protected && !ProtectFind);

        public virtual bool EqualityOnly => !Opaque && ProtectFind;

        /// <summary>
        /// The stored bytes have a <see cref="DbBinaryHeader"/> (reads accept any header): every value that isn't raw or encrypted (an encrypted
        /// value has its header inside the cipher text)
        /// </summary>
        public bool Headered => !Raw && !Protected;

        public virtual String Format => String.Concat(Raw ? "raw" : Compressed ? String.Concat(CompName, " ", Level.ToString()) : "uncompressed",
            ProtectKind == null ? "" : ProtectFind ? " + protected (find)" : " + protected");

        String ProtectKind;
        byte[] ProtectKey;
        bool ProtectFind;

        /// <summary>
        /// [DbProtect]: the stored form is encrypted with <see cref="DbProtection.Protection"/> (kind and table are part of the key)
        /// </summary>
        public bool Protected => ProtectKind != null;

        public bool Hidden { get; private set; }

        /// <summary>
        /// Encrypt the stored form ([DbProtect]), set once when the member is mapped
        /// </summary>
        public void Protect(String kind, String table, bool find, bool hidden)
        {
            ProtectKind = kind;
            ProtectKey = System.Text.Encoding.UTF8.GetBytes(table);
            ProtectFind = find;
            Hidden = hidden;
        }

        byte[] Seal(byte[] plain)
        {
            var dp = DbProtection.Protection;
            return ProtectFind ? dp.EncryptBytesDeterministic(ProtectKind, ProtectKey, plain) : dp.EncryptBytes(ProtectKind, ProtectKey, plain);
        }

        byte[] Unseal(ReadOnlySpan<byte> sealedData) => DbProtection.Protection.DecryptBytes(ProtectKind, ProtectKey, sealedData);

        public virtual void Resolve()
        {
            if (CompName != null)
            {
                Header = DbBinaryHeader.Of(CompName);
                TheComp = DbCodecs.Compressor(CompName);
            }
        }

        /// <summary>
        /// The compressor (null = uncompressed)
        /// </summary>
        protected ICompType Comp => CompName == null ? null : TheComp ??= DbCodecs.Compressor(CompName);

        /// <summary>
        /// The stored form of bytes: the header + the (compressed when smaller) bytes; raw: the bytes themselves
        /// </summary>
        protected byte[] Store(ReadOnlySpan<byte> data)
        {
            if (Raw)
                return data.ToArray();
            if (!Compressed)
                return DbCodecs.Encode(data, null, DbBinaryHeader.Uncompressed, Level);
            if (Header == 0)
                Header = DbBinaryHeader.Of(CompName);
            return DbCodecs.Encode(data, Comp, Header, Level);
        }

        /// <summary>
        /// The stored form of bytes that are an array of their own: no copy when raw
        /// </summary>
        protected byte[] Store(byte[] data) => Raw ? data : Store(new ReadOnlySpan<byte>(data));

        /// <summary>
        /// The bytes of a stored form (owned: the stored bytes as an array of their own, kept when raw)
        /// </summary>
        protected byte[] Load(ReadOnlySpan<byte> data, byte[] owned) => Raw ? owned ?? data.ToArray() : DbCodecs.Decode(data);

        /// <summary>
        /// The stored bytes of a value
        /// </summary>
        protected abstract byte[] Encode(T value);

        /// <summary>
        /// The value of stored bytes; owned = the same bytes as an array of their own (it may become the value), null = data is only valid for the call
        /// </summary>
        protected abstract T Decode(ReadOnlySpan<byte> data, byte[] owned);

        /// <summary>
        /// Decode keeps the stored bytes (raw): reading them into a pooled buffer first would only be a copy
        /// </summary>
        protected virtual bool KeepsBytes => Raw && !Protected;

        public sealed override byte[] ToProvider(T value)
        {
            var b = Encode(value);
            if (ProtectKind != null)
                b = Seal(b);
            var n = Type.Length;
            if (n > 0 && n != int.MaxValue && (b.Length > n || (Type.Kind == DbTypeKind.FixedBinary && b.Length != n)))
                throw new DbValidationException(String.Concat(Member, ": the value is stored as ", b.Length.ToString(CultureInfo.InvariantCulture), " bytes, the column ",
                    Type.Kind == DbTypeKind.FixedBinary ? "holds exactly " : "allows ", n.ToString(CultureInfo.InvariantCulture)), DbValidationRule.TooLong, Member, "?");
            return b;
        }

        public sealed override T FromProvider(byte[] value)
        {
            try
            {
                if (ProtectKind != null)
                {
                    var plain = Unseal(value);
                    return Decode(plain, plain);
                }
                return Decode(value, value);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw Corrupt(ex, value.Length);
            }
        }

        public Object DecodeBoxed(byte[] stored) => stored == null ? null : FromProvider(stored);

        /// <summary>
        /// Values up to this size are read through a pooled buffer (no byte[] of the stored bytes per row)
        /// </summary>
        const int MaxPooled = 1 << 20;

        /// <summary>
        /// The value straight from the reader's buffer (the compiled row readers, <see cref="IDbDirectRead"/>)
        /// </summary>
        public T ReadDirect(DbDataReader r, int ordinal)
        {
            if (KeepsBytes)
                return FromProvider(r.GetFieldValue<byte[]>(ordinal));
            var n = r.GetBytes(ordinal, 0, null, 0, 0);
            if (n > MaxPooled)
                return FromProvider(r.GetFieldValue<byte[]>(ordinal));
            var b = DbCodecs.RentScratch((int)n, ref DbCodecs.Scratch1);
            try
            {
                var got = 0;
                while (got < n)
                {
                    var k = (int)r.GetBytes(ordinal, got, b, got, (int)n - got);
                    if (k <= 0)
                        break;
                    got += k;
                }
                return DecodePooled(new ReadOnlySpan<byte>(b, 0, got));
            }
            finally
            {
                DbCodecs.ReturnScratch(b, ref DbCodecs.Scratch1);
            }
        }

        T DecodePooled(ReadOnlySpan<byte> data)
        {
            try
            {
                if (ProtectKind != null)
                {
                    var plain = Unseal(data);
                    return Decode(plain, plain);
                }
                return Decode(data, null);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw Corrupt(ex, data.Length);
            }
        }

        DbValidationException Corrupt(Exception ex, long n) => new(ex is System.Security.Cryptography.CryptographicException
            ? String.Concat(Member, ": the stored ", n.ToString(CultureInfo.InvariantCulture), " bytes can't be decrypted (written with another data protection secret, or changed: ", ex.Message, ")")
            : String.Concat(Member, ": the stored ", n.ToString(CultureInfo.InvariantCulture), " bytes are no ", Format, " data (", ex.Message, ")"),
            DbValidationRule.Conversion, Member, "?");

#if DEBUG
        /// <summary>
        /// Debug only: the stored form
        /// </summary>
        public override String ToString() => String.Concat(typeof(T).Name, " <-> ", Format);
#endif//DEBUG
    }

    /// <summary>
    /// byte[] &lt;-&gt; its stored form
    /// </summary>
    internal sealed class DbArrayCodec : DbBytesCodec<byte[]>
    {
        public DbArrayCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level, bool raw = false) : base(member, type, compressor, level, raw)
        {
        }

        protected override byte[] Encode(byte[] value) => Store(value);
        protected override byte[] Decode(ReadOnlySpan<byte> data, byte[] owned) => Load(data, owned);
    }

    /// <summary>
    /// ReadOnlyMemory&lt;byte&gt; &lt;-&gt; its stored form
    /// </summary>
    internal sealed class DbReadOnlyMemoryCodec : DbBytesCodec<ReadOnlyMemory<byte>>
    {
        public DbReadOnlyMemoryCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level, bool raw = false) : base(member, type, compressor, level, raw)
        {
        }

        protected override byte[] Encode(ReadOnlyMemory<byte> value) => Raw ? DbCodecs.Exact(value) : Store(value.Span);
        protected override ReadOnlyMemory<byte> Decode(ReadOnlySpan<byte> data, byte[] owned) => Load(data, owned);
    }

    /// <summary>
    /// Memory&lt;byte&gt; &lt;-&gt; its stored form
    /// </summary>
    internal sealed class DbMemoryCodec : DbBytesCodec<Memory<byte>>
    {
        public DbMemoryCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level, bool raw = false) : base(member, type, compressor, level, raw)
        {
        }

        protected override byte[] Encode(Memory<byte> value) => Raw ? DbCodecs.Exact(value) : Store(value.Span);
        protected override Memory<byte> Decode(ReadOnlySpan<byte> data, byte[] owned) => Load(data, owned);
    }

    /// <summary>
    /// [DbBlob]: T &lt;-&gt; serialized (and compressed) bytes with a header. Always opaque (serialized bytes don't compare like values).
    /// </summary>
    internal sealed class DbBlobCodec<T> : DbBytesCodec<T>
    {
        readonly String SerName;
        ISerializerType TheSer;

        public DbBlobCodec(String member, DbColumnType type, String serializer, String compressor, CompEncoderLevels level) : base(member, type, compressor, level)
        {
            SerName = serializer;
        }

        public override bool Opaque => true;

        public override bool EqualityOnly => false;

        public override String Format => String.Concat(SerName, " + ", base.Format);

        public override void Resolve()
        {
            base.Resolve();
            TheSer = DbCodecs.Serializer(SerName);
            DbJson.ThrowIfNotSerializable(typeof(T));
        }

        ISerializerType Ser => TheSer ??= DbCodecs.Serializer(SerName);

        protected override byte[] Encode(T value)
        {
            try
            {
                using var w = SerBufferWriter.Rent();
                Ser.Serialize(value, w);
                return Store(w.WrittenSpan);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw new DbValidationException(String.Concat("A ", typeof(T).Name, " can't be serialized (", SerName, "): ", ex.Message), DbValidationRule.Conversion, null, "?");
            }
        }

        protected override T Decode(ReadOnlySpan<byte> data, byte[] owned) => DbCodecs.DeserializeHeadered<T>(data, Ser);
    }

    /// <summary>
    /// A String with [DbBinary] / [DbProtect]: its UTF-8 bytes, stored with a <see cref="DbBinaryHeader"/> (compressed when that is smaller,
    /// unless Compressor = null). Compressed: opaque. Uncompressed: equal texts are equal bytes (==, != and IN work, no order or string function).
    /// </summary>
    internal sealed class DbStringCodec : DbBytesCodec<String>
    {
        public DbStringCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level) : base(member, type, compressor, level)
        {
        }

        public override bool EqualityOnly => !Opaque;

        public override String Format => String.Concat("utf8 + ", base.Format);

        protected override byte[] Encode(String value)
        {
            if (value.Length == 0)
                return [DbBinaryHeader.Empty];
            var enc = System.Text.Encoding.UTF8;
            var max = enc.GetMaxByteCount(value.Length);
            var b = DbCodecs.RentScratch(max, ref DbCodecs.Scratch1);
            try
            {
                var n = enc.GetBytes(value, b);
                return Store(new ReadOnlySpan<byte>(b, 0, n));
            }
            finally
            {
                DbCodecs.ReturnScratch(b, ref DbCodecs.Scratch1);
            }
        }

        protected override String Decode(ReadOnlySpan<byte> data, byte[] owned) => DbCodecs.DecodeString(data);
    }
}
