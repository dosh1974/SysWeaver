using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace SysWeaver
{
    /// <summary>
    /// String extension methods: fast (allocation free when nothing changes) invariant culture case conversions, ordinal compares and searches, keyword / word extraction and char removal.
    /// </summary>
    /// <remarks>
    /// The "Fast" case conversions are culture invariant (same result as <see cref="String.ToLowerInvariant"/> / <see cref="String.ToUpperInvariant"/>), vectorized for ASCII,
    /// and return the input instance (no allocation) if no char changes.
    /// The "Fast" compare and search methods are ordinal (case sensitive, culture independent).
    /// Unless stated otherwise, the string arguments may not be null.
    /// </remarks>
    public static class StringExt
    {

        /// <summary>
        /// The compare info of the invariant culture
        /// </summary>
        static readonly CompareInfo Ci = CultureInfo.InvariantCulture.CompareInfo;

        /// <summary>
        /// Temporary buffers up to this number of chars are allocated on the stack (larger buffers are rented from the shared array pool)
        /// </summary>
        const int MaxStackChars = 4096;

        #region FastToLower


        /// <summary>
        /// Returns true if a string is all lowercased (invariant), i.e. if <see cref="FastToLower(string)"/> would return the same string
        /// </summary>
        /// <param name="str">The string to test</param>
        /// <returns>True if all chars are lowercased (or not letters at all)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastIsLower(this String str)
            => InternalFastIsLower(str.AsSpan(), str.Length);

        /// <summary>
        /// Returns true if a part of a string is all lowercased (invariant)
        /// </summary>
        /// <param name="str">The string to test</param>
        /// <param name="startIndex">The index of the first character to test</param>
        /// <param name="length">The number of characters to test, a negative value tests the rest of the string</param>
        /// <returns>True if all chars are lowercased (or not letters at all)</returns>
        /// <exception cref="ArgumentOutOfRangeException">The range is outside of the string</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastIsLower(this String str, int startIndex, int length = -1)
        {
            var s = str.AsSpan(startIndex);
            return InternalFastIsLower(s, length < 0 ? s.Length : length);

        }

        /// <summary>
        /// Returns true if all chars are lowercased (invariant)
        /// </summary>
        /// <param name="source">The chars</param>
        /// <param name="l">The number of chars (from the start of the source) to test</param>
        /// <returns>True if all chars are lowercased (or not letters at all)</returns>
        static bool InternalFastIsLower(this ReadOnlySpan<Char> source, int l)
        {
            var s = source[..l];
            // Vectorized: any upper case ASCII letter
            if (s.ContainsAnyInRange('A', 'Z'))
                return false;
            // Vectorized: all ASCII (and no upper case ASCII letters)
            var nonAscii = s.IndexOfAnyExceptInRange((Char)0, (Char)0x7f);
            if (nonAscii < 0)
                return true;
            // Non ASCII chars, check them one by one (ASCII chars are known to be ok)
            for (int i = nonAscii; i < s.Length; ++i)
            {
                var c = s[i];
                if (!c.FastIsLowerOrNonLetter())
                    return false;
                // A surrogate pair (a letter outside the BMP) can change even though its single chars don't
                if (Char.IsHighSurrogate(c) && ((i + 1) < s.Length) && Char.IsLowSurrogate(s[i + 1]))
                {
                    var r = new Rune(c, s[++i]);
                    if (Rune.ToLowerInvariant(r) != r)
                        return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Make a culture invariant lower case version of a substring
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant lower case</param>
        /// <param name="startIndex">The index of the first character to convert</param>
        /// <param name="length">The number of characters to convert, a negative value converts the rest of the string</param>
        /// <returns>Culture invariant lower case string (the input string if the whole string is used and nothing changes, else always a new string)</returns>
        /// <exception cref="ArgumentOutOfRangeException">The range is outside of the string</exception>
        public static String FastToLower(this String str, int startIndex, int length = -1)
        {
            var s = str.AsSpan(startIndex);
            var sl = s.Length;
            if (length < 0)
                length = sl;
            if ((startIndex == 0) && (length == sl))
                return str.FastToLower();
            // Always allocates, so convert while copying (no need to test if it's already lower cased)
            return String.Create(length, s, LowerCasedSubString);
        }


        /// <summary>
        /// Make a culture invariant lower case version of the first N chars of a string
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant lower case</param>
        /// <param name="length">The number of characters to convert (if it's greater than or equal to the length of the string, the whole string is converted)</param>
        /// <returns>Culture invariant lower case string</returns>
        public static String FastStartToLower(this String str, int length)
        {
            if (length >= str.Length)
                return str.FastToLower();
            // Always allocates, so convert while copying (no need to test if it's already lower cased)
            return String.Create(length, str.AsSpan(), LowerCasedSubString);
        }

        /// <summary>
        /// Lower case chars (same as ToLowerInvariant), ASCII is converted using SIMD, the rest (if any) char by char, text with a surrogate is converted again with the invariant culture span method (surrogate pairs included)
        /// </summary>
        /// <param name="source">The source chars</param>
        /// <param name="destination">The destination, same length as the source</param>
        static void LowerInto(ReadOnlySpan<Char> source, Span<Char> destination)
        {
            if (Ascii.ToLower(source, destination, out var done) == OperationStatus.Done)
                return;
            // A non ASCII char, convert the rest one by one (faster than the span method), a surrogate pair needs the span method (rare)
            var l = source.Length;
            for (int i = done; i < l; ++i)
                destination[i] = source[i].FastToLower();
            CasePairs(source.Slice(done), destination.Slice(done), false);
        }

        /// <summary>
        /// Convert the text again with the invariant culture span method if it has a surrogate (a letter outside the BMP, the char methods never change it)
        /// </summary>
        /// <param name="source">The source chars</param>
        /// <param name="destination">The destination, same length as the source</param>
        /// <param name="upper">True to upper case, false to lower case</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void CasePairs(ReadOnlySpan<Char> source, Span<Char> destination, bool upper)
        {
            if (!source.ContainsAnyInRange('\uD800', '\uDFFF'))
                return;
            if (upper)
                source.ToUpperInvariant(destination);
            else
                source.ToLowerInvariant(destination);
        }

        /// <summary>
        /// Upper case chars (same as ToUpperInvariant), ASCII is converted using SIMD, the rest (if any) char by char, text with a surrogate is converted again with the invariant culture span method (surrogate pairs included)
        /// </summary>
        /// <param name="source">The source chars</param>
        /// <param name="destination">The destination, same length as the source</param>
        static void UpperInto(ReadOnlySpan<Char> source, Span<Char> destination)
        {
            if (Ascii.ToUpper(source, destination, out var done) == OperationStatus.Done)
                return;
            // A non ASCII char, convert the rest one by one (faster than the span method), a surrogate pair needs the span method (rare)
            var l = source.Length;
            for (int i = done; i < l; ++i)
                destination[i] = source[i].FastToUpper();
            CasePairs(source.Slice(done), destination.Slice(done), true);
        }

        /// <summary>
        /// Lower cases the first chars of the source (the state) into a new string
        /// </summary>
        static readonly SpanAction<Char, ReadOnlySpan<Char>> LowerCasedSubString = (str, source) => LowerInto(source[..str.Length], str);

        /// <summary>
        /// Lower cases the source (the state) into a new string, using the invariant culture
        /// </summary>
        static readonly SpanAction<Char, ReadOnlySpan<Char>> LowerCaseSpan = (dst, src) => src.ToLowerInvariant(dst);

        /// <summary>
        /// Make a trimmed culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed culture invariant lower case</param>
        /// <returns>A trimmed culture invariant lower cased string</returns>
        public static String FastTrimToLower(this String str)
        {
            var t = str.AsSpan().Trim();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at start) culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at start) culture invariant lower case</param>
        /// <returns>A trimmed (at start) culture invariant lower cased string</returns>
        public static String FastTrimStartToLower(this String str)
        {
            var t = str.AsSpan().TrimStart();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at end) culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at end) culture invariant lower case</param>
        /// <returns>A trimmed (at end) culture invariant lower cased string</returns>
        public static String FastTrimEndToLower(this String str)
        {
            var t = str.AsSpan().TrimEnd();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a trimmed culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed culture invariant lower case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed culture invariant lower cased string</returns>
        public static String FastTrimToLower(this String str, Char trimChar)
        {
            var t = str.AsSpan().Trim(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at start) culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at start) culture invariant lower case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed (at start) culture invariant lower cased string</returns>
        public static String FastTrimStartToLower(this String str, Char trimChar)
        {
            var t = str.AsSpan().TrimStart(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at end) culture invariant lower case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at end) culture invariant lower case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed (at end) culture invariant lower cased string</returns>
        public static String FastTrimEndToLower(this String str, Char trimChar)
        {
            var t = str.AsSpan().TrimEnd(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToLower();
            return l <= 0 ? String.Empty : String.Create(l, t, LowerCaseSpan);
        }

        /// <summary>
        /// Make a culture invariant lower case version of a string (same result as <see cref="String.ToLowerInvariant"/>)
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant lower case, may not be null</param>
        /// <returns>Culture invariant lower case string, the input instance if no char changes (no allocation)</returns>
        public static String FastToLower(this String str)
        {
            //  One scan for the first char that must change (or isn't ASCII), the string is returned as is if there are none
            var i = AsciiCase.FindChangeOrNonAscii(str, AsciiCase.ToLower);
            if (i < 0)
                return str;
            //  A non ASCII char before any upper case ASCII letter (everything before it is ok)
            if ((str[i] >= 0x80) && InternalFastIsLower(str.AsSpan(i), str.Length - i))
                return str;
            return String.Create(str.Length, str, LowerCasedString);
        }

        /// <summary>
        /// The chars of the culture invariant lower case version of a string (the same chars as <see cref="FastToLower(String)"/>), without a new string:
        /// the chars of the string itself if it's lower case already, else the chars are lower cased into the buffer.
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant lower case</param>
        /// <param name="buffer">Where the lower case chars are put when the string isn't lower case, must have room for the string</param>
        /// <returns>The lower case chars (of the string or in the buffer), same length as the string</returns>
        internal static ReadOnlySpan<Char> FastToLowerChars(String str, Span<Char> buffer)
        {
            var i = AsciiCase.FindChangeOrNonAscii(str, AsciiCase.ToLower);
            if (i < 0)
                return str;
            var s = str.AsSpan();
            if ((s[i] >= 0x80) && InternalFastIsLower(s.Slice(i), s.Length - i))
                return s;
            var dst = buffer.Slice(0, s.Length);
            if (Ascii.ToLower(s, dst, out var done) != OperationStatus.Done)
                s[done..].ToLowerInvariant(dst[done..]);
            return dst;
        }
        /// <summary>
        /// Lower case a whole string, ASCII is converted using SIMD, the rest (if any) is converted using the invariant culture (exactly like TextInfo.ToLower)
        /// </summary>
        static readonly SpanAction<Char, String> LowerCasedString = (dst, src) =>
        {
            var s = src.AsSpan();
            if (Ascii.ToLower(s, dst, out var done) != OperationStatus.Done)
                s[done..].ToLowerInvariant(dst[done..]);
        };

        #endregion//FastToLower


        #region FastToUpper


        /// <summary>
        /// Returns true if a string is all uppercased (invariant), i.e. if <see cref="FastToUpper(string)"/> would return the same string
        /// </summary>
        /// <param name="str">The string to test</param>
        /// <returns>True if all chars are uppercased (or not letters at all)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastIsUpper(this String str)
            => InternalFastIsUpper(str.AsSpan(), str.Length);

        /// <summary>
        /// Returns true if a part of a string is all uppercased (invariant)
        /// </summary>
        /// <param name="str">The string to test</param>
        /// <param name="startIndex">The index of the first character to test</param>
        /// <param name="length">The number of characters to test, a negative value tests the rest of the string</param>
        /// <returns>True if all chars are uppercased (or not letters at all)</returns>
        /// <exception cref="ArgumentOutOfRangeException">The range is outside of the string</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastIsUpper(this String str, int startIndex, int length = -1)
        {
            var s = str.AsSpan(startIndex);
            return InternalFastIsUpper(s, length < 0 ? s.Length : length);

        }

        /// <summary>
        /// Returns true if all chars are uppercased (invariant)
        /// </summary>
        /// <param name="source">The chars</param>
        /// <param name="l">The number of chars (from the start of the source) to test</param>
        /// <returns>True if all chars are uppercased (or not letters at all)</returns>
        static bool InternalFastIsUpper(this ReadOnlySpan<Char> source, int l)
        {
            var s = source[..l];
            // Vectorized: any lower case ASCII letter
            if (s.ContainsAnyInRange('a', 'z'))
                return false;
            // Vectorized: all ASCII (and no lower case ASCII letters)
            var nonAscii = s.IndexOfAnyExceptInRange((Char)0, (Char)0x7f);
            if (nonAscii < 0)
                return true;
            // Non ASCII chars, check them one by one (ASCII chars are known to be ok)
            for (int i = nonAscii; i < s.Length; ++i)
            {
                var c = s[i];
                if (!c.FastIsUpperOrNonLetter())
                    return false;
                // A surrogate pair (a letter outside the BMP) can change even though its single chars don't
                if (Char.IsHighSurrogate(c) && ((i + 1) < s.Length) && Char.IsLowSurrogate(s[i + 1]))
                {
                    var r = new Rune(c, s[++i]);
                    if (Rune.ToUpperInvariant(r) != r)
                        return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Make a culture invariant upper case version of a substring
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant upper case</param>
        /// <param name="startIndex">The index of the first character to convert</param>
        /// <param name="length">The number of characters to convert, a negative value converts the rest of the string</param>
        /// <returns>Culture invariant upper case string (the input string if the whole string is used and nothing changes, else always a new string)</returns>
        /// <exception cref="ArgumentOutOfRangeException">The range is outside of the string</exception>
        public static String FastToUpper(this String str, int startIndex, int length = -1)
        {
            var s = str.AsSpan(startIndex);
            var sl = s.Length;
            if (length < 0)
                length = sl;
            if ((startIndex == 0) && (length == sl))
                return str.FastToUpper();
            // Always allocates, so convert while copying (no need to test if it's already upper cased)
            return String.Create(length, s, UpperCasedSubString);
        }


        /// <summary>
        /// Make a culture invariant upper case version of the first N chars of a string
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant upper case</param>
        /// <param name="length">The number of characters to convert (if it's greater than or equal to the length of the string, the whole string is converted)</param>
        /// <returns>Culture invariant upper case string</returns>
        public static String FastStartToUpper(this String str, int length)
        {
            if (length >= str.Length)
                return str.FastToUpper();
            // Always allocates, so convert while copying (no need to test if it's already upper cased)
            return String.Create(length, str.AsSpan(), UpperCasedSubString);
        }


        /// <summary>
        /// Upper cases the first chars of the source (the state) into a new string
        /// </summary>
        static readonly SpanAction<Char, ReadOnlySpan<Char>> UpperCasedSubString = (str, source) => UpperInto(source[..str.Length], str);

        /// <summary>
        /// Upper cases the source (the state) into a new string, using the invariant culture
        /// </summary>
        static readonly SpanAction<Char, ReadOnlySpan<Char>> UpperCaseSpan = (dst, src) => src.ToUpperInvariant(dst);

        /// <summary>
        /// Make a trimmed culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed culture invariant upper case</param>
        /// <returns>A trimmed culture invariant upper cased string</returns>
        public static String FastTrimToUpper(this String str)
        {
            var t = str.AsSpan().Trim();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at start) culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at start) culture invariant upper case</param>
        /// <returns>A trimmed (at start) culture invariant upper cased string</returns>
        public static String FastTrimStartToUpper(this String str)
        {
            var t = str.AsSpan().TrimStart();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at end) culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at end) culture invariant upper case</param>
        /// <returns>A trimmed (at end) culture invariant upper cased string</returns>
        public static String FastTrimEndToUpper(this String str)
        {
            var t = str.AsSpan().TrimEnd();
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a trimmed culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed culture invariant upper case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed culture invariant upper cased string</returns>
        public static String FastTrimToUpper(this String str, Char trimChar)
        {
            var t = str.AsSpan().Trim(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at start) culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at start) culture invariant upper case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed (at start) culture invariant upper cased string</returns>
        public static String FastTrimStartToUpper(this String str, Char trimChar)
        {
            var t = str.AsSpan().TrimStart(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a trimmed (at end) culture invariant upper case version of a string
        /// </summary>
        /// <param name="str">The string to transform into a trimmed (at end) culture invariant upper case</param>
        /// <param name="trimChar">The character to trim</param>
        /// <returns>A trimmed (at end) culture invariant upper cased string</returns>
        public static String FastTrimEndToUpper(this String str, Char trimChar)
        {
            var t = str.AsSpan().TrimEnd(trimChar);
            var l = t.Length;
            if (l == str.Length)
                return str.FastToUpper();
            return l <= 0 ? String.Empty : String.Create(l, t, UpperCaseSpan);
        }

        /// <summary>
        /// Make a culture invariant upper case version of a string (same result as <see cref="String.ToUpperInvariant"/>)
        /// </summary>
        /// <param name="str">The string to transform into a culture invariant upper case, may not be null</param>
        /// <returns>Culture invariant upper case string, the input instance if no char changes (no allocation)</returns>
        public static String FastToUpper(this String str)
        {
            //  One scan for the first char that must change (or isn't ASCII), the string is returned as is if there are none
            var i = AsciiCase.FindChangeOrNonAscii(str, AsciiCase.ToUpper);
            if (i < 0)
                return str;
            //  A non ASCII char before any lower case ASCII letter (everything before it is ok)
            if ((str[i] >= 0x80) && InternalFastIsUpper(str.AsSpan(i), str.Length - i))
                return str;
            return String.Create(str.Length, str, UpperCasedString);
        }

        /// <summary>
        /// Upper case a whole string, ASCII is converted using SIMD, the rest (if any) is converted using the invariant culture (exactly like TextInfo.ToUpper)
        /// </summary>
        static readonly SpanAction<Char, String> UpperCasedString = (dst, src) =>
        {
            var s = src.AsSpan();
            if (Ascii.ToUpper(s, dst, out var done) != OperationStatus.Done)
                s[done..].ToUpperInvariant(dst[done..]);
        };

        #endregion//FastToUpper

        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) starts with method
        /// </summary>
        /// <param name="str">The string to test, may not be null</param>
        /// <param name="value">The prefix, may not be null</param>
        /// <returns>True if the string starts with the value (always true for an empty value)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastStartsWith(this String str, String value)
        {
            /*if (value == null)
                return str == null;
            if (str == null)
                return false;*/
            var vl = value.Length;
            if (vl > str.Length)
                return false;
            return str.AsSpan(0, value.Length).SequenceEqual(value.AsSpan());
        }

        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) check if a string contains a value at an offset
        /// </summary>
        /// <param name="str">The string to test, may not be null</param>
        /// <param name="value">The value, may not be null</param>
        /// <param name="atOffset">The offset in the string where the value should start</param>
        /// <returns>True if the string contains the value at the offset</returns>
        /// <exception cref="ArgumentOutOfRangeException">The offset is negative</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastStartsWith(this String str, String value, int atOffset)
        {
            /*if (value == null)
                return str == null;
            if (str == null)
                return false;*/
            var vl = value.Length;
            if ((str.Length - atOffset) < vl)
                return false;
            return str.AsSpan(atOffset, vl).SequenceEqual(value.AsSpan());
        }

        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) ends with method
        /// </summary>
        /// <param name="str">The string to test, may not be null</param>
        /// <param name="value">The suffix, may not be null</param>
        /// <returns>True if the string ends with the value</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastEndsWith(this String str, String value)
            => str.EndsWith(value, StringComparison.Ordinal);
/*        {
            var vl = value.Length;
            var sl = str.Length;
            if (vl > sl)
                return false;
            return str.AsSpan(sl - vl, vl).SequenceEqual(value.AsSpan());
        }
*/


        /// <summary>
        /// Find the first occurrence of a string, using an ordinal (case sensitive, culture independent) vectorized search
        /// </summary>
        /// <param name="str">The string to search in, may not be null</param>
        /// <param name="value">The text to search for, may not be null (an empty value is found at 0)</param>
        /// <returns>-1 if not found or the position where the string was found</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastIndexOf(this String str, String value)
            => str.AsSpan().IndexOf(value.AsSpan());

        /// <summary>
        /// Find the first occurrence of a string at or after a position, using an ordinal (case sensitive, culture independent) vectorized search
        /// </summary>
        /// <param name="str">The string to search in, may not be null</param>
        /// <param name="value">The text to search for, may not be null</param>
        /// <param name="startPos">The start position for the search</param>
        /// <returns>-1 if not found or the position (in the whole string) where the string was found</returns>
        /// <exception cref="ArgumentOutOfRangeException">The start position is outside of the string</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastIndexOf(this String str, String value, int startPos)
        {
            var t = str.AsSpan(startPos).IndexOf(value.AsSpan());
            if (t >= 0)
                t += startPos;
            return t;
        }


        /// <summary>
        /// Find the last occurrence of a string, using an ordinal (case sensitive, culture independent) vectorized search
        /// </summary>
        /// <param name="str">The string to search in, may not be null</param>
        /// <param name="value">The text to search for, may not be null</param>
        /// <returns>-1 if not found or the position where the string was found</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastLastIndexOf(this String str, String value)
            => str.AsSpan().LastIndexOf(value.AsSpan());

        /// <summary>
        /// Find the last occurrence of a string that ENDS before a position, using an ordinal (case sensitive, culture independent) vectorized search.
        /// Note that this differs from <see cref="String.LastIndexOf(string, int)"/>, where the start index is the position of the last char that may be part of a match.
        /// </summary>
        /// <param name="str">The string to search in, may not be null</param>
        /// <param name="value">The text to search for, may not be null</param>
        /// <param name="startPos">The exclusive end of the searched range (only str[0..startPos) is searched)</param>
        /// <returns>-1 if not found or the position where the string was found</returns>
        /// <exception cref="ArgumentOutOfRangeException">The start position is negative or greater than the length of the string</exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastLastIndexOf(this String str, String value, int startPos)
            => str.AsSpan(0, startPos).LastIndexOf(value.AsSpan());

        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) equals method
        /// </summary>
        /// <param name="str">A string, may be null</param>
        /// <param name="value">The string to compare with, may be null</param>
        /// <returns>True if the strings are equal (or both are null)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastEquals(this String str, String value)
            => String.Equals(str, value, StringComparison.Ordinal);

//        {
/*            if (value == null)
                return str == null;
            if (str == null)
                return false;
*/
/*return str.AsSpan().SequenceEqual(value.AsSpan());
        }
*/

        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) compare of a part of a string, without allocating a substring
        /// </summary>
        /// <param name="str">The string, may not be null</param>
        /// <param name="strStart">Start offset into the str, equal to str.SubString(strStart, strLen).FastEquals(value)</param>
        /// <param name="strLen">Length of the str, equal to str.SubString(strStart, strLen).FastEquals(value)</param>
        /// <param name="value">The value to compare with, may not be null</param>
        /// <returns>True if the part of the string is equal to the value (false if the range extends beyond the end of the string)</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastSubEquals(this String str, int strStart, int strLen, String value)
        {
/*            if (value == null)
                return str == null;
            if (str == null)
                return false;
*/            var len = value.Length;
            if (len != strLen)
                return false;
            var ml = strStart + len;
            if (str.Length < ml)
                return false;
            return str.AsSpan(strStart, len).SequenceEqual(value.AsSpan());
        }


        /// <summary>
        /// A fast ordinal (case sensitive, culture independent) compare of the end of a string, without allocating a substring
        /// </summary>
        /// <param name="str">The string, may not be null</param>
        /// <param name="strStart">Start offset into the str, equal to str.SubString(strStart).FastEquals(value)</param>
        /// <param name="value">The value to compare with, may not be null</param>
        /// <returns>True if the string from the start offset is equal to the value</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool FastSubEquals(this String str, int strStart, String value)
        {
/*            if (value == null)
                return str == null;
            if (str == null)
                return false;
*/            var len = value.Length;
            var ml = strStart + len;
            if (str.Length != ml)
                return false;
            return str.AsSpan(strStart, len).SequenceEqual(value.AsSpan());
        }


        /// <summary>
        /// Extract keywords from a string (typically camelcased or filenames etc), ex:
        /// "HelloWorld42.txt" => "Hello", "World", "txt"
        /// "myBUNNY_isCool" => "my", "BUNNY", "is", "Cool" (if min len is 2)
        /// "MyFolder/Effects/CoolTorus.glsl" => "My", "Folder", "Effects", "Cool", "Torus", "glsl"
        /// </summary>
        /// <param name="str">The string to extract keywords from, may not be null</param>
        /// <param name="minLen">The minimum length of a keyword (shorter parts are skipped)</param>
        /// <returns>The keywords (lazily enumerated), a keyword is a run of letters that is split before an upper case letter that follows a lower case letter</returns>
        public static IEnumerable<String> ExtractKeywords(this String str, int minLen = 2)
        {
            var l = str.Length;
            int start = 0;
            bool wasUpper = true;
            for (int i = 0; i < l; ++i)
            {
                var c = str[i];
                if (Char.IsLetter(c))
                {
                    bool isUpper = Char.IsUpper(c);
                    if (!isUpper)
                    {
                        wasUpper = false;
                        continue;
                    }
                    if (wasUpper)
                        continue;
                    var pl = i - start;
                    if (pl >= minLen)
                        yield return str.Substring(start, i - start);
                    wasUpper = isUpper;
                    start = i;
                    continue;
                }
                else
                {
                    if (i == start)
                    {
                        start = i + 1;
                        continue;
                    }
                    var pl = i - start;
                    if (pl >= minLen)
                        yield return str.Substring(start, i - start);
                    wasUpper = true;
                    start = i + 1;
                }
            }
            var ll = l - start;
            if (ll >= minLen)
                yield return str.Substring(start);
        }


        /// <summary>
        /// Extract words and numbers, ex:
        /// "'Hello world' what's up in 1974?" => "Hello", "world", "what", "s", "up", "in", "1974"
        /// "The constant PI is approximated with 3.14, or?" => "The", "constant", "PI", "is", "approximated", "with", "3.14", "or"
        /// "An invalid number such as 12.22.21 should be separated" => "An", "invalid", "number", "such", "as", "12.22", "21", "should", "be", "separated"
        /// "The depth was 32.14." => "The", "depth", "was", "32.14"
        /// </summary>
        /// <param name="str">The text, null returns nothing</param>
        /// <returns>The words and numbers (lazily enumerated), a number may contain one '.' (if followed by a digit)</returns>
        public static IEnumerable<String> ExtractWordsAndNumbers(this String str)
        {
            if (str != null)
            {
                var l = str.Length;
                int start = 0;
                bool wasDigit = false;
                bool wasOk = true;
                int dc = 0;
                for (int i = 0; i < l; ++i)
                {
                    var c = str[i];
                    var next = (i + 1) < l ? str[i + 1] : (Char)0;
                    bool isDigit = Char.IsDigit(c);
                    bool isOk = isDigit || Char.IsLetter(c);
                    if (!isOk)
                        if (wasDigit)
                            if (c == '.')
                                if (Char.IsDigit(next))
                                {
                                    isOk = dc == 0;
                                    ++dc;
                                }
                    if (isOk)
                    {
                        wasDigit = isDigit;
                        if (wasOk)
                            continue;
                        dc = 0;
                        start = i;
                        wasOk = true;
                        continue;
                    }
                    if (i == start)
                    {
                        start = i + 1;
                        continue;
                    }
                    yield return str.Substring(start, i - start);
                    start = i + 1;
                    wasDigit = false;
                    wasOk = false;
                }
                if (wasOk)
                {
                    var ll = l - start;
                    if (ll > 0)
                        yield return str.Substring(start);
                }
            }
        }


        /// <summary>
        /// Return a null string if it's an empty string (or null)
        /// </summary>
        /// <param name="str">The string</param>
        /// <returns>null if the string is null or empty</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static String NullIfEmpty(this String str) => String.IsNullOrEmpty(str) ? null : str;

        /// <summary>
        /// Similar to String.Join but excludes all null or empty texts
        /// </summary>
        /// <param name="separator">The separator to insert between the texts (null is the same as empty)</param>
        /// <param name="texts">The texts to join</param>
        /// <returns>null if texts is null, else the joined string (String.Empty if no text is non empty, the text itself if only one is non empty)</returns>
        public static String JoinNonEmpty(String separator, params String[] texts)
            => texts == null ? null : JoinNonEmpty(separator, (ReadOnlySpan<String>)texts);

        /// <summary>
        /// Similar to String.Join but excludes all null or empty texts
        /// </summary>
        /// <param name="separator">The separator to insert between the texts (null is the same as empty)</param>
        /// <param name="texts">The texts to join</param>
        /// <returns>The joined string (String.Empty if no text is non empty, the text itself if only one is non empty)</returns>
        public static String JoinNonEmpty(String separator, params ReadOnlySpan<String> texts)
        {
            int count = 0;
            int total = 0;
            String single = null;
            foreach (var t in texts)
            {
                if (String.IsNullOrEmpty(t))
                    continue;
                ++count;
                total += t.Length;
                single = t;
            }
            if (count <= 1)
                return single ?? String.Empty;
            if (count == texts.Length)
                return String.Join(separator, texts);
            total += (separator?.Length ?? 0) * (count - 1);
            return String.Create(total, new JoinNonEmptyState(separator, texts), JoinNonEmptyAction);
        }

        /// <summary>
        /// The separator and texts of <see cref="JoinNonEmpty(string, ReadOnlySpan{string})"/>, the state when building the string
        /// </summary>
        readonly ref struct JoinNonEmptyState
        {
            public JoinNonEmptyState(String separator, ReadOnlySpan<String> texts)
            {
                Separator = separator;
                Texts = texts;
            }
            public readonly String Separator;
            public readonly ReadOnlySpan<String> Texts;
        }

        /// <summary>
        /// Writes the non empty texts (with separators) into a new string
        /// </summary>
        static readonly SpanAction<Char, JoinNonEmptyState> JoinNonEmptyAction = (dst, state) =>
        {
            var sep = state.Separator.AsSpan();
            bool first = true;
            foreach (var t in state.Texts)
            {
                if (String.IsNullOrEmpty(t))
                    continue;
                if (!first)
                {
                    sep.CopyTo(dst);
                    dst = dst[sep.Length..];
                }
                first = false;
                t.AsSpan().CopyTo(dst);
                dst = dst[t.Length..];
            }
        };


        /// <summary>
        /// Interleaves the characters from two equally length strings.
        /// Ex: "abc", "123" => "a1b2c3".
        /// </summary>
        /// <param name="a">One string, ex: "abc"</param>
        /// <param name="b">Another string, ex: "123"</param>
        /// <returns>The interleaved result, ex: "a1b2c3"</returns>
        /// <exception cref="Exception">The strings have different lengths</exception>
        public static String Interleave(this String a, String b)
        {
            var al = a.Length;
            if (b.Length != al)
                throw new Exception("Must be the same length!");
            // Written directly to the new string (no temporary buffer)
            return String.Create(al + al, (a, b), InterleaveAction);
        }

        /// <summary>
        /// Writes the interleaved chars into a new string
        /// </summary>
        static readonly SpanAction<Char, (String A, String B)> InterleaveAction = (res, state) =>
        {
            var a = state.A.AsSpan();
            var b = state.B.AsSpan();
            var al = a.Length;
            for (int i = 0, o = 0; i < al; ++i)
            {
                res[o] = a[i];
                ++o;
                res[o] = b[i];
                ++o;
            }
        };



        /// <summary>
        /// Check if a word is found in some text, the char before the word may not be a letter, and the char after the word may not be a letter (digits are allowed).
        /// </summary>
        /// <param name="sentence">The text to search, may not be null</param>
        /// <param name="word">The word to find, may not be null (an empty word matches any position that isn't surrounded by letters)</param>
        /// <param name="cmp">The comparison to use (default is ordinal ignore case)</param>
        /// <returns>True if the word was found</returns>
        public static bool ContainsWord(this String sentence, String word, StringComparison cmp = StringComparison.OrdinalIgnoreCase)
        {
            var sl = sentence.Length;
            var wl = word.Length;
            int s = 0;
            for (; ; )
            {
                if (s > sl)
                    return false;
                s = sentence.IndexOf(word, s, cmp);
                if (s < 0)
                    return false;
                var o = s - 1;
                var e = s + wl;
                s = wl == 0 ? (s + 1) : e;
                if (o >= 0)
                    if (Char.IsLetter(sentence[o]))
                        continue;
                if (e < sl)
                    if (Char.IsLetter(sentence[e]))
                        continue;
                return true;
            }
        }

        /// <summary>
        /// Remove all diacritics from a string (replaces them with base values), ex: "Crème brûlée" => "Creme brulee".
        /// The text is decomposed (form D), all non spacing marks are removed, and the result is composed (form C).
        /// </summary>
        /// <param name="text">The text, may not be null</param>
        /// <returns>The text without diacritics, the input instance if it's all ASCII</returns>
        /// <exception cref="ArgumentException">The text contains invalid unicode (ex: unpaired surrogates)</exception>
        [SkipLocalsInit]
        public static string RemoveDiacritics(this string text)
        {
            var src = text.AsSpan();
            // ASCII never contains any diacritics (and is always normalized)
            if (Ascii.IsValid(src))
                return text;
            // Decompose (normalization form D) into a temporary buffer, guess the size (decomposing rarely more than doubles the length),
            // only compute the exact length if the guess was to small (avoids an extra pass)
            var dl = src.Length * 2 + 16;
            char[] rented = null;
            Span<Char> d = dl <= MaxStackChars ? stackalloc Char[dl] : (rented = ArrayPool<Char>.Shared.Rent(dl));
            try
            {
                if (!src.TryNormalize(d, out dl, NormalizationForm.FormD))
                {
                    if (rented != null)
                        ArrayPool<Char>.Shared.Return(rented);
                    dl = src.GetNormalizedLength(NormalizationForm.FormD);
                    rented = ArrayPool<Char>.Shared.Rent(dl);
                    d = rented;
                    if (!src.TryNormalize(d, out dl, NormalizationForm.FormD))
                        throw new InvalidOperationException("Normalization failed");
                }
                // Remove the non spacing marks (in place)
                int o = 0;
                for (int i = 0; i < dl; i++)
                {
                    var c = d[i];
                    if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    {
                        d[o] = c;
                        ++o;
                    }
                }
                var filtered = d[..o];
                // Typically ASCII (or already normalized) when the marks are removed (fast checks, ASCII avoids calling the OS)
                if (Ascii.IsValid(filtered) || filtered.IsNormalized(NormalizationForm.FormC))
                    return new String(filtered);
                // Compose (normalization form C), only the final string is allocated.
                // Composing rarely makes it longer, guess the size and only compute the exact length if the guess was to small
                var cl = o + 16;
                char[] rented2 = null;
                Span<Char> c2 = cl <= MaxStackChars ? stackalloc Char[cl] : (rented2 = ArrayPool<Char>.Shared.Rent(cl));
                try
                {
                    if (!filtered.TryNormalize(c2, out cl, NormalizationForm.FormC))
                    {
                        if (rented2 != null)
                            ArrayPool<Char>.Shared.Return(rented2);
                        cl = filtered.GetNormalizedLength(NormalizationForm.FormC);
                        rented2 = ArrayPool<Char>.Shared.Rent(cl);
                        c2 = rented2;
                        if (!filtered.TryNormalize(c2, out cl, NormalizationForm.FormC))
                            throw new InvalidOperationException("Normalization failed");
                    }
                    return new String(c2[..cl]);
                }
                finally
                {
                    if (rented2 != null)
                        ArrayPool<Char>.Shared.Return(rented2);
                }
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Char>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Remove one set of quotes from a a string (if they exist).
        /// Ex: "apa" => apa
        /// 'banana' => banana
        /// ""monkey"" => "monkey"
        /// Both the first and the last char must be the same quote char (" or ').
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <returns>The text without the outer quotes, or the input if it isn't quoted (null if the input is null)</returns>
        public static string RemoveQuotes(this string text)
        {
            if (text == null)
                return text;
            var tl = text.Length;
            if (tl < 2)
                return text;
            var c = text[0];
            if (c != '"')
                if (c != '\'')
                    return text;
            if (text[tl - 1] != c)
                return text;
            return new string(text.AsSpan(1, tl - 2));
        }


        /// <summary>
        /// Count the number of (non overlapping) occurrences of a substring
        /// </summary>
        /// <param name="text">The text to search, may not be null</param>
        /// <param name="subString">The substring to count (an empty substring is never counted), may not be null</param>
        /// <param name="com">The comparison to use, note that the default is the current culture (ordinal is vectorized)</param>
        /// <returns>The number of occurrences</returns>
        public static int Count(this String text, String subString, StringComparison com = StringComparison.CurrentCulture)
        {
            int c = 0;
            var l = subString.Length;
            // An empty substring would be found everywhere (infinite loop)
            if (l <= 0)
                return 0;
            if (com == StringComparison.Ordinal)
            {
                // Vectorized span search
                var s = text.AsSpan();
                var sub = subString.AsSpan();
                for (; ; )
                {
                    var p = s.IndexOf(sub);
                    if (p < 0)
                        return c;
                    ++c;
                    s = s[(p + l)..];
                }
            }
            for (int p = 0; ;)
            {
                p = text.IndexOf(subString, p, com);
                if (p < 0)
                    return c;
                ++c;
                p += l;
            }
        }


        /// <summary>
        /// Remove all occurrences of some chars from a string.
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <param name="removeChars">The chars to remove, null or empty returns the text as is</param>
        /// <returns>The text without the chars (the input instance if nothing is removed)</returns>
        public static String RemoveChars(this String text, params Char[] removeChars)
        {
            if (removeChars == null)
                return text;
            if (removeChars.Length <= 0)
                return text;
            return InternalRemoveChars(text, removeChars);
        }

        /// <summary>
        /// Remove all occurrences of some chars from a string (no array is allocated for the chars).
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <param name="removeChars">The chars to remove, empty returns the text as is</param>
        /// <returns>The text without the chars (the input instance if nothing is removed)</returns>
        public static String RemoveChars(this String text, params ReadOnlySpan<Char> removeChars)
        {
            if (removeChars.IsEmpty)
                return text;
            return InternalRemoveChars(text, removeChars);
        }

        /// <summary>
        /// Remove all occurrences of some chars from a string.
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <param name="removeChars">The chars to remove, null or empty returns the text as is</param>
        /// <returns>The text without the chars (the input instance if nothing is removed)</returns>
        public static String RemoveChars(this String text, String removeChars)
        {
            if (removeChars == null)
                return text;
            if (removeChars.Length <= 0)
                return text;
            return InternalRemoveChars(text, removeChars.AsSpan());
        }

        /// <summary>
        /// Remove all occurrences of some chars from a string.
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <param name="removeChars">The chars to remove, null or empty returns the text as is</param>
        /// <returns>The text without the chars (the input instance if nothing is removed)</returns>
        [SkipLocalsInit]
        public static String RemoveChars(this String text, IReadOnlySet<Char> removeChars)
        {
            if (removeChars == null)
                return text;
            if (removeChars.Count <= 0)
                return text;
            if (text == null)
                return text;
            var s = text.AsSpan();
            var l = s.Length;
            int first = 0;
            while ((first < l) && !removeChars.Contains(s[first]))
                ++first;
            if (first >= l)
                return text;
            char[] rented = null;
            Span<Char> o = l <= MaxStackChars ? stackalloc Char[l] : (rented = ArrayPool<Char>.Shared.Rent(l));
            try
            {
                s[..first].CopyTo(o);
                int d = first;
                for (int i = first + 1; i < l; ++i)
                {
                    var c = s[i];
                    if (removeChars.Contains(c))
                        continue;
                    o[d] = c;
                    ++d;
                }
                return new String(o[..d]);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Char>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Remove all occurrences of some chars (vectorized search, no allocations except for the result)
        /// </summary>
        /// <param name="text">The text, may be null</param>
        /// <param name="remove">The chars to remove</param>
        /// <returns>The text without the chars (the input instance if nothing is removed)</returns>
        [SkipLocalsInit]
        static String InternalRemoveChars(String text, ReadOnlySpan<Char> remove)
        {
            if (text == null)
                return text;
            var s = text.AsSpan();
            var first = s.IndexOfAny(remove);
            if (first < 0)
                return text;
            var l = s.Length;
            char[] rented = null;
            Span<Char> o = l <= MaxStackChars ? stackalloc Char[l] : (rented = ArrayPool<Char>.Shared.Rent(l));
            try
            {
                s[..first].CopyTo(o);
                int d = first;
                s = s[(first + 1)..];
                for (; ; )
                {
                    var next = s.IndexOfAny(remove);
                    if (next < 0)
                    {
                        s.CopyTo(o[d..]);
                        d += s.Length;
                        break;
                    }
                    s[..next].CopyTo(o[d..]);
                    d += next;
                    s = s[(next + 1)..];
                }
                return new String(o[..d]);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<Char>.Shared.Return(rented);
            }
        }

    }



}
