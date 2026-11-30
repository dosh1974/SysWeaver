using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// Marks a static method of a static partial class as a database function (see _docs/10_Functions.md).
    /// Without a name: an inline function, the generator lowers the body to an expression that the translator expands at every call site.
    /// With a name: an extern mapping of a function that already exists on the server, the body must be "=> throw DbFunctionException.ServerOnly()".
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class DbFunctionAttribute : Attribute
    {
        /// <summary>
        /// An inline function: the body is expanded into the query
        /// </summary>
        public DbFunctionAttribute()
        {
        }

        /// <summary>
        /// An extern mapping of an existing server function
        /// </summary>
        /// <param name="name">The name of the server function</param>
        public DbFunctionAttribute(String name)
        {
            Name = name;
        }

        /// <summary>
        /// The server function name of an extern mapping, null for an inline function
        /// </summary>
        public String Name { get; }

        /// <summary>
        /// Extern mappings: the schema of the server function (default: the database's schema)
        /// </summary>
        public String Schema { get; set; }

        /// <summary>
        /// Extern mappings: an extension that must be installed (ex: "pg_trgm")
        /// </summary>
        public String Requires { get; set; }

        /// <summary>
        /// Extern mappings: the provider where the function exists (ex: "PostgreSql"), null for all
        /// </summary>
        public String Provider { get; set; }
    }
}
