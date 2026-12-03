using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SysWeaver
{
    public static partial class StringTools
    {
        /// <summary>
        /// The number of guesses <see cref="Protect(String)"/> aims for: the hidden part of a value must have at least this many possible values
        /// (4 hidden digits or 3 hidden letters), counting 10 per digit, 26 per letter and 16 per other char.
        /// </summary>
        public const double ProtectMinGuesses = 10000;

        /// <summary>
        /// A value without white space of at least this many chars (base64 / hex / url safe chars only) is treated as a key, token or encoded data
        /// by <see cref="Protect(String)"/>: at most 10% of it is shown
        /// </summary>
        public const int ProtectKeyMinLength = 16;

        /// <summary>
        /// The char that replaces the hidden chars of <see cref="Protect(String)"/>
        /// </summary>
        public const char ProtectChar = '*';

        /// <summary>
        /// The hidden part of a key (see <see cref="ProtectKeyMinLength"/>) is replaced by at most this many <see cref="ProtectChar"/>'s
        /// (the length of long keys and encoded data isn't kept)
        /// </summary>
        const int ProtectKeyMaxChars = 16;

        /// <summary>
        /// Top level domains up to this long are shown by <see cref="Protect(String)"/> ("com", "se", "info"), longer ones are masked like any
        /// other label (a "john.smith" would otherwise show the last name)
        /// </summary>
        const int ProtectMaxShownTld = 4;

        /// <summary>
        /// Mask a value so that it can be shown (logs, admin pages) without revealing it: the value can be recognized by someone who knows it,
        /// but not guessed from what is shown. Recognized values get a dedicated mask, the hidden part of any value needs at least
        /// <see cref="ProtectMinGuesses"/> guesses (4 digits / 3 letters) when the value is long enough to allow it (shorter values are masked completely):
        /// <list type="bullet">
        /// <item>E-mail addresses: the first char of the local part (only when enough is left hidden) and the domain as a host name: "john.doe@example.com" => "j*******@e******.com".</item>
        /// <item>IPv4 addresses: the first two octets (and a port): "192.168.10.20:80" => "192.168.*.*:80".</item>
        /// <item>IPv6 addresses: the first three groups (a /48): "2001:db8:85a3::8a2e:370:7334" => "2001:db8:85a3:*:*:*:*:*", an IPv4 mapped address as IPv4.</item>
        /// <item>Host (DNS) names: the first char of every label and a short top level domain: "mail.example.com" => "m***.e******.com".</item>
        /// <item>Phone numbers (7 to 15 digits, an optional leading +, spaces, '-', '.', '/' and parentheses): at most the first 3 and the last 2 digits,
        /// at least 4 (and at least all but 5) digits are hidden, the formatting is kept: "+46 70 123 45 67" => "+46 7* *** ** 67".</item>
        /// <item>URL's (scheme://host...): the scheme, the host as above, the port and at most 10% of the rest, user info is hidden: "https://user:pw@example.com/reset?token=abc" => "https://***@e******.com/r**************".</item>
        /// <item>Keys, tokens and encoded data (no white space, at least <see cref="ProtectKeyMinLength"/> base64 / hex / url safe chars, or a PEM block):
        /// at most 10% is shown (half at the start, half at the end), the rest is replaced by at most 16 <see cref="ProtectChar"/>'s.</item>
        /// <item>Any other text: the first char of every word (run of letters and digits) of at least 3 chars, separators (white space, punctuation) are kept:
        /// "John Smith" => "J*** S****". If that leaves too little hidden, every letter and digit is hidden.</item>
        /// </list>
        /// White space around the value is kept as is. Masked chars are replaced by <see cref="ProtectChar"/>, one per char (except for keys).
        /// The mask is meant for display, it is NOT a hash or an encryption: the same input always gives the same output and different inputs can give the same output.
        /// </summary>
        /// <param name="value">The value to protect, may be null</param>
        /// <returns>The protected value, the input if it is null, empty or only white space</returns>
        public static String Protect(String value)
        {
            if (String.IsNullOrEmpty(value))
                return value;
            int start = 0;
            int end = value.Length;
            while ((start < end) && Char.IsWhiteSpace(value[start]))
                ++start;
            while ((end > start) && Char.IsWhiteSpace(value[end - 1]))
                --end;
            if (start >= end)
                return value;
            var s = value.AsSpan(start, end - start);
            var sb = new StringBuilder(s.Length + 8);
            sb.Append(value, 0, start);
            ProtectCore(sb, s);
            sb.Append(value, end, value.Length - end);
            return sb.ToString();
        }

        /// <summary>
        /// Protect a trimmed (non empty) value, see <see cref="Protect(String)"/>
        /// </summary>
        static void ProtectCore(StringBuilder sb, ReadOnlySpan<char> s)
        {
            if (s.IndexOf("-----BEGIN", StringComparison.Ordinal) >= 0)
            {
                ProtectKey(sb, s);
                return;
            }
            if (s.IndexOfAny(" \t\r\n") < 0)
            {
                if (TryProtectUrl(sb, s))
                    return;
                if (TryProtectEmail(sb, s))
                    return;
                if (TryProtectIp(sb, s))
                    return;
                if (IsHost(s))
                {
                    ProtectHost(sb, s);
                    return;
                }
            }
            if (TryProtectPhone(sb, s))
                return;
            if (IsKeyLike(s))
            {
                ProtectKey(sb, s);
                return;
            }
            ProtectText(sb, s);
        }

        /// <summary>
        /// The number of values a hidden char can have
        /// </summary>
        static double ProtectGuesses(char c)
        {
            if (Char.IsAsciiDigit(c))
                return 10;
            if (Char.IsLetter(c))
                return 26;
            return 16;
        }

        static double ProtectGuesses(ReadOnlySpan<char> hidden)
        {
            double g = 1;
            foreach (var c in hidden)
            {
                g *= ProtectGuesses(c);
                if (g >= ProtectMinGuesses)
                    return g;
            }
            return g;
        }

        /// <summary>
        /// A key, token or encoded data: at least <see cref="ProtectKeyMinLength"/> chars from the base64, base64url, hex and url safe sets
        /// (ex: an api key, a JWT, a GUID, a hash)
        /// </summary>
        static bool IsKeyLike(ReadOnlySpan<char> s)
        {
            if (s.Length < ProtectKeyMinLength)
                return false;
            foreach (var c in s)
            {
                if (Char.IsAsciiLetterOrDigit(c))
                    continue;
                switch (c)
                {
                    case '+':
                    case '/':
                    case '=':
                    case '-':
                    case '_':
                    case '.':
                    case '~':
                    case ':':
                    case '%':
                        continue;
                }
                return false;
            }
            return true;
        }

        /// <summary>
        /// Show at most 10% of the value (half at the start, half at the end), the rest is replaced by at most <see cref="ProtectKeyMaxChars"/> chars
        /// </summary>
        static void ProtectKey(StringBuilder sb, ReadOnlySpan<char> s)
        {
            var l = s.Length;
            var show = l / 10;
            var head = (show + 1) >> 1;
            var tail = show - head;
            sb.Append(s.Slice(0, head));
            sb.Append(ProtectChar, Math.Min(l - show, ProtectKeyMaxChars));
            sb.Append(s.Slice(l - tail));
        }

        /// <summary>
        /// Free text: the first char of every word (letters and digits) of at least 3 chars, everything if too little is hidden
        /// </summary>
        static void ProtectText(StringBuilder sb, ReadOnlySpan<char> s)
        {
            var l = s.Length;
            //  How much is hidden when the first char of the longer words is shown
            double g = 1;
            for (int i = 0; (i < l) && (g < ProtectMinGuesses); ++i)
            {
                var c = s[i];
                if (!Char.IsLetterOrDigit(c))
                    continue;
                if (IsShownWordStart(s, i))
                    continue;
                g *= ProtectGuesses(c);
            }
            var showFirst = g >= ProtectMinGuesses;
            for (int i = 0; i < l; ++i)
            {
                var c = s[i];
                if (!Char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                    continue;
                }
                sb.Append((showFirst && IsShownWordStart(s, i)) ? c : ProtectChar);
            }
        }

        /// <summary>
        /// True if the char at <paramref name="i"/> (a letter or digit) starts a word of at least 3 letters / digits
        /// </summary>
        static bool IsShownWordStart(ReadOnlySpan<char> s, int i)
        {
            if ((i > 0) && Char.IsLetterOrDigit(s[i - 1]))
                return false;
            var l = s.Length;
            return ((i + 2) < l) && Char.IsLetterOrDigit(s[i + 1]) && Char.IsLetterOrDigit(s[i + 2]);
        }

        /// <summary>
        /// local@host: the first char of the local part when enough is left hidden (else all of it), the host as a host name or IP address
        /// </summary>
        static bool TryProtectEmail(StringBuilder sb, ReadOnlySpan<char> s)
        {
            var at = s.LastIndexOf('@');
            if (at <= 0)
                return false;
            var local = s.Slice(0, at);
            var host = s.Slice(at + 1);
            //  An address literal: user@[192.168.0.1]
            var literal = (host.Length > 2) && (host[0] == '[') && (host[host.Length - 1] == ']');
            if (literal ? !IsIp(host.Slice(1, host.Length - 2)) : !IsHost(host))
                return false;
            var showFirst = ProtectGuesses(local.Slice(1)) >= ProtectMinGuesses;
            if (showFirst)
                sb.Append(local[0]);
            sb.Append(ProtectChar, showFirst ? local.Length - 1 : local.Length);
            sb.Append('@');
            if (literal)
            {
                sb.Append('[');
                TryProtectIp(sb, host.Slice(1, host.Length - 2));
                sb.Append(']');
            }
            else
                ProtectHost(sb, host);
            return true;
        }

        /// <summary>
        /// scheme://[userinfo@]host[:port][rest]
        /// </summary>
        static bool TryProtectUrl(StringBuilder sb, ReadOnlySpan<char> s)
        {
            var sep = s.IndexOf("://", StringComparison.Ordinal);
            if (sep <= 0)
                return false;
            var scheme = s.Slice(0, sep);
            if (!Char.IsAsciiLetter(scheme[0]))
                return false;
            foreach (var c in scheme)
                if (!(Char.IsAsciiLetterOrDigit(c) || (c == '+') || (c == '-') || (c == '.')))
                    return false;
            var rest = s.Slice(sep + 3);
            var authEnd = rest.IndexOfAny("/?#");
            if (authEnd < 0)
                authEnd = rest.Length;
            var auth = rest.Slice(0, authEnd);
            var path = rest.Slice(authEnd);
            var userEnd = auth.LastIndexOf('@');
            var hostPort = userEnd >= 0 ? auth.Slice(userEnd + 1) : auth;
            //  The port (not for a bare IPv6 address, those are in brackets in a URL)
            var portStart = hostPort.LastIndexOf(':');
            if ((portStart >= 0) && (hostPort.Slice(portStart + 1).ContainsAnyExcept("0123456789") || (hostPort.LastIndexOf(']') > portStart)))
                portStart = -1;
            var host = portStart >= 0 ? hostPort.Slice(0, portStart) : hostPort;
            var bracketed = (host.Length > 2) && (host[0] == '[') && (host[host.Length - 1] == ']');
            var hostOnly = bracketed ? host.Slice(1, host.Length - 2) : host;
            var isIp = IsIp(hostOnly);
            if ((!isIp) && (bracketed || ((host.Length > 0) && !IsHost(host) && !IsSingleLabel(host))))
                return false;
            sb.Append(scheme);
            sb.Append("://");
            if (userEnd >= 0)
            {
                sb.Append(ProtectChar, 3);
                sb.Append('@');
            }
            if (bracketed)
                sb.Append('[');
            if (isIp)
                TryProtectIp(sb, hostOnly);
            else if (IsHost(host))
                ProtectHost(sb, host);
            else
                ProtectText(sb, host);
            if (bracketed)
                sb.Append(']');
            if (portStart >= 0)
                sb.Append(hostPort.Slice(portStart));
            if (path.Length > 0)
            {
                //  Keep the first separator, the path and query can hold anything (tokens, names): at most 10% is shown
                sb.Append(path[0]);
                if (path.Length > 1)
                    ProtectKey(sb, path.Slice(1));
            }
            return true;
        }

        /// <summary>
        /// A host name without a dot (ex: localhost, a NetBIOS name)
        /// </summary>
        static bool IsSingleLabel(ReadOnlySpan<char> s) => IsLabel(s);

        static bool IsLabel(ReadOnlySpan<char> label)
        {
            var l = label.Length;
            if ((l <= 0) || (l > 63))
                return false;
            if ((label[0] == '-') || (label[l - 1] == '-'))
                return false;
            foreach (var c in label)
                if (!(Char.IsLetterOrDigit(c) || (c == '-') || (c == '_')))
                    return false;
            return true;
        }

        /// <summary>
        /// A DNS name: at least two labels (letters, digits, '-', '_'), a top level domain of letters (or punycode), an optional trailing dot
        /// </summary>
        static bool IsHost(ReadOnlySpan<char> s)
        {
            if ((s.Length > 0) && (s[s.Length - 1] == '.'))
                s = s.Slice(0, s.Length - 1);
            if ((s.Length < 3) || (s.Length > 253))
                return false;
            var tldStart = s.LastIndexOf('.');
            if (tldStart <= 0)
                return false;
            var tld = s.Slice(tldStart + 1);
            if (tld.Length < 2)
                return false;
            if (!tld.StartsWith("xn--", StringComparison.OrdinalIgnoreCase))
                foreach (var c in tld)
                    if (!Char.IsLetter(c))
                        return false;
            foreach (var label in s.Split('.'))
                if (!IsLabel(s[label]))
                    return false;
            return true;
        }

        /// <summary>
        /// The first char of every label (when enough is left hidden, else nothing) and a short top level domain
        /// </summary>
        static void ProtectHost(StringBuilder sb, ReadOnlySpan<char> s)
        {
            var dot = (s.Length > 0) && (s[s.Length - 1] == '.');
            if (dot)
                s = s.Slice(0, s.Length - 1);
            var tldStart = s.LastIndexOf('.');
            var tld = s.Slice(tldStart + 1);
            var showTld = tld.Length <= ProtectMaxShownTld;
            var masked = showTld ? s.Slice(0, tldStart) : s;
            //  How much is hidden with the first char of every label shown
            double g = 1;
            foreach (var r in masked.Split('.'))
            {
                g *= ProtectGuesses(masked[r].Slice(1));
                if (g >= ProtectMinGuesses)
                    break;
            }
            var showFirst = g >= ProtectMinGuesses;
            var first = true;
            foreach (var r in masked.Split('.'))
            {
                if (!first)
                    sb.Append('.');
                first = false;
                var label = masked[r];
                if (showFirst)
                    sb.Append(label[0]);
                sb.Append(ProtectChar, showFirst ? label.Length - 1 : label.Length);
            }
            if (showTld)
            {
                sb.Append('.');
                sb.Append(tld);
            }
            if (dot)
                sb.Append('.');
        }

        static bool IsIp(ReadOnlySpan<char> s)
        {
            var sb = new StringBuilder();
            return TryProtectIp(sb, s);
        }

        /// <summary>
        /// An IPv4 address (four decimal octets) with an optional port: the first two octets, an IPv6 address (optionally in brackets with a port,
        /// with a zone): the first three groups
        /// </summary>
        static bool TryProtectIp(StringBuilder sb, ReadOnlySpan<char> s)
        {
            if (TryIpV4(s, out var a, out var b, out var port))
            {
                sb.Append(a).Append('.').Append(b).Append(".*.*");
                sb.Append(port);
                return true;
            }
            if (s.IndexOf(':') < 0)
                return false;
            //  [ipv6]:port
            ReadOnlySpan<char> v6Port = default;
            var bracketed = s[0] == '[';
            if (bracketed)
            {
                var close = s.IndexOf(']');
                if (close < 0)
                    return false;
                v6Port = s.Slice(close + 1);
                if ((v6Port.Length > 0) && ((v6Port[0] != ':') || (v6Port.Length < 2) || v6Port.Slice(1).ContainsAnyExcept("0123456789")))
                    return false;
                s = s.Slice(1, close - 1);
            }
            //  Only hex digits, ':', '.' (an embedded IPv4) and a zone
            var zoneStart = s.IndexOf('%');
            var addr = zoneStart >= 0 ? s.Slice(0, zoneStart) : s;
            if (addr.ContainsAnyExcept("0123456789abcdefABCDEF:."))
                return false;
            if (!IPAddress.TryParse(addr, out var ip) || (ip.AddressFamily != AddressFamily.InterNetworkV6))
                return false;
            if (bracketed)
                sb.Append('[');
            if (ip.IsIPv4MappedToIPv6)
            {
                var b4 = ip.MapToIPv4().GetAddressBytes();
                sb.Append("::ffff:").Append(b4[0]).Append('.').Append(b4[1]).Append(".*.*");
            }
            else
            {
                var bytes = ip.GetAddressBytes();
                for (int i = 0; i < 3; ++i)
                    sb.Append(((bytes[i * 2] << 8) | bytes[i * 2 + 1]).ToString("x")).Append(':');
                sb.Append("*:*:*:*:*");
            }
            if (zoneStart >= 0)
                sb.Append(s.Slice(zoneStart));
            if (bracketed)
            {
                sb.Append(']');
                sb.Append(v6Port);
            }
            return true;
        }

        /// <summary>
        /// Four decimal octets (0 - 255, at most 3 digits each) with an optional ":port"
        /// </summary>
        static bool TryIpV4(ReadOnlySpan<char> s, out int a, out int b, out ReadOnlySpan<char> port)
        {
            a = b = 0;
            port = default;
            var colon = s.IndexOf(':');
            if (colon >= 0)
            {
                port = s.Slice(colon);
                if ((port.Length < 2) || port.Slice(1).ContainsAnyExcept("0123456789"))
                    return false;
                s = s.Slice(0, colon);
            }
            int part = 0;
            foreach (var r in s.Split('.'))
            {
                var p = s[r];
                if ((part >= 4) || (p.Length <= 0) || (p.Length > 3) || p.ContainsAnyExcept("0123456789"))
                    return false;
                var v = int.Parse(p);
                if (v > 255)
                    return false;
                if (part == 0)
                    a = v;
                else if (part == 1)
                    b = v;
                ++part;
            }
            return part == 4;
        }

        /// <summary>
        /// 7 to 15 digits, an optional leading '+', and only spaces, '-', '.', '/' and parentheses between them:
        /// at most the first 3 and the last 2 digits are shown, at least 4 (and all but 5) are hidden
        /// </summary>
        static bool TryProtectPhone(StringBuilder sb, ReadOnlySpan<char> s)
        {
            int digits = 0;
            var l = s.Length;
            for (int i = 0; i < l; ++i)
            {
                var c = s[i];
                if (Char.IsAsciiDigit(c))
                {
                    ++digits;
                    continue;
                }
                switch (c)
                {
                    case '+':
                        if (i == 0)
                            continue;
                        return false;
                    case ' ':
                    case '-':
                    case '.':
                    case '/':
                    case '(':
                    case ')':
                        continue;
                }
                return false;
            }
            if ((digits < 7) || (digits > 15))
                return false;
            var hidden = Math.Max(4, digits - 5);
            var shown = digits - hidden;
            var tail = Math.Min(2, shown >> 1);
            var head = shown - tail;
            int d = 0;
            for (int i = 0; i < l; ++i)
            {
                var c = s[i];
                if (!Char.IsAsciiDigit(c))
                {
                    sb.Append(c);
                    continue;
                }
                sb.Append(((d < head) || (d >= (digits - tail))) ? c : ProtectChar);
                ++d;
            }
            return true;
        }
    }
}
