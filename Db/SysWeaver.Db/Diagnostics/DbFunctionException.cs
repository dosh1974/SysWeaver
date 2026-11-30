using System;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// A [DbFunction] can't be used the way it was called (Kind Usage): an extern mapping called from C# (it only exists on the server), a
    /// function without a generated expansion, a recursive expansion, a mapping missing from the active server's catalog (thrown by Start).
    /// </summary>
    public sealed class DbFunctionException : DbException
    {
        /// <summary>
        /// Create (by the layer)
        /// </summary>
        /// <param name="message">What is wrong, naming the function</param>
        /// <param name="function">The function (Type.Method or the server name)</param>
        /// <param name="inner">The causing exception, if any</param>
        public DbFunctionException(String message, String function, Exception inner = null) : base(message, DbErrorKind.Usage, inner)
        {
            Function = function;
        }

        /// <summary>
        /// The function (Type.Method or the server name)
        /// </summary>
        public String Function { get; }

#if DEBUG
        /// <summary>
        /// Debug only: the function
        /// </summary>
        protected override String DebugDetails() => String.Concat("Function: ", Function ?? "-");
#endif//DEBUG

        /// <summary>
        /// The body of an extern mapping (a [DbFunction("name")] method): <c>=> throw DbFunctionException.ServerOnly();</c>. The function only
        /// exists on the server, calling it from C# throws this.
        /// </summary>
        public static DbFunctionException ServerOnly([CallerMemberName] String function = null)
            => new DbFunctionException(String.Concat("The function ", function, " is an extern mapping of a server function: it can only be used inside query expressions"), function);
    }
}
