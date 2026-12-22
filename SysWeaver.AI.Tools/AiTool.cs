using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SysWeaver.Net;
using SysWeaver.Serialization;

namespace SysWeaver.AI
{
    /// <summary>
    /// An API agnostic function definition, as described to the AI model.
    /// </summary>
    public sealed class AiToolFunction
    {
        /// <inheritdoc />
        public override string ToString() => FunctionName;

        /// <summary>
        /// Create a function definition
        /// </summary>
        /// <param name="functionName">The name of the function</param>
        /// <param name="functionDescription">The description of the function</param>
        /// <param name="functionParameters">The JSON schema of the parameters, or null if none</param>
        /// <param name="functionSchemaIsStrict">If the schema should be strictly followed, null for the API default</param>
        public AiToolFunction(String functionName, String functionDescription, BinaryData functionParameters, bool? functionSchemaIsStrict = null)
        {
            FunctionName = functionName;
            FunctionDescription = functionDescription;
            FunctionParameters = functionParameters;
            FunctionSchemaIsStrict = functionSchemaIsStrict;
        }

        /// <summary>
        /// The name of the function
        /// </summary>
        public readonly String FunctionName;

        /// <summary>
        /// The description of the function (as sent to the AI model)
        /// </summary>
        public readonly String FunctionDescription;

        /// <summary>
        /// The JSON schema of the function parameters (an object), or null if the function takes no parameters
        /// </summary>
        public readonly BinaryData FunctionParameters;

        /// <summary>
        /// If the JSON schema should be strictly followed, null for the API default
        /// </summary>
        public readonly bool? FunctionSchemaIsStrict;

        /// <summary>
        /// Get (or create and cache) an API specific representation of this function.
        /// </summary>
        /// <typeparam name="T">The API specific type</typeparam>
        /// <param name="create">Function used to create the API specific representation</param>
        /// <returns>The API specific representation</returns>
        public T GetApiTool<T>(Func<AiToolFunction, T> create) where T : class
        {
            //  The cached case without a closure (the factory used this instance: a new delegate per call, and the tools are converted per model request)
            if (ApiTools.TryGetValue(typeof(T), out var v))
                return (T)v;
            return (T)ApiTools.GetOrAdd(typeof(T), static (_, s) => s.create(s.self), (self: this, create));
        }

        readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Object> ApiTools = new();
    }

    /// <summary>
    /// A tool (function) that an AI model can call, backed by an API end point
    /// </summary>
    public sealed class AiTool
    {
        /// <inheritdoc />
        public override string ToString() => Name;

        /// <summary>
        /// The API agnostic function definition sent to the AI model
        /// </summary>
        public readonly AiToolFunction Tool;

        /// <summary>
        /// The name of the tool
        /// </summary>
        public readonly String Name;

        /// <summary>
        /// The description of the tool
        /// </summary>
        public readonly String Desc;

        /// <summary>
        /// The type of the argument, or null if the tool has no argument
        /// </summary>
        public readonly Type Arg;

        /// <summary>
        /// The name of the argument
        /// </summary>
        public readonly String ArgName;

        /// <summary>
        /// The description of the argument
        /// </summary>
        public readonly String ArgDesc;

        /// <summary>
        /// The type of the return value, or null if none
        /// </summary>
        public readonly Type Ret;

        /// <summary>
        /// The description of the return value
        /// </summary>
        public readonly String RetDesc;

        /// <summary>
        /// The auth required to use the tool
        /// </summary>
        public readonly IReadOnlyList<String> Auth;

        /// <summary>
        /// The icon of the tool
        /// </summary>
        public readonly String Icon;

        /// <summary>
        /// The url of the REST API of the tool
        /// </summary>
        public readonly String Api;

        /// <summary>
        /// True if the tool is defined (and executed) by a caller (see <see cref="CreateExternal"/>), it can't be invoked
        /// </summary>
        public readonly bool IsExternal;

        static readonly ISerializerType JsonSer = SerManager.Get("json");

        /// <summary>
        /// The API serialization parameters used by tools (json in and out)
        /// </summary>
        public static readonly ApiIoParams IoParams = new ApiIoParams([JsonSer], [JsonSer], JsonSer, JsonSer);


        /// <summary>
        /// Create a tool
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <param name="endPoint">The end point the tool calls</param>
        /// <param name="tool">The function definition</param>
        /// <param name="exposeApi">If true, the REST API url is exposed</param>
        /// <returns>The tool</returns>
        public static AiTool Create(String name, IApiHttpServerEndPoint endPoint, AiToolFunction tool, bool exposeApi = false)
            => new AiTool(name, endPoint, tool, exposeApi);

        /// <summary>
        /// Check if a method should be used as a tool (have an AiToolAttribute or an OpenAiUseAttribute)
        /// </summary>
        /// <param name="method">The method</param>
        /// <returns>True if the method is a tool</returns>
        public static bool IsTool(MethodInfo method)
            => (method.GetCustomAttribute<AiToolAttribute>() != null) || (method.GetCustomAttribute<AiUseAttribute>()?.Use ?? false);

        /// <summary>
        /// Get all tool methods (have an AiToolAttribute or an OpenAiUseAttribute) of a type, including private methods declared in base types
        /// </summary>
        /// <param name="type">The type</param>
        /// <returns>The tool methods</returns>
        public static IEnumerable<MethodInfo> GetToolMethods(Type type)
        {
            HashSet<MethodInfo> seen = new();
            for (var t = type; t != null; t = t.BaseType)
            {
                foreach (var mm in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    //  Overridden methods are only returned once (the most derived)
                    if (!seen.Add(mm.GetBaseDefinition()))
                        continue;
                    if (IsTool(mm))
                        yield return mm;
                }
            }
        }

        /// <summary>
        /// Get the name of a tool (as seen by the AI), uses the AiToolPrefixAttribute and the AiToolNameAttribute
        /// </summary>
        /// <param name="method">The method</param>
        /// <returns>The name of the tool</returns>
        public static String GetToolName(MethodInfo method)
        {
            var type = method.DeclaringType;
            var prefix = type.GetCustomAttribute<AiToolPrefixAttribute>(true)?.ToolPrefix ?? type.Name;
            var name = method.GetCustomAttribute<AiToolNameAttribute>(true)?.ToolName;
            if (String.IsNullOrEmpty(name))
                name = "{0}{1}";
            name = String.Format(name, prefix, method.Name);
            return name;
        }

        /// <summary>
        /// Create a tool from an end point, the function description and parameter schema is created from the end point (and the XML documentation)
        /// </summary>
        /// <param name="fn">The name of the tool</param>
        /// <param name="a">The end point</param>
        /// <param name="exposeApi">If true, the REST API url is added to the description</param>
        /// <returns>A tool</returns>
        public static AiTool FromEndPoint(String fn, IApiHttpServerEndPoint a, bool exposeApi = true)
        {
            a.GetDesc(out var argType, out var retType, out var methodDesc, out var argDesc, out var retDesc, out var argName);
            methodDesc = JsonSchema.Unindent(methodDesc);
            retDesc = JsonSchema.Unindent(retDesc);
            BinaryData p = null;
            if (argType != null)
                p = JsonSchemaCache.GetBinaryDataParam(argType, argName, false, argDesc);
            if (retType != null)
            {
                bool isArray = retType.IsArray;
                String prefix = "A ";
                if (isArray)
                {
                    retType = retType.GetElementType();
                    prefix = "An array of ";
                }
                if (JsonSchema.TryGetPrim(retType, out var jtype))
                {
                    //  (a documented text says what it is)
                    var type = String.Concat(prefix, jtype.Split('|')[0]);
                    if (String.IsNullOrEmpty(retDesc))
                        retDesc = type;
                    else if (isArray || (retType != typeof(String)))
                        retDesc = String.Concat(Sentence(retDesc), " ", type);
                }
                else
                {
                    var used = (methodDesc?.Length ?? 0) + (retDesc?.Length ?? 0) + ReturnsHeader.Length + 16;
                    var shape = JsonSchema.ToShortText(JsonSchema.Get(retType, true), (exposeApi ? 900 : MaxDescription) - used);
                    retDesc = String.Concat(String.IsNullOrEmpty(retDesc) ? "" : Sentence(retDesc) + " ", "Json: ", isArray ? "[" + shape + "]" : shape);
                }
                retDesc = String.Concat(ReturnsHeader, retDesc);
                methodDesc = String.IsNullOrEmpty(methodDesc) ? retDesc : String.Concat(Sentence(methodDesc), "\n", retDesc);
            }
            if (exposeApi)
            {
                var api = a.Uri;
                if (api != null)
                {
                    methodDesc = methodDesc.Trim().LimitLength(900, "");
                    methodDesc = String.Concat(methodDesc, "\n\n### REST API  \n" + api + "  \n");
                }
            }
            var ct = new AiToolFunction(fn, methodDesc.Trim().LimitLength(MaxDescription, ""), p, false);
            return Create(fn, a, ct, exposeApi);
        }

        /// <summary>
        /// The most characters of a tool's description (an API limit)
        /// </summary>
        const int MaxDescription = 1024;

        /// <summary>
        /// The header of the return value in a tool's description
        /// </summary>
        const String ReturnsHeader = "## Tool returns\n";

        /// <summary>
        /// A text that ends a sentence (a '.' is added unless it ends with one, or with '!', '?' or ':')
        /// </summary>
        static String Sentence(String text)
        {
            text = text.TrimEnd();
            if (text.Length <= 0)
                return text;
            var c = text[text.Length - 1];
            return (c == '.') || (c == '!') || (c == '?') || (c == ':') ? text : text + ".";
        }

        /// <summary>
        /// Create a tool from a method
        /// </summary>
        /// <param name="instance">Object instance (null for static methods)</param>
        /// <param name="method">The method</param>
        /// <param name="fn">Optional function name, default is computed using GetToolName</param>
        /// <param name="perfMonitor">An optional performance monitor</param>
        /// <param name="defaultAuth">The default auth to use if there is no WebApiAuthAttribute on the method</param>
        /// <param name="defaultCachedCompression">The default compression when there is no WebApiCompressionAttribute on the method</param>
        /// <param name="defaultCompression">The default compression for uncached cached methods when there is no WebApiCompressionAttribute on the method</param>
        /// <param name="locationPrefix">The location prefix</param>
        /// <returns>A tool</returns>
        public static AiTool FromMethod(Object instance, MethodInfo method, String fn = null, PerfMonitor perfMonitor = null, String defaultAuth = ApiHttpEntry.DefaultAuth, String defaultCachedCompression = ApiHttpEntry.DefaultCachedCompression, String defaultCompression = ApiHttpEntry.DefaultCompression, String locationPrefix = ApiHttpEntry.DefaultLocationPrefix)
        {
            fn = String.IsNullOrEmpty(fn) ? GetToolName(method) : fn;
            var endPoint = ApiHttpEntry.Create(IoParams, instance, method, fn, perfMonitor, defaultAuth, defaultCachedCompression, defaultCompression, locationPrefix);
            return FromEndPoint(fn, endPoint, false);
        }

        /// <summary>
        /// Create a tool that is defined (and executed) by a caller, used to describe the tool to the model only (it can't be invoked)
        /// </summary>
        /// <param name="tool">The function definition</param>
        /// <returns>A tool</returns>
        public static AiTool CreateExternal(AiToolFunction tool)
            => new AiTool(tool);

        AiTool(AiToolFunction tool)
        {
            Name = tool.FunctionName;
            Tool = tool;
            Desc = tool.FunctionDescription;
            Icon = "";
            IsExternal = true;
            Invoke = (p, request) => throw new NotSupportedException("The tool " + Name.ToQuoted() + " is defined by the caller and can't be invoked");
        }

        AiTool(String name, IApiHttpServerEndPoint endPoint, AiToolFunction tool, bool exposeApi)
        {
            Auth = endPoint.Auth;
            Name = name;
            Tool = tool;
            endPoint.GetDesc(out var arg, out var ret, out var md, out var ad, out var rd, out var an);
            if (exposeApi)
                Api = endPoint.Uri;
            Desc = JsonSchema.Unindent(md);
            Arg = arg;
            ArgName = an;
            ArgDesc = ad;
            Ret = ret;
            RetDesc = rd;
            var attr = endPoint.MethodInfo.GetCustomAttribute<AiToolAttribute>(true);
            Icon = attr?.Icon ?? "";
            var trim = IsObject(ret);
            if (arg != null)
            {
                var members = IsObject(arg) && !arg.IsArray ? arg.GetMembers(BindingFlags.Public | BindingFlags.Instance).Where(x => x is FieldInfo or PropertyInfo).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
                Invoke = async (p, request) =>
                {
                    Byte[] mem = null;
                    if (p != null)
                    {
                        var src = p.ToString();
                        if ((members != null) && Unwrapped(src, an, members))
                            src = String.Concat("{\"x\":", src, "}");
                        var i = src.IndexOf(':');
                        if (i > 0)
                        {
                            src = src.Substring(i + 1, src.Length - 2 - i);
                            mem = Encoding.UTF8.GetBytes(src);
                            if (mem.Length <= 0)
                                mem = null;
                        }
                    }
                    var res = await endPoint.InvokeAsync(request, mem).ConfigureAwait(false);
                    return ResultText(res, trim);
                };
            }else
            {
                Invoke = async (p, request) =>
                {
                    var res = await endPoint.InvokeAsync(request, null).ConfigureAwait(false);
                    return ResultText(res, trim);
                };

            }
        }

        /// <summary>
        /// True if the AI gave the members of the argument's object without the object around them ({"Url": ..} for {"args": {"Url": ..}})
        /// </summary>
        static bool Unwrapped(String json, String argName, HashSet<String> members)
        {
            if (!json.AsSpan().TrimStart().StartsWith("{"))
                return false;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var any = false;
                foreach (var x in doc.RootElement.EnumerateObject())
                {
                    if (!members.Contains(x.Name) || (x.NameEquals(argName ?? "") && (x.Value.ValueKind == JsonValueKind.Object)))
                        return false;
                    any = true;
                }
                return any;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// True if a return type is written as a json object (or an array of them): a type of ours, not a primitive, raw data or a type of the runtime
        /// </summary>
        static bool IsObject(Type type)
        {
            if (type == null)
                return false;
            if (type.IsArray)
                type = type.GetElementType();
            return !type.IsEnum && !JsonSchema.TryGetPrim(type, out _) && !(type.Namespace ?? "").StartsWith("System", StringComparison.Ordinal);
        }

        /// <summary>
        /// The text of a result as the model gets it: the members of an object that are null are left out (the conversation is sent with every request, they tell nothing)
        /// </summary>
        /// <param name="data">The json that the end point wrote</param>
        /// <param name="trim">True for an object</param>
        static String ResultText(ReadOnlyMemory<Byte> data, bool trim)
        {
            if (trim && (data.Length > 0) && (data.Span.IndexOf("null"u8) >= 0))
            {
                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var buf = new System.Buffers.ArrayBufferWriter<Byte>(data.Length);
                    using (var w = new Utf8JsonWriter(buf, TrimOptions))
                        WriteTrimmed(w, doc.RootElement);
                    data = buf.WrittenMemory;
                }
                catch (JsonException)
                {
                    //  (not json: as it is)
                }
            }
            return Encoding.UTF8.GetString(data.Span);
        }

        static readonly JsonWriterOptions TrimOptions = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        static void WriteTrimmed(Utf8JsonWriter w, JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.Null)
                        continue;
                    w.WritePropertyName(p.Name);
                    WriteTrimmed(w, p.Value);
                }
                w.WriteEndObject();
                return;
            }
            if (e.ValueKind == JsonValueKind.Array)
            {
                //  (the places of an array's items tell something: a null stays)
                w.WriteStartArray();
                foreach (var x in e.EnumerateArray())
                    WriteTrimmed(w, x);
                w.WriteEndArray();
                return;
            }
            e.WriteTo(w);
        }

        /// <summary>
        /// Invoke the tool, the first argument is the function arguments as supplied by the AI (a json object with a single property)
        /// </summary>
        public readonly Func<BinaryData, HttpServerRequest, Task<String>> Invoke;
    }

}
