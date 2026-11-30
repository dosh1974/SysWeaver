using System;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// What the translator knows about a [DbFunction] method (see _docs/10_Functions.md)
    /// </summary>
    internal sealed class DbFunctionInfo
    {
        /// <summary>
        /// The method
        /// </summary>
        public MethodInfo Method;
        /// <summary>
        /// The attribute
        /// </summary>
        public DbFunctionAttribute Attribute;
        /// <summary>
        /// An extern mapping (a server function, never expanded, never computed in C#)
        /// </summary>
        public bool Extern;
        /// <summary>
        /// The body (transitively) uses no nondeterministic function: a call with only C# values is computed in C#
        /// </summary>
        public bool Deterministic;
        /// <summary>
        /// The generated expansion (inline functions), null when missing (Error says why)
        /// </summary>
        public LambdaExpression Expansion;
        /// <summary>
        /// Why the function can't be translated (null = fine)
        /// </summary>
        public String Error;

        /// <summary>
        /// Type.Method
        /// </summary>
        public String Text => String.Concat(Method.DeclaringType?.Name, ".", Method.Name);

#if DEBUG
        /// <summary>
        /// Debug only: the method and what kind of function it is
        /// </summary>
        public override String ToString() => String.Concat(Text, Extern ? " extern " + Attribute?.Name : " inline", Deterministic ? "" : " nondeterministic", Error == null ? "" : " error: " + Error);
#endif//DEBUG
    }

    /// <summary>
    /// MethodInfo -> [DbFunction] info: the expansion lambda of the generated [DbExpansion] member of the declaring type (found by reflection,
    /// invoked once), the Deterministic flag, the extern mapping. Cached per MethodInfo, negative results too (every method call the translator
    /// sees on a statement cache miss is looked up once per process).
    /// </summary>
    internal static class DbFunctionRegistry
    {
        static readonly ConcurrentDictionary<MethodInfo, DbFunctionInfo> Cache = new();
        static readonly DbFunctionInfo None = new();

        /// <summary>
        /// The info of a [DbFunction] method, null for any other method
        /// </summary>
        public static DbFunctionInfo Get(MethodInfo m)
        {
            if (m == null)
                return null;
            if (!Cache.TryGetValue(m, out var i))
                i = Cache.GetOrAdd(m, Create(m));
            return ReferenceEquals(i, None) ? null : i;
        }

        static DbFunctionInfo Create(MethodInfo m)
        {
            if (!m.IsStatic)
                return None;
            var a = m.GetCustomAttribute<DbFunctionAttribute>(false);
            if (a == null)
                return None;
            var info = new DbFunctionInfo { Method = m, Attribute = a, Extern = a.Name != null, Deterministic = a.Name == null };
            if (m.IsGenericMethod || m.ContainsGenericParameters || (m.DeclaringType?.ContainsGenericParameters ?? false))
            {
                info.Error = "a generic [DbFunction] can't be expanded (make it non generic)";
                return info;
            }
            if (info.Extern)
                return info;
            var ps = m.GetParameters();
            var t = m.DeclaringType;
            foreach (var x in t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                var e = x.GetCustomAttribute<DbExpansionAttribute>(false);
                if (e == null || !String.Equals(e.Method, m.Name, StringComparison.Ordinal) || e.Parameters.Length != ps.Length)
                    continue;
                var same = true;
                for (var j = 0; j < ps.Length && same; ++j)
                    same = e.Parameters[j] == ps[j].ParameterType;
                if (!same)
                    continue;
                if (x.GetParameters().Length != 0 || !typeof(LambdaExpression).IsAssignableFrom(x.ReturnType))
                {
                    info.Error = String.Concat("the expansion member ", x.Name, " has the wrong shape (a parameterless static method returning a LambdaExpression)");
                    return info;
                }
                LambdaExpression l;
                try
                {
                    l = (LambdaExpression)x.Invoke(null, null);
                }
                catch (TargetInvocationException ex)
                {
                    info.Error = String.Concat("the expansion member ", x.Name, " threw: ", ex.InnerException?.Message);
                    return info;
                }
                if (l == null || l.Parameters.Count != ps.Length)
                {
                    info.Error = String.Concat("the expansion member ", x.Name, " returned a lambda with the wrong number of parameters");
                    return info;
                }
                for (var j = 0; j < ps.Length; ++j)
                    if (l.Parameters[j].Type != ps[j].ParameterType)
                    {
                        info.Error = String.Concat("the expansion member ", x.Name, " has the parameter type ", l.Parameters[j].Type.Name, " for ", ps[j].Name, " (expected ", ps[j].ParameterType.Name, ")");
                        return info;
                    }
                info.Expansion = l;
                info.Deterministic = e.Deterministic;
                return info;
            }
            info.Error = "no generated expansion was found: the project must reference the SysWeaver.Db.Generators analyzer and the class must be static partial";
            return info;
        }
    }
}
