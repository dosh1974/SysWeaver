using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Runtime.InteropServices;
using SysWeaver.Compression;
using SysWeaver.Serialization;

namespace SysWeaver.Db
{
    /// <summary>
    /// The compressors and serializers members are stored with, by name: resolved through CompManager / SerManager on first use and kept for the
    /// life of the process (register plug-ins at startup).
    /// </summary>
    internal static class DbCodecs
    {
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
    /// A converter of a member that is stored in another form than its CLR type (compressed bytes, a serialized blob, JSON): the value checks of
    /// the CLR type don't apply to the column, and an opaque column can't be compared by the server
    /// </summary>
    internal interface IDbCodec
    {
        /// <summary>
        /// Resolve the names (compressor, serializer) and check the type; throws when one is unknown / the type can't be stored
        /// </summary>
        void Resolve();

        /// <summary>
        /// The stored bytes are only meaningful to the client (compressed / serialized): no comparison, order, index or key
        /// </summary>
        bool Opaque { get; }

        /// <summary>
        /// How the value is stored, ex: "zstd Balanced", "json + zstd Balanced", "uncompressed" (two members of one column must agree)
        /// </summary>
        String Format { get; }
    }

    /// <summary>
    /// What all binary codecs share: compression, the length check of the stored bytes, reading from the reader's buffer
    /// </summary>
    internal abstract class DbBytesCodec<T> : DbValueConverter<T, byte[]>, IDbCodec, IDbDirectRead
    {
        protected readonly String CompName;
        protected readonly CompEncoderLevels Level;
        readonly DbColumnType Type;
        readonly String Member;
        ICompType TheComp;

        protected DbBytesCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level)
        {
            Member = member;
            Type = type;
            CompName = String.IsNullOrEmpty(compressor) ? null : compressor;
            Level = level;
        }

        public override DbColumnType ColumnType => Type;

        public virtual bool Opaque => CompName != null;

        public virtual String Format => CompName == null ? "uncompressed" : String.Concat(CompName, " ", Level.ToString());

        public virtual void Resolve()
        {
            if (CompName != null)
                TheComp = DbCodecs.Compressor(CompName);
        }

        /// <summary>
        /// The compressor (null = uncompressed)
        /// </summary>
        protected ICompType Comp => CompName == null ? null : TheComp ??= DbCodecs.Compressor(CompName);

        /// <summary>
        /// The stored bytes of a value
        /// </summary>
        protected abstract byte[] Encode(T value);

        /// <summary>
        /// The value of stored bytes; owned = the same bytes as an array of their own (it may become the value), null = data is only valid for the call
        /// </summary>
        protected abstract T Decode(ReadOnlySpan<byte> data, byte[] owned);

        /// <summary>
        /// Decode keeps the stored bytes (uncompressed): reading them into a pooled buffer first would only be a copy
        /// </summary>
        protected virtual bool KeepsBytes => false;

        public sealed override byte[] ToProvider(T value)
        {
            var b = Encode(value);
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
                return Decode(value, value);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw Corrupt(ex, value.Length);
            }
        }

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
                return Decode(data, null);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw Corrupt(ex, data.Length);
            }
        }

        DbValidationException Corrupt(Exception ex, long n) => new(String.Concat(Member, ": the stored ", n.ToString(CultureInfo.InvariantCulture), " bytes are no ", Format, " data (", ex.Message, ")"),
            DbValidationRule.Conversion, Member, "?");

#if DEBUG
        /// <summary>
        /// Debug only: the stored form
        /// </summary>
        public override String ToString() => String.Concat(typeof(T).Name, " <-> ", Format);
#endif//DEBUG
    }

    /// <summary>
    /// byte[] &lt;-&gt; its compressed bytes
    /// </summary>
    internal sealed class DbArrayCodec : DbBytesCodec<byte[]>
    {
        public DbArrayCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level) : base(member, type, compressor, level)
        {
        }

        protected override byte[] Encode(byte[] value) => Comp is { } c ? DbCodecs.Compress(value, c, Level) : value;
        protected override byte[] Decode(ReadOnlySpan<byte> data, byte[] owned) => Comp is { } c ? DbCodecs.Decompress(data, c) : owned ?? data.ToArray();
        protected override bool KeepsBytes => CompName == null;
    }

    /// <summary>
    /// ReadOnlyMemory&lt;byte&gt; &lt;-&gt; its (compressed) bytes
    /// </summary>
    internal sealed class DbReadOnlyMemoryCodec : DbBytesCodec<ReadOnlyMemory<byte>>
    {
        public DbReadOnlyMemoryCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level) : base(member, type, compressor, level)
        {
        }

        protected override byte[] Encode(ReadOnlyMemory<byte> value) => Comp is { } c ? DbCodecs.Compress(value.Span, c, Level) : DbCodecs.Exact(value);
        protected override ReadOnlyMemory<byte> Decode(ReadOnlySpan<byte> data, byte[] owned) => Comp is { } c ? DbCodecs.Decompress(data, c) : owned ?? data.ToArray();
        protected override bool KeepsBytes => CompName == null;
    }

    /// <summary>
    /// Memory&lt;byte&gt; &lt;-&gt; its (compressed) bytes
    /// </summary>
    internal sealed class DbMemoryCodec : DbBytesCodec<Memory<byte>>
    {
        public DbMemoryCodec(String member, in DbColumnType type, String compressor, CompEncoderLevels level) : base(member, type, compressor, level)
        {
        }

        protected override byte[] Encode(Memory<byte> value) => Comp is { } c ? DbCodecs.Compress(value.Span, c, Level) : DbCodecs.Exact(value);
        protected override Memory<byte> Decode(ReadOnlySpan<byte> data, byte[] owned) => Comp is { } c ? DbCodecs.Decompress(data, c) : owned ?? data.ToArray();
        protected override bool KeepsBytes => CompName == null;
    }

    /// <summary>
    /// [DbBlob]: T &lt;-&gt; serialized (and compressed) bytes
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
            var ser = Ser;
            var c = Comp;
            try
            {
                if (c == null)
                    return DbCodecs.Exact(ser.Serialize(value));
                using var w = SerBufferWriter.Rent();
                ser.Serialize(value, w);
                return DbCodecs.Compress(w.WrittenSpan, c, Level);
            }
            catch (Exception ex) when (ex is not DbException && ex is not OutOfMemoryException)
            {
                throw new DbValidationException(String.Concat("A ", typeof(T).Name, " can't be serialized (", SerName, "): ", ex.Message), DbValidationRule.Conversion, null, "?");
            }
        }

        protected override T Decode(ReadOnlySpan<byte> data, byte[] owned) => DbCodecs.Deserialize<T>(data, Comp, Ser);
    }
}
