using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// Native bulk load through MySqlBulkCopy (LOAD DATA LOCAL INFILE from an in memory stream), only handed out when the server has
    /// local_infile=ON AND the params allow it (MySqlDbParams.AllowBulkLoad, on by default except with verifying TLS modes). Plain INSERT semantics, no identities returned (ReturnIdentities forces the Statements strategy in the core).
    /// Rows are streamed in chunks of <see cref="ChunkRows"/> (one LOAD DATA per chunk, each reading the rows through a DbDataReader adapter over
    /// the member accessors: no DataTable). Values are converted per column like parameters (column converters first, then Guid -> BINARY(16)
    /// big endian / CHAR(36) text, DateTime -> UTC, enums -> name or number, BIT(1) through an UNSIGNED cast).
    /// LOAD DATA LOCAL turns data errors and duplicate keys into WARNINGS: any warning fails the load with a DbStatementException (classified
    /// from the warning code: 1062 DuplicateKey ...), except rounded decimals (the portable rule: rounding is no error). A failed load leaves
    /// nothing written: all chunks are one transaction (inside a transaction: a savepoint, the transaction itself goes on).
    /// </summary>
    internal sealed class MySqlBulkLoader : IDbBulkLoader
    {
        /// <summary>
        /// Rows per LOAD DATA statement
        /// </summary>
        public const int ChunkRows = 16384;

        /// <summary>
        /// max_error_count of a load (the server's maximum)
        /// </summary>
        const int MaxWarnings = 65535;

        public MySqlBulkLoader(MySqlDbProvider provider) => Provider = provider;

        readonly MySqlDbProvider Provider;

        /// <summary>
        /// One loaded column: the member, its converter (as an untyped delegate) and the actual column type
        /// </summary>
        sealed class Column
        {
            public DbMember Member;
            public Func<Object, Object> Convert;
            public DbColumnType Type;
            public MySqlDbType DbType;
            public bool Bit;
        }

        static Column[] Columns(DbTable table)
        {
            var bs = table.Bindings;
            var l = new List<Column>(bs.Count);
            foreach (var b in bs)
            {
                if (!b.Exists || b.Member.IsComputed)
                    continue;
                var actual = b.Actual.Kind == DbTypeKind.Default ? b.Declared : b.Actual;
                l.Add(new Column
                {
                    Member = b.Member,
                    // the provider's converter of the column, else the member's own ([DbConverter], [DbGuid] layouts, [DbJson] documents)
                    Convert = (b.Converter ?? b.Member.Converter) is { } conv ? Untyped(conv) : null,
                    Type = actual,
                    DbType = MySqlValues.DbTypeOf(actual, b.Member.Type),
                    Bit = MySqlConverters.IsBit(actual),
                });
            }
            return l.ToArray();
        }

        static readonly ConcurrentDictionary<IDbValueConverter, Func<Object, Object>> Converters = new();

        /// <summary>
        /// A boxed ToProvider of a typed converter (built once per converter)
        /// </summary>
        static Func<Object, Object> Untyped(IDbValueConverter c) => Converters.GetOrAdd(c, static c =>
        {
            var t = typeof(Boxed<,>).MakeGenericType(c.ClrType, c.ProviderType);
            return ((IBoxed)Activator.CreateInstance(t, c)).Convert;
        });

        interface IBoxed
        {
            Object Convert(Object value);
        }

        sealed class Boxed<TClr, TProvider> : IBoxed
        {
            public Boxed(IDbValueConverter c) => C = (DbValueConverter<TClr, TProvider>)c;
            readonly DbValueConverter<TClr, TProvider> C;
            public Object Convert(Object value) => value == null ? null : C.ToProvider((TClr)value);
        }

        /// <summary>
        /// Reads one member of a row as the value MySqlBulkCopy writes: values without a converter typed, with one box per column and load
        /// (overwritten row by row: MySqlBulkCopy formats a row before it reads the next one), the rest boxed
        /// </summary>
        abstract class Reader<T>
        {
            public abstract Object Get(ref T row);

            public static Reader<T>[] Of(Column[] cols)
            {
                var r = new Reader<T>[cols.Length];
                for (var i = 0; i < r.Length; ++i)
                    r[i] = cols[i].Convert != null ? new BoxedReader<T>(cols[i])
                        : (Reader<T>)Activator.CreateInstance(typeof(TypedReader<,>).MakeGenericType(typeof(T), cols[i].Member.Type), cols[i]);
                return r;
            }
        }

        sealed class BoxedReader<T>(Column c) : Reader<T>
        {
            public override Object Get(ref T row) => Value(c, c.Member.GetBoxed(row));
        }

        sealed class TypedReader<T, TV> : Reader<T>
        {
            public TypedReader(Column c)
            {
                C = c;
                Getter = ((DbMember<T, TV>)c.Member).Get;
                Round = c.Type.Kind == DbTypeKind.Decimal && c.Type.Precision > 0;
                Scale = Math.Min((int)c.Type.Scale, 28);
                Text = c.DbType == MySqlDbType.VarChar || c.DbType == MySqlDbType.String;
                Stamp = c.DbType == MySqlDbType.DateTime;
            }

            readonly Column C;
            readonly DbMember<T, TV>.Getter Getter;
            readonly bool Round;
            readonly int Scale;
            readonly bool Text;
            readonly bool Stamp;
            Object Box;

            /// <summary>
            /// A DATETIME value as MySqlBulkCopy writes it without allocating: MySqlBulkCopy formats a DateTime into a new string (80 bytes a
            /// value), a decimal straight into its buffer. The decimal yyyyMMddHHmmss.ffffff is the same DATETIME text to the server (same value,
            /// rounding and warnings as the connector's "yyyy-MM-dd HH:mm:ss.ffffff": verified on MySql 9.7 / MariaDB 13.1); years below 1000
            /// would lose their leading zeros (a shorter number is read as YYMMDD...), they stay DateTimes.
            /// </summary>
            Object Put(DateTime d)
            {
                if (!Stamp || d.Year < 1000)
                    return Put<DateTime>(d);
                var p = d.Year * 10000000000L + d.Month * 100000000L + d.Day * 1000000L + d.Hour * 10000L + d.Minute * 100L + d.Second;
                var v = (UInt128)(ulong)p * 1000000 + (ulong)(d.Ticks % TimeSpan.TicksPerSecond / 10);
                return Put(new decimal((int)(uint)v, (int)(uint)(v >> 32), (int)(uint)(v >> 64), false, 6));
            }

            static TX As<TX>(ref TV v) where TX : struct => typeof(TV) == typeof(TX) ? Unsafe.As<TV, TX>(ref v) : Unsafe.As<TV, TX?>(ref v).GetValueOrDefault();

            Object Put<TX>(TX v) where TX : struct
            {
                if (Box is TX)
                    Unsafe.Unbox<TX>(Box) = v;
                else
                    Box = v;
                return Box;
            }

            public override Object Get(ref T row)
            {
                var v = Getter(ref row);
                if (v is null)
                    return DBNull.Value;
                if (typeof(TV) == typeof(decimal) || typeof(TV) == typeof(decimal?))
                {
                    var m = As<decimal>(ref v);
                    // rounded as the server does it: LOAD DATA would report every rounded value (and only keeps 64 warnings)
                    return Put(Round ? Math.Round(m, Scale, MidpointRounding.AwayFromZero) : m);
                }
                if (typeof(TV) == typeof(long) || typeof(TV) == typeof(long?))
                    return Put(As<long>(ref v));
                if (typeof(TV) == typeof(int) || typeof(TV) == typeof(int?))
                    return Put(As<int>(ref v));
                if (typeof(TV) == typeof(double) || typeof(TV) == typeof(double?))
                    return Put(As<double>(ref v));
                if (typeof(TV) == typeof(float) || typeof(TV) == typeof(float?))
                    return Put(As<float>(ref v));
                if (typeof(TV) == typeof(DateTime) || typeof(TV) == typeof(DateTime?))
                    return Put(MySqlValues.Utc(As<DateTime>(ref v)));
                if (typeof(TV) == typeof(DateTimeOffset) || typeof(TV) == typeof(DateTimeOffset?))
                    return Put(As<DateTimeOffset>(ref v).UtcDateTime);
                if (typeof(TV) == typeof(DateOnly) || typeof(TV) == typeof(DateOnly?))
                    return Put<DateOnly>(As<DateOnly>(ref v));
                if (typeof(TV) == typeof(bool) || typeof(TV) == typeof(bool?))
                    return Put(As<bool>(ref v) ? 1 : 0);
                if (typeof(TV) == typeof(TimeSpan) || typeof(TV) == typeof(TimeSpan?))
                    return C.DbType == MySqlDbType.Time ? Put(As<TimeSpan>(ref v)) : Put(As<TimeSpan>(ref v).Ticks);
                if (DbIntegral<TV>.Is && !DbIntegral<TV>.IsUInt64 && !(DbIntegral<TV>.IsEnum && Text))
                    return Put(DbIntegral<TV>.ToInt64(ref v));
                return Value(C, v);
            }
        }

        static Object Value(Column c, Object value)
        {
            if (value == null)
                return DBNull.Value;
            if (c.Convert != null)
            {
                value = c.Convert(value);
                if (value == null)
                    return DBNull.Value;
            }
            switch (value)
            {
                case decimal m when c.Type.Kind == DbTypeKind.Decimal && c.Type.Precision > 0:
                    // rounded as the server does it: LOAD DATA would report every rounded value (and only keeps 64 warnings)
                    return Math.Round(m, Math.Min((int)c.Type.Scale, 28), MidpointRounding.AwayFromZero);
                case String s:
                    return WellFormed(s);
                case char ch:
                    return Char.IsSurrogate(ch) ? "\ufffd" : ch.ToString();
                case Guid g:
                    return MySqlValues.ToValue(g, c.DbType, c.Type.Length);
                case DateTime d:
                    return MySqlValues.Utc(d);
                case DateTimeOffset o:
                    return o.UtcDateTime;
                case TimeSpan ts:
                    return c.DbType == MySqlDbType.Time ? ts : ts.Ticks;
                case bool b:
                    return b ? 1 : 0;
                case Enum e:
                    if (c.DbType == MySqlDbType.VarChar || c.DbType == MySqlDbType.String)
                        return e.ToString();
                    return System.Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), System.Globalization.CultureInfo.InvariantCulture);
            }
            return value;
        }

        /// <summary>
        /// Lone surrogates as U+FFFD (what a text parameter sends): the encoder of MySqlBulkCopy throws in the middle of the data, which breaks the
        /// connection
        /// </summary>
        static String WellFormed(String s)
        {
            for (var i = 0; i < s.Length; ++i)
                if (Char.IsSurrogate(s[i]))
                {
                    if (Char.IsHighSurrogate(s[i]) && i + 1 < s.Length && Char.IsLowSurrogate(s[i + 1]))
                        ++i;
                    else
                        return System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(s));
                }
            return s;
        }

        public async ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, IAsyncEnumerable<T> rows, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(rows);
            var cols = Columns(table);
            var buffer = new List<T>(Math.Min(ChunkRows, 1024));
            return await AtomicAsync(session, async () =>
            {
                long total = 0;
                await foreach (var r in rows.WithCancellation(ct))
                {
                    buffer.Add(r);
                    if (buffer.Count >= ChunkRows)
                    {
                        total += await ChunkAsync(session, table, cols, buffer, ct);
                        buffer.Clear();
                    }
                }
                if (buffer.Count > 0)
                    total += await ChunkAsync(session, table, cols, buffer, ct);
                return total;
            }, ct);
        }

        /// <summary>
        /// All or nothing: LOAD DATA LOCAL keeps the rows before a bad one. Outside a transaction the load is a transaction of its own, inside one
        /// a savepoint.
        /// </summary>
        static async ValueTask<long> AtomicAsync(DbSession session, Func<ValueTask<long>> load, CancellationToken ct)
        {
            var con = (MySqlConnection)session.Connection;
            var inside = session.Transaction != null;
            // the server keeps at most max_error_count warnings (0 = none: a truncated value would be written without any sign of it, a warning is the
            // only error LOAD DATA LOCAL reports), and notes of rounded values could push a warning out: the maximum for the load. The session is reset
            // when it ends (session.Connection).
            await RunAsync(con, inside ? "SET SESSION max_error_count = 65535;SAVEPOINT sw_bulk" : "SET SESSION max_error_count = 65535;START TRANSACTION", ct);
            long n;
            try
            {
                n = await load();
            }
            catch
            {
                try
                {
                    await RunAsync(con, inside ? "ROLLBACK TO SAVEPOINT sw_bulk" : "ROLLBACK", CancellationToken.None);
                }
                catch (Exception)
                {
                    // the connection is gone or the server rolled everything back (deadlock): the failure of the load is the one to report
                }
                throw;
            }
            await RunAsync(con, inside ? "RELEASE SAVEPOINT sw_bulk" : "COMMIT", ct);
            return n;
        }

        static async ValueTask RunAsync(MySqlConnection con, String text, CancellationToken ct)
        {
            await using var cmd = new MySqlCommand(text, con);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(table);
            if (rows.IsEmpty)
                return 0;
            var cols = Columns(table);
            return await AtomicAsync(session, async () =>
            {
                long total = 0;
                for (var start = 0; start < rows.Length; start += ChunkRows)
                {
                    var chunk = rows.Slice(start, Math.Min(ChunkRows, rows.Length - start));
                    total += await ChunkAsync(session, table, cols, new MemoryList<T>(chunk), ct);
                }
                return total;
            }, ct);
        }

        async ValueTask<long> ChunkAsync<T>(DbSession session, DbTable table, Column[] cols, IReadOnlyList<T> rows, CancellationToken ct)
        {
            var con = (MySqlConnection)session.Connection;
            var d = table.Db.Dialect;
            var bulk = new MySqlBulkCopy(con)
            {
                DestinationTableName = table.Ref.Quoted,
                BulkCopyTimeout = session.TimeoutSeconds,
            };
            for (var i = 0; i < cols.Length; ++i)
            {
                if (cols[i].Bit)
                {
                    // an expression is SQL text, a plain column name is quoted by MySqlBulkCopy
                    var name = Quote(d, cols[i].Member.Column);
                    var v = String.Concat("@b", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    bulk.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, v, String.Concat(name, " = CAST(", v, " AS UNSIGNED)")));
                }
                else
                    bulk.ColumnMappings.Add(new MySqlBulkCopyColumnMapping(i, cols[i].Member.Column));
            }
            // the warnings are collected here: when rows are missing (duplicates) MySqlBulkCopy throws without them
            var warnings = new List<MySqlError>();
            MySqlInfoMessageEventHandler collect = (_, e) => warnings.AddRange(e.Errors);
            con.InfoMessage += collect;
            MySqlBulkCopyResult res = null;
            MySqlException failure = null;
            try
            {
                using var reader = new RowReader<T>(rows, cols);
                res = await bulk.WriteToServerAsync(reader, ct);
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.BulkCopyFailed)
            {
                failure = ex;
            }
            finally
            {
                con.InfoMessage -= collect;
            }
            if (res?.Warnings != null && warnings.Count == 0)
                warnings.AddRange(res.Warnings);
            // a note (a rounded number in an adopted column) is no error, unless notes can hide warnings (the server keeps MaxWarnings)
            var w = warnings.Find(x => !String.Equals(x.Level, "Note", StringComparison.OrdinalIgnoreCase)) ?? (warnings.Count >= MaxWarnings ? warnings[0] : null);
            if (w == null && failure == null)
                return res.RowsInserted;
            var code = w == null ? (int)failure.ErrorCode : (int)w.ErrorCode;
            var kind = Provider.ClassifyCode(code);
            // a duplicate of a LOAD DATA LOCAL is skipped with a warning; the message has the key value: only with LogValues
            // a violated CHECK constraint (MySql 3819, MariaDB 4025) has no kind, like the failure of a statement; other unknown warnings are about values
            if (kind == DbErrorKind.Unknown && code != 3819 && code != 4025)
                kind = DbErrorKind.DataTooLong;
            throw new DbStatementException(String.Concat("The bulk load into ", table.Ref.Quoted, " failed, ", warnings.Count.ToString(), " warning(s)", table.Db.LogValues && w != null ? ", first: " + w.Message : ""),
                failure, kind, "BulkLoad:" + table.Ref.Quoted, null, table.Ref, code.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        static String Quote(DbDialect d, String name)
        {
            var w = new DbSqlWriter(d, name.Length + 2);
            try
            {
                d.QuoteIdentifier(ref w, name.AsSpan());
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// A ReadOnlyMemory as a read only list (the reader adapter reads by index)
        /// </summary>
        sealed class MemoryList<T> : IReadOnlyList<T>
        {
            public MemoryList(ReadOnlyMemory<T> m) => M = m;
            readonly ReadOnlyMemory<T> M;
            public T this[int index] => M.Span[index];
            public int Count => M.Length;
            public IEnumerator<T> GetEnumerator()
            {
                for (var i = 0; i < M.Length; ++i)
                    yield return M.Span[i];
            }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// A forward only DbDataReader over buffered rows: one value per (row, column) through the member accessor and the column conversion
        /// </summary>
        sealed class RowReader<T> : DbDataReader
        {
            public RowReader(IReadOnlyList<T> rows, Column[] cols)
            {
                Rows = rows;
                Cols = cols;
                Readers = Reader<T>.Of(cols);
                Current = new Object[cols.Length];
            }

            readonly IReadOnlyList<T> Rows;
            readonly Column[] Cols;
            readonly Reader<T>[] Readers;
            readonly Object[] Current;
            int Index = -1;
            bool Closed;

            public override bool Read()
            {
                if (++Index >= Rows.Count)
                    return false;
                var row = Rows[Index];
                var readers = Readers;
                for (var i = 0; i < readers.Length; ++i)
                    Current[i] = readers[i].Get(ref row);
                return true;
            }

            public override Object GetValue(int ordinal) => Current[ordinal];
            public override int GetValues(Object[] values)
            {
                var n = Math.Min(values.Length, Current.Length);
                Array.Copy(Current, values, n);
                return n;
            }
            public override bool IsDBNull(int ordinal) => Current[ordinal] == DBNull.Value;
            public override int FieldCount => Cols.Length;
            public override String GetName(int ordinal) => Cols[ordinal].Member.Column;
            public override int GetOrdinal(String name)
            {
                for (var i = 0; i < Cols.Length; ++i)
                    if (String.Equals(Cols[i].Member.Column, name, StringComparison.OrdinalIgnoreCase))
                        return i;
                throw new IndexOutOfRangeException(name);
            }
            public override Type GetFieldType(int ordinal) => Current[ordinal]?.GetType() ?? typeof(Object);
            public override String GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
            public override Object this[int ordinal] => GetValue(ordinal);
            public override Object this[String name] => GetValue(GetOrdinal(name));
            public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
            public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);
            public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
            {
                var b = (byte[])GetValue(ordinal);
                if (buffer == null)
                    return b.Length;
                var n = (int)Math.Min(length, b.Length - dataOffset);
                Array.Copy(b, dataOffset, buffer, bufferOffset, n);
                return n;
            }
            public override char GetChar(int ordinal) => (char)GetValue(ordinal);
            public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
            {
                var s = (String)GetValue(ordinal);
                if (buffer == null)
                    return s.Length;
                var n = (int)Math.Min(length, s.Length - dataOffset);
                s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
                return n;
            }
            public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
            public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
            public override double GetDouble(int ordinal) => (double)GetValue(ordinal);
            public override float GetFloat(int ordinal) => (float)GetValue(ordinal);
            public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
            public override short GetInt16(int ordinal) => (short)GetValue(ordinal);
            public override int GetInt32(int ordinal) => (int)GetValue(ordinal);
            public override long GetInt64(int ordinal) => (long)GetValue(ordinal);
            public override String GetString(int ordinal) => (String)GetValue(ordinal);
            public override int Depth => 0;
            public override bool HasRows => Rows.Count > 0;
            public override bool IsClosed => Closed;
            public override int RecordsAffected => -1;
            public override bool NextResult() => false;
            public override IEnumerator GetEnumerator() => throw new NotSupportedException();
            public override void Close() => Closed = true;
        }

#if DEBUG
        public override String ToString() => "MySqlBulkCopy (LOAD DATA LOCAL INFILE), " + ChunkRows.ToString() + " rows per chunk";
#endif//DEBUG
    }
}
