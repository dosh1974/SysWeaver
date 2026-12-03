using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SysWeaver.Db
{
    /// <summary>
    /// Interpolated string handler for raw SQL: values become typed parameters and identifiers are quoted, nothing is concatenated into
    /// the text.
    ///
    /// Rules for holes:
    /// - DbTable / DbTable&lt;T&gt;   -> quoted, qualified table name (a typed table has its own overload: without it {t} would bind the generic
    ///                               value overload and become a PARAMETER)
    /// - DbColumnRef              -> quoted column name
    /// - DbIdentifier             -> any other identifier (schema, index, database), validated and quoted: {new DbIdentifier(schema)}
    /// - DbRaw                    -> inserted as is (explicit opt in)
    /// - DbSqlFragment            -> nested sql (its parameters are merged)
    /// - anything else            -> a typed parameter (never text)
    /// - byte[]                   -> ONE binary value (a parameter), never an IN list
    /// - collections (IReadOnlyList&lt;T&gt;, T[] other than byte[]) -> an IN list, supported in raw SQL (documented here, once): $"... WHERE {t.Col(x => x.Id)} IN {ids}"
    ///   MySql: IN (@p0, @p1, ...) padded to DbDialect.InBucket(count) values (a power of two up to 1024, the last value repeated; IN lists only: write batches are never padded; same bucketing as typed queries, so a raw
    ///   statement has ~10 texts, not one per list length; above 1024 values one JSON array parameter: IN (SELECT v FROM JSON_TABLE(...) jt)),
    ///   PostgreSql: IN (SELECT unnest($1)) (one array parameter, InBucket = 1). Empty: an empty set (a sub select WHERE FALSE: the predicate
    ///   matches nothing; use the typed form for NOT IN on a possibly empty list). The bucket size is part of the statement text, so it is part
    ///   of the cache key. The typed form (x.Where(y => ids.Contains(y.Id))) stays the recommended one (06_Providers.md).
    ///   Values are appended through generic AppendFormatted&lt;T&gt; overloads into typed parameter slots: no boxing.
    ///
    /// The literal parts are appended to a pooled buffer (the shape text: literal parts, quoted identifiers, one marker per parameter), the
    /// statement is cached by that text (hash + ordinal compare of the buffer, no string per call once warm).
    ///
    /// Example:
    /// <code>
    /// var t = Db.Table&lt;DbQuestion&gt;();
    /// await s.ExecuteAsync($"UPDATE {t} SET {t.Col(x => x.UseCount)} = {t.Col(x => x.UseCount)} + 1 WHERE {t.Col(x => x.Id)} = {id}");
    /// </code>
    /// </summary>
    /// <remarks>
    /// Lifetime: created by the compiler for ONE interpolated string argument and consumed by the call that receives it; a ref struct, so it can't
    /// be stored, captured by a lambda or used across an await. That is why the public raw SQL methods that take it (<c>ExecuteAsync</c>,
    /// <c>QueryAsync</c> ...) are not <c>async</c>: they build the statement synchronously and then call an async helper.
    /// Thread safety: not applicable (a value on the caller's stack). Relation: the receiver is any <see cref="IDbSqlContext"/> (session, database,
    /// builder, batch); holes reference <see cref="DbTable{T}"/>, <see cref="DbColumnRef"/>, <see cref="DbRaw"/>, <see cref="DbIdentifier"/> and
    /// <see cref="DbSqlFragment"/>; the result is a cached <see cref="DbStatement"/> (keyed by the literal parts and the hole kinds, never by values).
    /// </remarks>
    [InterpolatedStringHandler]
    public ref struct DbSqlHandler
    {
        /// <summary>
        /// Marks a parameter slot in the shape text (replaced by the dialect's placeholder when rendered)
        /// </summary>
        internal const char Marker = '';

        DbSqlWriter W;
        DbParamValues Values;
        int Count;
        readonly DbDialect D;
        readonly Database Db;
        DbTableRef MainTable;
        readonly bool Skipped;

        /// <summary>
        /// The context is the receiver (DbSession, Db, a query builder) via [InterpolatedStringHandlerArgument("")], it supplies the dialect and statement cache.
        /// </summary>
        /// <param name="literalLength">Total length of the literal parts (the compiler's size hint for the pooled buffer)</param>
        /// <param name="formattedCount">Number of holes</param>
        /// <param name="context">The receiver of the interpolated string</param>
        public DbSqlHandler(int literalLength, int formattedCount, IDbSqlContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            Db = context.Db;
            D = context.Dialect;
            W = new DbSqlWriter(D, Math.Max(64, literalLength + formattedCount * 8));
            Values = DbParamValues.Rent();
            Count = 0;
            MainTable = null;
            Skipped = false;
        }

        /// <summary>
        /// The handler of one provider variant (<see cref="DbProviderSql.For"/>): a variant for another provider than the active one is skipped
        /// (shouldAppend = false: nothing is formatted for it)
        /// </summary>
        /// <param name="literalLength">Total length of the literal parts</param>
        /// <param name="formattedCount">Number of holes</param>
        /// <param name="context">The receiver (the DbProviderSql)</param>
        /// <param name="provider">The provider name of the variant ("*" = any)</param>
        /// <param name="shouldAppend">False when the variant is skipped</param>
        public DbSqlHandler(int literalLength, int formattedCount, IDbSqlContext context, String provider, out bool shouldAppend)
        {
            ArgumentNullException.ThrowIfNull(context);
            Db = context.Db;
            D = context.Dialect;
            shouldAppend = provider == "*" || (Db?.Provider?.Matches(provider) ?? 0) > 0;
            Skipped = !shouldAppend;
            if (Skipped)
            {
                W = default;
                Values = null;
            }
            else
            {
                W = new DbSqlWriter(D, Math.Max(64, literalLength + formattedCount * 8));
                Values = DbParamValues.Rent();
            }
            Count = 0;
            MainTable = null;
        }

        /// <summary>
        /// Append a literal part of the SQL text (the text between the holes). Literal parts are part of the statement cache key.
        /// </summary>
        public void AppendLiteral(String s) => W.Append(s);

        /// <summary>
        /// Parameter (or identifier / raw / fragment, see type rules above, resolved by a static generic type check so no boxing).
        /// </summary>
        public void AppendFormatted<T>(T value) => AppendValue(value, null);

        /// <summary>
        /// Format specifiers are used for type hints, ex: {name:ascii}, {data:json}, {when:date}
        /// </summary>
        public void AppendFormatted<T>(T value, String format) => AppendValue(value, format);

        void AppendValue<T>(T value, String format)
        {
            if (typeof(T) == typeof(DbColumnRef))
            {
                AppendFormatted(Unsafe.As<T, DbColumnRef>(ref value));
                return;
            }
            if (typeof(T) == typeof(DbRaw))
            {
                AppendFormatted(Unsafe.As<T, DbRaw>(ref value));
                return;
            }
            if (typeof(T) == typeof(DbIdentifier))
            {
                AppendFormatted(Unsafe.As<T, DbIdentifier>(ref value));
                return;
            }
            if (!typeof(T).IsValueType)
            {
                switch (value)
                {
                    case DbTable t:
                        AppendFormatted(t);
                        return;
                    case DbSqlFragment f:
                        AppendFormatted(f);
                        return;
                }
            }
            var lw = DbRawListWriter<T>.Instance;
            if (lw != null && value != null)
            {
                lw.Append(ref this, value);
                return;
            }
            W.Append(Marker);
            Values.Set(Count++, value);
        }

        /// <summary>
        /// A collection hole: the dialect's IN set for the bucketed count
        /// </summary>
        internal void AppendList<TE>(IEnumerable<TE> values)
        {
            var count = DbLists.Count(values);
            if (count < 0)
            {
                var a = new List<TE>(values).ToArray();
                values = a;
                count = a.Length;
            }
            var code = DbLists.Code(D, count);
            var mode = DbLists.Mode(D, code);
            var bucket = count == 0 ? 0 : mode == DbListMode.Bucket ? (int)code : 1;
            D.RawInList(ref W, bucket, mode, DbMapping.OfClr(typeof(TE)), Marker);
            if (bucket > 0)
                DbLists.Bind(values, Values, Count, bucket, mode);
            Count += bucket;
        }

        /// <summary>
        /// A table: its quoted, qualified name
        /// </summary>
        public void AppendFormatted(DbTable table)
        {
            ArgumentNullException.ThrowIfNull(table);
            W.Table(table.Ref);
            MainTable ??= table.Ref;
        }

        /// <summary>
        /// A typed table: its quoted, qualified name. Needed next to AppendFormatted(DbTable): overload resolution prefers the generic
        /// AppendFormatted&lt;T&gt;(T value) (an identity conversion) over the base class, which would make {t} a parameter.
        /// </summary>
        public void AppendFormatted<T>(DbTable<T> table) => AppendFormatted((DbTable)table);
        /// <summary>
        /// A column of a table: its quoted name (qualified when the statement needs it).
        /// </summary>
        public void AppendFormatted(DbColumnRef column)
        {
            if (column.Quoted == null)
                throw new DbUsageException("An empty column reference was used in raw SQL (default DbColumnRef)", DbUsageRule.UnknownColumn);
            W.Append(column.Quoted);
        }
        /// <summary>
        /// Text inserted as is: the explicit opt in for SQL pieces you wrote yourself. NEVER put a user supplied value here.
        /// </summary>
        public void AppendFormatted(DbRaw raw) => W.Append(raw.Text);
        /// <summary>
        /// An identifier that is not a table / column of a bound type (schema, index, database): validated and quoted.
        /// </summary>
        public void AppendFormatted(DbIdentifier identifier)
        {
            D.ValidateIdentifier(identifier.Name, "identifier");
            W.Identifier(identifier.Name);
        }
        /// <summary>
        /// A nested piece of SQL: its text is inlined and its parameters are merged into this statement.
        /// </summary>
        public void AppendFormatted(DbSqlFragment fragment)
        {
            ArgumentNullException.ThrowIfNull(fragment);
            var r = fragment.Raw;
            W.Append(r.Shape);
            r.Values.CopyTo(Values, Count);
            Count += r.ParamCount;
            MainTable ??= r.Table;
        }

        /// <summary>
        /// The piece built so far (shape text + values), the handler is consumed (its buffers move to the piece)
        /// </summary>
        internal DbRawSql ToRaw()
        {
            if (Skipped)
                return null;
            var r = new DbRawSql
            {
                Dialect = D,
                Shape = W.ToText(),
                ParamCount = Count,
                Values = Values,
                Table = MainTable,
            };
            W.Dispose();
            Values = null;
            return r;
        }

        /// <summary>
        /// True when this handler was a skipped provider variant
        /// </summary>
        internal readonly bool IsSkipped => Skipped;

        /// <summary>
        /// Called by the receiving method
        /// </summary>
        /// <remarks>Executing raw SQL uses the session's pooled execution context (no DbSql object); this builds one only for debugging / ToString.</remarks>
        internal DbSql ToStatement(DbStatementKind kind)
        {
            if (Skipped)
                throw new DbUsageException("A skipped provider variant can't be executed", DbUsageRule.MissingProviderVariant);
            try
            {
                var st = DbRawSql.Statement(Db, D, W.Span, Count, Values, MainTable, kind);
                var v = Values;
                Values = null;
                return new DbSql(st, v) { LogValues = Db?.LogValues ?? false };
            }
            finally
            {
                W.Dispose();
                if (Values != null)
                {
                    DbParamValues.Return(Values);
                    Values = null;
                }
            }
        }
    }

    /// <summary>
    /// Writes a collection hole for a value type T that is a collection (cached per T, null for non collections, string and byte[])
    /// </summary>
    internal abstract class DbRawListWriter<T>
    {
        public static readonly DbRawListWriter<T> Instance = Create();

        static DbRawListWriter<T> Create()
        {
            var t = typeof(T);
            if (t == typeof(String) || t == typeof(byte[]) || t == typeof(ReadOnlyMemory<byte>) || t == typeof(Memory<byte>))
                return null;
            Type e = null;
            if (t.IsArray && t.GetArrayRank() == 1)
                e = t.GetElementType();
            else
                foreach (var i in t.IsInterface && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? [t] : t.GetInterfaces())
                    if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    {
                        e = i.GetGenericArguments()[0];
                        break;
                    }
            if (e == null || e == typeof(char))
                return null;
            return (DbRawListWriter<T>)Activator.CreateInstance(typeof(DbRawListWriter<,>).MakeGenericType(t, e));
        }

        public abstract void Append(ref DbSqlHandler h, T value);
    }

    internal sealed class DbRawListWriter<T, TE> : DbRawListWriter<T>
    {
        public override void Append(ref DbSqlHandler h, T value) => h.AppendList((IEnumerable<TE>)(Object)value);
    }

    /// <summary>
    /// A raw SQL piece: the shape text (literal parts, quoted identifiers, one marker per parameter) and its typed values
    /// </summary>
    internal sealed class DbRawSql
    {
        public DbDialect Dialect;
        /// <summary>
        /// The text with one <see cref="DbSqlHandler.Marker"/> per parameter slot
        /// </summary>
        public String Shape;
        /// <summary>
        /// Number of parameter slots
        /// </summary>
        public int ParamCount;
        /// <summary>
        /// The values (pooled, owned by the piece)
        /// </summary>
        public DbParamValues Values;
        /// <summary>
        /// The first table hole (the statement's main table), null = none
        /// </summary>
        public DbTableRef Table;

        /// <summary>
        /// Render the shape with placeholders starting at a parameter index
        /// </summary>
        public void Render(ref DbSqlWriter w, int firstIndex)
        {
            var s = Shape.AsSpan();
            var n = firstIndex;
            for (; ; )
            {
                var i = s.IndexOf(DbSqlHandler.Marker);
                if (i < 0)
                {
                    w.Append(s);
                    return;
                }
                w.Append(s.Slice(0, i));
                w.Owner.Parameter(ref w, n++);
                s = s.Slice(i + 1);
            }
        }

        /// <summary>
        /// The rendered text with placeholders starting at a parameter index
        /// </summary>
        public String Text(int firstIndex = 0)
        {
            var w = new DbSqlWriter(Dialect, Shape.Length + ParamCount * 4);
            try
            {
                Render(ref w, firstIndex);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// Combine two pieces: (a) op (b)
        /// </summary>
        public static DbRawSql Combine(DbRawSql a, String op, DbRawSql b)
        {
            var v = DbParamValues.Rent();
            a.Values.CopyTo(v, 0);
            b.Values.CopyTo(v, a.ParamCount);
            return new DbRawSql
            {
                Dialect = a.Dialect,
                Shape = String.Concat("(", a.Shape, ") ", op, " (", b.Shape, ")"),
                ParamCount = a.ParamCount + b.ParamCount,
                Values = v,
                Table = a.Table ?? b.Table,
            };
        }

        /// <summary>
        /// The cached statement of a raw shape (keyed by the shape text: literal parts, identifiers, hole kinds and buckets)
        /// </summary>
        public static DbStatement Statement(Database db, DbDialect d, ReadOnlySpan<char> shape, int count, DbParamValues values, DbTableRef table, DbStatementKind kind)
        {
            var hash = DbHash.Text(shape);
            var key = default(DbTableKey);
            var cache = db?.Statements;
            var st = cache?.Get(d.Id, key, 0, kind, hash, default, shape, true) as DbStatement;
            if (st != null && st.Params.Count == count && SameTypes(st, values))
                return st;
            var w = new DbSqlWriter(d, shape.Length + count * 4);
            String text;
            try
            {
                var n = 0;
                var s = shape;
                for (; ; )
                {
                    var i = s.IndexOf(DbSqlHandler.Marker);
                    if (i < 0)
                    {
                        w.Append(s);
                        break;
                    }
                    w.Append(s.Slice(0, i));
                    d.Parameter(ref w, n++);
                    s = s.Slice(i + 1);
                }
                text = w.ToText();
            }
            finally
            {
                w.Dispose();
            }
            var ps = new DbParamInfo[count];
            for (var i = 0; i < count; ++i)
            {
                var t = values.TypeOf(i) ?? typeof(Object);
                ps[i] = new DbParamInfo(d.Placeholder(i), t, DbMapping.OfClr(t));
            }
            st = new DbStatement(text, kind, ps, table, DbStatement.MakeId(kind, table, text), 0, null) { Dialect = d };
            if (cache != null && st.Params.Count == count)
            {
                st.SlotId = db.AllocRawSlot();
                var k = new DbStatementKey(d.Id, key, 0, kind, hash, new String(shape));
                st = (DbStatement)cache.Add(k, st);
            }
            return st;
        }

        static bool SameTypes(DbStatement st, DbParamValues values)
        {
            var ps = st.Params;
            for (var i = 0; i < ps.Count; ++i)
            {
                var t = values.TypeOf(i);
                if (t != null && t != ps[i].ClrType)
                    return false;
            }
            return true;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the text with base 0 placeholders
        /// </summary>
        public override String ToString() => String.Concat(Text(0), " (", ParamCount.ToString(), " params)");
#endif//DEBUG
    }

    /// <summary>
    /// A reusable piece of SQL with parameters, built with the same interpolation rules.
    /// Used to compose raw SQL (ex: a ranked search built from conditional pieces).
    /// <code>
    /// var where = DbSqlFragment.Create(db, $"{t.Col(x => x.Lang)} = {lang}");
    /// if (tag != null)
    ///     where = where.And(db, $"{t.Col(x => x.Tag)} = {tag}");
    /// await s.QueryAsync&lt;DbQuizz&gt;($"SELECT * FROM {t} WHERE {where} LIMIT {limit}");
    /// </code>
    /// </summary>
    /// <remarks>
    /// Immutable (And / Or return a new fragment) and thread safe once built, but it is a snapshot of the dialect of the context it was created
    /// with: use it with that Database only. Not cached: build it per call (it is a few small objects) or keep one for a fixed filter.
    /// </remarks>
    public sealed class DbSqlFragment
    {
        internal readonly DbRawSql Raw;
        readonly bool LogValues;

        DbSqlFragment(DbRawSql raw, bool logValues)
        {
            Raw = raw;
            LogValues = logValues;
        }

        /// <summary>
        /// Start a fragment from an interpolated string (values become parameters, tables / columns are quoted, see <see cref="DbSqlHandler"/>).
        /// </summary>
        /// <param name="db">The context supplying the dialect (a session, the database ...)</param>
        /// <param name="sql">The interpolated SQL</param>
        public static DbSqlFragment Create(IDbSqlContext db, [InterpolatedStringHandlerArgument(nameof(db))] DbSqlHandler sql) => new DbSqlFragment(sql.ToRaw(), db.Db?.LogValues ?? false);
        /// <summary>
        /// A new fragment: (this) AND (sql).
        /// </summary>
        public DbSqlFragment And(IDbSqlContext db, [InterpolatedStringHandlerArgument(nameof(db))] DbSqlHandler sql) => new DbSqlFragment(DbRawSql.Combine(Raw, "AND", sql.ToRaw()), LogValues);
        /// <summary>
        /// A new fragment: (this) OR (sql).
        /// </summary>
        public DbSqlFragment Or(IDbSqlContext db, [InterpolatedStringHandlerArgument(nameof(db))] DbSqlHandler sql) => new DbSqlFragment(DbRawSql.Combine(Raw, "OR", sql.ToRaw()), LogValues);

        /// <summary>
        /// The fragment's SQL with values inlined (masked as ? unless DbParams.LogValues), for debugging
        /// </summary>
        public String ToDebugString()
        {
            var r = Raw;
            var ps = new DbParamInfo[r.ParamCount];
            for (var i = 0; i < ps.Length; ++i)
                ps[i] = new DbParamInfo(r.Dialect.Placeholder(i), r.Values.TypeOf(i), default);
            var st = new DbStatement(r.Text(0), DbStatementKind.Raw, ps, r.Table, "Fragment", 0, null) { Dialect = r.Dialect };
            return DbDebugText.Inline(st, r.Values, LogValues, false);
        }

#if DEBUG
        /// <summary>
        /// Debug only: the same as ToDebugString()
        /// </summary>
        public override String ToString() => ToDebugString();
#endif//DEBUG
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Anything that can build SQL (Db, DbSession, query builders), used as the interpolated string handler context.
    /// </summary>
    /// <remarks>
    /// The common base of <see cref="Database"/>, <see cref="DbSession"/>, <see cref="DbWriteBatch"/>, <see cref="DbDynTable"/>, <see cref="DbProviderSql"/>
    /// and the builders (<see cref="IDbWhere{T, TSelf}"/> and everything derived). It exposes only what raw SQL needs: the database (its statement
    /// cache, diagnostics and tables) and the dialect (how names, parameters and literals are written). The lifetime and thread safety are those of
    /// the implementing object; a context is only read while the interpolated string is being built.
    /// Implemented by the library only: it is a handler argument type, not an extension point.
    /// </remarks>
    public interface IDbSqlContext
    {
        /// <summary>
        /// The database this context belongs to.
        /// </summary>
        Database Db { get; }
        /// <summary>
        /// The dialect of the database's provider (the probed profile once the database is ready, the provider's declared default profile before).
        /// </summary>
        DbDialect Dialect { get; }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// Raw SQL with one variant per provider: the explicit, greppable form of provider specific SQL.
    /// <code>
    /// x.Where(sql => sql
    ///     .For("MySql", $"MATCH({t.Col(y => y.Text)}) AGAINST ({q} IN BOOLEAN MODE)")
    ///     .For("PostgreSql", $"to_tsvector('simple', {t.Col(y => y.Text)}) @@ websearch_to_tsquery('simple', {q})"));
    /// </code>
    /// Only the variant of the active provider is rendered (the others are skipped by the handler, nothing is formatted for them).
    /// Provider names match case insensitively; "*" is the fallback for any provider without its own variant.
    /// No variant for the active provider: throws <see cref="DbUsageException"/> (<see cref="DbUsageRule.MissingProviderVariant"/>) at first
    /// use, before anything is sent, naming the call site and the providers it has. With
    /// DbParams.RawSql = PerProviderOnly this is the only raw SQL form allowed, so a switch of provider can't hit unreviewed raw SQL.
    /// </summary>
    public sealed class DbProviderSql : IDbSqlContext
    {
        readonly Database TheDb;
        readonly DbDialect TheDialect;
        DbRawSql Chosen;
        DbRawSql FamilyChosen;
        DbRawSql Fallback;
        List<String> Seen;

        internal DbProviderSql(Database db, DbDialect dialect)
        {
            TheDb = db;
            TheDialect = dialect ?? db.Dialect;
        }

        /// <inheritdoc/>
        public Database Db => TheDb;
        /// <inheritdoc/>
        public DbDialect Dialect => TheDialect;

        /// <summary>
        /// The variant for a provider name ("MySql", "PostgreSql", ...); "*" = any other provider (portable fallback text). The active provider's
        /// own variant wins over its family's (MariaDb takes a "MySql" variant when it has none of its own).
        /// </summary>
        public DbProviderSql For(String provider, [System.Runtime.CompilerServices.InterpolatedStringHandlerArgument("", nameof(provider))] DbSqlHandler sql)
        {
            ArgumentException.ThrowIfNullOrEmpty(provider);
            (Seen ??= new()).Add(provider);
            if (sql.IsSkipped)
                return this;
            var r = sql.ToRaw();
            if (provider == "*")
                Fallback ??= r;
            else if (TheDb?.Provider?.Matches(provider) == 1)
                FamilyChosen ??= r;
            else
                Chosen ??= r;
            return this;
        }

        /// <summary>
        /// The variant of the active provider (or the "*" fallback), throws DbUsageException(MissingProviderVariant) when there is none
        /// </summary>
        internal DbRawSql Resolve()
        {
            var r = Chosen ?? FamilyChosen ?? Fallback;
            if (r != null)
                return r;
            var active = TheDb?.Provider?.Name;
            throw new DbUsageException(String.Concat("No raw SQL variant for the active provider ", active, Seen == null ? " (no variants given)" : String.Concat(" (variants: ", String.Join(", ", Seen), ")")), DbUsageRule.MissingProviderVariant);
        }

        /// <summary>
        /// Run a variants callback and resolve the active variant
        /// </summary>
        internal static DbRawSql Resolve(IDbSqlContext ctx, Action<DbProviderSql> variants)
        {
            ArgumentNullException.ThrowIfNull(variants);
            var p = new DbProviderSql(ctx.Db, ctx.Dialect);
            variants(p);
            return p.Resolve();
        }

        /// <summary>
        /// Run a variants callback and build the statement of the active variant
        /// </summary>
        internal static DbSql ToStatement(IDbSqlContext ctx, Action<DbProviderSql> variants, DbStatementKind kind) => ToStatement(ctx, variants, kind, out _);

        /// <summary>
        /// Run a variants callback and build the statement of the active variant, with the providers the call site has variants for
        /// (DbDiagnostics.RawSqlCallSites)
        /// </summary>
        internal static DbSql ToStatement(IDbSqlContext ctx, Action<DbProviderSql> variants, DbStatementKind kind, out IReadOnlyList<String> providers)
        {
            ArgumentNullException.ThrowIfNull(variants);
            var p = new DbProviderSql(ctx.Db, ctx.Dialect);
            variants(p);
            providers = p.Seen ?? (IReadOnlyList<String>)Array.Empty<String>();
            var r = p.Resolve();
            var st = DbRawSql.Statement(ctx.Db, r.Dialect, r.Shape, r.ParamCount, r.Values, r.Table, kind);
            return new DbSql(st, r.Values) { LogValues = ctx.Db?.LogValues ?? false };
        }

#if DEBUG
        /// <summary>
        /// Debug only: the variants seen and the chosen one
        /// </summary>
        public override String ToString() => String.Concat("Variants: ", Seen == null ? "none" : String.Join(", ", Seen), Chosen != null ? " (chosen: active provider)" : Fallback != null ? " (chosen: *)" : "");
#endif//DEBUG
    }
}
