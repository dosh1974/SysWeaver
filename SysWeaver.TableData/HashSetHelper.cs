using System;
using System.Collections.Generic;

namespace SysWeaver.Data
{
    /// <summary>
    /// Creates row predicates that test if a row value is (or isn't) a member of a set.
    /// Used by the generated <see cref="TableDataFilterOps.AnyOf"/> and <see cref="TableDataFilterOps.NoneOf"/> filters.
    /// </summary>
    static class HashSetHelper
    {
        /// <summary>
        /// Get a predicate that is true if the row value is in the set
        /// </summary>
        public static Func<T, bool> Check<T, M>(HashSet<M> set, Func<T, M> getM)
            => x =>
            {
                var v = getM(x);
                return set.Contains(v);
            };

        /// <summary>
        /// Get a predicate that is true if the row value is NOT in the set
        /// </summary>
        public static Func<T, bool> CheckNot<T, M>(HashSet<M> set, Func<T, M> getM)
            => x =>
            {
                var v = getM(x);
                return !set.Contains(v);
            };
    }




}
