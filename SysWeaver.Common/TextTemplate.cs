using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Buffers;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Web;

namespace SysWeaver
{


    /// <summary>
    /// Creates a text template, that can be used to replace variable (or any string) in a text quickly.
    /// Variables can either be known up front by supplying a set or dictionary, or be defined by a start and end token.
    /// Variable values can be transformed by prepending the variable name with one of the following:
    ///   _ = Make lower case, ex: "hello world!".
    ///   ^ = Make upper case, ex: "HELLO WORLD!".
    ///   ~ = Remove camel case, ex: "MyCoolType" => "My cool type".
    ///   @ = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
    ///   # = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
    ///   % = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
    ///   $ = Make javascript string safe (HttpUtility.JavaScriptStringEncode), ex: "Hello world!".
    ///   £ = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = $(£Var); => var x = "Hello world!".
    ///   ¤ = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = $(¤Var); => var x = "12 &lt; 42".
    ///   * = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
    ///   ! = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
    ///   / = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
    /// Only one of _ , ^ and ~ may be used.
    /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
    /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
    /// Example: _#, ^$
    /// </summary>
    /// <remarks>
    /// The template text is parsed once (in the constructor), <see cref="Get(Func{string, string})"/> then builds the result with a single string allocation.
    /// Instances are immutable and <see cref="Get(Func{string, string})"/> is thread safe (as long as the value provider is).
    /// The value provider is called once per variable name and call (the values are read into a pooled array when the length is computed and written from it), every occurrence of a variable gets the same value.
    /// How unresolved variables (the provider returns null) are rendered depends on the constructor, see each constructor.
    /// Typically used for path templates (<see cref="PathTemplate"/>), environment variables (<see cref="EnvInfo.ResolveText(string, bool, IReadOnlyDictionary{string, string})"/>) and HTML / text templates in the HTTP server.
    /// </remarks>
    public sealed class TextTemplate
    {

        /// <summary>
        /// Create a text template where variables have a start and end token.
        /// Unresolved variables are left as is in the output (ex: "$(Unknown)"), unresolved transformed variables are rendered as the transformed variable name without the tokens.
        /// A begin token without a matching end token is treated as plain text.
        /// </summary>
        /// <param name="text">The original text (may not be null)</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed according to:
        /// $(Var) = Variable, ex: "Hello world!".
        /// $(_Var) = Make lower case, ex: "hello world!".
        /// $(^Var) = Make upper case, ex: "HELLO WORLD!".
        /// $(~Var) = Remove camel case, ex: "MyCoolType" => "My cool type".
        /// $(@Var) = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
        /// $(#Var) = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
        /// $(%Var) = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
        /// $($Var) = Make javascript string safe (HttpUtility.JavaScriptStringEncode ), ex: "Hello world!".
        /// $(£Var) = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = $(£Var); => var x = "Hello world!".
        /// $(¤Var) = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = $(¤Var); => var x = "12 &lt; 42".
        /// $(*Var) = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
        /// $(!Var) = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
        /// $(/Var) = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
        /// Only one of _ , ^ and ~ may be used.
        /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
        /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
        /// Example: $(_#Var)
        /// </param>
        /// <exception cref="NullReferenceException"><paramref name="text"/>, <paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty.</exception>
        public TextTemplate(String text, String varBegin = "$(", String varEnd = ")", bool caseInSensitive = false, bool allowTransforms = true)
            : this(text, varBegin, varEnd, null, null, caseInSensitive, allowTransforms, 0, false)
        {
        }

        /// <summary>
        /// Creates a text template, only the variables accepted by <paramref name="isVariable"/> are replaced, other tokens are kept as is (static text).
        /// Useful when the text can contain the variable syntax for other purposes, ex: javascript template literals "${x}".
        /// </summary>
        /// <param name="text">The original text (may not be null)</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="isVariable">Called with the variable name (without any transform prefix), return true if it's a variable, false to keep the token as static text. Null accepts all names</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <exception cref="NullReferenceException"><paramref name="text"/>, <paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty, or <paramref name="varBegin"/> is empty and <paramref name="isVariable"/> isn't null.</exception>
        public TextTemplate(String text, String varBegin, String varEnd, Func<String, bool> isVariable, bool caseInSensitive = false, bool allowTransforms = true)
            : this(text, varBegin, varEnd, isVariable, null, caseInSensitive, allowTransforms, 0, false)
        {
        }

        /// <summary>
        /// Throws if a text can't be searched for variables with these tokens (the search would never end): both tokens are empty,
        /// or the begin token is empty and a function selects the variables (a name that it doesn't accept is skipped by continuing after the begin token).
        /// Tokens that are equal (ex: "%" and "%") are fine, and so is one empty token without a function.
        /// </summary>
        /// <param name="beginLen">The length of the begin token</param>
        /// <param name="endLen">The length of the end token</param>
        /// <param name="haveIsVariable">True if a function selects the variables</param>
        /// <exception cref="ArgumentException">The tokens can't be used</exception>
        static void ValidateTokens(int beginLen, int endLen, bool haveIsVariable)
        {
            if (beginLen != 0)
                return;
            if (endLen == 0)
                throw new ArgumentException("The tokens that a variable begins and ends with may not both be empty!", "varBegin");
            if (haveIsVariable)
                throw new ArgumentException("The token that a variable begins with may not be empty when a function selects the variables!", "varBegin");
        }

        /// <summary>
        /// Creates a token template, see <see cref="TextTemplate(string, string, string, Func{string, bool}, bool, bool)"/>.
        /// </summary>
        /// <param name="text">The original text (may not be null)</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="isVariable">Accepts the names that are variables, null accepts all</param>
        /// <param name="isVariableSpan">The same as <paramref name="isVariable"/>, for a name that isn't a string (no string is created for a name that it doesn't accept). Only one of them may be used</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed</param>
        /// <param name="search">The position to start searching for tokens at: 0, or the position of the first variable when the caller has found it (everything before it is static text)</param>
        /// <param name="firstIsVariable">True if the first token (at <paramref name="search"/>) is already accepted by the function (it's not asked again)</param>
        TextTemplate(String text, String varBegin, String varEnd, Func<String, bool> isVariable, Func<ReadOnlySpan<Char>, bool> isVariableSpan, bool caseInSensitive, bool allowTransforms, int search, bool firstIsVariable)
        {
            var beginLen = varBegin.Length;
            var endLen = varEnd.Length;
            int start = 0;
            int len = text.Length;
            ValidateTokens(beginLen, endLen, (isVariable != null) || (isVariableSpan != null));
            var b = new Builder(caseInSensitive);
            var fmt = TransformsLookup;
            while (search < len)
            {
                var f = text.IndexOf(varBegin, search, StringComparison.Ordinal);
                if (f < 0)
                    break;
                var e = text.IndexOf(varEnd, f + beginLen, StringComparison.Ordinal);
                if (e < 0)
                    break;
                var keySpan = text.AsSpan(f + beginLen, e - f - beginLen);
                Func<String, String> format = null;
                //  The length of the transform prefix
                int prefix = 0;
                if (allowTransforms)
                {
                    //  Look up the transform prefixes without allocating them
                    var kl = keySpan.Length;
                    if (kl > 1)
                    {
                        if (fmt.TryGetValue(keySpan.Slice(0, 2), out format))
                        {
                            prefix = 2;
                        }
                        else
                        {
                            if (fmt.TryGetValue(keySpan.Slice(0, 1), out format))
                                prefix = 1;
                        }
                    }else
                    {
                        if (kl > 0)
                        {
                            if (fmt.TryGetValue(keySpan.Slice(0, 1), out format))
                                prefix = 1;
                        }
                    }
                }
                //  Not a variable, asked before any string is created (continue searching after the begin token)
                if ((isVariableSpan != null) && !firstIsVariable && !isVariableSpan(keySpan.Slice(prefix)))
                {
                    search = f + beginLen;
                    continue;
                }
                //  The strings of an earlier occurrence are reused when they are the same (char by char)
                var vi = b.Find(keySpan, out var sameKey);
                var key = sameKey ? b.Vars[vi].Key : new String(keySpan);
                String name = key;
                if (prefix != 0)
                {
                    var nameSpan = keySpan.Slice(prefix);
                    var prev = vi >= 0 ? b.GetTransformName(vi) : null;
                    name = ((prev != null) && nameSpan.SequenceEqual(prev)) ? prev : new String(nameSpan);
                }
                //  Not a variable, keep the token as static text (continue searching after the begin token)
                if ((isVariable != null) && !firstIsVariable && !isVariable(name))
                {
                    search = f + beginLen;
                    continue;
                }
                firstIsVariable = false;
                b.AddStatic(start, f - start);
                start = e + endLen;
                search = start;
                var tokenLen = start - f;
                if (vi < 0)
                    vi = b.Add(key);
                //  The name and transform of the last occurrence is used
                if (format != null)
                    b.SetTransform(vi, key, name, format);
                ref var v = ref b.Vars[vi];
                ++v.Count;
                v.IsTransformed = format != null;
                v.TokenLen += tokenLen;
                b.AddVar(vi, f, tokenLen);
            }
            b.AddStatic(start, len - start);
            KeepUnresolved = true;
            Template = text;
            StaticLen = b.StaticLen;
            b.Finish(true, null, out VarNames, out Blocks, out Lookups, out Slots);
        }


        /// <summary>
        /// Create a text template where the specified strings can be replaced (any occurrence of the strings in the text, no begin / end tokens).
        /// Unresolved variables are left as is in the output.
        /// When transforms are allowed, a transform prefix is inserted before the first letter or digit of each string, ex: "${Name}" can be used as "${_Name}".
        /// </summary>
        /// <param name="text">The original text</param>
        /// <param name="replace">A set of strings that can be replaced</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed according to:
        /// [Var] = Variable, ex: "Hello world!".
        /// [_Var] = Make lower case, ex: "hello world!".
        /// [^Var] = Make upper case, ex: "HELLO WORLD!".
        /// [~Var] = Remove camel case, ex: "MyCoolType" => "My cool type".
        /// [@Var] = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
        /// [#Var] = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
        /// [%Var] = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
        /// [$Var] = Make javascript string safe (HttpUtility.JavaScriptStringEncode ), ex: "Hello world!".
        /// [£Var] = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = [£Var]; => var x = "Hello world!".
        /// [¤Var] = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = [¤Var]; => var x = "12 &lt; 42".
        /// [*Var] = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
        /// [!Var] = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
        /// [/Var] = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
        /// Only one of _ , ^ and ~ may be used.
        /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
        /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
        /// Example: [_#Var]
        /// </param>
        public TextTemplate(String text, IReadOnlySet<String> replace, bool caseInSensitive = false, bool allowTransforms = true)
        {
            var tree = new KeyMatcher(replace, caseInSensitive);
            try
            {
                var transforms = AddTransforms(ref tree, replace, caseInSensitive, allowTransforms, text);
                var haveTransforms = (transforms != null) && (transforms.Count > 0);
                int start = 0;
                int len = text.Length;
                var b = new Builder(caseInSensitive);
                while (start < len)
                {
                    var f = tree.IndexOfAny(out var keyN, text, start);
                    if (f < 0)
                        break;
                    var key = keyN ?? throw new NullReferenceException();
                    b.AddStatic(start, f - start);
                    start = f + key.Length;
                    var vi = b.FindOrAdd(key);
                    Tuple<String, Func<String, String>> transform = null;
                    //  The name and transform of the last occurrence is used
                    if (haveTransforms && transforms.TryGetValue(key, out transform))
                        b.SetTransform(vi, key, transform.Item1, transform.Item2);
                    ref var v = ref b.Vars[vi];
                    ++v.Count;
                    v.IsTransformed = transform != null;
                    v.TokenLen += key.Length;
                    b.AddVar(vi, f, key.Length);
                }
                b.AddStatic(start, len - start);
                KeepUnresolved = true;
                Template = text;
                StaticLen = b.StaticLen;
                b.Finish(true, null, out VarNames, out Blocks, out Lookups, out Slots);
            }
            finally
            {
                tree.Dispose();
            }
        }

        /// <summary>
        /// Create a text template where the specified strings (the keys of the dictionary) can be replaced (any occurrence of the strings in the text, no begin / end tokens).
        /// Unresolved variables (including transformed ones) are rendered using the default value from the dictionary (a null default is rendered as an empty string).
        /// When transforms are allowed, a transform prefix is inserted before the first letter or digit of each string, ex: "[Name]" can be used as "[_Name]".
        /// </summary>
        /// <param name="text">The original text</param>
        /// <param name="varsWithDefaults">A dictionary whose keys are the strings that can be replaced, and whose values are the default values to use if a variable is unresolved</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed according to:
        /// [Var] = Variable, ex: "Hello world!".
        /// [_Var] = Make lower case, ex: "hello world!".
        /// [^Var] = Make upper case, ex: "HELLO WORLD!".
        /// [~Var] = Remove camel case, ex: "MyCoolType" => "My cool type".
        /// [@Var] = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
        /// [#Var] = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
        /// [%Var] = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
        /// [$Var] = Make javascript string safe (HttpUtility.JavaScriptStringEncode ), ex: "Hello world!".
        /// [£Var] = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = [£Var]; => var x = "Hello world!".
        /// [¤Var] = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = [¤Var]; => var x = "12 &lt; 42".
        /// [*Var] = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
        /// [!Var] = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
        /// [/Var] = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
        /// Only one of _ , ^ and ~ may be used.
        /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
        /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
        /// Example: [_#Var]
        /// </param>
        public TextTemplate(String text, IReadOnlyDictionary<String, String> varsWithDefaults, bool caseInSensitive = false, bool allowTransforms = true)
        {
            var tree = new KeyMatcher(varsWithDefaults.Keys, caseInSensitive);
            try
            {
                var transforms = AddTransforms(ref tree, varsWithDefaults.Keys, caseInSensitive, allowTransforms, text);
                var haveTransforms = (transforms != null) && (transforms.Count > 0);
                //  The default values of the (untransformed) variables used by transformed variables, created when the first one is found
                Dictionary<String, String> transformDefaults = null;
                int start = 0;
                int len = text.Length;
                var b = new Builder(caseInSensitive);
                while (start < len)
                {
                    var f = tree.IndexOfAny(out var key, text, start);
                    if ((f < 0) || (key == null))
                        break;
                    b.AddStatic(start, f - start);
                    start = f + key.Length;
                    var vi = b.FindOrAdd(key);
                    String defValue;
                    Tuple<String, Func<String, String>> transform = null;
                    if (haveTransforms && transforms.TryGetValue(key, out transform))
                    {
                        //  The name and transform of the last occurrence is used
                        b.SetTransform(vi, key, transform.Item1, transform.Item2);
                        varsWithDefaults.TryGetValue(transform.Item1, out defValue);
                        transformDefaults ??= new Dictionary<String, String>(caseInSensitive ? StringComparer.InvariantCultureIgnoreCase : StringComparer.Ordinal);
                        transformDefaults[transform.Item1] = defValue;
                    }
                    else
                    {
                        varsWithDefaults.TryGetValue(key, out defValue);
                    }
                    ref var v = ref b.Vars[vi];
                    ++v.Count;
                    v.Default = defValue;
                    v.IsTransformed = transform != null;
                    b.AddVar(vi, f, key.Length);
                }
                b.AddStatic(start, len - start);
                Template = text;
                StaticLen = b.StaticLen;
                b.Finish(false, transformDefaults, out VarNames, out Blocks, out Lookups, out Slots);
            }
            finally
            {
                tree.Dispose();
            }
        }

        #region TryGet

        /// <summary>
        /// Create a text template where variables have a start and end token, only if the text contains any variable.
        /// The template is the same as <see cref="TextTemplate(string, string, string, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has no variable (no begin token that is followed by an end token).
        /// When it has, the text is copied to a string once (use the overload that takes a string if the text already is one).
        /// </remarks>
        /// <param name="text">The original text</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty.</exception>
        public static TextTemplate TryGet(ReadOnlySpan<Char> text, String varBegin = "$(", String varEnd = ")", bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, null, varBegin, varEnd, null, null, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where variables have a start and end token, only if the text contains any variable.
        /// The template is the same as <see cref="TextTemplate(string, string, string, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>Nothing is allocated when the text has no variable (no begin token that is followed by an end token). When it has, the text is used as is (not copied).</remarks>
        /// <param name="text">The original text, null gives null</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty.</exception>
        public static TextTemplate TryGet(String text, String varBegin = "$(", String varEnd = ")", bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, text, varBegin, varEnd, null, null, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where only the variables accepted by <paramref name="isVariable"/> are replaced, only if the text contains any such variable.
        /// The template is the same as <see cref="TextTemplate(string, string, string, Func{string, bool}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has no token (no begin token that is followed by an end token).
        /// The names of the tokens up to the first accepted one are created as strings to ask <paramref name="isVariable"/> (one string per name; it's asked once per token, in text order, as the constructor does).
        /// When the text has a variable, the text is copied to a string once (use the overload that takes a string if the text already is one).
        /// </remarks>
        /// <param name="text">The original text</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="isVariable">Called with the variable name (without any transform prefix), return true if it's a variable, false to keep the token as static text. Null accepts all names</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty, or <paramref name="varBegin"/> is empty and <paramref name="isVariable"/> isn't null.</exception>
        public static TextTemplate TryGet(ReadOnlySpan<Char> text, String varBegin, String varEnd, Func<String, bool> isVariable, bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, null, varBegin, varEnd, isVariable, null, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where only the variables accepted by <paramref name="isVariable"/> are replaced, only if the text contains any such variable.
        /// The template is the same as <see cref="TextTemplate(string, string, string, Func{string, bool}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has no token (no begin token that is followed by an end token).
        /// The names of the tokens up to the first accepted one are created as strings to ask <paramref name="isVariable"/> (one string per name; it's asked once per token, in text order, as the constructor does).
        /// When the text has a variable, the text is used as is (not copied).
        /// </remarks>
        /// <param name="text">The original text, null gives null</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="isVariable">Called with the variable name (without any transform prefix), return true if it's a variable, false to keep the token as static text. Null accepts all names</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty, or <paramref name="varBegin"/> is empty and <paramref name="isVariable"/> isn't null.</exception>
        public static TextTemplate TryGet(String text, String varBegin, String varEnd, Func<String, bool> isVariable, bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, text, varBegin, varEnd, isVariable, null, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where only the variables accepted by <paramref name="isVariable"/> are replaced, only if the text contains any such variable.
        /// The same as <see cref="TryGet(ReadOnlySpan{char}, string, string, Func{string, bool}, bool, bool)"/>, but the function gets the name as chars:
        /// no string is created to ask it, so nothing is allocated when the text has no variable that it accepts.
        /// </summary>
        /// <remarks>
        /// The function is asked once per token, in text order (the tokens after the first accepted one are asked when the template is created).
        /// When the text has a variable, the text is copied to a string once (use the overload that takes a string if the text already is one).
        /// The function comes before the tokens (the function that gets a string comes after them): in the same place the compiler can't tell the two apart for a method or a lambda.
        /// Compare the chars with <see cref="System.MemoryExtensions.SequenceEqual{T}(ReadOnlySpan{T}, ReadOnlySpan{T})"/>
        /// (or look them up with the alternate lookup of a set), not with "==" (that compares where the chars are, not what they are).
        /// </remarks>
        /// <param name="text">The original text</param>
        /// <param name="isVariable">Called with the variable name (without any transform prefix), return true if it's a variable, false to keep the token as static text. Null accepts all names.
        /// The chars are only valid during the call</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty, or <paramref name="varBegin"/> is empty and <paramref name="isVariable"/> isn't null.</exception>
        public static TextTemplate TryGet(ReadOnlySpan<Char> text, Func<ReadOnlySpan<Char>, bool> isVariable, String varBegin = "$(", String varEnd = ")", bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, null, varBegin, varEnd, null, isVariable, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where only the variables accepted by <paramref name="isVariable"/> are replaced, only if the text contains any such variable.
        /// The same as <see cref="TryGet(string, string, string, Func{string, bool}, bool, bool)"/>, but the function gets the name as chars:
        /// no string is created to ask it, so nothing is allocated when the text has no variable that it accepts.
        /// </summary>
        /// <remarks>
        /// The function is asked once per token, in text order (the tokens after the first accepted one are asked when the template is created).
        /// When the text has a variable, the text is used as is (not copied).
        /// The function comes before the tokens (the function that gets a string comes after them): in the same place the compiler can't tell the two apart for a method or a lambda.
        /// Compare the chars with <see cref="System.MemoryExtensions.SequenceEqual{T}(ReadOnlySpan{T}, ReadOnlySpan{T})"/>
        /// (or look them up with the alternate lookup of a set), not with "==" (that compares where the chars are, not what they are).
        /// </remarks>
        /// <param name="text">The original text, null gives null</param>
        /// <param name="isVariable">Called with the variable name (without any transform prefix), return true if it's a variable, false to keep the token as static text. Null accepts all names.
        /// The chars are only valid during the call</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, string, string, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        /// <exception cref="NullReferenceException"><paramref name="varBegin"/> or <paramref name="varEnd"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="varBegin"/> and <paramref name="varEnd"/> are both empty, or <paramref name="varBegin"/> is empty and <paramref name="isVariable"/> isn't null.</exception>
        public static TextTemplate TryGet(String text, Func<ReadOnlySpan<Char>, bool> isVariable, String varBegin = "$(", String varEnd = ")", bool caseInSensitive = false, bool allowTransforms = true)
            => TryGetTokens(text, text, varBegin, varEnd, null, isVariable, caseInSensitive, allowTransforms);

        /// <summary>
        /// Create a text template where the specified strings can be replaced, only if the text contains any of them.
        /// The template is the same as <see cref="TextTemplate(string, IReadOnlySet{string}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has none of the strings (and, when transforms are allowed, none of their transformed variants)
        /// and the set is a <see cref="HashSet{T}"/> or a <see cref="FrozenSet{T}"/> (other sets allocate their enumerator).
        /// When the text has a variable, the text is copied to a string once (use the overload that takes a string if the text already is one).
        /// An empty string in the set always throws, the other errors of the constructor (the same string twice when the case is ignored, clashing transformed variants)
        /// are only thrown when the text has a variable.
        /// </remarks>
        /// <param name="text">The original text</param>
        /// <param name="replace">A set of strings that can be replaced</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, IReadOnlySet{string}, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        public static TextTemplate TryGet(ReadOnlySpan<Char> text, IReadOnlySet<String> replace, bool caseInSensitive = false, bool allowTransforms = true)
            => ContainsAny(text, replace, caseInSensitive, allowTransforms) ? new TextTemplate(new String(text), replace, caseInSensitive, allowTransforms) : null;

        /// <summary>
        /// Create a text template where the specified strings can be replaced, only if the text contains any of them.
        /// The template is the same as <see cref="TextTemplate(string, IReadOnlySet{string}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has none of the strings (and, when transforms are allowed, none of their transformed variants)
        /// and the set is a <see cref="HashSet{T}"/> or a <see cref="FrozenSet{T}"/> (other sets allocate their enumerator).
        /// When the text has a variable, the text is used as is (not copied).
        /// An empty string in the set always throws, the other errors of the constructor (the same string twice when the case is ignored, clashing transformed variants)
        /// are only thrown when the text has a variable.
        /// </remarks>
        /// <param name="text">The original text, null gives null</param>
        /// <param name="replace">A set of strings that can be replaced</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, IReadOnlySet{string}, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        public static TextTemplate TryGet(String text, IReadOnlySet<String> replace, bool caseInSensitive = false, bool allowTransforms = true)
            => ContainsAny(text, replace, caseInSensitive, allowTransforms) ? new TextTemplate(text, replace, caseInSensitive, allowTransforms) : null;

        /// <summary>
        /// Create a text template where the specified strings (the keys of the dictionary) can be replaced, only if the text contains any of them.
        /// The template is the same as <see cref="TextTemplate(string, IReadOnlyDictionary{string, string}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has none of the strings (and, when transforms are allowed, none of their transformed variants)
        /// and the dictionary is a <see cref="Dictionary{TKey, TValue}"/> or a <see cref="FrozenDictionary{TKey, TValue}"/> (other dictionaries allocate their enumerator).
        /// When the text has a variable, the text is copied to a string once (use the overload that takes a string if the text already is one).
        /// An empty key always throws, the other errors of the constructor (the same key twice when the case is ignored, clashing transformed variants)
        /// are only thrown when the text has a variable.
        /// </remarks>
        /// <param name="text">The original text</param>
        /// <param name="varsWithDefaults">A dictionary whose keys are the strings that can be replaced, and whose values are the default values to use if a variable is unresolved</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, IReadOnlyDictionary{string, string}, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        public static TextTemplate TryGet(ReadOnlySpan<Char> text, IReadOnlyDictionary<String, String> varsWithDefaults, bool caseInSensitive = false, bool allowTransforms = true)
            => ContainsAny(text, varsWithDefaults, caseInSensitive, allowTransforms) ? new TextTemplate(new String(text), varsWithDefaults, caseInSensitive, allowTransforms) : null;

        /// <summary>
        /// Create a text template where the specified strings (the keys of the dictionary) can be replaced, only if the text contains any of them.
        /// The template is the same as <see cref="TextTemplate(string, IReadOnlyDictionary{string, string}, bool, bool)"/> creates.
        /// </summary>
        /// <remarks>
        /// Nothing is allocated when the text has none of the strings (and, when transforms are allowed, none of their transformed variants)
        /// and the dictionary is a <see cref="Dictionary{TKey, TValue}"/> or a <see cref="FrozenDictionary{TKey, TValue}"/> (other dictionaries allocate their enumerator).
        /// When the text has a variable, the text is used as is (not copied).
        /// An empty key always throws, the other errors of the constructor (the same key twice when the case is ignored, clashing transformed variants)
        /// are only thrown when the text has a variable.
        /// </remarks>
        /// <param name="text">The original text, null gives null</param>
        /// <param name="varsWithDefaults">A dictionary whose keys are the strings that can be replaced, and whose values are the default values to use if a variable is unresolved</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed, see <see cref="TextTemplate(string, IReadOnlyDictionary{string, string}, bool, bool)"/></param>
        /// <returns>The template, null if the text doesn't contain any variable</returns>
        public static TextTemplate TryGet(String text, IReadOnlyDictionary<String, String> varsWithDefaults, bool caseInSensitive = false, bool allowTransforms = true)
            => ContainsAny(text, varsWithDefaults, caseInSensitive, allowTransforms) ? new TextTemplate(text, varsWithDefaults, caseInSensitive, allowTransforms) : null;

        /// <summary>
        /// Find the first variable of a token template (the same search as the constructor does) and create the template from there, null if there is none
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="str">The text as a string, null to create it when a variable is found</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="isVariable">Accepts the names that are variables, null accepts all</param>
        /// <param name="isVariableSpan">The same as <paramref name="isVariable"/>, asked without creating a string. Only one of them may be used</param>
        /// <param name="caseInSensitive">If true, the variable is case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed</param>
        static TextTemplate TryGetTokens(ReadOnlySpan<Char> text, String str, String varBegin, String varEnd, Func<String, bool> isVariable, Func<ReadOnlySpan<Char>, bool> isVariableSpan, bool caseInSensitive, bool allowTransforms)
        {
            if ((varBegin == null) || (varEnd == null))
                throw new NullReferenceException();
            var begin = varBegin.AsSpan();
            var end = varEnd.AsSpan();
            var beginLen = begin.Length;
            ValidateTokens(beginLen, end.Length, (isVariable != null) || (isVariableSpan != null));
            int len = text.Length;
            int search = 0;
            //  The names asked for so far: tokens that aren't variables often have the same few names, a string is only created once per name
            Inline8<String> names = default;
            int nameCount = 0;
            int nameNext = 0;
            while (search < len)
            {
                var f = text.Slice(search).IndexOf(begin);
                if (f < 0)
                    break;
                f += search;
                var keyAt = f + beginLen;
                var keyLen = text.Slice(keyAt).IndexOf(end);
                if (keyLen < 0)
                    break;
                if (isVariableSpan != null)
                {
                    var name = text.Slice(keyAt, keyLen);
                    if (allowTransforms)
                        name = name.Slice(TransformPrefixLength(name));
                    if (!isVariableSpan(name))
                    {
                        //  Not a variable (continue searching after the begin token)
                        search = keyAt;
                        continue;
                    }
                }
                else if (isVariable != null)
                {
                    var name = text.Slice(keyAt, keyLen);
                    if (allowTransforms)
                        name = name.Slice(TransformPrefixLength(name));
                    String asked = null;
                    for (int i = 0; i < nameCount; ++i)
                    {
                        var known = names[i];
                        if (name.SequenceEqual(known))
                        {
                            asked = known;
                            break;
                        }
                    }
                    if (asked == null)
                    {
                        asked = new String(name);
                        //  More names than there is room for: the oldest one is replaced
                        names[nameNext] = asked;
                        nameNext = (nameNext + 1) & (SmallValueKeys<int>.MaxCount - 1);
                        if (nameCount < SmallValueKeys<int>.MaxCount)
                            ++nameCount;
                    }
                    if (!isVariable(asked))
                    {
                        //  Not a variable (continue searching after the begin token)
                        search = keyAt;
                        continue;
                    }
                }
                return new TextTemplate(str ?? new String(text), varBegin, varEnd, isVariable, isVariableSpan, caseInSensitive, allowTransforms, f, true);
            }
            return null;
        }

        /// <summary>
        /// The length of the transform prefix of a token (the text between the begin and end tokens): the longest prefix that is a transform, as the token constructor finds it
        /// </summary>
        static int TransformPrefixLength(ReadOnlySpan<Char> key)
        {
            var fmt = TransformsLookup;
            var kl = key.Length;
            if (kl > 1)
            {
                if (fmt.ContainsKey(key.Slice(0, 2)))
                    return 2;
                return fmt.ContainsKey(key.Slice(0, 1)) ? 1 : 0;
            }
            if (kl > 0)
                return fmt.ContainsKey(key.Slice(0, 1)) ? 1 : 0;
            return 0;
        }

        /// <summary>
        /// True if the text contains any of the strings of a set (or, if transforms are allowed, any of their transformed variants): the texts that a set template has variables for
        /// </summary>
        static bool ContainsAny(ReadOnlySpan<Char> text, IReadOnlySet<String> replace, bool caseInSensitive, bool allowTransforms)
        {
            var count = replace.Count;
            if (count <= 0)
                return false;
            if (replace is FrozenSet<String> frozen)
                return ContainsAny(text, frozen.Items.AsSpan(), caseInSensitive, allowTransforms);
            //  A few strings are copied to the stack, more to a rented array
            Inline8<String> few = default;
            Span<String> keys = few;
            String[] rented = null;
            if (count > SmallValueKeys<int>.MaxCount)
            {
                rented = ArrayPool<String>.Shared.Rent(count);
                keys = rented;
            }
            int n = 0;
            try
            {
                if (replace is HashSet<String> set)
                {
                    foreach (var x in set)
                    {
                        if (n >= keys.Length)
                            break;
                        keys[n++] = x;
                    }
                }
                else
                {
                    foreach (var x in replace)
                    {
                        if (n >= keys.Length)
                            break;
                        keys[n++] = x;
                    }
                }
                return ContainsAny(text, keys.Slice(0, n), caseInSensitive, allowTransforms);
            }
            finally
            {
                if (rented != null)
                {
                    Array.Clear(rented, 0, n);
                    ArrayPool<String>.Shared.Return(rented);
                }
            }
        }

        /// <summary>
        /// True if the text contains any of the keys of a dictionary (or, if transforms are allowed, any of their transformed variants): the texts that a dictionary template has variables for
        /// </summary>
        static bool ContainsAny(ReadOnlySpan<Char> text, IReadOnlyDictionary<String, String> varsWithDefaults, bool caseInSensitive, bool allowTransforms)
        {
            var count = varsWithDefaults.Count;
            if (count <= 0)
                return false;
            if (varsWithDefaults is FrozenDictionary<String, String> frozen)
                return ContainsAny(text, frozen.Keys.AsSpan(), caseInSensitive, allowTransforms);
            //  A few strings are copied to the stack, more to a rented array
            Inline8<String> few = default;
            Span<String> keys = few;
            String[] rented = null;
            if (count > SmallValueKeys<int>.MaxCount)
            {
                rented = ArrayPool<String>.Shared.Rent(count);
                keys = rented;
            }
            int n = 0;
            try
            {
                if (varsWithDefaults is Dictionary<String, String> dictionary)
                {
                    foreach (var x in dictionary)
                    {
                        if (n >= keys.Length)
                            break;
                        keys[n++] = x.Key;
                    }
                }
                else
                {
                    foreach (var x in varsWithDefaults.Keys)
                    {
                        if (n >= keys.Length)
                            break;
                        keys[n++] = x;
                    }
                }
                return ContainsAny(text, keys.Slice(0, n), caseInSensitive, allowTransforms);
            }
            finally
            {
                if (rented != null)
                {
                    Array.Clear(rented, 0, n);
                    ArrayPool<String>.Shared.Return(rented);
                }
            }
        }

        /// <summary>
        /// Up to this many case sensitive strings are searched for one by one (a vectorized search per string) when they have no common chars to look for,
        /// more strings (and case insensitive strings) are then found by testing every char of the text
        /// </summary>
        const int MaxSearchPerKey = 32;

        /// <summary>
        /// Up to this many different chars are searched for with one vectorized search
        /// </summary>
        const int MaxAnchors = 5;

        /// <summary>
        /// The position of the transform prefix in a string of a set / dictionary template (the first letter or digit), -1 if the string has no transformed variants
        /// </summary>
        static int TransformPosition(String key)
        {
            for (int i = 0; i < key.Length; ++i)
            {
                if (Char.IsLetterOrDigit(key[i]))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// Facts about the upper casing that the case insensitive string trees compare with (<see cref="CharExt.FastToUpper"/>)
        /// </summary>
        static class TreeCase
        {
            /// <summary>
            /// A bit per char below 128: set if the char is unchanged by the upper casing and no other char is upper cased to it (it only matches itself)
            /// </summary>
            static readonly ulong Alone0, Alone1;

            static TreeCase()
            {
                ulong a0 = ~0UL, a1 = ~0UL;
                for (int i = 0; i <= Char.MaxValue; ++i)
                {
                    var c = (Char)i;
                    var u = c.FastToUpper();
                    if (u == c)
                        continue;
                    if (c < 64)
                        a0 &= ~(1UL << c);
                    else if (c < 128)
                        a1 &= ~(1UL << (c - 64));
                    if (u < 64)
                        a0 &= ~(1UL << u);
                    else if (u < 128)
                        a1 &= ~(1UL << (u - 64));
                }
                Alone0 = a0;
                Alone1 = a1;
            }

            /// <summary>
            /// True if a char only matches itself when the case is ignored
            /// </summary>
            public static bool IsAlone(Char c) => (c < 128) && (((c < 64 ? Alone0 >> c : Alone1 >> (c - 64)) & 1) != 0);
        }

        /// <summary>
        /// Get the chars that every string ends with (or that the part after the transform position starts with), if they are few and seldom found in a text:
        /// chars below 128 that aren't letters, digits, spaces or control chars (the delimiters of a variable, ex: "]"), that only match themselves.
        /// </summary>
        /// <param name="anchors">Receives the chars</param>
        /// <param name="keys">The strings</param>
        /// <param name="caseInSensitive">True to compare as a case insensitive string tree</param>
        /// <param name="allowTransforms">True if the strings have transformed variants</param>
        /// <param name="last">True to get the last chars, false to get the first chars</param>
        /// <returns>The number of chars, 0 if there are too many or some string has another kind of char</returns>
        static int GetAnchors(Span<Char> anchors, ReadOnlySpan<String> keys, bool caseInSensitive, bool allowTransforms, bool last)
        {
            int n = 0;
            foreach (var key in keys)
            {
                Char c;
                if (last)
                {
                    c = key[key.Length - 1];
                }
                else
                {
                    var at = allowTransforms ? TransformPosition(key) : -1;
                    //  A letter or digit
                    if (at >= 0)
                        return 0;
                    c = key[0];
                }
                if ((c <= ' ') || (c >= 127) || Char.IsAsciiLetterOrDigit(c))
                    return 0;
                if (caseInSensitive && !TreeCase.IsAlone(c))
                    return 0;
                if (anchors.Slice(0, n).Contains(c))
                    continue;
                if (n >= anchors.Length)
                    return 0;
                anchors[n++] = c;
            }
            return n;
        }

        /// <summary>
        /// True if the text contains any of the strings or, if transforms are allowed, any of their transformed variants (a transform prefix inserted before the first letter or digit).
        /// Compared as the string trees of the set / dictionary constructors compare: case insensitive = every char upper cased (<see cref="CharExt.FastToUpper"/>).
        /// Nothing is allocated.
        /// </summary>
        /// <remarks>
        /// Every string is found by its part after the transform position (the same in the string and in all of its variants), then what is before that part is tested.
        /// </remarks>
        /// <exception cref="ArgumentException">A string is empty</exception>
        static bool ContainsAny(ReadOnlySpan<Char> text, ReadOnlySpan<String> keys, bool caseInSensitive, bool allowTransforms)
        {
            foreach (var key in keys)
                StringTree.ValidateAdd(key);
            if (text.Length <= 0)
                return false;
            //  One string, or a few strings and a short text: a search per string costs the least
            if (!caseInSensitive && ((keys.Length == 1) || ((keys.Length <= 4) && (text.Length <= 256))))
                return ContainsAnyPerKey(text, keys, allowTransforms);
            //  The usual strings end (or start) with a delimiter: only the positions of the delimiters are tested
            Span<Char> anchors = stackalloc Char[MaxAnchors];
            var n = GetAnchors(anchors, keys, caseInSensitive, allowTransforms, true);
            if (n > 0)
                return ContainsAnyAt(text, keys, anchors.Slice(0, n), caseInSensitive, allowTransforms, true);
            n = GetAnchors(anchors, keys, caseInSensitive, allowTransforms, false);
            if (n > 0)
                return ContainsAnyAt(text, keys, anchors.Slice(0, n), caseInSensitive, allowTransforms, false);
            if (!caseInSensitive && (keys.Length <= MaxSearchPerKey))
                return ContainsAnyPerKey(text, keys, allowTransforms);
            return ContainsAnyOnePass(text, keys, caseInSensitive, allowTransforms);
        }

        /// <summary>
        /// <see cref="ContainsAny(ReadOnlySpan{char}, ReadOnlySpan{string}, bool, bool)"/> for case sensitive strings: a vectorized search per string
        /// </summary>
        static bool ContainsAnyPerKey(ReadOnlySpan<Char> text, ReadOnlySpan<String> keys, bool allowTransforms)
        {
            foreach (var key in keys)
            {
                var at = allowTransforms ? TransformPosition(key) : 0;
                if (at <= 0)
                {
                    //  No variants, or nothing before the transform position (the string itself is found before any of its variants)
                    if (text.IndexOf(key.AsSpan()) >= 0)
                        return true;
                    continue;
                }
                var after = key.AsSpan(at);
                var before = key.AsSpan(0, at);
                int from = 0;
                for (; ; )
                {
                    var h = text.Slice(from).IndexOf(after);
                    if (h < 0)
                        break;
                    from += h;
                    if (IsAfterStart(text, from, before, false))
                        return true;
                    ++from;
                }
            }
            return false;
        }

        /// <summary>
        /// <see cref="ContainsAny(ReadOnlySpan{char}, ReadOnlySpan{string}, bool, bool)"/> for strings that end (or start) with a few chars that only match themselves:
        /// a vectorized search for those chars, the strings are tested at each position found.
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="keys">The strings</param>
        /// <param name="anchors">The chars, see <see cref="GetAnchors"/></param>
        /// <param name="caseInSensitive">True to compare as a case insensitive string tree</param>
        /// <param name="allowTransforms">True if the strings have transformed variants</param>
        /// <param name="last">True if the chars are the last chars of the strings, false if they are the first chars (then no string has variants)</param>
        static bool ContainsAnyAt(ReadOnlySpan<Char> text, ReadOnlySpan<String> keys, ReadOnlySpan<Char> anchors, bool caseInSensitive, bool allowTransforms, bool last)
        {
            var len = text.Length;
            int from = 0;
            while (from < len)
            {
                var h = text.Slice(from).IndexOfAny(anchors);
                if (h < 0)
                    return false;
                var p = from + h;
                from = p + 1;
                var c = text[p];
                foreach (var key in keys)
                {
                    var kl = key.Length;
                    if (!last)
                    {
                        if ((key[0] != c) || (kl > (len - p)))
                            continue;
                        if (TreeEquals(text.Slice(p, kl), key, caseInSensitive))
                            return true;
                        continue;
                    }
                    if (key[kl - 1] != c)
                        continue;
                    var at = allowTransforms ? TransformPosition(key) : 0;
                    if (at < 0)
                        at = 0;
                    //  Where the part after the transform position starts
                    var start = p + 1 - (kl - at);
                    if (start < 0)
                        continue;
                    if (!TreeEquals(text.Slice(start, kl - at), key.AsSpan(at), caseInSensitive))
                        continue;
                    if (at == 0)
                        return true;
                    if (IsAfterStart(text, start, key.AsSpan(0, at), caseInSensitive))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// <see cref="ContainsAny(ReadOnlySpan{char}, ReadOnlySpan{string}, bool, bool)"/> for any strings: every position where the part after the transform position
        /// of some string can start (by its first char) is tested against the strings.
        /// </summary>
        static bool ContainsAnyOnePass(ReadOnlySpan<Char> text, ReadOnlySpan<String> keys, bool caseInSensitive, bool allowTransforms)
        {
            var count = keys.Length;
            int[] rented = null;
            Span<int> positions = count <= 64 ? stackalloc int[64] : (rented = ArrayPool<int>.Shared.Rent(count));
            try
            {
                //  The first chars (as compared) of the parts, a bit per char below 128
                ulong first0 = 0, first1 = 0;
                bool firstOther = false;
                for (int i = 0; i < count; ++i)
                {
                    var key = keys[i];
                    var at = allowTransforms ? TransformPosition(key) : -1;
                    positions[i] = at;
                    var c = key[at < 0 ? 0 : at];
                    if (caseInSensitive)
                        c = c.FastToUpper();
                    if (c < 64)
                        first0 |= 1UL << c;
                    else if (c < 128)
                        first1 |= 1UL << (c - 64);
                    else
                        firstOther = true;
                }
                var len = text.Length;
                for (int p = 0; p < len; ++p)
                {
                    var c = text[p];
                    if (caseInSensitive)
                        c = c.FastToUpper();
                    if (!(c < 128 ? (((c < 64 ? first0 >> c : first1 >> (c - 64)) & 1) != 0) : firstOther))
                        continue;
                    var rest = text.Slice(p);
                    for (int i = 0; i < count; ++i)
                    {
                        var key = keys[i];
                        var at = positions[i];
                        var after = at <= 0 ? key.AsSpan() : key.AsSpan(at);
                        if (after.Length > rest.Length)
                            continue;
                        var f = after[0];
                        if ((caseInSensitive ? f.FastToUpper() : f) != c)
                            continue;
                        if (!TreeEquals(rest.Slice(0, after.Length), after, caseInSensitive))
                            continue;
                        if (at <= 0)
                            return true;
                        if (IsAfterStart(text, p, key.AsSpan(0, at), caseInSensitive))
                            return true;
                    }
                }
                return false;
            }
            finally
            {
                if (rented != null)
                    ArrayPool<int>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Test if the part of a string after its transform position, found at a position of the text, is the end of the string or of one of its transformed variants:
        /// the start of the string must be right before the position, or before a transform prefix that is right before the position.
        /// </summary>
        /// <param name="text">The text</param>
        /// <param name="position">The position where the part after the transform position was found</param>
        /// <param name="before">The start of the string (what is before the transform position), not empty</param>
        /// <param name="caseInSensitive">True to compare as a case insensitive string tree</param>
        static bool IsAfterStart(ReadOnlySpan<Char> text, int position, ReadOnlySpan<Char> before, bool caseInSensitive)
        {
            var bl = before.Length;
            if (position < bl)
                return false;
            //  The string itself
            if (TreeEquals(text.Slice(position - bl, bl), before, caseInSensitive))
                return true;
            //  A variant: the start, a transform prefix, the rest
            var max = Math.Min(MaxTransformLength, position - bl);
            for (int tl = 1; tl <= max; ++tl)
            {
                var prefixAt = position - tl;
                if (!IsTransformPrefix(text.Slice(prefixAt, tl), caseInSensitive))
                    continue;
                if (TreeEquals(text.Slice(prefixAt - bl, bl), before, caseInSensitive))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True if a text is a transform prefix, as a string tree compares them
        /// </summary>
        static bool IsTransformPrefix(ReadOnlySpan<Char> text, bool caseInSensitive)
        {
            //  Case insensitive: the same when the upper casing doesn't change the prefix chars (and no other char becomes one)
            if (!caseInSensitive || TransformScan.IgnoreCase)
                return TransformsLookup.ContainsKey(text);
            foreach (var key in TransformKeys)
            {
                if (TreeEquals(text, key, true))
                    return true;
            }
            return false;
        }

        #endregion//TryGet

        /// <summary>
        /// Get a string from the template with the specified replacements
        /// </summary>
        /// <param name="vars">A dictionary containing the variables to replace and the value to replace it with.
        /// For templates with begin / end tokens the keys are the names without the tokens, else the full strings.</param>
        /// <returns>A string with the specified replacements done</returns>
        public String Get(IReadOnlyDictionary<String, String> vars) => Get(vars, static (d, x) => d.TryGetValue(x, out var v) ? v : null);

        /// <summary>
        /// Get a string from the template with the specified replacements
        /// </summary>
        /// <param name="first">A dictionary containing the variables to replace and the value to replace it with</param>
        /// <param name="second">If the variable isn't found in the first dictionary, try with this</param>
        /// <param name="rest">If the variable isn't found in the second dictionary, try these in order</param>
        /// <returns>A string with the specified replacements done</returns>
        public String Get(IReadOnlyDictionary<String, String> first, IReadOnlyDictionary<String, String> second, params IReadOnlyDictionary<String, String>[] rest)
            => Get((first, second, rest), static (s, k) =>
            {
                if (s.first.TryGetValue(k, out var v))
                    return v;
                if (s.second.TryGetValue(k, out v))
                    return v;
                var rest = s.rest;
                var l = rest?.Length ?? 0;
                for (int i = 0; i <l; ++ i)
                {
                    if (rest[i].TryGetValue(k, out v))
                        return v;
                }
                return null;
            });

        /// <summary>
        /// Get a string from the template with the specified replacements
        /// </summary>
        /// <param name="getVars">A function that returns the value for the given key, if not found return null.
        /// Called once per variable name (every occurrence of the variable gets that value).</param>
        /// <returns>A string with the specified replacements done</returns>
        public String Get(Func<String, String> getVars) => Get(getVars, static (f, k) => f(k));

        /// <summary>
        /// Get a string from the template with the specified replacements, the values are looked up using a state (use a static lambda to avoid allocating a closure per call)
        /// </summary>
        /// <typeparam name="TState">The type of the state</typeparam>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">A function that returns the value for the given state and key, if not found return null.
        /// Called once per variable name (every occurrence of the variable gets that value).</param>
        /// <returns>A string with the specified replacements done</returns>
        public String Get<TState>(TState state, Func<TState, String, String> getVars)
        {
            var count = Lookups.Length + Slots.Length;
            //  No variables: the text of the template
            if (count <= 0)
                return Template;
            //  A few values are kept on the stack
            if (count <= InlineValueCount)
            {
                Inline8<String> buffer = default;
                var inline = ((Span<String>)buffer).Slice(0, count);
                return String.Create(Resolve(inline, state, getVars), new BuildState(this, inline), static (dest, s) => s.Template.Build(dest, s.Values));
            }
            var values = ArrayPool<String>.Shared.Rent(count);
            try
            {
                var len = Resolve(values, state, getVars);
                var str = String.Create(len, new BuildState(this, values), static (dest, s) => s.Template.Build(dest, s.Values));
#if DEBUG
                if (str.Length != len)
                    throw new Exception("Internal error!");
#endif//DEBUG
                return str;
            }
            finally
            {
                Array.Clear(values, 0, count);
                ArrayPool<String>.Shared.Return(values);
            }
        }

        /// <summary>
        /// Get the UTF-8 encoding of the text from the template with the specified replacements (the same bytes as <c>Encoding.UTF8.GetBytes(Get(state, getVars))</c>, without the string).
        /// </summary>
        /// <typeparam name="TState">The type of the state</typeparam>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">A function that returns the value for the given state and key, if not found return null.
        /// Called once per variable name (every occurrence of the variable gets that value), use a static lambda to avoid allocating a closure per call.</param>
        /// <returns>The UTF-8 encoded text (a new array of the exact size)</returns>
        public Byte[] GetUtf8<TState>(TState state, Func<TState, String, String> getVars)
            => GetUtf8Core(state, getVars, false, out _);

        /// <summary>
        /// The same bytes as <see cref="GetUtf8{TState}(TState, Func{TState, string, string})"/>, in a buffer rented with <see cref="ArrayPoolStream.Rent(int)"/>
        /// (no new array per call): the caller returns it with <see cref="ArrayPoolStream.Return(byte[])"/> when the bytes are no longer used.
        /// </summary>
        /// <typeparam name="TState">The type of the state</typeparam>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">A function that returns the value for the given state and key, if not found return null.
        /// Called once per variable name (every occurrence of the variable gets that value), use a static lambda to avoid allocating a closure per call.</param>
        /// <param name="length">The number of bytes written to the start of the buffer</param>
        /// <returns>The rented buffer (may be longer than <paramref name="length"/>)</returns>
        public Byte[] GetUtf8Rented<TState>(TState state, Func<TState, String, String> getVars, out int length)
            => GetUtf8Core(state, getVars, true, out length);

        Byte[] GetUtf8Core<TState>(TState state, Func<TState, String, String> getVars, bool rent, out int length)
        {
            var count = Lookups.Length + Slots.Length;
            //  No variables: the text of the template
            if (count <= 0)
            {
                var temp = Template;
                var tl = Encoding.UTF8.GetByteCount(temp);
                var tb = rent ? ArrayPoolStream.Rent(Math.Max(1, tl)) : new Byte[tl];
                length = Encoding.UTF8.GetBytes(temp, tb);
                return tb;
            }
            //  A few values are kept on the stack
            Inline8<String> buffer = default;
            String[] values = null;
            Span<String> vals = buffer;
            if (count > InlineValueCount)
            {
                values = ArrayPool<String>.Shared.Rent(count);
                vals = values;
            }
            Char[] chars = null;
            try
            {
                var len = Resolve(vals, state, getVars);
                //  A short text is built on the stack
                Span<Char> text = len <= 512 ? stackalloc Char[512] : (chars = ArrayPool<Char>.Shared.Rent(len));
                text = text.Slice(0, len);
                Build(text, vals);
                var bl = Encoding.UTF8.GetByteCount(text);
                var bytes = rent ? ArrayPoolStream.Rent(Math.Max(1, bl)) : new Byte[bl];
                length = Encoding.UTF8.GetBytes(text, bytes);
                return bytes;
            }
            finally
            {
                if (chars != null)
                    ArrayPool<Char>.Shared.Return(chars);
                if (values != null)
                {
                    Array.Clear(values, 0, count);
                    ArrayPool<String>.Shared.Return(values);
                }
            }
        }

        /// <summary>
        /// Append the text from the template with the specified replacements to a string builder (the same text as <see cref="Get{TState}(TState, Func{TState, string, string})"/>, without creating a string).
        /// </summary>
        /// <typeparam name="TState">The type of the state</typeparam>
        /// <param name="sb">The string builder to append the text to</param>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">A function that returns the value for the given state and key, if not found return null.
        /// Called once per variable name (every occurrence of the variable gets that value), use a static lambda to avoid allocating a closure per call.</param>
        /// <exception cref="ArgumentNullException"><paramref name="sb"/> is null.</exception>
        public void AppendTo<TState>(StringBuilder sb, TState state, Func<TState, String, String> getVars)
        {
            ArgumentNullException.ThrowIfNull(sb);
            var count = Lookups.Length + Slots.Length;
            if (count <= 0)
            {
                sb.Append(Template);
                return;
            }
            //  A few values are kept on the stack
            if (count <= InlineValueCount)
            {
                Inline8<String> buffer = default;
                var inline = ((Span<String>)buffer).Slice(0, count);
                Resolve(inline, state, getVars);
                Append(sb, inline);
                return;
            }
            var values = ArrayPool<String>.Shared.Rent(count);
            try
            {
                Resolve(values, state, getVars);
                Append(sb, values);
            }
            finally
            {
                Array.Clear(values, 0, count);
                ArrayPool<String>.Shared.Return(values);
            }
        }

        /// <summary>
        /// Append the text from the template with the specified replacements to a string builder, the values are read as memory (ex: a part of a string or a reused buffer, no string per value).
        /// The same text as <see cref="AppendTo{TState}(StringBuilder, TState, Func{TState, string, string})"/> with the values converted to strings.
        /// </summary>
        /// <remarks>
        /// A transformed variable (ex: <c>${#Var}</c>) needs a string: a value that isn't a whole string is copied to a new string, except for transforms that leave the value unchanged
        /// (<c>@</c> when the value doesn't contain any of the chars encoded by <see cref="HttpUtility.HtmlAttributeEncode(string)"/>).
        /// </remarks>
        /// <typeparam name="TState">The type of the state</typeparam>
        /// <param name="sb">The string builder to append the text to</param>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">A function that returns the value for the given state and key, if not found return <c>default</c> (a memory without a backing string or array, the same as a null string;
        /// an empty string's memory is a found empty value).
        /// Called once per variable name (every occurrence of the variable gets that value), use a static lambda to avoid allocating a closure per call.
        /// The memory must be valid until this method returns.</param>
        /// <exception cref="ArgumentNullException"><paramref name="sb"/> is null.</exception>
        public void AppendMemoryValuesTo<TState>(StringBuilder sb, TState state, Func<TState, String, ReadOnlyMemory<Char>> getVars)
        {
            ArgumentNullException.ThrowIfNull(sb);
            var count = Lookups.Length + Slots.Length;
            if (count <= 0)
            {
                sb.Append(Template);
                return;
            }
            //  A few values are kept on the stack (no array is rented and cleared for every call)
            if (count <= InlineValueCount)
            {
                Inline8<ReadOnlyMemory<Char>> buffer = default;
                AppendMemoryValues(sb, ((Span<ReadOnlyMemory<Char>>)buffer).Slice(0, count), state, getVars);
                return;
            }
            var values = ArrayPool<ReadOnlyMemory<Char>>.Shared.Rent(count);
            try
            {
                AppendMemoryValues(sb, values, state, getVars);
            }
            finally
            {
                Array.Clear(values, 0, count);
                ArrayPool<ReadOnlyMemory<Char>>.Shared.Return(values);
            }
        }

        /// <summary>
        /// Read the values and append the text, see <see cref="AppendMemoryValuesTo"/>
        /// </summary>
        /// <param name="sb">The string builder to append the text to</param>
        /// <param name="values">Room for the looked up values and the values of the variables</param>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">The value provider</param>
        void AppendMemoryValues<TState>(StringBuilder sb, Span<ReadOnlyMemory<Char>> values, TState state, Func<TState, String, ReadOnlyMemory<Char>> getVars)
        {
            Resolve(values, state, getVars);
            var blocks = Blocks;
            var temp = Template;
            var nl = Lookups.Length;
            for (int i = 0; i < blocks.Length; ++i)
            {
                ref readonly var block = ref blocks[i];
                var slot = block.Slot;
                if (slot >= 0)
                {
                    var val = values[nl + slot];
                    //  Unresolved: left as is (the original text)
                    if (!IsNotFound(val))
                    {
                        sb.Append(val.Span);
                        continue;
                    }
                }
                sb.Append(temp, block.Start, block.Count);
            }
        }

        /// <summary>
        /// Up to this many values (looked up values and the values of the variables) are kept on the stack while the text is built
        /// </summary>
        const int InlineValueCount = 8;

        /// <summary>
        /// True if a memory value means "not found" (no backing object, like a null string)
        /// </summary>
        static bool IsNotFound(ReadOnlyMemory<Char> value) => value.Equals(default(ReadOnlyMemory<Char>));

        /// <summary>
        /// Get a memory value as a string, without a copy if the memory is a whole string
        /// </summary>
        static String AsString(ReadOnlyMemory<Char> value)
        {
            if (IsNotFound(value))
                return null;
            if (MemoryMarshal.TryGetString(value, out var s, out var start, out var length) && (start == 0) && (length == s.Length))
                return s;
            return new String(value.Span);
        }

        /// <summary>
        /// The chars that <see cref="HttpUtility.HtmlAttributeEncode(string)"/> encodes, a text without any of them is returned as is
        /// </summary>
        static readonly SearchValues<Char> HtmlAttributeEncodedChars = SearchValues.Create("\"&'<");

        /// <summary>
        /// The "@" transform (HtmlAttributeEncode)
        /// </summary>
        static readonly Func<String, String> HtmlAttributeEncodeTransform = HttpUtility.HtmlAttributeEncode;

        /// <summary>
        /// Test if a transform leaves a text unchanged (only known for some transforms, false if unknown)
        /// </summary>
        static bool IsUnchangedBy(Func<String, String> transform, ReadOnlySpan<Char> text)
            => ReferenceEquals(transform, HtmlAttributeEncodeTransform) && (text.IndexOfAny(HtmlAttributeEncodedChars) < 0);

        /// <summary>
        /// Read the values of all variables as memory (one call of <paramref name="getVars"/> per name in <see cref="Lookups"/>), see <see cref="Resolve{TState}(Span{String}, TState, Func{TState, string, string})"/>.
        /// </summary>
        /// <param name="values">Receives the looked up values (the first <see cref="Lookups"/> elements), then the value to write for each slot (<see cref="Slots"/>, not found = write the original text of each occurrence)</param>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">The value provider</param>
        void Resolve<TState>(Span<ReadOnlyMemory<Char>> values, TState state, Func<TState, String, ReadOnlyMemory<Char>> getVars)
        {
            var lookups = Lookups;
            var nl = lookups.Length;
            for (int i = 0; i < nl; ++i)
                values[i] = getVars(state, lookups[i]);
            var slots = Slots;
            var ns = slots.Length;
            var keepUnresolved = KeepUnresolved;
            for (int i = 0; i < ns; ++i)
            {
                ref readonly var slot = ref slots[i];
                var li = slot.Lookup;
                ReadOnlyMemory<Char> v = default;
                if (li >= 0)
                {
                    v = values[li];
                    var tr = slot.Transform;
                    //  Unresolved transformed variables: use the default (dictionary constructor) or the variable name
                    if ((tr != null) && (IsNotFound(v) || !IsUnchangedBy(tr, v.Span)))
                        v = tr(AsString(v) ?? slot.TransformDefault).AsMemory();
                }
                //  Unresolved: the original text of each occurrence, or the default
                if (IsNotFound(v))
                {
                    if (keepUnresolved)
                    {
                        values[nl + i] = default;
                        continue;
                    }
                    v = (slot.Default ?? String.Empty).AsMemory();
                }
                values[nl + i] = v;
            }
        }

        /// <summary>
        /// Read the values of all variables (one call of <paramref name="getVars"/> per name in <see cref="Lookups"/>) and compute the length of the result.
        /// </summary>
        /// <param name="values">Receives the looked up values (the first <see cref="Lookups"/> elements), then the value to write for each slot (<see cref="Slots"/>, null = write the original text of each occurrence)</param>
        /// <param name="state">The state passed to <paramref name="getVars"/></param>
        /// <param name="getVars">The value provider</param>
        /// <returns>The length of the result</returns>
        int Resolve<TState>(Span<String> values, TState state, Func<TState, String, String> getVars)
        {
            var lookups = Lookups;
            var nl = lookups.Length;
            for (int i = 0; i < nl; ++i)
                values[i] = getVars(state, lookups[i]);
            var slots = Slots;
            var ns = slots.Length;
            var keepUnresolved = KeepUnresolved;
            int len = StaticLen;
            for (int i = 0; i < ns; ++i)
            {
                ref readonly var slot = ref slots[i];
                var li = slot.Lookup;
                String v = null;
                if (li >= 0)
                {
                    v = values[li];
                    var tr = slot.Transform;
                    //  Unresolved transformed variables: use the default (dictionary constructor) or the variable name
                    if (tr != null)
                        v = tr(v ?? slot.TransformDefault);
                }
                //  Unresolved: the original text of each occurrence, or the default
                if ((v == null) && keepUnresolved)
                {
                    len += slot.TokenLen;
                    values[nl + i] = null;
                    continue;
                }
                v = v ?? slot.Default ?? String.Empty;
                len += (slot.Count * v.Length);
                values[nl + i] = v;
            }
            return len;
        }

        /// <summary>
        /// The original template text
        /// </summary>
        public readonly String Template;

        /// <summary>
        /// All variables found/used in the text (names without begin / end tokens and transform prefixes), may contain duplicates if a variable is used both with and without transforms
        /// </summary>
        public IEnumerable<String> Vars
        {
            get
            {
                var names = VarNames;
                for (int i = 0; i < names.Length; ++i)
                    yield return names[i];
            }
        }

        /// <summary>
        /// True if the text contains variables
        /// </summary>
        public bool HaveVars => Slots.Length > 0;

        /// <summary>
        /// Replaces a bunch of key value pairs in a text (every occurrence of a key is replaced by its value)
        /// </summary>
        /// <remarks>Parses a new template on every call, cache a <see cref="TextTemplate"/> instance if the same text is used repeatedly.</remarks>
        /// <param name="text">The text to replace data in</param>
        /// <param name="values">A key value dictionary with replacements to be made</param>
        /// <param name="caseInSensitive">true to make the search case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed according to:
        /// [Var] = Variable, ex: "Hello world!".
        /// [_Var] = Make lower case, ex: "hello world!".
        /// [^Var] = Make upper case, ex: "HELLO WORLD!".
        /// [~Var] = Remove camel case, ex: "MyCoolType" => "My cool type".
        /// [@Var] = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
        /// [#Var] = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
        /// [%Var] = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
        /// [$Var] = Make javascript string safe (HttpUtility.JavaScriptStringEncode), ex: "Hello world!".
        /// [£Var] = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = [£Var]; => var x = "Hello world!".
        /// [¤Var] = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = [¤Var]; => var x = "12 &lt; 42".
        /// [*Var] = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
        /// [!Var] = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
        /// [/Var] = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
        /// Only one of _ , ^ and ~ may be used.
        /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
        /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
        /// Example: [_#Var]
        /// </param>
        /// <returns>The text with all replacements made</returns>
        public static String SearchAndReplace(String text, IReadOnlyDictionary<String, String> values, bool caseInSensitive = false, bool allowTransforms = false) 
            => new TextTemplate(text, values, caseInSensitive, allowTransforms).Get(values);


        /// <summary>
        /// Replaces variables delimited by begin and end tokens in a text, ex: "${Name}" (unknown variables are left as is)
        /// </summary>
        /// <remarks>Parses a new template on every call, cache a <see cref="TextTemplate"/> instance if the same text is used repeatedly.</remarks>
        /// <param name="text">The text to replace data in</param>
        /// <param name="varBegin">Variable begin with this</param>
        /// <param name="varEnd">Variables end with this</param>
        /// <param name="values">A key value dictionary with replacements to be made (keys are variable names without the tokens)</param>
        /// <param name="caseInSensitive">true to make the search case insensitive</param>
        /// <param name="allowTransforms">If true, the variable can be transformed according to:
        /// [Var] = Variable, ex: "Hello world!".
        /// [_Var] = Make lower case, ex: "hello world!".
        /// [^Var] = Make upper case, ex: "HELLO WORLD!".
        /// [~Var] = Remove camel case, ex: "MyCoolType" => "My cool type".
        /// [@Var] = Make html attribute safe (HttpUtility.HtmlAttributeEncode), ex: "Hello world!".
        /// [#Var] = Make html value safe (HttpUtility.HtmlEncode), ex: "Hello world!".
        /// [%Var] = Make URL safe (HttpUtility.UrlEncode), ex: "Hello+world!".
        /// [$Var] = Make javascript string safe (HttpUtility.JavaScriptStringEncode), ex: "Hello world!".
        /// [£Var] = Make javascript string safe with quotes (HttpUtility.JavaScriptStringEncode), ex: var x = [£Var]; => var x = "Hello world!".
        /// [¤Var] = Make javascript string safe with quotes of html content (HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode()), ex: var x = [¤Var]; => var x = "12 &lt; 42".
        /// [*Var] = Make file/path safe (PathExt.SafeFilename), ex: "C:\Apa" => "C__Apa".
        /// [!Var] = Make Markdown (.md) safe (StringTools.EscapeMD), ex: "** Hello **" => "\*\* Hello \*\*".
        /// [/Var] = Make Markdown (.md) safe and prevent word wrapping (StringTools.EscapeMD), ex: "** Hello **" => "\*\*\u00A0Hello\u00A0\*\*".
        /// Only one of _ , ^ and ~ may be used.
        /// Only one of @, #, %, $, £, ¤, *, ! and / may be used.
        /// _ , ^ and ~ can be combined with one of @, #, %, $, £, ¤, *, ! and /. 
        /// Example: [_#Var]
        /// </param>
        /// <returns>The text with all replacements made</returns>
        public static String SearchAndReplaceVars(String text, IReadOnlyDictionary<String, String> values, String varBegin = "${", String varEnd = "}", bool caseInSensitive = false, bool allowTransforms = false) 
            => new TextTemplate(text, varBegin, varEnd, caseInSensitive, allowTransforms).Get(values);


        /// <summary>
        /// The result of <see cref="Vars"/>: the keys of the variables that aren't transformed (in the order that their values are computed), then the names of the transformed variables
        /// </summary>
        readonly String[] VarNames;

        /// <summary>
        /// True if unresolved variables are rendered as their original text (token and set constructors), false to use the defaults (dictionary constructor)
        /// </summary>
        readonly bool KeepUnresolved;

        /// <summary>
        /// A variable while a template is parsed (all occurrences of a key)
        /// </summary>
        struct VarEntry
        {
            /// <summary>
            /// The key of the first occurrence (with any transform prefix)
            /// </summary>
            public String Key;
            /// <summary>
            /// The default value (dictionary constructor, of the last occurrence)
            /// </summary>
            public String Default;
            /// <summary>
            /// The number of occurrences
            /// </summary>
            public int Count;
            /// <summary>
            /// The total length of the tokens (not used by the dictionary constructor)
            /// </summary>
            public int TokenLen;
            /// <summary>
            /// The index of the transformed variable of the key (set if any occurrence is transformed), else -1
            /// </summary>
            public int Transform;
            /// <summary>
            /// The index of the variable in <see cref="Slots"/> (set when the template is finished)
            /// </summary>
            public int Slot;
            /// <summary>
            /// True if the last occurrence is transformed
            /// </summary>
            public bool IsTransformed;
        }

        /// <summary>
        /// A transformed variable while a template is parsed (all occurrences of a key with a transform prefix)
        /// </summary>
        struct TransformEntry
        {
            /// <summary>
            /// The key of the first transformed occurrence (with the transform prefix)
            /// </summary>
            public String Key;
            /// <summary>
            /// The variable name (without the transform prefix) of the last occurrence
            /// </summary>
            public String Name;
            /// <summary>
            /// The transform of the last occurrence
            /// </summary>
            public Func<String, String> Func;
        }

        /// <summary>
        /// The buffers used while a template is parsed, reused by the next template that is parsed on the thread
        /// </summary>
        sealed class Scratch
        {
            public Block[] Blocks = new Block[64];
            public VarEntry[] Vars = new VarEntry[Builder.LinearMax];
            public TransformEntry[] Transforms = new TransformEntry[4];
        }

        /// <summary>
        /// The buffers of the last template that was parsed on this thread, null while they are used (a constructor can run inside another: the is variable callback)
        /// </summary>
        [ThreadStatic]
        static Scratch ScratchCache;

        /// <summary>
        /// Collects the parts and the variables of a template while it's parsed (in reused buffers), then creates the arrays of the template.
        /// The variables are kept in the order of their first occurrence, the keys are compared like a dictionary does:
        /// case sensitive = ordinal, case insensitive = <see cref="StringComparer.InvariantCultureIgnoreCase"/>.
        /// </summary>
        struct Builder
        {
            /// <summary>
            /// Up to this many variables are found by comparing the chars of the keys (no dictionary)
            /// </summary>
            public const int LinearMax = 8;

            public Builder(bool caseInSensitive)
            {
                var s = ScratchCache ?? new Scratch();
                ScratchCache = null;
                S = s;
                Ci = caseInSensitive;
                Blocks = s.Blocks;
                Vars = s.Vars;
                Transforms = s.Transforms;
            }

            readonly Scratch S;
            readonly bool Ci;
            Block[] Blocks;
            int BlockCount;

            /// <summary>
            /// The variables (the first <see cref="VarCount"/> elements), in the order of their first occurrence
            /// </summary>
            public VarEntry[] Vars;
            public int VarCount;

            TransformEntry[] Transforms;
            int TransformCount;

            /// <summary>
            /// The total length of the static text
            /// </summary>
            public int StaticLen;

            /// <summary>
            /// The index of the variable of every key.
            /// Case insensitive: created when a second key is seen (to find keys that are equal without having the same chars).
            /// Case sensitive: created when there are more than <see cref="LinearMax"/> variables.
            /// </summary>
            Dictionary<String, int> Index;
            Dictionary<String, int>.AlternateLookup<ReadOnlySpan<Char>> SpanIndex;
            bool HaveSpanIndex;

            /// <summary>
            /// Add some static text (nothing is added if it's empty)
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddStatic(int start, int count)
            {
                if (count <= 0)
                    return;
                StaticLen += count;
                AddBlock(new Block(start, count, -1));
            }

            /// <summary>
            /// Add an occurrence of a variable
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void AddVar(int var, int start, int count) => AddBlock(new Block(start, count, var));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void AddBlock(Block block)
            {
                var i = BlockCount;
                var a = Blocks;
                if ((uint)i >= (uint)a.Length)
                    a = GrowBlocks();
                a[i] = block;
                BlockCount = i + 1;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            Block[] GrowBlocks()
            {
                Array.Resize(ref Blocks, Blocks.Length * 2);
                return Blocks;
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void CreateIndex()
            {
                var n = VarCount;
                var index = new Dictionary<String, int>(Math.Max(n * 2, 4), Ci ? StringComparer.InvariantCultureIgnoreCase : StringComparer.Ordinal);
                var vars = Vars;
                for (int i = 0; i < n; ++i)
                    index.Add(vars[i].Key, i);
                Index = index;
                HaveSpanIndex = index.TryGetAlternateLookup(out SpanIndex);
            }

            /// <summary>
            /// Find the variable of a key.
            /// </summary>
            /// <param name="key">The key</param>
            /// <param name="sameKey">True if the key of the variable has the same chars as the key</param>
            /// <returns>The index of the variable, -1 if not found</returns>
            public int Find(ReadOnlySpan<Char> key, out bool sameKey)
            {
                var n = VarCount;
                if (n <= LinearMax)
                {
                    var vars = Vars;
                    for (int i = 0; i < n; ++i)
                    {
                        if (key.SequenceEqual(vars[i].Key))
                        {
                            sameKey = true;
                            return i;
                        }
                    }
                    //  Case sensitive: no other key is equal
                    if ((n == 0) || !Ci)
                    {
                        sameKey = false;
                        return -1;
                    }
                }
                if (Index == null)
                    CreateIndex();
                int index;
                if (HaveSpanIndex)
                {
                    if (SpanIndex.TryGetValue(key, out var actualKey, out index))
                    {
                        sameKey = key.SequenceEqual(actualKey);
                        return index;
                    }
                    sameKey = false;
                    return -1;
                }
                sameKey = false;
                return Index.TryGetValue(new String(key), out index) ? index : -1;
            }

            /// <summary>
            /// Get the index of the variable of a key, the variable is added if it's not found.
            /// </summary>
            public int FindOrAdd(String key)
            {
                var n = VarCount;
                if (n <= LinearMax)
                {
                    var vars = Vars;
                    for (int i = 0; i < n; ++i)
                    {
                        var k = vars[i].Key;
                        if (ReferenceEquals(k, key) || String.Equals(k, key))
                            return i;
                    }
                    //  Case sensitive: no other key is equal
                    if ((n == 0) || !Ci)
                        return Add(key);
                }
                if (Index == null)
                    CreateIndex();
                return Index.TryGetValue(key, out var index) ? index : Add(key);
            }

            /// <summary>
            /// Add a variable (the key must not be found)
            /// </summary>
            /// <returns>The index of the variable</returns>
            public int Add(String key)
            {
                var i = VarCount;
                if (i >= Vars.Length)
                    Array.Resize(ref Vars, i * 2);
                ref var v = ref Vars[i];
                v.Key = key;
                v.Default = null;
                v.Count = 0;
                v.TokenLen = 0;
                v.Transform = -1;
                v.IsTransformed = false;
                //  More variables than what is searched char by char
                if ((Index == null) && (i >= LinearMax))
                    CreateIndex();
                VarCount = i + 1;
                Index?.Add(key, i);
                return i;
            }

            /// <summary>
            /// The name (without the transform prefix) of the last transformed occurrence of a variable, null if no occurrence is transformed
            /// </summary>
            public String GetTransformName(int var)
            {
                var t = Vars[var].Transform;
                return t < 0 ? null : Transforms[t].Name;
            }

            /// <summary>
            /// Set the name and transform of a transformed occurrence of a variable (the last occurrence is used)
            /// </summary>
            /// <param name="var">The index of the variable</param>
            /// <param name="key">The key of the occurrence</param>
            /// <param name="name">The variable name (without the transform prefix)</param>
            /// <param name="func">The transform</param>
            public void SetTransform(int var, String key, String name, Func<String, String> func)
            {
                ref var v = ref Vars[var];
                var t = v.Transform;
                if (t < 0)
                {
                    t = TransformCount;
                    if (t >= Transforms.Length)
                        Array.Resize(ref Transforms, t * 2);
                    Transforms[t].Key = key;
                    v.Transform = t;
                    TransformCount = t + 1;
                }
                ref var e = ref Transforms[t];
                e.Name = name;
                e.Func = func;
            }

            /// <summary>
            /// True if a frozen dictionary of the keys enumerates them in the order that they were added
            /// </summary>
            readonly bool KeepsOrder(int count, bool transforms)
            {
                if (count <= 1)
                    return true;
                //  Culture aware keys: the order of up to 4 keys is kept, more keys were ordered by hash codes that are different in every process (so no order was ever defined)
                if (Ci)
                    return true;
                if (count > OrdinalStringKeys.SmallMaxCount)
                    return false;
                Inline8<String> keys = default;
                Span<String> ks = keys;
                for (int i = 0; i < count; ++i)
                    ks[i] = transforms ? Transforms[i].Key : Vars[i].Key;
                return OrdinalStringKeys.KeepsOrder(ks.Slice(0, count));
            }

            /// <summary>
            /// Get the order that a frozen dictionary of the keys enumerates them in (the order that the values of the variables are looked up in)
            /// </summary>
            /// <param name="order">Receives the index of each key</param>
            /// <param name="transforms">True for the transformed variables, false for the variables</param>
            readonly void GetOrder(Span<int> order, bool transforms)
            {
                var n = order.Length;
                if (KeepsOrder(n, transforms))
                {
                    for (int i = 0; i < n; ++i)
                        order[i] = i;
                    return;
                }
                var d = new Dictionary<String, int>(n, StringComparer.Ordinal);
                for (int i = 0; i < n; ++i)
                    d.Add(transforms ? Transforms[i].Key : Vars[i].Key, i);
                int o = 0;
                foreach (var x in d.Freeze())
                    order[o++] = x.Value;
            }

            /// <summary>
            /// Create the arrays of the template and release the buffers.
            /// </summary>
            /// <param name="keepUnresolved">True if an unresolved transformed variable is rendered as its transformed key (token and set constructors), false to use the defaults</param>
            /// <param name="defs">The default values of the variables used by transformed variables (only used if not <paramref name="keepUnresolved"/>)</param>
            /// <param name="varNames">The <see cref="TextTemplate.VarNames"/></param>
            /// <param name="blocks">The <see cref="TextTemplate.Blocks"/></param>
            /// <param name="lookups">The <see cref="TextTemplate.Lookups"/></param>
            /// <param name="slots">The <see cref="TextTemplate.Slots"/></param>
            public void Finish(bool keepUnresolved, Dictionary<String, String> defs, out String[] varNames, out Block[] blocks, out String[] lookups, out Slot[] slots)
            {
                var vl = VarCount;
                var tl = TransformCount;
                var vars = Vars;
                var trs = Transforms;
                if (vl <= 0)
                {
                    varNames = [];
                    lookups = [];
                    slots = [];
                }
                else
                {
                    Span<int> order = (vl + tl) <= 64 ? stackalloc int[64] : new int[vl + tl];
                    var varOrder = order.Slice(0, vl);
                    var trOrder = order.Slice(vl, tl);
                    GetOrder(varOrder, false);
                    GetOrder(trOrder, true);
                    //  The names to look up, each name once (ordinal)
                    var names = new String[tl + vl];
                    int nl = 0;
                    Dictionary<String, int> lookupIndex = null;
                    int GetLookup(String name)
                    {
                        if (lookupIndex != null)
                        {
                            if (lookupIndex.TryGetValue(name, out var index))
                                return index;
                            lookupIndex.Add(name, nl);
                        }
                        else
                        {
                            for (int i = 0; i < nl; ++i)
                            {
                                if (String.Equals(names[i], name))
                                    return i;
                            }
                            //  Many names: use a dictionary
                            if (nl >= 12)
                            {
                                lookupIndex = new Dictionary<String, int>(names.Length, StringComparer.Ordinal);
                                for (int i = 0; i < nl; ++i)
                                    lookupIndex.Add(names[i], i);
                                lookupIndex.Add(name, nl);
                            }
                        }
                        names[nl] = name;
                        return nl++;
                    }
                    //  The transformed variables, the value provider is called with the name without the transform prefix
                    for (int i = 0; i < tl; ++i)
                        GetLookup(trs[trOrder[i]].Name);
                    var sl = new Slot[vl];
                    int plain = 0;
                    for (int i = 0; i < vl; ++i)
                    {
                        ref var v = ref vars[varOrder[i]];
                        v.Slot = i;
                        if (v.IsTransformed)
                        {
                            var ti = v.Transform;
                            if (ti >= 0)
                            {
                                ref var t = ref trs[ti];
                                var name = t.Name;
                                var trDef = keepUnresolved ? t.Key : ((defs != null) && defs.TryGetValue(name, out var dv) ? dv : null) ?? String.Empty;
                                sl[i] = new Slot(GetLookup(name), t.Func, trDef, v.Count, v.Default, v.TokenLen);
                            }
                            else
                            {
                                sl[i] = new Slot(-1, null, null, v.Count, v.Default, v.TokenLen);
                            }
                            continue;
                        }
                        ++plain;
                        sl[i] = new Slot(GetLookup(v.Key), null, null, v.Count, v.Default, v.TokenLen);
                    }
                    slots = sl;
                    lookups = nl == names.Length ? names : names.AsSpan(0, nl).ToArray();
                    //  The result of Vars
                    var vn = new String[plain + tl];
                    int ni = 0;
                    for (int i = 0; i < vl; ++i)
                    {
                        ref var v = ref vars[varOrder[i]];
                        if (!v.IsTransformed)
                            vn[ni++] = v.Key;
                    }
                    for (int i = 0; i < tl; ++i)
                        vn[ni++] = trs[trOrder[i]].Name;
                    varNames = vn;
                }
                //  The blocks, with the final index of the variables
                var bc = BlockCount;
                var src = Blocks;
                Block[] res = [];
                if (bc > 0)
                {
                    res = new Block[bc];
                    for (int i = 0; i < bc; ++i)
                    {
                        var block = src[i];
                        var slot = block.Slot;
                        res[i] = slot < 0 ? block : new Block(block.Start, block.Count, vars[slot].Slot);
                    }
                }
                blocks = res;
                //  Release the buffers (very large buffers are not kept)
                Array.Clear(vars, 0, vl);
                Array.Clear(trs, 0, tl);
                var s = S;
                if (src.Length <= 16384)
                    s.Blocks = src;
                if (vars.Length <= 1024)
                    s.Vars = vars;
                if (trs.Length <= 1024)
                    s.Transforms = trs;
                ScratchCache = s;
            }
        }

        static readonly IReadOnlyDictionary<String, Func<String, String>> Transforms = new Dictionary<String, Func<String, String>>(StringComparer.Ordinal)
        {
            { "_", new Func<String, String>(x => x.FastToLower()) }, 
            { "^", new Func<String, String>(x => StringExt.FastToUpper(x)) },
            { "~", new Func<String, String>(x => x.RemoveCamelCase()) },

            { "@", HtmlAttributeEncodeTransform },
            { "#", HttpUtility.HtmlEncode },
            { "%", HttpUtility.UrlEncode }, 
            { "$", x => HttpUtility.JavaScriptStringEncode(x, false) },
            { "£", x => HttpUtility.JavaScriptStringEncode(x, true) },
            { "¤", x => HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode(x), true) },
            { "*", PathExt.SafeFilename },
            { "!", x => StringTools.EscapeMD(x, false, true) },
            { "/", x => StringTools.EscapeMD(x, true, true) },



            { "_@", x => HttpUtility.HtmlAttributeEncode(x.FastToLower()) }, 
            { "_#", x => HttpUtility.HtmlEncode(x.FastToLower()) }, 
            { "_%", x => HttpUtility.UrlEncode(x.FastToLower()) }, 
            { "_$", x => HttpUtility.JavaScriptStringEncode(x.FastToLower(), false) },
            { "_£", x => HttpUtility.JavaScriptStringEncode(x.FastToLower(), true) },
            { "_¤", x => HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode(x.FastToLower()), true) },
            { "_*", x => PathExt.SafeFilename(x.FastToLower()) },
            { "_!", x => StringTools.EscapeMD(x.FastToLower(), false, true) },
            { "_/", x => StringTools.EscapeMD(x.FastToLower(), true, true) },


            { "^@", x => HttpUtility.HtmlAttributeEncode(StringExt.FastToUpper(x)) }, 
            { "^#", x => HttpUtility.HtmlEncode(StringExt.FastToUpper(x)) }, 
            { "^%", x => HttpUtility.UrlEncode(StringExt.FastToUpper(x)) }, 
            { "^$", x => HttpUtility.JavaScriptStringEncode(StringExt.FastToUpper(x), false) },
            { "^£", x => HttpUtility.JavaScriptStringEncode(StringExt.FastToUpper(x), true) },
            { "^¤", x => HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode(StringExt.FastToUpper(x)), true) },
            { "^*", x => PathExt.SafeFilename(StringExt.FastToUpper(x)) },
            { "^!", x => StringTools.EscapeMD(x.FastToUpper(), false, true) },
            { "^/", x => StringTools.EscapeMD(x.FastToUpper(), true, true) },

            { "~@", x => HttpUtility.HtmlAttributeEncode(x.RemoveCamelCase()) },
            { "~#", x => HttpUtility.HtmlEncode(x.RemoveCamelCase()) },
            { "~%", x => HttpUtility.UrlEncode(x.RemoveCamelCase()) },
            { "~$", x => HttpUtility.JavaScriptStringEncode(x.RemoveCamelCase(), false) },
            { "~£", x => HttpUtility.JavaScriptStringEncode(x.RemoveCamelCase(), true) },
            { "~¤", x => HttpUtility.JavaScriptStringEncode(HttpUtility.HtmlEncode(x.RemoveCamelCase()), true) },
            { "~*", x => PathExt.SafeFilename(x.RemoveCamelCase()) },
            { "~!", x => StringTools.EscapeMD(x.RemoveCamelCase(), false, true) },
            { "~/", x => StringTools.EscapeMD(x.RemoveCamelCase(), true, true) },
        }.Freeze();

        /// <summary>
        /// The <see cref="Transforms"/>, looked up using a span (ordinal)
        /// </summary>
        static readonly FrozenDictionary<String, Func<String, String>>.AlternateLookup<ReadOnlySpan<Char>> TransformsLookup = Transforms.ToFrozenDictionary(StringComparer.Ordinal).GetAlternateLookup<ReadOnlySpan<Char>>();

        /// <summary>
        /// The length of the longest transform prefix
        /// </summary>
        static readonly int MaxTransformLength = Transforms.Keys.Max(static x => x.Length);

        /// <summary>
        /// The transform prefixes
        /// </summary>
        static readonly String[] TransformKeys = Transforms.Keys.ToArray();

        /// <summary>
        /// Finds the strings of a set / dictionary template in a text: the same matches (first position, longest string) and the same errors as a <see cref="StringTree"/> of the strings.
        /// A few strings (the usual case) are kept in a list and compared directly: a tree has a dictionary per char of every string and does a dictionary lookup per char of the text.
        /// Many strings are put in a tree.
        /// </summary>
        struct KeyMatcher
        {
            /// <summary>
            /// More strings than this are put in a tree
            /// </summary>
            public const int Max = 32;

            /// <summary>
            /// Up to this many different first chars are searched for with a vectorized search (case sensitive)
            /// </summary>
            const int MaxVectorFirst = 5;

            readonly bool Ci;

            /// <summary>
            /// The tree, when there are more than <see cref="Max"/> strings
            /// </summary>
            StringTree Tree;

            /// <summary>
            /// The strings (rented)
            /// </summary>
            String[] Keys;

            /// <summary>
            /// The strings as a tree compares them: upper cased when case insensitive (rented), else the strings
            /// </summary>
            String[] Folded;

            int Count;

            /// <summary>
            /// The first chars (as compared) below 128, a bit per char
            /// </summary>
            ulong First0, First1;

            /// <summary>
            /// True if a string starts with a char that isn't below 128
            /// </summary>
            bool FirstOther;

            /// <summary>
            /// The different first chars (case sensitive)
            /// </summary>
            Inline8<Char> FirstChars;

            /// <summary>
            /// The number of <see cref="FirstChars"/>, more than <see cref="MaxVectorFirst"/> = too many (not all are kept)
            /// </summary>
            int FirstCount;

            /// <summary>
            /// The same strings and errors as <see cref="StringTree.Build"/>
            /// </summary>
            public KeyMatcher(IEnumerable<String> strings, bool caseInSensitive)
            {
                Ci = caseInSensitive;
                Tree = null;
                Count = 0;
                First0 = 0;
                First1 = 0;
                FirstOther = false;
                FirstChars = default;
                FirstCount = 0;
                var keys = ArrayPool<String>.Shared.Rent(Max);
                Keys = keys;
                Folded = caseInSensitive ? ArrayPool<String>.Shared.Rent(Max) : keys;
                try
                {
                    foreach (var s in strings)
                        Add(s);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            /// <summary>
            /// Return the rented arrays
            /// </summary>
            public void Dispose()
            {
                var keys = Keys;
                if (keys == null)
                    return;
                var folded = Folded;
                Keys = null;
                Folded = null;
                var n = Count;
                Count = 0;
                Array.Clear(keys, 0, n);
                ArrayPool<String>.Shared.Return(keys);
                if (!ReferenceEquals(folded, keys))
                {
                    Array.Clear(folded, 0, n);
                    ArrayPool<String>.Shared.Return(folded);
                }
            }

            /// <summary>
            /// A string as a case insensitive tree keeps it (every char upper cased)
            /// </summary>
            static String Fold(String text)
                => String.Create(text.Length, text, static (dest, s) =>
                {
                    var up = CharExt.FastUpper;
                    for (int i = 0; i < dest.Length; ++i)
                        dest[i] = up(s[i]);
                });

            /// <summary>
            /// Add a string, the same errors as <see cref="StringTree.Add"/>
            /// </summary>
            /// <exception cref="ArgumentException">The string is empty</exception>
            /// <exception cref="Exception">The string have already been added</exception>
            public void Add(String text)
            {
                var tree = Tree;
                if (tree != null)
                {
                    Tree = StringTree.Add(text, Ci, tree);
                    return;
                }
                StringTree.ValidateAdd(text);
                var f = Ci ? Fold(text) : text;
                var n = Count;
                var folded = Folded;
                for (int i = 0; i < n; ++i)
                {
                    if (String.Equals(folded[i], f))
                        throw new Exception("The string \"" + text + "\" have already been added!");
                }
                var keys = Keys;
                if (n >= Max)
                {
                    //  Too many for a list
                    tree = StringTree.Build(new ArraySegment<String>(keys, 0, n), Ci);
                    Tree = StringTree.Add(text, Ci, tree);
                    Dispose();
                    return;
                }
                keys[n] = text;
                folded[n] = f;
                Count = n + 1;
                var c = f[0];
                if (c < 64)
                    First0 |= 1UL << c;
                else if (c < 128)
                    First1 |= 1UL << (c - 64);
                else
                    FirstOther = true;
                if (!Ci)
                {
                    var fc = FirstCount;
                    if (fc <= MaxVectorFirst)
                    {
                        Span<Char> firsts = FirstChars;
                        if (firsts.Slice(0, fc).IndexOf(c) < 0)
                        {
                            if (fc < MaxVectorFirst)
                                firsts[fc] = c;
                            FirstCount = fc + 1;
                        }
                    }
                }
            }

            /// <summary>
            /// Find the first position (from a start position) where a string starts, the same result as <see cref="IStringTreeExt.IndexOfAny"/> of a tree with the strings
            /// </summary>
            /// <param name="match">The longest string that matches at the returned position (the string that was added), null if there is no match</param>
            /// <param name="text">The text to search</param>
            /// <param name="start">The first position to test</param>
            /// <returns>The position, -1 if no string is found</returns>
            public readonly int IndexOfAny(out String match, String text, int start)
            {
                var tree = Tree;
                if (tree != null)
                    return tree.IndexOfAny(out match, text, start);
                match = null;
                var span = text.AsSpan();
                var len = span.Length;
                var n = Count;
                if ((n <= 0) || (start >= len))
                    return -1;
                var keys = Keys;
                var first0 = First0;
                var first1 = First1;
                var firstOther = FirstOther;
                if (!Ci)
                {
                    var fc = FirstCount;
                    ReadOnlySpan<Char> all = FirstChars;
                    var firsts = all.Slice(0, Math.Min(fc, MaxVectorFirst));
                    while (start < len)
                    {
                        if (fc <= MaxVectorFirst)
                        {
                            //  The next char that some string starts with
                            var h = span.Slice(start).IndexOfAny(firsts);
                            if (h < 0)
                                return -1;
                            start += h;
                        }
                        else
                        {
                            for (; start < len; ++start)
                            {
                                var c = span[start];
                                if (c < 128 ? (((c < 64 ? first0 >> c : first1 >> (c - 64)) & 1) != 0) : firstOther)
                                    break;
                            }
                            if (start >= len)
                                return -1;
                        }
                        var rest = span.Slice(start);
                        var ch = rest[0];
                        String best = null;
                        int bestLen = 0;
                        for (int i = 0; i < n; ++i)
                        {
                            var k = keys[i];
                            if ((k[0] == ch) && (k.Length > bestLen) && rest.StartsWith(k))
                            {
                                best = k;
                                bestLen = k.Length;
                            }
                        }
                        if (best != null)
                        {
                            match = best;
                            return start;
                        }
                        ++start;
                    }
                    return -1;
                }
                //  Case insensitive: the upper cased chars of the text are compared to the upper cased strings (as a tree does)
                var folded = Folded;
                for (; start < len; ++start)
                {
                    var u = span[start].FastToUpper();
                    if (!(u < 128 ? (((u < 64 ? first0 >> u : first1 >> (u - 64)) & 1) != 0) : firstOther))
                        continue;
                    var rest = span.Slice(start);
                    String best = null;
                    int bestLen = 0;
                    for (int i = 0; i < n; ++i)
                    {
                        var f = folded[i];
                        var fl = f.Length;
                        if ((f[0] != u) || (fl <= bestLen) || (fl > rest.Length))
                            continue;
                        int j = 1;
                        for (; j < fl; ++j)
                        {
                            if (rest[j].FastToUpper() != f[j])
                                break;
                        }
                        if (j == fl)
                        {
                            best = keys[i];
                            bestLen = fl;
                        }
                    }
                    if (best != null)
                    {
                        match = best;
                        return start;
                    }
                }
                return -1;
            }
        }

        /// <summary>
        /// Add the transformed variants of some strings (a transform prefix inserted before the first letter or digit) to a string tree.
        /// </summary>
        /// <param name="tree">The tree with the strings, the variants are added to it</param>
        /// <param name="replace">The strings</param>
        /// <param name="caseInSensitive">True if the tree is case insensitive</param>
        /// <param name="allowFormatting">False to add nothing</param>
        /// <param name="text">The text that the tree is used on: a variant that isn't in the text can never be found, so only the variants in the text are added (when that is known to be the same)</param>
        /// <returns>The string and transform of each added variant</returns>
        static Dictionary<String, Tuple<String, Func<String, String>>> AddTransforms(ref KeyMatcher tree, IEnumerable<String> replace, bool caseInSensitive, bool allowFormatting, String text)
        {
            //  No transforms: nothing is added (null)
            if (!allowFormatting)
                return null;
            Dictionary<String, Tuple<String, Func<String, String>>> replaces = new Dictionary<String, Tuple<String, Func<String, String>>>(caseInSensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (TryAddUsedTransforms(ref tree, replaces, replace, caseInSensitive, text))
                return replaces;
            foreach (var x in replace)
            {
                var l = x.Length;
                int k = -1;
                for (int i = 0; i < l; ++i)
                {
                    if (Char.IsLetterOrDigit(x[i]))
                    {
                        k = i;
                        break;
                    }
                }
                if (k < 0)
                    continue;
                var pre = x.Substring(0, k);
                var post = x.Substring(k);
                foreach (var c in Transforms)
                {
                    var vn = String.Join(c.Key, pre, post);
                    tree.Add(vn);
                    replaces[vn] = Tuple.Create(x, c.Value);
                }
            }
            return replaces;
        }

        /// <summary>
        /// Facts about the chars of the transform prefixes, that must hold to find the used variants by scanning the text for these chars
        /// </summary>
        static class TransformScan
        {
            /// <summary>
            /// All chars of the transform prefixes
            /// </summary>
            public static readonly SearchValues<Char> Chars;

            /// <summary>
            /// True if a case sensitive text can be scanned: every prefix is one or two chars and no prefix char is a letter or digit
            /// </summary>
            public static readonly bool Ordinal;

            /// <summary>
            /// True if a case insensitive text can be scanned: also no prefix char is changed by the upper casing of the string trees, no other char is upper cased to a prefix char
            /// and the upper casing of ASCII chars is the ASCII upper casing
            /// </summary>
            public static readonly bool IgnoreCase;

            static TransformScan()
            {
                var set = new HashSet<Char>();
                bool ok = true;
                foreach (var x in Transforms)
                {
                    var k = x.Key;
                    if ((k.Length < 1) || (k.Length > 2))
                        ok = false;
                    foreach (var c in k)
                    {
                        set.Add(c);
                        if (Char.IsLetterOrDigit(c))
                            ok = false;
                    }
                }
                var chars = new Char[set.Count];
                set.CopyTo(chars);
                var sv = SearchValues.Create(chars);
                Chars = sv;
                Ordinal = ok;
                bool ci = ok;
                for (int i = 0; (i <= Char.MaxValue) && ci; ++i)
                {
                    var c = (Char)i;
                    var u = c.FastToUpper();
                    if (sv.Contains(c) ? (u != c) : sv.Contains(u))
                        ci = false;
                    if (i < 128)
                    {
                        var e = ((c >= 'a') && (c <= 'z')) ? (Char)(c - 32) : c;
                        if ((u != e) || (Char.ToUpperInvariant(c) != e))
                            ci = false;
                    }
                }
                foreach (var c in chars)
                {
                    if ((Char.ToUpperInvariant(c) != c) || (Char.ToLowerInvariant(c) != c))
                        ci = false;
                }
                IgnoreCase = ci;
            }
        }

        /// <summary>
        /// Test if a part of a text is a string, as a string tree compares them (case insensitive: every char upper cased)
        /// </summary>
        static bool TreeEquals(ReadOnlySpan<Char> text, ReadOnlySpan<Char> s, bool caseInSensitive)
        {
            if (!caseInSensitive)
                return text.SequenceEqual(s);
            if (text.Length != s.Length)
                return false;
            for (int i = 0; i < s.Length; ++i)
            {
                var a = text[i];
                var b = s[i];
                if ((a != b) && (a.FastToUpper() != b.FastToUpper()))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Add only the transformed variants that are found in the text (the same variants as <see cref="AddTransforms"/> adds, without the ones that can't be found).
        /// A string tree finds the same strings in the text with and without the variants that aren't in the text, so the template is the same.
        /// Only done when the result (including the errors for strings with clashing variants) is known to be the same:
        /// the strings must have different texts after the transform position, and case insensitive strings must be ASCII.
        /// </summary>
        /// <returns>False if nothing was done (all variants must be added)</returns>
        static bool TryAddUsedTransforms(ref KeyMatcher tree, Dictionary<String, Tuple<String, Func<String, String>>> replaces, IEnumerable<String> replace, bool caseInSensitive, String text)
        {
            if (!(caseInSensitive ? TransformScan.IgnoreCase : TransformScan.Ordinal))
                return false;
            if (!replaces.TryGetAlternateLookup<ReadOnlySpan<Char>>(out var added))
                return false;
            if (!replace.TryGetNonEnumeratedCount(out var count))
                return false;
            if (count == 0)
                return true;
            var strings = ArrayPool<String>.Shared.Rent(count);
            var splits = ArrayPool<int>.Shared.Rent(count);
            int n = 0;
            try
            {
                //  The strings that have variants and the position of the transform prefix (the first letter or digit).
                //  The chars before the prefix (last) and after the prefix (first) as bits (128 ASCII chars), to quickly skip most prefix chars in the text
                ulong before0 = 0, before1 = 0, after0 = 0, after1 = 0;
                bool useBefore = true;
                bool useAfter = true;
                int maxLen = 0;
                foreach (var x in replace)
                {
                    var l = x.Length;
                    int k = -1;
                    for (int i = 0; i < l; ++i)
                    {
                        var c = x[i];
                        if (caseInSensitive && (c >= 128))
                            return false;
                        if ((k < 0) && Char.IsLetterOrDigit(c))
                        {
                            k = i;
                            if (!caseInSensitive)
                                break;
                        }
                    }
                    if (k < 0)
                        continue;
                    if (n >= count)
                        return false;
                    strings[n] = x;
                    splits[n] = k;
                    ++n;
                    if (l > maxLen)
                        maxLen = l;
                    var a = caseInSensitive ? x[k].FastToUpper() : x[k];
                    if (a < 64)
                        after0 |= 1UL << a;
                    else if (a < 128)
                        after1 |= 1UL << (a - 64);
                    else
                        useAfter = false;
                    if (k == 0)
                    {
                        useBefore = false;
                    }
                    else
                    {
                        var b = caseInSensitive ? x[k - 1].FastToUpper() : x[k - 1];
                        if (b < 64)
                            before0 |= 1UL << b;
                        else if (b < 128)
                            before1 |= 1UL << (b - 64);
                        else
                            useBefore = false;
                    }
                }
                if (n == 0)
                    return true;
                //  Two strings with the same text after the prefix can have the same variant (an error), or a variant that is another string
                if (n <= 24)
                {
                    for (int i = 1; i < n; ++i)
                    {
                        var a = strings[i].AsSpan(splits[i]);
                        for (int j = 0; j < i; ++j)
                        {
                            var b = strings[j].AsSpan(splits[j]);
                            if ((a.Length == b.Length) && TreeEquals(a, b, caseInSensitive))
                                return false;
                        }
                    }
                }
                else
                {
                    var posts = new HashSet<String>(n, caseInSensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    for (int i = 0; i < n; ++i)
                    {
                        if (!posts.Add(strings[i].Substring(splits[i])))
                            return false;
                    }
                }
                //  Every transform prefix char in the text: is it a prefix (one or two chars) that is inside one of the strings?
                var span = text.AsSpan();
                var len = span.Length;
                var chars = TransformScan.Chars;
                var fmt = TransformsLookup;
                Span<Char> variant = stackalloc Char[258];
                if ((maxLen + 2) > variant.Length)
                    variant = new Char[maxLen + 2];
                int pos = 0;
                while (pos < len)
                {
                    var h = span.Slice(pos).IndexOfAny(chars);
                    if (h < 0)
                        break;
                    pos += h;
                    var at = pos;
                    ++pos;
                    if (useBefore)
                    {
                        if (at == 0)
                            continue;
                        var b = caseInSensitive ? span[at - 1].FastToUpper() : span[at - 1];
                        if ((b >= 128) || (((b < 64 ? before0 >> b : before1 >> (b - 64)) & 1) == 0))
                            continue;
                    }
                    for (int tl = 1; tl <= 2; ++tl)
                    {
                        //  At least one char after the prefix
                        if ((at + tl) >= len)
                            break;
                        if (useAfter)
                        {
                            var a = caseInSensitive ? span[at + tl].FastToUpper() : span[at + tl];
                            if ((a >= 128) || (((a < 64 ? after0 >> a : after1 >> (a - 64)) & 1) == 0))
                                continue;
                        }
                        var prefix = span.Slice(at, tl);
                        if (!fmt.TryGetValue(prefix, out var func))
                            continue;
                        var postAt = at + tl;
                        for (int i = 0; i < n; ++i)
                        {
                            var x = strings[i];
                            var k = splits[i];
                            var pl = x.Length - k;
                            if ((k > at) || ((len - postAt) < pl))
                                continue;
                            if (!TreeEquals(span.Slice(postAt, pl), x.AsSpan(k), caseInSensitive))
                                continue;
                            if (!TreeEquals(span.Slice(at - k, k), x.AsSpan(0, k), caseInSensitive))
                                continue;
                            //  The variant: the string with the prefix inserted
                            var v = variant.Slice(0, x.Length + tl);
                            x.AsSpan(0, k).CopyTo(v);
                            prefix.CopyTo(v.Slice(k));
                            x.AsSpan(k).CopyTo(v.Slice(k + tl));
                            if (added.ContainsKey(v))
                                continue;
                            var vn = new String(v);
                            tree.Add(vn);
                            replaces[vn] = Tuple.Create(x, func);
                        }
                    }
                }
                return true;
            }
            finally
            {
                Array.Clear(strings, 0, n);
                ArrayPool<String>.Shared.Return(strings);
                ArrayPool<int>.Shared.Return(splits);
            }
        }


        /// <summary>
        /// A part of the template: some static text or an occurrence of a variable
        /// </summary>
        readonly struct Block
        {
#if DEBUG
            public override string ToString() => Slot < 0 ? ("Text of length " + Count) : ("Variable " + Slot);
#endif//DEBUG

            /// <summary>
            /// The position in the template
            /// </summary>
            public readonly int Start;
            /// <summary>
            /// The length in the template
            /// </summary>
            public readonly int Count;
            /// <summary>
            /// The index of the variable in <see cref="Slots"/> (while parsing: the order of the first occurrence of the variable), -1 for static text
            /// </summary>
            public readonly int Slot;

            public Block(int start, int count, int slot)
            {
                Start = start;
                Count = count;
                Slot = slot;
            }
        }

        readonly int StaticLen;

        readonly Block[] Blocks;

        /// <summary>
        /// The variable names passed to the value provider, once each (ordinal): the names used by the transformed variables, then the untransformed variables (in <see cref="Slots"/> order)
        /// </summary>
        readonly String[] Lookups;

        /// <summary>
        /// How to compute the value of each variable (in the order that a frozen dictionary of the variable keys enumerates them)
        /// </summary>
        readonly Slot[] Slots;

        /// <summary>
        /// How to compute the value of a variable
        /// </summary>
        readonly struct Slot
        {
            public Slot(int lookup, Func<String, String> transform, String transformDefault, int count, String def, int tokenLen)
            {
                Lookup = lookup;
                Transform = transform;
                TransformDefault = transformDefault;
                Count = count;
                Default = def;
                TokenLen = tokenLen;
            }
            /// <summary>
            /// The index of the value in <see cref="Lookups"/>, -1 if the value is always unresolved (null)
            /// </summary>
            public readonly int Lookup;
            /// <summary>
            /// The transform to apply to the value, null if the variable isn't transformed
            /// </summary>
            public readonly Func<String, String> Transform;
            /// <summary>
            /// The value to transform if the variable is unresolved (the default of the dictionary constructor, or the variable name)
            /// </summary>
            public readonly String TransformDefault;
            /// <summary>
            /// The number of occurrences of the variable
            /// </summary>
            public readonly int Count;
            /// <summary>
            /// The default value (dictionary constructor)
            /// </summary>
            public readonly String Default;
            /// <summary>
            /// The total length of the variable tokens (written as is if the variable is unresolved)
            /// </summary>
            public readonly int TokenLen;
        }

        /// <summary>
        /// The state of <see cref="Build(Span{char}, ReadOnlySpan{String})"/>
        /// </summary>
        readonly ref struct BuildState
        {
            public BuildState(TextTemplate template, ReadOnlySpan<String> values)
            {
                Template = template;
                Values = values;
            }
            public readonly TextTemplate Template;
            /// <summary>
            /// The values computed by <see cref="Resolve{TState}(Span{String}, TState, Func{TState, string, string})"/>
            /// </summary>
            public readonly ReadOnlySpan<String> Values;
        }

        /// <summary>
        /// Write the text
        /// </summary>
        /// <param name="dest">The text, must have the length returned by <see cref="Resolve{TState}(Span{String}, TState, Func{TState, string, string})"/></param>
        /// <param name="values">The resolved values</param>
        void Build(Span<Char> dest, ReadOnlySpan<String> values)
        {
            var blocks = Blocks;
            var temp = Template.AsSpan();
            //  The value to write for each slot
            values = values.Slice(Lookups.Length);
            int offset = 0;
            for (int i = 0; i < blocks.Length; ++i)
            {
                ref readonly var block = ref blocks[i];
                var slot = block.Slot;
                if (slot >= 0)
                {
                    var val = values[slot];
                    //  Unresolved: left as is (the original text)
                    if (val != null)
                    {
                        val.CopyTo(dest.Slice(offset));
                        offset += val.Length;
                        continue;
                    }
                }
                var l = block.Count;
                temp.Slice(block.Start, l).CopyTo(dest.Slice(offset));
                offset += l;
            }
        }

        void Append(StringBuilder sb, ReadOnlySpan<String> values)
        {
            var blocks = Blocks;
            var temp = Template;
            //  The value to write for each slot
            values = values.Slice(Lookups.Length);
            for (int i = 0; i < blocks.Length; ++i)
            {
                ref readonly var block = ref blocks[i];
                var slot = block.Slot;
                if (slot >= 0)
                {
                    var val = values[slot];
                    //  Unresolved: left as is (the original text)
                    if (val != null)
                    {
                        sb.Append(val);
                        continue;
                    }
                }
                sb.Append(temp, block.Start, block.Count);
            }
        }



    }




}
