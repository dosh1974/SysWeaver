using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Chat;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    /// <summary>
    /// A function call requested by the AI model
    /// </summary>
    /// <param name="Name">The name of the function (tool)</param>
    /// <param name="Arguments">The arguments as a json object (as supplied by the AI)</param>
    public readonly record struct AiFunctionCall(String Name, BinaryData Arguments);


    /// <summary>
    /// API agnostic base class for query (and chat) sessions.
    /// Handles tool registration, tool invocation, the memory tools and some common model properties.
    /// </summary>
    public abstract class AiQuerySessionBase : IAiQuerySession
    {
        /// <summary>
        /// The stop of the running turn (a chat's answer to a user message), null when none runs
        /// </summary>
        CancellationTokenSource Turn;

        /// <summary>
        /// The cancellation of the running turn (<see cref="CancellationToken.None"/> when none runs): part of the cancellation of the calls made
        /// during the turn (<see cref="LinkTurn"/>)
        /// </summary>
        public CancellationToken TurnCancel
        {
            get
            {
                var t = Volatile.Read(ref Turn);
                if (t == null)
                    return CancellationToken.None;
                try
                {
                    return t.Token;
                }
                catch (ObjectDisposedException)
                {
                    return CancellationToken.None;
                }
            }
        }

        /// <summary>
        /// Stop the running turn, if any (ex: the chat is cleared, the user pressed stop): its request to the AI is aborted and no more tools are
        /// started (a tool that runs finishes first); it ends with an <see cref="OperationCanceledException"/>
        /// </summary>
        public void CancelTurn()
        {
            try
            {
                Volatile.Read(ref Turn)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Start a turn: <see cref="TurnCancel"/> is its cancellation until the returned object is disposed
        /// </summary>
        /// <returns>Dispose it when the turn ends</returns>
        internal IDisposable BeginTurn()
        {
            var t = new CancellationTokenSource();
            Interlocked.Exchange(ref Turn, t)?.Dispose();
            return new TurnEnd(this, t);
        }

        /// <summary>
        /// The cancellation of a call: the caller's token combined with the running turn's (<see cref="TurnCancel"/>), so either stops it
        /// </summary>
        /// <param name="cancel">The caller's token</param>
        /// <param name="token">The combined token</param>
        /// <returns>A linked source to dispose when the call ends, null when no source was needed</returns>
        protected CancellationTokenSource LinkTurn(CancellationToken cancel, out CancellationToken token)
        {
            var turn = TurnCancel;
            if (!cancel.CanBeCanceled)
            {
                token = turn;
                return null;
            }
            if (!turn.CanBeCanceled)
            {
                token = cancel;
                return null;
            }
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, turn);
            token = linked.Token;
            return linked;
        }

        sealed class TurnEnd : IDisposable
        {
            public TurnEnd(AiQuerySessionBase session, CancellationTokenSource turn)
            {
                Session = session;
                Turn = turn;
            }
            readonly AiQuerySessionBase Session;
            CancellationTokenSource Turn;

            public void Dispose()
            {
                var t = Interlocked.Exchange(ref Turn, null);
                if (t == null)
                    return;
                Interlocked.CompareExchange(ref Session.Turn, null, t);
                t.Dispose();
            }
        }

        /// <summary>
        /// Create a session
        /// </summary>
        /// <param name="model">The model name</param>
        /// <param name="haveTemperature">True if the model supports setting the temperature</param>
        /// <param name="supportSystemRole">True if the model supports a system role (else the system prompt is sent as a user message)</param>
        /// <param name="supportParallelToolCalls">True if the model supports parallel tool calls, false if not, null if unknown or not applicable</param>
        /// <param name="toolCache">Optional cache for tool results</param>
        /// <param name="monitor">Optional performance monitor</param>
        /// <param name="memory">Optional AI memory, if set the memory tools are added to the session</param>
        protected AiQuerySessionBase(String model, bool haveTemperature, bool supportSystemRole, bool? supportParallelToolCalls, IAiToolCache toolCache = null, PerfMonitor monitor = null, IAiMemory memory = null)
        {
            Model = model;
            HaveTemperature = haveTemperature;
            SupportSystemRole = supportSystemRole;
            SupportParallelToolCalls = supportParallelToolCalls;
            Monitor = monitor;
            ToolCache = toolCache;
            Memory = memory;
            if (memory != null)
            {
                AddTool(this, Method_AddMemory, nameof(AddMemory), Monitor, "");
                AddTool(this, Method_GetMemory, nameof(GetMemory), Monitor, "");
                AddTool(this, Method_RemoveMemory, nameof(RemoveMemory), Monitor, "");
                AddTool(this, Method_SetMemory, nameof(SetMemory), Monitor, "");
            }
        }

        #region Memory

        /// <summary>
        /// The AI memory used by this session, null if none
        /// </summary>
        protected IAiMemory Memory;

        /// <summary>
        /// The AI memory used by this session, null if none (given to the agents that it creates)
        /// </summary>
        internal IAiMemory AiMemory => Memory;

        /// <summary>
        /// Add a memory entry for the current user.
        /// A maximum of 64 entries can be added.
        /// If the memory alredy exist, it's overwritten with this memory.
        /// The memory stored for the key "Global" is availabe in the system prompt at all times.
        /// </summary>
        /// <param name="data">Data to add</param>
        /// <param name="context"></param>
        /// <returns>True if successful</returns>
        [AiTool("🧠➕")]
        Task<bool> AddMemory(AiMemoryAdd data, HttpServerRequest context)
           => Memory.AddMemory(context.Session, data.Key, data.Desc, data.Value);


        /// <summary>
        /// Get some memory associated with the current user
        /// </summary>
        /// <param name="key">The memory key</param>
        /// <param name="context"></param>
        /// <returns>The saved memory</returns>
        [AiTool("🧠📥")]
        Task<string> GetMemory(String key, HttpServerRequest context)
            => Memory.GetMemory(context.Session, key);


        /// <summary>
        /// Remove some stored memory associated with the current user
        /// </summary>
        /// <param name="key"></param>
        /// <param name="context"></param>
        /// <returns>True if successful</returns>
        [AiTool("🧠❌")]
        Task<bool> RemoveMemory(String key, HttpServerRequest context)
            => Memory.RemoveMemory(context.Session, key);

        /// <summary>
        /// Update / set some memoru associated with the current user
        /// </summary>
        /// <param name="data">Data to update / set</param>
        /// <param name="context"></param>
        /// <returns>True if successful</returns>
        [AiTool("🧠💾")]
        Task<bool> SetMemory(AiMemorySet data, HttpServerRequest context)
           => Memory.SetMemory(context.Session, data.Key, data.Value);

        /// <summary>
        /// The names of the memory tools
        /// </summary>
        static readonly IReadOnlySet<String> MemoryTools = ReadOnlyData.Set(StringComparer.Ordinal, nameof(AddMemory), nameof(GetMemory), nameof(RemoveMemory), nameof(SetMemory));

        static readonly MethodInfo Method_AddMemory = typeof(AiQuerySessionBase).GetMethod(nameof(AddMemory), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_GetMemory = typeof(AiQuerySessionBase).GetMethod(nameof(GetMemory), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_RemoveMemory = typeof(AiQuerySessionBase).GetMethod(nameof(RemoveMemory), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo Method_SetMemory = typeof(AiQuerySessionBase).GetMethod(nameof(SetMemory), BindingFlags.NonPublic | BindingFlags.Instance);

        #endregion//Memory

        #region Model

        /// <summary>
        /// The performance monitor, null if none
        /// </summary>
        protected readonly PerfMonitor Monitor;

        /// <summary>
        /// The cache used to get tools, null if none
        /// </summary>
        protected readonly IAiToolCache ToolCache;

        /// <summary>
        /// The model name
        /// </summary>
        public String Model { get; private set; }

        /// <summary>
        /// True if the model supports setting the temperature
        /// </summary>
        public bool HaveTemperature { get; private set; }

        /// <summary>
        /// True if the model supports a system role (else the system prompt is sent as a user message)
        /// </summary>
        public bool SupportSystemRole { get; private set; }

        /// <summary>
        /// True if the model supports parallel tool calls, false if not, null if unknown or not applicable
        /// </summary>
        public bool? SupportParallelToolCalls { get; private set; }

        /// <summary>
        /// Use another model (or the same one with other settings) for the coming requests, no request may run. What a derived class made from the model
        /// is made again: <see cref="OnToolsChanged"/> and <see cref="OnSystemPromptChanged"/> are called.
        /// </summary>
        /// <param name="model">The model name</param>
        /// <param name="haveTemperature">True if the model supports setting the temperature</param>
        /// <param name="supportSystemRole">True if the model supports a system role (else the system prompt is sent as a user message)</param>
        /// <param name="supportParallelToolCalls">True if the model supports parallel tool calls, false if not, null if unknown or not applicable</param>
        protected void SetModel(String model, bool haveTemperature, bool supportSystemRole, bool? supportParallelToolCalls)
        {
            Model = model;
            HaveTemperature = haveTemperature;
            SupportSystemRole = supportSystemRole;
            SupportParallelToolCalls = supportParallelToolCalls;
            OnToolsChanged();
            OnSystemPromptChanged(SystemPrompt);
        }

        /// <summary>
        /// Take over the tools (and their handlers), the system prompt and the temperature of a session that this one replaces.
        /// The memory tools are bound to their session: this session keeps its own.
        /// </summary>
        /// <param name="from">The session to replace</param>
        internal void TakeSetup(AiQuerySessionBase from)
        {
            Temperature = from.Temperature;
            SystemPrompt = from.InternalSystemPrompt;
            OnToolResult = from.OnToolResult;
            ResultFilter = from.ResultFilter;
            var own = Tools.Where(x => MemoryTools.Contains(x.Key) && from.Tools.ContainsKey(x.Key)).ToArray();
            Tools.Clear();
            foreach (var x in from.Tools)
                Tools[x.Key] = x.Value;
            foreach (var x in own)
                Tools[x.Key] = x.Value;
            ToolArray = null;
            OnToolsChanged();
        }

        /// <summary>
        /// Temperature of the AI model, lower is more consistent and less random [0, 2] (the default of this class is 0.2).
        /// </summary>
        public float Temperature { get; set; } = 0.2f;

        /// <summary>
        /// The system prompt: set it as written, it reads minimized (<see cref="AiTools.MinimizePrompt(string)"/>: code, json, urls and identifiers
        /// are kept as they are). It is minimized once per change: setting the same text again costs nothing.
        /// </summary>
        public String SystemPrompt
        {
            get => InternalOptimizedSystemPrompt;
            set
            {
                if (String.Equals(value, InternalSystemPrompt, StringComparison.Ordinal))
                    return;
                var optimized = String.IsNullOrEmpty(value) ? value : AiTools.MinimizePrompt(value);
                lock (SystemPromptLock)
                {
                    InternalSystemPrompt = value;
                    InternalOptimizedSystemPrompt = optimized;
                }
                OnSystemPromptChanged(optimized);
            }
        }

        /// <summary>
        /// Called when the system prompt changed, with the minimized prompt (an API specific session keeps it in its own form here)
        /// </summary>
        /// <param name="prompt">The minimized system prompt, null or empty for none</param>
        protected virtual void OnSystemPromptChanged(String prompt)
        {
        }

        readonly Object SystemPromptLock = new Object();
        String InternalSystemPrompt;
        String InternalOptimizedSystemPrompt;

        #endregion//Model

        #region Tools

        internal readonly Dictionary<String, AiTool> Tools = new Dictionary<string, AiTool>(StringComparer.Ordinal);

        /// <inheritdoc />
        public IEnumerable<KeyValuePair<String, AiTool>> ALlTools => Tools;

        volatile AiTool[] ToolArray;

        /// <summary>
        /// The session of the user that the current (or last) turn is made for, null if unknown (all tools are offered)
        /// </summary>
        protected HttpSession TurnUser { get; private set; }

        /// <summary>
        /// Offer the model the tools that a user may use, called when a turn starts (the users of a shared chat can have different roles). No request may run.
        /// </summary>
        /// <param name="user">The session of the user, null to offer all tools (a call still needs a user that may use the tool)</param>
        internal void SetTurnUser(HttpSession user)
        {
            var had = ToolArray;
            TurnUser = user;
            ToolArray = null;
            if ((had != null) && had.SequenceEqual(GetTools()))
                return;
            OnToolsChanged();
        }

        /// <summary>
        /// Get the tools in this session that the user of the turn may use (cached until a tool is added or the user changes)
        /// </summary>
        /// <returns>The tools to offer the model</returns>
        protected AiTool[] GetTools()
        {
            var t = ToolArray;
            if (t != null)
                return t;
            var user = TurnUser;
            t = Tools.Values.Where(x => (user == null) || user.IsValid(x.Auth)).ToArray();
            ToolArray = t;
            return t;
        }

        /// <summary>
        /// Raised after every tool call that succeeded, before its result goes to the model: the session, the tool's name, its result (the text
        /// the model gets) and the request. Ex: an application that records the files a conversation stored. Handlers must be quick and must
        /// not throw.
        /// </summary>
        public event Action<AiQuerySessionBase, String, String, HttpServerRequest> OnToolResult;

        /// <summary>
        /// Rewrites the result of a tool call that succeeded, before the model and the debug information get it: the tool's name, its arguments,
        /// its result and the request give the result to use. Null for none.
        /// </summary>
        internal Func<String, BinaryData, String, HttpServerRequest, String> ResultFilter;

        /// <summary>
        /// Called whenever a tool is added (to invalidate cached API options etc)
        /// </summary>
        protected virtual void OnToolsChanged()
        {
        }

        /// <summary>
        /// Remove a tool from this session (ex: an agent that has a tool of its own in place of a generic one)
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <returns>True if it was removed</returns>
        public bool RemoveTool(String name)
        {
            if ((name == null) || !Tools.Remove(name))
                return false;
            ToolArray = null;
            OnToolsChanged();
            return true;
        }

        bool InternalAddTool(AiTool tool)
        {
            if (tool == null)
                return false;
            Tools.TryAdd(tool.Name, tool);
            ToolArray = null;
            OnToolsChanged();
            return true;
        }

        /// <summary>
        /// Add an API endpoint that the AI can use in this session
        /// </summary>
        /// <param name="apiName">Name of tha api local url: ex: "Api/auth/GetUser"</param>
        /// <param name="fn">An optional function name (as shown to the AI).
        /// null - will use the underlaying method name (or as specified by the OpenAiToolName attribute) in combination with the declaring type name.
        /// "" - will user the full apiName, but with '/' replaced by '_'.
        /// </param>
        /// <returns>True if the tool was added</returns>
        public bool AddTool(String apiName, String fn = null)
            => InternalAddTool(ToolCache.GetTool(apiName, fn));

        /// <summary>
        /// Add a tool from some registered tool
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <returns>True if the tool was added</returns>
        public bool AddRegistredTool(String name)
            => InternalAddTool(ToolCache.GetRegisteredTool(name));

        /// <summary>
        /// Add a method that the AI can use in this session.
        /// </summary>
        /// <param name="instance">Object instance</param>
        /// <param name="method">The method</param>
        /// <param name="fn">Optional function name, default will be instance type name _ method name</param>
        /// <param name="perfMonitor">An optional performance monitor</param>
        /// <param name="defaultAuth">The default auth to use if there is no WebApiAuthAttribute on the method</param>
        /// <param name="defaultCachedCompression">The default compression when there is no WebApiCompressionAttribute on the method</param>
        /// <param name="defaultCompression">The default compression for uncached cached methods when there is no WebApiCompressionAttribute on the method</param>
        /// <returns></returns>
        public bool AddTool(Object instance, MethodInfo method, String fn = null, PerfMonitor perfMonitor = null, String defaultAuth = ApiHttpEntry.DefaultAuth, String defaultCachedCompression = ApiHttpEntry.DefaultCachedCompression, String defaultCompression = ApiHttpEntry.DefaultCompression)
            => InternalAddTool(ToolCache.GetTool(instance, method, fn, perfMonitor, defaultAuth, defaultCachedCompression, defaultCompression));

        /// <summary>
        /// A tool starts, or is over (<see cref="AiToolRun.Ended"/> is set then)
        /// </summary>
        /// <param name="run">The call</param>
        /// <param name="request">The request of the call</param>
        private protected virtual Task ReportTool(AiToolRun run, HttpServerRequest request) => Task.CompletedTask;

        /// <summary>
        /// Make a tool call
        /// </summary>
        /// <param name="name">The name of the tool</param>
        /// <param name="b">The arguments (json)</param>
        /// <param name="request">The request</param>
        /// <param name="after">Optional task to wait for before the call starts</param>
        /// <param name="info">Optional information to update when the call starts and ends</param>
        /// <param name="onProgress">Called after <paramref name="info"/> was updated</param>
        /// <returns>The result, an exception of the tool is in it</returns>
        async Task<AiCallInstance> AiCall(String name, BinaryData b, HttpServerRequest request, Task after, ChatToolInfo info, Action onProgress)
        {
            if (after != null)
                await after.ConfigureAwait(false);
            var start = DateTime.UtcNow;
            if (info != null)
            {
                info.Start = start;
                onProgress();
            }
            var run = new AiToolRun { Tool = name, Arguments = b?.ToString(), Started = start };
            await ReportTool(run, request).ConfigureAwait(false);
            var res = await AiCall(name, b, request, start).ConfigureAwait(false);
            (run.Ended, run.Result, run.Error) = (res.End, res.Ex == null ? res.Ret : null, res.Ex?.SafeMessage());
            await ReportTool(run, request).ConfigureAwait(false);
            if (info != null)
            {
                info.Duration = (res.End - start).TotalMilliseconds;
                onProgress();
            }
            return res;
        }

        async Task<AiCallInstance> AiCall(String name, BinaryData b, HttpServerRequest request, DateTime start)
        {
            if (!Tools.TryGetValue(name, out var tool))
                return new AiCallInstance(null, b, start, DateTime.UtcNow, new Exception("The tool " + name.ToQuoted() + " is unknown!"), name);
            if (!(request?.Session.IsValid(tool.Auth) ?? false))
                return new AiCallInstance(tool, b, start, DateTime.UtcNow, new Exception("The requesting user is not allowed to use the tool " + name.ToQuoted()));

            //  (records the agent query that the call starts, the calls of a batch run in parallel)
            var recorder = AiCallInstance.BeginRecording();
            try
            {
                using var xx = Monitor?.Track("AiCall." + name);
                var res = await tool.Invoke(b, request).ConfigureAwait(false);
                var filter = ResultFilter;
                if (filter != null)
                    res = filter(name, b, res, request);
                return AiCallInstance.EndRecording(recorder, new AiCallInstance(tool, b, start, DateTime.UtcNow, res));
            }
            catch (Exception e)
            {
                return AiCallInstance.EndRecording(recorder, new AiCallInstance(tool, b, start, DateTime.UtcNow, e));
            }
        }

        /// <summary>
        /// The result of a tool call that wasn't run because the call was stopped
        /// </summary>
        public const String StoppedToolResult = "Not run: the response was stopped";

        /// <summary>
        /// The tools that change the documents of the file store: the calls after one of them in a batch read what it wrote, so they wait for it
        /// </summary>
        static readonly IReadOnlySet<String> DocumentChangers = ReadOnlyData.Set<String>("CreateDocument", "OpenDocument", "CopyDocument", "UpdateDocument", "RevertDocument", "BeautifyDocument", "DeleteFiles");

        /// <summary>
        /// The tools that run now: their names and when they started
        /// </summary>
        readonly ConcurrentDictionary<Task, ValueTuple<String, DateTime>> RunningTools = new();

        /// <summary>
        /// When a tool ended last (UTC ticks), 0 before the first
        /// </summary>
        long LastToolEnd;

        /// <summary>
        /// The tools that run now and since when, the oldest first; empty while the model works, or nothing does
        /// </summary>
        /// <returns>The names and start times (UTC)</returns>
        public (String Name, DateTime Started)[] GetRunningTools()
            => RunningTools.Values.OrderBy(x => x.Item2).Select(x => (x.Item1, x.Item2)).ToArray();

        /// <summary>
        /// When a tool of the session ended last (UTC): while a query runs without a tool, the model works since then. Null before the first tool
        /// </summary>
        public DateTime? ToolEnded => Volatile.Read(ref LastToolEnd) is > 0 and var t ? new DateTime(t, DateTimeKind.Utc) : null;

        void Track(String name, Task call)
        {
            RunningTools[call] = (name, DateTime.UtcNow);
            call.ContinueWith(c =>
            {
                RunningTools.TryRemove(c, out _);
                Volatile.Write(ref LastToolEnd, DateTime.UtcNow.Ticks);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>
        /// The tool that has run the longest of those that run now
        /// </summary>
        /// <param name="name">Its name</param>
        /// <param name="time">How long it has run</param>
        /// <returns>False if no tool runs (the model works, or nothing does)</returns>
        public bool TryGetRunningTool(out String name, out TimeSpan time)
        {
            var now = DateTime.UtcNow;
            (name, time) = (null, default);
            foreach (var x in RunningTools)
                if ((name == null) || (now - x.Value.Item2 > time))
                    (name, time) = (x.Value.Item1, now - x.Value.Item2);
            return name != null;
        }

        /// <summary>
        /// Execute a batch of function calls (in parallel, but the calls after a document tool start when it's done: a model can edit a document and
        /// use it in the same batch)
        /// </summary>
        /// <param name="calls">The calls to perform</param>
        /// <param name="request">The request</param>
        /// <param name="debugMsg">Optional debug tracking</param>
        /// <param name="onToolCalls">Optional callback with the tools being called (icons and calls), called again with the same instance when a call starts or ends</param>
        /// <param name="cancel">The cancellation of the call: no tools are started once it is cancelled (each gets <see cref="StoppedToolResult"/>; a tool that runs finishes first).
        /// The results are still returned, so the conversation stays valid (every tool call has a result); the next request to the AI then stops the call</param>
        /// <returns>The output for each call (in the same order as the input), to be sent back to the AI</returns>
        protected async Task<String[]> AiCalls(IReadOnlyList<AiFunctionCall> calls, HttpServerRequest request, AiDebugMessage debugMsg, Action<AiToolBatch> onToolCalls, CancellationToken cancel)
        {
            var tcl = calls.Count;
            if (tcl <= 0)
                return [];
            //  (a stopped call starts no more tools, but answers every call)
            if (cancel.IsCancellationRequested)
            {
                var stopped = new String[tcl];
                Array.Fill(stopped, StoppedToolResult);
                return stopped;
            }
            //  The chat tools find their session in the request (a turn that didn't stream its answer has no tool context yet)
            if ((request != null) && (this is AiChatSessionBase cs) && (!request.Properties.ContainsKey(OpenAiToolExt.RequestAiToolContext)))
                request.Properties[OpenAiToolExt.RequestAiToolContext] = new AiToolContext(cs, new StringBuilder(), null, null, request);
            debugMsg?.StartBatch();
            var infos = onToolCalls == null ? null : new List<ValueTuple<String, ChatToolInfo>>(tcl);
            //  (set when the batch is shown, a call that starts or ends before that needs no update)
            AiToolBatch batch = null;
            void OnProgress()
            {
                var b = Volatile.Read(ref batch);
                if (b != null)
                    onToolCalls(b);
            }
            Task<AiCallInstance>[] tasks = new Task<AiCallInstance>[tcl];
            //  (a call never fails: its exception is in its result)
            Task<AiCallInstance> change = null;
            for (int i = 0; i < tcl; ++i)
            {
                var tc = calls[i];
                ChatToolInfo info = null;
                if ((infos != null) && Tools.TryGetValue(tc.Name, out var tool))
                {
                    info = AiToolBatch.CreateInfo(tool);
                    infos.Add((tool.Icon, info));
                }
                tasks[i] = AiCall(tc.Name, tc.Arguments, request, change, info, OnProgress);
                Track(tc.Name, tasks[i]);
                if (DocumentChangers.Contains(tc.Name))
                    change = tasks[i];
            }
            if (infos != null)
            {
                Volatile.Write(ref batch, new AiToolBatch(infos));
                onToolCalls(batch);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            var ret = new String[tcl];
            for (int i = 0; i < tcl; ++i)
            {
                var res = tasks[i].GetAwaiter().GetResult();
                debugMsg?.AddCall(res);
                var ex = res.Ex;
                //  The model may echo the error to the user, so sensitive information is removed
                ret[i] = ex != null ? "Execution failed: " + ex.SafeMessage() : (res.Ret ?? "");
                if (ex == null)
                    OnToolResult?.Invoke(this, calls[i].Name, ret[i], request);
            }
            debugMsg?.EndBatch();
            return ret;
        }

        #endregion//Tools

        /// <summary>
        /// Perform a query (the query is not added to any conversation history)
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements</param>
        /// <param name="cancel">Stops the query: the request to the AI is aborted, no more tools are started (a tool that runs finishes first), and an <see cref="OperationCanceledException"/> is thrown</param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        public Task<String> Query(String text, AiDebugMessage debug = null, Func<String, long, long, Task> onUsage = null, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData = null, CancellationToken cancel = default)
        {
            var service = UsageService;
            if (service == null)
                return QueryCore(text, debug, onUsage, extraData, cancel);
            return QueryRecorded(service, text, debug, onUsage, extraData, cancel);
        }

        /// <summary>
        /// Perform a query and record its usage in <see cref="AiModelUsage"/>
        /// </summary>
        async Task<String> QueryRecorded(String service, String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel)
        {
            using var scope = AiUsageScope.BeginRecording();
            long reportedCached = 0;
            return await QueryCore(text, debug, async (model, inputCount, outputCount) =>
            {
                var cached = scope.CachedTokens;
                AiModelUsage.RecordTokens(service, Model ?? model, inputCount, cached - reportedCached, outputCount, scope.User);
                reportedCached = cached;
                if (onUsage != null)
                    await onUsage(model, inputCount, outputCount).ConfigureAwait(false);
            }, extraData, cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// Perform a query (the query is not added to any conversation history), the API specific part of <see cref="Query"/>
        /// </summary>
        /// <param name="text">The query text</param>
        /// <param name="debug">An optional obejct used to track tool calls etc</param>
        /// <param name="onUsage">An optional function to call when token in/out usage is changed</param>
        /// <param name="extraData">optional attachements</param>
        /// <param name="cancel">Stops the query: pass it to the request to the AI and to <see cref="AiCalls"/></param>
        /// <returns>The Ai response, typically MD encoded text</returns>
        protected abstract Task<String> QueryCore(String text, AiDebugMessage debug, Func<String, long, long, Task> onUsage, IReadOnlyList<ValueTuple<AiContentPart, String>> extraData, CancellationToken cancel);

        /// <summary>
        /// The name of the AI service whose usage statistics (<see cref="AiModelUsage"/>) the queries of this session are recorded in, null to not record them.
        /// Set by <see cref="AiServiceBase"/> for every query session it gives out; null for a session used inside a call that records the usage itself.
        /// </summary>
        public String UsageService { get; internal set; }

        /// <summary>
        /// Sends the requests of the session, set by the AI service that made it; null to send them once
        /// </summary>
        internal AiBackoff Backoff;

        /// <summary>
        /// Is told when a request of this session waits for the provider (null: it goes on), null for nobody
        /// </summary>
        internal Action<AiLimitWait> OnLimitWait;

        /// <summary>
        /// Send a request to the model: every provider sends its requests through this, see <see cref="AiBackoff.Run"/>
        /// </summary>
        /// <param name="chatLock">Limits the number of requests at the same time (not held while waiting), null for none</param>
        /// <param name="send">Sends the request and reads the answer</param>
        /// <param name="undo">Forgets what was read of an answer that broke off, null when nothing is kept</param>
        /// <param name="cancel">Stops the request, and the wait</param>
        protected async Task SendRequest(AsyncLock chatLock, Func<Task> send, Action undo, CancellationToken cancel)
        {
            if (Backoff is { } b)
            {
                await b.Run(Model, chatLock, send, undo, w => OnLimitWait?.Invoke(w), cancel, (this as AiChatSessionBase)?.EffectiveLimitPatience).ConfigureAwait(false);
                return;
            }
            using var _ = await (chatLock?.Lock() ?? AsyncLock.NoLock).ConfigureAwait(false);
            await send().ConfigureAwait(false);
        }

    }

}
