using System;
using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using SysWeaver.Db;
using SysWeaver.Compression;

namespace SysWeaver.MicroService
{





    /// <summary>
    /// A database row with the (compressed) translated text of a cached translation
    /// </summary>
    [DbTable("Translations")]
    [DbPartitionByKey(nameof(Hash))]   // MIGRATION: was [PartitionByKey(nameof(Hash))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbTranslation
    {
        /// <summary>
        /// Time stamp when translation was performed
        /// </summary>
        [DbIndex]
        public long Time { get; set; }

        /// <summary>
        /// The hash key used
        /// </summary>
        [DbLength(128)]
        [DbText(DbTextOptions.Ascii)]
        [DbKey]
        public String Hash { get; set; }

        /// <summary>
        /// The compressed translated text
        /// </summary>
        //  Stored as is: the bytes are already compressed by ToBlob (brotli, see below), the new library's default zstd compression is off
        [DbNotNull]
        [DbBinary(Compressor = null)]
        public Byte[] Translated { get; set; }

        /// <summary>
        /// Time stamp (UTC ticks) when the translation expires, <see cref="DbInput.Max"/> for a manual translation
        /// </summary>
        [DbIndex]
        [DbDefaultValue(638984160000000000L)]
        public long Expiration { get; set; }

        /// <summary>
        /// Compute the hash key of a translation
        /// </summary>
        /// <param name="text">The text to translate</param>
        /// <param name="to">The target language</param>
        /// <param name="from">The source language</param>
        /// <param name="context">The translation context</param>
        /// <returns>The SHA512 of the UTF-8 bytes of the parts joined with '|' (null is empty) as lower case hex</returns>
        public static String ComputeHash(String text, String to, String from, String context)
        {
            //  Same as the SHA512 (lower case hex) of the UTF-8 bytes of String.Join('|', from, to, text, context) (null is empty).
            //  The parts are encoded one by one (a '|' is never a part of a surrogate pair, so the bytes are the same) into a stack or pooled buffer,
            //  and hashed into a stack buffer, only the hex string is allocated
            from ??= String.Empty;
            to ??= String.Empty;
            text ??= String.Empty;
            context ??= String.Empty;
            var enc = Encoding.UTF8;
            //  At most 3 bytes per char
            var maxLen = ((long)from.Length + to.Length + text.Length + context.Length) * 3 + 3;
            Span<Byte> hash = stackalloc Byte[SHA512.HashSizeInBytes];
            Byte[] rented = null;
            Span<Byte> data = maxLen <= MaxStackHashBytes
                ? stackalloc Byte[MaxStackHashBytes]
                : (rented = ArrayPool<Byte>.Shared.Rent(enc.GetByteCount(from) + enc.GetByteCount(to) + enc.GetByteCount(text) + enc.GetByteCount(context) + 3));
            try
            {
                var o = enc.GetBytes(text, data);
                data[o] = (Byte)'|';
                ++o;
                o += enc.GetBytes(to, data.Slice(o));
                data[o] = (Byte)'|';
                ++o;
                o += enc.GetBytes(from, data.Slice(o));
                data[o] = (Byte)'|';
                ++o;
                o += enc.GetBytes(context, data.Slice(o));
                SHA512.HashData(data.Slice(0, o), hash);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Byte>.Shared.Return(rented);
            }
            return Convert.ToHexStringLower(hash);
        }

        /// <summary>
        /// The max number of bytes to hash that <see cref="ComputeHash(string, string, string, string)"/> encodes on the stack
        /// </summary>
        const int MaxStackHashBytes = 1024;


        static readonly Encoding Enc = Encoding.UTF8;
        static readonly ICompType BlobComp = CompManager.GetFromHttp("br");

        /// <summary>
        /// Compress a translated text to be stored in <see cref="Translated"/>
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The UTF-8 encoded, brotli compressed text</returns>
        public static Byte[] ToBlob(String text)
        {
            var temp = GC.AllocateUninitializedArray<Byte>(text.Length * 5);
            var len = Enc.GetBytes(text, temp);
            var v = BlobComp.GetCompressed(temp.AsSpan(0, len), CompEncoderLevels.Best);
            return v.ToArray();
        }

        /// <summary>
        /// Decompress a text compressed by <see cref="ToBlob"/>
        /// </summary>
        /// <param name="data">The compressed data</param>
        /// <returns>The text</returns>
        public static String FromBlob(Byte[] data)
        {
            using var d = BlobComp.GetUnmanagedDecompressed(data);
            var s = Enc.GetString(d.Memory.Span);
            return s;
        }

    }




}
