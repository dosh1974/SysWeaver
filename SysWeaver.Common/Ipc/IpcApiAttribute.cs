using System;
using System.Collections.Generic;
using System.Reflection;

namespace SysWeaver
{

    /// <summary>
    /// Put this attribute on a method to make it available to other processes on the same machine (inter process communication), using the IpcService (SysWeaver.MicroService.Ipc).
    /// Can be put on a method of a service, or on a method of an interface that the service implements.
    /// The other process calls it using an interface and an IpcConnection (SysWeaver.Ipc.Connection), using the same interface in both processes makes sure that the names match.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class IpcApiAttribute : Attribute
    {
        /// <summary>
        /// Make a method available to other processes on the same machine
        /// </summary>
        /// <param name="name">An optional name, by default the method name is used. {0} is replaced with the method name.</param>
        public IpcApiAttribute(String name = null)
        {
            Name = name;
        }

        /// <summary>
        /// Optional name instead of the default (method name)
        /// </summary>
        public readonly String Name;


        /// <summary>
        /// Get the full name of an end point: the <see cref="IpcApiPrefixAttribute"/> of the type and the name of the method, ex: "Printer/GetStatus".
        /// </summary>
        /// <param name="type">The type (class or interface) that has the optional prefix</param>
        /// <param name="method">The method, may have an <see cref="IpcApiAttribute"/></param>
        /// <returns>The case sensitive name</returns>
        public static String GetFullName(Type type, MethodInfo method)
        {
            var name = method.Name;
            var n = method.GetCustomAttribute<IpcApiAttribute>(true)?.Name;
            if (!String.IsNullOrEmpty(n))
                name = n.Replace("{0}", name);
            var prefix = type.GetCustomAttribute<IpcApiPrefixAttribute>(true)?.Prefix;
            if (String.IsNullOrEmpty(prefix))
                return name;
            return String.Join('/', prefix.TrimEnd('/').Replace("{0}", type.Name), name);
        }

        /// <summary>
        /// Test if an interface describes an IPC api: it (or an interface that it inherits) has an <see cref="IpcApiPrefixAttribute"/> or any method with an <see cref="IpcApiAttribute"/>.
        /// </summary>
        /// <param name="type">The type to test</param>
        /// <returns>True if the type is an interface that describes an IPC api</returns>
        public static bool IsIpcInterface(Type type)
        {
            if (!type.IsInterface)
                return false;
            foreach (var t in (IEnumerable<Type>)[type, .. type.GetInterfaces()])
            {
                if (t.IsDefined(typeof(IpcApiPrefixAttribute), false))
                    return true;
                foreach (var m in t.GetMethods())
                    if (m.IsDefined(typeof(IpcApiAttribute), false))
                        return true;
            }
            return false;
        }
    }

    /// <summary>
    /// An optional prefix of the names of all IPC methods declared by a class or interface, use it to avoid name collisions between services.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, AllowMultiple = false)]
    public sealed class IpcApiPrefixAttribute : Attribute
    {
        /// <summary>
        /// Set the prefix of all IPC methods declared by this type
        /// </summary>
        /// <param name="prefix">The prefix, ex: "Printer" gives the names "Printer/[method]". {0} is replaced with the type name.</param>
        public IpcApiPrefixAttribute(String prefix = "{0}")
        {
            Prefix = prefix;
        }

        /// <summary>
        /// The prefix
        /// </summary>
        public readonly String Prefix;
    }

}
