using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Creates row predicates that compare a row value against a (min, max) pair.
    /// Used by the generated <see cref="TableDataFilterOps.InRange"/> and <see cref="TableDataFilterOps.OutsideRange"/> filters.
    /// </summary>
    static class MinMaxHelper
    {
        /// <summary>
        /// Get a predicate that evaluates <c>func(min, max, value)</c>
        /// </summary>
        public static Func<T, bool> Check<T, M>(Tuple<M, M> minMax, Func<T, M> getM, Func<M, M, M, bool> func)
        {
            var min = minMax.Item1;
            var max = minMax.Item2;
            return x => func(min, max, getM(x));
        }

        /// <summary>
        /// Get a predicate that evaluates <c>!func(min, max, value)</c>
        /// </summary>
        public static Func<T, bool> CheckNot<T, M>(Tuple<M, M> minMax, Func<T, M> getM, Func<M, M, M, bool> func)
        {
            var min = minMax.Item1;
            var max = minMax.Item2;
            return x => !func(min, max, getM(x));
        }
    }




}
