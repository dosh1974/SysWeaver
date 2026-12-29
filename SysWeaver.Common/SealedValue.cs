using System;
using System.Buffers;
using System.Buffers.Text;
using System.IO;
using System.Text;

namespace SysWeaver
{
    /// <summary>
    /// Helpers for secret values (passwords, API keys) sealed to this machine using <see cref="PlatformTools.Encrypt(ReadOnlySpan{byte})"/>.
    /// A sealed value is the text <see cref="Prefix"/> followed by the Base64 encoded encrypted UTF-8 bytes of the value.
    /// </summary>
    /// <remarks>
    /// Sealed values are transparently unsealed by <see cref="ApiKeyParams"/>, <see cref="CredentialParams"/> and the SimpleAuthorizer (user lines), so a credentials file (or an inline value) can be sealed in place.
    /// The prefix never starts with '#' (a comment in credential files) and never contains ':' or '|' (field separators), and Base64 contains neither.
    /// A sealed value can be any part of a line, ex: "user:!SwSealed1!..." or "user:!SwSealed1!...:tokens:domain", <see cref="UnsealText(string)"/> replaces every sealed value in a text with it's plain text,
    /// so the unsealed line is identical to the line before it was sealed (and parsed the same way).
    /// </remarks>
    public static class SealedValue
    {
        /// <summary>
        /// The prefix of a sealed value
        /// </summary>
        public const String Prefix = "!SwSealed1!";

        /// <summary>
        /// Check if a value is sealed (starts with <see cref="Prefix"/>)
        /// </summary>
        /// <param name="value">The value, may be null</param>
        /// <returns>True if sealed</returns>
        public static bool IsSealed(String value) => (value != null) && value.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>
        /// Check if a text contains a sealed value (anywhere)
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <returns>True if the text contains a sealed value</returns>
        public static bool ContainsSealed(String text) => (text != null) && text.Contains(Prefix, StringComparison.Ordinal);

        /// <summary>
        /// Seal a value (to this machine), returns the value unchanged if it's already sealed (or null / empty).
        /// </summary>
        /// <param name="value">The value to seal</param>
        /// <returns>The sealed value</returns>
        public static String Seal(String value)
        {
            if (String.IsNullOrEmpty(value) || IsSealed(value))
                return value;
            return String.Concat(Prefix, Convert.ToBase64String(PlatformTools.Encrypt(Encoding.UTF8.GetBytes(value)).Span));
        }

        /// <summary>
        /// Unseal a value, returns the value unchanged if it's not sealed.
        /// </summary>
        /// <param name="value">The (possibly) sealed value</param>
        /// <returns>The unsealed value</returns>
        /// <exception cref="Exception">The value is sealed but can't be unsealed (corrupt or sealed on another machine)</exception>
        public static String Unseal(String value)
        {
            if (!IsSealed(value))
                return value;
            return UnsealChars(value.AsSpan(Prefix.Length), default, default);
        }

        /// <summary>
        /// The most Base64 chars of a sealed value that is unsealed on the stack (a password or a key is much shorter)
        /// </summary>
        const int MaxStackChars = 512;

        /// <summary>
        /// The most bytes that <see cref="MaxStackChars"/> Base64 chars decode to
        /// </summary>
        const int MaxStackBytes = (MaxStackChars / 4) * 3 + 3;

        /// <summary>
        /// Unseal the Base64 chars of a sealed value to a text, with text before and after it.
        /// Only the text that is returned is created: the value is decoded, decrypted and made chars in buffers on the stack (that are cleared afterwards).
        /// </summary>
        /// <param name="data">The Base64 chars (after the prefix), white space is ignored</param>
        /// <param name="before">Text to put before the value</param>
        /// <param name="after">Text to put after the value</param>
        /// <returns>The text before, the unsealed value and the text after</returns>
        /// <exception cref="FormatException">The chars are not valid Base64</exception>
        /// <exception cref="Exception">The value can't be unsealed (corrupt or sealed on another machine)</exception>
        static String UnsealChars(ReadOnlySpan<Char> data, ReadOnlySpan<Char> before, ReadOnlySpan<Char> after)
        {
            if (data.Length <= MaxStackChars)
            {
                Span<Byte> enc = stackalloc Byte[MaxStackBytes];
                if (Convert.TryFromBase64Chars(data, enc, out var encLen))
                {
                    Span<Byte> plain = stackalloc Byte[MaxStackBytes];
                    Span<Char> chars = stackalloc Char[MaxStackBytes];
                    try
                    {
                        var plainLen = MachineCrypto.Decrypt(enc.Slice(0, encLen), plain);
                        var charCount = Encoding.UTF8.GetChars(plain.Slice(0, plainLen), chars);
                        return String.Concat(before, chars.Slice(0, charCount), after);
                    }
                    finally
                    {
                        plain.Clear();
                        chars.Clear();
                    }
                }
            }
            //  A long value, or chars that aren't Base64 (the conversion throws)
            var bytes = Convert.FromBase64String(data.Trim().ToString());
            var value = Encoding.UTF8.GetString(PlatformTools.Decrypt(bytes).Span);
            return (before.IsEmpty && after.IsEmpty) ? value : String.Concat(before, value, after);
        }

        /// <summary>
        /// <see cref="Prefix"/> as UTF-8
        /// </summary>
        static ReadOnlySpan<Byte> PrefixUtf8 => "!SwSealed1!"u8;

        /// <summary>
        /// Check if some UTF-8 data is sealed (starts with <see cref="Prefix"/>)
        /// </summary>
        /// <param name="data">The data</param>
        /// <returns>True if sealed</returns>
        public static bool IsSealed(ReadOnlySpan<Byte> data) => data.StartsWith(PrefixUtf8);

        /// <summary>
        /// Seal some data (to this machine), returns a copy of the data if it's already sealed (or empty).
        /// The result is the same as the UTF-8 bytes of <see cref="Seal(string)"/> for the same text, without any intermediate strings or buffers.
        /// </summary>
        /// <param name="data">The data to seal (ex: UTF-8 json)</param>
        /// <returns>The sealed data (UTF-8 text: <see cref="Prefix"/> and Base64)</returns>
        public static Byte[] Seal(ReadOnlySpan<Byte> data)
        {
            if (data.IsEmpty || IsSealed(data))
                return data.ToArray();
            var prefix = PrefixUtf8;
            var encLen = checked(data.Length + MachineCrypto.Overhead);
            var res = GC.AllocateUninitializedArray<Byte>(checked(prefix.Length + Base64.GetMaxEncodedToUtf8Length(encLen)));
            prefix.CopyTo(res);
            //  Encrypt to where the text goes, then expand it to Base64 in place
            var dest = res.AsSpan(prefix.Length);
            MachineCrypto.Encrypt(data, dest.Slice(0, encLen));
            if ((Base64.EncodeToUtf8InPlace(dest, encLen, out var written) != OperationStatus.Done) || (written != dest.Length))
                throw new InvalidOperationException("Internal error!");
            return res;
        }

        /// <summary>
        /// Unseal some UTF-8 data, returns a copy of the data if it's not sealed (use <see cref="IsSealed(ReadOnlySpan{byte})"/> first to avoid the copy).
        /// </summary>
        /// <param name="data">The (possibly) sealed data</param>
        /// <returns>The unsealed data</returns>
        /// <exception cref="Exception">The data is sealed but can't be unsealed (corrupt or sealed on another machine)</exception>
        public static ReadOnlyMemory<Byte> Unseal(ReadOnlySpan<Byte> data)
        {
            if (!IsSealed(data))
                return data.ToArray();
            data = data.Slice(PrefixUtf8.Length);
            var temp = ArrayPool<Byte>.Shared.Rent(Base64.GetMaxDecodedFromUtf8Length(data.Length));
            try
            {
                if ((Base64.DecodeFromUtf8(data, temp, out _, out var written) != OperationStatus.Done))
                    throw new InvalidDataException("The sealed data is not valid Base64");
                return MachineCrypto.Decrypt(temp.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<Byte>.Shared.Return(temp);
            }
        }

        static bool IsBase64Char(Char c) => ((c >= 'A') && (c <= 'Z')) || ((c >= 'a') && (c <= 'z')) || ((c >= '0') && (c <= '9')) || (c == '+') || (c == '/');

        /// <summary>
        /// Find the next sealed value in a text.
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="start">The index to start searching at</param>
        /// <param name="length">The length of the sealed value (prefix and Base64 data)</param>
        /// <returns>The index of the sealed value, or -1 if no more sealed values are found</returns>
        public static int FindSealed(String text, int start, out int length)
        {
            length = 0;
            if (text == null)
                return -1;
            var i = text.IndexOf(Prefix, start, StringComparison.Ordinal);
            if (i < 0)
                return -1;
            var e = i + Prefix.Length;
            var tl = text.Length;
            while ((e < tl) && IsBase64Char(text[e]))
                ++e;
            for (int p = 0; (p < 2) && (e < tl) && (text[e] == '='); ++p)
                ++e;
            length = e - i;
            return i;
        }

        /// <summary>
        /// Unseal all sealed values in a text (a line), the rest of the text is unchanged.
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The text with all sealed values replaced by the plain text values (the same instance if nothing was sealed)</returns>
        /// <exception cref="Exception">A sealed value can't be unsealed (corrupt or sealed on another machine)</exception>
        public static String UnsealText(String text)
        {
            var i = FindSealed(text, 0, out var len);
            if (i < 0)
                return text;
            var prefixLen = Prefix.Length;
            int pos = i + len;
            //  One sealed value (the whole text, or a part of a line): the text is made at once
            if (text.IndexOf(Prefix, pos, StringComparison.Ordinal) < 0)
                return UnsealChars(text.AsSpan(i + prefixLen, len - prefixLen), text.AsSpan(0, i), text.AsSpan(pos));
            var sb = new StringBuilder(text.Length);
            sb.Append(text, 0, i);
            sb.Append(UnsealChars(text.AsSpan(i + prefixLen, len - prefixLen), default, default));
            for (; ; )
            {
                i = FindSealed(text, pos, out len);
                if (i < 0)
                    break;
                sb.Append(text, pos, i - pos);
                sb.Append(UnsealChars(text.AsSpan(i + prefixLen, len - prefixLen), default, default));
                pos = i + len;
            }
            sb.Append(text, pos, text.Length - pos);
            return sb.ToString();
        }

        /// <summary>
        /// Unseal a credential line, ex: "key", "user:password" or "user:password:tokens:domain" where (a part of) the key / password is sealed.
        /// Same as <see cref="UnsealText(string)"/>.
        /// </summary>
        /// <param name="line">The line</param>
        /// <returns>The line with the sealed parts unsealed</returns>
        /// <exception cref="Exception">A sealed value can't be unsealed (corrupt or sealed on another machine)</exception>
        public static String UnsealCredentialLine(String line) => UnsealText(line);

    }
}
