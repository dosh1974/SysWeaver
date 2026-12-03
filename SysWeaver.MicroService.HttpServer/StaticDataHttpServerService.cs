using SysWeaver.Net;
using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace SysWeaver.MicroService
{

    /// <summary>
    /// Micro service that serves the embedded web resources (the generated web/ folder) of the assembly of every registered service (and of the assemblies of its base classes), also of services added later.
    /// Only resources with ".web." in the name are served, at the path after the first ".web.". Resources are not removed when a service is removed.
    /// </summary>
    [IsMicroService]
    public sealed class StaticDataHttpServerService : IDisposable
    {
        public override string ToString() => "[Service] " + Mod;

        public StaticDataHttpServerService(ServiceManager manager, StaticDataHttpServerServiceParams p = null)
        {
            Manager = manager;
            p = p ?? new StaticDataHttpServerServiceParams();
            var mod = new StaticDataHttpServerModule(p);
            Mod = mod;
            manager.Register(mod, p.InstanceName, false, typeof(StaticDataHttpServerModuleParams));
            foreach (var x in manager.OrderedUniqueInstances)
                AddFiles(x);
            manager.OnServiceAdded += OnServiceAdded;
        }

        void OnServiceAdded(object arg1, ServiceInfo arg2)
        {
            AddFiles(arg1);
        }

        readonly ConcurrentDictionary<Assembly, int> Asms = new ConcurrentDictionary<Assembly, int>();


        /// <summary>
        /// Only serve resources with ".web." in the name, the served name is the text after the first ".web."
        /// </summary>
        static int Filter(String x)
        {
            var fi = x.FastIndexOf(".web.");
            if (fi < 0)
                return -1;
            return fi + 5;
        }

        /// <summary>
        /// Serve the web resources of the assembly of a service and of the assemblies of its base classes (ex: OpenAiService derives from
        /// AiServiceBase, so the card templates of SysWeaver.AI, ai/cards/models.html, are served with it).
        /// </summary>
        void AddFiles(Object o)
        {
            for (var t = o.GetType(); t != null && t != typeof(Object); t = t.BaseType)
                AddAssembly(t.Assembly);
        }

        void AddAssembly(Assembly asm)
        {
            if (!Asms.TryAdd(asm, 0))
                return;
            if (asm.GetManifestResourceNames().Length <= 0)
                return;
            Mod.AddEmbeddedResources(asm, null, null, null, null, false, null, null, null, Filter);
        }


        readonly StaticDataHttpServerModule Mod;
        readonly ServiceManager Manager;

        public void Dispose()
        {
            Manager.Unregister(Mod);
        }

    }

}
