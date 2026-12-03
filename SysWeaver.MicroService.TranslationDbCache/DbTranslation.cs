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
        /// The translated text, stored as UTF-8 compressed with brotli (Best) behind a DbBinaryHeader (values without a header are raw brotli:
        /// HeaderlessCompressor, they get header 3 on the first ensure). Opaque: never compared or searched on the server.
        /// </summary>
        [DbNotNull]
        [DbBinary(Compressor = "br", Level = CompEncoderLevels.Best, HeaderlessCompressor = "br")]
        [DbLength(16777215)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public String Translated { get; set; }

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

    }




}
