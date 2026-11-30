using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Native bulk load through SqlBulkCopy (TDS bulk load, INSERT BULK) on the session's connection. Plain INSERT semantics, no identities
    /// returned (ReturnIdentities forces the Statements strategy in the core).
    /// </summary>
    /// <remarks>
    /// Lifetime: one stateless instance per provider. Thread safe.
    /// Rows are read by SqlBulkCopy through a forward only IDataReader adapter over typed, generated column readers (no DataTable, no per row
    /// array: one value array per load). SqlBulkCopy reads a non SqlDataReader source through GetValue: one box per column and load, reused; values are
    /// converted like parameters (column converter first, then <see cref="MsSqlValues.ToValue{T}(T, SqlDbType?, int, Object)"/> by the column's
    /// SqlDbType: unsigned / sbyte / enum / char / TimeSpan ticks / ulong decimal / Guid text, DateTime and DateTimeOffset -> UTC DateTime).
    /// Transaction: the core opens transactions with T-SQL (BEGIN TRANSACTION sent lazily with the first statement: the loader flushes it
    /// first). SqlClient tracks such a transaction (LocalFromTSQL) and SqlBulkCopy refuses it without a SqlTransaction ("Unexpected existing
    /// transaction.", also with UseInternalTransaction). Inside a session transaction the load runs in a NESTED API transaction
    /// (SqlConnection.BeginTransaction with the session's isolation level: @@TRANCOUNT 2) that is always committed afterwards, which only
    /// decrements @@TRANCOUNT: the rows belong to the session's transaction and its ROLLBACK removes them. Outside a transaction no
    /// transaction is used (BatchSize 0: one INSERT BULK statement, atomic on its own). Never TableLock.
    /// Options: KeepNulls | CheckConstraints | FireTriggers, KeepIdentity when a row carries an explicit identity value (the identity column is
    /// then loaded as given for all rows, like the statements path with IDENTITY_INSERT ON). BatchSize 0 (one batch), EnableStreaming,
    /// BulkCopyTimeout = the session's timeout. A failed load (duplicate key ...) inserts nothing of that bulk copy and throws a
    /// <see cref="DbStatementException"/> classified by the provider (2627 / 2601 DuplicateKey ...).
    /// The streaming overload loads chunks of <see cref="ChunkRows"/> rows (one bulk copy each, the explicit identity is decided per chunk:
    /// run it in a transaction for all or nothing).
    /// </remarks>
    internal sealed class MsSqlBulkLoader : IDbBulkLoader, IDbStagedLoader
    {
        /// <summary>
        /// Load rows (the insert columns and the position of each row) into the session's stage table
        /// </summary>
        public async ValueTask StageAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, String stage, CancellationToken ct)
        {
            var cols = SpareColumns<T>.Rent(table, false) ?? Columns(table, false);
            try
            {
                var all = new ColumnReader<T>[cols.Length + 1];
                cols.CopyTo(all, 0);
                all[^1] = new RowPosition<T>();
                await CopyAsync(session, table, rows, all, stage, SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, ct);
            }
            finally
            {
                SpareColumns<T>.Return(table, false, cols);
            }
        }

        /// <summary>
        /// Microsoft.Data.SqlClient 7 breaks the TDS stream ("The stream ended unexpectedly") when a NULL json value is followed by another
        /// json column of the row (verified with a plain DataTable), and silently drops the rows after a row whose json value is NULL (no error,
        /// RowsCopied counts them): tables with two or more native json columns, or a nullable one, are written with statements
        /// </summary>
        public bool CanLoad<T>(DbTable<T> table)
        {
            if (!(table.Db.Dialect.Caps?.Json ?? false))
                return true;
            var n = 0;
            foreach (var c in table.Def.Columns)
                if (c.Type.Kind is DbTypeKind.Json or DbTypeKind.Array && !c.Type.IsJsonScalar && (c.Nullable || ++n > 1))
                    return false;
            return true;
        }

        /// <summary>
        /// Rows per bulk copy of the streaming overload
        /// </summary>
        public const int ChunkRows = 65536;

        /// <summary>
        /// Load an async sequence of rows (chunks of ChunkRows rows, one bulk copy each), returns the number of rows written
        /// </summary>
        public async ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, IAsyncEnumerable<T> rows, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(table);
            ArgumentNullException.ThrowIfNull(rows);
            var buffer = new T[1024];
            var count = 0;
            long total = 0;
            await foreach (var r in rows.WithCancellation(ct))
            {
                if (count == buffer.Length)
                {
                    if (count >= ChunkRows)
                    {
                        total += await ChunkAsync(session, table, new ReadOnlyMemory<T>(buffer, 0, count), ct);
                        Array.Clear(buffer, 0, count);
                        count = 0;
                    }
                    else
                        Array.Resize(ref buffer, Math.Min(ChunkRows, buffer.Length * 2));
                }
                buffer[count++] = r;
            }
            if (count > 0)
                total += await ChunkAsync(session, table, new ReadOnlyMemory<T>(buffer, 0, count), ct);
            return total;
        }

        /// <summary>
        /// Load rows from memory with one bulk copy, returns the number of rows written
        /// </summary>
        public ValueTask<long> LoadAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(session);
            ArgumentNullException.ThrowIfNull(table);
            if (rows.IsEmpty)
                return ValueTask.FromResult(0L);
            return ChunkAsync(session, table, rows, ct);
        }

        static async ValueTask<long> ChunkAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, CancellationToken ct)
        {
            var explicitId = HasExplicitIdentity(table, rows.Span);
            var cols = SpareColumns<T>.Rent(table, explicitId) ?? Columns(table, explicitId);
            try
            {
                return await CopyAsync(session, table, rows, cols, table.Ref.Quoted,
                    SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers | (explicitId ? SqlBulkCopyOptions.KeepIdentity : SqlBulkCopyOptions.Default), ct);
            }
            finally
            {
                SpareColumns<T>.Return(table, explicitId, cols);
            }
        }

        static async ValueTask<long> CopyAsync<T>(DbSession session, DbTable<T> table, ReadOnlyMemory<T> rows, ColumnReader<T>[] cols, String destination, SqlBulkCopyOptions options, CancellationToken ct)
        {
            // the session's BEGIN is sent lazily with its first statement: send it now, the load must run inside the transaction
            await session.FlushAsync(null, 0, ct);
            session.Touched = true;
            var con = (SqlConnection)session.RawConnection;
            var mode = session.TxModeOrNull;
            SqlTransaction nested = null;
            var reader = new RowReader<T>(rows, cols);
            try
            {
                // SqlBulkCopy refuses a connection with an open T-SQL transaction ("Unexpected existing transaction.") unless it gets a
                // SqlTransaction: a nested API transaction (@@TRANCOUNT + 1, same isolation level) that is always COMMITTED afterwards, which
                // only decrements @@TRANCOUNT: the rows stay part of the session's transaction (its ROLLBACK removes them)
                if (mode != null)
                    nested = (SqlTransaction)await con.BeginTransactionAsync(Isolation(mode.Value), ct);
                using var bulk = new SqlBulkCopy(con, options, nested)
                {
                    DestinationTableName = destination,
                    BatchSize = 0,
                    // the values are in memory: streaming would only wrap them (and SqlClient breaks the TDS stream of streamed json)
                    EnableStreaming = false,
                    BulkCopyTimeout = Math.Max(0, session.TimeoutSeconds),
                };
                for (var i = 0; i < cols.Length; ++i)
                    bulk.ColumnMappings.Add(new SqlBulkCopyColumnMapping(i, cols[i].Name));
                Exception failure = null;
                try
                {
                    // SqlBulkCopy waits for the server's reply to a load synchronously: never on a UI thread
                    if (SynchronizationContext.Current == null)
                        await bulk.WriteToServerAsync(reader, ct);
                    else
                        await Task.Run(() => bulk.WriteToServerAsync(reader, ct), ct);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                if (nested != null)
                {
                    var commitFailure = await EndNestedAsync(nested, failure != null);
                    nested = null;
                    failure ??= commitFailure;
                }
                if (failure != null)
                {
                    var w = Wrap(table, failure);
                    if (ReferenceEquals(w, failure))
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                    throw w;
                }
                var n = bulk.RowsCopied64;
                return n > 0 ? n : reader.Count;
            }
            catch (SqlException ex)
            {
                throw Wrap(table, ex);
            }
            finally
            {
                if (nested != null)
                    await EndNestedAsync(nested, true);
                reader.Dispose();
            }
        }

        /// <summary>
        /// The isolation level of the nested transaction: the session transaction's own (a nested BEGIN with another level would change the
        /// session's isolation level for the rest of the outer transaction, see MsSqlDialect.BeginTransaction)
        /// </summary>
        static IsolationLevel Isolation(DbTxMode mode) => mode switch
        {
            DbTxMode.Snapshot => IsolationLevel.Snapshot,
            DbTxMode.Serializable => IsolationLevel.Serializable,
            _ => IsolationLevel.ReadCommitted,
        };

        /// <summary>
        /// End the nested transaction: COMMIT (only decrements @@TRANCOUNT, a failed bulk statement is already undone by the server). Never
        /// ROLLBACK while the outer transaction is healthy (a ROLLBACK rolls back the whole session transaction). A transaction the server
        /// already rolled back (deadlock, severe error) is completed: nothing to send. A doomed one (COMMIT fails) is rolled back (the core's
        /// IF @@TRANCOUNT &gt; 0 ROLLBACK copes). Returns the commit failure after a successful load (null = committed).
        /// </summary>
        static async ValueTask<Exception> EndNestedAsync(SqlTransaction nested, bool failed)
        {
            try
            {
                if (nested.Connection == null)
                    return null;
                try
                {
                    await nested.CommitAsync(CancellationToken.None);
                    return null;
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                {
                    try
                    {
                        if (nested.Connection != null)
                            await nested.RollbackAsync(CancellationToken.None);
                    }
                    catch (Exception) when (failed)
                    {
                        // the load failed already: report that failure
                    }
                    return failed ? null : ex;
                }
            }
            finally
            {
                if (nested.Connection == null)
                    await nested.DisposeAsync();
            }
        }

        /// <summary>
        /// A failure of the bulk copy as a classified DbStatementException (cancellation and the layer's own exceptions as is)
        /// </summary>
        static Exception Wrap(DbTable table, Exception ex)
        {
            String code = null;
            DbErrorKind kind;
            switch (ex)
            {
                case SqlException se:
                    kind = MsSqlDbProvider.Classify(se);
                    if (kind == DbErrorKind.Unknown && se.Number is 4815 or 4816)
                        kind = DbErrorKind.DataTooLong;        // invalid column length / precision from the bcp client
                    code = se.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case InvalidOperationException when ex.InnerException is SqlException ise:
                    kind = MsSqlDbProvider.Classify(ise);
                    code = ise.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case InvalidOperationException:
                    // client side checks of SqlBulkCopy: a NULL into a NOT NULL column, a value it can't convert to the column type
                    kind = ex.Message.Contains("DBNull", StringComparison.Ordinal) ? DbErrorKind.NullViolation
                        : ex.InnerException is InvalidCastException or FormatException or OverflowException or ArgumentException ? DbErrorKind.DataTooLong
                        : DbErrorKind.Unknown;
                    break;
                default:
                    // cancellation, the layer's own exceptions, transport failures: as is
                    return ex;
            }
            return new DbStatementException(String.Concat("The bulk load into ", table.Ref.Quoted, " failed: ", ex.Message), ex, kind,
                "BulkLoad:" + table.Ref.Quoted, null, table.Ref, code);
        }

        /// <summary>
        /// True when a row carries an explicit (non default) identity value
        /// </summary>
        static bool HasExplicitIdentity<T>(DbTable<T> table, ReadOnlySpan<T> rows)
        {
            var id = table.Def.Identity?.Member;
            if (id == null)
                return false;
            switch (id)
            {
                case DbMember<T, long> l:
                    for (var i = 0; i < rows.Length; ++i)
                    {
                        var r = rows[i];
                        if (l.Get(ref r) != 0)
                            return true;
                    }
                    return false;
                case DbMember<T, int> n:
                    for (var i = 0; i < rows.Length; ++i)
                    {
                        var r = rows[i];
                        if (n.Get(ref r) != 0)
                            return true;
                    }
                    return false;
            }
            for (var i = 0; i < rows.Length; ++i)
                if (!id.IsDefault(rows[i]))
                    return true;
            return false;
        }

        /// <summary>
        /// The loaded columns: the insertable members (no computed column, the identity only with explicit values) that exist in the table
        /// </summary>
        static ColumnReader<T>[] Columns<T>(DbTable<T> table, bool explicitId)
        {
            var insert = table.Map.InsertColumns;
            var identity = explicitId ? table.Def.Identity?.Member : null;
            var l = new List<ColumnReader<T>>();
            foreach (var b in table.Bindings)
            {
                var m = b.Member;
                if (m == null || !b.Exists || m.IsComputed || !(insert.Contains(m.Index) || ReferenceEquals(m, identity)))
                    continue;
                l.Add(ColumnReader<T>.Create(m, b.Converter ?? m.Converter, b.Actual.Kind != DbTypeKind.Default ? b.Actual : b.Declared));
            }
            if (l.Count == 0)
                throw new DbDefinitionException(String.Concat("Table ", table.Ref.Quoted, " has no insertable column to bulk load"), typeof(T));
            return l.ToArray();
        }

        /// <summary>
        /// The column readers of the last finished load of a table binding (one load at a time uses them: they hold the boxes of its values),
        /// valid while the table has the same bindings
        /// </summary>
        sealed class SpareColumns<T>
        {
            static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbTable<T>, SpareColumns<T>> Tables = new();

            sealed class Entry
            {
                public ColumnReader<T>[] Cols;
                public Object Bindings;
                public bool ExplicitId;
            }

            Entry Spare;

            public static ColumnReader<T>[] Rent(DbTable<T> table, bool explicitId)
            {
                if (!Tables.TryGetValue(table, out var s))
                    return null;
                var e = Interlocked.Exchange(ref s.Spare, null);
                return e != null && e.ExplicitId == explicitId && ReferenceEquals(e.Bindings, table.Bindings) ? e.Cols : null;
            }

            public static void Return(DbTable<T> table, bool explicitId, ColumnReader<T>[] cols)
                => Tables.GetOrCreateValue(table).Spare = new Entry { Cols = cols, Bindings = table.Bindings, ExplicitId = explicitId };
        }

        /// <summary>
        /// Reads one member of a row as the value SqlBulkCopy writes (generated per member type, converter and nullability)
        /// </summary>
        abstract class ColumnReader<T>
        {
            /// <summary>
            /// The column name (unquoted, the destination of the column mapping)
            /// </summary>
            public String Name;

            /// <summary>
            /// The CLR type of the values (GetFieldType)
            /// </summary>
            public Type FieldType;
            /// <summary>
            /// The value of the row (DBNull.Value for null)
            /// </summary>
            public abstract Object Get(ref T row);

            public static ColumnReader<T> Create(DbMember member, IDbValueConverter converter, in DbColumnType column)
            {
                var type = member.Type;
                var under = Nullable.GetUnderlyingType(type);
                var map = MsSqlTypes.Map(column);
                SqlDbType? db = map?.Type;
                var size = column.Length;
                ColumnReader<T> r;
                if (converter == null)
                {
                    var g = typeof(Plain<,>).MakeGenericType(typeof(T), type);
                    r = (ColumnReader<T>)Activator.CreateInstance(g, member, db, size);
                }
                else
                {
                    var c = under == null
                        ? typeof(Converted<,,>).MakeGenericType(typeof(T), type, converter.ProviderType)
                        : typeof(ConvertedNullable<,,>).MakeGenericType(typeof(T), under, converter.ProviderType);
                    r = (ColumnReader<T>)Activator.CreateInstance(c, member, converter, db, size);
                }
                r.Name = member.Column;
                r.FieldType = FieldTypeOf(db, converter?.ProviderType ?? under ?? type);
                return r;
            }

            static Type FieldTypeOf(SqlDbType? db, Type value)
            {
                switch (db)
                {
                    case SqlDbType.Bit:
                        return typeof(bool);
                    case SqlDbType.TinyInt:
                        return typeof(byte);
                    case SqlDbType.SmallInt:
                        return typeof(short);
                    case SqlDbType.Int:
                        return typeof(int);
                    case SqlDbType.BigInt:
                        return typeof(long);
                    case SqlDbType.Decimal:
                        return typeof(decimal);
                    case SqlDbType.Real:
                        return typeof(float);
                    case SqlDbType.Float:
                        return typeof(double);
                    case SqlDbType.NVarChar:
                    case SqlDbType.VarChar:
                    case SqlDbType.NChar:
                    case SqlDbType.Char:
                        return typeof(String);
                    case SqlDbType.VarBinary:
                    case SqlDbType.Binary:
                        return typeof(byte[]);
                    case SqlDbType.UniqueIdentifier:
                        return typeof(Guid);
                    case SqlDbType.DateTime2:
                    case SqlDbType.Date:
                        return typeof(DateTime);
                    case SqlDbType.DateTimeOffset:
                        return typeof(DateTimeOffset);
                    case SqlDbType.Time:
                        return typeof(TimeSpan);
                }
                var u = Nullable.GetUnderlyingType(value) ?? value;
                return u == typeof(DateTimeOffset) || u == typeof(DateOnly) ? typeof(DateTime) : u == typeof(TimeOnly) ? typeof(TimeSpan) : u;
            }

            /// <summary>
            /// The bulk copy value of a parameter value (DateOnly as a DateTime: SqlBulkCopy converts a DateTime into a date column)
            /// </summary>
            protected Object Value<TV>(TV value, SqlDbType? type, int size)
            {
                var v = MsSqlValues.ToValue(value, type, size, Box);
                // the box of the next row's value (a NULL keeps it); values without a box (text, binary) are not kept
                if (v != DBNull.Value && v is ValueType)
                    Box = v;
                return v;
            }

            /// <summary>
            /// The box of the last value, overwritten by the next one
            /// </summary>
            Object Box;
        }

        /// <summary>
        /// The position of the row in the load (0, 1, ...)
        /// </summary>
        sealed class RowPosition<TRow> : ColumnReader<TRow>
        {
            public RowPosition()
            {
                Name = "sw_rn";
                FieldType = typeof(int);
            }

            int Next;

            public override Object Get(ref TRow row) => Value(Next++, SqlDbType.Int, 0);
        }

        /// <summary>
        /// A member written as is (a Nullable without value is DBNull)
        /// </summary>
        sealed class Plain<TRow, TValue> : ColumnReader<TRow>
        {
            public Plain(DbMember<TRow, TValue> member, SqlDbType? type, int size)
            {
                Getter = member.Get;
                Type = type;
                Size = size;
            }

            readonly DbMember<TRow, TValue>.Getter Getter;
            readonly SqlDbType? Type;
            readonly int Size;

            public override Object Get(ref TRow row) => Value(Getter(ref row), Type, Size);
        }

        /// <summary>
        /// A member converted to the provider type first
        /// </summary>
        sealed class Converted<TRow, TValue, TProvider> : ColumnReader<TRow>
        {
            public Converted(DbMember<TRow, TValue> member, DbValueConverter<TValue, TProvider> converter, SqlDbType? type, int size)
            {
                Getter = member.Get;
                Convert = converter;
                Type = type;
                Size = size;
            }

            readonly DbMember<TRow, TValue>.Getter Getter;
            readonly DbValueConverter<TValue, TProvider> Convert;
            readonly SqlDbType? Type;
            readonly int Size;

            public override Object Get(ref TRow row)
            {
                var v = Getter(ref row);
                if (v is null)
                    return DBNull.Value;
                return Value(Convert.ToProvider(v), Type, Size);
            }
        }

        /// <summary>
        /// A nullable value type member converted to the provider type (TimeSpan?)
        /// </summary>
        sealed class ConvertedNullable<TRow, TValue, TProvider> : ColumnReader<TRow> where TValue : struct
        {
            public ConvertedNullable(DbMember<TRow, TValue?> member, DbValueConverter<TValue, TProvider> converter, SqlDbType? type, int size)
            {
                Getter = member.Get;
                Convert = converter;
                Type = type;
                Size = size;
            }

            readonly DbMember<TRow, TValue?>.Getter Getter;
            readonly DbValueConverter<TValue, TProvider> Convert;
            readonly SqlDbType? Type;
            readonly int Size;

            public override Object Get(ref TRow row)
            {
                var n = Getter(ref row);
                if (!n.HasValue)
                    return DBNull.Value;
                return Value(Convert.ToProvider(n.Value), Type, Size);
            }
        }

        /// <summary>
        /// A forward only IDataReader over rows in memory: Read converts the values of the next row (one value array per reader), GetValue
        /// returns them. Deliberately NOT a DbDataReader: SqlBulkCopy awaits ReadAsync of a DbDataReader through a chain of continuations per
        /// row (8 objects, ~560 bytes and a thread pool hop per row), an IDataReader is read synchronously (the rows are in memory anyway).
        /// The boxes of the values are reused row by row: SqlBulkCopy converts and writes a value before it reads the next row.
        /// </summary>
        sealed class RowReader<T> : IDataReader
        {
            public RowReader(ReadOnlyMemory<T> rows, ColumnReader<T>[] cols)
            {
                Rows = rows;
                Cols = cols;
                Current = new Object[cols.Length];
            }

            readonly ReadOnlyMemory<T> Rows;
            readonly ColumnReader<T>[] Cols;
            readonly Object[] Current;
            int Index = -1;
            bool Closed;

            /// <summary>
            /// The rows read so far
            /// </summary>
            public long Count => Math.Clamp(Index, 0, Rows.Length);

            public bool Read()
            {
                if (Closed || Index >= Rows.Length)
                    return false;
                if (++Index >= Rows.Length)
                {
                    Array.Clear(Current);
                    return false;
                }
                var row = Rows.Span[Index];
                var cols = Cols;
                var cur = Current;
                for (var i = 0; i < cols.Length; ++i)
                    cur[i] = cols[i].Get(ref row);
                return true;
            }

            public Object GetValue(int ordinal) => Current[ordinal];
            public int GetValues(Object[] values)
            {
                var n = Math.Min(values.Length, Current.Length);
                Array.Copy(Current, values, n);
                return n;
            }
            public bool IsDBNull(int ordinal) => Current[ordinal] == DBNull.Value;
            public int FieldCount => Cols.Length;
            public String GetName(int ordinal) => Cols[ordinal].Name;
            public int GetOrdinal(String name)
            {
                for (var i = 0; i < Cols.Length; ++i)
                    if (String.Equals(Cols[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        return i;
                throw new IndexOutOfRangeException(name);
            }
            public Type GetFieldType(int ordinal) => Cols[ordinal].FieldType;
            public String GetDataTypeName(int ordinal) => Cols[ordinal].FieldType.Name;
            public Object this[int ordinal] => GetValue(ordinal);
            public Object this[String name] => GetValue(GetOrdinal(name));
            public bool GetBoolean(int ordinal) => (bool)Current[ordinal];
            public byte GetByte(int ordinal) => (byte)Current[ordinal];
            public long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length)
            {
                var b = (byte[])Current[ordinal];
                if (buffer == null)
                    return b.Length;
                if (dataOffset >= b.Length)
                    return 0;
                var n = (int)Math.Min(length, b.Length - dataOffset);
                Array.Copy(b, dataOffset, buffer, bufferOffset, n);
                return n;
            }
            public char GetChar(int ordinal) => (char)Current[ordinal];
            public long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
            {
                var s = (String)Current[ordinal];
                if (buffer == null)
                    return s.Length;
                if (dataOffset >= s.Length)
                    return 0;
                var n = (int)Math.Min(length, s.Length - dataOffset);
                s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
                return n;
            }
            public IDataReader GetData(int ordinal) => throw new NotSupportedException();
            public DateTime GetDateTime(int ordinal) => (DateTime)Current[ordinal];
            public decimal GetDecimal(int ordinal) => (decimal)Current[ordinal];
            public double GetDouble(int ordinal) => (double)Current[ordinal];
            public float GetFloat(int ordinal) => (float)Current[ordinal];
            public Guid GetGuid(int ordinal) => (Guid)Current[ordinal];
            public short GetInt16(int ordinal) => (short)Current[ordinal];
            public int GetInt32(int ordinal) => (int)Current[ordinal];
            public long GetInt64(int ordinal) => (long)Current[ordinal];
            public String GetString(int ordinal) => (String)Current[ordinal];
            public int Depth => 0;
            public bool IsClosed => Closed;
            public int RecordsAffected => -1;
            public bool NextResult() => false;
            public DataTable GetSchemaTable() => null;
            public void Close() => Closed = true;
            public void Dispose() => Closed = true;
        }

#if DEBUG
        /// <summary>
        /// Debug only: what the loader does
        /// </summary>
        public override String ToString() => "SqlBulkCopy bulk loader (IDataReader adapter over typed column readers, " + ChunkRows.ToString() + " rows per streamed chunk)";
#endif//DEBUG
    }
}
