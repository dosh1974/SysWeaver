using System;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Binary column reads without the copies of SqlClient: the reader holds the value of the current row as a <see cref="SqlBinary"/> over an array
    /// of its own (a new one per value), <c>GetFieldValue&lt;byte[]&gt;</c> copies it twice more (3.2 KB for a 1000 byte value, measured). The array
    /// itself is taken: nothing else keeps it when the reader moves on.
    /// </summary>
    /// <remarks>
    /// <see cref="SqlBinary"/> has no public access to its array, its one field is read through an <see cref="UnsafeAccessorAttribute"/>. Checked once by
    /// reflection: a runtime without that field turns the path off.
    /// </remarks>
    internal static class MsSqlBytes
    {
        static readonly bool Available = typeof(SqlBinary).GetField("_value", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType == typeof(byte[]);

        /// <summary>
        /// <see cref="Read"/> for the compiled row readers (null = not available)
        /// </summary>
        internal static readonly MethodInfo ReadMethod = Available ? typeof(MsSqlBytes).GetMethod(nameof(Read), BindingFlags.Public | BindingFlags.Static) : null;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_value")]
        static extern ref byte[] Value(ref SqlBinary b);

        /// <summary>
        /// The bytes of a non NULL binary column
        /// </summary>
        public static byte[] Read(DbDataReader r, int ordinal)
        {
            if (r is SqlDataReader s)
            {
                var b = s.GetSqlBinary(ordinal);
                if (!b.IsNull)
                    return Value(ref b);
            }
            return r.GetFieldValue<byte[]>(ordinal);
        }
    }
}
