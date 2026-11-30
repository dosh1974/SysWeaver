using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Clears MySqlConnector's per connection cache of server side prepared statements after <c>MySqlConnection.ResetConnectionAsync</c>.
    /// </summary>
    /// <remarks>
    /// COM_RESET_CONNECTION frees every prepared statement of the server session, but the public <c>ResetConnectionAsync</c> (3.0) leaves the
    /// connector's <c>ServerSession</c> cache (SQL text -> statement ids) as it was; only the pool's own reset (ConnectionReset=true, or a changed
    /// database) clears it. A later <c>PrepareAsync</c> of the same text on that physical connection is then a no op and the execution sends a
    /// freed id: "Unknown prepared statement handler (n) given to mysql_stmt_precheck". The cache is cleared through
    /// <see cref="UnsafeAccessorAttribute"/>s of <c>MySqlConnection.Session</c> and <c>ServerSession.ClearPreparedStatements()</c> (the method
    /// the pool's reset calls), checked by reflection once: another connector version without them makes <see cref="Forget"/> return false
    /// (the caller then clears the pool, which discards the connection).
    /// </remarks>
    internal static class MySqlPreparedCache
    {
        const String SessionType = "MySqlConnector.Core.ServerSession, MySqlConnector";

        /// <summary>
        /// True when the connector has the members (checked once)
        /// </summary>
        static readonly bool Available = Probe();

        static bool Probe()
        {
            try
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var session = typeof(MySqlConnection).Assembly.GetType("MySqlConnector.Core.ServerSession");
                var get = typeof(MySqlConnection).GetProperty("Session", F)?.GetMethod;
                var clear = session?.GetMethod("ClearPreparedStatements", F, Type.EmptyTypes);
                return get != null && get.ReturnType == session && clear != null && clear.ReturnType == typeof(void);
            }
            catch (Exception)
            {
                return false;
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Session")]
        [return: UnsafeAccessorType(SessionType)]
        static extern Object SessionOf(MySqlConnection c);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ClearPreparedStatements")]
        static extern void Clear([UnsafeAccessorType(SessionType)] Object session);

        /// <summary>
        /// Forget the prepared statements of the open connection's server session (false = not possible with this connector version)
        /// </summary>
        public static bool Forget(MySqlConnection c)
        {
            if (!Available)
                return false;
            Clear(SessionOf(c));
            return true;
        }
    }
}
