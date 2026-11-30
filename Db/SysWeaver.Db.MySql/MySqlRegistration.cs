using System;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Registers the provider in <see cref="DbProviders"/> when the assembly is loaded, so <c>DbParams.Provider = "MySql"</c> finds it
    /// without any code reference (the core loads SysWeaver.Db.*.dll next to the application), and the MariaDb provider
    /// (<c>DbParams.Provider = "MariaDb"</c>) of the same assembly.
    /// </summary>
    internal static class MySqlRegistration
    {
#pragma warning disable CA2255 // intentional: provider packages register themselves when loaded (see DbProviders)
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Register()
        {
            DbProviders.Register("MySql", static () => new MySqlDbProvider());
            DbProviders.Register("MariaDb", static () => new MariaDbProvider());
        }
    }
}
