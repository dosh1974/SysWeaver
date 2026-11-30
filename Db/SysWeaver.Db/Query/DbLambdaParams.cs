using System;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// The parameters of a lambda without <see cref="LambdaExpression.Parameters"/>: the first read of that property creates a
    /// ReadOnlyCollection and its list adapter (56 bytes per lambda), and the statement cache key walk reads it for every lambda of every
    /// builder call (a builder select with 5 predicates: 5 new lambdas per call, the compiler's). LambdaExpression implements the internal
    /// IParameterProvider (ParameterCount / GetParameter(i), what the expression library uses itself): called through UnsafeAccessor,
    /// checked once on a lambda built here; a runtime without them falls back to Parameters.
    /// </summary>
    internal static class DbLambdaParams
    {
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ParameterCount")]
        static extern int ParameterCount(LambdaExpression l);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetParameter")]
        static extern ParameterExpression GetParameter(LambdaExpression l, int index);

        static readonly bool Available = Check();

        static bool Check()
        {
            try
            {
                var a = Expression.Parameter(typeof(int), "a");
                var b = Expression.Parameter(typeof(long), "b");
                var l1 = Expression.Lambda<Func<int, int>>(a, a);
                var l2 = Expression.Lambda<Func<int, long, long>>(b, a, b);
                var l0 = Expression.Lambda<Func<int>>(Expression.Constant(1));
                return ParameterCount(l1) == 1 && ReferenceEquals(GetParameter(l1, 0), a)
                    && ParameterCount(l2) == 2 && ReferenceEquals(GetParameter(l2, 0), a) && ReferenceEquals(GetParameter(l2, 1), b)
                    && ParameterCount(l0) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The number of parameters
        /// </summary>
        public static int Count(LambdaExpression l) => Available ? ParameterCount(l) : l.Parameters.Count;

        /// <summary>
        /// Parameter i
        /// </summary>
        public static ParameterExpression Get(LambdaExpression l, int i) => Available ? GetParameter(l, i) : l.Parameters[i];
    }
}
