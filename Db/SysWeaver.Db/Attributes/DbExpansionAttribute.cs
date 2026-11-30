using System;
using System.ComponentModel;

namespace SysWeaver.Db
{
    /// <summary>
    /// Emitted by the SysWeaver.Db generator on the expansion member of a [DbFunction] method, never written by hand.
    /// Identifies the method (name and parameter types) whose body the attributed member returns as a LambdaExpression.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class DbExpansionAttribute : Attribute
    {
        /// <summary>
        /// Emitted by the generator
        /// </summary>
        /// <param name="method">The name of the [DbFunction] method</param>
        /// <param name="parameters">The parameter types of the [DbFunction] method</param>
        public DbExpansionAttribute(String method, params Type[] parameters)
        {
            Method = method;
            Parameters = parameters ?? Type.EmptyTypes;
        }

        /// <summary>
        /// The name of the [DbFunction] method
        /// </summary>
        public readonly String Method;

        /// <summary>
        /// The parameter types of the [DbFunction] method
        /// </summary>
        public readonly Type[] Parameters;

        /// <summary>
        /// False when the body (or a function it calls) uses a nondeterministic function (Sql.UtcNow), and for extern mappings
        /// </summary>
        public bool Deterministic { get; set; } = true;
    }
}
