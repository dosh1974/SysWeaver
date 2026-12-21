using System;
using System.Collections.Generic;
using System.Text;

namespace SysWeaver.Minifier.SvgPacking
{
    enum NodeKind : byte
    {
        End = 0,
        Element = 1,
        /// <summary>
        /// Text between tags, raw (entities not decoded)
        /// </summary>
        Text = 2,
        /// <summary>
        /// Raw markup: cdata, comments, processing instructions, doc types
        /// </summary>
        Raw = 3,
    }

    sealed class Node
    {
        public NodeKind Kind;
        /// <summary>
        /// The element name, or the raw text
        /// </summary>
        public String Name;
        public List<(String Name, String Value)> Attributes;
        public List<Node> Children;
    }

    /// <summary>
    /// A minimal xml tokenizer for (minified) svg text, names and values are kept as written (attribute values raw, entities not decoded).
    /// Markup that isn't well formed throws a <see cref="FormatException"/>.
    /// </summary>
    static class SvgTree
    {
        /// <summary>
        /// The deepest nesting of elements (the encoder and the decoder recurse per level)
        /// </summary>
        public const int MaxDepth = 4096;

        /// <summary>
        /// The index of a text at or after a position, throws if not found
        /// </summary>
        static int Find(String text, String what, int from)
        {
            var e = text.IndexOf(what, from, StringComparison.Ordinal);
            if (e < 0)
                throw new FormatException("Missing \"" + what + "\" after position " + from);
            return e;
        }

        /// <summary>
        /// The char at a position, throws at the end of the text
        /// </summary>
        static Char At(String text, int i)
        {
            if (i >= text.Length)
                throw new FormatException("Unexpected end of the svg text");
            return text[i];
        }

        public static List<Node> Parse(String text)
        {
            var root = new List<Node>();
            var stack = new Stack<(List<Node> Parent, String Name)>();
            var cur = root;
            int i = 0;
            var l = text.Length;
            while (i < l)
            {
                var c = text[i];
                if (c != '<')
                {
                    var e = text.IndexOf('<', i);
                    if (e < 0)
                        e = l;
                    cur.Add(new Node { Kind = NodeKind.Text, Name = text.Substring(i, e - i) });
                    i = e;
                    continue;
                }
                var rest = text.AsSpan(i);
                if (rest.StartsWith("</"))
                {
                    var e = Find(text, ">", i);
                    if (stack.Count == 0)
                        throw new FormatException("Unexpected end tag at position " + i);
                    var (parent, name) = stack.Pop();
                    if (!text.AsSpan(i + 2, e - i - 2).Trim().SequenceEqual(name))
                        throw new FormatException("Mismatched end tag at position " + i + ", expected </" + name + ">");
                    cur = parent;
                    i = e + 1;
                    continue;
                }
                if (rest.StartsWith("<![CDATA["))
                {
                    var e = Find(text, "]]>", i) + 3;
                    cur.Add(new Node { Kind = NodeKind.Raw, Name = text.Substring(i, e - i) });
                    i = e;
                    continue;
                }
                if (rest.StartsWith("<!--"))
                {
                    var e = Find(text, "-->", i) + 3;
                    cur.Add(new Node { Kind = NodeKind.Raw, Name = text.Substring(i, e - i) });
                    i = e;
                    continue;
                }
                if (rest.StartsWith("<?") || rest.StartsWith("<!"))
                {
                    var e = Find(text, ">", i) + 1;
                    cur.Add(new Node { Kind = NodeKind.Raw, Name = text.Substring(i, e - i) });
                    i = e;
                    continue;
                }
                //  Element
                ++i;
                var ns = i;
                while (!IsNameEnd(At(text, i)))
                    ++i;
                if (i == ns)
                    throw new FormatException("Missing element name at position " + i);
                var node = new Node { Kind = NodeKind.Element, Name = text.Substring(ns, i - ns), Attributes = new(), Children = new() };
                cur.Add(node);
                for (; ; )
                {
                    while (Char.IsWhiteSpace(At(text, i)))
                        ++i;
                    if (text[i] == '/')
                    {
                        if (At(text, i + 1) != '>')
                            throw new FormatException("Expected \"/>\" at position " + i);
                        i += 2;
                        break;
                    }
                    if (text[i] == '>')
                    {
                        ++i;
                        if (stack.Count >= MaxDepth)
                            throw new FormatException("Elements nested deeper than " + MaxDepth);
                        stack.Push((cur, node.Name));
                        cur = node.Children;
                        break;
                    }
                    var an = i;
                    while ((At(text, i) != '=') && !Char.IsWhiteSpace(text[i]) && (text[i] != '>') && (text[i] != '/'))
                        ++i;
                    if (i == an)
                        throw new FormatException("Missing attribute name at position " + i);
                    var name = text.Substring(an, i - an);
                    while (Char.IsWhiteSpace(At(text, i)))
                        ++i;
                    if (text[i] != '=')
                        throw new FormatException("Attribute without a value at position " + i);
                    ++i;
                    while (Char.IsWhiteSpace(At(text, i)))
                        ++i;
                    var q = text[i];
                    if ((q != '"') && (q != '\''))
                        throw new FormatException("Unquoted attribute value at position " + i);
                    var vs = i + 1;
                    var ve = Find(text, q == '"' ? "\"" : "'", vs);
                    var value = text.Substring(vs, ve - vs);
                    if (q == '\'')
                        value = value.Replace("\"", "&quot;");
                    node.Attributes.Add((name, value));
                    i = ve + 1;
                }
            }
            if (stack.Count > 0)
                throw new FormatException("Unclosed element <" + stack.Peek().Name + ">");
            return root;
        }

        static bool IsNameEnd(Char c) => Char.IsWhiteSpace(c) || (c == '>') || (c == '/');

        public static void Write(StringBuilder sb, List<Node> nodes)
        {
            foreach (var n in nodes)
            {
                switch (n.Kind)
                {
                    case NodeKind.Text:
                    case NodeKind.Raw:
                        sb.Append(n.Name);
                        break;
                    case NodeKind.Element:
                        sb.Append('<').Append(n.Name);
                        foreach (var a in n.Attributes)
                            sb.Append(' ').Append(a.Name).Append("=\"").Append(a.Value).Append('"');
                        if (n.Children.Count == 0)
                        {
                            sb.Append("/>");
                        }
                        else
                        {
                            sb.Append('>');
                            Write(sb, n.Children);
                            sb.Append("</").Append(n.Name).Append('>');
                        }
                        break;
                }
            }
        }
    }
}
