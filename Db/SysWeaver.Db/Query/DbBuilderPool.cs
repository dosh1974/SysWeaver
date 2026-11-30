using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// One cached builder per thread and builder type: a builder is rented for one statement (record, build, reset) and returned, so the
    /// hot path allocates no builder. A builder held across an await simply goes back to the cache of the thread that returns it.
    /// </summary>
    internal static class DbBuilderPool<TB> where TB : class, new()
    {
        [ThreadStatic]
        static TB Cached;

        public static TB Rent()
        {
            var b = Cached;
            if (b == null)
                return new TB();
            Cached = null;
            return b;
        }

        public static void Return(TB b) => Cached = b;
    }
}
