using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;

namespace SysWeaver.Db
{
    // DbTranslationException (thrown when an expression / order / column name can't be translated) lives in Diagnostics/DbExceptions.cs.

    /// <summary>
    /// THE statement cache key (the only one: typed statements, compiled queries and raw SQL use it):
    /// (dialect id, DbTableKey, adoption version of the DbTableRef, statement kind, shape hash of the model).
    /// - DialectId: per dialect instance (a Database's dialect changes when init replaces the default profile: old entries never match),
    /// - Table: the binding by VALUE (DbTableKey: row type, schema, name, partition selection, interned definition id: an id, never an
    ///   options hash, so two different option sets can never share SQL),
    /// - Version: the adoption version read from the per Database DbTableState of the DbTableRef (DbTable.Version); a mismatch rebuilds the
    ///   entry (-1 = rendered from the DECLARED types: such entries are never served to an execution of an adopted table),
    /// - Kind: DbStatementKind,
    /// - ShapeHash: op kinds + expression node shapes + members, the closure (display class) TYPE of every captured value (two call sites with
    ///   the same text have different closure types and the cached extractor is typed for one of them). Raw SQL: the literal parts + the hole
    ///   kinds + the IN bucket sizes (the shape text).
    /// NEVER values or timeouts (a timeout is applied to the command, not the text). Equality is verified structurally on a hash hit through
    /// Shape (the recorded token stream of the walk, or the raw shape text: no false sharing on hash collisions).
    ///
    /// Typed statements are found in two steps: the key finds the SHAPE (holes with their compiled extractors), the hole values of the call
    /// give the VARIANT (IN bucket per collection hole, null / not null per nullable comparison hole), the variant picks the statement text.
    /// </summary>
    internal readonly struct DbStatementKey : IEquatable<DbStatementKey>
    {
        public readonly int DialectId;
        public readonly DbTableKey Table;
        public readonly int Version;
        public readonly DbStatementKind Kind;
        public readonly UInt64 ShapeHash;
        /// <summary>
        /// The recorded shape (UInt64[] tokens of the walk / the raw shape text), compared structurally on a hash hit
        /// </summary>
        public readonly Object Shape;

        public DbStatementKey(int dialectId, in DbTableKey table, int version, DbStatementKind kind, UInt64 shapeHash, Object shape)
        {
            DialectId = dialectId;
            Table = table;
            Version = version;
            Kind = kind;
            ShapeHash = shapeHash;
            Shape = shape;
        }

        /// <summary>
        /// The full hash of the key (all parts)
        /// </summary>
        public static UInt64 Hash(int dialectId, in DbTableKey table, int version, DbStatementKind kind, UInt64 shapeHash)
        {
            var h = DbHash.Mix(shapeHash, (UInt64)(uint)dialectId | ((UInt64)(uint)version << 32));
            h = DbHash.Mix(h, (UInt64)(uint)table.GetHashCode() | ((UInt64)(byte)kind << 32));
            return h;
        }

        public bool Matches(int dialectId, in DbTableKey table, int version, DbStatementKind kind, UInt64 shapeHash, ReadOnlySpan<UInt64> tokens, ReadOnlySpan<char> text, bool isText)
        {
            if (DialectId != dialectId || Version != version || Kind != kind || ShapeHash != shapeHash || !Table.Equals(table))
                return false;
            return Shape switch
            {
                UInt64[] t => !isText && tokens.SequenceEqual(t),
                String s => isText && text.SequenceEqual(s),
                null => !isText && tokens.Length == 0,
                _ => false,
            };
        }

        public bool Equals(DbStatementKey other)
        {
            if (DialectId != other.DialectId || Version != other.Version || Kind != other.Kind || ShapeHash != other.ShapeHash || !Table.Equals(other.Table))
                return false;
            return Shape switch
            {
                UInt64[] t => other.Shape is UInt64[] o && t.AsSpan().SequenceEqual(o),
                String s => other.Shape is String o && String.Equals(s, o, StringComparison.Ordinal),
                _ => other.Shape == null,
            };
        }

        public override int GetHashCode() => (int)ShapeHash;
        public override bool Equals(Object obj) => obj is DbStatementKey k && Equals(k);

#if DEBUG
        /// <summary>
        /// Debug only: the key parts
        /// </summary>
        public override String ToString() => String.Concat("Key d", DialectId.ToString(), " ", Table.Schema, ".", Table.Name, " def#", Table.DefinitionId.ToString(), " sel", Table.PartitionSelection.ToString(), " v", Version.ToString(), " ", Kind.ToString(), " ", ShapeHash.ToString("X16"));
#endif//DEBUG
    }

    /// <summary>
    /// What a hole of a statement shape reads per call (the extractor), shared by every variant of the shape. Holes are numbered by the
    /// translator in DFS order (the ordinal); a call evaluates every hole once into a staging buffer (typed, at its ordinal), the variant
    /// of the call is computed from the staged values, and the statement of that variant binds the staged values to its parameter indices.
    /// </summary>
    internal abstract class DbHoleSource
    {
        /// <summary>
        /// The CLR type of the parameter value(s)
        /// </summary>
        public Type ValueType;

        /// <summary>
        /// The value changes the statement text (collection: the IN bucket, nullable comparison: IS NULL)
        /// </summary>
        public virtual bool Sensitive => false;

        /// <summary>
        /// Evaluate the hole for this call into staging at ordinal
        /// </summary>
        public abstract void Eval(DbEvalContext c, DbParamValues staging, int ordinal);

        /// <summary>
        /// The variant code of the staged value (only for Sensitive holes)
        /// </summary>
        public virtual UInt64 Variant(DbParamValues staging, int ordinal, DbDialect d) => 0;

        /// <summary>
        /// Write the staged value to the parameters of the statement (index = first parameter, bucket = number of parameters)
        /// </summary>
        public virtual void Bind(DbParamValues staging, int ordinal, DbParamValues values, int index, int bucket) => staging.CopySlot(ordinal, values, index);

#if DEBUG
        /// <summary>
        /// Debug only: the kind and type of the hole
        /// </summary>
        public override String ToString() => String.Concat(GetType().Name, "<", ValueType?.Name, ">", Sensitive ? " (variant)" : "");
#endif//DEBUG
    }

    /// <summary>
    /// The per call inputs of the hole extractors
    /// </summary>
    internal sealed class DbEvalContext
    {
        /// <summary>
        /// The constants of the call's expression trees in walk order (closure objects, literals)
        /// </summary>
        public Object[] Consts = Array.Empty<Object>();
        /// <summary>
        /// Values passed directly to the builder (Limit, Skip, Set values)
        /// </summary>
        public DbParamValues Direct;
        /// <summary>
        /// Raw SQL pieces of the call (builder Where($"..."))
        /// </summary>
        public List<DbRawSql> Raws;
    }

    /// <summary>
    /// The bound hole of one statement (variant): the source, its ordinal, the first parameter index (-1 = not a parameter in this variant,
    /// ex: a null value compared with IS NULL) and the number of parameters (the IN bucket)
    /// </summary>
    internal sealed class DbHole
    {
        public readonly DbHoleSource Source;
        public readonly int Ordinal;
        /// <summary>
        /// The parameter index this hole fills (the index the translator allocated; for a collection hole the first index of its bucket), -1 = none.
        /// Part of the cached statement: a cache hit binds by Index without running the translator again.
        /// </summary>
        public readonly int Index;
        /// <summary>
        /// The number of parameters (IN bucket: MySql power of two, PostgreSql 1 array, JSON 1), 1 for a value
        /// </summary>
        public readonly int Bucket;

        public DbHole(DbHoleSource source, int ordinal, int index, int bucket)
        {
            Source = source;
            Ordinal = ordinal;
            Index = index;
            Bucket = bucket;
        }

        /// <summary>
        /// Bind the staged value of the hole into the statement's parameters
        /// </summary>
        public void Bind(DbParamValues staging, DbParamValues values)
        {
            if (Index >= 0)
                Source.Bind(staging, Ordinal, values, Index, Bucket);
        }

#if DEBUG
        /// <summary>
        /// Debug only: ordinal, index, bucket and source
        /// </summary>
        public override String ToString() => String.Concat("#", Ordinal.ToString(), " -> ", Index < 0 ? "none" : "@" + Index.ToString(), Bucket != 1 ? " x" + Bucket.ToString() : "", " ", Source?.ToString());
#endif//DEBUG
    }

    /// <summary>
    /// A captured value / computed expression (compiled once per shape to Func&lt;Object[], T&gt; over the call's constants)
    /// </summary>
    internal sealed class DbExprHole<T> : DbHoleSource
    {
        readonly Func<Object[], T> Get;
        readonly bool NullSensitive;

        public DbExprHole(Func<Object[], T> get, bool nullSensitive)
        {
            Get = get;
            NullSensitive = nullSensitive;
            ValueType = typeof(T);
        }

        public override bool Sensitive => NullSensitive;

        public override void Eval(DbEvalContext c, DbParamValues staging, int ordinal) => staging.Set(ordinal, Get(c.Consts));

        public override UInt64 Variant(DbParamValues staging, int ordinal, DbDialect d) => staging.GetTyped<T>(ordinal) is null ? 1UL : 2UL;
    }

    /// <summary>
    /// A LIKE pattern from a captured string: StartsWith (mode 1), EndsWith (2), Contains (3): escaped and wrapped in %
    /// </summary>
    internal sealed class DbLikeHole : DbHoleSource
    {
        readonly Func<Object[], String> Get;
        readonly int Mode;
        readonly DbDialect Dialect;

        public DbLikeHole(Func<Object[], String> get, int mode, DbDialect dialect)
        {
            Get = get;
            Mode = mode;
            Dialect = dialect;
            ValueType = typeof(String);
        }

        public override void Eval(DbEvalContext c, DbParamValues staging, int ordinal)
        {
            var v = Get(c.Consts);
            if (v != null)
            {
                v = Dialect.EscapeLike(v);
                v = Mode switch
                {
                    1 => String.Concat(v, "%"),
                    2 => String.Concat("%", v),
                    _ => String.Concat("%", v, "%"),
                };
            }
            staging.Set(ordinal, v);
        }
    }

    /// <summary>
    /// A value passed directly to the builder (Limit, Skip, Set): already typed in the builder's direct buffer
    /// </summary>
    internal sealed class DbDirectHole : DbHoleSource
    {
        readonly int Slot;

        public DbDirectHole(int slot, Type type)
        {
            Slot = slot;
            ValueType = type;
        }

        public override void Eval(DbEvalContext c, DbParamValues staging, int ordinal) => c.Direct.CopySlot(Slot, staging, ordinal);
    }

    /// <summary>
    /// A raw SQL piece of the call: its values are copied to the statement at the piece's first parameter
    /// </summary>
    internal sealed class DbRawHole : DbHoleSource
    {
        readonly int Piece;

        public DbRawHole(int piece)
        {
            Piece = piece;
            ValueType = typeof(DbRawSql);
        }

        public override void Eval(DbEvalContext c, DbParamValues staging, int ordinal) => staging.Set(ordinal, c.Raws[Piece]);

        public override void Bind(DbParamValues staging, int ordinal, DbParamValues values, int index, int bucket) => staging.GetTyped<DbRawSql>(ordinal).Values.CopyTo(values, index);
    }

    /// <summary>
    /// How a collection is sent (from the dialect's profile)
    /// </summary>
    internal enum DbListMode : byte
    {
        /// <summary>
        /// Bucketed values, the last repeated (MySql)
        /// </summary>
        Bucket,
        /// <summary>
        /// One array parameter (PostgreSql)
        /// </summary>
        Array,
        /// <summary>
        /// One JSON array parameter (MySql above MaxInListItems)
        /// </summary>
        Json,
    }

    /// <summary>
    /// Collection helpers shared by typed IN lists and raw SQL collection holes
    /// </summary>
    internal static class DbLists
    {
        /// <summary>
        /// Variant code flag of the JSON form
        /// </summary>
        public const UInt64 JsonFlag = 1UL << 40;

        /// <summary>
        /// The variant code of a collection of count values: 0 = empty, else the bucket (JsonFlag for the JSON form)
        /// </summary>
        public static UInt64 Code(DbDialect d, int count)
        {
            if (count == 0)
                return 0;
            if (!d.Caps.ListParameters && d.Caps.MaxInListItems > 0 && count > d.Caps.MaxInListItems)
                return JsonFlag | 1;
            return (UInt64)(uint)d.InBucket(count);
        }

        public static DbListMode Mode(DbDialect d, UInt64 code) => (code & JsonFlag) != 0 ? DbListMode.Json : d.Caps.ListParameters ? DbListMode.Array : DbListMode.Bucket;

        /// <summary>
        /// The number of values of a collection without enumerating when possible
        /// </summary>
        public static int Count<TE>(IEnumerable<TE> e) => e switch
        {
            null => 0,
            ICollection<TE> c => c.Count,
            IReadOnlyCollection<TE> r => r.Count,
            ICollection o => o.Count,
            _ => -1,
        };

        /// <summary>
        /// The element type an array parameter is sent with: a byte[] / char[] parameter would be ONE binary / text value
        /// </summary>
        public static Type ArrayElement(Type t)
            => t == typeof(byte) ? typeof(short) : t == typeof(byte?) ? typeof(short?) : t == typeof(char) || t == typeof(char?) ? typeof(String) : t;

        /// <summary>
        /// Set ONE array parameter (see <see cref="ArrayElement"/>; the type tests are JIT constants)
        /// </summary>
        public static void SetArray<TE>(DbParamValues values, int index, TE[] a)
        {
            if (typeof(TE) == typeof(byte))
                values.Set(index, Array.ConvertAll((byte[])(Object)a, x => (short)x));
            else if (typeof(TE) == typeof(byte?))
                values.Set(index, Array.ConvertAll((byte?[])(Object)a, x => (short?)x));
            else if (typeof(TE) == typeof(char))
                values.Set(index, Array.ConvertAll((char[])(Object)a, x => x.ToString()));
            else if (typeof(TE) == typeof(char?))
                values.Set(index, Array.ConvertAll((char?[])(Object)a, x => x?.ToString()));
            else
                values.Set(index, a);
        }

        /// <summary>
        /// A collection as the text of a JSON array (duplicates stay: the list is only tested for membership). Integers are written straight into a
        /// pooled buffer: the text is the only allocation.
        /// </summary>
        static String JsonText<TE>(IEnumerable<TE> e)
        {
            // decimals as JSON strings: MySql parses a JSON number with more than ~15 digits as a DOUBLE (79228162514264337593543950335 and
            // 999999999999999.9999 change), a string converts to the DECIMAL column of JSON_TABLE / OPENJSON exactly
            if (typeof(TE) == typeof(decimal) || typeof(TE) == typeof(decimal?))
            {
                var texts = new List<String>();
                foreach (var v in e)
                    texts.Add(v is null ? null : ((decimal)(Object)v).ToString(System.Globalization.CultureInfo.InvariantCulture));
                return System.Text.Json.JsonSerializer.Serialize(texts);
            }
            if (typeof(TE) != typeof(long) && typeof(TE) != typeof(int) && typeof(TE) != typeof(uint) && typeof(TE) != typeof(ulong) && typeof(TE) != typeof(short) && typeof(TE) != typeof(ushort))
                return e is TE[] arr ? System.Text.Json.JsonSerializer.Serialize(arr) : e is List<TE> list ? System.Text.Json.JsonSerializer.Serialize(list) : System.Text.Json.JsonSerializer.Serialize(e);
            TE[] copy = null;
            ReadOnlySpan<TE> s = e is TE[] a ? a : e is List<TE> l ? System.Runtime.InteropServices.CollectionsMarshal.AsSpan(l) : copy = new List<TE>(e).ToArray();
            // at most 20 digits / sign and a comma per value
            var b = System.Buffers.ArrayPool<char>.Shared.Rent(s.Length * 21 + 2);
            try
            {
                var n = 1;
                b[0] = '[';
                for (var i = 0; i < s.Length; ++i)
                {
                    if (i > 0)
                        b[n++] = ',';
                    var v = s[i];
                    int w;
                    if (typeof(TE) == typeof(ulong))
                        System.Runtime.CompilerServices.Unsafe.As<TE, ulong>(ref v).TryFormat(b.AsSpan(n), out w, default, System.Globalization.CultureInfo.InvariantCulture);
                    else
                    {
                        var x = typeof(TE) == typeof(long) ? System.Runtime.CompilerServices.Unsafe.As<TE, long>(ref v)
                            : typeof(TE) == typeof(int) ? System.Runtime.CompilerServices.Unsafe.As<TE, int>(ref v)
                            : typeof(TE) == typeof(uint) ? System.Runtime.CompilerServices.Unsafe.As<TE, uint>(ref v)
                            : typeof(TE) == typeof(short) ? System.Runtime.CompilerServices.Unsafe.As<TE, short>(ref v)
                            : System.Runtime.CompilerServices.Unsafe.As<TE, ushort>(ref v);
                        x.TryFormat(b.AsSpan(n), out w, default, System.Globalization.CultureInfo.InvariantCulture);
                    }
                    n += w;
                }
                b[n++] = ']';
                return new String(b, 0, n);
            }
            finally
            {
                System.Buffers.ArrayPool<char>.Shared.Return(b);
            }
        }

        /// <summary>
        /// Bind count values starting at index, by mode (bucket padding repeats the last value)
        /// </summary>
        public static void Bind<TE>(IEnumerable<TE> e, DbParamValues values, int index, int bucket, DbListMode mode)
        {
            switch (mode)
            {
                case DbListMode.Array:
                    {
                        SetArray(values, index, e as TE[] ?? new List<TE>(e).ToArray());
                        return;
                    }
                case DbListMode.Json:
                    {
                        values.Set(index, JsonText(e));
                        return;
                    }
            }
            var i = 0;
            // arrays and lists as spans (IList<TE> of an array is an interface call per element)
            if (e is TE[] || e is List<TE>)
            {
                // ReadOnlySpan: no covariance check (an object[] that is a string[] is fine)
                ReadOnlySpan<TE> span = e is TE[] arr ? new ReadOnlySpan<TE>(arr) : System.Runtime.InteropServices.CollectionsMarshal.AsSpan((List<TE>)e);
                var n = Math.Min(span.Length, bucket);
                for (; i < n; ++i)
                    values.Set(index + i, span[i]);
            }
            else if (e is IList<TE> list)
            {
                var n = list.Count;
                for (; i < n && i < bucket; ++i)
                    values.Set(index + i, list[i]);
            }
            else
            {
                foreach (var v in e)
                {
                    if (i >= bucket)
                        break;
                    values.Set(index + i, v);
                    ++i;
                }
            }
            for (var j = i; j < bucket && i > 0; ++j)
                values.Repeat(index + i - 1, index + j);
        }
    }

    /// <summary>
    /// A captured collection (ids.Contains(x.Id), Sql.In): the count picks the IN variant
    /// </summary>
    internal sealed class DbCollectionHole<TE> : DbHoleSource
    {
        readonly Func<Object[], IEnumerable<TE>> Get;
        readonly DbDialect Dialect;

        public DbCollectionHole(Func<Object[], IEnumerable<TE>> get, DbDialect dialect)
        {
            Get = get;
            Dialect = dialect;
            ValueType = typeof(TE);
        }

        public override bool Sensitive => true;

        public override void Eval(DbEvalContext c, DbParamValues staging, int ordinal)
        {
            var v = Get(c.Consts);
            if (v != null && DbLists.Count(v) < 0)
                v = new List<TE>(v).ToArray();
            staging.Set(ordinal, v);
        }

        public override UInt64 Variant(DbParamValues staging, int ordinal, DbDialect d) => DbLists.Code(d, DbLists.Count(staging.GetTyped<IEnumerable<TE>>(ordinal)));

        public override void Bind(DbParamValues staging, int ordinal, DbParamValues values, int index, int bucket)
        {
            var e = staging.GetTyped<IEnumerable<TE>>(ordinal);
            var mode = bucket < 0 ? DbListMode.Json : Dialect.Caps.ListParameters ? DbListMode.Array : DbListMode.Bucket;
            DbLists.Bind(e, values, index, bucket < 0 ? 1 : bucket, mode);
        }
    }

    /// <summary>
    /// One cached statement shape: the holes (extractors) and the statements per variant
    /// </summary>
    internal sealed class DbShapeEntry
    {
        public DbShapeEntry(IReadOnlyList<DbHoleSource> holes) => Holes = holes;

        /// <summary>
        /// The hole sources in ordinal order
        /// </summary>
        public readonly IReadOnlyList<DbHoleSource> Holes;

        /// <summary>
        /// The statements by variant code (usually one, a few for IN buckets / null comparisons)
        /// </summary>
        public readonly ConcurrentDictionary<UInt64, DbStatement> Variants = new();

        // The timeout of the shape is NOT part of it (per call), the builder keeps it
#if DEBUG
        /// <summary>
        /// Debug view: hole and variant counts
        /// </summary>
        public override String ToString() => String.Concat(Holes.Count.ToString(), " holes, ", Variants.Count.ToString(), " variants");
#endif//DEBUG
    }

    /// <summary>
    /// Bounded statement cache (per Database), keyed by DbStatementKey.
    /// Lookups compare the key parts and the recorded shape (no allocation on a hit), entries are evicted in insertion order with a second
    /// chance for entries used since the last pass (CLOCK). Stats (hits, misses, evictions, size) are part of Db.GetStats(): a high miss rate
    /// means statements are built with varying shapes (ex: literal values where holes were expected).
    /// </summary>
    internal sealed class DbStatementCache
    {
        sealed class Entry
        {
            public DbStatementKey Key;
            public Object Value;
            public Entry Next;
            public int Hot;
        }

        readonly int Capacity;
        readonly ConcurrentDictionary<UInt64, Entry> Map = new();
        readonly ConcurrentQueue<UInt64> Order = new();
        int Size;
        long TheEvictions;

        /// <summary>
        /// Hit and miss counters striped by thread (one 128 byte line per stripe: concurrent lookups don't fight over one counter's cache line),
        /// [stripe * StripeLongs] = hits, + 1 = misses
        /// </summary>
        readonly long[] Counters = new long[Stripes * StripeLongs];

        const int Stripes = 16;
        const int StripeLongs = 16;

        static int Stripe => (Environment.CurrentManagedThreadId & (Stripes - 1)) * StripeLongs;

        long Sum(int offset)
        {
            long n = 0;
            for (var i = 0; i < Stripes; ++i)
                n += Interlocked.Read(ref Counters[i * StripeLongs + offset]);
            return n;
        }

        public DbStatementCache(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            Capacity = capacity;
        }

        /// <summary>
        /// Number of cache hits
        /// </summary>
        public long Hits => Sum(0);
        /// <summary>
        /// Number of misses
        /// </summary>
        public long Misses => Sum(1);
        /// <summary>
        /// Number of evicted entries
        /// </summary>
        public long Evictions => Interlocked.Read(ref TheEvictions);
        /// <summary>
        /// Number of cached entries
        /// </summary>
        public int Count => Volatile.Read(ref Size);

        /// <summary>
        /// Find an entry (typed shapes: tokens, raw SQL: text), null if missing
        /// </summary>
        public Object Get(int dialectId, in DbTableKey table, int version, DbStatementKind kind, UInt64 shapeHash, ReadOnlySpan<UInt64> tokens, ReadOnlySpan<char> text, bool isText)
        {
            var h = DbStatementKey.Hash(dialectId, table, version, kind, shapeHash);
            if (Map.TryGetValue(h, out var e))
            {
                for (; e != null; e = e.Next)
                    if (e.Key.Matches(dialectId, table, version, kind, shapeHash, tokens, text, isText))
                    {
                        // written only when it changes (every hit wrote the shared entry's line before)
                        if (e.Hot == 0)
                            e.Hot = 1;
                        Interlocked.Increment(ref Counters[Stripe]);
                        return e.Value;
                    }
            }
            Interlocked.Increment(ref Counters[Stripe + 1]);
            return null;
        }

        /// <summary>
        /// Add an entry (the first value added for a key wins, it is returned)
        /// </summary>
        public Object Add(in DbStatementKey key, Object value)
        {
            var h = DbStatementKey.Hash(key.DialectId, key.Table, key.Version, key.Kind, key.ShapeHash);
            var n = new Entry { Key = key, Value = value };
            for (; ; )
            {
                if (!Map.TryGetValue(h, out var head))
                {
                    if (Map.TryAdd(h, n))
                        break;
                    continue;
                }
                for (var e = head; e != null; e = e.Next)
                    if (e.Key.Equals(key))
                        return e.Value;
                n.Next = head;
                if (Map.TryUpdate(h, n, head))
                    break;
            }
            Order.Enqueue(h);
            if (Interlocked.Increment(ref Size) > Capacity)
                Evict();
            return value;
        }

        void Evict()
        {
            var tries = 0;
            while (Volatile.Read(ref Size) > Capacity && tries++ < Capacity * 2 && Order.TryDequeue(out var h))
            {
                if (!Map.TryGetValue(h, out var head))
                    continue;
                if (Interlocked.Exchange(ref head.Hot, 0) == 1)
                {
                    Order.Enqueue(h);
                    continue;
                }
                if (Map.TryRemove(new KeyValuePair<UInt64, Entry>(h, head)))
                {
                    var c = 0;
                    for (var e = head; e != null; e = e.Next)
                        ++c;
                    Interlocked.Add(ref Size, -c);
                    Interlocked.Add(ref TheEvictions, c);
                }
            }
        }

        /// <summary>
        /// The cache stats
        /// </summary>
        public IEnumerable<Stats> GetStats(String system)
        {
            yield return new Stats(system, "Statement cache size", Count, "Number of cached statement shapes / raw statements");
            yield return new Stats(system, "Statement cache hits", Hits, "Lookups that found a cached statement");
            yield return new Stats(system, "Statement cache misses", Misses, "Lookups that built a statement");
            yield return new Stats(system, "Statement cache evictions", Evictions, "Entries removed to stay within the capacity");
        }

#if DEBUG
        /// <summary>
        /// Debug only: size and counters
        /// </summary>
        public override String ToString() => String.Concat("Statements: ", Count.ToString(), "/", Capacity.ToString(), ", hits ", Hits.ToString(), ", misses ", Misses.ToString(), ", evictions ", Evictions.ToString());
#endif//DEBUG
    }
}
