using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A forward only typed cursor over a result: every row is read into the same row instance.
    /// The building block of StreamAsync / ForEachAsync / SelectIntoAsync, exposed for the tightest loops.
    ///
    /// - Class rows: one instance for the whole result (yours if passed to CursorAsync, else one created on the first row).
    /// - Struct rows: the row lives in the cursor, accessed by ref (no copies), ex: ref readonly var r = ref c.Row;
    /// - Members not in the result (views / Columns(...)) keep their values, every row of one cursor has the same shape so that's safe.
    /// - Holds the connection until disposed or fully read.
    /// </summary>
    /// <remarks>
    /// Lifetime: obtained from <c>DbSession.CursorAsync</c>, valid until disposed (<c>await using</c>) or until its session is returned to the pool
    /// (using it afterwards throws <see cref="DbUsageException"/>, <see cref="DbUsageRule.Disposed"/>). While a cursor is open the session is busy:
    /// any other statement on the SAME session throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.ConcurrentUse"/>) immediately, so
    /// reading and writing at once needs two sessions (the cursor on one, the writes on the other).
    /// Thread safety: none, one reader loop. Rows are ONE reused instance (class rows) or live in the cursor (struct rows): copy what you keep.
    /// Relation: <c>StreamAsync</c> (a new instance per row), <c>ForEachAsync</c> (a callback per row) and <see cref="DbRowBuffer{T}"/> (a list of
    /// reused rows) are the same reading machinery with a different surface.
    /// </remarks>
    public sealed class DbCursor<T> : IAsyncDisposable
    {
        internal DbCursor(DbSession s, DbSession.DbResult res, DbRowReader<T> reader, T into, DbParamValues values)
        {
            S = s;
            Res = res;
            Reader = reader;
            TheRow = into;
            Values = values;
            Generation = s.Generation;
        }

        readonly DbSession S;
        readonly DbSession.DbResult Res;
        readonly DbRowReader<T> Reader;
        readonly int Generation;
        DbParamValues Values;
        T TheRow;
        long TheCount;
        bool Disposed;

        DbDataReader R
        {
            get
            {
                if (Disposed || S.Generation != Generation)
                    throw new DbUsageException("The cursor was disposed (or its session went back to the pool)", DbUsageRule.Disposed);
                return Res.Reader;
            }
        }

        /// <summary>
        /// Advance to the next row and read it into <see cref="Row"/>. False at the end (Row then keeps the last row).
        /// Completes synchronously while rows are buffered in the connection's read buffer (most rows of a big result), hence ValueTask.
        /// </summary>
        public async ValueTask<bool> ReadAsync(CancellationToken ct = default)
        {
            var r = R;
            try
            {
                if (!await r.ReadAsync(ct))
                    return false;
                Reader.Read(r, ref TheRow);
                ++TheCount;
                ++Res.Rows;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DbException)
            {
                throw Res.Fail(ex);
            }
        }

        // ForEachAsync loops inline (the reader's ReadAsync awaited in the ForEachAsync frame itself: no async call per row, and one async frame
        // less to suspend when the connection's read buffer runs empty). The same checks and failure wrapping as ReadAsync.

        /// <summary>
        /// The provider reader of the loop (checks the cursor is alive)
        /// </summary>
        internal DbDataReader LoopReader => R;

        /// <summary>
        /// A read failure of the loop, wrapped like ReadAsync wraps it (null: rethrow as is)
        /// </summary>
        internal Exception LoopFail(Exception ex) => ex is not OperationCanceledException && ex is not DbException ? Res.Fail(ex) : null;

        /// <summary>
        /// Materialize the row the loop's reader is on
        /// </summary>
        internal void LoopRow(DbDataReader r)
        {
            try
            {
                Reader.Read(r, ref TheRow);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not DbException)
            {
                throw Res.Fail(ex);
            }
            ++TheCount;
            ++Res.Rows;
        }

        /// <summary>
        /// After the loop's action: the cursor (and its session) must still be alive
        /// </summary>
        internal void LoopCheck()
        {
            if (Disposed || S.Generation != Generation)
                throw new DbUsageException("The cursor was disposed (or its session went back to the pool)", DbUsageRule.Disposed);
        }

        /// <summary>
        /// The current row (by ref: no copy for structs, and a struct row can be modified in place before passing it on).
        /// </summary>
        public ref T Row => ref TheRow;

        /// <summary>
        /// Forget the current class row instance: the next row is read into a new one (StreamAsync hands every row out)
        /// </summary>
        internal void ResetRow() => TheRow = default;

        /// <summary>
        /// Number of rows read so far
        /// </summary>
        public long Count => TheCount;

        /// <summary>
        /// Read a column of the current row that isn't mapped to T (computed columns, extra raw columns), no boxing.
        /// </summary>
        public TValue Get<TValue>(int ordinal) => DbPositional<TValue>.Scalar(R, ordinal);

        /// <summary>
        /// Close the cursor: unread rows are discarded (the connection is drained or closed, never left with a half read result) and the
        /// session is usable again. Safe to call more than once.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Disposed)
                return;
            Disposed = true;
            try
            {
                await Res.CloseAsync();
            }
            finally
            {
                var v = Values;
                Values = null;
                if (v != null)
                    DbParamValues.Return(v);
                if (S.Generation == Generation)
                    S.Exit();
            }
        }

#if DEBUG
        /// <summary>
        /// Debug only: row type, statement and rows read
        /// </summary>
        public override String ToString() => String.Concat("Cursor of ", typeof(T).Name, " on ", Res.Statement?.Id, ": ", TheCount.ToString(), " rows", Disposed ? " (disposed)" : "");
#endif//DEBUG
    }


    /// <summary>
    /// A reusable result buffer: rows are kept between queries and overwritten, so repeated reads of similar size allocate nothing.
    /// <code>
    /// var buf = new DbRowBuffer&lt;DbChatMessage&gt;();          // a field, reused for every poll
    /// var n = await s.SelectIntoAsync(room, buf, x => x.Where(y => y.Id > lastId).Limit(100));
    /// for (int i = 0; i &lt; n; ++i)
    ///     Send(buf[i]);
    /// </code>
    /// Not thread safe, a buffer belongs to one loop. For struct rows the storage is one T[] (rows by ref).
    /// </summary>
    /// <remarks>
    /// Lifetime: a long lived field next to the code that polls; it is not tied to a session (pass it to <c>SelectIntoAsync</c> of any session).
    /// Rows of the previous result are overwritten by the next query, so copy what you keep. Spans and memories taken from it are valid until then.
    /// </remarks>
    public sealed class DbRowBuffer<T>
    {
        T[] Rows;
        int Used;
        readonly int MaxRetained;

        /// <param name="capacity">Initial capacity</param>
        /// <param name="maxRetained">Rows kept after a query (instances beyond this are released so one huge result doesn't pin memory forever)</param>
        public DbRowBuffer(int capacity = 16, int maxRetained = 4096)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(capacity);
            ArgumentOutOfRangeException.ThrowIfNegative(maxRetained);
            Rows = new T[Math.Max(1, capacity)];
            MaxRetained = maxRetained;
        }

        /// <summary>
        /// Rows from the last query
        /// </summary>
        public long Count => Used;

        /// <summary>
        /// The row at <paramref name="index"/> (0 .. Count - 1) by ref. Throws ArgumentOutOfRangeException for an index outside the last result.
        /// </summary>
        public ref T this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Used)
                    throw new ArgumentOutOfRangeException(nameof(index), index, "Outside the rows of the last query");
                return ref Rows[index];
            }
        }

        /// <summary>
        /// Rows from the last query as a span (valid until the next query into this buffer or <see cref="Clear"/>).
        /// </summary>
        public ReadOnlySpan<T> AsSpan() => Rows.AsSpan(0, Used);

        /// <summary>
        /// Rows from the last query as a memory (ex: pass straight to InsertAsync / UpsertAsync of another table)
        /// </summary>
        public ReadOnlyMemory<T> AsMemory() => Rows.AsMemory(0, Used);

        /// <summary>
        /// Forget the rows (instances are kept for reuse)
        /// </summary>
        public void Clear() => Used = 0;

        internal void Begin() => Used = 0;

        /// <summary>
        /// The slot of the next row (a kept instance is reused)
        /// </summary>
        internal ref T Next()
        {
            if (Used == Rows.Length)
                Array.Resize(ref Rows, Rows.Length * 2);
            return ref Rows[Used++];
        }

        internal void End()
        {
            if (Rows.Length > MaxRetained && Used < MaxRetained)
            {
                var n = new T[Math.Max(Used, Math.Max(1, MaxRetained))];
                Array.Copy(Rows, n, Used);
                Rows = n;
            }
        }

#if DEBUG
        /// <summary>
        /// Debug only: rows and capacity
        /// </summary>
        public override String ToString() => String.Concat("Row buffer of ", typeof(T).Name, ": ", Used.ToString(), " rows, capacity ", Rows.Length.ToString());
#endif//DEBUG
    }
}
