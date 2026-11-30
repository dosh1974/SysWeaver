using System;
using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.Testing
{
    /// <summary>
    /// The in memory result of a fake statement: rows of boxed values (tests only, so boxing is fine), read through the same row readers
    /// production uses. GetFieldValue converts the stored value to the requested type (numeric widening, enums, nullable, Guid from text).
    /// </summary>
    internal sealed class DbFakeReader : DbDataReader
    {
        readonly String[] Names;
        readonly Type[] Types;
        readonly Object[][] Rows;
        int Pos = -1;
        bool Closed;

        /// <summary>
        /// Rows affected reported by the statement
        /// </summary>
        public long Affected;

        public DbFakeReader(String[] names, Type[] types, Object[][] rows)
        {
            Names = names;
            Types = types;
            Rows = rows;
        }

        /// <summary>
        /// One row, one value
        /// </summary>
        public static DbFakeReader Scalar(Object value, Type type) => new DbFakeReader(["value"], [type ?? value?.GetType() ?? typeof(Object)], [[value]]);

        /// <summary>
        /// The answer of an unmatched scalar read: one row whose value reads as the default of any requested type
        /// </summary>
        public static DbFakeReader DefaultScalar() => new DbFakeReader(["value"], [typeof(Object)], [[DbFakeDefault.Instance]]);

        public int RowCount => Rows.Length;

        Object Cell(int ordinal)
        {
            if (Pos < 0 || Pos >= Rows.Length)
                throw new InvalidOperationException("No current row");
            return Rows[Pos][ordinal];
        }

        public override T GetFieldValue<T>(int ordinal) => DbFakeConvert.To<T>(Cell(ordinal));

        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) => Task.FromResult(GetFieldValue<T>(ordinal));

        public override bool IsDBNull(int ordinal)
        {
            var v = Cell(ordinal);
            return v == null || v is DBNull;
        }

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => Task.FromResult(IsDBNull(ordinal));

        public override Object this[int ordinal] => GetValue(ordinal);
        public override Object this[String name] => GetValue(GetOrdinal(name));
        public override int Depth => 0;
        public override int FieldCount => Names.Length;
        public override bool HasRows => Rows.Length > 0;
        public override bool IsClosed => Closed;
        public override int RecordsAffected => (int)Affected;

        public override bool GetBoolean(int ordinal) => GetFieldValue<bool>(ordinal);
        public override byte GetByte(int ordinal) => GetFieldValue<byte>(ordinal);
        public override char GetChar(int ordinal) => GetFieldValue<char>(ordinal);
        public override DateTime GetDateTime(int ordinal) => GetFieldValue<DateTime>(ordinal);
        public override decimal GetDecimal(int ordinal) => GetFieldValue<decimal>(ordinal);
        public override double GetDouble(int ordinal) => GetFieldValue<double>(ordinal);
        public override float GetFloat(int ordinal) => GetFieldValue<float>(ordinal);
        public override Guid GetGuid(int ordinal) => GetFieldValue<Guid>(ordinal);
        public override short GetInt16(int ordinal) => GetFieldValue<short>(ordinal);
        public override int GetInt32(int ordinal) => GetFieldValue<int>(ordinal);
        public override long GetInt64(int ordinal) => GetFieldValue<long>(ordinal);
        public override String GetString(int ordinal) => GetFieldValue<String>(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
        {
            var b = GetFieldValue<byte[]>(ordinal) ?? Array.Empty<byte>();
            if (buffer == null)
                return b.Length;
            var n = (int)Math.Max(0, Math.Min(length, b.Length - dataOffset));
            Array.Copy(b, dataOffset, buffer, bufferOffset, n);
            return n;
        }

        public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
        {
            var s = GetFieldValue<String>(ordinal) ?? "";
            if (buffer == null)
                return s.Length;
            var n = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
            s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
            return n;
        }

        public override String GetDataTypeName(int ordinal) => Types[ordinal].Name;
        public override Type GetFieldType(int ordinal) => Types[ordinal];
        public override String GetName(int ordinal) => Names[ordinal];

        public override int GetOrdinal(String name)
        {
            for (var i = 0; i < Names.Length; ++i)
                if (String.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            throw new IndexOutOfRangeException(name);
        }

        public override Object GetValue(int ordinal)
        {
            var v = Cell(ordinal);
            return v is DbFakeDefault ? DBNull.Value : v ?? DBNull.Value;
        }

        public override int GetValues(Object[] values)
        {
            var n = Math.Min(values.Length, Names.Length);
            for (var i = 0; i < n; ++i)
                values[i] = GetValue(i);
            return n;
        }

        public override bool NextResult()
        {
            Pos = Rows.Length;
            return false;
        }

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(NextResult());

        public override bool Read()
        {
            if (Closed || Pos >= Rows.Length)
                return false;
            ++Pos;
            return Pos < Rows.Length;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Read() ? TrueTask : FalseTask;
        }

        static readonly Task<bool> TrueTask = Task.FromResult(true);
        static readonly Task<bool> FalseTask = Task.FromResult(false);

        public override void Close() => Closed = true;

        public override IEnumerator GetEnumerator() => Rows.GetEnumerator();

#if DEBUG
        /// <summary>
        /// Debug only: columns, rows and the position
        /// </summary>
        public override String ToString() => String.Concat("Fake result: ", String.Join(", ", Names), " (", Rows.Length.ToString(), " rows, at ", Pos.ToString(), ", affected ", Affected.ToString(), ")");
#endif//DEBUG
    }

    /// <summary>
    /// A cell that reads as the default value of any requested type (the fake's answer to an unmatched scalar read)
    /// </summary>
    internal sealed class DbFakeDefault
    {
        public static readonly DbFakeDefault Instance = new();
    }

    /// <summary>
    /// Value conversions of the fake reader (slow path, tests only)
    /// </summary>
    internal static class DbFakeConvert
    {
        public static T To<T>(Object v)
        {
            if (v is T t)
                return t;
            if (v == null || v is DBNull || v is DbFakeDefault)
                return default;
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert(v, target);
        }

        static Object Convert(Object v, Type target)
        {
            if (target.IsInstanceOfType(v))
                return v;
            if (target.IsEnum)
                return Enum.ToObject(target, v is String s ? Enum.Parse(target, s) : System.Convert.ChangeType(v, Enum.GetUnderlyingType(target), CultureInfo.InvariantCulture));
            if (v is Enum)
                v = System.Convert.ChangeType(v, Enum.GetUnderlyingType(v.GetType()), CultureInfo.InvariantCulture);
            if (target == typeof(Guid))
                return v is String g ? Guid.Parse(g) : v is byte[] b ? new Guid(b, true) : v;
            if (target == typeof(String))
                return v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v.ToString();
            if (target == typeof(TimeSpan) && v is long ticks)
                return new TimeSpan(ticks);
            if (target == typeof(long) && v is TimeSpan ts)
                return ts.Ticks;
            if (target == typeof(DateOnly) && v is DateTime dt)
                return DateOnly.FromDateTime(dt);
            if (target == typeof(TimeOnly) && v is TimeSpan tod)
                return TimeOnly.FromTimeSpan(tod);
            return System.Convert.ChangeType(v, target, CultureInfo.InvariantCulture);
        }
    }
}
