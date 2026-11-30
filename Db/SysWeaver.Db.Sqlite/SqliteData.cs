using System;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Data.SQLite;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// The command of the provider: an SQLiteCommand with
    /// - typed reads by storage class (<see cref="SqliteDbReader"/>: System.Data.SQLite converts by the DECLARED type, a GUID column reads
    ///   as a .NET byte order Guid, GetFieldValue&lt;int&gt; of an INTEGER fails),
    /// - CommandTimeout and cancellation through sqlite3_interrupt (a timed out statement is a TimeoutException, a canceled one an
    ///   OperationCanceledException),
    /// - ATTACH (DbDialect.CreateSchema): "already attached" is no error, the new schema is registered for the other connections,
    /// - a failed table rebuild (SAVEPOINT swdb_rebuild ...) rolled back to its savepoint.
    /// </summary>
    internal sealed class SqliteDbCommand : DbCommand
    {
        public SqliteDbCommand(SQLiteCommand inner, SqliteDbProvider provider)
        {
            // System.Data.SQLite retries a busy statement until ITS command timeout: 0 = no retry, PRAGMA busy_timeout (the lock wait) decides,
            // the Guard enforces CommandTimeout
            inner.CommandTimeout = 0;
            Inner = inner;
            Provider = provider;
        }

        internal readonly SQLiteCommand Inner;
        readonly SqliteDbProvider Provider;

        public override String CommandText
        {
            get => Inner.CommandText;
            set
            {
                Inner.CommandText = value;
                ResetRowid = value != null && value.Contains(SqliteDialect.InsertedFlag, StringComparison.Ordinal);
            }
        }

        /// <summary>
        /// A single row upsert with the inserted flag: last_insert_rowid is set to -1 first (an update leaves it, an insert sets the new row)
        /// </summary>
        bool ResetRowid;

        void Reset()
        {
            if (!ResetRowid)
                return;
            using var c = Inner.Connection.CreateCommand();
            c.CommandText = "INSERT OR REPLACE INTO temp.swdb_reset (rowid) VALUES (-1)";
            c.ExecuteNonQuery();
        }
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get => Inner.CommandType; set => Inner.CommandType = value; }
        public override bool DesignTimeVisible { get => false; set { } }
        public override UpdateRowSource UpdatedRowSource { get => Inner.UpdatedRowSource; set => Inner.UpdatedRowSource = value; }
        protected override DbConnection DbConnection { get => Inner.Connection; set => Inner.Connection = (SQLiteConnection)value; }
        protected override DbParameterCollection DbParameterCollection => Inner.Parameters;
        protected override DbTransaction DbTransaction { get => Inner.Transaction; set => Inner.Transaction = (SQLiteTransaction)value; }

        public override void Cancel() => Inner.Cancel();
        protected override DbParameter CreateDbParameter() => new SQLiteParameter();
        public override void Prepare() => Inner.Prepare();

        /// <summary>
        /// Interrupts the connection when ct is canceled or the timeout passes (the registration ends with the statement, or the reader)
        /// </summary>
        internal sealed class Guard : IDisposable
        {
            public Guard(SQLiteCommand cmd, int timeoutSeconds, CancellationToken ct)
            {
                Cmd = cmd;
                Ct = ct;
                if (ct.CanBeCanceled)
                    Reg = ct.Register(static s => ((Guard)s).Interrupt(false), this);
                if (timeoutSeconds > 0)
                    Timer = new Timer(static s => ((Guard)s).Interrupt(true), this, timeoutSeconds * 1000L, Timeout.Infinite);
            }

            readonly SQLiteCommand Cmd;
            readonly CancellationToken Ct;
            readonly CancellationTokenRegistration Reg;
            readonly Timer Timer;
            volatile bool Done;
            public volatile bool TimedOut;

            void Interrupt(bool timeout)
            {
                if (Done)
                    return;
                TimedOut |= timeout;
                try
                {
                    Cmd.Cancel();
                }
                catch (Exception)
                {
                    // the statement ended meanwhile
                }
            }

            /// <summary>
            /// An interrupt caused by the guard as the exception the core expects (else the exception itself)
            /// </summary>
            public Exception Map(Exception ex)
            {
                if (ex is SQLiteException se && (se.ResultCode == SQLiteErrorCode.Interrupt || se.ErrorCode == (int)SQLiteErrorCode.Interrupt))
                {
                    if (Ct.IsCancellationRequested)
                        return new OperationCanceledException("The SQLite statement was canceled", ex, Ct);
                    if (TimedOut)
                        return new TimeoutException("The SQLite statement exceeded its command timeout", ex);
                }
                return ex;
            }

            public void Dispose()
            {
                Done = true;
                Reg.Dispose();
                Timer?.Dispose();
            }
        }

        bool IsAttach => Inner.CommandText.StartsWith("ATTACH DATABASE ", StringComparison.Ordinal);
        bool IsRebuild => Inner.CommandText.StartsWith(SqliteDialect.RebuildStart, StringComparison.Ordinal);

        Exception Failed(Exception ex, Guard g)
        {
            // a statement that failed in its first step stays busy: reset, or the next execution of this cached command fails to bind
            try
            {
                Inner.Reset();
            }
            catch (Exception)
            {
                // (the connection is gone)
            }
            var mapped = g.Map(ex);
            if (IsRebuild)
                Provider.UndoRebuild(Inner.Connection);
            return mapped;
        }

        public override int ExecuteNonQuery() => NonQuery(CancellationToken.None);

        int NonQuery(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // a ROLLBACK after SQLite ended the transaction itself (a BEGIN IMMEDIATE that timed out, an error that rolls back): nothing to do
            if (Inner.Connection?.AutoCommit == true && String.Equals(Inner.CommandText, "ROLLBACK", StringComparison.OrdinalIgnoreCase))
                return 0;
            using var g = new Guard(Inner, CommandTimeout, ct);
            try
            {
                Reset();
                var n = Inner.ExecuteNonQuery();
                if (IsAttach)
                    Provider.Attached(Inner.Connection, Inner.CommandText);
                return n;
            }
            catch (SQLiteException ex) when (IsAttach && ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            catch (Exception ex)
            {
                var m = Failed(ex, g);
                if (m == ex)
                    throw;
                throw m;
            }
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken ct)
        {
            try
            {
                return Task.FromResult(NonQuery(ct));
            }
            catch (Exception ex)
            {
                return Task.FromException<int>(ex);
            }
        }

        public override Object ExecuteScalar() => Scalar(CancellationToken.None);

        Object Scalar(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var r = Reader(CommandBehavior.Default, ct);
            if (!r.Read() || r.FieldCount == 0)
                return null;
            return r.GetValue(0);
        }

        public override Task<Object> ExecuteScalarAsync(CancellationToken ct)
        {
            try
            {
                return Task.FromResult(Scalar(ct));
            }
            catch (Exception ex)
            {
                return Task.FromException<Object>(ex);
            }
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => Reader(behavior, CancellationToken.None);

        SqliteDbReader Reader(CommandBehavior behavior, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var g = new Guard(Inner, CommandTimeout, ct);
            try
            {
                Reset();
                return new SqliteDbReader(Inner.ExecuteReader(behavior), g);
            }
            catch (Exception ex)
            {
                g.Dispose();
                var m = Failed(ex, g);
                if (m == ex)
                    throw;
                throw m;
            }
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct)
        {
            try
            {
                return Task.FromResult<DbDataReader>(Reader(behavior, ct));
            }
            catch (Exception ex)
            {
                return Task.FromException<DbDataReader>(ex);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Inner.Dispose();
            base.Dispose(disposing);
        }

#if DEBUG
        /// <summary>
        /// Debug only: the text
        /// </summary>
        public override String ToString() => Inner.CommandText;
#endif//DEBUG
    }

    /// <summary>
    /// Reads by storage class (INTEGER / REAL / TEXT / BLOB): every typed getter converts what is stored (an INTEGER as int, uint, ulong ..., a
    /// REAL as double / float / decimal, a TEXT as decimal / DateOnly / Guid, a BLOB of 16 bytes as a big endian Guid); a value out of the
    /// target's range throws OverflowException, a value that is no such value InvalidCastException. GetValue returns the stored value (long,
    /// double, String, byte[]), never a conversion by the declared type.
    /// </summary>
    internal sealed class SqliteDbReader : DbDataReader
    {
        public SqliteDbReader(SQLiteDataReader inner, SqliteDbCommand.Guard guard)
        {
            R = inner;
            G = guard;
        }

        readonly SQLiteDataReader R;
        readonly SqliteDbCommand.Guard G;

        TypeAffinity Storage(int i) => R.GetFieldAffinity(i);

        public override int Depth => R.Depth;
        public override int FieldCount => R.FieldCount;
        public override bool HasRows => R.HasRows;
        public override bool IsClosed => R.IsClosed;
        public override int RecordsAffected => R.RecordsAffected;
        public override Object this[int ordinal] => GetValue(ordinal);
        public override Object this[String name] => GetValue(GetOrdinal(name));
        public override String GetName(int ordinal) => R.GetName(ordinal);
        public override int GetOrdinal(String name) => R.GetOrdinal(name);
        public override String GetDataTypeName(int ordinal) => R.GetDataTypeName(ordinal);
        public override IEnumerator GetEnumerator() => new DbEnumerator(this);

        /// <summary>
        /// The type the layer reads a column as, stable for the whole result (the compiled row readers are built from it once): by the DECLARED
        /// type of a table column (INTEGER affinity -> long, DECIMAL -> decimal, FLOAT / DOUBLE -> double, text -> String, BLOB / BINARY -> byte[],
        /// GUID -> Guid, DATE -> DateOnly), Object for an expression (the typed getter of the member type converts what is stored)
        /// </summary>
        public override Type GetFieldType(int ordinal)
        {
            var t = Types ??= new Type[R.FieldCount];
            return t[ordinal] ??= Declared(ordinal);
        }

        Type[] Types;

        Type Declared(int ordinal)
        {
            String d;
            try
            {
                d = R.GetDataTypeName(ordinal);
            }
            catch (Exception)
            {
                return typeof(Object);
            }
            d = (d ?? "").Trim().ToUpperInvariant();
            switch (d)
            {
                case "":
                case "REAL":
                case "NULL":
                case "NUMERIC":
                    return typeof(Object);
                case "GUID":
                case "UUID":
                    return typeof(Guid);
                case "DATE":
                    return typeof(DateOnly);
            }
            if (d.StartsWith("DECIMAL", StringComparison.Ordinal))
                return typeof(decimal);
            if (d.Contains("INT", StringComparison.Ordinal) || d == "BOOLEAN" || d == "BOOL")
                return typeof(long);
            if (d.Contains("CHAR", StringComparison.Ordinal) || d.Contains("CLOB", StringComparison.Ordinal) || d.Contains("TEXT", StringComparison.Ordinal))
                return typeof(String);
            if (d.Contains("BLOB", StringComparison.Ordinal) || d.Contains("BINARY", StringComparison.Ordinal))
                return typeof(byte[]);
            if (d.Contains("FLOA", StringComparison.Ordinal) || d.Contains("DOUB", StringComparison.Ordinal))
                return typeof(double);
            return typeof(Object);
        }

        Exception Mapped(Exception ex) => G.Map(ex);

        public override bool Read()
        {
            try
            {
                return R.Read();
            }
            catch (Exception ex)
            {
                var m = Mapped(ex);
                if (m == ex)
                    throw;
                throw m;
            }
        }

        public override Task<bool> ReadAsync(CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return Read() ? TrueTask : FalseTask;
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }

        static readonly Task<bool> TrueTask = Task.FromResult(true);
        static readonly Task<bool> FalseTask = Task.FromResult(false);

        public override bool NextResult()
        {
            try
            {
                Types = null;
                return R.NextResult();
            }
            catch (Exception ex)
            {
                var m = Mapped(ex);
                if (m == ex)
                    throw;
                throw m;
            }
        }

        public override Task<bool> NextResultAsync(CancellationToken ct)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return NextResult() ? TrueTask : FalseTask;
            }
            catch (Exception ex)
            {
                return Task.FromException<bool>(ex);
            }
        }

        public override bool IsDBNull(int ordinal) => Storage(ordinal) == TypeAffinity.Null;

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken ct) => IsDBNull(ordinal) ? TrueTask : FalseTask;

        static Exception Cast(String what, TypeAffinity a) => new InvalidCastException(String.Concat("A stored SQLite ", a.ToString(), " value can't be read as ", what));

        public override long GetInt64(int ordinal)
        {
            var a = Storage(ordinal);
            switch (a)
            {
                case TypeAffinity.Int64:
                    return R.GetInt64(ordinal);
                case TypeAffinity.Double:
                    {
                        var d = R.GetDouble(ordinal);
                        if (d != Math.Floor(d) || d < -9.2233720368547758E18 || d >= 9.2233720368547758E18)
                            throw Cast("an integer (it has a fraction or is out of range)", a);
                        return (long)d;
                    }
                case TypeAffinity.Text:
                    {
                        // an integer text, or a date time text in a ticks column (an adopted table that stores ISO dates)
                        var s = R.GetString(ordinal);
                        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                            return l;
                        if (s.Length >= 10 && s[4] == '-' && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                            return dt.Ticks;
                        throw Cast("an integer (the text is no number)", a);
                    }
            }
            throw Cast("an integer", a);
        }

        public override int GetInt32(int ordinal) => checked((int)GetInt64(ordinal));
        public override short GetInt16(int ordinal) => checked((short)GetInt64(ordinal));
        public override byte GetByte(int ordinal) => checked((byte)GetInt64(ordinal));
        public override bool GetBoolean(int ordinal) => GetInt64(ordinal) != 0;
        public override char GetChar(int ordinal)
        {
            if (Storage(ordinal) == TypeAffinity.Text)
            {
                var s = R.GetString(ordinal);
                if (s.Length == 1)
                    return s[0];
                throw new InvalidCastException(String.Concat("A text of ", s.Length.ToString(CultureInfo.InvariantCulture), " characters is no char"));
            }
            return checked((char)GetInt64(ordinal));
        }

        public override double GetDouble(int ordinal)
        {
            var a = Storage(ordinal);
            switch (a)
            {
                case TypeAffinity.Double:
                    return R.GetDouble(ordinal);
                case TypeAffinity.Int64:
                    return R.GetInt64(ordinal);
                case TypeAffinity.Text:
                    return double.Parse(R.GetString(ordinal), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            throw Cast("a double", a);
        }

        public override float GetFloat(int ordinal) => (float)GetDouble(ordinal);

        /// <summary>
        /// A REAL as decimal (15 significant digits: what was stored, see SqliteValues.Decimal), an INTEGER exactly, a TEXT ([DbRoundtrip]) exactly
        /// </summary>
        public override decimal GetDecimal(int ordinal)
        {
            var a = Storage(ordinal);
            switch (a)
            {
                case TypeAffinity.Int64:
                    return R.GetInt64(ordinal);
                case TypeAffinity.Double:
                    return SqliteValues.FromDouble(R.GetDouble(ordinal));
                case TypeAffinity.Text:
                    return decimal.Parse(R.GetString(ordinal), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            throw Cast("a decimal", a);
        }

        public override String GetString(int ordinal)
        {
            var a = Storage(ordinal);
            switch (a)
            {
                case TypeAffinity.Text:
                    return R.GetString(ordinal);
                case TypeAffinity.Int64:
                    return R.GetInt64(ordinal).ToString(CultureInfo.InvariantCulture);
                case TypeAffinity.Double:
                    return R.GetDouble(ordinal).ToString("R", CultureInfo.InvariantCulture);
            }
            throw Cast("a String", a);
        }

        byte[] Blob(int ordinal)
        {
            var n = R.GetBytes(ordinal, 0, null, 0, 0);
            var b = new byte[n];
            if (n > 0)
                R.GetBytes(ordinal, 0, b, 0, (int)n);
            return b;
        }

        public override Guid GetGuid(int ordinal)
        {
            var a = Storage(ordinal);
            if (a == TypeAffinity.Blob)
            {
                var b = Blob(ordinal);
                if (b.Length != 16)
                    throw new InvalidCastException(String.Concat("A BLOB of ", b.Length.ToString(CultureInfo.InvariantCulture), " bytes is no Guid (16 are needed)"));
                return new Guid(b, true);
            }
            if (a == TypeAffinity.Text)
                return Guid.Parse(R.GetString(ordinal));
            throw Cast("a Guid", a);
        }

        /// <summary>
        /// An INTEGER as ticks (UTC), a TEXT parsed (ISO 8601, UTC unless it has an offset)
        /// </summary>
        public override DateTime GetDateTime(int ordinal)
        {
            var a = Storage(ordinal);
            if (a == TypeAffinity.Int64)
                return new DateTime(R.GetInt64(ordinal), DateTimeKind.Utc);
            if (a == TypeAffinity.Text)
                return DateTime.Parse(R.GetString(ordinal), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
            throw Cast("a DateTime", a);
        }

        public override long GetBytes(int ordinal, long dataOffset, byte[] buffer, int bufferOffset, int length) => R.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override long GetChars(int ordinal, long dataOffset, char[] buffer, int bufferOffset, int length)
        {
            var s = GetString(ordinal);
            if (buffer == null)
                return s.Length;
            var n = (int)Math.Max(0, Math.Min(length, s.Length - dataOffset));
            s.CopyTo((int)dataOffset, buffer, bufferOffset, n);
            return n;
        }

        public override Object GetValue(int ordinal) => Storage(ordinal) switch
        {
            TypeAffinity.Int64 => R.GetInt64(ordinal),
            TypeAffinity.Double => R.GetDouble(ordinal),
            TypeAffinity.Text => R.GetString(ordinal),
            TypeAffinity.Blob => Blob(ordinal),
            _ => DBNull.Value,
        };

        public override int GetValues(Object[] values)
        {
            var n = Math.Min(values.Length, FieldCount);
            for (var i = 0; i < n; ++i)
                values[i] = GetValue(i);
            return n;
        }

        /// <summary>
        /// Every type the layer reads (a nullable T reads NULL as null)
        /// </summary>
        public override T GetFieldValue<T>(int ordinal)
        {
            if (typeof(T) == typeof(long))
                return (T)(Object)GetInt64(ordinal);
            if (typeof(T) == typeof(int))
                return (T)(Object)GetInt32(ordinal);
            if (typeof(T) == typeof(String))
                return (T)(Object)GetString(ordinal);
            if (typeof(T) == typeof(double))
                return (T)(Object)GetDouble(ordinal);
            if (typeof(T) == typeof(bool))
                return (T)(Object)GetBoolean(ordinal);
            if (typeof(T) == typeof(byte[]))
                return (T)(Object)Blob(ordinal);
            if (typeof(T) == typeof(decimal))
                return (T)(Object)GetDecimal(ordinal);
            if (typeof(T) == typeof(Guid))
                return (T)(Object)GetGuid(ordinal);
            if (typeof(T) == typeof(short))
                return (T)(Object)GetInt16(ordinal);
            if (typeof(T) == typeof(byte))
                return (T)(Object)GetByte(ordinal);
            if (typeof(T) == typeof(sbyte))
                return (T)(Object)checked((sbyte)GetInt64(ordinal));
            if (typeof(T) == typeof(ushort))
                return (T)(Object)checked((ushort)GetInt64(ordinal));
            if (typeof(T) == typeof(uint))
                return (T)(Object)checked((uint)GetInt64(ordinal));
            if (typeof(T) == typeof(ulong))
                return (T)(Object)checked((ulong)GetInt64(ordinal));
            if (typeof(T) == typeof(float))
                return (T)(Object)GetFloat(ordinal);
            if (typeof(T) == typeof(char))
                return (T)(Object)GetChar(ordinal);
            if (typeof(T) == typeof(DateOnly))
                return (T)(Object)DateOnly.ParseExact(GetString(ordinal), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (typeof(T) == typeof(DateTime))
                return (T)(Object)GetDateTime(ordinal);
            if (typeof(T) == typeof(TimeOnly))
                return (T)(Object)new TimeOnly(GetInt64(ordinal));
            if (typeof(T) == typeof(TimeSpan))
                return (T)(Object)new TimeSpan(GetInt64(ordinal));
            if (typeof(T) == typeof(DateTimeOffset))
                return (T)(Object)new DateTimeOffset(GetInt64(ordinal), TimeSpan.Zero);
            if (typeof(T) == typeof(Object))
                return (T)GetValue(ordinal);
            var u = System.Nullable.GetUnderlyingType(typeof(T));
            if (u != null)
            {
                if (IsDBNull(ordinal))
                    return default;
                return (T)NullableValue(u, ordinal);
            }
            if (typeof(T).IsEnum)
                return (T)Enum.ToObject(typeof(T), GetInt64(ordinal));
            return (T)GetValue(ordinal);
        }

        Object NullableValue(Type u, int ordinal)
        {
            var m = typeof(SqliteDbReader).GetMethod(nameof(GetFieldValue))!.MakeGenericMethod(u);
            return m.Invoke(this, [ordinal]);
        }

        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken ct)
        {
            try
            {
                return Task.FromResult(GetFieldValue<T>(ordinal));
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        public override void Close()
        {
            R.Close();
            G.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                R.Dispose();
                G.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
    }
}
