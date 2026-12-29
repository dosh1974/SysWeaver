using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Unicode;

namespace SysWeaver.Docs
{

    /// <summary>
    /// A fast reader for documentation files as the compilers write them: reports the same nodes as an <see cref="System.Xml.XmlReader"/> (see <see cref="XmlReaderDocReader"/>),
    /// for a strict subset of xml. Anything outside the subset makes the reader fail (see <see cref="Failed"/>), the file must then be read with the <see cref="System.Xml.XmlReader"/>
    /// (that decides if the file is well formed).
    /// </summary>
    /// <remarks>
    /// The subset: an optional xml declaration (version 1.0, utf-8), elements and attributes with plain ASCII names (no namespaces), text with the predefined entities
    /// (&amp;lt; &amp;gt; &amp;amp; &amp;quot; &amp;apos;) and numeric character references, CDATA sections and comments.
    /// Not in the subset (the reader fails): a document type, processing instructions, namespaces (a ':' in a name, xmlns), other entities, characters that aren't allowed in xml,
    /// characters outside the basic plane as character references, tabs or line breaks in attribute values, and anything that isn't well formed.
    /// Text that is only white space is ignored, line breaks are reported as a line feed (like the xml reader does).
    /// </remarks>
    struct DocXmlScanner : IDocXmlReader
    {
        /// <param name="text">The text of the file, the content is changed by <see cref="Prepare"/></param>
        /// <param name="length">The number of chars</param>
        public DocXmlScanner(Char[] text, int length)
        {
            Text = text;
            Len = length;
            Names = new int[32];
        }

        readonly Char[] Text;
        int Len;
        int Pos;

        /// <summary>
        /// The names of the open elements (start and length of each)
        /// </summary>
        int[] Names;
        int Depth;
        bool RootDone;
        bool IsFailed;

        //  The current node
        int NameStart;
        int NameLen;
        int ValueStart;
        int ValueEnd;
        bool ValueHasEntities;
        bool Empty;
        int AttrCount;
        Attrs Attributes;

        const int MaxAttributes = 8;

        struct Attr
        {
            public int NameStart;
            public int NameLen;
            public int ValueStart;
            public int ValueLen;
            public bool HasEntities;
        }

        [InlineArray(MaxAttributes)]
        struct Attrs
        {
            Attr First;
        }

        /// <summary>
        /// The longest run of white space that is ignored: the xml reader reports a longer run as text if it isn't in its buffer as a whole
        /// </summary>
        const int MaxIgnoredWhitespace = 1024;

        /// <summary>
        /// The control chars that aren't allowed in xml (all but tab, line feed and carriage return)
        /// </summary>
        static readonly SearchValues<Char> InvalidControls = SearchValues.Create("\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000B\u000C\u000E\u000F\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F");

        public readonly bool Failed => IsFailed;

        public DocXmlNode Node { get; private set; }

        public readonly bool IsEmptyElement => Empty;

        public readonly bool NoNamespace => true;

        /// <summary>
        /// The name of the current element
        /// </summary>
        public readonly ReadOnlySpan<Char> Name => Text.AsSpan(NameStart, NameLen);

        public readonly bool IsName(String name) => Text.AsSpan(NameStart, NameLen).SequenceEqual(name);

        /// <summary>
        /// Decode a part of the bytes of a file to text, only UTF-8 is supported.
        /// </summary>
        /// <param name="part">The bytes, starting with the bytes that were left by the previous part</param>
        /// <param name="text">Where to put the text, must have room for one char per byte</param>
        /// <param name="last">True if this is the end of the file</param>
        /// <param name="left">The number of bytes at the end of the part that weren't decoded (the start of a character that continues in the next part)</param>
        /// <param name="length">The number of chars</param>
        /// <returns>False if the bytes aren't valid UTF-8</returns>
        public static bool TryDecode(ReadOnlySpan<Byte> part, Span<Char> text, bool last, out int left, out int length)
        {
            var status = Utf8.ToUtf16(part, text, out var used, out length, replaceInvalidSequences: false, isFinalBlock: last);
            left = part.Length - used;
            return (status == OperationStatus.Done) || ((status == OperationStatus.NeedMoreData) && !last);
        }

        /// <summary>
        /// The number of start tags with a name in the text that haven't been read yet, as "&lt;name " (also counts text in a comment or CDATA section, so only use it as a size hint)
        /// </summary>
        public readonly int CountElements(String name) => Text.AsSpan(Pos, Len - Pos).Count(String.Concat("<", name, " "));

        /// <summary>
        /// Check that the text only has chars that the reader supports and make all line breaks a line feed (in place).
        /// </summary>
        /// <returns>False if the text can't be read by this reader</returns>
        public bool Prepare()
        {
            var s = Text.AsSpan(0, Len);
            if (s.ContainsAny(InvalidControls) || s.ContainsAny('\uFFFE', '\uFFFF'))
            {
                IsFailed = true;
                return false;
            }
            //  Surrogates must come in pairs (ex: an emoji)
            var rest = s;
            for (; ; )
            {
                var h = rest.IndexOfAnyInRange('\uD800', '\uDFFF');
                if (h < 0)
                    break;
                if (!Char.IsHighSurrogate(rest[h]) || ((h + 1) >= rest.Length) || !Char.IsLowSurrogate(rest[h + 1]))
                {
                    IsFailed = true;
                    return false;
                }
                rest = rest.Slice(h + 2);
            }
            //  "\r\n" and "\r" => "\n"
            var i = s.IndexOf('\r');
            if (i >= 0)
            {
                int w = i;
                int r = i;
                var len = s.Length;
                while (r < len)
                {
                    //  At a '\r'
                    ++r;
                    if ((r < len) && (s[r] == '\n'))
                        ++r;
                    s[w++] = '\n';
                    var tail = s.Slice(r);
                    var n = tail.IndexOf('\r');
                    if (n < 0)
                        n = tail.Length;
                    tail.Slice(0, n).CopyTo(s.Slice(w));
                    w += n;
                    r += n;
                }
                Len = w;
            }
            return true;
        }

        bool Fail()
        {
            IsFailed = true;
            Node = DocXmlNode.None;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsSpace(Char c) => (c == ' ') || (c == '\n') || (c == '\t');

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsNameStart(Char c) => ((uint)((c | 0x20) - 'a') <= 'z' - 'a') || (c == '_');

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool IsNameChar(Char c) => ((uint)((c | 0x20) - 'a') <= 'z' - 'a') || ((uint)(c - '0') <= 9) || (c == '_') || (c == '-') || (c == '.');

        /// <summary>
        /// Read a name at a position.
        /// </summary>
        /// <returns>The position after the name, -1 if there is no supported name</returns>
        static int ReadName(ReadOnlySpan<Char> s, int pos)
        {
            if (((uint)pos >= (uint)s.Length) || !IsNameStart(s[pos]))
                return -1;
            ++pos;
            while (((uint)pos < (uint)s.Length) && IsNameChar(s[pos]))
                ++pos;
            return pos;
        }

        /// <summary>
        /// Check the entities and character references of some text (text content or an attribute value).
        /// </summary>
        /// <param name="s">The text, with at least one '&amp;'</param>
        /// <param name="onlySpace">True if the decoded text is only white space</param>
        /// <returns>False if the text has something that isn't supported</returns>
        static bool CheckEntities(ReadOnlySpan<Char> s, out bool onlySpace)
        {
            onlySpace = true;
            while (s.Length > 0)
            {
                var a = s.IndexOf('&');
                if (a < 0)
                    a = s.Length;
                if (onlySpace && s.Slice(0, a).ContainsAnyExcept(' ', '\n', '\t'))
                    onlySpace = false;
                if (a >= s.Length)
                    return true;
                s = s.Slice(a + 1);
                var e = s.IndexOf(';');
                //  The longest supported reference is "#x10FFFF"
                if ((e <= 0) || (e > 8))
                    return false;
                if (!TryDecode(s.Slice(0, e), out var c))
                    return false;
                if (onlySpace && !((c == ' ') || (c == '\n') || (c == '\t') || (c == '\r')))
                    onlySpace = false;
                s = s.Slice(e + 1);
            }
            return true;
        }

        /// <summary>
        /// Decode an entity or a character reference (the text between '&amp;' and ';').
        /// </summary>
        /// <returns>False if it's not supported</returns>
        static bool TryDecode(ReadOnlySpan<Char> name, out Char c)
        {
            c = '\0';
            if (name.Length < 2)
                return false;
            if (name[0] == '#')
            {
                uint v = 0;
                if (name[1] == 'x')
                {
                    if (name.Length < 3)
                        return false;
                    for (int i = 2; i < name.Length; ++i)
                    {
                        uint d = name[i];
                        if ((d - '0') <= 9)
                            d -= '0';
                        else if (((d | 0x20) - 'a') <= 5)
                            d = (d | 0x20) - 'a' + 10;
                        else
                            return false;
                        v = (v << 4) | d;
                    }
                }
                else
                {
                    for (int i = 1; i < name.Length; ++i)
                    {
                        uint d = (uint)(name[i] - '0');
                        if (d > 9)
                            return false;
                        v = v * 10 + d;
                    }
                }
                //  The chars that are allowed in xml, in the basic plane
                if (!(((v >= 0x20) && (v <= 0xD7FF)) || (v == 0x9) || (v == 0xA) || (v == 0xD) || ((v >= 0xE000) && (v <= 0xFFFD))))
                    return false;
                c = (Char)v;
                return true;
            }
            switch (name)
            {
                case "lt":
                    c = '<';
                    return true;
                case "gt":
                    c = '>';
                    return true;
                case "amp":
                    c = '&';
                    return true;
                case "quot":
                    c = '"';
                    return true;
                case "apos":
                    c = '\'';
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Append some text with its entities and character references decoded (the text is checked by <see cref="CheckEntities"/>)
        /// </summary>
        static void AppendDecoded(DocTextBuffer text, ReadOnlySpan<Char> s)
        {
            while (s.Length > 0)
            {
                var a = s.IndexOf('&');
                if (a < 0)
                {
                    text.Append(s);
                    return;
                }
                text.Append(s.Slice(0, a));
                s = s.Slice(a + 1);
                var e = s.IndexOf(';');
                TryDecode(s.Slice(0, e), out var c);
                text.Append(c);
                s = s.Slice(e + 1);
            }
        }

        static String Decode(ReadOnlySpan<Char> s)
        {
            //  The decoded text is never longer
            Span<Char> buffer = s.Length <= 256 ? stackalloc Char[256] : new Char[s.Length];
            int l = 0;
            while (s.Length > 0)
            {
                var a = s.IndexOf('&');
                if (a < 0)
                {
                    s.CopyTo(buffer.Slice(l));
                    l += s.Length;
                    break;
                }
                s.Slice(0, a).CopyTo(buffer.Slice(l));
                l += a;
                s = s.Slice(a + 1);
                var e = s.IndexOf(';');
                TryDecode(s.Slice(0, e), out var c);
                buffer[l++] = c;
                s = s.Slice(e + 1);
            }
            return new String(buffer.Slice(0, l));
        }

        public void AppendValue(DocTextBuffer text)
        {
            var s = Text.AsSpan(ValueStart, ValueEnd - ValueStart);
            if (ValueHasEntities)
                AppendDecoded(text, s);
            else
                text.Append(s);
        }

        public readonly ReadOnlySpan<Char> GetAttribute(String name)
        {
            var n = AttrCount;
            ReadOnlySpan<Attr> attrs = Attributes;
            var text = Text;
            for (int i = 0; i < n; ++i)
            {
                ref readonly var a = ref attrs[i];
                if (!text.AsSpan(a.NameStart, a.NameLen).SequenceEqual(name))
                    continue;
                var v = text.AsSpan(a.ValueStart, a.ValueLen);
                return a.HasEntities ? Decode(v) : v;
            }
            return default;
        }

        /// <summary>
        /// The number of attributes of the current element
        /// </summary>
        public readonly int AttributeCount => AttrCount;

        /// <summary>
        /// Get the name and the value of an attribute of the current element (used by tests)
        /// </summary>
        public readonly void GetAttribute(int index, out String name, out String value)
        {
            ReadOnlySpan<Attr> attrs = Attributes;
            ref readonly var a = ref attrs[index];
            name = new String(Text, a.NameStart, a.NameLen);
            var v = Text.AsSpan(a.ValueStart, a.ValueLen);
            value = a.HasEntities ? Decode(v) : new String(v);
        }

        public bool Read()
        {
            if (IsFailed)
                return false;
            var s = Text.AsSpan(0, Len);
            var pos = Pos;
            for (; ; )
            {
                if (pos >= s.Length)
                {
                    //  The end of the document: the root element must be closed
                    Pos = pos;
                    if (!RootDone)
                        return Fail();
                    Node = DocXmlNode.None;
                    return false;
                }
                if (s[pos] != '<')
                {
                    //  Text, up to the next markup
                    var rest = s.Slice(pos);
                    var l = rest.IndexOf('<');
                    if (l < 0)
                        l = rest.Length;
                    var run = rest.Slice(0, l);
                    var start = pos;
                    pos += l;
                    var amp = run.IndexOf('&');
                    bool onlySpace;
                    if (amp < 0)
                    {
                        onlySpace = !run.ContainsAnyExcept(' ', '\n', '\t');
                    }
                    else
                    {
                        if (!CheckEntities(run, out onlySpace))
                            return Fail();
                        //  White space from character references: the xml reader has its own rules
                        if (onlySpace)
                            return Fail();
                    }
                    if (onlySpace)
                    {
                        if (l > MaxIgnoredWhitespace)
                            return Fail();
                        continue;
                    }
                    //  Text is only allowed inside the root element, and "]]>" isn't allowed in text
                    if ((Depth <= 0) || (run.IndexOf("]]>") >= 0))
                        return Fail();
                    ValueStart = start;
                    ValueEnd = pos;
                    ValueHasEntities = amp >= 0;
                    AttrCount = 0;
                    Empty = false;
                    Pos = pos;
                    Node = DocXmlNode.Text;
                    return true;
                }
                if ((pos + 1) >= s.Length)
                    return Fail();
                var c = s[pos + 1];
                if (c == '/')
                {
                    //  An end tag: the name of the open element
                    if (Depth <= 0)
                        return Fail();
                    var ni = (Depth - 1) * 2;
                    var open = s.Slice(Names[ni], Names[ni + 1]);
                    var p = pos + 2;
                    if (!s.Slice(p).StartsWith(open))
                        return Fail();
                    p += open.Length;
                    while ((p < s.Length) && IsSpace(s[p]))
                        ++p;
                    if ((p >= s.Length) || (s[p] != '>'))
                        return Fail();
                    --Depth;
                    if (Depth == 0)
                        RootDone = true;
                    NameStart = Names[ni];
                    NameLen = Names[ni + 1];
                    AttrCount = 0;
                    Empty = false;
                    Pos = p + 1;
                    Node = DocXmlNode.EndElement;
                    return true;
                }
                if (c == '!')
                {
                    var rest = s.Slice(pos);
                    if (rest.StartsWith("<!--"))
                    {
                        //  A comment: "--" is only allowed at the end
                        var body = rest.Slice(4);
                        var e = body.IndexOf("--");
                        if ((e < 0) || ((e + 2) >= body.Length) || (body[e + 2] != '>'))
                            return Fail();
                        Pos = pos + 4 + e + 3;
                        AttrCount = 0;
                        Empty = false;
                        Node = DocXmlNode.Other;
                        return true;
                    }
                    if (rest.StartsWith("<![CDATA["))
                    {
                        if (Depth <= 0)
                            return Fail();
                        var body = rest.Slice(9);
                        var e = body.IndexOf("]]>");
                        if (e < 0)
                            return Fail();
                        ValueStart = pos + 9;
                        ValueEnd = ValueStart + e;
                        ValueHasEntities = false;
                        AttrCount = 0;
                        Empty = false;
                        Pos = ValueEnd + 3;
                        Node = DocXmlNode.Text;
                        return true;
                    }
                    //  A document type
                    return Fail();
                }
                if (c == '?')
                {
                    //  Only the xml declaration, at the start of the file
                    if (pos != 0)
                        return Fail();
                    var e = ReadDeclaration(s);
                    if (e < 0)
                        return Fail();
                    Pos = e;
                    AttrCount = 0;
                    Empty = false;
                    Node = DocXmlNode.Other;
                    return true;
                }
                return ReadStartTag(s, pos);
            }
        }

        /// <summary>
        /// Read the xml declaration at the start of the text: version 1.0 and an optional utf-8 encoding.
        /// </summary>
        /// <returns>The position after the declaration, -1 if it's not supported</returns>
        static int ReadDeclaration(ReadOnlySpan<Char> s)
        {
            const String start = "<?xml version=\"1.0\"";
            if (!s.StartsWith(start))
                return -1;
            var p = start.Length;
            var rest = s.Slice(p);
            if (rest.StartsWith("?>"))
                return p + 2;
            const String utf8 = " encoding=\"utf-8\"?>";
            if (rest.StartsWith(utf8, StringComparison.OrdinalIgnoreCase) && rest.StartsWith(" encoding=\""))
                return p + utf8.Length;
            return -1;
        }

        /// <summary>
        /// Read a start tag (or an empty element) with its attributes
        /// </summary>
        bool ReadStartTag(ReadOnlySpan<Char> s, int pos)
        {
            //  Only one root element
            if ((Depth <= 0) && RootDone)
                return Fail();
            var ns = pos + 1;
            var p = ReadName(s, ns);
            if (p < 0)
                return Fail();
            var nl = p - ns;
            int ac = 0;
            Span<Attr> attrs = Attributes;
            bool empty = false;
            for (; ; )
            {
                if (p >= s.Length)
                    return Fail();
                var c = s[p];
                if (c == '>')
                {
                    ++p;
                    break;
                }
                if (c == '/')
                {
                    if (((p + 1) >= s.Length) || (s[p + 1] != '>'))
                        return Fail();
                    p += 2;
                    empty = true;
                    break;
                }
                //  An attribute: white space, name = "value"
                if (!IsSpace(c))
                    return Fail();
                ++p;
                while ((p < s.Length) && IsSpace(s[p]))
                    ++p;
                if (p >= s.Length)
                    return Fail();
                c = s[p];
                if ((c == '>') || (c == '/'))
                    continue;
                var an = p;
                p = ReadName(s, an);
                if (p < 0)
                    return Fail();
                var al = p - an;
                var aname = s.Slice(an, al);
                //  Namespace declarations and the names that are reserved by xml
                if ((al >= 3) && aname.StartsWith("xml", StringComparison.OrdinalIgnoreCase))
                    return Fail();
                while ((p < s.Length) && IsSpace(s[p]))
                    ++p;
                if ((p >= s.Length) || (s[p] != '='))
                    return Fail();
                ++p;
                while ((p < s.Length) && IsSpace(s[p]))
                    ++p;
                if (p >= s.Length)
                    return Fail();
                var q = s[p];
                if ((q != '"') && (q != '\''))
                    return Fail();
                ++p;
                var vl = s.Slice(p).IndexOf(q);
                if (vl < 0)
                    return Fail();
                var value = s.Slice(p, vl);
                //  No markup, and no white space that the xml reader replaces
                if (value.ContainsAny('<', '\n', '\t'))
                    return Fail();
                bool ent = value.Contains('&');
                if (ent && !CheckEntities(value, out _))
                    return Fail();
                if (ac >= MaxAttributes)
                    return Fail();
                for (int i = 0; i < ac; ++i)
                {
                    if (s.Slice(attrs[i].NameStart, attrs[i].NameLen).SequenceEqual(aname))
                        return Fail();
                }
                ref var a = ref attrs[ac++];
                a.NameStart = an;
                a.NameLen = al;
                a.ValueStart = p;
                a.ValueLen = vl;
                a.HasEntities = ent;
                p += vl + 1;
            }
            //  The names that are reserved by xml
            if ((nl >= 3) && s.Slice(ns, nl).StartsWith("xml", StringComparison.OrdinalIgnoreCase))
                return Fail();
            if (empty)
            {
                if (Depth <= 0)
                    RootDone = true;
            }
            else
            {
                var ni = Depth * 2;
                if ((ni + 2) > Names.Length)
                    Array.Resize(ref Names, Names.Length * 2);
                Names[ni] = ns;
                Names[ni + 1] = nl;
                ++Depth;
            }
            NameStart = ns;
            NameLen = nl;
            AttrCount = ac;
            Empty = empty;
            Pos = p;
            Node = DocXmlNode.Element;
            return true;
        }
    }
}
