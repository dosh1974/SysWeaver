using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Serialization;

namespace SysWeaver.Ipc
{

    /// <summary>
    /// The base class of the generated types, internal use only (must be public to be inherited by the generated type).
    /// </summary>
    public class IpcProxy : DispatchProxy, IIpcClient
    {
        IpcClient Client;
        FrozenDictionary<MethodInfo, IpcClientMethod> Methods;

        internal void Init(IpcClient client, FrozenDictionary<MethodInfo, IpcClientMethod> methods)
        {
            Client = client;
            Methods = methods;
        }

        /// <inheritdoc/>
        public String PipeName => Client.PipeName;

        /// <summary>
        /// Shows the pipe name
        /// </summary>
        public override string ToString() => "[IPC] " + PipeName.ToQuoted();

        /// <inheritdoc/>
        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            if (Methods.TryGetValue(targetMethod, out var m))
                return m.Invoke(Client, args);
            //  IDisposable.Dispose is the only method that isn't a call
            Client.Dispose();
            return null;
        }

        //  Explicit: the generated type implements the methods of the interface, including Dispose (a public Dispose here can't be overridden)
        void IDisposable.Dispose() => Client.Dispose();
    }


    /// <summary>
    /// How to call one method of an interface.
    /// </summary>
    sealed class IpcClientMethod
    {
        static readonly ConcurrentDictionary<Type, FrozenDictionary<MethodInfo, IpcClientMethod>> Cache = new();

        /// <summary>
        /// Get all methods of an interface (validates the interface).
        /// </summary>
        public static FrozenDictionary<MethodInfo, IpcClientMethod> GetAll(Type t) => Cache.GetOrAdd(t, Build);

        static FrozenDictionary<MethodInfo, IpcClientMethod> Build(Type t)
        {
            var tn = t.FullName.ToQuoted();
            if (!t.IsInterface)
                throw new NotSupportedException("Only interfaces may be used, type " + tn + " is NOT an interface!");
            if (!typeof(IDisposable).IsAssignableFrom(t))
                throw new NotSupportedException("The interface must inherit the IDisposable interface, type " + tn + " do NOT inherit IDisposable!");
            var d = new Dictionary<MethodInfo, IpcClientMethod>();
            var names = new HashSet<String>(StringComparer.Ordinal);
            foreach (var i in (IEnumerable<Type>)[t, .. t.GetInterfaces()])
            {
                if (i == typeof(IDisposable))
                    continue;
                foreach (var member in i.GetMembers(BindingFlags.Instance | BindingFlags.Public))
                {
                    if ((member is not MethodInfo m) || m.IsSpecialName || m.IsGenericMethod)
                        throw new NotSupportedException("Only (non generic) methods are allowed, member " + member.Name.ToQuoted() + " in type " + i.FullName.ToQuoted() + " is NOT!");
                    var name = IpcApiAttribute.GetFullName(i, m);
                    if (!names.Add(name))
                        throw new NotSupportedException("The name " + name.ToQuoted() + " is used by more than one method in type " + tn + ", use [IpcApi(\"name\")] to give them different names!");
                    d.Add(m, new IpcClientMethod(name, m));
                }
            }
            return d.ToFrozenDictionary();
        }

        IpcClientMethod(String name, MethodInfo m)
        {
            Name = name;
            var ps = m.GetParameters();
            Writers = new Func<ISerializer, Object, ReadOnlyMemory<Byte>>[ps.Length];
            CancelIndex = -1;
            for (int i = 0; i < ps.Length; ++i)
            {
                var pt = ps[i].ParameterType;
                if (pt == typeof(CancellationToken))
                {
                    CancelIndex = i;
                    continue;
                }
                if (pt.IsByRef || pt.IsByRefLike)
                    throw new NotSupportedException("The parameter " + ps[i].Name.ToQuoted() + " of method " + m.Name.ToQuoted() + " can't be sent!");
                ++ArgCount;
                Writers[i] = MakeGeneric<Func<ISerializer, Object, ReadOnlyMemory<Byte>>>(nameof(WriteArg), pt);
            }
            if (ArgCount > 255)
                throw new NotSupportedException("Too many parameters in method " + m.Name.ToQuoted());
            var rt = m.ReturnType;
            var gt = rt.IsGenericType ? rt.GetGenericTypeDefinition() : null;
            if (rt == typeof(Task))
                Invoke = CallVoid;
            else if (rt == typeof(ValueTask))
                Invoke = (c, a) => new ValueTask(CallVoid(c, a));
            else if (gt == typeof(Task<>))
                Invoke = MakeGenericInstance(nameof(CallTask), rt.GenericTypeArguments[0]);
            else if (gt == typeof(ValueTask<>))
                Invoke = MakeGenericInstance(nameof(CallValueTask), rt.GenericTypeArguments[0]);
            else
                throw new NotSupportedException("Invalid return type " + rt.FullName.ToQuoted() + " of method " + m.Name.ToQuoted() + ", interface methods must return a Task, Task<T>, ValueTask or ValueTask<T>!");
        }

        static T MakeGeneric<T>(String method, Type t) where T : Delegate
            => typeof(IpcClientMethod).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(t).CreateDelegate<T>();

        Func<IpcClient, Object[], Object> MakeGenericInstance(String method, Type t)
            => typeof(IpcClientMethod).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).MakeGenericMethod(t).CreateDelegate<Func<IpcClient, Object[], Object>>(this);

        public readonly String Name;
        /// <summary>
        /// Execute a call, returns the task of the return type of the method
        /// </summary>
        public readonly Func<IpcClient, Object[], Object> Invoke;
        readonly Func<ISerializer, Object, ReadOnlyMemory<Byte>>[] Writers;
        readonly int ArgCount;
        readonly int CancelIndex;

        static ReadOnlyMemory<Byte> WriteArg<T>(ISerializer s, Object o) => s.Serialize((T)o);

        async Task<ReadOnlyMemory<Byte>> Call(IpcClient c, Object[] args)
        {
            var w = new IpcMessageWriter();
            w.WriteString(Name);
            w.WriteString(c.SerName);
            w.WriteByte((Byte)ArgCount);
            var writers = Writers;
            for (int i = 0; i < writers.Length; ++i)
            {
                var f = writers[i];
                if (f != null)
                    w.WriteData(f(c.Ser, args[i]).Span);
            }
            var cancel = CancelIndex < 0 ? default : (CancellationToken)args[CancelIndex];
            return await c.Call(Name, w, cancel).ConfigureAwait(false);
        }

        Task CallVoid(IpcClient c, Object[] args) => Call(c, args);

        async Task<T> CallValue<T>(IpcClient c, Object[] args)
        {
            var data = await Call(c, args).ConfigureAwait(false);
            return c.Ser.Create<T>(data);
        }

        Object CallTask<T>(IpcClient c, Object[] args) => CallValue<T>(c, args);

        Object CallValueTask<T>(IpcClient c, Object[] args) => new ValueTask<T>(CallValue<T>(c, args));
    }
}
