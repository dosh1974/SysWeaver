using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SysWeaver
{
    /// <summary>
    /// The format of a credentials file (see <see cref="CredentialFileSealer"/>).
    /// </summary>
    public enum CredentialFileFormat
    {
        /// <summary>
        /// Not a known format (or empty), the file is never changed.
        /// </summary>
        Unknown = 0,
        /// <summary>
        /// A single string, ex: an API token (read by <see cref="ApiKeyParams"/>).
        /// </summary>
        Key,
        /// <summary>
        /// A single "user:key" line, ex: basic auth credentials (read by <see cref="CredentialParams"/> or <see cref="ApiKeyParams"/>), or a single SimpleAuthorizer user "user:key:tokens:domain".
        /// These two can't always be separated, so everything after the first ':' is sealed (a password verifier isn't sealed).
        /// </summary>
        UserKey,
        /// <summary>
        /// Multiple "user:key[:tokens[:domain]]" lines, a SimpleAuthorizer user list, only the key field of each line is sealed.
        /// </summary>
        UserList,
    }

    /// <summary>
    /// The type of a value in a credentials file.
    /// </summary>
    public enum CredentialValueType
    {
        /// <summary>
        /// A single string (API token).
        /// </summary>
        Key,
        /// <summary>
        /// A plain text password (or key) of a "user:key" line.
        /// </summary>
        Password,
        /// <summary>
        /// A password proof (SCRAM verifier, "$s1$..."), never sealed.
        /// </summary>
        Verifier,
        /// <summary>
        /// A legacy password hash (44 chars Base64 = 32 bytes), these are no longer valid and are never sealed.
        /// </summary>
        LegacyHash,
    }

    /// <summary>
    /// The result of sealing / unsealing a value in a credentials file.
    /// </summary>
    public enum CredentialSealResult
    {
        /// <summary>
        /// The value was (or would be in a preview) sealed.
        /// </summary>
        Sealed,
        /// <summary>
        /// The value was (or would be in a preview) unsealed.
        /// </summary>
        Unsealed,
        /// <summary>
        /// The value is already sealed, ignored.
        /// </summary>
        AlreadySealed,
        /// <summary>
        /// The value isn't sealed, ignored.
        /// </summary>
        NotSealed,
        /// <summary>
        /// The value is a legacy password hash, ignored (they are invalid, sealing it would only hide that).
        /// </summary>
        LegacyHash,
        /// <summary>
        /// The value is a password verifier ("$s1$..."), not sealed (it's not a secret, it can't be used to sign in).
        /// </summary>
        Verifier,
        /// <summary>
        /// Failed to seal / unseal the value, see <see cref="CredentialSealItem.Error"/>.
        /// </summary>
        Failed,
    }

    /// <summary>
    /// A value in a credentials file.
    /// </summary>
    public sealed class CredentialSealItem
    {
        /// <summary>
        /// The line number (1 based)
        /// </summary>
        public int LineNumber { get; init; }
        /// <summary>
        /// The user name, null for a <see cref="CredentialValueType.Key"/>.
        /// </summary>
        public String User { get; init; }
        /// <summary>
        /// The (plain text) value type.
        /// </summary>
        public CredentialValueType Type { get; init; }
        /// <summary>
        /// What was done.
        /// </summary>
        public CredentialSealResult Result { get; init; }
        /// <summary>
        /// The current value (the part of the line that is sealed / unsealed).
        /// </summary>
        public String From { get; init; }
        /// <summary>
        /// The new value, null if nothing changed (or when sealing in a preview, the sealed value isn't computed).
        /// </summary>
        public String To { get; init; }
        /// <summary>
        /// The error message if <see cref="Result"/> is <see cref="CredentialSealResult.Failed"/>.
        /// </summary>
        public String Error { get; init; }
        /// <summary>
        /// True if the value looks like a legacy password hash but was sealed anyway (force, a single "user:key" line, ex: a key of another system).
        /// </summary>
        public bool Forced { get; init; }
    }

    /// <summary>
    /// The result of <see cref="CredentialFileSealer.Process(string, bool, bool, bool)"/>.
    /// </summary>
    public sealed class CredentialFileSealResults
    {
        /// <summary>
        /// The detected format.
        /// </summary>
        public CredentialFileFormat Format { get; init; }
        /// <summary>
        /// Why the format is unknown (null if known).
        /// </summary>
        public String Reason { get; init; }
        /// <summary>
        /// The values found.
        /// </summary>
        public IReadOnlyList<CredentialSealItem> Items { get; init; } = [];
        /// <summary>
        /// The new file content, null if nothing changed (or a preview, or if any value failed).
        /// </summary>
        public Byte[] NewData { get; init; }
        /// <summary>
        /// True if the file was written.
        /// </summary>
        public bool Written { get; internal set; }
    }

    /// <summary>
    /// Seal / unseal (see <see cref="SealedValue"/>) the secrets in credential files, in place.
    /// </summary>
    /// <remarks>
    /// Known formats (blank lines and comments, lines starting with '#' or '//', are kept as is):
    /// - A single string (API token).
    /// - A single "user:key" line (API keys, basic auth styled), can also be a single SimpleAuthorizer user (they can't be separated), so everything after the first ':' is sealed.
    /// - Multiple "user:key[:tokens[:domain]]" lines (SimpleAuthorizer user lists, '|' is also a separator), only the key field is sealed.
    /// A key that is a password verifier ("$s1$...") is never sealed (not a secret, it can't be used to sign in), nor is a legacy password hash (44 chars Base64, it's invalid, sealing it would only hide that),
    /// unless forced and the file is a single "user:key" line without more fields (a key of another system that happens to look like a hash).
    /// Sealed verifiers are unsealed when unsealing.
    /// Since readers unseal every sealed value in a line (<see cref="SealedValue.UnsealText(string)"/>), the unsealed line is identical to the original line.
    /// </remarks>
    public static class CredentialFileSealer
    {
        /// <summary>
        /// Larger files are never processed (not a credentials file).
        /// </summary>
        public const int MaxFileSize = 64 * 1024;

        static readonly Byte[] Utf8Bom = [0xef, 0xbb, 0xbf];

        /// <summary>
        /// Seal or unseal the values of a credentials file (in place, written using <see cref="AtomicFile.Replace"/>).
        /// </summary>
        /// <param name="fileName">The file name</param>
        /// <param name="seal">True to seal, false to unseal</param>
        /// <param name="preview">If true, the file isn't changed (and when sealing, the sealed values aren't computed)</param>
        /// <param name="force">If true (and sealing), a single "user:key" line (no more fields) whose key looks like a legacy password hash is sealed anyway (a key of another system)</param>
        /// <returns>The results</returns>
        /// <exception cref="IOException">The file can't be read or written</exception>
        public static CredentialFileSealResults Process(String fileName, bool seal, bool preview, bool force = false)
        {
            var fi = new FileInfo(fileName);
            if (!fi.Exists)
                throw new FileNotFoundException("File not found", fileName);
            if (fi.Length > MaxFileSize)
                return new CredentialFileSealResults { Reason = "The file is too large (" + fi.Length + " bytes, max " + MaxFileSize + ")" };
            var r = Analyze(File.ReadAllBytes(fileName), seal, preview, force);
            if ((!preview) && (r.NewData != null))
            {
                AtomicFile.Replace(fileName, r.NewData);
                r.Written = true;
            }
            return r;
        }

        /// <summary>
        /// Seal the values of credentials file data (in memory, nothing is written).
        /// </summary>
        /// <param name="data">The file data (UTF-8, with or without a BOM)</param>
        /// <param name="results">The results (check <see cref="CredentialFileSealResults.Format"/> and the <see cref="CredentialFileSealResults.Items"/>)</param>
        /// <param name="force">If true, a single "user:key" line (no more fields) whose key looks like a legacy password hash is sealed anyway (a key of another system)</param>
        /// <returns>The sealed data, the input data if nothing needed to be sealed, or null if the format is unknown or sealing failed</returns>
        public static Byte[] SealData(ReadOnlySpan<Byte> data, out CredentialFileSealResults results, bool force = false)
        {
            var r = Analyze(data, true, false, force);
            results = r;
            if (r.Format == CredentialFileFormat.Unknown)
                return null;
            foreach (var x in r.Items)
                if (x.Result == CredentialSealResult.Failed)
                    return null;
            return r.NewData ?? data.ToArray();
        }

        /// <summary>
        /// Unseal all sealed values in some (text) data, everything else is kept as is (byte identical to the data before it was sealed).
        /// </summary>
        /// <param name="data">The data (UTF-8 text, with or without a BOM)</param>
        /// <returns>The unsealed data, or null if the data contains no sealed values (or isn't UTF-8 text)</returns>
        /// <exception cref="Exception">A sealed value can't be unsealed (corrupt or sealed on another machine)</exception>
        public static Byte[] UnsealData(ReadOnlySpan<Byte> data)
        {
            if (data.IndexOf(PrefixBytes) < 0)
                return null;
            String text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
            return Encoding.UTF8.GetBytes(SealedValue.UnsealText(text));
        }

        static readonly Byte[] PrefixBytes = Encoding.ASCII.GetBytes(SealedValue.Prefix);

        static bool IsPasswordHash(ReadOnlySpan<Char> pwd)
        {
            if (pwd.Length != 44)
                return false;
            Span<Byte> d = stackalloc byte[33];
            return Convert.TryFromBase64Chars(pwd, d, out var w) && (w == 32);
        }

        const String VerifierPrefix = "$s1$";

        static CredentialValueType GetType(ReadOnlySpan<Char> pwd)
        {
            if (pwd.StartsWith(VerifierPrefix, StringComparison.Ordinal))
                return CredentialValueType.Verifier;
            if (IsPasswordHash(pwd))
                return CredentialValueType.LegacyHash;
            return CredentialValueType.Password;
        }

        /// <summary>
        /// Chars that are never part of a key or a user name (detects other formats, ex: json, xml, ini)
        /// </summary>
        static bool IsBadChar(Char c) => (c < ' ') || (c == '"') || (c == '\'') || (c == '{') || (c == '}') || (c == '[') || (c == ']') || (c == '<') || (c == '>') || (c == '=');

        static readonly Char[] FieldSeparators = [':', '|'];

        sealed class ValueLine
        {
            public int LineNumber;
            /// <summary>
            /// Start of the line in the text
            /// </summary>
            public int Start;
            public String Line;
            /// <summary>
            /// Start of the trimmed line content (in the line)
            /// </summary>
            public int TrimStart;
            /// <summary>
            /// End of the trimmed line content (in the line)
            /// </summary>
            public int TrimEnd;
            public String User;
            /// <summary>
            /// Start of the key / password field (in the line)
            /// </summary>
            public int KeyStart;
            /// <summary>
            /// End of the key / password field (in the line), the next field separator or the trimmed end
            /// </summary>
            public int KeyEnd;
        }

        /// <summary>
        /// Seal or unseal the values of credentials file data.
        /// </summary>
        /// <param name="data">The file data (UTF-8, with or without a BOM)</param>
        /// <param name="seal">True to seal, false to unseal</param>
        /// <param name="preview">If true, the sealed values aren't computed (unsealed values are), and <see cref="CredentialFileSealResults.NewData"/> is null</param>
        /// <param name="force">If true (and sealing), a single "user:key" line (no more fields) whose key looks like a legacy password hash is sealed anyway (a key of another system)</param>
        /// <returns>The results</returns>
        public static CredentialFileSealResults Analyze(ReadOnlySpan<Byte> data, bool seal, bool preview, bool force = false)
        {
            if (data.Length > MaxFileSize)
                return new CredentialFileSealResults { Reason = "The data is too large (" + data.Length + " bytes, max " + MaxFileSize + ")" };
            var hasBom = data.StartsWith(Utf8Bom);
            String text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(hasBom ? data.Slice(3) : data);
            }
            catch (DecoderFallbackException)
            {
                return new CredentialFileSealResults { Reason = "Not UTF-8 text" };
            }
            //  Find the value lines
            var lines = new List<ValueLine>();
            int keyLines = 0;
            int pos = 0;
            int lineNumber = 0;
            var tl = text.Length;
            while (pos < tl)
            {
                ++lineNumber;
                var end = text.IndexOf('\n', pos);
                if (end < 0)
                    end = tl;
                var lineEnd = ((end > pos) && (text[end - 1] == '\r')) ? end - 1 : end;
                var line = text.Substring(pos, lineEnd - pos);
                var lineStart = pos;
                pos = end + 1;
                var ts = 0;
                var te = line.Length;
                while ((ts < te) && Char.IsWhiteSpace(line[ts]))
                    ++ts;
                while ((te > ts) && Char.IsWhiteSpace(line[te - 1]))
                    --te;
                if (ts >= te)
                    continue;
                if ((line[ts] == '#') || ((te - ts >= 2) && (line[ts] == '/') && (line[ts + 1] == '/')))
                    continue;
                for (int i = ts; i < te; ++i)
                {
                    var c = line[i];
                    if ((c < ' ') && (c != '\t'))
                        return new CredentialFileSealResults { Reason = "Line " + lineNumber + " contains control characters (binary data?)" };
                }
                var v = new ValueLine
                {
                    LineNumber = lineNumber,
                    Start = lineStart,
                    Line = line,
                    TrimStart = ts,
                    TrimEnd = te,
                };
                var ci = line.IndexOf(':', ts, te - ts);
                if (ci < 0)
                {
                    //  A single string, no white space (or other suspicious chars) allowed, '=' is allowed (Base64, license keys)
                    for (int i = ts; i < te; ++i)
                    {
                        var c = line[i];
                        if (Char.IsWhiteSpace(c) || ((c != '=') && IsBadChar(c)))
                            return new CredentialFileSealResults { Reason = "Line " + lineNumber + " is neither a key (no white space) nor a \"user:key\" line" };
                    }
                    v.KeyStart = ts;
                    v.KeyEnd = te;
                    ++keyLines;
                }
                else
                {
                    var user = line.AsSpan(ts, ci - ts).TrimEnd();
                    if (user.Length <= 0)
                        return new CredentialFileSealResults { Reason = "Line " + lineNumber + " has an empty user name" };
                    foreach (var c in user)
                        if (IsBadChar(c))
                            return new CredentialFileSealResults { Reason = "Line " + lineNumber + " has an invalid user name (not a \"user:key\" line)" };
                    v.User = user.ToString();
                    var ks = ci + 1;
                    while ((ks < te) && Char.IsWhiteSpace(line[ks]))
                        ++ks;
                    var ke = line.IndexOfAny(FieldSeparators, ks, te - ks);
                    if (ke < 0)
                        ke = te;
                    while ((ke > ks) && Char.IsWhiteSpace(line[ke - 1]))
                        --ke;
                    if (ke <= ks)
                        return new CredentialFileSealResults { Reason = "Line " + lineNumber + " has an empty key / password" };
                    v.KeyStart = ks;
                    v.KeyEnd = ke;
                }
                lines.Add(v);
            }
            var lc = lines.Count;
            if (lc <= 0)
                return new CredentialFileSealResults { Reason = "No key or user:key line found" };
            if ((lc > 1) && (keyLines > 0))
                return new CredentialFileSealResults { Reason = "Multiple lines that aren't all \"user:key\" lines" };
            var format = lc > 1 ? CredentialFileFormat.UserList : (keyLines > 0 ? CredentialFileFormat.Key : CredentialFileFormat.UserKey);
            //  Process
            var items = new List<CredentialSealItem>(lc);
            var changes = new List<(int Start, int Length, String Value)>();
            bool failed = false;
            foreach (var v in lines)
            {
                var line = v.Line;
                var isKey = v.User == null;
                var keyField = line.AsSpan(v.KeyStart, v.KeyEnd - v.KeyStart);
                if (seal)
                {
                    var type = isKey ? CredentialValueType.Key : GetType(keyField);
                    if (SealedValue.ContainsSealed(line))
                    {
                        items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.AlreadySealed, From = line.Substring(v.KeyStart, v.TrimEnd - v.KeyStart) });
                        continue;
                    }
                    //  Forced: a single "user:key" line without more fields (never a user list or "user:key:tokens") is a key of another system that looks like a hash
                    var forced = force && (type == CredentialValueType.LegacyHash) && (format == CredentialFileFormat.UserKey) && (v.KeyEnd == v.TrimEnd);
                    if (forced)
                        type = CredentialValueType.Password;
                    if (type == CredentialValueType.LegacyHash)
                    {
                        items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.LegacyHash, From = keyField.ToString() });
                        continue;
                    }
                    if (type == CredentialValueType.Verifier)
                    {
                        items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.Verifier, From = keyField.ToString() });
                        continue;
                    }
                    //  A single user:password line can be a CredentialParams line (where the password can contain ':' or '|') or a SimpleAuthorizer line (user:key:tokens:domain).
                    //  Seal everything after the first ':' so the password is never partially visible (readers unseal before parsing, so both work).
                    var se = format == CredentialFileFormat.UserKey ? v.TrimEnd : v.KeyEnd;
                    var value = line.Substring(v.KeyStart, se - v.KeyStart);
                    String sealedValue = null;
                    if (!preview)
                    {
                        try
                        {
                            sealedValue = SealedValue.Seal(value);
                            if (SealedValue.Unseal(sealedValue) != value)
                                throw new CryptographicException("Seal verification failed");
                        }
                        catch (Exception ex)
                        {
                            failed = true;
                            items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.Failed, From = value, Error = ex.Message });
                            continue;
                        }
                        changes.Add((v.Start + v.KeyStart, value.Length, sealedValue));
                    }
                    items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.Sealed, From = value, To = sealedValue, Forced = forced });
                    continue;
                }
                //  Unseal every sealed value of the line
                int p = 0;
                bool any = false;
                for (; ; )
                {
                    var i = SealedValue.FindSealed(line, p, out var len);
                    if (i < 0)
                        break;
                    any = true;
                    p = i + len;
                    var token = line.Substring(i, len);
                    CredentialValueType type = CredentialValueType.Key;
                    try
                    {
                        var plain = SealedValue.Unseal(token);
                        if (plain.AsSpan().IndexOfAny('\r', '\n') >= 0)
                            throw new InvalidDataException("The unsealed value contains line breaks");
                        if (!isKey)
                            type = GetType(plain.AsSpan().Trim());
                        changes.Add((v.Start + i, len, plain));
                        items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = CredentialSealResult.Unsealed, From = token, To = plain });
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = isKey ? CredentialValueType.Key : CredentialValueType.Password, Result = CredentialSealResult.Failed, From = token, Error = ex.Message });
                    }
                }
                if (!any)
                {
                    var type = isKey ? CredentialValueType.Key : GetType(keyField);
                    items.Add(new CredentialSealItem { LineNumber = v.LineNumber, User = v.User, Type = type, Result = type == CredentialValueType.LegacyHash ? CredentialSealResult.LegacyHash : CredentialSealResult.NotSealed, From = keyField.ToString() });
                }
            }
            //  Build the new data (never a partial update)
            Byte[] newData = null;
            if ((!preview) && (!failed) && (changes.Count > 0))
            {
                var sb = new StringBuilder(text.Length + changes.Count * 128);
                int tp = 0;
                foreach (var (start, length, value) in changes)
                {
                    sb.Append(text, tp, start - tp);
                    sb.Append(value);
                    tp = start + length;
                }
                sb.Append(text, tp, text.Length - tp);
                var enc = Encoding.UTF8.GetBytes(sb.ToString());
                newData = hasBom ? [.. Utf8Bom, .. enc] : enc;
            }
            return new CredentialFileSealResults
            {
                Format = format,
                Items = items,
                NewData = newData,
            };
        }

    }
}
