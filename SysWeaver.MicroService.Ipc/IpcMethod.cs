using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Ipc;
using SysWeaver.Serialization;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A method of a service that can be called through IPC.
    /// </summary>
    sealed class IpcMethod
    {
        /// <summary>
        /// Create a callable method
        /// </summary>
        /// <param name="instance">The service</param>
        /// <param name="method">The method, of a class or of an interface that the instance implements</param>
        /// <param name="name">The full name</param>
        /// <param name="perf">For performance measurements</param>
        /// <exception cref="NotSupportedException">The method can't be called through IPC</exception>
        public IpcMethod(Object instance, MethodInfo method, String name, PerfMonitor perf)
        {
            Instance = instance;
            Name = name;
            Tracker = perf.GetTracker(name);
            if (method.ContainsGenericParameters)
                throw new NotSupportedException("Generic methods can't be called through IPC");
            var ps = method.GetParameters();
            Readers = new Func<IDeserializer, ReadOnlyMemory<Byte>, Object>[ps.Length];
            for (int i = 0; i < ps.Length; ++i)
            {
                var pt = ps[i].ParameterType;
                if (pt == typeof(CancellationToken))
                    continue;
                if (pt.IsByRef || pt.IsByRefLike)
                    throw new NotSupportedException("The parameter " + ps[i].Name.ToQuoted() + " can't be received through IPC");
                ++ArgCount;
                Readers[i] = MakeGeneric<Func<IDeserializer, ReadOnlyMemory<Byte>, Object>>(nameof(ReadArg), pt);
            }
            Invoker = MethodInvoker.Create(method);
            var rt = method.ReturnType;
            var gt = rt.IsGenericType ? rt.GetGenericTypeDefinition() : null;
            if (rt == typeof(void))
                Finish = (s, r) => NoValue;
            else if (rt == typeof(Task))
                Finish = (s, r) => FinishVoid((Task)r);
            else if (rt == typeof(ValueTask))
                Finish = (s, r) => FinishVoid(((ValueTask)r).AsTask());
            else if (gt == typeof(Task<>))
                Finish = MakeGeneric<Func<ISerializer, Object, Task<ReadOnlyMemory<Byte>>>>(nameof(FinishTask), rt.GenericTypeArguments[0]);
            else if (gt == typeof(ValueTask<>))
                Finish = MakeGeneric<Func<ISerializer, Object, Task<ReadOnlyMemory<Byte>>>>(nameof(FinishValueTask), rt.GenericTypeArguments[0]);
            else if (rt.IsByRef || rt.IsByRefLike)
                throw new NotSupportedException("The return value can't be sent through IPC");
            else
                Finish = MakeGeneric<Func<ISerializer, Object, Task<ReadOnlyMemory<Byte>>>>(nameof(FinishValue), rt);
        }

        public readonly Object Instance;
        public readonly String Name;
        public readonly PerfTracker Tracker;
        readonly MethodInvoker Invoker;
        readonly Func<IDeserializer, ReadOnlyMemory<Byte>, Object>[] Readers;
        readonly Func<ISerializer, Object, Task<ReadOnlyMemory<Byte>>> Finish;
        readonly int ArgCount;

        static readonly Task<ReadOnlyMemory<Byte>> NoValue = Task.FromResult(ReadOnlyMemory<Byte>.Empty);

        static T MakeGeneric<T>(String name, Type t) where T : Delegate
            => typeof(IpcMethod).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(t).CreateDelegate<T>();

        static Object ReadArg<T>(IDeserializer d, ReadOnlyMemory<Byte> data) => d.Create<T>(data);

        static async Task<ReadOnlyMemory<Byte>> FinishVoid(Task t)
        {
            await t.ConfigureAwait(false);
            return default;
        }

        static async Task<ReadOnlyMemory<Byte>> FinishTask<T>(ISerializer s, Object r) => s.Serialize(await ((Task<T>)r).ConfigureAwait(false));

        static async Task<ReadOnlyMemory<Byte>> FinishValueTask<T>(ISerializer s, Object r) => s.Serialize(await ((ValueTask<T>)r).ConfigureAwait(false));

        static Task<ReadOnlyMemory<Byte>> FinishValue<T>(ISerializer s, Object r) => Task.FromResult(s.Serialize((T)r));

        /// <summary>
        /// Read the arguments of a request.
        /// </summary>
        /// <exception cref="IpcException">The arguments are invalid</exception>
        public Object[] ReadArgs(ref IpcMessageReader r, IDeserializer d, CancellationToken cancel)
        {
            var count = r.ReadByte();
            if (count != ArgCount)
                throw new IpcException(IpcStatus.BadRequest, "The IPC method " + Name.ToQuoted() + " has " + ArgCount + " arguments, but got " + count);
            var readers = Readers;
            var args = new Object[readers.Length];
            for (int i = 0; i < readers.Length; ++i)
            {
                var f = readers[i];
                if (f == null)
                {
                    args[i] = cancel;
                    continue;
                }
                try
                {
                    args[i] = f(d, r.ReadData());
                }
                catch (Exception ex)
                {
                    throw new IpcException(IpcStatus.BadRequest, "Argument " + i + " of the IPC method " + Name.ToQuoted() + " is invalid: " + ex.Message, null, ex);
                }
            }
            return args;
        }

        /// <summary>
        /// Invoke the method
        /// </summary>
        /// <returns>The serialized return value</returns>
        public Task<ReadOnlyMemory<Byte>> Invoke(Object[] args, ISerializer s)
        {
            Object r;
            try
            {
                r = Invoker.Invoke(Instance, args.AsSpan());
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
            return Finish(s, r);
        }
    }
}
