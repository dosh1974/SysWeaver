using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;


using SysWeaver.Auth;
using SysWeaver.Compression;
using SysWeaver.Docs;
using SysWeaver.MicroService;
using SysWeaver.Translation;

namespace SysWeaver.Net
{
    



    /// <summary>
    /// A web API end point: an HTTP request handler bound to a single method on a service instance.
    /// Created through <see cref="Create"/>, normally by <see cref="ApiHttpServerModule"/> for every <c>[WebApi]</c> method it discovers.
    /// </summary>
    /// <remarks>
    /// The method may take zero or one argument, optionally followed by a trailing <see cref="HttpServerRequest"/> context parameter
    /// (or <see cref="SysWeaver.Auth.IAuthorizedRequest"/>, for services that can't reference the http server), and may return void, a value, <see cref="Task"/>/<see cref="Task{TResult}"/> or <see cref="ValueTask"/>/<see cref="ValueTask{TResult}"/>.
    /// A strongly typed invoker is compiled (via expression trees) for GET and POST at creation time.
    /// GET reads the argument from the query string using <see cref="ApiIoParams"/>, POST reads it from the request body
    /// (decompressed according to <c>Content-Encoding</c> and deserialized according to <c>Content-Type</c>).
    /// Results are serialized according to the <c>Accept</c> header, unless the method is marked with <see cref="WebApiRawAttribute"/> and returns <see cref="ReadOnlyMemory{T}"/> of bytes.
    /// Authorization, rate limiting and caching are not performed by this class: <see cref="HttpServerBase"/> uses <see cref="Auth"/>,
    /// <see cref="ServiceRateLimiter"/>, <see cref="SessionRateLimiter(HttpSession)"/>, <see cref="RequestCacheDuration"/> and <see cref="GetCacheKey(HttpServerRequest)"/> before invoking it.
    /// Instances are immutable after creation and thread safe.
    /// </remarks>
    public sealed partial class ApiHttpEntry : IHttpRequestHandler, IApiHttpServerEndPoint
    {
        
        /// <summary>
        /// Default required auth tokens for methods without a <see cref="WebApiAuthAttribute"/>, null means no authorization is required.
        /// </summary>
        public const String DefaultAuth = null;
        /// <summary>
        /// Default compression preference for methods with a positive (global) request cache duration, favours ratio since the result is compressed once and reused.
        /// </summary>
        public const String DefaultCachedCompression = WebDefaults.CachedCompression;
        /// <summary>
        /// Default compression preference for uncached (or per session cached) methods, favours speed.
        /// </summary>
        public const String DefaultCompression = WebDefaults.DynamicCompression;
        /// <summary>
        /// Default prefix of the <see cref="Location"/> text.
        /// </summary>
        public const String DefaultLocationPrefix = "[API] ";



        /// <summary>
        /// Optional filter applied to the input value before it is audited (from <see cref="WebApiAuditFilterParamsAttribute"/>), used to hide sensitive data. Null if not specified.
        /// </summary>
        internal readonly Func<long, HttpServerRequest, Object, Object> FilterAuditParams;
        /// <summary>
        /// Optional filter applied to the return value before it is audited (from <see cref="WebApiAuditFilterReturnAttribute"/>). Null if not specified.
        /// </summary>
        internal readonly Func<long, HttpServerRequest, Object, Object> FilterAuditReturn;

        /// <summary>
        /// Audit callback invoked with the deserialized input before the method is called. Null unless the method has a <see cref="WebApiAuditAttribute"/>.
        /// </summary>
        internal readonly Action<long, HttpServerRequest, ApiHttpEntry, Object> OnStart;
        /// <summary>
        /// Audit callback invoked with the (unserialized) result after a successful call. Null unless the method is audited.
        /// </summary>
        internal readonly Action<long, HttpServerRequest, ApiHttpEntry, Object> OnEnd;
        /// <summary>
        /// Audit callback invoked when the method (or result encoding) throws. Null unless the method is audited.
        /// </summary>
        internal readonly Action<long, HttpServerRequest, ApiHttpEntry, Exception> OnException;

        static readonly ParameterExpression ValId = Expression.Parameter(typeof(long), "id");
        static readonly ParameterExpression ValRequest = Expression.Parameter(typeof(HttpServerRequest), "request");
        static readonly ParameterExpression ValValue = Expression.Parameter(typeof(Object), "value");


        /// <summary>
        /// Compile a delegate calling an audit filter method declared on the service type.
        /// </summary>
        /// <param name="o">The service instance (used for instance methods).</param>
        /// <param name="methodName">Name of a static or instance method with the signature <c>Object (long, HttpServerRequest, Object)</c> or <c>Object (long, Object)</c>.</param>
        /// <param name="filterType">Text used in the error message.</param>
        /// <returns>A delegate invoking the filter.</returns>
        /// <exception cref="Exception">No method with a matching name and signature was found.</exception>
        static Func<long, HttpServerRequest, Object, Object>  BuildFilter(Object o, String methodName, String filterType = "input")
        {
            var valId = ValId;
            var valRequest = ValRequest;
            var valValue = ValValue;
            var ot = o.GetType();
            Expression prog;
            var filterM = ot.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
                [typeof(long), typeof(HttpServerRequest), typeof(Object)]);
            if (filterM == null)
            {
                filterM = ot.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
                [typeof(long), typeof(Object)]);
                if (filterM == null)
                    throw new Exception("The audit " + filterType + " method named " + methodName.ToQuoted() + " is not found in the type " + ot.FullName.ToQuoted());
                if (filterM.IsStatic)
                    prog = Expression.Call(filterM, valId, valValue);
                else
                    prog = Expression.Call(Expression.Constant(o, ot), filterM, valId, valValue);
            }
            else
            {
                if (filterM.IsStatic)
                    prog = Expression.Call(filterM, valId, valRequest, valValue);
                else
                    prog = Expression.Call(Expression.Constant(o, ot), filterM, valId, valRequest, valValue);

            }
            return Expression.Lambda<Func<long, HttpServerRequest, Object, Object>>(prog, valId, valRequest, valValue).Compile();
        }

        /// <summary>
        /// Make the delegate that calls the API method on the service instance.
        /// </summary>
        /// <param name="ft">The delegate type: the parameters of the invoker (the input and / or the request) and the return type of the method</param>
        /// <param name="o">The service instance</param>
        /// <param name="objExp">The service instance as an expression</param>
        /// <param name="method">The API method</param>
        /// <param name="args">The parameters of the delegate as expressions (only used when a delegate can't be bound to the method)</param>
        /// <returns>A delegate of the type <paramref name="ft"/></returns>
        /// <remarks>
        /// The delegate is bound directly to the method (no code is generated, the call is as fast as a direct call and nothing is compiled at the first request).
        /// A virtual or interface method is resolved for the type of the instance, as a call would.
        /// What can't be bound that way is compiled from an expression, as before: a value type instance (the expression calls a copy), and whatever fails
        /// (a static method, a signature that doesn't fit), so that the exceptions are the same.
        /// </remarks>
        /// <exception cref="ArgumentException">The method can't be called on the instance with these parameters</exception>
        static Delegate MakeCall(Type ft, Object o, ConstantExpression objExp, MethodInfo method, params ParameterExpression[] args)
        {
            if ((o != null) && (!method.IsStatic) && (!o.GetType().IsValueType))
            {
                try
                {
                    var d = Delegate.CreateDelegate(ft, o, method, false);
                    if (d != null)
                        return d;
                }
                catch
                {
                }
            }
            return Expression.Lambda(ft, Expression.Call(objExp, method, args), args).Compile();
        }

        /// <summary>
        /// All attributes of a method or a type (inherited ones included), read once: every lookup of one attribute type reads all the attribute records of the member again.
        /// </summary>
        /// <param name="member">The method or the type</param>
        /// <returns>The attributes, null if they can't all be created (an attribute that isn't one of ours throws): the attributes are then looked up one type at a time, as before</returns>
        static Attribute[] ReadAttributes(MemberInfo member)
        {
            try
            {
                return member.GetCustomAttributes(typeof(Attribute), true) as Attribute[];
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The attributes of the types that declare API methods (the settings of a method fall back to them), read once per type.
        /// The entries don't keep the type alive.
        /// </summary>
        static readonly ConditionalWeakTable<Type, Attribute[]> TypeAttributes = new ConditionalWeakTable<Type, Attribute[]>();

        static readonly Attribute[] NoAttributes = [];

        /// <summary>
        /// The attributes of a type that declares API methods, see <see cref="ReadAttributes"/>
        /// </summary>
        static Attribute[] ReadTypeAttributes(Type type)
        {
            var t = TypeAttributes;
            if (t.TryGetValue(type, out var all))
                return ReferenceEquals(all, NoAttributes) ? null : all;
            all = ReadAttributes(type);
            //  (a table can't hold null: "can't be read at once" is stored as the empty instance, a type without attributes has an array of its own)
            t.TryAdd(type, all ?? NoAttributes);
            return all;
        }

        /// <summary>
        /// The same as <c>member.GetCustomAttribute&lt;T&gt;(true)</c>, found in the attributes that are already read
        /// </summary>
        /// <typeparam name="T">The type of the attribute</typeparam>
        /// <param name="all">The attributes of the member (<see cref="ReadAttributes"/>), null to look it up</param>
        /// <param name="member">The method or the type</param>
        /// <returns>The attribute, null if the member doesn't have it</returns>
        /// <exception cref="AmbiguousMatchException">The member has more than one attribute of the type</exception>
        static T FindAttribute<T>(Attribute[] all, MemberInfo member) where T : Attribute
        {
            if (all == null)
                return member.GetCustomAttribute<T>(true);
            T found = null;
            foreach (var a in all)
            {
                if (a is not T t)
                    continue;
                //  More than one: the lookup throws, as before
                if (found != null)
                    return member.GetCustomAttribute<T>(true);
                found = t;
            }
            return found;
        }

        /// <summary>
        /// The serializers used to read input and write output.
        /// </summary>
        public readonly ApiIoParams IoParams;

        /// <summary>
        /// Create an API end point for a method.
        /// </summary>
        /// <param name="ioParams">The serializers to use for input and output.</param>
        /// <param name="o">The instance to invoke the method on (must not be null, static methods are not supported).</param>
        /// <param name="method">The method to expose. It may take zero or one parameter, optionally followed by a <see cref="HttpServerRequest"/> parameter.</param>
        /// <param name="url">The local url of the end point, also used as the rate limiter key and in perf monitoring keys.</param>
        /// <param name="perfMonitor">Optional performance monitor, every call is tracked as <c>&quot;url [GET]&quot;</c> or <c>&quot;url [POST]&quot;</c>.</param>
        /// <param name="defaultAuth">Required auth tokens if neither the method nor the declaring type has a <see cref="WebApiAuthAttribute"/>.</param>
        /// <param name="defaultCachedCompression">Compression preference used when the method has a positive request cache duration.</param>
        /// <param name="defaultCompression">Compression preference used otherwise.</param>
        /// <param name="locationPrefix">Prefix for the <see cref="Location"/> text.</param>
        /// <param name="onStart">Audit start callback, ignored unless the method has a <see cref="WebApiAuditAttribute"/>.</param>
        /// <param name="onEnd">Audit end callback, ignored unless the method is audited.</param>
        /// <param name="onException">Audit exception callback, ignored unless the method is audited.</param>
        /// <returns>The new end point.</returns>
        /// <remarks>
        /// Settings are read from attributes on the method, falling back to the declaring type: <see cref="WebApiAuthAttribute"/>, <see cref="WebApiClientCacheAttribute"/>,
        /// <see cref="WebApiRequestCacheAttribute"/> (stored negated, i.e. per session, when auto detect is used and the method takes a request context),
        /// <see cref="WebApiCompressionAttribute"/>. Rate limiting (<see cref="WebApiServiceRateLimitAttribute"/>, <see cref="WebApiSessionRateLimitAttribute"/>),
        /// auditing and <see cref="WebApiRawAttribute"/> are read from the method only.
        /// If <paramref name="o"/> implements <see cref="IRunTimeWebApiAuth"/>, an entry in <see cref="IRunTimeWebApiAuth.MethodAuths"/> for the method name (or <c>&quot;*&quot;</c>) overrides any attribute.
        /// Compiles expression trees, so this is relatively expensive and intended to be called once per method.
        /// </remarks>
        /// <exception cref="Exception">Unknown pre-compression decoder or audit filter method not found.</exception>
        /// <exception cref="ArgumentException">The method signature isn't supported (e.g. more than one input parameter).</exception>
        public static ApiHttpEntry Create(ApiIoParams ioParams, Object o, MethodInfo method, String url, 
            PerfMonitor perfMonitor = null, 
            String defaultAuth = DefaultAuth, 
            String defaultCachedCompression = DefaultCachedCompression, 
            String defaultCompression = DefaultCompression, 
            String locationPrefix = DefaultLocationPrefix,
            Action<long, HttpServerRequest, ApiHttpEntry, Object> onStart = null,
            Action<long, HttpServerRequest, ApiHttpEntry, Object> onEnd = null,
            Action<long, HttpServerRequest, ApiHttpEntry, Exception> onException = null
            )
        {
            //  Determine paramaters type
            var p = method.GetParameters();
            var pl = p.Length;
#if DEBUG
            foreach (var x in p)
            {
                if (x.IsOut)
                    throw new Exception("Methods with out paramaters may not be used! Found in method \"" + method + "\"");
            }
#endif//DEBUG
            bool hasContext = false;
            if (pl > 0)
            {
                //  The request, or the caller interface of services that can't reference the http server (the request implements it)
                var ct = p[pl - 1].ParameterType;
                hasContext = (ct == typeof(HttpServerRequest)) || (ct == typeof(SysWeaver.Auth.IAuthorizedRequest));
                if (hasContext)
                {
                    --pl;
                }
            }


            Type serType = null;
            ParameterInfo pi = null;
            if (pl == 1)
            {
                pi = p[0];
                serType = pi.ParameterType;
            }
#if DEBUG
            //  Would fail anyway when the call expression is built (with a less clear message)
            if (pl > 1)
                throw new ArgumentException("WebApi methods may take at most one parameter (plus an optional trailing " + nameof(HttpServerRequest) + "), found in method \"" + method + "\" of \"" + method.DeclaringType?.FullName + "\"", nameof(method));
#endif//DEBUG
            if (serType == null)
                if (pl > 1)
                    serType = typeof(Object[]);
            //  Determine return type and if it's a task
            ParameterInfo ri = method.ReturnParameter;
            Type retSerType = method.ReturnType;
            if (NoRetSerTypes.TryGetValue(retSerType, out var callType))
            {
                retSerType = null;
                ri = null;
            }
            Type taskType = null;
            if (retSerType != null)
            {
                if (retSerType.IsGenericType)
                {
                    if (GenTaskTypes.TryGetValue(retSerType.GetGenericTypeDefinition(), out var ct))
                    {
                        taskType = retSerType;
                        callType = ct;
                        retSerType = retSerType.GetGenericArguments()[0];
                    }
                }
            }
            //  The attributes of the method are read once, the ones of the type that declares it once per type (and only if a setting isn't on the method)
            var attrs = ReadAttributes(method);
            var declType = method.DeclaringType;
            Attribute[] typeAttrs = null;
            bool haveTypeAttrs = false;
            //  Check if we have some raw output instead of serializable content.
            String rawMime = null;
            bool rawCompress = false;
            bool rawIsTranslated = false;
            bool fileMime = false;
            ICompDecoder decoder = null;
            {
                var raw = FindAttribute<WebApiRawAttribute>(attrs, method);
                if (raw != null)
                {
                    //  [WebApiRaw("mime")] requires readonly memory, [WebApiRaw] (null) requires a MemoryFile (the mime type is taken from the file per call)
                    var isMem = (retSerType != null) && typeof(ReadOnlyMemory<byte>).IsAssignableFrom(retSerType);
                    var isFile = retSerType == typeof(MemoryFile);
                    String RawError(String what) => String.Concat("[", nameof(WebApiRawAttribute), "] ", what, ", when generating API for \"", method.Name, "\" in \"", method.DeclaringType?.FullName, "\"");
                    var m = raw.Mime;
                    if (m == null)
                    {
                        if (!isFile)
                            throw new Exception(RawError("without a mime type requires that the method returns a " + nameof(MemoryFile) + " (or a Task / ValueTask of it)"));
                        if (!String.IsNullOrEmpty(raw.PreCompressedWith))
                            throw new Exception(RawError("without a mime type can't be used with pre-compressed data"));
                        fileMime = true;
                    }
                    else
                    {
                        if (m.Length == 0)
                            throw new Exception(RawError("may not have an empty mime type"));
                        if (!isMem)
                            throw new Exception(RawError("with a mime type requires that the method returns a ReadOnlyMemory<Byte> (or a Task / ValueTask of it)"));
                    }
                }
                if (fileMime)
                {
                    //  The real mime type (and compression) is set per call, the entry gets a generic binary mime type
                    rawMime = MimeTypeMap.Data;
                    rawCompress = !raw.DisableCompression;
                    rawIsTranslated = raw.IsTranslated;
                    retSerType = typeof(ReadOnlyMemory<byte>);
                }
                else if (raw != null)
                {
                    rawMime = raw.Mime;
                    var dec = raw.PreCompressedWith;
                    if (!String.IsNullOrEmpty(dec))
                    {
                        decoder = CompManager.GetFromHttp(dec);
                        if (decoder == null)
                            throw new Exception("Decoder \"" + dec + "\" isn't found, when generating API for \"" + method.Name + "\" in \"" + method.DeclaringType.FullName + "\"");
                    }
                    if (MimeTypeMap.TryGetMimeType(rawMime, out var mi))
                    {
                        rawMime = mi.Item1;
                        rawCompress = raw.DisableCompression ? false : mi.Item2;
                    }
                    else
                    {
                        rawCompress = raw.DisableCompression ? false : true;
                    }
                    rawIsTranslated = raw.IsTranslated;
                }
            }
            var objExp = Expression.Constant(o);
            //  Get methods
            IInvokeApi get = null;
            IInvokeApi getAsync = null;
            IInvokeApi post = null;
            IInvokeApi postAsync = null;
            bool haveArgs = serType != null;
            var contextType = ContextType;
            var contextParam = ContextParam;
            if (haveArgs)
            {
                var arg = Expression.Parameter(serType);
                //  Have arguments
                if (retSerType == null)
                {
                    //  No return data
                    switch (callType)
                    {
                        case CallTypes.AsyncTask:
                            //  Is async call
                            if (hasContext)
                            {
                                var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, typeof(Task));
                                var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                getAsync = Activator.CreateInstance(typeof(ContextGetAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(ContextPostAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;

                            }
                            else
                            {
                                var ft = typeof(Func<,>).MakeGenericType(serType, typeof(Task));
                                var lambda = MakeCall(ft, o, objExp, method, arg);
                                getAsync = Activator.CreateInstance(typeof(GetAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(PostAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                            }
                            break;
                        case CallTypes.AsyncValueTask:
                            //  Is async call
                            if (hasContext)
                            {
                                var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, typeof(ValueTask));
                                var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                getAsync = Activator.CreateInstance(typeof(ContextGetAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(ContextPostAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;

                            }
                            else
                            {
                                var ft = typeof(Func<,>).MakeGenericType(serType, typeof(ValueTask));
                                var lambda = MakeCall(ft, o, objExp, method, arg);
                                getAsync = Activator.CreateInstance(typeof(GetAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(PostAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                            }
                            break;
                        case CallTypes.Sync:
                            //  Is sync call
                            if (hasContext)
                            {
                                var ft = typeof(Action<,>).MakeGenericType(serType, contextType);
                                var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                get = Activator.CreateInstance(typeof(ContextGetA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(ContextPostAsyncA1<>).MakeGenericType(serType), lambda) as IInvokeApi;

                            }
                            else
                            {
                                var ft = typeof(Action<>).MakeGenericType(serType);
                                var lambda = MakeCall(ft, o, objExp, method, arg);
                                get = Activator.CreateInstance(typeof(GetA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(PostAsyncA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                            }
                            break;
                        default:
                            throw new Exception("Invalid call type!");
                    }
                }
                else
                {
                    if (fileMime)
                    {
                        //  Return a MemoryFile as raw data, the call is wrapped so that the mime type is set per call (always uses the context invokers since the request is needed)
                        var body = ApiMemoryFile.Wrap(hasContext ? Expression.Call(objExp, method, arg, contextParam) : Expression.Call(objExp, method, arg), contextParam, rawCompress);
                        var lambda = Expression.Lambda(typeof(Func<,,>).MakeGenericType(serType, contextType, body.Type), body, arg, contextParam).Compile();
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                break;
                            case CallTypes.AsyncValueTask:
                                getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                break;
                            case CallTypes.Sync:
                                get = Activator.CreateInstance(typeof(RawContextRetGetA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                    else if (rawMime != null)
                    {
                        //  Return raw data
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    getAsync = Activator.CreateInstance(typeof(RawRetGetAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawRetPostAsyncTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.AsyncValueTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    getAsync = Activator.CreateInstance(typeof(RawRetGetAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawRetPostAsyncValueTaskA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.Sync:
                                //  Is sync call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    get = Activator.CreateInstance(typeof(RawContextRetGetA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    get = Activator.CreateInstance(typeof(RawRetGetA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawRetPostAsyncA1<>).MakeGenericType(serType), lambda) as IInvokeApi;
                                }
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                    else
                    {
                        //  Return data
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(ContextRetGetAsyncTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(ContextRetPostAsyncTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    getAsync = Activator.CreateInstance(typeof(RetGetAsyncTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RetPostAsyncTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.AsyncValueTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(ContextRetGetAsyncValueTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(ContextRetPostAsyncValueTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    getAsync = Activator.CreateInstance(typeof(RetGetAsyncValueTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RetPostAsyncValueTaskA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.Sync:
                                //  Is sync call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,,>).MakeGenericType(serType, contextType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg, contextParam);
                                    get = Activator.CreateInstance(typeof(ContextRetGetA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(ContextRetPostAsyncA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(serType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, arg);
                                    get = Activator.CreateInstance(typeof(RetGetA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RetPostAsyncA1<,>).MakeGenericType(serType, retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                }
            }
            else
            {
                //  No arguments
                if (retSerType == null)
                {
                    //  No return data
                    switch (callType)
                    {
                        case CallTypes.AsyncTask:
                            //  Is async call
                            if (hasContext)
                            {
                                var ft = typeof(Func<HttpServerRequest, Task>);
                                var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                getAsync = Activator.CreateInstance(typeof(ContextGetAsyncTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(ContextPostAsyncTaskA0), lambda) as IInvokeApi;
                            }
                            else
                            {
                                var ft = typeof(Func<Task>);
                                var lambda = MakeCall(ft, o, objExp, method);
                                getAsync = Activator.CreateInstance(typeof(GetAsyncTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(PostAsyncTaskA0), lambda) as IInvokeApi;
                            }
                            break;
                        case CallTypes.AsyncValueTask:
                            //  Is async call
                            if (hasContext)
                            {
                                var ft = typeof(Func<HttpServerRequest, ValueTask>);
                                var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                getAsync = Activator.CreateInstance(typeof(ContextGetAsyncValueTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(ContextPostAsyncValueTaskA0), lambda) as IInvokeApi;
                            }
                            else
                            {
                                var ft = typeof(Func<ValueTask>);
                                var lambda = MakeCall(ft, o, objExp, method);
                                getAsync = Activator.CreateInstance(typeof(GetAsyncValueTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(PostAsyncValueTaskA0), lambda) as IInvokeApi;
                            }
                            break;
                        case CallTypes.Sync:
                            //  Is sync call
                            if (hasContext)
                            {
                                var ft = typeof(Action<HttpServerRequest>);
                                var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                get = Activator.CreateInstance(typeof(ContextGetA0), lambda) as IInvokeApi;
                                post = Activator.CreateInstance(typeof(ContextPostA0), lambda) as IInvokeApi;
                            }
                            else
                            {
                                var ft = typeof(Action);
                                var lambda = MakeCall(ft, o, objExp, method);
                                get = Activator.CreateInstance(typeof(GetA0), lambda) as IInvokeApi;
                                post = Activator.CreateInstance(typeof(PostA0), lambda) as IInvokeApi;
                            }
                            break;
                        default:
                            throw new Exception("Invalid call type!");
                    }
                }
                else
                {
                    if (fileMime)
                    {
                        //  Return a MemoryFile as raw data, the call is wrapped so that the mime type is set per call (always uses the context invokers since the request is needed)
                        var body = ApiMemoryFile.Wrap(hasContext ? Expression.Call(objExp, method, contextParam) : Expression.Call(objExp, method), contextParam, rawCompress);
                        var lambda = Expression.Lambda(typeof(Func<,>).MakeGenericType(contextType, body.Type), body, contextParam).Compile();
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncTaskA0), lambda) as IInvokeApi;
                                break;
                            case CallTypes.AsyncValueTask:
                                getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncValueTaskA0), lambda) as IInvokeApi;
                                postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncValueTaskA0), lambda) as IInvokeApi;
                                break;
                            case CallTypes.Sync:
                                get = Activator.CreateInstance(typeof(RawContextRetGetA0), lambda) as IInvokeApi;
                                post = Activator.CreateInstance(typeof(RawContextRetPostA0), lambda) as IInvokeApi;
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                    else if (rawMime != null)
                    {
                        //  Return raw data
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncTaskA0), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncTaskA0), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(taskType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    getAsync = Activator.CreateInstance(typeof(RawRetGetAsyncTaskA0), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawRetPostAsyncTaskA0), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.AsyncValueTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(RawContextRetGetAsyncValueTaskA0), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawContextRetPostAsyncValueTaskA0), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(taskType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    getAsync = Activator.CreateInstance(typeof(RawRetGetAsyncValueTaskA0), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RawRetPostAsyncValueTaskA0), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.Sync:
                                //  Is sync call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    get = Activator.CreateInstance(typeof(RawContextRetGetA0), lambda) as IInvokeApi;
                                    post = Activator.CreateInstance(typeof(RawContextRetPostA0), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    get = Activator.CreateInstance(typeof(RawRetGetA0), lambda) as IInvokeApi;
                                    post = Activator.CreateInstance(typeof(RawRetPostA0), lambda) as IInvokeApi;
                                }
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                    else
                    {
                        //  Return data
                        switch (callType)
                        {
                            case CallTypes.AsyncTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(ContextRetGetAsyncTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(ContextRetPostAsyncTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(taskType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    getAsync = Activator.CreateInstance(typeof(RetGetAsyncTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RetPostAsyncTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.AsyncValueTask:
                                if (taskType == null)
                                    throw new Exception("Internal error!");
                                //  Is async call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, taskType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    getAsync = Activator.CreateInstance(typeof(ContextRetGetAsyncValueTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(ContextRetPostAsyncValueTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(taskType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    getAsync = Activator.CreateInstance(typeof(RetGetAsyncValueTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    postAsync = Activator.CreateInstance(typeof(RetPostAsyncValueTaskA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            case CallTypes.Sync:
                                //  Is sync call
                                if (hasContext)
                                {
                                    var ft = typeof(Func<,>).MakeGenericType(contextType, retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method, contextParam);
                                    get = Activator.CreateInstance(typeof(ContextRetGetA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    post = Activator.CreateInstance(typeof(ContextRetPostA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                else
                                {
                                    var ft = typeof(Func<>).MakeGenericType(retSerType);
                                    var lambda = MakeCall(ft, o, objExp, method);
                                    get = Activator.CreateInstance(typeof(RetGetA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                    post = Activator.CreateInstance(typeof(RetPostA0<>).MakeGenericType(retSerType), lambda) as IInvokeApi;
                                }
                                break;
                            default:
                                throw new Exception("Invalid call type!");
                        }
                    }
                }
            }

            //  Get auth
            String auth = null;
            {
                var aa = FindAttribute<WebApiAuthAttribute>(attrs, method);
                if (aa != null)
                {
                    auth = aa.Auth;
                }
                else
                {
                    if (!haveTypeAttrs)
                    {
                        typeAttrs = ReadTypeAttributes(declType);
                        haveTypeAttrs = true;
                    }
                    aa = FindAttribute<WebApiAuthAttribute>(typeAttrs, declType);
                    if (aa != null)
                    {
                        auth = aa.Auth;
                    }
                    else
                    {
                        auth = defaultAuth;
                    }
                }
                var rtAuth = o as IRunTimeWebApiAuth;
                if (rtAuth != null)
                {
                    var ad = rtAuth.MethodAuths;
                    if (ad.TryGetValue(method.Name, out var newA))
                    {
                        auth = newA;
                    }
                    else
                    {
                        if (ad.TryGetValue("*", out newA))
                            auth = newA;
                    }
                }
            }
            //  Get client cache duration
            int clientCacheDuration = 0;
            {
                var aa = FindAttribute<WebApiClientCacheAttribute>(attrs, method);
                if (aa != null)
                {
                    clientCacheDuration = aa.Duration;
                }
                else
                {
                    if (!haveTypeAttrs)
                    {
                        typeAttrs = ReadTypeAttributes(declType);
                        haveTypeAttrs = true;
                    }
                    aa = FindAttribute<WebApiClientCacheAttribute>(typeAttrs, declType);
                    if (aa != null)
                        clientCacheDuration = aa.Duration;
                }
            }
            //  Get request cache duration
            int requestCacheDuration = 0;
            {
                var aa = FindAttribute<WebApiRequestCacheAttribute>(attrs, method);
                if (aa != null)
                {
                    requestCacheDuration = aa.Duration;
                    if (aa.AutoDetectPerSession && hasContext)
                        requestCacheDuration = -requestCacheDuration;
                }
                else
                {
                    if (!haveTypeAttrs)
                    {
                        typeAttrs = ReadTypeAttributes(declType);
                        haveTypeAttrs = true;
                    }
                    aa = FindAttribute<WebApiRequestCacheAttribute>(typeAttrs, declType);
                    if (aa != null)
                    {
                        requestCacheDuration = aa.Duration;
                        if (aa.AutoDetectPerSession && hasContext)
                            requestCacheDuration = -requestCacheDuration;
                    }
                }
            }

            //  Get compression method overrides
            String compression = requestCacheDuration > 0 ? defaultCachedCompression : defaultCompression;
            {
                var aa = FindAttribute<WebApiCompressionAttribute>(attrs, method);
                if (aa != null)
                {
                    compression = aa.Compression;
                }
                else
                {
                    if (!haveTypeAttrs)
                    {
                        typeAttrs = ReadTypeAttributes(declType);
                        haveTypeAttrs = true;
                    }
                    aa = FindAttribute<WebApiCompressionAttribute>(typeAttrs, declType);
                    if (aa != null)
                        compression = aa.Compression;
                }
            }
            //  Disable comrpession for raw data (if disabled)
            if ((rawMime != null) && (!rawCompress))
                compression = null;
            //  Audit
            Func<long, HttpServerRequest, Object, Object> fixAuditParams = null;
            Func<long, HttpServerRequest, Object, Object> fixAuditReturn = null;
            var audit = FindAttribute<WebApiAuditAttribute>(attrs, method);
            String auditGroup = null;
            if (audit != null)
            {
                auditGroup = audit.Group;
                if (String.IsNullOrEmpty(auditGroup))
                    auditGroup = "Default";
                var ot = o.GetType();
                ParameterExpression valId = Expression.Parameter(typeof(long), "id");
                ParameterExpression valRequest = Expression.Parameter(typeof(HttpServerRequest), "request");
                ParameterExpression valValue = Expression.Parameter(typeof(Object), "value");
                ConstantExpression valInstance = Expression.Constant(o, ot);

                var filterParams = FindAttribute<WebApiAuditFilterParamsAttribute>(attrs, method)?.MethodName;
                if (filterParams != null)
                    fixAuditParams = BuildFilter(o, filterParams, "params");

                var filterReturn = FindAttribute<WebApiAuditFilterReturnAttribute>(attrs, method)?.MethodName;
                if (filterReturn != null)
                    fixAuditReturn = BuildFilter(o, filterReturn, "return");

            }
            else
            {
                onStart = null;
                onEnd = null;
                onException = null;
            }


            HttpRateLimiter serviceRateLimiter = null;
            var slimiter = FindAttribute<WebApiServiceRateLimitAttribute>(attrs, method);
            if (slimiter != null)
            {
                var pp = new HttpRateLimiterParams
                {
                    Count = slimiter.Count,
                    Duration = slimiter.Duration,
                    MaxDelay = slimiter.MaxDelay,
                    MaxQueue = slimiter.MaxQueue,
                };
                pp.Validate();
                serviceRateLimiter = new HttpRateLimiter(pp);
            }
            HttpRateLimiterParams sessionRateLimiter = null;
            var slimiterP = FindAttribute<WebApiSessionRateLimitAttribute>(attrs, method);
            if (slimiterP != null)
            {
                sessionRateLimiter = new HttpRateLimiterParams
                {
                    Count = slimiterP.Count,
                    Duration = slimiterP.Duration,
                    MaxDelay = slimiterP.MaxDelay,
                    MaxQueue = slimiterP.MaxQueue,
                };
                sessionRateLimiter.Validate();
            }


            var location = String.Concat(locationPrefix, "mapped to the method \"", method.Name, "\" of the type \"", method.DeclaringType?.Name, '"');


            var e = new ApiHttpEntry(ioParams, perfMonitor, o, method, get ?? getAsync, post ?? postAsync, rawMime, rawIsTranslated, url, 
                location, auth, pi, ri, serType, retSerType, clientCacheDuration, requestCacheDuration, compression, 
                onStart, onEnd, onException, auditGroup, fixAuditParams, fixAuditReturn,
                serviceRateLimiter, sessionRateLimiter, decoder
                );
            var ilimiter = FindAttribute<WebApiIpRateLimitAttribute>(attrs, method);
            if (ilimiter != null)
            {
                e.IpRateLimiters = new HttpIpRateLimiters(new HttpRateLimiterParams
                {
                    Count = ilimiter.Count,
                    Duration = ilimiter.Duration,
                    MaxDelay = ilimiter.MaxDelay,
                    MaxQueue = ilimiter.MaxQueue,
                });
            }
            //  Intrusion tracking: explicit attribute wins, else audited API's are tracked (if the server tracks them)
            var it = FindAttribute<WebApiIntrusionTrackAttribute>(attrs, method);
            e.IntrusionTrack = it == null ? (auditGroup != null ? (bool?)null : false) : it.Track;
            return e;
        }

        /// <summary>
        /// Intrusion tracking of this API: true = always tracked (<see cref="WebApiIntrusionTrackAttribute"/>), false = never,
        /// null = tracked if audited API's are tracked (<see cref="IntrusionDetectionParams.TrackAuditedApis"/>).
        /// </summary>
        public bool? IntrusionTrack { get; private set; }

        /// <summary>
        /// The audit group from <see cref="WebApiAuditAttribute"/> (<c>&quot;Default&quot;</c> if empty), null if the method isn't audited.
        /// </summary>
        public String AuditGroup { get; init; }


        /// <summary>
        /// Not used by API entries (always null), part of <see cref="IHttpRequestHandler"/>.
        /// </summary>
        public HttpServerRequest Redirected { get; set; }

        ApiHttpEntry(ApiIoParams ioParams, PerfMonitor mon, Object instance, MethodInfo mi, IInvokeApi getAsync, IInvokeApi postAsync, String mime, bool isTranslatedRaw,
            String url, String location, String auth, ParameterInfo pi, ParameterInfo ri, Type argType, Type retType, int clientCacheDuration, int requestCacheDuration, String compression,
            Action<long, HttpServerRequest, ApiHttpEntry, Object> onStart,
            Action<long, HttpServerRequest, ApiHttpEntry, Object> onEnd,
            Action<long, HttpServerRequest, ApiHttpEntry, Exception> onException,
            String auditGroup,
            Func<long, HttpServerRequest, Object, Object> filterParams, 
            Func<long, HttpServerRequest, Object, Object> filterReturn,
            HttpRateLimiter serviceRateLimiter, HttpRateLimiterParams sessionRateLimiterParams,
            ICompDecoder decoder
            )
        {
            IoParams = ioParams;
            Instance = instance;
            ServiceRateLimiter = serviceRateLimiter;
            SessionRateLimiterParams = sessionRateLimiterParams;
            Mi = mi;
            Location = location;
            Uri = url;
            GetAsync = getAsync;
            PostAsync = postAsync;
            bool isApi = mime == null;
            IsApi = isApi;
            Mime = mime ?? ioParams.DefaultOutput.Mime;
            Auth = Authorization.GetRequiredTokens(auth);
            HaveArgs = argType != null;
            ClientCacheDuration = clientCacheDuration;
            RequestCacheDuration = requestCacheDuration;
            Compression = HttpCompressionPriority.GetSupportedEncoders(compression);
            GetTracker = mon?.GetTracker(url + " [GET]");
            PostTracker = mon?.GetTracker(url + " [POST]");
            Pi = pi;
            Ri = ri;
            ArgType = argType;
            RetType = retType;
            OnStart = onStart;
            OnEnd = onEnd;
            OnException = onException;
            if (auditGroup != null)
                AuditGroup = auditGroup;
            FilterAuditParams = filterParams;
            FilterAuditReturn = filterReturn;
            ITypeTranslator tr = null;
            var nt = isApi && (retType != null) && TypeTranslator.TryGetTranslator(retType, out tr);
            NeedTranslation = nt;
            HaveDynamicSourceLanguage = tr?.HaveDynamicSourceLanguage ?? false;
            IsLocalized = nt || isTranslatedRaw;
            if (nt)
                TransExceptions = new ExceptionTracker();
            var lwt = mi.DeclaringType.Assembly.GetLastWriteTimerUtc();
            LastModified = lwt;
            Decoder = decoder;
        }

        /// <summary>
        /// Rate limiter shared by all callers of this end point (from <see cref="WebApiServiceRateLimitAttribute"/>), null if not limited.
        /// </summary>
        public HttpRateLimiter ServiceRateLimiter { get; init; }
        /// <summary>
        /// Parameters for per session rate limiters (from <see cref="WebApiSessionRateLimitAttribute"/>), null if not limited.
        /// </summary>
        readonly HttpRateLimiterParams SessionRateLimiterParams;

        /// <summary>
        /// Per client address rate limiters (from <see cref="WebApiIpRateLimitAttribute"/>), null if not limited.
        /// </summary>
        HttpIpRateLimiters IpRateLimiters;

        /// <summary>
        /// Get the rate limiter of this end point for the client address of a request.
        /// </summary>
        /// <param name="request">The request</param>
        /// <returns>The limiter, or null if the method doesn't have a <see cref="WebApiIpRateLimitAttribute"/>.</returns>
        public HttpRateLimiter IpRateLimiter(HttpServerRequest request) => IpRateLimiters?.Get(request);

        /// <summary>
        /// Get (or lazily create) the rate limiter for this end point in the given session.
        /// </summary>
        /// <param name="session">The session of the caller.</param>
        /// <returns>The limiter, or null if the method doesn't have a <see cref="WebApiSessionRateLimitAttribute"/>.</returns>
        /// <remarks>Limiters are stored in the session under the key <c>&quot;ApiRateLimits&quot;</c>, keyed by <see cref="Uri"/>. Thread safe.</remarks>
        public HttpRateLimiter SessionRateLimiter(HttpSession session)
        {
            var l = SessionRateLimiterParams;
            if (l == null)
                return null;
            var t = session.GetOrCreate("ApiRateLimits", () => new ConcurrentDictionary<String, HttpRateLimiter>(StringComparer.Ordinal));
            var k = Uri;
            if (t.TryGetValue(k, out var limiter))
                return limiter;
            limiter = new HttpRateLimiter(l);
            if (!t.TryAdd(k, limiter))
                limiter = t[k];
            return limiter;
        }

        /// <summary>
        /// True if the result type has a type translator, results are then translated to the session language.
        /// </summary>
        public readonly bool NeedTranslation;
        /// <summary>
        /// True if the result type's translator reads the source language from the value itself.
        /// </summary>
        public readonly bool HaveDynamicSourceLanguage;


        /// <summary>
        /// True if the response depends on the session language (translated result or translated raw output), used to make cache entries language specific.
        /// </summary>
        public bool IsLocalized { get; init; }

        /// <inheritdoc/>
        public void GetDesc(out Type arg, out Type ret, out String methodDesc, out String argDesc, out String retDesc, out String argName)
        {
            arg = ArgType;
            ret = RetType;
            argName = Pi?.Name;
            methodDesc = Mi.XmlDoc()?.Summary;
            argDesc = Pi?.XmlDoc()?.Param;
            retDesc = Ri?.XmlDoc()?.Param;
        }


        /// <summary>
        /// True if the result is serialized, false for raw output (<see cref="WebApiRawAttribute"/>).
        /// </summary>
        public readonly bool IsApi;
        /// <summary>
        /// The exposed method.
        /// </summary>
        public readonly MethodInfo Mi;
        /// <summary>
        /// The input parameter (excluding any request context parameter), null if the method takes no input.
        /// </summary>
        public readonly ParameterInfo Pi;
        /// <summary>
        /// The return parameter, null if the method doesn't return a value.
        /// </summary>
        public readonly ParameterInfo Ri;
        /// <summary>
        /// The type the input is deserialized to, null if the method takes no input.
        /// </summary>
        public readonly Type ArgType;
        /// <summary>
        /// The result type (unwrapped from <see cref="Task{TResult}"/> / <see cref="ValueTask{TResult}"/>), null if the method doesn't return a value.
        /// </summary>
        public readonly Type RetType;
        readonly PerfTracker GetTracker;
        readonly PerfTracker PostTracker;
        readonly IInvokeApi GetAsync;
        readonly IInvokeApi PostAsync;
        readonly bool HaveArgs;


        /// <summary>
        /// Invoke the method directly, as a POST with the supplied body.
        /// </summary>
        /// <param name="request">The request context (its session and its output serializer), its <see cref="HttpServerRequest.Custom"/> is overwritten with the input.
        /// Its body headers are ignored: it is often the request of another api (a chat message posted compressed runs the chat's tools).</param>
        /// <param name="data">The input, uncompressed and serialized with the default input serializer (json), empty for no input (default value).</param>
        /// <returns>The serialized result, empty for methods without a return value.</returns>
        /// <remarks>No authorization, rate limiting or caching is performed, the caller is responsible for that. Used by AI tools, the API explorer and chart services.
        /// A value task: await it exactly once (use <see cref="ValueTask{TResult}.AsTask"/> to get a task).</remarks>
        public ValueTask<ReadOnlyMemory<Byte>> InvokeAsync(HttpServerRequest request, ReadOnlyMemory<Byte> data)
        {
            request.Custom = UnmanagedMemory.Create(data);
            //  The data is never compressed and always in the default format, whatever the request's own body was sent as
            request.ApiContentEncoding = null;
            request.ApiContentType = null;
            request.ApiContentRead = true;
            //  The caller owns the result: never serialized into a pooled buffer (if the server is invoking this api with the same request, its response isn't pooled either)
            if (ReferenceEquals(request.ApiPooledEntry, this))
                request.ApiPooledEntry = null;
            return PostAsync.Run(this, request);
        }

        /// <inheritdoc/>
        public HttpServerEndpointTypes Type => HttpServerEndpointTypes.Api;

        /// <summary>
        /// The same text as the default (GetType().Name, the class is sealed) without the type name lookup (read for every request by the perf tracking of the server).
        /// </summary>
        String IHttpRequestHandler.Name => nameof(ApiHttpEntry);

        /// <summary>
        /// The instance the method is invoked on.
        /// </summary>
        public Object Instance { get; init; }

        /// <summary>
        /// Client cache duration in seconds (from <see cref="WebApiClientCacheAttribute"/>), 0 for no client caching.
        /// </summary>
        public int ClientCacheDuration { get; init; }

        /// <summary>
        /// Server side response cache duration in seconds (from <see cref="WebApiRequestCacheAttribute"/>), 0 for no caching.
        /// A negative value means the cache is per session (duration is the absolute value), otherwise the response is shared by all callers.
        /// </summary>
        public int RequestCacheDuration { get; init; }

        /// <summary>
        /// The size of the last result that was serialized into a pooled buffer (the size of the next buffer to rent), see <see cref="HttpServerRequest.ApiPooledEntry"/>.
        /// </summary>
        internal int OutputSizeHint = 256;

        /// <summary>
        /// The supported response encoders in priority order, null if compression is disabled.
        /// </summary>
        public HttpCompressionPriority Compression { get; init; }

        /// <summary>
        /// For raw methods returning pre-compressed data (<see cref="WebApiRawAttribute.PreCompressedWith"/>), the decoder for that compression, else null.
        /// </summary>
        public ICompDecoder Decoder { get; init; }

        /// <summary>
        /// The required auth tokens as returned by <see cref="Authorization.GetRequiredTokens(String)"/>, null if no authorization is required.
        /// </summary>
        public IReadOnlyList<string> Auth { get; init; }

        /// <summary>
        /// The required auth tokens joined with ", " (null if no authorization is required), as returned by "CanCall": created once instead of per call
        /// </summary>
        internal String AuthText
        {
            get
            {
                var a = Auth;
                if (a == null)
                    return null;
                return LazyAuthText ??= String.Join(", ", a);
            }
        }

        String LazyAuthText;


        /// <inheritdoc/>
        public MethodInfo MethodInfo => Mi;

        /// <summary>
        /// The local url of the end point.
        /// </summary>
        public string Uri { get; init; }

        /// <summary>
        /// The http methods accepted by the end point, &quot;GET, POST&quot; (API entries accept both GET and POST).
        /// </summary>
        public string Method { get; init; } = "GET, POST";

        /// <inheritdoc/>
        public string CompPreference => Compression?.ToString();

        /// <summary>
        /// Always null.
        /// </summary>
        public string PreCompressed => null;

        /// <summary>
        /// Human readable description of the method this end point maps to.
        /// </summary>
        public string Location { get; init; }

        /// <summary>
        /// Always -1 (size unknown).
        /// </summary>
        public long? Size => -1;

        /// <summary>
        /// The last write time (UTC) of the assembly declaring the method.
        /// </summary>
        public DateTime LastModified { get; init; }

        /// <summary>
        /// Always null, API responses have no ETag.
        /// </summary>
        public string ETag => null;

        /// <summary>
        /// The response mime type: the raw mime for <see cref="WebApiRawAttribute"/> methods, else the mime of <see cref="ApiIoParams.DefaultOutput"/>.
        /// </summary>
        public string Mime { get; init; }

        /// <summary>
        /// Compute the server cache key for a request.
        /// </summary>
        /// <param name="request">The request.</param>
        /// <returns>For GET (or methods without input): url and Accept header. For POST with input: the base64 encoded body, local url, Content-Encoding, Content-Type and Accept headers;
        /// <see cref="HttpServerTools.PreventCacheKey"/> if the body is larger than 4096 bytes.</returns>
        /// <remarks>For POST with input the body is read here and stored in <see cref="HttpServerRequest.Custom"/> so the invoker can reuse it (disposed with the request).
        /// The Accept header is kept in the request, so encoding the result doesn't read it again.</remarks>
        public ValueTask<String> GetCacheKey(HttpServerRequest request)
        {
            String accept;
            try
            {
                accept = request.GetReqHeader("Accept");
                request.ApiAccept = accept;
                request.ApiAcceptRead = true;
                if ((request.HttpMethod != HttpServerMethods.POST) || (!HaveArgs))
                    return new ValueTask<String>(String.Concat(request.Url, "\r", accept));
            }
            catch (Exception ex)
            {
                return GetCacheKeyThrow(ExceptionDispatchInfo.Capture(ex));
            }
            return GetPostCacheKey(request, accept);
        }

        /// <summary>
        /// Return a value task for an exception thrown synchronously (the same as the async method before the GET fast path).
        /// </summary>
#pragma warning disable CS1998 // Async method lacks 'await' operators (the async method builder creates the task)
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<String> GetCacheKeyThrow(ExceptionDispatchInfo ex)
        {
            ex.Throw();
            return null;
        }
#pragma warning restore CS1998

        /// <summary>
        /// The POST part of <see cref="GetCacheKey(HttpServerRequest)"/> (the body is read).
        /// </summary>
        /// <remarks>A pooled box when the body read is pending (the server awaits the key once).</remarks>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<String> GetPostCacheKey(HttpServerRequest request, String accept)
        {
            var memP = await Input_POST_Read(this, request).ConfigureAwait(false);
            var mem = memP.Memory;
            request.Custom = memP;
            if (mem.Length > 4096)
                return HttpServerTools.PreventCacheKey;
            var ce = request.GetReqHeader("Content-Encoding");
            var ct = request.GetReqHeader("Content-Type");
            SetApiContent(request, ce, ct);
            //  The raw Content-Type text is part of the key, so "application/json" and "Application/JSON" (or "application/json; charset=UTF-8") POSTs
            //  with the same body are cached as separate entries (correct results, duplicate entries). Two alternatives, not enabled (measure live headers first):
            //
            //  Option 1, case insensitive: the deserializer lookup ignores case and padding (TryGetValueLower of the trimmed text), so the same text lower cased and trimmed
            //  selects the same deserializer. Merges case / padding variants only, costs one string per POST with an upper case or padded Content-Type.
            //ct = ct?.FastTrimToLower();
            //
            //  Option 2, deserializer lookup: key on the name of the deserializer that the Content-Type selects (the same lookup as Input_POST_Deserialize),
            //  so every text that selects the same deserializer shares an entry (case, padding, charset / parameter variants registered for the same deserializer,
            //  a missing Content-Type and the default type). An unknown type keeps its text, marked so it can't match a name (the request fails, failed requests aren't cached).
            //  One dictionary lookup per POST, no allocation for a known type.
            //ct = GetPostCacheContentType(IoParams, ct);
            return PostCacheKey(mem, request.LocalUrl, ce, ct, accept);
        }

        /*
        /// <summary>
        /// The Content-Type part of a POST cache key: the name of the deserializer that the Content-Type selects (see Input_POST_Deserialize),
        /// or the text itself prefixed with a NUL if it selects none (so an unknown type can never share an entry with a deserializer name, the request fails anyway)
        /// </summary>
        static String GetPostCacheContentType(ApiIoParams iop, String ct)
        {
            if (String.IsNullOrEmpty(ct))
                return iop.DefaultInput.Name;
            return iop.InputSerializers.TryGetValueLower(ct.AsSpan().Trim(), out var deser) ? deser.Name : String.Concat("\0", ct);
        }
        */

        /// <summary>
        /// Same as String.Join('\r', Convert.ToBase64String(body.Span), localUrl, contentEncoding, contentType, accept) without the temporary base64 string (null values are empty)
        /// </summary>
        static String PostCacheKey(ReadOnlyMemory<Byte> body, String localUrl, String contentEncoding, String contentType, String accept)
        {
            var len = GetPostCacheKeyLength(body.Length, localUrl, contentEncoding, contentType, accept);
            return String.Create(len, (body, localUrl, contentEncoding, contentType, accept), static (dst, s) =>
                WritePostCacheKey(dst, s.body.Span, s.localUrl, s.contentEncoding, s.contentType, s.accept));
        }

        /// <summary>
        /// The length of a POST cache key (see <see cref="PostCacheKey"/>, null values are empty).
        /// </summary>
        static int GetPostCacheKeyLength(int bodyLength, String localUrl, String contentEncoding, String contentType, String accept)
            //  The body is at most 4096 bytes, so the length can't overflow
            => ((bodyLength + 2) / 3) * 4 + 4 + (localUrl?.Length ?? 0) + (contentEncoding?.Length ?? 0) + (contentType?.Length ?? 0) + (accept?.Length ?? 0);

        /// <summary>
        /// Write a POST cache key (see <see cref="PostCacheKey"/>, null values are empty) into a buffer of <see cref="GetPostCacheKeyLength"/> chars.
        /// </summary>
        static void WritePostCacheKey(Span<Char> dst, ReadOnlySpan<Byte> body, String localUrl, String contentEncoding, String contentType, String accept)
        {
            Convert.TryToBase64Chars(body, dst, out var p);
            dst[p++] = '\r';
            localUrl.AsSpan().CopyTo(dst.Slice(p));
            p += localUrl?.Length ?? 0;
            dst[p++] = '\r';
            contentEncoding.AsSpan().CopyTo(dst.Slice(p));
            p += contentEncoding?.Length ?? 0;
            dst[p++] = '\r';
            contentType.AsSpan().CopyTo(dst.Slice(p));
            p += contentType?.Length ?? 0;
            dst[p++] = '\r';
            accept.AsSpan().CopyTo(dst.Slice(p));
        }

        /// <summary>
        /// Keep the Content-Encoding and Content-Type headers read by the cache key for the deserialization of the body (see <see cref="Input_POST_Deserialize{T}(ApiHttpEntry, HttpServerRequest, ReadOnlyMemory{byte})"/>).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void SetApiContent(HttpServerRequest request, String contentEncoding, String contentType)
        {
            request.ApiContentEncoding = contentEncoding;
            request.ApiContentType = contentType;
            request.ApiContentRead = true;
        }

        #region Cache key without a string (used by the server)

        /// <summary>
        /// True if the cache key of the request is a POST key (the body is part of the key), else the key is url "\r" accept.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool IsPostCacheKey(HttpServerRequest request) => (request.HttpMethod == HttpServerMethods.POST) && HaveArgs;

        /// <summary>
        /// The same as <see cref="GetCacheKey(HttpServerRequest)"/> (the same headers and body reads, side effects and exceptions), but the key isn't created:
        /// returns the length of the key (0 for <see cref="HttpServerTools.PreventCacheKey"/>), the key text is written by <see cref="WriteCacheKey(Span{char}, HttpServerRequest)"/>.
        /// </summary>
        /// <remarks>Exceptions may be thrown synchronously (the server awaits this immediately inside the same try block, the same as awaiting a faulted task).
        /// A pooled box when the body read is pending (the server awaits the value task once).</remarks>
        internal ValueTask<int> PrepareCacheKey(HttpServerRequest request)
        {
            var accept = request.GetReqHeader("Accept");
            request.ApiAccept = accept;
            request.ApiAcceptRead = true;
            if (!IsPostCacheKey(request))
                return new ValueTask<int>(GetGetCacheKeyLength(request.Url, accept));
            var read = Input_POST_ReadRented(this, request);
            if (!read.IsCompletedSuccessfully)
                return PreparePostCacheKeyAwait(request, accept, read);
            return new ValueTask<int>(PreparePostCacheKey(request, accept, read.Result));
        }

        /// <summary>
        /// The pending part of <see cref="PrepareCacheKey(HttpServerRequest)"/>.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<int> PreparePostCacheKeyAwait(HttpServerRequest request, String accept, ValueTask<ApiIoParams.RentedBody> read)
            => PreparePostCacheKey(request, accept, await read.ConfigureAwait(false));

        /// <summary>
        /// The POST part of <see cref="PrepareCacheKey(HttpServerRequest)"/> after the body was read (the same as <see cref="GetPostCacheKey(HttpServerRequest, string)"/>).
        /// The body is kept in the request for the invoker (a pooled buffer, no object: see <see cref="HttpServerRequest.ApiBody"/>).
        /// </summary>
        static int PreparePostCacheKey(HttpServerRequest request, String accept, ApiIoParams.RentedBody body)
        {
            var mem = body.Memory;
            request.SetApiBody(body);
            if (mem.Length > 4096)
                return 0;
            var ce = request.GetReqHeader("Content-Encoding");
            var ct = request.GetReqHeader("Content-Type");
            SetApiContent(request, ce, ct);
            return GetPostCacheKeyLength(mem.Length, request.LocalUrl, ce, ct, accept);
        }

        /// <summary>
        /// Write the cache key prepared by <see cref="PrepareCacheKey(HttpServerRequest)"/> (the same text as <see cref="GetCacheKey(HttpServerRequest)"/>),
        /// must be called before the request is invoked (it uses the Accept header, body and content headers kept in the request).
        /// </summary>
        /// <param name="dst">The destination, exactly the length returned by <see cref="PrepareCacheKey(HttpServerRequest)"/></param>
        /// <param name="request">The request</param>
        internal void WriteCacheKey(Span<Char> dst, HttpServerRequest request)
        {
            if (!IsPostCacheKey(request))
            {
                WriteGetCacheKey(dst, request.Url, request.ApiAccept);
                return;
            }
            WritePostCacheKey(dst, new ReadOnlySpan<Byte>(request.ApiBody, 0, request.ApiBodyLength), request.LocalUrl, request.ApiContentEncoding, request.ApiContentType, request.ApiAccept);
        }

        /// <summary>
        /// True if the key prepared by <see cref="PrepareCacheKey(HttpServerRequest)"/> is url "\r" accept, that can be written again after the request is invoked (see <see cref="WriteGetCacheKey"/>).
        /// A POST key contains the body that is released by the invoker.
        /// </summary>
        internal bool IsGetCacheKey(HttpServerRequest request) => !IsPostCacheKey(request);

        /// <summary>
        /// The length of a GET cache key: url "\r" accept (a null accept is empty).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int GetGetCacheKeyLength(String url, String accept) => (url?.Length ?? 0) + 1 + (accept?.Length ?? 0);

        /// <summary>
        /// Write a GET cache key: url "\r" accept (a null accept is empty), the same text as String.Concat(url, "\r", accept).
        /// </summary>
        internal static void WriteGetCacheKey(Span<Char> dst, String url, String accept)
        {
            url.AsSpan().CopyTo(dst);
            var p = url?.Length ?? 0;
            dst[p++] = '\r';
            accept.AsSpan().CopyTo(dst.Slice(p));
        }

        #endregion//Cache key without a string (used by the server)

        /// <summary>
        /// Sets the response mime type and requests asynchronous handling.
        /// </summary>
        /// <param name="useAsync">Always true.</param>
        /// <param name="request">The request.</param>
        /// <returns>Always null.</returns>
        public string GetEtag(out bool useAsync, HttpServerRequest request)
        {
            request.SetResMime(Mime);
            useAsync = true;
            return null;
        }


        /// <summary>
        /// Not supported, API entries are always handled asynchronously (see <see cref="GetEtag"/>).
        /// </summary>
        /// <param name="request">Unused.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotImplementedException">Always.</exception>
        public HttpRequestData Get(HttpServerRequest request)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// The response data of an invoker result: if the result was serialized into a pooled buffer (<see cref="HttpServerRequest.ApiRentedOutput"/>)
        /// the data owns the buffer (returned to the pool when the response has been written, never cached).
        /// </summary>
        internal static HttpRequestData ToData(ReadOnlyMemory<Byte> res, HttpServerRequest request)
        {
            request.ApiPooledEntry = null;
            var rented = request.ApiRentedOutput;
            if (rented == null)
                return new HttpRequestData(res);
            request.ApiRentedOutput = null;
            if (MemoryMarshal.TryGetArray(res, out var seg) && ReferenceEquals(seg.Array, rented))
                return new HttpRequestData(res, rented);
            //  Not the data of the buffer (can't happen with the current invokers): the buffer isn't used
            ArrayPoolStream.Return(rented);
            return new HttpRequestData(res);
        }

        /// <summary>
        /// The first half of <see cref="IHttpRequestHandler.GetAsync(HttpServerRequest)"/> for the server: start the measurement of the call and get the invoker of the request (GET or POST).
        /// The server awaits <see cref="IInvokeApi.Run(ApiHttpEntry, HttpServerRequest)"/> itself, ends the measurement and makes the response data (<see cref="ToData(ReadOnlyMemory{byte}, HttpServerRequest)"/>):
        /// the same as awaiting GetAsync with one waiting method less (an object less per request when the API method, or the read of its input, is pending).
        /// </summary>
        /// <param name="request">The request</param>
        /// <param name="invoker">The invoker to run</param>
        /// <returns>The measurement, ended (disposed) when the invoker is done or fails</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal PerfMesurement StartInvoke(HttpServerRequest request, out IInvokeApi invoker)
        {
            if (request.HttpMethod == HttpServerMethods.GET)
            {
                invoker = GetAsync;
                return GetTracker.Track();
            }
            invoker = PostAsync;
            return PostTracker.Track();
        }

        /// <summary>
        /// Run the GET invoker for GET requests, otherwise the POST invoker, tracking the call in the perf monitor.
        /// </summary>
        /// <param name="request">The request.</param>
        /// <returns>The response body.</returns>
        /// <remarks>
        /// An invoker that completes synchronously (a synchronous API method, no translation) doesn't need an async state machine:
        /// the measurement is ended and the result is returned without a task.
        /// Anything else (pending, faulted, canceled or a synchronous throw) is completed by an async method with a pooled box, so the states are the same as before (the server awaits the value task once).
        /// With runtime async (.NET 11+) the plain async method is used: a runtime async method that completes synchronously doesn't allocate,
        /// and the split (a non-async method that awaits a pending value task in another async method) allocates more when the call is pending.
        /// </remarks>
#if NET11_0_OR_GREATER
        async ValueTask<HttpRequestData> IHttpRequestHandler.GetAsync(HttpServerRequest request)
        {
            if (request.HttpMethod == HttpServerMethods.GET)
            {
                using (GetTracker.Track())
                    return ToData(await GetAsync.Run(this, request).ConfigureAwait(false), request);
            }
            using (PostTracker.Track())
                return ToData(await PostAsync.Run(this, request).ConfigureAwait(false), request);
        }
#else
        ValueTask<HttpRequestData> IHttpRequestHandler.GetAsync(HttpServerRequest request)
        {
            PerfMesurement m = default;
            ValueTask<ReadOnlyMemory<Byte>> t;
            try
            {
                var isGet = request.HttpMethod == HttpServerMethods.GET;
                m = (isGet ? GetTracker : PostTracker).Track();
                t = (isGet ? GetAsync : PostAsync).Run(this, request);
            }
            catch (Exception ex)
            {
                return GetAsyncThrow(m, ExceptionDispatchInfo.Capture(ex));
            }
            if (!t.IsCompletedSuccessfully)
                return GetAsyncAwait(m, t, request);
            var res = t.Result;
            m.Dispose();
            return new ValueTask<HttpRequestData>(ToData(res, request));
        }

        /// <summary>
        /// Await a pending (or failed) invoker, then end the measurement (the same as a using block around the await).
        /// </summary>
        /// <remarks>A pooled box instead of a task (the server awaits the value task once).</remarks>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<HttpRequestData> GetAsyncAwait(PerfMesurement m, ValueTask<ReadOnlyMemory<Byte>> t, HttpServerRequest request)
        {
            using (m)
                return ToData(await t.ConfigureAwait(false), request);
        }

        /// <summary>
        /// Return a value task for an exception thrown synchronously by an invoker (the same states as an async method would return, ex: canceled for an <see cref="OperationCanceledException"/>).
        /// </summary>
#pragma warning disable CS1998 // Async method lacks 'await' operators (the async method builder creates the task)
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<HttpRequestData> GetAsyncThrow(PerfMesurement m, ExceptionDispatchInfo ex)
        {
            using (m)
                ex.Throw();
            return null;
        }
#pragma warning restore CS1998
#endif//NET11_0_OR_GREATER


        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="root">Unused.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotImplementedException">Always.</exception>
        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(string root = null)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Not supported.
        /// </summary>
        /// <param name="context">Unused.</param>
        /// <returns>Never returns.</returns>
        /// <exception cref="NotImplementedException">Always.</exception>
        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            throw new NotImplementedException();
        }


        enum CallTypes
        {
            Sync,
            AsyncTask,
            AsyncValueTask,

        }

        static readonly Dictionary<Type, CallTypes> NoRetSerTypes = new Dictionary<Type, CallTypes>
        {
            { typeof(void), CallTypes.Sync },
            { typeof(Task), CallTypes.AsyncTask },
            { typeof(ValueTask), CallTypes.AsyncValueTask },
        };

        static readonly Dictionary<Type, CallTypes> GenTaskTypes = new Dictionary<Type, CallTypes>
        { 
            { typeof(Task<>), CallTypes.AsyncTask  },
            { typeof(ValueTask<>), CallTypes.AsyncValueTask },
        };



        static readonly Type ContextType = typeof(HttpServerRequest);
        static readonly ParameterExpression ContextParam = Expression.Parameter(ContextType);

        #region Helpers


        /// <summary>
        /// Called when reading / deserializing the input of an audited API fails (before the audit start was raised).
        /// Raises the audit start with a null value followed by the audit exception, so that the failed attempt is recorded.
        /// Exceptions thrown by the audit handlers are ignored (the original exception is rethrown by the caller).
        /// </summary>
        static void AuditInputFailed(ApiHttpEntry api, HttpServerRequest request, Exception ex)
        {
            var onStart = api.OnStart;
            if (onStart == null)
                return;
            try
            {
                var trackId = ApiAudit.GetId();
                onStart(trackId, request, api, null);
                api.OnException?.Invoke(trackId, request, api, ex);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Deserialize the input from the query string (everything after '?') using <see cref="ApiIoParams"/>, default if there is no query string.
        /// If deserialization fails for an audited API, the failure is audited (see <see cref="AuditInputFailed"/>).
        /// </summary>
        static T Input_GET<T>(ApiHttpEntry api, HttpServerRequest request)
        {
            //  Decode get request
            var qs = request.QueryStringStart;
            if (qs <= 0)
                return default;
            try
            {
                return api.IoParams.Get<T>(request.Url.AsSpan().Slice(qs));
            }
            catch (Exception ex)
            {
                AuditInputFailed(api, request, ex);
                var bad = BadInput(ex);
                if (!ReferenceEquals(bad, ex))
                    throw bad;
                throw;
            }
        }

        /// <summary>
        /// The input of a request could not be read: a mistake of the client, never a server failure (a 500 counted as a server problem).
        /// An <see cref="HttpResponseException"/> (ex: 413 too large, 415 unknown type), a refusal, a client that went away or an I/O failure of the read
        /// is kept, anything else (a parse error of the data) is a 400 with the reason.
        /// </summary>
        /// <param name="ex">The exception of the read / deserialization</param>
        /// <returns>The exception to throw</returns>
        static Exception BadInput(Exception ex)
        {
            if ((ex is HttpResponseException) || (ex is IHttpRefusal) || (ex is System.IO.IOException) || (ex is OperationCanceledException) || (ex is ObjectDisposedException) || HttpServerBase.IsClientGone(ex))
                return ex;
            return new HttpResponseException(400, String.Concat("The data sent could not be read (", ex.SafeMessage(), "): send the input of this api as JSON"));
        }

        static ICompType ThrowDecompress(String ce)
            => throw new HttpResponseException(415, String.Concat("The data sent is compressed in a way the service can't read (\"", ce, "\")"));

        static void ThrowSerializer(String ct)
            => throw new HttpResponseException(415, String.Concat("The data sent has a type the service can't read (\"", ct, "\"): send it as JSON (Content-Type: application/json)"));

        /// <summary>
        /// Read the entire request body into pooled memory (the caller must dispose the result).
        /// </summary>
        /// <exception cref="HttpResponseException">A 413 response if the body exceeds <see cref="ApiIoParams.MaxRequestSize"/>.</exception>
        /// <remarks>The value task (a pooled box when the read is pending) must be consumed exactly once.</remarks>
        static ValueTask<IUnmanagedReadOnlyMemory<Byte>> Input_POST_Read(ApiHttpEntry api, HttpServerRequest request)
            => api.IoParams.ReadBodyAsync(request);

        /// <summary>
        /// Read the entire request body into a pooled buffer (the caller must return it, see <see cref="ApiIoParams.RentedBody.Return"/>).
        /// </summary>
        /// <exception cref="HttpResponseException">A 413 response if the body exceeds <see cref="ApiIoParams.MaxRequestSize"/>.</exception>
        /// <remarks>The value task (a pooled box when the read is pending) must be consumed exactly once.</remarks>
        static ValueTask<ApiIoParams.RentedBody> Input_POST_ReadRented(ApiHttpEntry api, HttpServerRequest request)
            => api.IoParams.ReadBodyRentedAsync(request);

        /// <summary>
        /// Deserialize the input from the request body (or from a body previously stored in <see cref="HttpServerRequest.Custom"/>).
        /// The body is decompressed according to Content-Encoding and deserialized using the serializer registered for the Content-Type (or <see cref="ApiIoParams.DefaultInput"/> if no Content-Type).
        /// Returns default for an empty body.
        /// </summary>
        /// <exception cref="Exception">Unknown Content-Encoding or Content-Type.</exception>
        /// <exception cref="HttpResponseException">A 413 response if the body exceeds <see cref="ApiIoParams.MaxRequestSize"/> or decompresses to more than <see cref="ApiIoParams.MaxDecompressedSize"/>.</exception>
        /// <remarks>If reading or deserializing fails for an audited API, the failure is audited (see <see cref="AuditInputFailed"/>).
        /// A body that is already read (by <see cref="GetCacheKey(HttpServerRequest)"/>) or read synchronously is deserialized without a state machine,
        /// only a pending read is awaited by an async method (a pooled box).
        /// Exceptions may be thrown synchronously: every caller is an async invoker that awaits this immediately, so that is the same as a faulted task.
        /// With runtime async (.NET 11+) a plain async method is used (see <see cref="IHttpRequestHandler.GetAsync(HttpServerRequest)"/>).</remarks>
#if NET11_0_OR_GREATER
        static async ValueTask<T> Input_POST<T>(ApiHttpEntry api, HttpServerRequest request)
        {
            try
            {
                //  The body read by the server's cache key look up (a pooled buffer)
                if (request.ApiBodyRead)
                    return Input_POST_Deserialize<T>(api, request, request.TakeApiBody());
                var c = request.Custom;
                if (c != null)
                {
                    request.Custom = null;
                    return Input_POST_Deserialize<T>(api, request, (IUnmanagedReadOnlyMemory<Byte>)c);
                }
                return Input_POST_Deserialize<T>(api, request, await Input_POST_ReadRented(api, request).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                AuditInputFailed(api, request, ex);
                var bad = BadInput(ex);
                if (!ReferenceEquals(bad, ex))
                    throw bad;
                throw;
            }
        }
#else
        static ValueTask<T> Input_POST<T>(ApiHttpEntry api, HttpServerRequest request)
        {
            try
            {
                //  The body read by the server's cache key look up (a pooled buffer)
                if (request.ApiBodyRead)
                    return new ValueTask<T>(Input_POST_Deserialize<T>(api, request, request.TakeApiBody()));
                var c = request.Custom;
                if (c != null)
                {
                    request.Custom = null;
                    return new ValueTask<T>(Input_POST_Deserialize<T>(api, request, (IUnmanagedReadOnlyMemory<Byte>)c));
                }
                var read = Input_POST_ReadRented(api, request);
                if (!read.IsCompletedSuccessfully)
                    return Input_POST_Await<T>(api, request, read);
                return new ValueTask<T>(Input_POST_Deserialize<T>(api, request, read.Result));
            }
            catch (Exception ex)
            {
                AuditInputFailed(api, request, ex);
                var bad = BadInput(ex);
                if (!ReferenceEquals(bad, ex))
                    throw bad;
                throw;
            }
        }

        /// <summary>
        /// The pending part of <see cref="Input_POST{T}(ApiHttpEntry, HttpServerRequest)"/>: await the body read, then deserialize it.
        /// </summary>
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<T> Input_POST_Await<T>(ApiHttpEntry api, HttpServerRequest request, ValueTask<ApiIoParams.RentedBody> read)
        {
            try
            {
                return Input_POST_Deserialize<T>(api, request, await read.ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                AuditInputFailed(api, request, ex);
                var bad = BadInput(ex);
                if (!ReferenceEquals(bad, ex))
                    throw bad;
                throw;
            }
        }
#endif//NET11_0_OR_GREATER

        /// <summary>
        /// Decompress and deserialize a request body (disposed).
        /// </summary>
        static T Input_POST_Deserialize<T>(ApiHttpEntry api, HttpServerRequest request, IUnmanagedReadOnlyMemory<Byte> dataMem)
        {
            using (dataMem)
                return Input_POST_Deserialize<T>(api, request, dataMem.Memory);
        }

        /// <summary>
        /// Decompress and deserialize a request body in a pooled buffer (returned).
        /// </summary>
        static T Input_POST_Deserialize<T>(ApiHttpEntry api, HttpServerRequest request, ApiIoParams.RentedBody body)
        {
            try
            {
                return Input_POST_Deserialize<T>(api, request, body.Memory);
            }
            finally
            {
                body.Return();
            }
        }

        /// <summary>
        /// Decompress and deserialize a request body (the caller owns the memory: it isn't used after this returns).
        /// </summary>
        static T Input_POST_Deserialize<T>(ApiHttpEntry api, HttpServerRequest request, ReadOnlyMemory<Byte> data)
        {
            {
                //  The content headers read by the cache key (if any) are used once
                String ce = null;
                String ct = null;
                var contentRead = request.ApiContentRead;
                if (contentRead)
                {
                    ce = request.ApiContentEncoding;
                    ct = request.ApiContentType;
                    request.ApiContentEncoding = null;
                    request.ApiContentType = null;
                    request.ApiContentRead = false;
                }
                if (data.Length <= 0)
                    return default;
                //  Decompress data
                if (!contentRead)
                    ce = request.GetReqHeader("Content-Encoding");
                //  The decompressed data is a pooled buffer (a struct, no object per request), returned when deserialized
                ApiIoParams.RentedBody decompressed = default;
                if (!String.IsNullOrEmpty(ce))
                {
                    var comp = CompManager.GetFromHttp(ce) ?? ThrowDecompress(ce);
                    decompressed = api.IoParams.GetDecompressedRented(comp, data.Span);
                    data = decompressed.Memory;
                }
                try
                {
                    //  Find serializer
                    var iop = api.IoParams;
                    if (!contentRead)
                        ct = request.GetReqHeader("Content-Type");
                    var deser = iop.DefaultInput;
                    if (!String.IsNullOrEmpty(ct))
                    {
                        //  The same lookup as TryGetValue(ct.FastTrimToLower()) without the string for a padded / upper case type (the usual header values are found by their text)
                        if (!iop.TryGetInput(ct, out deser))
                            ThrowSerializer(ct.FastTrimToLower());
                    }
                    /*
                    var encoding = deser.Encoding;
                    if (encoding != null)
                    {
                        // TODO: Validate that text encoding matches?
                                        var renc = request.ReqTextEncoding;
                                        if (renc.WebName != encoding.WebName)
                                            throw new Exception("Invalid data encoding \"" + renc.WebName + "\", expected \"" + encoding.WebName + "\"");
                        
                    }*/
                    var v = deser.Create<T>(data);
                    return v;
                }
                finally
                {
                    decompressed.Return();
                }
            }
        }
        /*
        static async Task<ReadOnlyMemory<Byte>> Input_POST(ApiHttpEntry api, HttpServerRequest request, ISerializerType ser)
        {
            var custom = request.Custom;
            if (custom != null)
                return (ReadOnlyMemory<Byte>)custom;

            //  Decode get request
            var ce = request.GetReqHeader("Content-Encoding");
            var encoding = ser.Encoding;
            if (encoding != null)
            {
                // TODO: Validate that text is UTF8?
                //                var renc = request.ReqTextEncoding;
                 //               if (renc.WebName != encoding.WebName)
                   //                 throw new Exception("Invalid data encoding \"" + renc.WebName + "\", expected \"" + encoding.WebName + "\"");
                
            }
            if (!String.IsNullOrEmpty(ce))
            {
                //  Compressed
                var comp = CompManager.GetFromHttp(ce);
                if (comp == null)
                    throw new Exception("Don't know how to decompress \"" + ce + "\"!");
                using (var ms = new MemoryStream((int)request.ReqContentLength * 4 + 1024))
                {
                    await comp.DecompressAsync(request.InputStream, ms).ConfigureAwait(false);
                    return new ReadOnlyMemory<Byte>(ms.GetBuffer(), 0, (int)ms.Length);
                }
            }
            else
            {
                //  Uncompressed
                using (var ms = new MemoryStream((int)request.ReqContentLength + 1024))
                {
                    await request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
                    return new ReadOnlyMemory<Byte>(ms.GetBuffer(), 0, (int)ms.Length);
                }
            }
        }

        */
        #endregion//Helpers


    }





}
