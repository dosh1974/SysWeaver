using SysWeaver.Compression;
using SysWeaver.Data;
using SysWeaver.Net;
using SysWeaver.Remote;
using SysWeaver.Serialization;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Auth;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// The service managers act as an object registry, where you can register object instances that can be used by other services.
    /// </summary>
    [WebMenuEmbedded(null, "Monitoring/StatsTable", "Statistics", "services/stats.html", "The statistics of the systems and services: all values, and pages for the services that supply one", "IconTableStats", 13, Roles.Ops)]
    public partial class ServiceManager : MessageHost, IDisposable, IPerfMonitored
    {
        /// <summary>
        /// Actions to perform when the service manager has been created
        /// </summary>
        public event Action OnCreated;

        /// <summary>
        /// Performance monitor of the service manager
        /// </summary>
        public PerfMonitor PerfMon { get; } = new PerfMonitor(nameof(ServiceManager));

        /// <inheritdoc />
        public override string ToString() => nameof(ServiceManager);

        Action<ServiceManager> HostRestart;

        /// <summary>
        /// Find the service manifest file, "[ExecutableBase].Services.[Platform].json" is used if it exists, else "[ExecutableBase].Services.json"
        /// </summary>
        /// <returns>The file name, or null if no manifest file exists</returns>
        public static String GetManifestFileName()
        {
            var b = EnvInfo.ExecutableBase;
            var v = ManifestVariant;
            if (!String.IsNullOrEmpty(v))
                b = String.Join('.', b, v);
            var fn = String.Join('.', b, "Services", EnvInfo.OsPlatform.MakeFirstUppercase(), "json");
            if (File.Exists(fn))
                return fn;
            fn = String.Join('.', b, "Services", "json");
            if (File.Exists(fn))
                return fn;
            return null;
        }

        /// <summary>
        /// Optional variant of the manifest file, for a process that runs the same executable with other services, ex: "User" gives "ExecutableFile.User.Services.json"
        /// (the default manifest is never used when a variant is set). Must be set before the service manager is created.
        /// </summary>
        public static String ManifestVariant;

        /// <summary>
        /// Restart the process
        /// </summary>
        /// <returns>True if successful</returns>
        public bool RestartProcess()
        {
            var h = Interlocked.Exchange(ref HostRestart, null);
            if (h == null)
                return false;
            Task.Factory.StartNew(() =>
            {
                Thread.Sleep(200);
                h(this);
            });
            return true;
        }


        /// <summary>
        /// The last write time (UTC) of the manifest file that the services were registered from, default if no manifest file was used
        /// </summary>
        public readonly DateTime ConfigLastWriteTimeUtc;

        /// <summary>
        /// Run as  a command line application
        /// </summary>
        /// <param name="name">Optional application name</param>
        /// <param name="runBeforeRegister">Optional method to call before registering services</param>
        /// <returns></returns>
        public static async Task Run(String name = null, Action<ServiceManager> runBeforeRegister = null)
        {
            var setProgress = ConsoleTools.SetProgress;
            var a = new AsyncSignal();
            try
            {
                setProgress(ConsoleProgressDisplays.Indeterminate, 0);
                Console.WriteLine();
                SysWeaverLogo.Draw();
                name = name ?? EnvInfo.AppName;
                if (!String.IsNullOrEmpty(name))
                {
                    Console.WriteLine();
                    Console.Write("This is the ");
                    ConsoleTools.ForegroundColor = ConsoleColor.White;
                    Console.Write(name);
                    ConsoleTools.ResetColor();
                    Console.WriteLine(" application.");
                }
                Console.WriteLine();
                ServiceManager s = null;
                void Msg(String t)
                {
                    if (s == null)
                        Console.WriteLine(t);
                    else
                        s.AddMessage(t, MessageLevels.Warning);
                }

                AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
                {
                    if (a.IsRaised)
                        return;
                    Msg("ProcessExit requested");
                    a.Raise();
                };
                Console.CancelKeyPress += (sender, e) =>
                {
                    e.Cancel = true;
                    if (a.IsRaised)
                        return;
                    Msg("Application break requested");
                    a.Raise();
                };
                void onAbort(PosixSignalContext sig)
                {
                    sig.Cancel = true;
                    if (a.IsRaised)
                        return;
                    Msg("Got Posix signal " + sig.Signal);
                    a.Raise();
                }

                using (PosixSignalRegistration.Create(PosixSignal.SIGINT, onAbort))
                using (PosixSignalRegistration.Create(PosixSignal.SIGHUP, onAbort))
                using (PosixSignalRegistration.Create(PosixSignal.SIGQUIT, onAbort))
                using (PosixSignalRegistration.Create(PosixSignal.SIGTERM, onAbort))

                using (var sm = new ServiceManager(true, runBeforeRegister))
                {
                    s = sm;
                    setProgress(ConsoleProgressDisplays.Disabled, 0);
                    await a.Wait().ConfigureAwait(false);
                    s = null;
                }
                setProgress(ConsoleProgressDisplays.Disabled, 0);
            }
            catch
            {
                a.Raise();
                setProgress(ConsoleProgressDisplays.Error, 100);
            }
            finally
            {
                ConsoleTools.ResetColor();
                Console.WriteLine("All services disposed.");
                Console.WriteLine();
                SysWeaverLogo.RenderAvGradient();
                ConsoleTools.ResetColor();
            }
        }

        /// <summary>
        /// Create a service manager
        /// </summary>
        /// <param name="registerFromManifestFile">True to register the services found in the manifest file (see <see cref="GetManifestFileName"/>)</param>
        /// <param name="runBeforeRegister">Optional action to run before the services are registered from the manifest file</param>
        /// <param name="restartFn">Optional function that restarts the host process, used by <see cref="RestartProcess"/></param>
        public ServiceManager(bool registerFromManifestFile = true,Action<ServiceManager> runBeforeRegister = null, Action<ServiceManager> restartFn = null) : base()
        {
            using var perfMon = PerfMon.Track("Constructor");
            try
            {
                ShowProgress = registerFromManifestFile;
                HostRestart = restartFn;
                Register(this, null, false, null);
                if (Debugger.IsAttached)
                {
#if DEBUG
                    var mh = DebugMessageHandler.GetSync(Message.TextStyles.Debug);
#else////DEBUG
                var mh = DebugMessageHandler.GetAsync(Message.TextStyles.Verbose);
#endif//DEBUG
                    //DisposeOnExit.Push(mh);
                    //AddHandler(mh);
                    Register(mh);
                }
                if (ConsoleTools.IsConsoleAvailable)
                {
#if DEBUG
                    var mh = ConsoleMessageHandler.GetSync(ConsoleMessageHandler.Styles.Debug);
#else//DEBUG
                var mh = ConsoleMessageHandler.GetAsync(ConsoleMessageHandler.Styles.Verbose);
#endif//DEBUG
                    //DisposeOnExit.Push(mh);
                    //AddHandler(mh);
                    Register(mh);
                }
                AppDomain.CurrentDomain.UnhandledException += UnhandledException;
                runBeforeRegister?.Invoke(this);
                if (registerFromManifestFile)
                {
                    var fn = GetManifestFileName();
                    if (fn != null)
                    {
                        var fi = new FileInfo(fn);
                        if (fi.Exists)
                        {
                            ConfigLastWriteTimeUtc = fi.LastWriteTimeUtc;
                            ManifestFileName = fn;
                            RegisterManifestFile(fn, true, ShowProgress);
                            if (ShowProgress)
                                ConsoleTools.SetProgress(ConsoleProgressDisplays.Indeterminate, 0);
                        }
                    }
                }
                AddMessage(MessageLevels.Info, $"Platform tools: {PlatformTools.Current.Name}");
                PruneTask = new PeriodicTask(Prune, 2000);
                OnCreated.RaiseEvents();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        readonly bool ShowProgress;

        /// <summary>
        /// Read a manifest file
        /// </summary>
        /// <param name="file">The file to read, null to use <see cref="ManifestFileName"/></param>
        /// <returns>The entries in the file</returns>
        public ConfigEntry[] ReadManifest(String file = null)
        {
            using var text = FileReadOnlyMemory.Read(file ?? ManifestFileName);
            ServiceManifest[] mf = JsonSerializer.Deserialize<ServiceManifest[]>(text.Memory.Span, DeSerOpt);
            var l = mf.Length;
            var config = new ConfigEntry[l];
            var optType = typeof(ConfigEntryOP<>);
            var pType = typeof(ConfigEntryP<>);
            for (int i = 0; i < l; ++ i)
            {
                var m = mf[i];
                var p = GetManifestParam(out bool isOptional, m);
                Type t;
                if (p != null)
                {
                    t = p.GetType();
                }else
                {
                    isOptional = true;
                    t = GetManifestParamType(m);
                }
                if (t == null)
                {
                    config[i] = new ConfigEntry
                    {
                        Name = m.Name,
                        Type = m.Type,
                    };
                    continue;
                }
                var ct = (isOptional ? optType : pType).MakeGenericType(t);
                var pe = Activator.CreateInstance(ct, p) as ConfigEntry;
                pe.Type = m.Type;
                pe.Name = m.Name;
                config[i] = pe;
            }
            return config;
        }

        internal static readonly JsonSerializerOptions SerOpt = new JsonSerializerOptions
        {
            WriteIndented = true,
            IgnoreReadOnlyFields = true,
            IncludeFields = true,
        };

        /// <summary>
        /// Build the manifest (json) text for a set of entries
        /// </summary>
        /// <param name="configEntries">The entries</param>
        /// <returns>The manifest json</returns>
        public String BuildManifest(ConfigEntry[] configEntries)
        {
            var l = configEntries.Length;
            ServiceManifest[] me = new ServiceManifest[l];
            for (int i = 0; i < l; ++i)
            {
                var d = new ServiceManifest();
                me[i] = d;
                var s = configEntries[i];
                d.Type = s.Type;
                d.Name = s.Name;
                d.Params = s.GetParams();
            }
            return JsonSerializer.Serialize<ServiceManifest[]>(me, SerOpt);
        }


        /// <summary>
        /// The manifest file that the services were registered from (null if none was used)
        /// </summary>
        public String ManifestFileName { get; init; }

        void UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.IsTerminating)
                AddMessage(MessageLevels.Error, $"Terminating CLR due to a Fatal Unhandled Exception: {e.ToString()}", e.ExceptionObject as Exception);
            else
                AddMessage(MessageLevels.Error, $"Fatal Unhandled Exception: {e.ToString()}", e.ExceptionObject as Exception);
        }

        ConcurrentDictionary<IHaveStats, Stats[]> SavedStats;
        ConcurrentDictionary<IPerfMonitored, IPerfEntry[]> SavedPerformance;

        /// <summary>
        /// Dispose all owned services and release the resources used by the service manager
        /// </summary>
        public void Dispose()
        {
            SavedStats = new ConcurrentDictionary<IHaveStats, Stats[]>();
            SavedPerformance = new ConcurrentDictionary<IPerfMonitored, IPerfEntry[]>();
            var setProgress = ConsoleTools.SetProgress;
            Interlocked.Exchange(ref PruneTask, null)?.Dispose();
            AddMessage(Tag + " Unregistering and disposing owned services:");
            using (Tab())
            {
                var k = Instances.OrderByDescending(x => x.Value.Order).Select(x => x.Key).ToList();
                var kl = k.Count + 1;
                var p = kl;
                foreach (var i in k)
                {
                    --p;
                    setProgress(ConsoleProgressDisplays.Normal, (100 * p) / kl);
                    if (!Instances.ContainsKey(i))
                        continue;
                    ServiceInfo info = null;
                    try
                    {
                        info = Unregister(i);
                        if (info == null)
                        {
                            AddMessage(MessageLevels.Warning, $"{Tag} Can't find service of type {ServiceName(i, info)}");
                            continue;
                        }
                        if (!info.Owned)
                            continue;
                        var d = i as IDisposable;
                        if (d == null)
                            continue;
                        d.Dispose();
                        AddMessage(MessageLevels.Debug, $"{Tag} Disposed service of type {ServiceName(i, info)}");
                    }
                    catch (Exception e)
                    {
                        AddMessage(MessageLevels.Warning, $"{Tag} Failed to unregister or dispose service of type {ServiceName(i, info)}", e);
                    }
                }
            }
            setProgress(ConsoleProgressDisplays.Indeterminate, 0);
            AddMessage(Tag + " Disposing internals");
            using (Tab())
            {
                var d = DisposeOnExit;
                while (d.TryPop(out var ds))
                {
                    RemoveHaveStats(ds as IHaveStats);
                    RemoveHavePerfMonitor(ds as IPerfMonitored);
                    RemoveMessageHandler(ds as MessageHandler);
                    (ds as IDisposable)?.Dispose();
                }
            }
            AppDomain.CurrentDomain.UnhandledException -= UnhandledException;
        }


        readonly ConcurrentStack<Object> DisposeOnExit = new ConcurrentStack<Object>();


        /// <summary>
        /// Tag used as prefix for service manager messages
        /// </summary>
        public const String Tag = "[ServiceManager]";


        #region Add / remove

        /// <summary>
        /// Invoked whenever a new service instance is added
        /// </summary>
        public event Action<Object, ServiceInfo> OnServiceAdded;

        /// <summary>
        /// Invoked whenever a service instance is removed
        /// </summary>
        public event Action<Object, ServiceInfo> OnServiceRemoved;



        /// <summary>
        /// Register an instance (add it to the service manager)
        /// </summary>
        /// <param name="instance">The service to register</param>
        /// <param name="instanceName">An optional instance name, could be useful when registering multiple instances of the same type (when registering API's etc)</param>
        /// <param name="giveOwnershipToTheServiceManager">If true, the service manager will call Dispose on the instance when it's disposed, else it's upp to the application to perform a dispose</param>
        /// <param name="paramType">Optional type of the parameters (from manifest)</param>
        /// <param name="createParams">Optional parameters object that the instance was created with, see <see cref="ServiceInfo.CreateParams"/></param>
        /// <exception cref="Exception"></exception>
        public ServiceInfo Register(Object instance, String instanceName = null, bool giveOwnershipToTheServiceManager = true, Type paramType = null, Object createParams = null)
        {
            var info = new ServiceInfo(instance, instanceName ?? (instance as IHaveDefaultInstanceName)?.DefaultInstanceName ?? "", giveOwnershipToTheServiceManager, paramType, createParams);
            if (!Instances.TryAdd(instance, info))
                throw new Exception("An instance may only be registered once!");
            Interlocked.Increment(ref InstancesVersion);
            AddMessage(MessageLevels.Debug, $"{Tag} Registering instance of type {ServiceName(instance, info, true)}");
            using (Tab())
            {
                var type = instance.GetType();
                AddType(type, instance, info);
                var t = instance as IServiceMessageListener;
                if (t != null)
                {
                    if (!MessageListeners.TryAdd(t, info))
                        throw new Exception("Internal error!");
                    InvalidateMessageListeners();
                }
                AddMessageHandler(instance as MessageHandler);
                AddHavePerfMonitor(instance as IPerfMonitored);
                AddHaveStats(instance as IHaveStats);
                AddTextFormats(instance);
                AddPlugins(instance);
            }
            AddMessage(MessageLevels.Info, $"{Tag} Registered instance of type {ServiceName(instance, info)}");
            OnServiceAdded.RaiseEvents(instance, info);
            return info;
        }

        static readonly IReadOnlySet<Type> ThisTypes = ReadOnlyData.Set(
            typeof(ServiceManager),
            typeof(IMessageHost),
            typeof(MessageHandler)
        );

        static readonly IReadOnlySet<Type> AllowedGenericTypes = ReadOnlyData.Set(
            typeof(IList<>),
            typeof(IReadOnlyList<>),
            typeof(IEnumerable<>),
            typeof(ICollection<>),
            typeof(IReadOnlyCollection<>),
            typeof(IReadOnlySet<>),
            typeof(List<>),
            typeof(HashSet<>)
        );


        /// <summary>
        /// Try to find an object instance given a type, can be a single object T, array T[], collections of T and so on
        /// </summary>
        /// <param name="t">The type to get an instance for</param>
        /// <param name="type">Filter instances</param>
        /// <returns>An object instance if found or null if no matching instance can be resolved</returns>
        public Object TryGetObject(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any)
        {
            if (ThisTypes.Contains(t))
                return this;
            if (t.IsArray)
            {
                var et = t.GetElementType();
                var v = GetAll(et, type, ServiceInstanceOrders.Oldest).ToList();
                var vl = v.Count;
                var a = Array.CreateInstance(et, vl);
                for (int i = 0; i < vl; ++i)
                    a.SetValue(v[i], i);
                return a;
            }
            if (t.IsGenericType)
            {
                var c = t.GetGenericArguments();
                if (c.Length == 1)
                {
                    var et = c[0];
                    var gd = t.GetGenericTypeDefinition();
                    if (AllowedGenericTypes.Contains(gd))
                    {
                        var v = GetAll(et, type, ServiceInstanceOrders.Oldest).ToList();
                        var vl = v.Count;
                        var a = Array.CreateInstance(et, vl);
                        for (int i = 0; i < vl; ++i)
                            a.SetValue(v[i], i);
                        if (gd.IsInterface)
                            return a;
                        return Activator.CreateInstance(t, a);
                    }
                }
            }
            return TryGet(t, type);
        }



        Object GetManifestParam(out bool isOptional, ServiceManifest m)
        {
            isOptional = false;
            var op = m.Params;
            if (op == null)
                return null;
            var type = TypeFinder.Get(m.Type);
            if (type == null)
                return null;
            if (type.IsInterface)
            {
                var ct = TypeFinder.Get(GetConnectionTypeName(type));
                if ((ct != null) && m.TryGetParamAs(out var connection, ct))
                    return connection;
            }
            if (typeof(ISerializerType).IsAssignableFrom(type))
                return null;
            if (typeof(ICompType).IsAssignableFrom(type))
                return null;
            var cis = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(cis, (a, b) => b.GetParameters().Length - a.GetParameters().Length);
            foreach (var c in cis)
            {
                var p = c.GetParameters();
                var pl = p.Length;
                Object opt = null;
                bool fail = false;
                for (int i = 0; i < pl; ++i)
                {
                    var pa = p[i];
                    var pt = pa.ParameterType;
                    var a = TryGetObject(pt);
                    if (a != null)
                        continue;
                    if (m.TryGetParamAs(out opt, pt))
                    {
                        isOptional = pa.HasDefaultValue;
                        continue;
                    }
                    if (pa.HasDefaultValue)
                    {
                        continue;
                    }
                    else
                    {
                        if (!pt.IsValueType)
                            continue;
                    }
                    fail = true;
                    break;
                }
                if (!fail)
                    return opt;
            }
            return null;
        }

        Type GetManifestParamType(ServiceManifest m)
        {
            var type = TypeFinder.Get(m.Type);
            if (type == null)
                return null;
            if (type.IsInterface)
            {
                if (typeof(IRemoteApi).IsAssignableFrom(type) || IsIpcInterface(type))
                    return TypeFinder.Get(GetConnectionTypeName(type));
            }
            if (typeof(ISerializerType).IsAssignableFrom(type))
                return null;
            if (typeof(ICompType).IsAssignableFrom(type))
                return null;
            var cis = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(cis, (a, b) => b.GetParameters().Length - a.GetParameters().Length);
            foreach (var c in cis)
            {
                var p = c.GetParameters();
                var pl = p.Length;
                Type outType = null;
                bool fail = false;
                for (int i = 0; i < pl; ++i)
                {
                    var pa = p[i];
                    var pt = pa.ParameterType;
                    var a = TryGetObject(pt);
                    if (a != null)
                        continue;
                    if (pa.HasDefaultValue)
                    {
                        if (!pt.IsValueType)
                            outType = pt;
                        continue;
                    }
                    else
                    {
                        if (!pt.IsValueType)
                            continue;
                    }
                    fail = true;
                    break;
                }
                if (!fail)
                    return outType;
            }
            return null;
        }


        /// <summary>
        /// Get the name of the type (an <see cref="IInterfaceConnection"/>) that creates instances of an interface in a manifest.
        /// Found by name: only applications that use such interfaces have to reference the assembly.
        /// </summary>
        static String GetConnectionTypeName(Type type) => IsIpcInterface(type)
            ? "SysWeaver.Ipc.IpcConnection, SysWeaver.Ipc.Connection"
            : "SysWeaver.Remote.RemoteConnection, SysWeaver.Remote.Connection";

        static bool IsIpcInterface(Type type) => (!typeof(IRemoteApi).IsAssignableFrom(type)) && IpcApiAttribute.IsIpcInterface(type);

        /// <summary>
        /// Register a service manifest entry
        /// </summary>
        /// <param name="m">The entry to register</param>
        public void RegisterManifest(ServiceManifest m)
        {
            var start = PerfMonitor.GetTimestamp();
            var type = TypeFinder.Get(m.Type);
            if (type == null)
            {
                var ex = new TypeInitializationException(m.Type, null);
                AddMessage(MessageLevels.Error, $"Type \"{m.Type}\" not found!", ex);
                Flush();
                throw ex;
            }
            //  An IPC interface doesn't need any params
            if (type.IsInterface && ((m.Params != null) || IsIpcInterface(type)))
            {
                var ctName = GetConnectionTypeName(type);
                var ct = TypeFinder.Get(ctName);
                if (ct == null)
                {
                    var ex = new Exception("The interface " + m.Type.ToQuoted() + " needs the type " + ctName.ToQuoted() + ", add a reference to that assembly (or deploy it next to the executable)");
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to create connection of type {m.Type.ToQuoted()}", ex);
                    Flush();
                    throw ex;
                }
                Object connection = null;
                Object inst;
                try
                {
                    if ((m.Params != null) && !m.TryGetParamAs(out connection, ct))
                        throw new Exception("The params aren't valid for the type " + ct.FullName.ToQuoted());
                    using (Tab())
                    {
                        connection = connection ?? Activator.CreateInstance(ct);
                        inst = ((IInterfaceConnection)connection).Create(type);
                    }
                }
                catch (Exception ex)
                {
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to create connection of type {m.Type.ToQuoted()}", ex);
                    throw;
                }
                Register(inst, m.Name, true, ct, connection).StartDuration = PerfMonitor.GetEllapsed(start);
                return;
            }
            if (typeof(ISerializerType).IsAssignableFrom(type))
            {
                var regT = type.GetMethod(nameof(ISerializerType.Register), BindingFlags.Static | BindingFlags.Public, null, [], null);
                if (regT != null)
                {
                    regT.Invoke(null, null);
                    AddMessage(MessageLevels.Info, $"{Tag} Registered serializer of type \"{type.FullName}\"");
                    return;
                }
            }
            if (typeof(ICompType).IsAssignableFrom(type))
            {
                var regT = type.GetMethod(nameof(ICompType.Register), BindingFlags.Static | BindingFlags.Public, null, [], null);
                if (regT != null)
                {
                    regT.Invoke(null, null);
                    AddMessage(MessageLevels.Info, $"{Tag} Registered compressor of type \"{type.FullName}\"");
                    return;
                }
            }
            var cis = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(cis, (a, b) => b.GetParameters().Length - a.GetParameters().Length);
            HashSet<Type> missingTypes = new HashSet<Type>();
            Type paramType = null;
            foreach (var c in cis)
            {
                var p = c.GetParameters();
                var pl = p.Length;
                var args = GC.AllocateUninitializedArray<Object>(pl);
                bool fail = false;
                Object createParams = null;
                for (int i = 0; i < pl; ++ i)
                {
                    var pa = p[i];
                    var pt = pa.ParameterType;
                    var a = TryGetObject(pt);
                    if (a != null)
                    {
                        args[i] = a;
                        continue;
                    }
                    var op = m.Params;
                    if (op != null)
                    {
                        if (m.TryGetParamAs(out var opt, pt))
                        {
                            args[i] = opt;
                            paramType = pt;
                            createParams = opt;
                            continue;
                        }
                    }else
                    {
                        paramType = paramType ?? pt;
                    }
                    if (pa.HasDefaultValue)
                    {
                        args[i] = pa.DefaultValue;
                        continue;
                    }else
                    {
                        if (!pt.IsValueType)
                        {
                            args[i] = null;
                            continue;
                        }
                    }
                    missingTypes.Add(pt);
                    fail = true;
                    break;
                }
                if (fail)
                    continue;
                if (args.Length > 0)
                    AddMessage(MessageLevels.Info, $"{Tag} Creating instance of type \"{type.Name}\", with arguments: {String.Join(", ", args.Select(x => GetToString(x)))}");
                else
                    AddMessage(MessageLevels.Info, $"{Tag} Creating instance of type \"{type.Name}\"");
                Object inst;
                try
                {
                    using (Tab())
                    {
                        inst = c.Invoke(args);
                    }
                }
                catch (Exception ex)
                {
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to create service of type {m.Type.ToQuoted()}", ex);
                    throw;
                }
                Register(inst, m.Name, true, paramType, createParams).StartDuration = PerfMonitor.GetEllapsed(start);
                return;
            }
            var ex2 = new Exception("Can't find a constructor in \"" + m.Type + "\" that matches the available instances, can't find an instance for the following types:\n" + String.Join('\n', missingTypes.Select(x => x.FullName.ToQuoted())));
            AddMessage(MessageLevels.Error, $"Can't create an instance of type \"{m.Type}\"", ex2);
            Flush();
            throw ex2;
        }

        static String GetToString(Object o)
        {
            if (o == null)
                return "null";
            var t = o.GetType();
            if (QuotedTypes.Contains(t))
                return o.ToString().ToQuoted();
            if (t.IsEnum || t.IsPrimitive)
                return o.ToString();
            var v = o as Array;
            if (v != null)
                return String.Join(String.Join(", ", v), '[', ']');
            var n = o.ToString();
            if (n == t.FullName)
                n = t.Name;
            return String.Join(n, '{', '}');
        }

        static readonly IReadOnlySet<Type> QuotedTypes = ReadOnlyData.Set(
            typeof(String), typeof(DateTime), typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly), typeof(DateTimeOffset), typeof(Guid), typeof(Char)
        );



        static ServiceManager()
        {
            var o = new JsonSerializerOptions
            {
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                IgnoreReadOnlyFields = true,
                IncludeFields = true,
            };
            o.Converters.Add(new JsonStringEnumConverter());
            DeSerOpt = o;
        }

        internal static readonly JsonSerializerOptions DeSerOpt;


        /// <summary>
        /// Register a service manifest (array of service manifest entries as json)
        /// </summary>
        /// <param name="manifest"></param>
        /// <param name="filename"></param>
        /// <param name="trackPerf"></param>
        /// <param name="showProgress">If true and running in a supported console, the console header will show the load progress</param>
        public void RegisterManifest(String manifest, String filename = null, bool trackPerf = true, bool showProgress = false)
        {
            using var perfMon = (trackPerf && !String.IsNullOrEmpty(filename)) ? PerfMon.Track("Register." + Path.GetFileName(filename)) : default;
            ServiceManifest[] mf;
            try
            {
                mf = JsonSerializer.Deserialize<ServiceManifest[]>(manifest, DeSerOpt);
            }
            catch (Exception ex)
            {
                if (String.IsNullOrEmpty(filename))
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to parse manifest", ex);
                else
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to parse manifest file {filename.ToFilename()}", ex);
                throw;
            }
            var l = mf.Length + 1;
            var s = ConsoleTools.SetProgress;
            int p = 0;
            foreach (var m in mf)
            {
                ++p;
                s(ConsoleProgressDisplays.Normal, (p * 100) / l);
                RegisterManifest(m);
            }
            s(ConsoleProgressDisplays.Normal, 100);
        }




        /// <summary>
        /// Register a file containing a serivce manifest (array of service manifest entries as json)
        /// </summary>
        /// <param name="file">The name of the file</param>
        /// <param name="trackPerf"></param>
        /// <param name="showProgress">If true and running in a supported console, the console header will show the load progress</param>
        public void RegisterManifestFile(String file, bool trackPerf = true, bool showProgress = false)
        {
            using var perfMon = trackPerf ? PerfMon.Track("Register." + Path.GetFileName(file)) : default;
            AddMessage(MessageLevels.Info, $"{Tag} Registering services from file \"{file}\":");
            var i = Instances;
            var c = i.Count;
            using (Tab())
            {
                String text;
                try
                {
                    text = FileExt.ReadText(file);
                }
                catch (Exception ex)
                {
                    AddMessage(MessageLevels.Error, $"{Tag} Failed to read manifest file {file.ToFilename()}", ex);
                    throw;
                }
                RegisterManifest(text, file, false);
            }
            c = i.Count - c;
            AddMessage(MessageLevels.Info, $"{Tag} Added {c}{(c == 1 ? " service from the file." : " services from the file.")}");
        }

        static String ServiceName(Object i, ServiceInfo info, bool isDebug = false)
        {
            var type = i.GetType();
            var n = isDebug ? type.FullName : type.Name;
            var x = info?.Name;
            var val = i.ToString();
            if (val == type.FullName)
                val = "";
            else
                val = String.Join(val, " {", '}');
            if (String.IsNullOrEmpty(x))
                return String.Concat('"', n, '"', val);
            return String.Concat('"', n, "\" [", x, ']', val);
        }


        /// <summary>
        /// Unregister an instance (remove it from the service manager)
        /// </summary>
        /// <param name="instance"></param>
        /// <exception cref="Exception"></exception>
        public ServiceInfo Unregister(Object instance)
        {
            if (!Instances.TryRemove(instance, out var info))
                throw new Exception("The supplied instance isn't registered!");
            Interlocked.Increment(ref InstancesVersion);

            RemoveHaveStats(instance as IHaveStats);
            RemoveHavePerfMonitor(instance as IPerfMonitored);
            RemoveMessageHandler(instance as MessageHandler);
            RemoveTextFormats(instance);

            var t = instance as IServiceMessageListener;
            if (t != null)
            {
                if (!MessageListeners.TryRemove(t, out var _))
                    throw new Exception("Internal error!");
                InvalidateMessageListeners();
            }
            var type = instance.GetType();
            RemoveType(type, instance);
            AddMessage(MessageLevels.Info, $"{Tag} Unregistered instance of type {ServiceName(instance, info)}");
            OnServiceRemoved.RaiseEvents(instance, info);
            return info;
        }





        





        #endregion// Add / remove

        #region Filters

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> FilterAny(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c;

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> FilterLocalOnly(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.Where(x => !x.Value.Remote);

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> FilterRemoteOnly(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.Where(x => x.Value.Remote);

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> FilterLocalOrRemote(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.Where(x => !x.Value.Remote).Concat(c.Where(x => x.Value.Remote));
        static IEnumerable<KeyValuePair<Object, ServiceInfo>> FilterRemoteAllLocal(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.Where(x => x.Value.Remote).Concat(c.Where(x => !x.Value.Remote));



        static readonly Func<IEnumerable<KeyValuePair<Object, ServiceInfo>>, IEnumerable<KeyValuePair<Object, ServiceInfo>>>[] Filters = new Func<IEnumerable<KeyValuePair<object, ServiceInfo>>, IEnumerable<KeyValuePair<object, ServiceInfo>>>[]
        {
            FilterAny,
            FilterLocalOnly,
            FilterRemoteOnly,
            FilterLocalOrRemote,
            FilterRemoteAllLocal,
        };

        #endregion//Filters

        #region Orders

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> OrderAny(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c;

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> OrderOldest(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.OrderBy(x => x.Value.Order);

        static IEnumerable<KeyValuePair<Object, ServiceInfo>> OrderNewest(IEnumerable<KeyValuePair<Object, ServiceInfo>> c) => c.OrderByDescending(x => x.Value.Order);



        static readonly Func<IEnumerable<KeyValuePair<Object, ServiceInfo>>, IEnumerable<KeyValuePair<Object, ServiceInfo>>>[] Orders = new Func<IEnumerable<KeyValuePair<object, ServiceInfo>>, IEnumerable<KeyValuePair<object, ServiceInfo>>>[]
        {
            OrderAny,
            OrderOldest,
            OrderNewest,
        };

        /// <summary>
        /// Get the first instance of a sequence in an order, same as the first item of Orders[order](c) but without sorting (a single pass):
        /// the sort is stable, so it's the first instance with the lowest (Oldest) / highest (Newest) order, or the first instance (Any)
        /// </summary>
        /// <param name="first">The first instance (if any)</param>
        /// <param name="c">The instances</param>
        /// <param name="order">The order, an invalid value throws an IndexOutOfRangeException (as the Orders lookup)</param>
        /// <returns>True if the sequence isn't empty</returns>
        static bool TryGetFirstInOrder(out KeyValuePair<Object, ServiceInfo> first, IEnumerable<KeyValuePair<Object, ServiceInfo>> c, ServiceInstanceOrders order)
        {
            _ = Orders[(int)order];
            using var e = c.GetEnumerator();
            if (!e.MoveNext())
            {
                first = default;
                return false;
            }
            var best = e.Current;
            switch (order)
            {
                case ServiceInstanceOrders.Oldest:
                    {
                        var o = best.Value.Order;
                        while (e.MoveNext())
                        {
                            var x = e.Current;
                            var xo = x.Value.Order;
                            if (xo < o)
                            {
                                best = x;
                                o = xo;
                            }
                        }
                    }
                    break;
                case ServiceInstanceOrders.Newest:
                    {
                        var o = best.Value.Order;
                        while (e.MoveNext())
                        {
                            var x = e.Current;
                            var xo = x.Value.Order;
                            if (xo > o)
                            {
                                best = x;
                                o = xo;
                            }
                        }
                    }
                    break;
            }
            first = best;
            return true;
        }

        #endregion//Orders


        #region Single instance

        /// <summary>
        /// Get the instance registered as the specified type
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="type">Filter instances</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public T Get<T>(ServiceInstanceTypes type = ServiceInstanceTypes.Any, String instanceName = null, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => Get<T>(out var _, type, instanceName, order);


        /// <summary>
        /// Get the instance registered as the specified type
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public T Get<T>(String instanceName, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => Get<T>(out var _, type, instanceName, order);

        /// <summary>
        /// Get the instance registered as the specified type
        /// </summary>
        /// <param name="t">The type of the object to get</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public Object Get(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => Get(out var _, t, type, null, order);

        /// <summary>
        /// Get the instance registered as the specified type
        /// </summary>
        /// <param name="t">The type of the object to get</param>
        /// <param name="type">Filter instances</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public Object Get(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, String instanceName = null, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => Get(out var _, t, type, instanceName, order);

        /// <summary>
        /// Get the instance registered as the specified type
        /// </summary>
        /// <param name="t">The type of the object to get</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public Object Get(Type t, String instanceName, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => Get(out var _, t, type, instanceName, order);

        /// <summary>
        /// Get the instance registered as the specified type and the associated information
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="info">Information about the instance</param>
        /// <param name="type">Filter instances</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public T Get<T>(out ServiceInfo info, ServiceInstanceTypes type = ServiceInstanceTypes.Any, String instanceName = null, ServiceInstanceOrders order = ServiceInstanceOrders.Newest)
        {
            var t = typeof(T);
            if (!TypeInstances.TryGetValue(t, out var x))
                throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
            IEnumerable<KeyValuePair<Object, ServiceInfo>> d = x;
            d = Filters[(int)type](d);
            if (String.IsNullOrEmpty(instanceName))
            {
                //  Only the first instance is needed, so it's found without sorting
                if (!TryGetFirstInOrder(out var v, d, order))
                    throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
                info = v.Value;
                info.OnUse();
                return (T)v.Key;
            }
            //  One pass search (no sort), the first instance with the name in the requested order
            if (TryFindFirst(out var n, x, GetFilterPasses(type, order), order, instanceName, false))
            {
                info = n.Value;
                info.OnUse();
                return (T)n.Key;
            }
            throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
        }

        /// <summary>
        /// Get the instance registered as the specified type and the associated information
        /// </summary>
        /// <param name="info">Information about the instance</param>
        /// <param name="t">The type of the object to get</param>
        /// <param name="type">Filter instances</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type</returns>
        public Object Get(out ServiceInfo info, Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, String instanceName = null, ServiceInstanceOrders order = ServiceInstanceOrders.Newest)
        {
            if (!TypeInstances.TryGetValue(t, out var x))
                throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
            IEnumerable<KeyValuePair<Object, ServiceInfo>> d = x;
            d = Filters[(int)type](d);
            if (String.IsNullOrEmpty(instanceName))
            {
                //  Only the first instance is needed, so it's found without sorting
                if (!TryGetFirstInOrder(out var v, d, order))
                    throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
                info = v.Value;
                info.OnUse();
                return v.Key;
            }
            //  One pass search (no sort), the first instance with the name in the requested order
            if (TryFindFirst(out var n, x, GetFilterPasses(type, order), order, instanceName, false))
            {
                info = n.Value;
                info.OnUse();
                return n.Key;
            }
            throw new Exception("No instance of type \"" + t.FullName + "\" is registered!");
        }


        /// <summary>
        /// Try to get the instance registered as the specified type 
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type or null if it doesn't exist</returns>
        public T TryGet<T>(ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) where T : class => TryGet<T>(out var _, type, order);

        /// <summary>
        /// Try to get the instance registered as the specified type 
        /// </summary>
        /// <param name="t">The type of the object to get</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type or null if it doesn't exist</returns>
        public Object TryGet(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) => TryGet(out var _, t, type, order);


        /// <summary>
        /// Try to get the instance registered as the specified type and the associated information
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="info">Information about the instance</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type or null if it doesn't exist</returns>
        public T TryGet<T>(out ServiceInfo info, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) where T : class
        {
            var t = typeof(T);
            info = null;
            if (!TypeInstances.TryGetValue(t, out var x))
                return null;
            IEnumerable<KeyValuePair<Object, ServiceInfo>> d = x;
            d = Filters[(int)type](d);
            //  Only the first instance is needed, so it's found without sorting
            if (!TryGetFirstInOrder(out var v, d, order))
                return null;
            info = v.Value;
            info.OnUse();
            return (T)v.Key;
        }

        /// <summary>
        /// Try to get the instance registered as the specified type and the associated information
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns></returns>
        public T TryGet<T>(String instanceName, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) where T : class
            => TryGet<T>(out var _, instanceName, type, order);

        /// <summary>
        /// Try to get the instance registered as the specified type and the associated information
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="info">Information about the instance</param>
        /// <param name="instanceName">An optional instance name</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns></returns>
        public T TryGet<T>(out ServiceInfo info, String instanceName, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest) where T : class
        {
            info = null;
            if (!TypeInstances.TryGetValue(typeof(T), out var x))
                return null;
            //  One pass search (no sort), the first instance (instanceName is null) or the first instance whose name starts with instanceName in the requested order
            if (!TryFindFirst(out var v, x, GetFilterPasses(type, order), order, instanceName, true))
                return null;
            info = v.Value;
            info.OnUse();
            return (T)v.Key;
        }


        /// <summary>
        /// Try to get the instance registered as the specified type and the associated information
        /// </summary>
        /// <param name="info">Information about the instance</param>
        /// <param name="t">The type of the object to get</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instance that matches the type or null if it doesn't exist</returns>
        public Object TryGet(out ServiceInfo info, Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Newest)
        {
            info = null;
            if (!TypeInstances.TryGetValue(t, out var x))
                return null;
            IEnumerable<KeyValuePair<Object, ServiceInfo>> d = x;
            d = Filters[(int)type](d);
            //  Only the first instance is needed, so it's found without sorting
            if (!TryGetFirstInOrder(out var v, d, order))
                return null;
            info = v.Value;
            info.OnUse();
            return v.Key;
        }

        #endregion//Single instance

        #region Multiple instances

        /// <summary>
        /// The passes of each filter (indexed by ServiceInstanceTypes, the same length as Filters): -1 = all instances, 0 = the local instances, 1 = the remote instances.
        /// Filters[type] is the concatenation of the passes (ex: LocalOrRemote is the local instances followed by the remote instances)
        /// </summary>
        static readonly sbyte[][] FilterPasses =
        [
            [-1],
            [0],
            [1],
            [0, 1],
            [1, 0],
        ];

        /// <summary>
        /// A single pass of all instances
        /// </summary>
        static readonly sbyte[] AllPass = [-1];

        /// <summary>
        /// Get the filter passes of a filter and order, an invalid filter or order throws an IndexOutOfRangeException (as the Filters / Orders lookups)
        /// </summary>
        static sbyte[] GetFilterPasses(ServiceInstanceTypes type, ServiceInstanceOrders order)
        {
            var passes = FilterPasses[(int)type];
            _ = Orders[(int)order];
            //  The order is unique per instance, so the sorted concatenation of LocalOrRemote / RemoteAllLocal is the same as all instances sorted
            if ((passes.Length > 1) && (order != ServiceInstanceOrders.Any))
                return AllPass;
            return passes;
        }

        /// <summary>
        /// True if an instance belongs to a filter pass
        /// </summary>
        static bool InPass(sbyte pass, ServiceInfo info) => (pass < 0) || ((pass != 0) == info.Remote);

        //  The order is unique per instance, so an unstable sort gives the same order as OrderBy / OrderByDescending
        static readonly Comparison<KeyValuePair<Object, ServiceInfo>> OldestFirst = static (x, y) => x.Value.Order.CompareTo(y.Value.Order);
        static readonly Comparison<KeyValuePair<Object, ServiceInfo>> NewestFirst = static (x, y) => y.Value.Order.CompareTo(x.Value.Order);

        /// <summary>
        /// Collect the instances of Orders[order](Filters[type](c)) (the same instances in the same order) into a buffer rented from the shared array pool.
        /// An invalid filter or order throws an IndexOutOfRangeException (as the Filters / Orders lookups)
        /// </summary>
        /// <param name="buffer">A buffer rented from ArrayPool.Shared, replaced by a larger one if needed (the old one is returned)</param>
        /// <param name="c">The instances</param>
        /// <param name="type">The filter</param>
        /// <param name="order">The order</param>
        /// <returns>The number of instances in the buffer</returns>
        static int Collect(ref KeyValuePair<Object, ServiceInfo>[] buffer, ConcurrentDictionary<Object, ServiceInfo> c, ServiceInstanceTypes type, ServiceInstanceOrders order)
        {
            var passes = GetFilterPasses(type, order);
            int count = 0;
            foreach (var pass in passes)
            {
                foreach (var x in c)
                {
                    if (!InPass(pass, x.Value))
                        continue;
                    var b = buffer;
                    if (count == b.Length)
                    {
                        var pool = ArrayPool<KeyValuePair<Object, ServiceInfo>>.Shared;
                        var n = pool.Rent(count * 2);
                        b.AsSpan(0, count).CopyTo(n);
                        pool.Return(b, true);
                        buffer = b = n;
                    }
                    b[count++] = x;
                }
            }
            if ((count > 1) && (order != ServiceInstanceOrders.Any))
                buffer.AsSpan(0, count).Sort(order == ServiceInstanceOrders.Oldest ? OldestFirst : NewestFirst);
            return count;
        }

        /// <summary>
        /// Get the instances of Orders[order](Filters[type](c)) as an array, OnUse is called for every returned instance
        /// </summary>
        static R[] GetMaterialized<R>(ConcurrentDictionary<Object, ServiceInfo> c, ServiceInstanceTypes type, ServiceInstanceOrders order, Func<KeyValuePair<Object, ServiceInfo>, R> get)
        {
            var pool = ArrayPool<KeyValuePair<Object, ServiceInfo>>.Shared;
            var buffer = pool.Rent(16);
            try
            {
                var count = Collect(ref buffer, c, type, order);
                return ToArray(buffer.AsSpan(0, count), get);
            }
            finally
            {
                pool.Return(buffer, true);
            }
        }

        /// <summary>
        /// Create the result array of some instances, OnUse is called for every instance
        /// </summary>
        static R[] ToArray<R>(ReadOnlySpan<KeyValuePair<Object, ServiceInfo>> s, Func<KeyValuePair<Object, ServiceInfo>, R> get)
        {
            var count = s.Length;
            if (count <= 0)
                return [];
            var r = new R[count];
            for (int i = 0; i < count; ++i)
            {
                var x = s[i];
                x.Value.OnUse();
                r[i] = get(x);
            }
            return r;
        }

        /// <summary>
        /// Find the first instance of Orders[order](Filters[type](c)) whose name matches (the first instance if <paramref name="instanceName"/> is null) without sorting, one pass per filter pass.
        /// </summary>
        /// <param name="found">The instance found</param>
        /// <param name="c">The instances</param>
        /// <param name="passes">The filter passes, from GetFilterPasses (validates the filter and order)</param>
        /// <param name="order">The order</param>
        /// <param name="instanceName">The name to find, null to find the first instance</param>
        /// <param name="prefix">True if a name matches when it starts with <paramref name="instanceName"/> (FastStartsWith), false if it's equal ignoring case</param>
        /// <returns>True if an instance was found</returns>
        static bool TryFindFirst(out KeyValuePair<Object, ServiceInfo> found, ConcurrentDictionary<Object, ServiceInfo> c, sbyte[] passes, ServiceInstanceOrders order, String instanceName, bool prefix)
        {
            var sorted = order != ServiceInstanceOrders.Any;
            var newest = order == ServiceInstanceOrders.Newest;
            bool have = false;
            KeyValuePair<Object, ServiceInfo> best = default;
            long bestOrder = 0;
            foreach (var pass in passes)
            {
                foreach (var x in c)
                {
                    var info = x.Value;
                    if (!InPass(pass, info))
                        continue;
                    if (instanceName != null)
                    {
                        if (!(prefix ? info.Name.FastStartsWith(instanceName) : String.Equals(info.Name, instanceName, StringComparison.OrdinalIgnoreCase)))
                            continue;
                    }
                    //  Unsorted: the first match in the filter order
                    if (!sorted)
                    {
                        found = x;
                        return true;
                    }
                    //  Sorted: the match with the lowest (Oldest) / highest (Newest) order
                    var o = info.Order;
                    if (have && (newest ? (o <= bestOrder) : (o >= bestOrder)))
                        continue;
                    best = x;
                    bestOrder = o;
                    have = true;
                }
            }
            found = best;
            return have;
        }

        /// <summary>
        /// Get the instances registered as the specified type
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instances that matches the type (a new array, the use count of every returned instance is incremented by this call)</returns>
        public IEnumerable<T> GetAll<T>(ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Any)
        {
            var t = typeof(T);
            if (!TypeInstances.TryGetValue(t, out var x))
                return [];
            return GetMaterialized(x, type, order, static x => (T)x.Key);
        }


        /// <summary>
        /// Get the instances registered as the specified type
        /// </summary>
        /// <param name="t">The type to get instances for</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instances that matches the type (a new array, the use count of every returned instance is incremented by this call)</returns>
        public IEnumerable<Object> GetAll(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Any)
        {
            if (!TypeInstances.TryGetValue(t, out var x))
                return [];
            return GetMaterialized(x, type, order, static x => x.Key);
        }

        /// <summary>
        /// Get the instances registered
        /// </summary>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instances (a new array, the use count of every returned instance is incremented by this call)</returns>
        public IEnumerable<Object> GetAll(ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Any)
        {
            if (order == ServiceInstanceOrders.Any)
                return GetMaterialized(Instances, type, order, static x => x.Key);
            //  Sorted: the cached ordered instances (MO-23), filtered
            var p = GetFilterPasses(type, order)[0];
            var all = GetOrderedInstances();
            var al = all.Length;
            var pool = ArrayPool<KeyValuePair<Object, ServiceInfo>>.Shared;
            var buffer = pool.Rent(al);
            try
            {
                int count = 0;
                if (order == ServiceInstanceOrders.Oldest)
                {
                    for (int i = 0; i < al; ++i)
                    {
                        var x = all[i];
                        if (InPass(p, x.Value))
                            buffer[count++] = x;
                    }
                }
                else
                {
                    for (int i = al - 1; i >= 0; --i)
                    {
                        var x = all[i];
                        if (InPass(p, x.Value))
                            buffer[count++] = x;
                    }
                }
                return ToArray(buffer.AsSpan(0, count), static x => x.Key);
            }
            finally
            {
                pool.Return(buffer, true);
            }
        }


        


        /// <summary>
        /// Get the instances registered as the specified type and the associated information
        /// </summary>
        /// <typeparam name="T">The type</typeparam>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instances that matches the type (a new array, the use count of every returned instance is incremented by this call)</returns>
        public IEnumerable<KeyValuePair<T, ServiceInfo>> GetAllInfo<T>(ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Any)
        {
            var t = typeof(T);
            if (!TypeInstances.TryGetValue(t, out var x))
                return [];
            return GetMaterialized(x, type, order, static x => new KeyValuePair<T, ServiceInfo>((T)x.Key, x.Value));
        }

        /// <summary>
        /// Get the instances registered as the specified type and the associated information
        /// </summary>
        /// <param name="t">The type to get instances for</param>
        /// <param name="type">Filter instances</param>
        /// <param name="order">Order of the instanes</param>
        /// <returns>The instances that matches the type (a new array, the use count of every returned instance is incremented by this call)</returns>
        public IEnumerable<KeyValuePair<Object, ServiceInfo>> GetAllInfo(Type t, ServiceInstanceTypes type = ServiceInstanceTypes.Any, ServiceInstanceOrders order = ServiceInstanceOrders.Any)
        {
            if (!TypeInstances.TryGetValue(t, out var x))
                return [];
            return GetMaterialized(x, type, order, static x => x);
        }


        #endregion//Multiple instances

        #region Info

        /// <summary>
        /// Get information about an instance
        /// </summary>
        /// <param name="o">The instance to get information about</param>
        /// <returns>Information about the instance or null if it isn't registered</returns>
        public ServiceInfo GetInfo(Object o)
        {
            Instances.TryGetValue(o, out var x);
            return x;
        }

        /// <summary>
        /// Get all unique registered instances
        /// </summary>
        public IEnumerable<Object> UniqueInstances => Instances.Keys;

        /// <summary>
        /// Get all unique registered instances, and the associated information about them
        /// </summary>
        public IEnumerable<KeyValuePair<Object, ServiceInfo>> UniqueInfoInstances => Instances;

        /// <summary>
        /// Get all unique registered instances in the order that they where registered
        /// </summary>
        public IEnumerable<Object> OrderedUniqueInstances
        {
            get
            {
                //  Lazy: the instances are read when the enumeration starts (as the OrderBy that this replaces)
                foreach (var x in GetOrderedInstances())
                    yield return x.Key;
            }
        }

        /// <summary>
        /// Get all unique registered instances in the order that they where registered, and the associated information about them
        /// </summary>
        public IEnumerable<KeyValuePair<Object, ServiceInfo>> OrderedUniqueInfoInstances
        {
            get
            {
                //  Lazy: the instances are read when the enumeration starts (as the OrderBy that this replaces)
                foreach (var x in GetOrderedInstances())
                    yield return x;
            }
        }

        /// <summary>
        /// Incremented after every change of Instances (invalidates OrderedInstancesCache)
        /// </summary>
        int InstancesVersion;

        sealed class OrderedInstances
        {
            public OrderedInstances(int version, KeyValuePair<Object, ServiceInfo>[] items)
            {
                Version = version;
                Items = items;
            }
            public readonly int Version;
            public readonly KeyValuePair<Object, ServiceInfo>[] Items;
        }

        volatile OrderedInstances OrderedInstancesCache;

        /// <summary>
        /// Get the current instances sorted by ServiceInfo.Order (registration order), the array is cached until an instance is registered or unregistered.
        /// Don't modify the returned array.
        /// </summary>
        KeyValuePair<Object, ServiceInfo>[] GetOrderedInstances()
        {
            var v = Volatile.Read(ref InstancesVersion);
            var c = OrderedInstancesCache;
            if ((c != null) && (c.Version == v))
                return c.Items;
            var l = new List<KeyValuePair<Object, ServiceInfo>>(Instances.Count);
            foreach (var x in Instances)
                l.Add(x);
            var a = l.ToArray();
            //  Order is unique per instance, an unstable sort gives the same order as OrderBy
            Array.Sort(a, static (x, y) => x.Value.Order.CompareTo(y.Value.Order));
            OrderedInstancesCache = new OrderedInstances(v, a);
            return a;
        }

        #endregion//Info

        #region Internals

        void AddType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type t, Object service, ServiceInfo info)
        {
            bool first = true;
            while (t != null)
            {
                var m = GetTypeInstance(t);
                if (!m.TryAdd(service, info))
                    return;
                if (first)
                {
                    first = false;
                    foreach (var x in t.GetInterfaces())
                    {
                        m = GetTypeInstance(x);
                        m.TryAdd(service, info);
                    }
                }
                if (t == typeof(Object))
                    return;
                t = t.BaseType;
            }
        }

        void RemoveType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type t, Object service)
        {
            bool first = true;
            while (t != null)
            {
                var m = GetTypeInstance(t);
                if (!m.TryRemove(service, out var info))
                    return;
                if (first)
                {
                    first = false;
                    foreach (var x in t.GetInterfaces())
                    {
                        m = GetTypeInstance(x);
                        m.TryRemove(service, out info);
                    }
                }
                if (t == typeof(Object))
                    return;
                t = t.BaseType;
            }
        }

        ConcurrentDictionary<Object, ServiceInfo> GetTypeInstance(Type t)
        {
            var xx = TypeInstances;
            ConcurrentDictionary<object, ServiceInfo> n = null;
            for (; ; )
            {
                if (xx.TryGetValue(t, out var v))
                    return v;
                n = n ?? new ConcurrentDictionary<object, ServiceInfo>();
                if (xx.TryAdd(t, n))
                    return n;
            }
        }


        readonly ConcurrentDictionary<Type, ConcurrentDictionary<Object, ServiceInfo>> TypeInstances = new ConcurrentDictionary<Type, ConcurrentDictionary<object, ServiceInfo>>();
        readonly ConcurrentDictionary<Object, ServiceInfo> Instances = new ConcurrentDictionary<object, ServiceInfo>();
        readonly ConcurrentDictionary<IServiceMessageListener, ServiceInfo> MessageListeners = new ConcurrentDictionary<IServiceMessageListener, ServiceInfo>();

        /// <summary>
        /// The listeners of <see cref="MessageListeners"/> as an array, with the <see cref="MessageListenerVersion"/> it was copied at: a message doesn't
        /// copy the keys (Keys takes every lock of the dictionary and returns a new list) unless a listener was added or removed since the last copy
        /// </summary>
        volatile Tuple<int, IServiceMessageListener[]> MessageListenerSnapshot;

        /// <summary>
        /// Incremented by every add or remove of a listener, a snapshot of another version is never used
        /// </summary>
        int MessageListenerVersion;

        void InvalidateMessageListeners() => Interlocked.Increment(ref MessageListenerVersion);

        IServiceMessageListener[] GetMessageListeners()
        {
            var v = Volatile.Read(ref MessageListenerVersion);
            var s = MessageListenerSnapshot;
            if ((s != null) && (s.Item1 == v))
                return s.Item2;
            //  The version is read before the copy: a change during the copy makes the stored snapshot old, so the next message copies again
            var a = MessageListeners.Keys.ToArray();
            MessageListenerSnapshot = Tuple.Create(v, a);
            return a;
        }



        #endregion//Internals

        #region Messaging

        /// <summary>
        /// Post a message to all listeners without blocking (messages will be delivered using a new task chain)
        /// </summary>
        /// <param name="key">Message key</param>
        /// <param name="data">Message data</param>
        public void PostMessage(String key, Object data) => TaskExt.StartNewAsyncChain(() => PostMessageAsync(key, data).ConfigureAwait(false));

        /// <summary>
        /// Post a message to all listeners and return a task that can be awaitable (all message will be delivered before it completes)
        /// </summary>
        /// <param name="key">Message key</param>
        /// <param name="data">Message data</param>
        /// <returns></returns>
        public Task PostMessageAsync(String key, Object data)
        {
            var k = GetMessageListeners();
            var kl = k.Length;
            if (kl <= 0)
                return Task.CompletedTask;
            if (kl == 1)
                return DeliverMessage(k[0], key, data);
            return k.ProcessAsync(v => DeliverMessage(v, key, data));
        }


        async Task DeliverMessage(IServiceMessageListener m, String key, Object data)
        {
            try
            {
                await m.OnServiceMessage(key, data).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ServiceMessageExceptions.OnException(ex);
            }
        }

        readonly ExceptionTracker ServiceMessageExceptions = new ExceptionTracker();

        #endregion//Messaging


        /// <summary>
        /// Check if a service is available
        /// </summary>
        /// <param name="serviceTypeName">The type name of the service</param>
        /// <returns>True if the service exist</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public bool HaveService(String serviceTypeName)
        {
            Type t;
            try
            {
                //  Client supplied name, don't load arbitrary types / assemblies
                t = TypeFinder.GetForData(serviceTypeName, typeof(Object));
            }
            catch (DataTypeNotAllowedException)
            {
                return false;
            }
            if (t == null)
                return false;
            return TryGet(t) != null;
        }

        #region Debug


        /// <summary>
        /// Get information about all registered services as table data
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(29)]
        [WebApiRequestCache(30)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, "Monitoring/{0}", "Loaded services", null, "IconTableServices", 30)]
        public TableData ServicesTable(TableDataRequest r) => TableDataTools.Get(r, 30000, Instances.Values);

        #endregion//Debug



        /// <summary>
        /// True if the service manager is paused
        /// </summary>
        public bool IsPaused { get; private set; }

        /// <summary>
        /// Pause all services that implement <see cref="IServicePausable"/> (in reverse registration order)
        /// </summary>
        /// <returns>True if the services were paused, false if already paused</returns>
        public bool Pause()
        {
            lock (this)
            {
                if (IsPaused)
                    return false;
                AddMessage("Service pausing");
                var a = GetOrderedInstances();
                for (int i = a.Length - 1; i >= 0; --i)
                {
                    var p = a[i].Key as IServicePausable;
                    p?.Pause();
                }
                IsPaused = true;
            }
            AddMessage("Service paused");
            return true;
        }

        /// <summary>
        /// Resume all services that implement <see cref="IServicePausable"/> (in registration order)
        /// </summary>
        /// <returns>True if the services were resumed, false if not paused</returns>
        public bool Resume()
        {
            lock (this)
            {
                if (!IsPaused)
                    return false;
                AddMessage("Service is resuming");
                foreach (var o in GetOrderedInstances())
                {
                    var p = o.Key as IServicePausable;
                    p?.Continue();
                }
                IsPaused = false;
            }
            AddMessage("Service has resumed");
            return true;
        }



        #region Stats


        bool AddHaveStats(IHaveStats h) => h != null && HaveStats.TryAdd(h, 0);

        bool RemoveHaveStats(IHaveStats h)
        {
            if (h == null)
                return false;
            if (!HaveStats.TryRemove(h, out var _))
                return false;
            var s = SavedStats;
            if (s == null)
                return true;
            try
            {
                s[h] = h.GetStats().ToArray();
            }
            catch
            {
            }
            return true;
        }

        readonly ConcurrentDictionary<IHaveStats, int> HaveStats = new();


        bool AddHavePerfMonitor(IPerfMonitored h) => h != null && HavePerfMonitor.TryAdd(h, 0);

        bool RemoveHavePerfMonitor(IPerfMonitored h)
        {
            if (h == null)
                return false;
            if (!HavePerfMonitor.TryRemove(h, out var _))
                return false;
            var s = SavedPerformance;
            if (s == null)
                return true;
            try
            {
                s[h] = h.PerfMon.ToArray();
            }
            catch
            {
            }
            return true;
        }


        readonly ConcurrentDictionary<IPerfMonitored, int> HavePerfMonitor = new();


        /// <summary>
        /// Dump the saved service stats and performance data as html tables (if any was saved)
        /// </summary>
        /// <param name="baseName">Base file name, "_Stats.html" and "_Performance.html" is appended</param>
        /// <returns>A task that completes when the files are written</returns>
        public async Task DumpStats(String baseName)
        {
            {
                var s = SavedStats;
                if (s != null)
                {
                    var ss = s.SelectMany(y => y.Value).Concat(GetStats(false));
                    var fn = baseName + "_Stats.html";
                    try
                    {
                        AddMessage(MessageLevels.Debug, $"Dumping stats to \"{fn}\"");
                        var t = TableDataTools.Get(new TableDataRequest
                        {
                            MaxRowCount = 10000,
                        }, ss, "Service Manager Stats");
                        var f = await HtmlTableDataExporter.Simple.Export(t).ConfigureAwait(false);
                        await PathExt.EnsureCanWriteFileAsync(fn).ConfigureAwait(false);
                        await File.WriteAllBytesAsync(fn, f.Data).ConfigureAwait(false);
                        AddMessage(MessageLevels.Info, $"Dumped stats to \"{fn}\"");
                    }
                    catch (Exception ex)
                    {
                        AddMessage(MessageLevels.Warning, $"Failed to dump stats to \"{fn}\"", ex);
                    }
                }
            }
            {
                var s = SavedPerformance;
                if (s != null)
                {
                    var fn = baseName + "_Performance.html";
                    try
                    {
                        var ss = s.SelectMany(y => y.Value).Concat(PerfMon);
                        AddMessage(MessageLevels.Debug, $"Dumping peformance stats to \"{fn}\"");
                        var t = TableDataTools.Get(new TableDataRequest
                        {
                            MaxRowCount = 10000,
                        }, ss, "Service Manager Performance Stats");
                        var f = await HtmlTableDataExporter.Simple.Export(t).ConfigureAwait(false);
                        await PathExt.EnsureCanWriteFileAsync(fn).ConfigureAwait(false);
                        await File.WriteAllBytesAsync(fn, f.Data).ConfigureAwait(false);
                        AddMessage(MessageLevels.Info, $"Dumped peformance stats to \"{fn}\"");
                    }
                    catch (Exception ex)
                    {
                        AddMessage(MessageLevels.Warning, $"Failed to dump peformance stats to \"{fn}\"", ex);
                    }
                }
            }
        }


        /// <summary>
        /// Return all stats
        /// </summary>
        /// <returns></returns>
        public IEnumerable<Stats> GetStats(bool includeServices = true)
        {
            const String sys = nameof(ServiceManager);
            yield return new Stats(sys, nameof(Monitor.LockContentionCount), Monitor.LockContentionCount, "The number of times there was contention when trying to take the monitor's lock");
            yield return new Stats(sys, "Services", Instances.Count, "The number of service instances registered in the service manager");
            foreach (var x in Stats.SafeGetStats(EnvInfo.GetStats))
               yield return x;
            foreach (var x in Stats.SafeGetStats(MovingAverage.GetGlobalStats))
                yield return x;
            foreach (var x in Stats.SafeGetStats(TaskExt.GetEventExceptionStats))
                yield return x;
            if (includeServices)
            {
                foreach (var s in HaveStats.Keys)
                {
                    foreach (var x in Stats.SafeGetStats(s.GetStats))
                        yield return x;
                }
            }
            foreach (var x in Stats.SafeGetStats(() => FileExs.GetStats(sys, "FileExs.")))
                yield return x;
            foreach (var x in Stats.SafeGetStats(PlatformTools.Current.GetStats))
                yield return x;
            foreach (var x in Stats.SafeGetStats(() => Scheduler.TaskExceptions.GetStats(sys, "SchedulerEx.")))
                yield return x;
        }

        /// <summary>
        /// Return all perfmonitors
        /// </summary>
        /// <returns></returns>
        public IEnumerable<IPerfEntry> GetPerformanceEntries(bool onlyApis = false)
        {
            if (!onlyApis)
            {
                foreach (var x in PerfMon)
                    yield return x;
                foreach (var s in HavePerfMonitor.Keys)
                {
                    foreach (var x in s.PerfMon)
                        yield return x;
                }
            }
            else
            {
                foreach (var s in HavePerfMonitor.Keys)
                {
                    foreach (var x in s.PerfMon)
                        if (x.System == "API")
                            yield return x;
                }
            }
        }

        /// <summary>
        /// Get statistics for all registered services as table data
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1, WebApiCaches.Globally)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        public Task<TableData> StatsTable(TableDataRequest r, HttpServerRequest context) => TableDataTools.Get(context, r, 1000, GetStats());

        /// <summary>
        /// A list of all scheduled (upcoming) tasks
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        [WebMenuTable(null, "Monitoring/{0}", "Scheduled tasks", null, "icons/clock.svg", 31)]
        public TableData SchedulerTable(TableDataRequest r) => TableDataTools.Get(r, 2000, Scheduler.AllScheduled, "Scheduled tasks").WithCard("+task@services/cards");

        /// <summary>
        /// The pre-processed tokens of "debug,ops" (users that can see the system performance entries)
        /// </summary>
        static readonly IReadOnlyList<String> DebugOpsTokens = Authorization.GetRequiredTokens("debug,ops");

        /// <summary>
        /// Get performance information
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.OpsDev)]
        [WebApiClientCache(1)]
        [WebApiRequestCache(1)]
        [WebApiCompression(WebDefaults.DynamicCompression)]
        [WebMenuTable(null, "Monitoring/{0}", "Performance", null, "IconTablePerformance", 10)]
        public TableData PerfTable(TableDataRequest r, HttpServerRequest context)
        {
            AddPerfTableApi(context.LocalUrl);
            bool onlyApi = !context.Session.Auth.IsValid(DebugOpsTokens);
            var data = TableDataTools.Get(r, 1000, GetPerformanceEntries(onlyApi));
            if (onlyApi)
                data = TableDataTools.HideColumn(data, nameof(IPerfEntry.System));
            return data;
        }


        /// <summary>
        /// Get performance monitor information
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context">Automatically populated by the request handler, don't use</param>
        /// <returns>Table data</returns>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        [WebApiClientCache(30)]
        [WebApiRequestCache(30)]
        [WebMenuTable(null, "Monitoring/{0}", "Performance monitors", null, "IconTablePerfSystem", 11)]
        public TableData PerfSystemsTable(TableDataRequest r, HttpServerRequest context)
        {
            AddPerfTableApi(context.LocalUrl);
            return TableDataTools.Get(r, 30000, HavePerfMonitor.Keys.Select(x => x.PerfMon));
        }

        /// <summary>
        /// The local urls of the performance tables (<see cref="PerfTable"/>, <see cref="PerfSystemsTable"/>): their cached responses are
        /// removed when a performance monitor is toggled or reset (locked: the table requests add to it concurrently)
        /// </summary>
        readonly HashSet<String> PerfTableApis = new HashSet<string>(StringComparer.Ordinal);

        void AddPerfTableApi(String localUrl)
        {
            var tab = PerfTableApis;
            lock (tab)
                tab.Add(localUrl);
        }

        /// <summary>
        /// Remove the cached responses of the performance tables, so the next request shows the change.
        /// Both tables take the request context, so they are cached per session (<see cref="WebApiCaches.AutoDetect"/>): the session
        /// caches are cleared too. Before, only the global cache was, so the tables showed the old state for up to 30 s and a second
        /// click on the "Enabled" switch toggled it back (owner report 4 #11).
        /// </summary>
        void InvalidatePerfTables()
        {
            var s = Server;
            if (s == null)
            {
                s = TryGet<HttpServerBase>();
                Server = s;
            }
            if (s == null)
                return;
            var tab = PerfTableApis;
            bool isPerfTable(String localUrl)
            {
                lock (tab)
                    return tab.Contains(localUrl);
            }
            s.InvalidateCacheEverywhere(isPerfTable);
        }


        /// <summary>
        /// Toggle performance monitor on/off
        /// </summary>
        /// <param name="systemName">The name of the system</param>
        /// <returns>True when toggled (never false: an unknown system is a 409 with the reason)</returns>
        /// <exception cref="SysWeaver.Net.HttpResponseException">409: no performance monitor with that system name (any more)</exception>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        public bool TogglePerformanceMonitor(String systemName)
        {
            foreach (var x in HavePerfMonitor.Keys)
            {
                var i = x.PerfMon;
                if (i.System == systemName)
                {
                    i.Enabled ^= true;
                    InvalidatePerfTables();
                    return true;
                }
            }
            throw SysWeaver.Net.HttpResponseException.Gone("There is no performance monitor named " + systemName.ToQuoted() + " (any more): refresh the table");
        }

        HttpServerBase Server;

        /// <summary>
        /// Reset a performance monitor
        /// </summary>
        /// <param name="systemName">The name of the system</param>
        /// <returns>True when reset (never false: an unknown system is a 409 with the reason)</returns>
        /// <exception cref="SysWeaver.Net.HttpResponseException">409: no performance monitor with that system name (any more)</exception>
        [WebApi("debug/{0}")]
        [WebApiAuth(Roles.Ops)]
        public bool ResetPerformanceMonitor(String systemName)
        {
            foreach (var x in HavePerfMonitor.Keys)
            {
                var i = x.PerfMon;
                if (i.System == systemName)
                {
                    i.Reset();
                    if (!i.Enabled)
                        i.Enabled = true;
                    InvalidatePerfTables();
                    return true;
                }
            }
            throw SysWeaver.Net.HttpResponseException.Gone("There is no performance monitor named " + systemName.ToQuoted() + " (any more): refresh the table");
        }

        #endregion//Stats

        /// <summary>
        /// Determine if a type is a micro service
        /// </summary>
        /// <param name="t"></param>
        /// <returns></returns>
        public static bool IsMicroService(Type t)
        {
            var cache = CacheIsMicroService;
            if (cache.TryGetValue(t, out var res))
                return res;
            foreach (var x in ServiceTypes)
            {
                if (x.IsAssignableFrom(t))
                {
                    cache[t] = true;
                    return true;
                }
            }
            foreach (var x in ServiceAttributes)
            {
                if (t.GetCustomAttribute(x) != null)
                {
                    cache[t] = true;
                    return true;
                }
            }
            cache[t] = false;
            return false;
        }

        static readonly ConcurrentDictionary<Type, bool> CacheIsMicroService = new ConcurrentDictionary<Type, bool>();


        /// <summary>
        /// Types (interfaces) that mark a type as a service
        /// </summary>
        public static readonly IReadOnlyList<Type> ServiceTypes = [
            typeof(IRemoteApi),
            typeof(ISerializerType),
            typeof(ICompType),
            typeof(Security.ICertificateProvider),
        ];

        /// <summary>
        /// Attributes that mark a type as a service
        /// </summary>
        public static readonly IReadOnlyList<Type> ServiceAttributes = [
            typeof(IsMicroServiceAttribute),
            typeof(RequiredDepAttribute),
            typeof(OptionalDepAttribute),
        ];

        #region One time pad

        PeriodicTask PruneTask;


        readonly long OneTimePadLifeTime = TimeSpan.FromSeconds(10).Ticks;

        readonly long OneTimePadRemoveTime = TimeSpan.FromSeconds(11).Ticks;

        bool Prune()
        {
            var tokens = OneTimePads;
            var queue = OneTimePadQueue;
            var now = DateTime.UtcNow.Ticks;
            while (queue.TryPeek(out var i))
            {
                if (i.Item1 > now)
                    break;
                tokens.TryRemove(i.Item2, out var _);
                queue.TryDequeue(out i);
            }
            //  Every 10 seconds (this runs every 2 s): log new failures of the exception trackers (rate limited, see LogNewProblems)
            if ((++PruneCount % ProblemLogPruneCycles) == 0)
                LogNewProblems();
            return true;
        }

        long PruneCount;

        readonly ConcurrentDictionary<String, String> OneTimePads = new ConcurrentDictionary<string, String>(StringComparer.Ordinal);
        readonly ConcurrentQueue<Tuple<long, String>> OneTimePadQueue = new ConcurrentQueue<Tuple<long, string>>();

        /// <summary>
        /// Create a new one time pad to use for login
        /// </summary>
        /// <returns>A one time pad string</returns>
        public String CreateOneTimePad(String payload)
        {
            var tokens = OneTimePads;
            String token;
            using (var r = new SecureRng())
            {
                for (; ; )
                {
                    token = r.GetTimeStampGuid24();
                    if (tokens.TryAdd(token, payload))
                        break;
                }
            }
            OneTimePadQueue.Enqueue(Tuple.Create(DateTime.UtcNow.Ticks + OneTimePadRemoveTime, token));
            return token;
        }

        /// <summary>
        /// Consume a one time pad (test if it's valid and remove it)
        /// </summary>
        /// <param name="oneTimePad">The one time pad to consume</param>
        /// <param name="payload">The payload if valid</param>
        /// <returns>True if the one time pad was valid, else false</returns>
        public bool TryConsumeOneTimePad(String oneTimePad, out String payload)
        {
            if (!OneTimePads.TryRemove(oneTimePad, out payload))
                return false;
            var expTime = SecureRng.GetTimeStampFromGuid(oneTimePad) + OneTimePadLifeTime;
            var now = DateTime.UtcNow.Ticks;
            return expTime > now;
        }

        /// <summary>
        /// Look at the data for a one time pad (do NOT use since in most cases it should be consumed as well) 
        /// </summary>
        /// <param name="oneTimePad">The one time pad to consume</param>
        /// <param name="payload">The payload if valid</param>
        /// <returns>True if the one time pad was valid, else false</returns>
        public bool InspectOneTimePad(String oneTimePad, out String payload)
            => OneTimePads.TryGetValue(oneTimePad, out payload);

        #endregion//One time pad

        #region Extension editors

        /// <summary>
        /// Add an editor url for a file extension
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="url">The url format to use for editing.
        /// The url should be from the site root (applications typically need to prefix with "../" etc)
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </param>
        /// <returns>True if extension was added</returns>
        public bool TryAddExtensionEditor(String extension, String url)
            => Editors.TryAdd(extension.FastTrimStartToLower('.'), url);


        /// <summary>
        /// Remove an extension editor
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="url">The url format to used for editing from site root.
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </param>
        /// <returns>True if extension was removed</returns>
        public bool TryRemoveExtensionEditor(String extension, out String url)
            => Editors.TryRemove(extension.FastTrimStartToLower('.'), out url);

        /// <summary>
        /// Get an editor url fro a file extension
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <returns>
        /// null if the extension doesn't have a handle, else the url format to use (from site root).
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public String GetExtensionEditorFormat(String extension)
            => Editors.TryGetValue(extension.FastTrimStartToLower('.'), out var url) ? url : null;

        /// <summary>
        /// Get the extension editor url
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="read">The url to use for reading (use "../" to get to site root, editors should always be one folder in from site root)</param>
        /// <param name="save">The url to use for saving the file, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile</param>
        /// <param name="delete">The url to use for deleting the file, argument should be EditFile</param>
        /// <returns></returns>
        public String GetExtensionEditor(String extension, String read, String save = null, String delete = null)
        {
            var fmt = GetExtensionEditorFormat(extension);
            if (fmt == null)
                return null;
            return String.Format(fmt, read ?? "", save ?? null, delete ?? null);
        }

        /// <summary>
        /// Get the url to use for editing an url
        /// </summary>
        /// <param name="r">The read and optional save and delete urls</param>
        /// <returns>The url to use for editing (or null if no editor exists)</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCache(15)]
        public String GetExtensionEditor(EditFileRequest r)
        {
            var read = r.Read;
            if (read == null)
                return null;
            var ext = read.SplitFirst('?');
            var i = ext.LastIndexOf('.');
            if (i < 0)
                return null;
            ext = ext.Substring(i + 1);
            var x = GetExtensionEditor(ext, read, r.Save, r.Delete);
            if (x != null)
                return x;
            return GetExtensionViewer(ext, read);
        }

        readonly SemiFrozenDictionary<String, String> Editors = new SemiFrozenDictionary<string, string>(StringComparer.Ordinal);

        #endregion//Extension editors

        #region Extension viewers

        /// <summary>
        /// Add an viewer url for a file extension
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="url">The url format to use for editing.
        /// The url should be from the site root (applications typically need to prefix with "../" etc)
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </param>
        /// <returns>True if extension was added</returns>
        /// <remarks>The viewer is also registered for all mime types of the extension (unless a viewer is already registered for the mime type), see <see cref="GetMimeViewerFormat(string)"/></remarks>
        public bool TryAddExtensionViewer(String extension, String url)
        {
            var ext = extension.FastTrimStartToLower('.');
            if (!Viewers.TryAdd(ext, url))
                return false;
            lock (MimeViewers)
                foreach (var mime in GetExtensionMimes(ext))
                    MimeViewers.TryAdd(mime, Tuple.Create(url, ext));
            return true;
        }


        /// <summary>
        /// Remove an extension viewer
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="url">The url format to used for editing from site root.
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </param>
        /// <returns>True if extension was removed</returns>
        /// <remarks>The mime types that was registered by the extension are removed (and re-registered by another extension with the same mime type if one exists)</remarks>
        public bool TryRemoveExtensionViewer(String extension, out String url)
        {
            var ext = extension.FastTrimStartToLower('.');
            if (!Viewers.TryRemove(ext, out url))
                return false;
            lock (MimeViewers)
            {
                foreach (var mime in GetExtensionMimes(ext))
                {
                    if (!MimeViewers.TryGetValue(mime, out var v) || (v.Item2 != ext))
                        continue;
                    MimeViewers.TryRemove(mime, out _);
                    //  Another extension of the same mime type (ex: "jpeg" when "jpg" is removed)
                    foreach (var kv in Viewers)
                        if (GetExtensionMimes(kv.Key).Contains(mime, StringComparer.Ordinal) && MimeViewers.TryAdd(mime, Tuple.Create(kv.Value, kv.Key)))
                            break;
                }
            }
            return true;
        }

        /// <summary>
        /// Get all mime types (lower case, without any parameters) of a file extension: the mime type of the extension and any other mime type that lists the extension
        /// </summary>
        /// <param name="ext">The extension (lower case without the leading dot)</param>
        /// <returns>The mime types</returns>
        static List<String> GetExtensionMimes(String ext)
        {
            var res = new List<String>();
            if (MimeTypeMap.TryGetMimeType(ext, out var m, false) && !String.IsNullOrEmpty(m.Item1))
                res.Add(NormalizeMime(m.Item1));
            var dotExt = "." + ext;
            foreach (var e in MimeTypeMap.AllMimeEntries)
            {
                var exts = e.Extensions;
                if (String.IsNullOrEmpty(exts) || String.IsNullOrEmpty(e.Mime))
                    continue;
                foreach (var x in exts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!String.Equals(x, dotExt, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var mime = NormalizeMime(e.Mime);
                    if (!res.Contains(mime))
                        res.Add(mime);
                    break;
                }
            }
            return res;
        }

        /// <summary>
        /// The mime type without parameters, in lower case, ex: "Text/Plain; charset=UTF-8" => "text/plain"
        /// </summary>
        static String NormalizeMime(String mime)
        {
            var i = mime.IndexOf(';');
            if (i >= 0)
                mime = mime.Substring(0, i);
            return mime.Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Get a viewer url for a mime type (the viewers are registered by file extension, see <see cref="TryAddExtensionViewer(string, string)"/>)
        /// </summary>
        /// <param name="mime">The mime type, ex: "image/png" or "text/markdown; charset=UTF-8" (case and parameters are ignored)</param>
        /// <returns>
        /// null if the mime type doesn't have a viewer, else the url format to use (from site root).
        /// {0} is the read url (the caller is responsible for any url encoding).
        /// </returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public String GetMimeViewerFormat(String mime)
        {
            if (String.IsNullOrWhiteSpace(mime))
                return null;
            return MimeViewers.TryGetValue(NormalizeMime(mime), out var v) ? v.Item1 : null;
        }

        /// <summary>
        /// Get the viewer url for some data of a mime type
        /// </summary>
        /// <param name="mime">The mime type, ex: "image/png" (case and parameters are ignored)</param>
        /// <param name="read">The url to use for reading (inserted as is, the caller is responsible for any url encoding)</param>
        /// <returns>The viewer url or null if the mime type doesn't have a viewer</returns>
        public String GetMimeViewer(String mime, String read)
        {
            var fmt = GetMimeViewerFormat(mime);
            if (fmt == null)
                return null;
            return String.Format(fmt, read ?? "");
        }

        /// <summary>
        /// Key is the mime type (lower case without parameters), value is the viewer url format and the extension that registered it
        /// </summary>
        readonly SemiFrozenDictionary<String, Tuple<String, String>> MimeViewers = new SemiFrozenDictionary<String, Tuple<String, String>>(StringComparer.Ordinal);

        /// <summary>
        /// Get an viewer url fro a file extension
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <returns>
        /// null if the extension doesn't have a handle, else the url format to use (from site root).
        /// {0} is the read url.
        /// {1} is the save url, argument should be one of the EditSave*File objects. Ex: EditSaveTextFile.
        /// {2} is the delete url, argument should be EditFile
        /// </returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic]
        public String GetExtensionViewerFormat(String extension)
            => Viewers.TryGetValue(extension.FastTrimStartToLower('.'), out var url) ? url : null;

        /// <summary>
        /// Get the extension viewer url
        /// </summary>
        /// <param name="extension">The file extension, preferable lowercase without the leading dot</param>
        /// <param name="read">The url to use for reading (use "../" to get to site root, viewers should always be one folder in from site root)</param>
        /// <returns></returns>
        public String GetExtensionViewer(String extension, String read)
        {
            var fmt = GetExtensionViewerFormat(extension);
            if (fmt == null)
                return null;
            return String.Format(fmt, read ?? "");
        }

        /// <summary>
        /// Get the url to use for editing an url
        /// </summary>
        /// <param name="read">The url to use for reading (use "../" to get to site root, viewers should always be one folder in from site root)</param>
        /// <returns>The url to use for editing (or null if no viewer exists)</returns>
        [WebApi]
        [WebApiClientCacheStatic]
        [WebApiRequestCache(15)]
        public String GetExtensionViewer(String read)
        {
            if (read == null)
                return null;
            var ext = read.SplitFirst('?');
            var i = ext.LastIndexOf('.');
            if (i < 0)
                return null;
            ext = ext.FastToLower(i + 1);
            var x = GetExtensionViewer(ext, read);
            if (x != null)
                return x;
            if (WebFiles.Contains(ext))
                return read;
            return GetExtensionEditor(ext, read);
        }

        static readonly IReadOnlySet<String> WebFiles = ReadOnlyData.Set(
            "html",
            "htm",
            "svg"
            );


        readonly SemiFrozenDictionary<String, String> Viewers = new SemiFrozenDictionary<string, string>(StringComparer.Ordinal);

        #endregion//Extension viewers

        #region Files

        /// <summary>
        /// Get all text files as a table
        /// </summary>
        /// <param name="r"></param>
        /// <param name="context"></param>
        /// <param name="refreshRate"></param>
        /// <returns></returns>
        public TableData TextFilesTable(TableDataRequest r, HttpServerRequest context, int refreshRate = 15000)
            => TableDataTools.Get(r, refreshRate, GetTextFiles(context));

        /// <summary>
        /// Test if a user may read a text file, using the pre-processed tokens when the producer supplied them
        /// </summary>
        static bool CanRead(Authorization a, TextFile f)
        {
            var tokens = f.AuthTokens;
            return tokens != null ? a.IsValid(tokens) : a.IsValid(f.Auth);
        }

        /// <summary>
        /// Get all available text files
        /// </summary>
        /// <param name="context"></param>
        /// <returns></returns>
        public IEnumerable<TextFile> GetTextFiles(HttpServerRequest context)
        {
            var a = context.Session.Auth;
            foreach (var x in UniqueInstances)
            {
                var t = x as IHaveTextFiles;
                if (t == null)
                    continue;
                foreach (var f in t.GetTextFiles())
                {
                    if (!CanRead(a, f))
                        continue;
                    var o = f.OpenParams;
                    if (o == null)
                        f.OpenParams = "";
                    else
                    {
                        var l = o.Length;
                        if ((l > 0) && (o[l - 1] != '&'))
                            f.OpenParams += '&';
                    }
                    yield return f;
                }
            }
        }

        /// <summary>
        /// Read a text file
        /// </summary>
        /// <param name="name">Name of the file</param>
        /// <param name="context"></param>
        /// <returns>The data contained is the table ref</returns>
        public async Task<ReadOnlyMemory<Byte>> ReadTextFile(String name, HttpServerRequest context)
        {
            var a = context.Session.Auth;
            var fe = FileExs;
            foreach (var x in UniqueInstances)
            {
                var t = x as IHaveTextFiles;
                if (t == null)
                    continue;
                foreach (var f in t.GetTextFiles())
                {
                    //  Only the requested file, with it's own auth
                    if (!String.Equals(f.Name, name, StringComparison.Ordinal))
                        continue;
                    if (!CanRead(a, f))
                        continue;
                    try
                    {
                        var d = await t.TryReadTextFile(name).ConfigureAwait(false);
                        if (!d.IsEmpty)
                            return d;
                    }
                    catch (Exception ex)
                    {
                        fe.OnException(ex);
                    }
                    break;
                }
            }
            return ReadOnlyMemory<Byte>.Empty;
        }

        /// <summary>
        /// Optional function used to delete files (returns the exception if it failed, null on success)
        /// </summary>
        public Func<String, Task<Exception>> FileDeleter;

        readonly ExceptionTracker FileExs = new ExceptionTracker();

        #endregion//Files


    }


    

    public static class ServiceManagerExt
    {

        /// <summary>
        /// Get a registered instance now or later
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="sm"></param>
        /// <param name="whenReady">Called either directly (if it's available) or whenever it becomes available</param>
        /// <returns>null or an IDisposable, call Dispose on exit</returns>
        public static IDisposable GetWhenReady<T>(this ServiceManager sm, Action<T> whenReady) where T : class
        {
            var t = sm.TryGet<T>();
            if (t != null)
            {
                whenReady(t);
                return null;
            }
            var state = new State();
            void OnReg(Object o, ServiceInfo info)
            {
                var ot = o as T;
                if (ot == null)
                    return;
                state.Dispose();
                whenReady(ot);
            }
            state.Remove = () => sm.OnServiceAdded -= OnReg;
            sm.OnServiceAdded += OnReg;
            return state;
        }

        sealed class State : IDisposable
        {
            public void Dispose()
            {
                Interlocked.Exchange(ref Remove, null)?.Invoke();
            }
            public Action Remove;
        }


        private static void Sm_OnServiceAdded(object arg1, ServiceInfo arg2)
        {
            throw new NotImplementedException();
        }
    }




}
