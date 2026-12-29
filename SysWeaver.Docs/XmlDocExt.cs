using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml;

namespace SysWeaver.Docs
{

    /// <summary>
    /// Extension methods that look up the XML documentation (summary, remarks, returns, params) of reflection objects at runtime.
    /// </summary>
    /// <remarks>
    /// <para>The documentation is read from the "AssemblyName.xml" file next to each assembly's <see cref="Assembly.Location"/> the first time an assembly is needed,
    /// and all results are cached (thread safe; the reflection objects of collectible assemblies are held weakly, so that they can be unloaded).Assemblies without a location (single-file publish, dynamic) or without a documentation file yield null.</para>
    /// <para>Lookups also search the assemblies of the declaring type's interfaces and base types.
    /// Fields, properties, methods and constructors are matched exactly first (the member definition, regardless of the type it was reflected from),
    /// so a documented base member and a documented override each get their own documentation.
    /// Without an exact match they are matched by name (and signature for methods) against members of the same or a related (base/derived) type,
    /// preferring the closest documented base type (or interface) member (so an undocumented override gets the documentation of the overridden member), else a derived type's member.
    /// Members of constructed generic types (ex: List&lt;int&gt;) and constructed generic methods are looked up on their generic definitions.</para>
    /// <para>Used for command line help (SysWeaver.CommandLine), config file comments (loaded by name from SysWeaver.Common), API/type info and table column descriptions.</para>
    /// </remarks>
    public static partial class XmlDocExt
    {


        /// <summary>
        /// A thread safe cache keyed by reflection objects: keys of collectible assemblies are held weakly (a <see cref="ConditionalWeakTable{TKey, TValue}"/>, so that the assembly can be unloaded),
        /// all other keys in a dictionary.
        /// </summary>
        sealed class ReflectionCache<TKey, TValue> where TKey : class where TValue : class
        {
            public ReflectionCache(Func<TKey, bool> isCollectible)
            {
                IsCollectible = isCollectible;
            }

            readonly Func<TKey, bool> IsCollectible;
            readonly ConcurrentDictionary<TKey, TValue> Strong = new();
            readonly ConditionalWeakTable<TKey, TValue> Weak = new();

            public bool TryGetValue(TKey key, out TValue value) => Strong.TryGetValue(key, out value) || Weak.TryGetValue(key, out value);

            public bool TryAdd(TKey key, TValue value) => IsCollectible(key) ? Weak.TryAdd(key, value) : Strong.TryAdd(key, value);
        }

        static readonly ReflectionCache<Type, List<DocAssembly>> AsmsCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<Type, IXmlDocInfo> TypeCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<FieldInfo, IXmlDocInfo> FieldCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<PropertyInfo, IXmlDocInfo> PropertyCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<MethodInfo, IXmlDocMethodInfo> MethodCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<ParameterInfo, IXmlDocParameterInfo> ParameterCache = new(static x => x.Member.IsCollectible);
        static readonly ReflectionCache<ConstructorInfo, IXmlDocMethodInfo> ConstructorCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<MethodBase, IXmlDocMethodInfo> MethodBaseCache = new(static x => x.IsCollectible);
        static readonly ReflectionCache<MemberInfo, IXmlDocInfo> MemberCache = new(static x => x.IsCollectible);
        static readonly List<DocAssembly> Empty = new List<DocAssembly>();

        static IReadOnlyList<DocAssembly> GetAssemblies(Type type)
        {
            if (type == null)
                return Empty;
            var cache = AsmsCache;
            if (cache.TryGetValue(type, out var asms))
                return asms;
            //  Each assembly once, in the order that they are found (a few assemblies, the last one found is often found again)
            asms = new List<DocAssembly>(1);
            Assembly lastAsm = null;
            var asm = type.Assembly;
            var a = GetAsm(asm);
            lastAsm = asm;
            if (a != null)
                asms.Add(a);
            foreach (var x in type.GetInterfaces())
            {
                asm = x.Assembly;
                if (ReferenceEquals(asm, lastAsm))
                    continue;
                lastAsm = asm;
                a = GetAsm(asm);
                if (a != null)
                    if (!asms.Contains(a))
                        asms.Add(a);
            }
            var t = type;
            for (; ; )
            {
                t = t.BaseType;
                if (t == null)
                    break;
                if (t == typeof(Object))
                    break;
                asm = t.Assembly;
                if (ReferenceEquals(asm, lastAsm))
                    continue;
                lastAsm = asm;
                a = GetAsm(asm);
                if (a != null)
                    if (!asms.Contains(a))
                        asms.Add(a);
            }
            cache.TryAdd(type, asms);
            return asms;
        }

        /// <summary>
        /// Get the member of the generic type definition if the member is declared by a constructed generic type (ex: List&lt;int&gt;.Add => List&lt;T&gt;.Add), since only those are documented
        /// </summary>
        static T Definition<T>(T mi) where T : MemberInfo
        {
            var dt = mi.DeclaringType;
            if ((dt == null) || (!dt.IsConstructedGenericType))
                return mi;
            return (dt.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(mi) as T) ?? mi;
        }

        /// <summary>
        /// Find the documentation of a member: the exact member definition first, then a same-named (same signature) member of a related type:
        /// the closest base type (or interface) member (ex: an undocumented override gets the documentation of the overridden member), else one of a derived type.
        /// </summary>
        static TD Find<TM, TD>(TM def, DocKind kind) where TM : MemberInfo where TD : DocInfo
        {
            var exact = GetAsm(def.Module.Assembly);
            if ((exact != null) && exact.TryGetMember(def, kind, out var d) && (d is TD e))
                return e;
            DocInfo best = null;
            Type bestType = null;
            DocInfo other = null;
            foreach (var asm in GetAssemblies(def.DeclaringType))
                asm.FindRelated(def, kind, ref best, ref bestType, ref other);
            return (best ?? other) as TD;
        }



        /// <summary>
        /// Get the documentation of a type.
        /// </summary>
        /// <param name="type">The type, may be null. By-ref and array types use their element type, constructed generic types use the generic type definition.</param>
        /// <returns>The documentation, or null if not found (or <paramref name="type"/> is null).</returns>
        /// <remarks>A type that only has documented members (but no own documentation) returns an instance with null texts.</remarks>
        public static IXmlDocInfo XmlDoc(this Type type)
        {
            if (type == null)
                return null;
            var cache = TypeCache;
            if (cache.TryGetValue(type, out var docType))
                return docType;
            var key = type;
            if (type.IsByRef)
                type = type.GetElementType() ?? throw new NullReferenceException();
            if (type.IsArray)
                type = type.GetElementType() ?? throw new NullReferenceException();
            if (type.IsGenericType)
                type = type.GetGenericTypeDefinition();
            //  The documentation of the type's own assembly is used first: only read the files of the related assemblies if the type isn't documented there
            var own = GetAsm(type.Assembly);
            if ((own != null) && own.TryGetType(type, out var t))
            {
                docType = t;
            }
            else
            {
                foreach (var asm in GetAssemblies(type))
                {
                    if (asm.TryGetType(type, out t))
                    {
                        docType = t;
                        break;
                    }
                }
            }
            cache.TryAdd(key, docType);
            return docType;
        }


        /// <summary>
        /// Get the documentation of an enum value (or any public static field).
        /// </summary>
        /// <param name="type">The enum type.</param>
        /// <param name="enumValueName">The name of the enum value (case sensitive).</param>
        /// <returns>The documentation, or null if not found.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="type"/> (DEBUG builds only) or <paramref name="enumValueName"/> is null.</exception>
        public static IXmlDocInfo XmlDocEnum(this Type type, String enumValueName)
        {
#if DEBUG
            ArgumentNullException.ThrowIfNull(type);
#endif//DEBUG
            var fi = type.GetField(enumValueName, BindingFlags.Public | BindingFlags.Static);
            return fi?.XmlDoc();
        }



        /// <summary>
        /// Get the summary documentation of a property.
        /// </summary>
        /// <param name="mi">The property, may be null.</param>
        /// <returns>The summary text, or null if not found.</returns>
        public static String XmlSummary(this PropertyInfo mi) => XmlDoc(mi)?.Summary;
        /// <summary>
        /// Get the summary documentation of a field.
        /// </summary>
        /// <param name="mi">The field, may be null.</param>
        /// <returns>The summary text, or null if not found.</returns>
        public static String XmlSummary(this FieldInfo mi) => XmlDoc(mi)?.Summary;

        /// <summary>
        /// Get the documentation of a field (also used for enum values).
        /// </summary>
        /// <param name="mi">The field, may be null.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocInfo XmlDoc(this FieldInfo mi)
        {
            if (mi == null)
                return null;
            var cache = FieldCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            docType = Find<FieldInfo, DocInfo>(Definition(mi), DocKind.Field);
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a property.
        /// </summary>
        /// <param name="mi">The property, may be null.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocInfo XmlDoc(this PropertyInfo mi)
        {
            if (mi == null)
                return null;
            var cache = PropertyCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            docType = Find<PropertyInfo, DocInfo>(Definition(mi), DocKind.Property);
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a method, including its parameters and return value.
        /// </summary>
        /// <param name="mi">The method, may be null.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocMethodInfo XmlDoc(this MethodInfo mi)
        {
            if (mi == null)
                return null;
            var cache = MethodCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            docType = Find<MethodInfo, DocMethodInfo>(Definition(mi.IsConstructedGenericMethod ? mi.GetGenericMethodDefinition() : mi), DocKind.Method);
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a method or constructor parameter.
        /// </summary>
        /// <param name="mi">The parameter, may be null. For the return parameter (position -1) the &lt;returns&gt; text is used.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocParameterInfo XmlDoc(this ParameterInfo mi)
        {
            if (mi == null)
                return null;
            var cache = ParameterCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            var method = mi.Member;
            var m = method.XmlDoc() as IXmlDocMethodInfo;
            if (m != null)
            {
                var pos = mi.Position;
                if (pos < 0)
                {
                    docType = new DocParameterInfo(m.Returns);
                }
                else
                {
                    var mp = m.Parameters;
                    if (mp != null)
                        docType = pos < mp.Length ? mp[pos] : null;
                }
            }
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a constructor, including its parameters.
        /// </summary>
        /// <param name="mi">The constructor, may be null.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocMethodInfo XmlDoc(this ConstructorInfo mi)
        {
            if (mi == null)
                return null;
            var cache = ConstructorCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            docType = Find<ConstructorInfo, DocMethodInfo>(Definition(mi), DocKind.Constructor);
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a method or constructor.
        /// </summary>
        /// <param name="mi">The method or constructor, may be null.</param>
        /// <returns>The documentation, or null if not found.</returns>
        public static IXmlDocMethodInfo XmlDoc(this MethodBase mi)
        {
            if (mi == null)
                return null;
            var cache = MethodBaseCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            if (mi.IsConstructor)
                docType = (mi as ConstructorInfo).XmlDoc();
            else
                docType = (mi as MethodInfo).XmlDoc();
            cache.TryAdd(mi, docType);
            return docType;
        }

        /// <summary>
        /// Get the documentation of a field, property, method or constructor.
        /// </summary>
        /// <param name="mi">The member, may be null.</param>
        /// <returns>The documentation (an <see cref="IXmlDocMethodInfo"/> for methods and constructors), or null if not found or for other member kinds (types, events).</returns>
        public static IXmlDocInfo XmlDoc(this MemberInfo mi)
        {
            if (mi == null)
                return null;
            var cache = MemberCache;
            if (cache.TryGetValue(mi, out var docType))
                return docType;
            switch (mi.MemberType)
            {
                case MemberTypes.Field:
                    docType = (mi as FieldInfo).XmlDoc();
                    break;
                case MemberTypes.Property:
                    docType = (mi as PropertyInfo).XmlDoc();
                    break;
                case MemberTypes.Method:
                    docType = (mi as MethodInfo).XmlDoc();
                    break;
                case MemberTypes.Constructor:
                    docType = (mi as ConstructorInfo).XmlDoc();
                    break;
            }
            cache.TryAdd(mi, docType);
            return docType;
        }


        /// <summary>
        /// Combine the summary and remarks into a single text, suitable for a tool tip or title.
        /// </summary>
        /// <param name="i">The documentation, may be null.</param>
        /// <returns>The summary, the remarks, or both separated by a "-------" line; null if <paramref name="i"/> is null or both are missing.</returns>
        public static String ToTitle(this IXmlDocInfo i)
        {
            if (i == null)
                return null;
            //  The documentation found by this class keeps the combined text
            if (i is DocInfo d)
                return d.GetTitle();
            var s = i.Summary;
            var r = i.Remarks;
            if (s == null)
                return r;
            if (r == null)
                return s;
            return String.Concat(s, TitleSeparator, r);
        }

        /// <summary>
        /// The text between the summary and the remarks of a title
        /// </summary>
        const String TitleSeparator = "\n-------\n\n";


        /// <summary>
        /// Immutable <see cref="IXmlDocInfo"/> implementation (texts are trimmed).
        /// </summary>
        class DocInfo : IXmlDocInfo
        {
            public override string ToString()
            {
                return String.Concat("Summary: ", Summary, Remarks == null ? "" : String.Concat(Environment.NewLine, "Remarks: ", Remarks));
            }

            public DocInfo(String summary, String remarks)
            {
                Summary = summary?.Trim();
                Remarks = remarks?.Trim();
            }
            public readonly String Summary;
            public readonly String Remarks;
            String IXmlDocInfo.Summary => Summary;
            String IXmlDocInfo.Remarks => Remarks;

            /// <summary>
            /// The summary and the remarks as one text (created the first time it's used)
            /// </summary>
            String Title;

            /// <summary>
            /// The summary, the remarks, or both separated by a "-------" line; null if both are missing (see <see cref="ToTitle"/>)
            /// </summary>
            public String GetTitle()
            {
                var s = Summary;
                var r = Remarks;
                if (s == null)
                    return r;
                if (r == null)
                    return s;
                return Title ??= String.Concat(s, TitleSeparator, r);
            }
        }


        /// <summary>
        /// Immutable <see cref="IXmlDocParameterInfo"/> implementation (text is trimmed).
        /// </summary>
        class DocParameterInfo : IXmlDocParameterInfo
        {
            public override string ToString()
            {
                return String.Concat("Param: ", Summary);
            }
            public DocParameterInfo(String summary)
            {
                Summary = summary?.Trim();
            }
            public readonly String Summary;
            String IXmlDocParameterInfo.Param => Summary;
        }

        /// <summary>
        /// Immutable <see cref="IXmlDocMethodInfo"/> implementation.
        /// </summary>
        sealed class DocMethodInfo : DocInfo, IXmlDocMethodInfo
        {
            public override string ToString()
            {
                var p = Parameters;
                int pc = p?.Length ?? 0;
                return String.Concat("Summary: ", Summary, Returns == null ? "" : String.Concat(Environment.NewLine, "Returns: ", Returns), pc <= 0 ? "" : String.Concat(Environment.NewLine, String.Join(Environment.NewLine, Enumerable.Range(0, pc).Select(x => String.Concat("Param ", x + 1, ": ", (p ?? throw new NullReferenceException())[x]?.Param ?? "")))), Remarks == null ? "" : String.Concat(Environment.NewLine, "Remarks: ", Remarks));
            }
            public DocMethodInfo(String summary, String remarks, String returns, IXmlDocParameterInfo[] parameters) : base(summary, remarks)
            {
                Returns = returns?.Trim();
                Parameters = parameters;
            }
            public readonly String Returns;
            public readonly IXmlDocParameterInfo[] Parameters;
            String IXmlDocMethodInfo.Returns => Returns;
            IXmlDocParameterInfo[] IXmlDocMethodInfo.Parameters => Parameters;
        }


        /// <summary>
        /// Matches the exact same member definition (same module and metadata token), regardless of the type it was reflected from.
        /// </summary>
        sealed class MemberInfoComparer : IEqualityComparer<MemberInfo>
        {
            MemberInfoComparer()
            {
            }

            public static readonly MemberInfoComparer Comparer = new MemberInfoComparer();


            bool IEqualityComparer<MemberInfo>.Equals(MemberInfo x, MemberInfo y)
            {
                if (x == null)
                    return y == null;
                if (y == null)
                    return false;
                return (x.MetadataToken == y.MetadataToken) && (x.Module == y.Module);
            }

            int IEqualityComparer<MemberInfo>.GetHashCode(MemberInfo obj) => obj.MetadataToken;
        }




        /// <summary>
        /// Matches fields by name when the declaring types are the same or related by inheritance (so a member found on a derived type matches the documented base member).
        /// </summary>
        sealed class FieldInfoComparer : IEqualityComparer<FieldInfo>
        {
            public bool Equals(FieldInfo x, FieldInfo y)
            {
                if (!String.Equals(x.Name, y.Name, StringComparison.Ordinal)) 
                    return false;
                if (!x.DeclaringType.IsAssignableFrom(y.DeclaringType))
                    if (!y.DeclaringType.IsAssignableFrom(x.DeclaringType))
                        return false;
                return true;
            }

            public int GetHashCode([DisallowNull] FieldInfo obj) => obj.Name.GetHashCode();
        }

        /// <summary>
        /// Matches properties by name when the declaring types are the same or related by inheritance (so a member found on a derived type matches the documented base member).
        /// </summary>
        sealed class PropertyInfoComparer : IEqualityComparer<PropertyInfo>
        {
            public bool Equals(PropertyInfo x, PropertyInfo y)
            {
                if (!String.Equals(x.Name, y.Name, StringComparison.Ordinal))
                    return false;
                if (!x.DeclaringType.IsAssignableFrom(y.DeclaringType))
                    if (!y.DeclaringType.IsAssignableFrom(x.DeclaringType))
                        return false;
                return true;
            }

            public int GetHashCode([DisallowNull] PropertyInfo obj) => obj.Name.GetHashCode();
        }


        /// <summary>
        /// Matches methods by name, related declaring types, return type, static-ness and parameter names/types/in/out.
        /// </summary>
        sealed class MethodInfoComparer : IEqualityComparer<MethodInfo>
        {
            public bool Equals(MethodInfo x, MethodInfo y)
            {
                if (!String.Equals(x.Name, y.Name, StringComparison.Ordinal))
                    return false;
                if (!x.DeclaringType.IsAssignableFrom(y.DeclaringType))
                    if (!y.DeclaringType.IsAssignableFrom(x.DeclaringType))
                        return false;
                if (x.ReturnType != y.ReturnType)
                    return false;
                if (x.IsStatic != y.IsStatic)
                    return false;
                var a = x.GetParameters();
                var b = y.GetParameters();
                if ((a == null) || (b == null))
                    if (a != b)
                        return false;
                var l = a.Length;
                if (l != b.Length)
                    return false;
                for (int i = 0; i< l; ++ i)
                {
                    var aa = a[i];
                    var bb = b[i];
                    if (!String.Equals(aa.Name, bb.Name, StringComparison.Ordinal))
                        return false;
                    if (aa.ParameterType != bb.ParameterType)
                        return false;
                    if (aa.IsIn != bb.IsIn) 
                        return false;
                    if (aa.IsOut != bb.IsOut)
                        return false;
                }
                return true;
            }

            public int GetHashCode([DisallowNull] MethodInfo obj) => obj.Name.GetHashCode();
        }


        /// <summary>
        /// Matches constructors by related declaring types, static-ness and parameter names/types/in/out.
        /// </summary>
        sealed class ConstructorInfoComparer : IEqualityComparer<ConstructorInfo>
        {
            public bool Equals(ConstructorInfo x, ConstructorInfo y)
            {
                if (!String.Equals(x.Name, y.Name, StringComparison.Ordinal))
                    return false;
                if (!x.DeclaringType.IsAssignableFrom(y.DeclaringType))
                    if (!y.DeclaringType.IsAssignableFrom(x.DeclaringType))
                        return false;
                if (x.IsStatic != y.IsStatic)
                    return false;
                var a = x.GetParameters();
                var b = y.GetParameters();
                if ((a == null) || (b == null))
                    if (a != b)
                        return false;
                var l = a.Length;
                if (l != b.Length)
                    return false;
                for (int i = 0; i < l; ++i)
                {
                    var aa = a[i];
                    var bb = b[i];
                    if (!String.Equals(aa.Name, bb.Name, StringComparison.Ordinal))
                        return false;
                    if (aa.ParameterType != bb.ParameterType)
                        return false;
                    if (aa.IsIn != bb.IsIn)
                        return false;
                    if (aa.IsOut != bb.IsOut)
                        return false;
                }
                return true;
            }

            public int GetHashCode([DisallowNull] ConstructorInfo obj) => obj.Name.GetHashCode();
        }

        static readonly FieldInfoComparer SameField = new FieldInfoComparer();
        static readonly PropertyInfoComparer SameProperty = new PropertyInfoComparer();
        static readonly MethodInfoComparer SameMethod = new MethodInfoComparer();
        static readonly ConstructorInfoComparer SameConstructor = new ConstructorInfoComparer();

        /// <summary>
        /// The kinds of entries in a documentation file that are used
        /// </summary>
        enum DocKind : byte
        {
            /// <summary>
            /// A type ("T:")
            /// </summary>
            Type = 0,
            /// <summary>
            /// A field ("F:")
            /// </summary>
            Field,
            /// <summary>
            /// A property ("P:")
            /// </summary>
            Property,
            /// <summary>
            /// A method ("M:") that isn't a constructor
            /// </summary>
            Method,
            /// <summary>
            /// A constructor ("M:" with a name that starts with "#ctor")
            /// </summary>
            Constructor,
        }

        /// <summary>
        /// Test if two members of a kind have the same signature and are declared by related types (see the comparers)
        /// </summary>
        static bool SameSignature(DocKind kind, MemberInfo x, MemberInfo y)
        {
            switch (kind)
            {
                case DocKind.Field:
                    return SameField.Equals((FieldInfo)x, (FieldInfo)y);
                case DocKind.Property:
                    return SameProperty.Equals((PropertyInfo)x, (PropertyInfo)y);
                case DocKind.Method:
                    return SameMethod.Equals((MethodInfo)x, (MethodInfo)y);
                case DocKind.Constructor:
                    return SameConstructor.Equals((ConstructorInfo)x, (ConstructorInfo)y);
            }
            return false;
        }

        /// <summary>
        /// The entries of a documentation file that name the same type: the type itself and its members ("Ns.Outer.Inner" in "T:Ns.Outer.Inner" and "F:Ns.Outer.Inner.Field")
        /// </summary>
        sealed class DocGroup
        {
            public DocGroup(String id)
            {
                Id = id;
            }

            /// <summary>
            /// The type name as written in the file
            /// </summary>
            public readonly String Id;

            public override string ToString() => Id;

            /// <summary>
            /// The first and last entry of the group (linked by <see cref="DocEntry.NextInGroup"/>, in file order)
            /// </summary>
            public int First = -1, Last = -1;

            /// <summary>
            /// The type, null if it isn't found (valid when <see cref="TypeResolved"/> is true)
            /// </summary>
            public Type Type;
            public bool TypeResolved;

            /// <summary>
            /// The documentation of the type, null if neither the type nor any of its members is found (valid when <see cref="DocResolved"/> is true)
            /// </summary>
            public DocInfo Doc;
            public bool DocResolved;
        }

        /// <summary>
        /// An entry (member element) of a documentation file: the texts as read, and the reflection object once it's looked up
        /// </summary>
        struct DocEntry
        {
            public DocKind Kind;
            /// <summary>
            /// 0 = not looked up, <see cref="Found"/> or <see cref="NotFound"/>
            /// </summary>
            public byte State;
            public const byte Found = 1;
            public const byte NotFound = 2;
            /// <summary>
            /// The type that the entry names
            /// </summary>
            public DocGroup Group;
            /// <summary>
            /// The member name as written in the file (methods: with any generic parameter count, '#' replaced by '.'), null for a type
            /// </summary>
            public String Name;
            /// <summary>
            /// The parameter types of a method as written in the file, null if there are none
            /// </summary>
            public String Args;
            public String Summary;
            public String Remarks;
            /// <summary>
            /// Only read for methods
            /// </summary>
            public String Returns;
            /// <summary>
            /// The param elements of a method (name and text) in file order, null if there are none
            /// </summary>
            public KeyValuePair<String, String>[] Params;
            /// <summary>
            /// The next entry of the same type, -1 if this is the last one
            /// </summary>
            public int NextInGroup;
            /// <summary>
            /// The next member entry of the same kind that can have the same name, -1 if this is the last one
            /// </summary>
            public int NextNamed;
            /// <summary>
            /// The member (valid when found), null for a type
            /// </summary>
            public MemberInfo Member;
            /// <summary>
            /// The documentation (valid when found)
            /// </summary>
            public DocInfo Doc;
        }

        /// <summary>
        /// The first and last entry of a chain of entries
        /// </summary>
        struct DocChain
        {
            public int First;
            public int Last;
        }

        /// <summary>
        /// The documentation file of one assembly.
        /// The file is read once (the names and the texts of every entry), the types and members that the entries name are looked up (reflection) when they are first needed:
        /// a type and its members when the documentation of the type or of one of its members is asked for, the members with a name when a related member is searched.
        /// </summary>
        /// <remarks>
        /// <para>An entry documents the member of the type that it names, in file order: the first entry that finds a type or member is the one used for it.
        /// An entry that isn't found, or where the lookup throws (ex: a parameter type of an assembly that is missing), is ignored (only that entry).</para>
        /// <para>What is found is the same as when every entry is looked up in file order, for files as the compilers write them (every entry names the type that declares the member).
        /// An entry that names a member through a derived type (a file that is older than its assembly) is found too, with two differences to looking up everything:
        /// the entry of the declaring type is used before an earlier entry of a derived type, and an entry that names a method of <see cref="Object"/>, <see cref="ValueType"/> or <see cref="Enum"/>
        /// through a type that doesn't override it is only used for that type and the types related to it.</para>
        /// <para>A file with type names that the lookups can't be made from (chars that the compilers never write in a type name, such as '+', ',' or '['; can only be found in a hand made file)
        /// is looked up completely when it's first used.</para>
        /// <para>The file is read before the instance is published, everything after that is done while holding the lock of <see cref="DocAssemblies"/>.</para>
        /// </remarks>
        sealed class DocAssembly
        {
            public DocAssembly(String name)
            {
                Name = name;
                GroupLookup = Groups.GetAlternateLookup<ReadOnlySpan<Char>>();
                MethodLookup = MethodNames.GetAlternateLookup<ReadOnlySpan<Char>>();
            }
            readonly String Name;
            public override string ToString() => Name;

            /// <summary>
            /// The assembly that the types are looked up in
            /// </summary>
            Assembly Asm;

            DocEntry[] Entries = [];
            int Count;

            readonly Dictionary<String, DocGroup> Groups = new Dictionary<String, DocGroup>(StringComparer.Ordinal);
            readonly Dictionary<String, DocGroup>.AlternateLookup<ReadOnlySpan<Char>> GroupLookup;

            //  The member entries by name (linked by DocEntry.NextNamed, in file order). Methods by the name without the generic parameter count, all constructors are one chain.
            readonly Dictionary<String, DocChain> FieldNames = new Dictionary<String, DocChain>(StringComparer.Ordinal);
            readonly Dictionary<String, DocChain> PropertyNames = new Dictionary<String, DocChain>(StringComparer.Ordinal);
            readonly Dictionary<String, DocChain> MethodNames = new Dictionary<String, DocChain>(StringComparer.Ordinal);
            readonly Dictionary<String, DocChain>.AlternateLookup<ReadOnlySpan<Char>> MethodLookup;
            int FirstConstructor = -1;
            int LastConstructor = -1;

            /// <summary>
            /// True if some type name can be the name of a type in more than one way (the entries can't be found from a type then, everything is looked up)
            /// </summary>
            bool LookupAll;

            /// <summary>
            /// Chars that the compilers don't write in the type name of an entry: nested types (as reflection writes them), assembly names, arrays, pointers, by ref, escaped chars and spaces
            /// </summary>
            static readonly SearchValues<Char> OtherTypeNameChars = SearchValues.Create("+,[]&*\\ \t\r\n");

            #region Reading (before the instance is published)

            /// <summary>
            /// Start reading the documentation file of an assembly
            /// </summary>
            /// <param name="asm">The assembly</param>
            /// <param name="sizeHint">The expected number of entries</param>
            public void Begin(Assembly asm, int sizeHint)
            {
                Asm = asm;
                Entries = new DocEntry[Math.Max(1, sizeHint)];
            }

            /// <summary>
            /// Get the entries of a type name (added if it's new)
            /// </summary>
            public DocGroup GetGroup(ReadOnlySpan<Char> id)
            {
                if (GroupLookup.TryGetValue(id, out var g))
                    return g;
                var s = new String(id);
                g = new DocGroup(s);
                Groups.Add(s, g);
                if ((id.Length == 0) || (id[0] == '.') || (id[id.Length - 1] == '.') || id.ContainsAny(OtherTypeNameChars) || id.Contains("..", StringComparison.Ordinal))
                    LookupAll = true;
                return g;
            }

            /// <summary>
            /// Add an entry (in file order)
            /// </summary>
            public void Add(DocKind kind, DocGroup group, String name, String args, String summary, String remarks, String returns, KeyValuePair<String, String>[] pars)
            {
                var index = Count;
                if (index >= Entries.Length)
                    Array.Resize(ref Entries, index * 2);
                Count = index + 1;
                ref var e = ref Entries[index];
                e.Kind = kind;
                e.Group = group;
                e.Name = name;
                e.Args = args;
                e.Summary = summary;
                e.Remarks = remarks;
                e.Returns = returns;
                e.Params = pars;
                e.NextInGroup = -1;
                e.NextNamed = -1;
                if (group.Last < 0)
                    group.First = index;
                else
                    Entries[group.Last].NextInGroup = index;
                group.Last = index;
                bool exists;
                switch (kind)
                {
                    case DocKind.Field:
                        Link(ref CollectionsMarshal.GetValueRefOrAddDefault(FieldNames, name, out exists), exists, index);
                        break;
                    case DocKind.Property:
                        Link(ref CollectionsMarshal.GetValueRefOrAddDefault(PropertyNames, name, out exists), exists, index);
                        break;
                    case DocKind.Method:
                        {
                            //  "Name`2" is the generic method "Name" (or a method with that name)
                            var tick = name.LastIndexOf('`');
                            if (tick < 0)
                                Link(ref CollectionsMarshal.GetValueRefOrAddDefault(MethodNames, name, out exists), exists, index);
                            else
                                Link(ref CollectionsMarshal.GetValueRefOrAddDefault(MethodLookup, name.AsSpan(0, tick), out exists), exists, index);
                            break;
                        }
                    case DocKind.Constructor:
                        if (LastConstructor < 0)
                            FirstConstructor = index;
                        else
                            Entries[LastConstructor].NextNamed = index;
                        LastConstructor = index;
                        break;
                }
            }

            void Link(ref DocChain chain, bool exists, int index)
            {
                if (exists)
                    Entries[chain.Last].NextNamed = index;
                else
                    chain.First = index;
                chain.Last = index;
            }

            /// <summary>
            /// The file is read: free the memory that isn't used
            /// </summary>
            public void End()
            {
                if (Entries.Length > Count)
                    Array.Resize(ref Entries, Count);
                Groups.TrimExcess();
                FieldNames.TrimExcess();
                PropertyNames.TrimExcess();
                MethodNames.TrimExcess();
            }

            #endregion//Reading

            #region Looking up the types and members of the entries

            const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            //  The methods and constructors of the type that was last searched, the signature texts are created when they are first compared
            Type MethodsOf;
            MethodInfo[] Methods;
            String[] MethodSigs;
            String[] MethodParams;
            ParameterInfo[][] MethodParamInfos;
            Type ConstructorsOf;
            ConstructorInfo[] Constructors;
            String[] ConstructorParams;
            ParameterInfo[][] ConstructorParamInfos;

            /// <summary>
            /// The parameters of the method or constructor that was last found by its parameter types (read only, getting them from the method makes a copy)
            /// </summary>
            ParameterInfo[] FoundParams;

            /// <summary>
            /// Used to build the parameter types text of methods
            /// </summary>
            System.Text.StringBuilder Sig;

            /// <summary>
            /// The type of a type name of the file (ex: "Ns.Outer.Inner"), where any number of the trailing parts can be nested types, null if it isn't found (or the lookup throws)
            /// </summary>
            Type GetType(DocGroup g)
            {
                if (g.TypeResolved)
                    return g.Type;
                g.TypeResolved = true;
                try
                {
                    var names = g.Id.Split('.');
                    TryResolveType(out var t, out _, names, names.Length, Asm);
                    g.Type = t;
                }
                catch
                {
                }
                return g.Type;
            }

            /// <summary>
            /// Look up the type or member of an entry (once).
            /// </summary>
            /// <returns>True if it's found</returns>
            bool Resolve(int index)
            {
                var entries = Entries;
                var state = entries[index].State;
                if (state != 0)
                    return state == DocEntry.Found;
                entries[index].State = DocEntry.NotFound;
                try
                {
                    //  A copy: a lookup can run code that looks up documentation (ex: an assembly resolver)
                    var e = entries[index];
                    var t = GetType(e.Group);
                    if (t == null)
                        return false;
                    MemberInfo member = null;
                    DocInfo doc;
                    switch (e.Kind)
                    {
                        case DocKind.Type:
                            doc = new DocInfo(e.Summary, e.Remarks);
                            break;
                        case DocKind.Field:
                            member = t.GetField(e.Name, AllMembers);
                            if (member == null)
                                return false;
                            doc = new DocInfo(e.Summary, e.Remarks);
                            break;
                        case DocKind.Property:
                            member = t.GetProperty(e.Name, AllMembers);
                            if (member == null)
                                return false;
                            doc = new DocInfo(e.Summary, e.Remarks);
                            break;
                        default:
                            {
                                var args = e.Args.AsSpan();
                                MethodBase method = null;
                                FoundParams = null;
                                if (e.Kind == DocKind.Constructor)
                                {
                                    try
                                    {
                                        method = args.Length > 0 ? null : t.GetConstructor(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static, null, EmptyTypes, null);
                                    }
                                    catch
                                    {
                                    }
                                    method ??= FindConstructor(t, e.Name, args);
                                }
                                else
                                {
                                    try
                                    {
                                        method = args.Length > 0 ? null : t.GetMethod(e.Name, AllMembers, null, EmptyTypes, null);
                                    }
                                    catch
                                    {
                                    }
                                    method ??= FindMethod(t, e.Name, args);
                                }
                                if (method == null)
                                    return false;
                                IXmlDocParameterInfo[] ps = null;
                                var psi = FoundParams ?? method.GetParameters();
                                if ((psi != null) && (psi.Length > 0))
                                {
                                    ps = new IXmlDocParameterInfo[psi.Length];
                                    var pars = e.Params;
                                    if (pars != null)
                                    {
                                        foreach (var p in pars)
                                        {
                                            //  The last parameter with the name (a later param element with the same name replaces an earlier one)
                                            for (int i = psi.Length - 1; i >= 0; --i)
                                            {
                                                if (String.Equals(psi[i].Name, p.Key))
                                                {
                                                    ps[i] = new DocParameterInfo(p.Value);
                                                    break;
                                                }
                                            }
                                        }
                                    }
                                }
                                member = method;
                                doc = new DocMethodInfo(e.Summary, e.Remarks, e.Returns, ps);
                                break;
                            }
                    }
                    entries[index].Member = member;
                    entries[index].Doc = doc;
                    entries[index].State = DocEntry.Found;
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            /// <summary>
            /// Find a method of a type by the name (with the number of generic parameters) and the parameter types of the file: the first one that matches
            /// </summary>
            MethodInfo FindMethod(Type t, String name, ReadOnlySpan<Char> argTypes)
            {
                if (MethodsOf != t)
                {
                    var m = t.GetMethods(AllMembers);
                    Methods = m;
                    MethodSigs = new String[m.Length];
                    MethodParams = new String[m.Length];
                    MethodParamInfos = new ParameterInfo[m.Length][];
                    MethodsOf = t;
                }
                var methods = Methods;
                var names = MethodSigs;
                var pars = MethodParams;
                var infos = MethodParamInfos;
                for (int i = 0; i < methods.Length; ++i)
                {
                    var mis = methods[i];
                    if (mis == null)
                        continue;
                    var sig = names[i];
                    if (sig == null)
                    {
                        sig = mis.Name;
                        if (mis.IsGenericMethod)
                            sig += GenericParameter + mis.GetGenericArguments().Length;
                        names[i] = sig;
                    }
                    if (sig != name)
                        continue;
                    var pm = pars[i] ??= GetParamatersSig(mis, out infos[i]);
                    if (argTypes.SequenceEqual(pm))
                    {
                        FoundParams = infos[i];
                        return mis;
                    }
                }
                return null;
            }

            /// <summary>
            /// Find a constructor of a type by the name and the parameter types of the file: the first one that matches
            /// </summary>
            ConstructorInfo FindConstructor(Type t, String name, ReadOnlySpan<Char> argTypes)
            {
                if (ConstructorsOf != t)
                {
                    var m = t.GetConstructors(AllMembers);
                    Constructors = m;
                    ConstructorParams = new String[m.Length];
                    ConstructorParamInfos = new ParameterInfo[m.Length][];
                    ConstructorsOf = t;
                }
                var ctors = Constructors;
                var pars = ConstructorParams;
                var infos = ConstructorParamInfos;
                for (int i = 0; i < ctors.Length; ++i)
                {
                    var mis = ctors[i];
                    String sig = mis.Name;
                    if (mis.IsGenericMethod)
                        sig += GenericParameter + mis.GetGenericArguments().Length;
                    if (sig != name)
                        continue;
                    var pm = pars[i] ??= GetParamatersSig(mis, out infos[i]);
                    if (argTypes.SequenceEqual(pm))
                    {
                        FoundParams = infos[i];
                        return mis;
                    }
                }
                return null;
            }

            /// <summary>
            /// The parameter types of a method as they are written in a documentation file
            /// </summary>
            /// <param name="m">The method</param>
            /// <param name="p">The parameters of the method</param>
            String GetParamatersSig(MethodBase m, out ParameterInfo[] p)
            {
                p = m.GetParameters();
                if (p.Length <= 0)
                    return String.Empty;
                if (p.Length == 1)
                    return (GetParamaterSig(p[0]) ?? String.Empty).Replace('+', '.');
                var sb = Sig ??= new System.Text.StringBuilder();
                sb.Clear();
                sb.Append(GetParamaterSig(p[0]));
                for (int i = 1; i < p.Length; ++i)
                    sb.Append(',').Append(GetParamaterSig(p[i]));
                sb.Replace('+', '.');
                return sb.ToString();
            }

            #endregion//Looking up the types and members of the entries

            #region Everything looked up

            /// <summary>
            /// The documented types (and the types of documented members), null until everything is looked up (<see cref="ResolveAll"/>)
            /// </summary>
            public Dictionary<Type, DocInfo> Types;

            /// <summary>
            /// All documented fields, properties, methods and constructors, keyed by the exact member definition, null until everything is looked up (<see cref="ResolveAll"/>)
            /// </summary>
            public Dictionary<MemberInfo, DocInfo> Members;

            /// <summary>
            /// The found entries of every member kind (field, property, method, constructor) by the name of the member, in file order, null until everything is looked up
            /// </summary>
            Dictionary<String, List<int>>[] Named;

            /// <summary>
            /// Look up the type or member of every entry (in file order).
            /// Done for files that the entries can't be found by type in, and to compare what the lookups find one by one to everything (tests).
            /// </summary>
            public void ResolveAll()
            {
                lock (DocAssemblies)
                {
                    if (Types != null)
                        return;
                    var types = new Dictionary<Type, DocInfo>();
                    var members = new Dictionary<MemberInfo, DocInfo>(MemberInfoComparer.Comparer);
                    var named = new Dictionary<String, List<int>>[4];
                    for (int i = 0; i < named.Length; ++i)
                        named[i] = new Dictionary<String, List<int>>(StringComparer.Ordinal);
                    var count = Count;
                    for (int i = 0; i < count; ++i)
                    {
                        if (!Resolve(i))
                            continue;
                        var e = Entries[i];
                        var t = e.Group.Type;
                        if (e.Kind == DocKind.Type)
                        {
                            types.TryAdd(t, e.Doc);
                            continue;
                        }
                        //  A type that only has documented members (or members before its own entry) has documentation without texts
                        if (!types.ContainsKey(t))
                            types.TryAdd(t, new DocInfo(null, null));
                        members.TryAdd(e.Member, e.Doc);
                        ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(named[(int)e.Kind - 1], e.Member.Name, out _);
                        (list ??= new List<int>(1)).Add(i);
                    }
                    MethodsOf = null;
                    Methods = null;
                    MethodSigs = null;
                    MethodParams = null;
                    MethodParamInfos = null;
                    ConstructorsOf = null;
                    Constructors = null;
                    ConstructorParams = null;
                    ConstructorParamInfos = null;
                    FoundParams = null;
                    Named = named;
                    Members = members;
                    Types = types;
                }
            }

            /// <summary>
            /// True if everything is looked up (done here for a file that needs it)
            /// </summary>
            bool IsAllResolved()
            {
                if (Types != null)
                    return true;
                if (!LookupAll)
                    return false;
                ResolveAll();
                return true;
            }

            #endregion//Everything looked up

            #region Lookups

            Type LastType;
            DocGroup LastGroup;

            /// <summary>
            /// The entries of a type: the type name of an entry is the full name of the type with '.' between nested types.
            /// </summary>
            /// <returns>The entries, null if there are none (or the name is the name of another type)</returns>
            DocGroup FindGroup(Type type)
            {
                if (type == null)
                    return null;
                if (ReferenceEquals(type, LastType))
                    return LastGroup;
                DocGroup group = null;
                var name = type.FullName;
                if (name != null)
                {
                    if (name.Contains('+'))
                        name = name.Replace('+', '.');
                    if (Groups.TryGetValue(name, out var g) && (GetType(g) == type))
                        group = g;
                }
                LastType = type;
                LastGroup = group;
                return group;
            }

            /// <summary>
            /// Get the documentation of a type.
            /// </summary>
            /// <returns>True if the type or one of its members is documented in the file (a type that only has documented members has documentation without texts)</returns>
            public bool TryGetType(Type type, out DocInfo doc)
            {
                lock (DocAssemblies)
                {
                    if (IsAllResolved())
                        return Types.TryGetValue(type, out doc);
                    doc = null;
                    var g = FindGroup(type);
                    if (g == null)
                        return false;
                    if (!g.DocResolved)
                    {
                        g.DocResolved = true;
                        //  The first entry that is found: the type, or a member (found before any entry of the type itself)
                        for (int i = g.First; i >= 0; i = Entries[i].NextInGroup)
                        {
                            if (!Resolve(i))
                                continue;
                            g.Doc = Entries[i].Kind == DocKind.Type ? Entries[i].Doc : new DocInfo(null, null);
                            break;
                        }
                    }
                    doc = g.Doc;
                    return doc != null;
                }
            }

            /// <summary>
            /// True if a member entry can find a member with a name
            /// </summary>
            static bool CanBeNamed(in DocEntry e, String name)
            {
                switch (e.Kind)
                {
                    case DocKind.Field:
                    case DocKind.Property:
                        return String.Equals(e.Name, name);
                    case DocKind.Method:
                        {
                            //  The name, or the name and a generic parameter count
                            var n = e.Name;
                            return n.StartsWith(name, StringComparison.Ordinal) && ((n.Length == name.Length) || (n[name.Length] == '`'));
                        }
                }
                return true;
            }

            /// <summary>
            /// The first entry of the member entries of a kind that can find a member with a name (follow <see cref="DocEntry.NextNamed"/>), -1 if there are none.
            /// </summary>
            /// <param name="kind">The kind of member</param>
            /// <param name="name">The name of the member</param>
            /// <param name="all">True if the entries aren't kept by the name (a method name with a '`', that no compiler writes): every method entry must be tested</param>
            int FirstNamed(DocKind kind, String name, out bool all)
            {
                all = false;
                DocChain chain;
                switch (kind)
                {
                    case DocKind.Field:
                        return FieldNames.TryGetValue(name, out chain) ? chain.First : -1;
                    case DocKind.Property:
                        return PropertyNames.TryGetValue(name, out chain) ? chain.First : -1;
                    case DocKind.Method:
                        if (name.Contains('`'))
                        {
                            all = true;
                            return -1;
                        }
                        return MethodNames.TryGetValue(name, out chain) ? chain.First : -1;
                    case DocKind.Constructor:
                        return FirstConstructor;
                }
                return -1;
            }

            /// <summary>
            /// Get the documentation of exactly a member (the member definition): the first entry of its declaring type that finds the member,
            /// else the first entry of a derived type that does (a member named through a derived type, that inherits it).
            /// </summary>
            /// <returns>True if the member is documented in the file</returns>
            public bool TryGetMember(MemberInfo def, DocKind kind, out DocInfo doc)
            {
                lock (DocAssemblies)
                {
                    if (IsAllResolved())
                        return Members.TryGetValue(def, out doc);
                    doc = null;
                    var dt = def.DeclaringType;
                    if (dt == null)
                        return false;
                    var g = FindGroup(dt);
                    var name = def.Name;
                    var token = def.MetadataToken;
                    for (int i = g == null ? -1 : g.First; i >= 0; i = Entries[i].NextInGroup)
                    {
                        if ((Entries[i].Kind != kind) || !CanBeNamed(in Entries[i], name))
                            continue;
                        if (!Resolve(i))
                            continue;
                        var m = Entries[i].Member;
                        if ((m.MetadataToken == token) && (m.Module == def.Module))
                        {
                            doc = Entries[i].Doc;
                            return true;
                        }
                    }
                    //  Not documented by an entry of its type. An entry of a derived type finds an inherited member too (no compiler writes such entries, but a file can be older than the assembly)
                    if (kind == DocKind.Constructor)
                        return false;
                    var first = FirstNamed(kind, name, out var all);
                    if (all)
                    {
                        var count = Count;
                        for (int i = 0; i < count; ++i)
                        {
                            if ((Entries[i].Kind == DocKind.Method) && CanBeNamed(in Entries[i], name) && IsInherited(i, g, dt, def, token))
                            {
                                doc = Entries[i].Doc;
                                return true;
                            }
                        }
                        return false;
                    }
                    for (int i = first; i >= 0; i = Entries[i].NextNamed)
                    {
                        if (IsInherited(i, g, dt, def, token))
                        {
                            doc = Entries[i].Doc;
                            return true;
                        }
                    }
                    return false;
                }
            }

            /// <summary>
            /// True if an entry of another type than the declaring type of a member finds the member (the type of the entry is derived from the declaring type)
            /// </summary>
            bool IsInherited(int index, DocGroup declaring, Type dt, MemberInfo def, int token)
            {
                var group = Entries[index].Group;
                if (ReferenceEquals(group, declaring))
                    return false;
                var t = GetType(group);
                if ((t == null) || !dt.IsAssignableFrom(t))
                    return false;
                if (!Resolve(index))
                    return false;
                var m = Entries[index].Member;
                return (m.MetadataToken == token) && (m.Module == def.Module);
            }

            /// <summary>
            /// Find documented members with the same signature in related types.
            /// </summary>
            /// <param name="def">The member to find</param>
            /// <param name="kind">The kind of member</param>
            /// <param name="best">The documentation of the closest base type (or interface) member found so far</param>
            /// <param name="bestType">The declaring type of <paramref name="best"/></param>
            /// <param name="other">The documentation of the first member of another related type (ex: a derived type) found so far</param>
            public void FindRelated(MemberInfo def, DocKind kind, ref DocInfo best, ref Type bestType, ref DocInfo other)
            {
                lock (DocAssemblies)
                {
                    var dt = def.DeclaringType;
                    if (dt == null)
                        return;
                    var name = def.Name;
                    if (IsAllResolved())
                    {
                        if (!Named[(int)kind - 1].TryGetValue(name, out var list))
                            return;
                        foreach (var i in list)
                            Check(kind, Entries[i].Member, Entries[i].Doc, def, dt, ref best, ref bestType, ref other);
                        return;
                    }
                    var first = FirstNamed(kind, name, out var all);
                    if (all)
                    {
                        var count = Count;
                        for (int i = 0; i < count; ++i)
                        {
                            if ((Entries[i].Kind == DocKind.Method) && CanBeNamed(in Entries[i], name))
                                CheckEntry(i, kind, def, dt, ref best, ref bestType, ref other);
                        }
                        return;
                    }
                    for (int i = first; i >= 0; i = Entries[i].NextNamed)
                        CheckEntry(i, kind, def, dt, ref best, ref bestType, ref other);
                }
            }

            /// <summary>
            /// True if two types that aren't related have a base class in common (other than the base classes of everything), so that an entry of the first type
            /// can find an inherited member that is a member of a base class of the second type too.
            /// </summary>
            static bool HaveCommonBase(Type t, Type dt)
            {
                if (t.IsInterface || dt.IsInterface)
                    return false;
                for (var b = t.BaseType; b != null; b = b.BaseType)
                {
                    if ((b == typeof(Object)) || (b == typeof(ValueType)) || (b == typeof(Enum)))
                        return false;
                    if (b.IsAssignableFrom(dt))
                        return true;
                }
                return false;
            }

            /// <summary>
            /// Test the member of an entry against a member, if the type of the entry is related to the declaring type of the member (only then the member of the entry is looked up):
            /// a base type, an interface or a derived type, or a class with a common base class (its entry can name an inherited member; constructors aren't inherited).
            /// </summary>
            void CheckEntry(int index, DocKind kind, MemberInfo def, Type dt, ref DocInfo best, ref Type bestType, ref DocInfo other)
            {
                var t = GetType(Entries[index].Group);
                if (t == null)
                    return;
                if (!t.IsAssignableFrom(dt) && !dt.IsAssignableFrom(t) && ((kind == DocKind.Constructor) || !HaveCommonBase(t, dt)))
                    return;
                if (!Resolve(index))
                    return;
                Check(kind, Entries[index].Member, Entries[index].Doc, def, dt, ref best, ref bestType, ref other);
            }

            static void Check(DocKind kind, MemberInfo em, DocInfo doc, MemberInfo def, Type dt, ref DocInfo best, ref Type bestType, ref DocInfo other)
            {
                if (!SameSignature(kind, em, def))
                    return;
                var et = em.DeclaringType;
                if (et.IsAssignableFrom(dt))
                {
                    //  A base type or interface, prefer the closest one
                    if ((bestType == null) || bestType.IsAssignableFrom(et))
                    {
                        best = doc;
                        bestType = et;
                    }
                    return;
                }
                other ??= doc;
            }

            #endregion//Lookups
        }

        static readonly ReflectionCache<Assembly, DocAssembly> DocAssemblies = new(static x => x.IsCollectible);

        const String AttrName = "name";
        const String ElementSummary = "summary";
        const String ElementRemarks = "remarks";
        const String ElementReturns = "returns";
        const String ElementParam = "param";

        const String GenericParameterReplaceFrom = "``";
        const String GenericParameter = "`";

        static String GetParamaterTypeSig(Type t)
        {
            if (t.IsByRef)
            {
                var tt = t.GetElementType();
                if (tt == null)
                    return null;
                return GetParamaterTypeSig(tt) + "@";
            }
            if (t.IsArray)
            {
                var tt = t.GetElementType();
                if (tt == null)
                    return null;
                return GetParamaterTypeSig(tt) + String.Concat('[', new String(',', t.GetArrayRank() - 1), ']');
            }
            if (t.IsGenericParameter)
                return GenericParameter + t.GenericParameterPosition;
            if (t.IsGenericType)
            {
                var dt = t.DeclaringType;
                var r = ((dt != null) && !dt.IsGenericType)
                    ? String.Concat(dt.FullName, ".", t.Name.Split('`')[0])
                    : String.Join('.', t.Namespace, t.Name).Split('`')[0];
                r += '{';
                r += String.Join(',', t.GenericTypeArguments.Select(x => GetParamaterTypeSig(x)));
                r += '}';
                return r;
            }
            return t.FullName;
        }

        static String GetParamaterSig(ParameterInfo p)
        {
            var r = GetParamaterTypeSig(p.ParameterType);
            return r;

        }

        static readonly Type[] EmptyTypes = [];



        /// <summary>
        /// Resolve a type from the dot separated parts of a documentation id (ex: "Ns.Outer.Inner.Leaf"), where any number of the trailing parts can be nested types.
        /// </summary>
        /// <param name="t">The type found, or null.</param>
        /// <param name="typeName">The reflection name of the type found ("Ns.Outer+Inner+Leaf"), or the last name tried.</param>
        /// <param name="names">The dot separated parts.</param>
        /// <param name="count">The number of parts (from the start) that names the type.</param>
        /// <param name="asm">The assembly that defines the type.</param>
        /// <returns>True if the type was found.</returns>
        static bool TryResolveType(out Type t, out String typeName, String[] names, int count, Assembly asm)
        {
            t = null;
            typeName = null;
            if (count <= 0)
                return false;
            //  Fewest nesting levels first: "Ns.Outer.Inner", then "Ns.Outer+Inner", then "Ns+Outer+Inner" ...
            for (int split = count; split > 0; --split)
            {
                typeName = split == count
                    ? String.Join('.', names, 0, count)
                    : String.Concat(String.Join('.', names, 0, split), "+", String.Join('+', names, split, count - split));
                t = asm.GetType(typeName, false);
                if (t != null)
                    return true;
            }
            return false;
        }

        static bool TryFindType(out Type t, out String typeName, String[] names, Assembly asm)
            => TryResolveType(out t, out typeName, names, names.Length - 1, asm);

        /// <summary>
        /// Read the documentation file of an assembly.
        /// </summary>
        /// <param name="doc">The documentation to add to</param>
        /// <param name="docFile">The file</param>
        /// <param name="asm">The assembly</param>
        /// <returns>False if the file isn't well formed xml (nothing that was added can be used)</returns>
        static bool ReadDocFile(DocAssembly doc, String docFile, Assembly asm)
        {
            using (var xml = XmlReader.Create(docFile, XmlReaderDocReader.CreateSettings()))
            {
                var r = new XmlReaderDocReader(xml);
                new DocParser(doc, asm).Read(ref r);
                return !r.Failed;
            }
        }

        /// <summary>
        /// True to first try the fast reader (<see cref="DocXmlScanner"/>), false to always use the xml reader (the result is the same, only used to compare the two)
        /// </summary>
        static bool UseScanner = true;

        /// <summary>
        /// Files larger than this are always read by the xml reader (the fast reader keeps the whole text in memory)
        /// </summary>
        const int MaxScanFileSize = 64 << 20;

        /// <summary>
        /// Read the documentation file of an assembly using the fast reader, that only supports files as the compilers write them.
        /// </summary>
        /// <param name="doc">The documentation to add to</param>
        /// <param name="docFile">The file</param>
        /// <param name="asm">The assembly</param>
        /// <returns>False if the file must be read by the xml reader (nothing that was added can be used)</returns>
        static bool TryScanDocFile(DocAssembly doc, String docFile, Assembly asm)
        {
            Byte[] bytes = null;
            Char[] chars = null;
            //  The text is as large as the file (megabytes): the buffer is kept for the next file, but only until the next garbage collection.
            //  (A rented array would stay in the array pool long after the last file was read: 8 MB for a 2 MB file.)
            try
            {
                int count = 0;
                using (var h = File.OpenHandle(docFile, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan))
                {
                    var length = RandomAccess.GetLength(h);
                    if ((length <= 0) || (length > MaxScanFileSize))
                        return false;
                    var size = (int)length;
                    chars = TakeScanBuffer(size);
                    bytes = ArrayPool<Byte>.Shared.Rent(ScanReadSize);
                    int read = 0;
                    int left = 0;
                    while (read < size)
                    {
                        var n = RandomAccess.Read(h, bytes.AsSpan(left, Math.Min(bytes.Length - left, size - read)), read);
                        if (n <= 0)
                            return false;
                        ReadOnlySpan<Byte> part = bytes.AsSpan(0, left + n);
                        //  The byte order mark
                        if ((read == 0) && part.StartsWith((ReadOnlySpan<Byte>)[0xEF, 0xBB, 0xBF]))
                            part = part.Slice(3);
                        read += n;
                        if (!DocXmlScanner.TryDecode(part, chars.AsSpan(count), read >= size, out left, out var decoded))
                            return false;
                        count += decoded;
                        part.Slice(part.Length - left).CopyTo(bytes);
                    }
                }
                var r = new DocXmlScanner(chars, count);
                if (!r.Prepare())
                    return false;
                new DocParser(doc, asm, r.CountElements(ElementMember)).Read(ref r);
                return !r.Failed;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (bytes != null)
                    ArrayPool<Byte>.Shared.Return(bytes);
                if (chars != null)
                    Volatile.Write(ref ScanChars, new WeakReference<Char[]>(chars));
            }
        }

        /// <summary>
        /// The number of bytes to read and decode at a time
        /// </summary>
        const int ScanReadSize = 64 << 10;

        /// <summary>
        /// The text buffer of the last file that was read by the fast reader (weak: gone after the next garbage collection that collects it), null while it's used
        /// </summary>
        static WeakReference<Char[]> ScanChars;

        /// <summary>
        /// Get a buffer with at least a number of chars: the one that was kept if it's still there and large enough, else a new one (the content is undefined)
        /// </summary>
        static Char[] TakeScanBuffer(int size)
        {
            var w = Interlocked.Exchange(ref ScanChars, null);
            if ((w != null) && w.TryGetTarget(out var buffer) && (buffer.Length >= size))
                return buffer;
            return GC.AllocateUninitializedArray<Char>(size);
        }

        /// <summary>
        /// Loads (once) and reads the documentation file of an assembly (the types and members that it documents are looked up when they are needed, see <see cref="DocAssembly"/>).
        /// Errors are swallowed: a file that can't be read (ex: not well formed xml) gives no documentation.
        /// </summary>
        /// <param name="asm">The assembly.</param>
        /// <returns>The parsed documentation, or null if the assembly has no location or documentation file.</returns>
        static DocAssembly GetAsm(Assembly asm)
        {
            if (asm == null)
                return null;
            if (!DocAssemblies.TryGetValue(asm, out var docAsm))
            {
                lock (DocAssemblies)
                {
                    if (!DocAssemblies.TryGetValue(asm, out docAsm))
                    {
                        try
                        {
                            var loc = asm.Location;
                            if (!String.IsNullOrEmpty(loc))
                            {
                                var docFile = Path.Combine(Path.GetDirectoryName(loc), Path.GetFileNameWithoutExtension(loc) + ".xml");
                                if (File.Exists(docFile))
                                {
                                    var name = asm.FullName;
                                    //  Used if the file can't be read
                                    docAsm = new DocAssembly(name);
                                    var doc = new DocAssembly(name);
                                    if (UseScanner && TryScanDocFile(doc, docFile, asm))
                                    {
                                        docAsm = doc;
                                    }
                                    else
                                    {
                                        //  Not a file that the fast reader supports (or not well formed): the xml reader decides
                                        doc = new DocAssembly(name);
                                        if (ReadDocFile(doc, docFile, asm))
                                            docAsm = doc;
                                    }
                                }
                            }
                        }
                        catch
                        {
                        }
                        if (!DocAssemblies.TryAdd(asm, docAsm))
                            throw new InvalidOperationException("Internal error, the documentation of " + asm.FullName + " was added twice!");
                    }
                }
            }
            return docAsm;
        }



    }
}
