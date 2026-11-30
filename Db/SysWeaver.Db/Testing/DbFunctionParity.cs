using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

namespace SysWeaver.Db.Testing
{
    /// <summary>
    /// Checks for [DbFunction]s (see _docs/10_Functions.md): the generated expansion compiled to C# (with the C# implementations of Sql.*
    /// and Sql.Let) gives the same results as the method on sample inputs. It catches a lowering bug of the generator without a server.
    /// </summary>
    public static class DbFunctionParity
    {
        /// <summary>
        /// The generated expansion of a [DbFunction] method (throws DbFunctionException for a method that isn't an inline [DbFunction] or has
        /// no expansion)
        /// </summary>
        public static LambdaExpression Expansion(MethodInfo method)
        {
            ArgumentNullException.ThrowIfNull(method);
            var info = DbFunctionRegistry.Get(method) ?? throw new DbFunctionException(String.Concat(method.Name, " is not a [DbFunction]"), method.Name);
            if (info.Extern)
                throw new DbFunctionException(String.Concat(info.Text, " is an extern mapping (no expansion)"), info.Text);
            if (info.Error != null)
                throw new DbFunctionException(String.Concat(info.Text, ": ", info.Error), info.Text);
            return info.Expansion;
        }

        /// <summary>
        /// True when the function is deterministic (no Sql.UtcNow / Now in its body or the functions it calls)
        /// </summary>
        public static bool IsDeterministic(MethodInfo method) => DbFunctionRegistry.Get(method)?.Deterministic ?? false;

        /// <summary>
        /// Compare the compiled expansion with the method on every sample (one argument array per call). Returns null when every result is
        /// the same (doubles within 1e-12 relative; both sides throwing counts as the same), else a report line per difference.
        /// </summary>
        public static String CheckExpansion(Delegate function, IEnumerable<Object[]> samples)
        {
            ArgumentNullException.ThrowIfNull(function);
            ArgumentNullException.ThrowIfNull(samples);
            var m = function.Method;
            var compiled = Expansion(m).Compile();
            StringBuilder sb = null;
            foreach (var s in samples)
            {
                var a = Call(() => m.Invoke(null, s), out var ea);
                var b = Call(() => compiled.DynamicInvoke(s), out var eb);
                if (ea != null && eb != null)
                    continue;
                if (ea == null && eb == null && Same(a, b))
                    continue;
                sb ??= new StringBuilder();
                sb.Append(m.Name).Append('(').Append(Text(s)).Append("): method ").Append(ea != null ? "threw " + ea.GetType().Name : Text(a))
                  .Append(", expansion ").Append(eb != null ? "threw " + eb.GetType().Name : Text(b)).AppendLine();
            }
            return sb?.ToString();
        }

        static Object Call(Func<Object> f, out Exception error)
        {
            error = null;
            try
            {
                return f();
            }
            catch (TargetInvocationException ex)
            {
                error = ex.InnerException ?? ex;
                return null;
            }
            catch (Exception ex)
            {
                error = ex;
                return null;
            }
        }

        /// <summary>
        /// The same result: equal, doubles within 1e-12 relative (or both NaN), floats within 1e-6
        /// </summary>
        public static bool Same(Object a, Object b)
        {
            if (a is double x && b is double y)
            {
                if (x == y || (double.IsNaN(x) && double.IsNaN(y)))
                    return true;
                return Math.Abs(x - y) <= 1e-12 * Math.Max(Math.Abs(x), Math.Abs(y));
            }
            if (a is float f && b is float g)
                return f == g || Math.Abs(f - g) <= 1e-6 * Math.Max(Math.Abs(f), Math.Abs(g));
            return Equals(a, b);
        }

        static String Text(Object v) => v switch
        {
            null => "null",
            String s => String.Concat("\"", s, "\""),
            Object[] a => String.Join(", ", Array.ConvertAll(a, Text)),
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => v.ToString(),
        };
    }
}
