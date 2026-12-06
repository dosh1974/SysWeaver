using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    // Start's check of the extern [DbFunction] mappings (DbParams.FunctionTypes, _docs/10_Functions.md): every mapping for the active
    // provider must exist in the server's catalog with its number of arguments (and its extension), else Ready fails naming them.
    public sealed partial class Database
    {
        /// <summary>
        /// The extern mappings of DbParams.FunctionTypes for the active provider
        /// </summary>
        List<(MethodInfo Method, DbFunctionAttribute Attribute)> ExternMappings()
        {
            List<(MethodInfo, DbFunctionAttribute)> list = null;
            var types = TheParams.FunctionTypes;
            if (types == null)
                return null;
            var provider = TheProvider.Name;
            foreach (var t in types)
            {
                if (t == null)
                    continue;
                foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var a = m.GetCustomAttribute<DbFunctionAttribute>(false);
                    if (a?.Name == null || (a.Provider != null && TheProvider.Matches(a.Provider) == 0))
                        continue;
                    (list ??= new()).Add((m, a));
                }
            }
            return list;
        }

        /// <summary>
        /// Check the extern mappings against the catalog (fail fast: a missing function fails Ready, not the first query)
        /// </summary>
        async Task CheckFunctionsAsync(CancellationToken ct)
        {
            var list = ExternMappings();
            if (list == null || list.Count == 0)
                return;
            List<String> errors = null;
            var s = SessionPool.Rent() ?? new DbSession();
            try
            {
                await s.OpenCoreAsync(this, ct);
            }
            catch
            {
                SessionPool.Return(s);
                throw;
            }
            Open.Add(s);
            try
            {
                foreach (var (m, a) in list)
                {
                    // a routine of DbParams.Routines: EnsureAsync creates (and updates) it, so it may not exist yet
                    if (a.Schema == null && TheParams.Routines.Exists(r => String.Equals(r.Name, a.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var schema = a.Schema ?? TheSchema;
                    var err = await TheProvider.CheckFunctionAsync(s, schema, a.Name, m.GetParameters().Length, a.Requires, ct);
                    if (err != null)
                        (errors ??= new()).Add(String.Concat(m.DeclaringType?.Name, ".", m.Name, " ([DbFunction(\"", a.Name, "\")]): ", err));
                }
            }
            finally
            {
                await s.DisposeAsync();
            }
            if (errors != null)
                throw new DbFunctionException(String.Concat(TheLogPrefix, "Extern function mappings of DbParams.FunctionTypes don't match the ", TheProvider.Name, " catalog: ", String.Join("; ", errors)), errors[0]);
        }
    }
}
