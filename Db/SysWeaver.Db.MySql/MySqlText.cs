using System;
using System.Data.Common;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Text column reads without a string per row for repeating values: the UTF-8 bytes of the current row are taken from MySqlConnector's row buffer
    /// and looked up in the column's <see cref="DbTextCache"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// MySqlConnector 3.0 exposes no allocation free access to text values (GetChars / GetTextReader decode a string first, GetBytes / GetStream
    /// only accept binary columns), so the row buffer is read through <see cref="UnsafeAccessorAttribute"/>s of its internals (the two array
    /// fields through small dynamic methods: UnsafeAccessorType can't name an array of an inaccessible type):
    /// <c>MySqlDataReader.GetResultSet()</c>, <c>ResultSet.GetCurrentRow()</c> (the same calls and checks <c>GetString</c> makes) and the
    /// <c>Row</c> fields <c>m_data</c> (the row payload), <c>m_dataOffsetLengths</c> (offset / length per column, text and binary protocol) and
    /// <c>m_columnReaders</c> (only a column read by <c>StringColumnReader</c>, which is <c>Encoding.UTF8.GetString</c> of exactly these bytes, takes this path).
    /// </para>
    /// <para>
    /// The members are checked by reflection once (<see cref="Available"/>): another connector version without them turns the path off and every
    /// value is read with <c>GetString</c> as before. Any other reader (the fake) or column kind is read with <c>GetString</c> too.
    /// </para>
    /// </remarks>
    internal static class MySqlText
    {
        const String Core = "MySqlConnector.Core.";
        const String RowType = "MySqlConnector.Core.Row, MySqlConnector";
        const String ResultSetType = "MySqlConnector.Core.ResultSet, MySqlConnector";

        /// <summary>
        /// The layout of MySqlConnector's private Row.OffsetLength
        /// </summary>
        struct OffsetLength
        {
            public int Offset;
            public int Length;
        }

        static readonly Type StringReader = typeof(MySqlDataReader).Assembly.GetType("MySqlConnector.ColumnReaders.StringColumnReader");

        /// <summary>
        /// True when the connector has the members this path reads (checked once)
        /// </summary>
        internal static readonly bool Available = Probe();

        /// <summary>
        /// <see cref="Read"/> for the compiled row readers (null when not <see cref="Available"/>)
        /// </summary>
        internal static readonly MethodInfo ReadMethod = Available ? typeof(MySqlText).GetMethod(nameof(Read), BindingFlags.Public | BindingFlags.Static) : null;

        /// <summary>
        /// <see cref="ReadUtf8"/> for the compiled row readers (null when not <see cref="Available"/>)
        /// </summary>
        internal static readonly MethodInfo Utf8Method = Available ? typeof(MySqlText).GetMethod(nameof(ReadUtf8), BindingFlags.Public | BindingFlags.Static) : null;

        static bool Probe()
        {
            try
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var a = typeof(MySqlDataReader).Assembly;
                var rs = a.GetType(Core + "ResultSet");
                var row = a.GetType(Core + "Row");
                var offs = row?.GetField("m_dataOffsetLengths", F)?.FieldType;
                var getRs = typeof(MySqlDataReader).GetMethod("GetResultSet", F, Type.EmptyTypes);
                var getRow = rs?.GetMethod("GetCurrentRow", F, Type.EmptyTypes);
                return StringReader != null && getRs?.ReturnType == rs && getRow?.ReturnType == row
                    && row.GetField("m_data", F)?.FieldType == typeof(ReadOnlyMemory<byte>)
                    && offs != null && offs.IsArray && offs.GetElementType().IsValueType && Unsafe.SizeOf<OffsetLength>() == SizeOf(offs.GetElementType())
                    && offs.GetElementType().GetFields(F) is var of && of.Length == 2 && of[0].FieldType == typeof(int) && of[1].FieldType == typeof(int)
                    && row.GetField("m_columnReaders", F)?.FieldType.IsArray == true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static int SizeOf(Type t) => (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf)).MakeGenericMethod(t).Invoke(null, null);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetResultSet")]
        [return: UnsafeAccessorType(ResultSetType)]
        static extern Object ResultSetOf(MySqlDataReader r);

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetCurrentRow")]
        [return: UnsafeAccessorType(RowType)]
        static extern Object CurrentRow([UnsafeAccessorType(ResultSetType)] Object resultSet);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_data")]
        static extern ref ReadOnlyMemory<byte> Data([UnsafeAccessorType(RowType)] Object row);

        // UnsafeAccessorType can't name an array of an inaccessible type (NotSupportedException): the two array fields are read by a dynamic method
        static readonly Func<Object, Object> Offsets = Available ? FieldGetter("m_dataOffsetLengths") : null;
        static readonly Func<Object, Object> Readers = Available ? FieldGetter("m_columnReaders") : null;

        static Func<Object, Object> FieldGetter(String name)
        {
            var row = typeof(MySqlDataReader).Assembly.GetType(Core + "Row");
            var f = row.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            var m = new DynamicMethod("MySqlText_" + name, typeof(Object), [typeof(Object)], typeof(MySqlText).Module, true);
            var il = m.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, row);
            il.Emit(OpCodes.Ldfld, f);
            il.Emit(OpCodes.Ret);
            return m.CreateDelegate<Func<Object, Object>>();
        }

        /// <summary>
        /// The string of a non NULL text column (the compiled readers test IsDBNull first)
        /// </summary>
        public static String Read(DbDataReader r, int ordinal, DbTextCache cache)
        {
            if (TryUtf8(r, ordinal, out var utf8))
                return cache.Get(utf8);
            return r.GetString(ordinal);
        }

        /// <summary>
        /// A non NULL JSON column from the bytes of the connector's row buffer
        /// </summary>
        public static T ReadUtf8<T>(DbDataReader r, int ordinal, IDbUtf8Read<T> conv) => TryUtf8(r, ordinal, out var utf8) ? conv.FromUtf8(utf8) : conv.FromText(r.GetString(ordinal));

        /// <summary>
        /// The UTF-8 bytes of a non NULL text column of the current row in the connector's row buffer (false: not a MySqlDataReader, not a
        /// StringColumnReader column, or the path is not <see cref="Available"/>: read with GetString). Valid until the reader moves.
        /// </summary>
        public static bool TryUtf8(DbDataReader r, int ordinal, out ReadOnlySpan<byte> utf8)
        {
            if (Available && r is MySqlDataReader m)
            {
                var row = CurrentRow(ResultSetOf(m));
                var readers = (Object[])Readers(row);
                if ((uint)ordinal < (uint)readers.Length && readers[ordinal]?.GetType() == StringReader)
                {
                    var ol = Unsafe.As<OffsetLength[]>(Offsets(row))[ordinal];
                    if (ol.Offset >= 0)
                    {
                        utf8 = Data(row).Span.Slice(ol.Offset, ol.Length);
                        return true;
                    }
                }
            }
            utf8 = default;
            return false;
        }
    }
}
