using System;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Registers the provider in <see cref="DbProviders"/> when the assembly is loaded, so <c>DbParams.Provider = "MsSql"</c> (or "SqlServer")
    /// finds it without any code reference (the core loads SysWeaver.Db.*.dll next to the application).
    /// </summary>
    internal static class MsSqlRegistration
    {
#pragma warning disable CA2255 // intentional: provider packages register themselves when loaded (see DbProviders)
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Register()
        {
            DbProviders.Register("MsSql", static () => new MsSqlDbProvider());
            DbProviders.Register("SqlServer", static () => new MsSqlDbProvider());
        }
    }
}
