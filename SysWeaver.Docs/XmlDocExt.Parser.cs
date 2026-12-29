using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;

namespace SysWeaver.Docs
{

    /// <summary>
    /// The kinds of nodes that a documentation file reader reports
    /// </summary>
    enum DocXmlNode : byte
    {
        /// <summary>
        /// Not on a node
        /// </summary>
        None = 0,
        /// <summary>
        /// The start tag of an element (or an empty element)
        /// </summary>
        Element,
        /// <summary>
        /// The end tag of an element
        /// </summary>
        EndElement,
        /// <summary>
        /// Text (also a CDATA section and white space that is kept)
        /// </summary>
        Text,
        /// <summary>
        /// Any other node (a comment, a processing instruction ...)
        /// </summary>
        Other,
    }

    /// <summary>
    /// Reads the nodes of a documentation file (xml), in document order.
    /// The readers report the same nodes as an <see cref="XmlReader"/> created with the settings of XDocument.Load (white space only text is ignored).
    /// </summary>
    interface IDocXmlReader
    {
        /// <summary>
        /// Move to the next node.
        /// </summary>
        /// <returns>False at the end of the document, or if the reader failed (see <see cref="Failed"/>)</returns>
        bool Read();

        /// <summary>
        /// True if the document couldn't be read (not well formed, or something that the reader doesn't support), nothing that was read can be used
        /// </summary>
        bool Failed { get; }

        /// <summary>
        /// The kind of the current node
        /// </summary>
        DocXmlNode Node { get; }

        /// <summary>
        /// True if the current element has no content and no end tag (ex: &lt;br/&gt;)
        /// </summary>
        bool IsEmptyElement { get; }

        /// <summary>
        /// True if the local name of the current element is the name
        /// </summary>
        bool IsName(String name);

        /// <summary>
        /// True if the current element is in no namespace
        /// </summary>
        bool NoNamespace { get; }

        /// <summary>
        /// Get the value of an attribute (in no namespace) of the current element.
        /// </summary>
        /// <returns>The value (still valid after the next <see cref="Read"/>), empty if the element has no such attribute</returns>
        ReadOnlySpan<Char> GetAttribute(String name);

        /// <summary>
        /// Append the value of the current text node to a buffer
        /// </summary>
        void AppendValue(DocTextBuffer text);
    }

    /// <summary>
    /// A reusable text buffer (grows as needed)
    /// </summary>
    sealed class DocTextBuffer
    {
        Char[] Chars = new Char[1024];

        /// <summary>
        /// The number of chars in the buffer
        /// </summary>
        public int Length;

        public void Clear() => Length = 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Grow(int min)
        {
            var n = Math.Max(Chars.Length * 2, min);
            Array.Resize(ref Chars, n);
        }

        /// <summary>
        /// Get free space at the end of the buffer (at least <paramref name="min"/> chars), call <see cref="Advance"/> with the number of chars that were written to it
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<Char> GetSpan(int min)
        {
            var l = Length;
            if ((Chars.Length - l) < min)
                Grow(l + min);
            return Chars.AsSpan(l);
        }

        /// <summary>
        /// The array of the buffer (changes when the buffer grows)
        /// </summary>
        public Char[] GetArray(int min)
        {
            if ((Chars.Length - Length) < min)
                Grow(Length + min);
            return Chars;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Advance(int count) => Length += count;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(Char c)
        {
            var l = Length;
            if (l >= Chars.Length)
                Grow(l + 1);
            Chars[l] = c;
            Length = l + 1;
        }

        /// <summary>
        /// Append some text (nothing is appended for a null string)
        /// </summary>
        public void Append(String s)
        {
            if (s != null)
                Append(s.AsSpan());
        }

        public void Append(ReadOnlySpan<Char> s)
        {
            s.CopyTo(GetSpan(s.Length));
            Length += s.Length;
        }

        /// <summary>
        /// The text in the buffer
        /// </summary>
        public ReadOnlySpan<Char> AsSpan() => Chars.AsSpan(0, Length);

        /// <summary>
        /// The text in the buffer without leading and trailing white space (the same chars as <see cref="String.Trim()"/> removes)
        /// </summary>
        public ReadOnlySpan<Char> Trimmed() => AsSpan().Trim();
    }

    /// <summary>
    /// Reads a documentation file using an <see cref="XmlReader"/> (created with the settings of XDocument.Load)
    /// </summary>
    struct XmlReaderDocReader : IDocXmlReader
    {
        public XmlReaderDocReader(XmlReader reader)
        {
            R = reader;
            ValueChunks = reader.CanReadValueChunk;
        }

        readonly XmlReader R;
        readonly bool ValueChunks;
        bool IsFailed;

        /// <summary>
        /// The settings that XDocument.Load uses (the default load options)
        /// </summary>
        public static XmlReaderSettings CreateSettings() => new XmlReaderSettings
        {
            IgnoreWhitespace = true,
            DtdProcessing = DtdProcessing.Parse,
            MaxCharactersFromEntities = 10000000,
        };

        public readonly bool Failed => IsFailed;

        public DocXmlNode Node { get; private set; }

        public bool Read()
        {
            if (IsFailed)
                return false;
            try
            {
                if (!R.Read())
                {
                    Node = DocXmlNode.None;
                    return false;
                }
            }
            catch
            {
                IsFailed = true;
                Node = DocXmlNode.None;
                return false;
            }
            switch (R.NodeType)
            {
                case XmlNodeType.Element:
                    Node = DocXmlNode.Element;
                    break;
                case XmlNodeType.EndElement:
                    Node = DocXmlNode.EndElement;
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    Node = DocXmlNode.Text;
                    break;
                case XmlNodeType.EntityReference:
                    //  Not resolved: the file can't be loaded
                    IsFailed = true;
                    Node = DocXmlNode.None;
                    return false;
                default:
                    Node = DocXmlNode.Other;
                    break;
            }
            return true;
        }

        public readonly bool IsEmptyElement => R.IsEmptyElement;

        public readonly bool IsName(String name) => String.Equals(R.LocalName, name);

        public readonly bool NoNamespace => R.NamespaceURI.Length == 0;

        public readonly ReadOnlySpan<Char> GetAttribute(String name) => R.GetAttribute(name);

        public void AppendValue(DocTextBuffer text)
        {
            try
            {
                if (!ValueChunks)
                {
                    text.Append(R.Value);
                    return;
                }
                for (; ; )
                {
                    var a = text.GetArray(256);
                    var l = text.Length;
                    var c = R.ReadValueChunk(a, l, a.Length - l);
                    if (c <= 0)
                        break;
                    text.Advance(c);
                }
            }
            catch
            {
                IsFailed = true;
            }
        }
    }


    public static partial class XmlDocExt
    {

        /// <summary>
        /// Reads the documentation file of an assembly into a <see cref="DocAssembly"/>: the names and the texts of every entry.
        /// Nothing is looked up (no reflection), the <see cref="DocAssembly"/> does that when an entry is needed.
        /// </summary>
        /// <remarks>
        /// The entries are read in file order. An entry of another kind than a type, field, property or method is ignored.
        /// </remarks>
        sealed class DocParser
        {
            /// <param name="doc">The documentation to add to</param>
            /// <param name="asm">The assembly</param>
            /// <param name="sizeHint">The expected number of members in the file</param>
            public DocParser(DocAssembly doc, Assembly asm, int sizeHint = 64)
            {
                Doc = doc;
                doc.Begin(asm, sizeHint);
                //  A member has about three different texts (its name, parameter types, summary, parameter names etc)
                Strings = new HashSet<String>(sizeHint * 3, StringComparer.Ordinal);
                StringLookup = Strings.GetAlternateLookup<ReadOnlySpan<Char>>();
            }

            readonly DocAssembly Doc;
            readonly DocTextBuffer Text = new DocTextBuffer();

            /// <summary>
            /// The type name of the last entry (the members of a type follow each other)
            /// </summary>
            DocGroup LastGroup;

            /// <summary>
            /// The texts read so far, the same text is only kept once (ex: the documentation of a parameter is often the same for all overloads)
            /// </summary>
            readonly HashSet<String> Strings;
            readonly HashSet<String>.AlternateLookup<ReadOnlySpan<Char>> StringLookup;

            /// <summary>
            /// The param elements of the method that is read
            /// </summary>
            readonly List<KeyValuePair<String, String>> Params = new List<KeyValuePair<String, String>>();

            /// <summary>
            /// Read a documentation file.
            /// </summary>
            /// <param name="r">The reader (at the start of the document), check <see cref="IDocXmlReader.Failed"/> when the method returns: if true nothing that was added can be used</param>
            public void Read<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                //  The members are the "member" elements, in the "members" elements of the "doc" root element
                while (r.Read())
                {
                    if (r.Node != DocXmlNode.Element)
                        continue;
                    if (r.IsEmptyElement)
                        continue;
                    if (!(r.NoNamespace && r.IsName("doc")))
                    {
                        Skip(ref r);
                        continue;
                    }
                    while (r.Read())
                    {
                        var n = r.Node;
                        if (n == DocXmlNode.EndElement)
                            break;
                        if (n != DocXmlNode.Element)
                            continue;
                        if (r.IsEmptyElement)
                            continue;
                        if (!(r.NoNamespace && r.IsName("members")))
                        {
                            Skip(ref r);
                            continue;
                        }
                        while (r.Read())
                        {
                            n = r.Node;
                            if (n == DocXmlNode.EndElement)
                                break;
                            if (n != DocXmlNode.Element)
                                continue;
                            if (!(r.NoNamespace && r.IsName(ElementMember)))
                            {
                                Skip(ref r);
                                continue;
                            }
                            try
                            {
                                Member(ref r);
                            }
                            catch
                            {
                                //  Nothing more is added (a name that starts with ':'), the rest of the file is still read (a file that isn't well formed has no documentation at all)
                                while (r.Read())
                                {
                                }
                                Doc.End();
                                return;
                            }
                        }
                    }
                }
                Doc.End();
            }

            /// <summary>
            /// Skip the content of the current element (the reader is moved to its end tag)
            /// </summary>
            static void Skip<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                if (r.IsEmptyElement)
                    return;
                int depth = 1;
                while (r.Read())
                {
                    var n = r.Node;
                    if (n == DocXmlNode.Element)
                    {
                        if (!r.IsEmptyElement)
                            ++depth;
                        continue;
                    }
                    if (n == DocXmlNode.EndElement)
                    {
                        --depth;
                        if (depth <= 0)
                            return;
                    }
                }
            }

            /// <summary>
            /// Read a member element (the reader is at its start tag and is moved to its end tag)
            /// </summary>
            void Member<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                var name = r.GetAttribute(AttrName);
                if (name.IsEmpty)
                {
                    Skip(ref r);
                    return;
                }
                if (name.Contains(GenericParameterReplaceFrom, StringComparison.Ordinal))
                    name = new String(name).Replace(GenericParameterReplaceFrom, GenericParameter);
                //  "kind:id", anything after a second ':' is ignored
                var c1 = name.IndexOf(':');
                if (c1 < 0)
                {
                    Skip(ref r);
                    return;
                }
                if (c1 == 0)
                    throw new IndexOutOfRangeException();
                var id = name.Slice(c1 + 1);
                var c2 = id.IndexOf(':');
                if (c2 >= 0)
                    id = id.Slice(0, c2);
                var doc = Doc;
                var kind = name[0];
                switch (kind)
                {
                    case 'T':
                        {
                            var g = GetGroup(id);
                            ReadTexts(ref r, false, out var summary, out var remarks, out _, out _);
                            doc.Add(DocKind.Type, g, null, null, summary, remarks, null, null);
                            return;
                        }
                    case 'F':
                    case 'P':
                        {
                            var dot = id.LastIndexOf('.');
                            if (dot < 0)
                                break;
                            var g = GetGroup(id.Slice(0, dot));
                            var member = Intern(id.Slice(dot + 1));
                            ReadTexts(ref r, false, out var summary, out var remarks, out _, out _);
                            doc.Add(kind == 'F' ? DocKind.Field : DocKind.Property, g, member, null, summary, remarks, null, null);
                            return;
                        }
                    case 'M':
                        {
                            //  "type.name(parameter types)", anything after a second '(' is ignored
                            var p1 = id.IndexOf('(');
                            var head = p1 < 0 ? id : id.Slice(0, p1);
                            ReadOnlySpan<Char> argSpan = default;
                            if (p1 >= 0)
                            {
                                argSpan = id.Slice(p1 + 1);
                                var p2 = argSpan.IndexOf('(');
                                if (p2 >= 0)
                                    argSpan = argSpan.Slice(0, p2);
                                argSpan = argSpan.TrimEnd(')');
                            }
                            var dot = head.LastIndexOf('.');
                            if (dot < 0)
                                break;
                            var g = GetGroup(head.Slice(0, dot));
                            var nameSpan = head.Slice(dot + 1);
                            var mname = nameSpan.Contains('#') ? Intern(new String(nameSpan).Replace('#', '.')) : Intern(nameSpan);
                            var args = argSpan.Length > 0 ? Intern(argSpan) : null;
                            ReadTexts(ref r, true, out var summary, out var remarks, out var returns, out var pars);
                            doc.Add(mname.StartsWith(".ctor", StringComparison.Ordinal) ? DocKind.Constructor : DocKind.Method, g, mname, args, summary, remarks, returns, pars);
                            return;
                        }
                }
                Skip(ref r);
            }

            /// <summary>
            /// The entries of a type name of the file (ex: "Ns.Outer.Inner")
            /// </summary>
            DocGroup GetGroup(ReadOnlySpan<Char> id)
            {
                //  The members of a type follow each other
                var last = LastGroup;
                if ((last != null) && id.SequenceEqual(last.Id))
                    return last;
                last = Doc.GetGroup(id);
                LastGroup = last;
                return last;
            }

            /// <summary>
            /// A text as a string, the same text is only kept once
            /// </summary>
            String Intern(ReadOnlySpan<Char> s)
            {
                if (s.Length <= 0)
                    return String.Empty;
                if (StringLookup.TryGetValue(s, out var existing))
                    return existing;
                var str = new String(s);
                Strings.Add(str);
                return str;
            }

            /// <summary>
            /// Read the texts of a member (the reader is at the start tag of the member and is moved to its end tag).
            /// The first summary, remarks and returns element is used, and every param element.
            /// </summary>
            /// <param name="r">The reader</param>
            /// <param name="method">True if the member is a method (or constructor): only methods have a returns text and parameters</param>
            /// <param name="summary">The summary, null if there is none</param>
            /// <param name="remarks">The remarks, null if there is none</param>
            /// <param name="returns">The returns text, null if there is none</param>
            /// <param name="pars">The name and text of the param elements that have a name, in file order, null if there are none</param>
            void ReadTexts<TReader>(ref TReader r, bool method, out String summary, out String remarks, out String returns, out KeyValuePair<String, String>[] pars) where TReader : struct, IDocXmlReader
            {
                summary = null;
                remarks = null;
                returns = null;
                pars = null;
                if (r.IsEmptyElement)
                    return;
                bool haveSummary = false;
                bool haveRemarks = false;
                bool haveReturns = !method;
                var list = Params;
                list.Clear();
                while (r.Read())
                {
                    var n = r.Node;
                    if (n == DocXmlNode.EndElement)
                        break;
                    if (n != DocXmlNode.Element)
                        continue;
                    if (r.NoNamespace)
                    {
                        if (!haveSummary && r.IsName(ElementSummary))
                        {
                            haveSummary = true;
                            summary = ReadText(ref r);
                            continue;
                        }
                        if (!haveRemarks && r.IsName(ElementRemarks))
                        {
                            haveRemarks = true;
                            remarks = ReadText(ref r);
                            continue;
                        }
                        if (!haveReturns && r.IsName(ElementReturns))
                        {
                            haveReturns = true;
                            returns = ReadText(ref r);
                            continue;
                        }
                        if (method && r.IsName(ElementParam))
                        {
                            var attr = r.GetAttribute(AttrName);
                            if (!attr.IsEmpty)
                            {
                                var pname = Intern(attr);
                                list.Add(new KeyValuePair<String, String>(pname, ReadText(ref r)));
                                continue;
                            }
                        }
                    }
                    Skip(ref r);
                }
                if (list.Count > 0)
                    pars = list.ToArray();
            }

            /// <summary>
            /// Read the text of an element (the reader is at its start tag and is moved to its end tag), see <see cref="AppendElement"/>.
            /// </summary>
            /// <returns>The text without leading and trailing white space</returns>
            String ReadText<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                var text = Text;
                text.Clear();
                AppendContent(ref r);
                return Intern(text.Trimmed());
            }

            /// <summary>
            /// Append the text of the content of an element (the reader is at its start tag and is moved to its end tag).
            /// </summary>
            /// <returns>True if the element has any content (any node, also one without text such as a comment)</returns>
            bool AppendContent<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                if (r.IsEmptyElement)
                    return false;
                bool any = false;
                while (r.Read())
                {
                    switch (r.Node)
                    {
                        case DocXmlNode.EndElement:
                            return any;
                        case DocXmlNode.Text:
                            r.AppendValue(Text);
                            break;
                        case DocXmlNode.Element:
                            AppendElement(ref r);
                            break;
                    }
                    any = true;
                }
                return any;
            }

            /// <summary>
            /// Append the text of an element inside a documentation text (the reader is at its start tag and is moved to its end tag), with the references rendered as text:
            /// &lt;see cref&gt; / &lt;seealso cref&gt; give the name of the referenced type or member (or their own text if they have any content), &lt;see langword&gt; the keyword,
            /// &lt;see href&gt; the url, &lt;paramref&gt; / &lt;typeparamref&gt; the name, &lt;para&gt; and &lt;br/&gt; a line break; other elements (ex: &lt;c&gt;) give their text.
            /// </summary>
            void AppendElement<TReader>(ref TReader r) where TReader : struct, IDocXmlReader
            {
                var text = Text;
                if (r.IsName("see") || r.IsName("seealso"))
                {
                    //  <see cref="X">text</see>: the text is what the author wants shown
                    var cref = r.GetAttribute("cref");
                    var word = cref.IsEmpty ? r.GetAttribute("langword") : default;
                    if (cref.IsEmpty && word.IsEmpty)
                        word = r.GetAttribute("href");
                    if (AppendContent(ref r))
                        return;
                    if (cref.IsEmpty)
                        text.Append(word);
                    else
                        AppendCrefText(text, cref);
                    return;
                }
                if (r.IsName("paramref") || r.IsName("typeparamref"))
                {
                    text.Append(r.GetAttribute(AttrName));
                    Skip(ref r);
                    return;
                }
                if (r.IsName("para"))
                {
                    text.Append('\n');
                    AppendContent(ref r);
                    text.Append('\n');
                    return;
                }
                if (r.IsName("br"))
                {
                    text.Append('\n');
                    Skip(ref r);
                    return;
                }
                AppendContent(ref r);
            }
        }

        const String ElementMember = "member";

        /// <summary>
        /// Append the text of a cref: the name of a type ("T:Ns.MyType" => "MyType"), the type and member name of a member ("M:Ns.MyType.Method(System.String)" => "MyType.Method"),
        /// the type name of a constructor; generic arity suffixes and arguments are removed. An unresolved cref ("!:text") gives its text.
        /// </summary>
        /// <param name="text">The text to append to</param>
        /// <param name="s">The cref attribute value (as written by the compiler)</param>
        static void AppendCrefText(DocTextBuffer text, ReadOnlySpan<Char> s)
        {
            var kind = 'T';
            if ((s.Length > 2) && (s[1] == ':'))
            {
                kind = s[0];
                s = s.Slice(2);
            }
            if (kind == '!')
            {
                text.Append(s);
                return;
            }
            //  The parameters of a method, and generic arguments
            var i = s.IndexOf('(');
            if (i >= 0)
                s = s.Slice(0, i);
            i = s.IndexOf('{');
            if (i >= 0)
                s = s.Slice(0, i);
            //  The last two parts (separated by '.'), without generic arity suffixes
            var dot = s.LastIndexOf('.');
            var last = s.Slice(dot + 1);
            i = last.IndexOf('`');
            if (i >= 0)
                last = last.Slice(0, i);
            if ((kind == 'T') || (kind == 'N') || (dot < 0))
            {
                text.Append(last);
                return;
            }
            var type = s.Slice(0, dot);
            type = type.Slice(type.LastIndexOf('.') + 1);
            i = type.IndexOf('`');
            if (i >= 0)
                type = type.Slice(0, i);
            if (last.SequenceEqual("#ctor"))
            {
                text.Append(type);
                return;
            }
            text.Append(type);
            text.Append('.');
            var dest = text.GetSpan(last.Length);
            last.Replace(dest, '#', '.');
            text.Advance(last.Length);
        }

    }
}
