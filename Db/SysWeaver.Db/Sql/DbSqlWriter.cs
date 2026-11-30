using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SysWeaver.Db
{
    /// <summary>
    /// The low level SQL text builder used by the core and the dialects.
    /// - ref struct over a pooled text buffer (the chars are rented from ArrayPool and grow by renting, the buffer object itself is pooled),
    ///   returned on Dispose. Copies of a writer (a writer passed by value) share the same buffer, so text written through a copy is seen by
    ///   the original; only one of them must be disposed.
    /// - Statement building is synchronous (always done before the first await), so a ref struct is fine.
    /// - Identifiers are always quoted through the dialect, never by the caller.
    /// - Parameters are written as placeholders by the dialect (MySql "@p0", PostgreSql "$1" - positional is the native Npgsql
    ///   format and avoids Npgsql's SQL rewriting): DbDialect.Parameter(ref w, index) is the ONE way to write a placeholder. The writer does
    ///   not allocate parameter indices: the expression translator (DbShapeBuilder) is the only allocator, one counter per statement.
    ///
    /// The result string is only materialized when a statement is new to the cache.
    /// </summary>
    public ref struct DbSqlWriter
    {
        DbSqlBuffer Buffer;
        readonly DbDialect Dialect;

        /// <summary>
        /// Start a writer for a dialect with a rented buffer (dispose it to return the buffer)
        /// </summary>
        public DbSqlWriter(DbDialect dialect, int initialCapacity = 512)
        {
            Dialect = dialect;
            Buffer = DbSqlBuffer.Rent(initialCapacity);
        }

        /// <summary>
        /// The dialect this writer renders for
        /// </summary>
        internal readonly DbDialect Owner => Dialect;

        /// <summary>
        /// Number of chars written so far
        /// </summary>
        internal readonly int Length => Buffer.Length;

        /// <summary>
        /// Number of StatementEnd calls so far (statement boundaries of a multi statement script)
        /// </summary>
        internal readonly int StatementCount => Buffer.Ends?.Count ?? 0;

        /// <summary>
        /// End of one statement in a multi statement script (DDL, partition maintenance). The core splits on it and sends each statement in its
        /// own batch where the server requires that (SQL Server: CREATE SCHEMA / VIEW / PROCEDURE; DbDialect.DdlNeedsSeparateBatches).
        /// Written as ";" and a line break, the boundary is recorded (see <see cref="ToStatements"/>). Calling it on an empty statement does nothing.
        /// </summary>
        public void StatementEnd()
        {
            var b = Buffer;
            var ends = b.Ends ??= new List<int>(4);
            var start = ends.Count == 0 ? 0 : ends[ends.Count - 1];
            if (b.Length <= start)
                return;
            ends.Add(b.Length);
            Append(";\n");
            ends[ends.Count - 1] = b.Length;
            b.EndMarks++;
        }

        /// <summary>
        /// Append raw SQL text (keywords and punctuation from the core / dialect, never values or identifiers)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(String text)
        {
            if (text != null)
                Append(text.AsSpan());
        }

        /// <summary>
        /// Append raw SQL text from a span
        /// </summary>
        public void Append(scoped ReadOnlySpan<char> text)
        {
            var b = Buffer;
            var l = b.Length;
            var n = l + text.Length;
            if (n > b.Chars.Length)
                b.Grow(n);
            text.CopyTo(b.Chars.AsSpan(l));
            b.Length = n;
        }

        /// <summary>
        /// Append one character
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Append(char c)
        {
            var b = Buffer;
            var l = b.Length;
            if (l >= b.Chars.Length)
                b.Grow(l + 1);
            b.Chars[l] = c;
            b.Length = l + 1;
        }

        /// <summary>
        /// Append an integer in invariant culture (shape constants and DDL numbers, never query values)
        /// </summary>
        public void Append(long value)
        {
            var b = Buffer;
            var l = b.Length;
            if (l + 20 > b.Chars.Length)
                b.Grow(l + 20);
            value.TryFormat(b.Chars.AsSpan(l), out var w, default, CultureInfo.InvariantCulture);
            b.Length = l + w;
        }

        /// <summary>
        /// Write a quoted identifier, ex: `Name` / "Name"
        /// </summary>
        public void Identifier(String name) => Dialect.QuoteIdentifier(ref this, name.AsSpan());

        /// <summary>
        /// Write a quoted, qualified table name
        /// </summary>
        public void Table(DbTableRef table)
        {
            var d = Dialect;
            var s = table.Schema;
            if (!table.Temporary && !String.IsNullOrEmpty(s))
            {
                d.QuoteIdentifier(ref this, s.AsSpan());
                Append('.');
            }
            d.QuoteIdentifier(ref this, table.Name.AsSpan());
        }

        /// <summary>
        /// Write a comma separated list of quoted column names of a column set, using a prefix (ex: "t.") if not null
        /// </summary>
        public void Columns(DbTypeMap map, in DbColumnSet columns, String prefix = null)
        {
            var ms = map.Members;
            var c = ms.Count;
            var first = true;
            var d = Dialect;
            for (var i = 0; i < c; ++i)
            {
                if (!columns.Contains(i))
                    continue;
                if (!first)
                    Append(", ");
                first = false;
                if (prefix != null)
                    Append(prefix);
                d.QuoteIdentifier(ref this, ms[i].Column.AsSpan());
            }
        }

        /// <summary>
        /// The text built so far
        /// </summary>
        public readonly ReadOnlySpan<char> Span => Buffer.Chars.AsSpan(0, Buffer.Length);

        /// <summary>
        /// Compare the built text with an existing string without allocating (used for statement cache lookups)
        /// </summary>
        public readonly bool TextEquals(String s) => Span.SequenceEqual(s);

        /// <summary>
        /// Materialize the built text (only done when a statement is new to the cache)
        /// </summary>
        public readonly String ToText() => new String(Span);

        /// <summary>
        /// The text split at every <see cref="StatementEnd"/> (without the separators, empty statements dropped), for DDL scripts
        /// </summary>
        internal readonly String[] ToStatements()
        {
            var b = Buffer;
            var ends = b.Ends;
            var span = Span;
            if (ends == null || ends.Count == 0)
            {
                var t = span.Trim();
                return t.Length == 0 ? Array.Empty<String>() : [new String(t)];
            }
            var res = new List<String>(ends.Count + 1);
            var start = 0;
            foreach (var e in ends)
            {
                var part = span.Slice(start, e - start).Trim().TrimEnd(';').Trim();
                if (part.Length > 0)
                    res.Add(new String(part));
                start = e;
            }
            var last = span.Slice(start).Trim().TrimEnd(';').Trim();
            if (last.Length > 0)
                res.Add(new String(last));
            return res.ToArray();
        }

        /// <summary>
        /// Remove the text after a position (undo a speculative write)
        /// </summary>
        internal readonly void Truncate(int length)
        {
            if (length < Buffer.Length)
                Buffer.Length = length;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the text built so far
        /// </summary>
        public override readonly String ToString() => ToText();
#endif//DEBUG

        /// <summary>
        /// Return the buffer to the pool (idempotent)
        /// </summary>
        public void Dispose()
        {
            var b = Buffer;
            if (b == null)
                return;
            Buffer = null;
            b.Return();
        }
    }

    /// <summary>
    /// The pooled text storage behind a <see cref="DbSqlWriter"/> (a class, so writer copies share it)
    /// </summary>
    internal sealed class DbSqlBuffer
    {
        /// <summary>
        /// A bounded pool that allocates nothing per return (full = the buffer is dropped)
        /// </summary>
        static readonly DbFreeList<DbSqlBuffer> Pool = new(256);

        /// <summary>
        /// Buffers above this size give their chars back to the ArrayPool when returned (big DDL scripts / bulk statements)
        /// </summary>
        const int KeepChars = 16384;

        public char[] Chars = Array.Empty<char>();
        public int Length;
        public List<int> Ends;
        public int EndMarks;
        int InUse;

        public static DbSqlBuffer Rent(int initialCapacity)
        {
            var b = Pool.Rent() ?? new DbSqlBuffer();
            b.InUse = 1;
            b.Length = 0;
            b.EndMarks = 0;
            b.Ends?.Clear();
            if (b.Chars.Length < initialCapacity)
            {
                if (b.Chars.Length > 0)
                    ArrayPool<char>.Shared.Return(b.Chars);
                b.Chars = ArrayPool<char>.Shared.Rent(Math.Max(initialCapacity, 256));
            }
            return b;
        }

        public void Grow(int needed)
        {
            var o = Chars;
            var n = ArrayPool<char>.Shared.Rent(Math.Max(needed, o.Length * 2));
            o.AsSpan(0, Length).CopyTo(n);
            Chars = n;
            if (o.Length > 0)
                ArrayPool<char>.Shared.Return(o);
        }

        public void Return()
        {
            if (Interlocked.Exchange(ref InUse, 0) == 0)
                return;
            if (Chars.Length > KeepChars)
            {
                ArrayPool<char>.Shared.Return(Chars);
                Chars = Array.Empty<char>();
            }
            Length = 0;
            Ends?.Clear();
            if (!Pool.Return(this) && Chars.Length > 0)
            {
                ArrayPool<char>.Shared.Return(Chars);
                Chars = Array.Empty<char>();
            }
        }
    }
}
