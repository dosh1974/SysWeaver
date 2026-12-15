using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// Writes one value of a row into a parameter slot (typed member getter, no boxing)
    /// </summary>
    internal abstract class DbRowBinder<T>
    {
        public abstract void Bind(ref T row, DbParamValues values, int index);
        /// <summary>
        /// Bind the values of many rows as ONE array parameter (PostgreSql unnest inserts: one array per column)
        /// </summary>
        public abstract void BindArray(ReadOnlySpan<T> rows, DbParamValues values, int index);
        /// <summary>
        /// Check the value of a row before anything is sent (throws DbValidationException)
        /// </summary>
        public abstract void Validate(ref T row, Type rowType, bool logValues);
        public abstract Type ValueType { get; }
        /// <summary>
        /// The column the value is written to / compared with
        /// </summary>
        public abstract DbColumnDef Column { get; }

        /// <summary>
        /// False when Validate can never fail for this value type (bool, Guid, enums, short ...: no check of DbValueChecks applies),
        /// so the row checks skip the binder
        /// </summary>
        public abstract bool Checks { get; }

        /// <summary>
        /// The bind as an expression (the same steps as Bind, for the row plan's compiled bind of all values of a row): (row, values, offset)
        /// </summary>
        public abstract Expression BindExpression(ParameterExpression row, ParameterExpression values, ParameterExpression offset, int i);

        /// <summary>
        /// What the bind depends on (the member, negated or not; the converter is the member's): the key of the shared compiled row binds
        /// </summary>
        public abstract int Signature { get; }
    }

    internal sealed class DbMemberBinder<T, TV> : DbRowBinder<T>
    {
        readonly DbMember<T, TV> Member;
        readonly Func<TV, TV> Transform;
        readonly DbColumnDef TheColumn;
        readonly DbConvertSet<TV> Conv;
        readonly bool Codec;

        public DbMemberBinder(DbMember<T, TV> member, bool negate, DbColumnDef column)
        {
            Member = member;
            TheColumn = column;
            // the column's converter: the member's, else its stored form ([DbRoundtrip] ticks / char codes on this provider)
            Conv = DbConvertSet<TV>.Of(column?.Converter ?? member.Converter);
            Codec = member.Converter is IDbCodec;
            if (negate)
            {
                var p = Expression.Parameter(typeof(TV));
                Transform = Expression.Lambda<Func<TV, TV>>(Expression.Negate(p), p).Compile();
            }
        }

        public override Type ValueType => typeof(TV);

        public override DbColumnDef Column => TheColumn;

        public override bool Checks
            => TheColumn != null && TheColumn.Computed == null && (Codec ? !typeof(TV).IsValueType || Nullable.GetUnderlyingType(typeof(TV)) != null : !typeof(TV).IsValueType || Nullable.GetUnderlyingType(typeof(TV)) != null || typeof(TV) == typeof(DateTime)
                || typeof(TV) == typeof(decimal) || typeof(TV) == typeof(double) || typeof(TV) == typeof(float) || typeof(TV) == typeof(long) || typeof(TV) == typeof(int));

        public override int Signature => (Member.Index * 2 + (Transform != null ? 1 : 0)) * 8 + (int)(TheColumn?.Stored ?? DbStoredForm.None);

        static readonly MethodInfo SetMethod = typeof(DbParamValues).GetMethod(nameof(DbParamValues.Set)).MakeGenericMethod(typeof(TV));

        public override Expression BindExpression(ParameterExpression row, ParameterExpression values, ParameterExpression offset, int i)
        {
            var info = Member.Info;
            Expression v = info is FieldInfo fi ? Expression.Field(row, fi) : Expression.Property(row, (PropertyInfo)info);
            // Transform is Negate (lifted for a Nullable: null stays null, like the v is not null test of Bind)
            if (Transform != null)
                v = Expression.Negate(v);
            Expression index = i == 0 ? offset : Expression.Add(offset, Expression.Constant(i));
            if (Conv != null)
                return Expression.Call(Expression.Constant(Conv), Conv.GetType().GetMethod(nameof(DbConvertSet<TV>.Set)), values, index, v);
            return Expression.Call(values, SetMethod, index, v);
        }

        public override void Bind(ref T row, DbParamValues values, int index)
        {
            var v = Member.Get(ref row);
            if (Transform != null && v is not null)
                v = Transform(v);
            if (Conv != null)
                Conv.Set(values, index, v);
            else
                values.Set(index, v);
        }

        public override void BindArray(ReadOnlySpan<T> rows, DbParamValues values, int index)
        {
            if (Conv != null)
            {
                Conv.SetArray(values, index, rows, Member.Get);
                return;
            }
            var a = values.RentArray<TV>(index, rows.Length);
            for (var i = 0; i < a.Length; ++i)
            {
                var r = rows[i];
                var v = Member.Get(ref r);
                if (Transform != null && v is not null)
                    v = Transform(v);
                a[i] = v;
            }
            DbLists.SetArray(values, index, a);
        }

        public override void Validate(ref T row, Type rowType, bool logValues)
        {
            var c = TheColumn;
            if (c == null || c.Computed != null)
                return;
            if (Codec)
                DbValueChecks<TV>.CheckNullOnly(Member.Get(ref row), c, rowType);
            else
                DbValueChecks<TV>.Check(Member.Get(ref row), c, rowType, logValues);
        }

#if DEBUG
        /// <summary>
        /// Debug only: member and column
        /// </summary>
        public override String ToString() => String.Concat(Member.Name, " -> ", TheColumn?.Name, Transform != null ? " (negated)" : "");
#endif//DEBUG
    }

    /// <summary>
    /// Writes a member value through the member's converter (DbMember.Converter: [DbConverter], [DbGuid] layouts ...): ToProvider(value), null
    /// stays null. Created once per binder, null when the member has no converter.
    /// </summary>
    internal abstract class DbConvertSet<TV>
    {
        public abstract void Set(DbParamValues values, int index, TV value);
        public abstract void SetArray<T>(DbParamValues values, int index, ReadOnlySpan<T> rows, DbMember<T, TV>.Getter get);

        static readonly ConcurrentDictionary<IDbValueConverter, DbConvertSet<TV>> Sets = new();

        /// <summary>
        /// Of, cached per converter (null = the converter is for another type)
        /// </summary>
        public static DbConvertSet<TV> Cached(IDbValueConverter c) => Sets.GetOrAdd(c, static c => Of(c));

        public static DbConvertSet<TV> Of(IDbValueConverter c)
        {
            if (c == null)
                return null;
            var u = Nullable.GetUnderlyingType(typeof(TV));
            if (c.ClrType == typeof(TV))
                return (DbConvertSet<TV>)Activator.CreateInstance(typeof(DbConvertSetOf<,>).MakeGenericType(typeof(TV), c.ProviderType), c);
            if (u != null && c.ClrType == u)
                return (DbConvertSet<TV>)Activator.CreateInstance(typeof(DbConvertSetNullable<,>).MakeGenericType(u, c.ProviderType), c);
            return null;
        }
    }

    internal sealed class DbConvertSetOf<TV, TP> : DbConvertSet<TV>
    {
        readonly DbValueConverter<TV, TP> C;

        public DbConvertSetOf(IDbValueConverter c) => C = (DbValueConverter<TV, TP>)c;

        public override void Set(DbParamValues values, int index, TV value)
        {
            if (value is null)
                values.Set<TP>(index, default);
            else
                values.Set(index, C.ToProvider(value));
        }

        public override void SetArray<T>(DbParamValues values, int index, ReadOnlySpan<T> rows, DbMember<T, TV>.Getter get)
        {
            var o = values.RentArray<TP>(index, rows.Length);
            for (var i = 0; i < o.Length; ++i)
            {
                var r = rows[i];
                var v = get(ref r);
                o[i] = v is null ? default : C.ToProvider(v);
            }
            DbLists.SetArray(values, index, o);
        }
    }

    internal static class DbNullSetter<TV> where TV : struct
    {
        public static void Set(DbParamValues values, int index) => values.Set<TV?>(index, null);
    }

    internal sealed class DbConvertSetNullable<TU, TP> : DbConvertSet<TU?> where TU : struct
    {
        readonly DbValueConverter<TU, TP> C;

        public DbConvertSetNullable(IDbValueConverter c) => C = (DbValueConverter<TU, TP>)c;

        public override void Set(DbParamValues values, int index, TU? value)
        {
            if (value.HasValue)
                values.Set(index, C.ToProvider(value.Value));
            else
                SetNull(values, index);
        }

        /// <summary>
        /// NULL as a typed value: Nullable of a value provider type (as a nullable member writes it; Npgsql refuses an untyped null object)
        /// </summary>
        static readonly Action<DbParamValues, int> SetNull = typeof(TP).IsValueType
            ? (Action<DbParamValues, int>)typeof(DbNullSetter<>).MakeGenericType(typeof(TP)).GetMethod(nameof(DbNullSetter<int>.Set)).CreateDelegate(typeof(Action<DbParamValues, int>))
            : static (v, i) => v.Set<TP>(i, default);

        public override void SetArray<T>(DbParamValues values, int index, ReadOnlySpan<T> rows, DbMember<T, TU?>.Getter get)
        {
            var o = new Object[rows.Length];
            for (var i = 0; i < o.Length; ++i)
            {
                var r = rows[i];
                var v = get(ref r);
                o[i] = v.HasValue ? C.ToProvider(v.Value) : null;
            }
            values.Set(index, o);
        }
    }

    /// <summary>
    /// How the values of a row write are bound: one binder per parameter of one row (param index = row * PerRow + i)
    /// </summary>
    internal sealed class DbRowPlan<T>
    {
        /// <summary>
        /// Bind the values of one row at offset (all binders of the plan in one compiled method)
        /// </summary>
        public delegate void BindRow(ref T row, DbParamValues values, int offset);

        public DbRowBinder<T>[] Binders;

        /// <summary>
        /// The binders whose value check can fail (Validate skips the others)
        /// </summary>
        DbRowBinder<T>[] Checked;

        /// <summary>
        /// The compiled bind of a row (built on the first bind, shared by the plans of the same members: DbRowBinds)
        /// </summary>
        BindRow Compiled;

        static readonly Type RowType = typeof(T);

        public int PerRow;
        /// <summary>
        /// Some value is written negated (a Sub merge)
        /// </summary>
        public bool Negates;
        /// <summary>
        /// The columns written per row
        /// </summary>
        public DbColumnSet StageColumns;
        /// <summary>
        /// The identity member when the statement returns / reports a generated id (null = none)
        /// </summary>
        public DbMember Identity;
        /// <summary>
        /// The version member of an update with an optimistic check (null = none)
        /// </summary>
        public DbMember Version;
        /// <summary>
        /// The statement returns the dialect's inserted flag as its last column (single row upsert, DbDialect.UpsertInsertedFlag)
        /// </summary>
        public bool InsertedFlag;

        /// <summary>
        /// Check every written value of a row (before anything is sent)
        /// </summary>
        public void Validate(ref T row, bool logValues)
        {
            var b = Checked ??= Array.FindAll(Binders, x => x.Checks);
            var rt = RowType;
            for (var i = 0; i < b.Length; ++i)
                b[i].Validate(ref row, rt, logValues);
        }

        /// <summary>
        /// Bind the values of one row at offset (index = offset + binder)
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Bind(ref T row, DbParamValues values, int offset) => (Compiled ?? Compile())(ref row, values, offset);

        BindRow Compile() => Compiled = DbRowBinds<T>.Get(Binders);

        /// <summary>
        /// Bind the rows of a list parameter statement (one array per column)
        /// </summary>
        public void BindArrays(ReadOnlySpan<T> rows, DbParamValues values)
        {
            var b = Binders;
            for (var i = 0; i < b.Length; ++i)
                b[i].BindArray(rows, values, i);
        }

#if DEBUG
        /// <summary>
        /// Debug only: binders per row
        /// </summary>
        public override String ToString() => String.Concat(PerRow.ToString(), " values per row", Identity == null ? "" : ", identity " + Identity.Name, Version == null ? "" : ", version " + Version.Name);
#endif//DEBUG
    }

    /// <summary>
    /// The compiled row binds of a row type, shared by the plans that bind the same members in the same order (the chunk statements of every
    /// row count, the single row statement): a bulk write of a new row count compiles nothing. At most MaxShared member lists per row type are
    /// kept, a plan beyond that compiles its own (bounded memory).
    /// </summary>
    internal static class DbRowBinds<T>
    {
        const int MaxShared = 256;

        static readonly ConcurrentDictionary<String, DbRowPlan<T>.BindRow> Shared = new(StringComparer.Ordinal);

        public static DbRowPlan<T>.BindRow Get(DbRowBinder<T>[] binders)
        {
            var sb = new StringBuilder(binders.Length * 4);
            foreach (var b in binders)
                sb.Append(b.Signature).Append(',');
            var key = sb.ToString();
            if (Shared.TryGetValue(key, out var c))
                return c;
            c = Build(binders);
            if (Shared.Count < MaxShared)
                c = Shared.GetOrAdd(key, c);
            return c;
        }

        static DbRowPlan<T>.BindRow Build(DbRowBinder<T>[] binders)
        {
            var row = Expression.Parameter(typeof(T).MakeByRefType(), "row");
            var values = Expression.Parameter(typeof(DbParamValues), "values");
            var offset = Expression.Parameter(typeof(int), "offset");
            var body = new Expression[binders.Length + 1];
            for (var i = 0; i < binders.Length; ++i)
                body[i] = binders[i].BindExpression(row, values, offset, i);
            body[^1] = Expression.Empty();
            return Expression.Lambda<DbRowPlan<T>.BindRow>(Expression.Block(body), row, values, offset).Compile();
        }
    }

    /// <summary>
    /// Statements of row writes (insert, insert ignore, upsert, update and delete by key): fully keyed shapes (kind, column set, explicit
    /// identity, merge rules, conflict target, rows), found without building anything; the values are read through the typed member getters.
    /// </summary>
    internal static class DbRowWrites
    {
        /// <summary>
        /// The row count of a statement whose rows are in the stage table (DbSession.Staged.cs)
        /// </summary>
        public const int StagedRows = -1;

        static DbRowBinder<T> Binder<T>(DbColumnDef c, bool negate)
            => (DbRowBinder<T>)Activator.CreateInstance(typeof(DbMemberBinder<,>).MakeGenericType(typeof(T), c.Member.Type), c.Member, negate, c);

        /// <summary>
        /// The statement of a row write (cached by its shape). noReturning: without the RETURNING of the identity (a bulk write that doesn't want the ids)
        /// </summary>
        public static DbStatement Statement<T>(DbTable<T> t, DbWriteKind kind, ref T row, DbColumnSet columns, DbUpsertBuilder<T> ub, int rows, bool noReturning = false)
        {
            DbShapeBuilder.CheckWritable(t);
            var def = t.Def;
            var map = def.Map;
            var db = t.Db;
            var d = db.Dialect;
            var explicitId = false;
            if (def.Identity != null && (kind == DbWriteKind.Insert || kind == DbWriteKind.InsertIgnore || kind == DbWriteKind.Upsert))
            {
                var im = def.Identity.Member;
                explicitId = !im.IsDefault(row);
            }
            // the shape: kind, explicit identity, rows, update set, merge overrides
            var w = DbShapeWalker.Rent();
            try
            {
                w.Add(0x524F5700UL | (UInt64)kind | (explicitId ? 1UL << 40 : 0) | (noReturning ? 1UL << 41 : 0));      // the flags above the tag bits (0x100 is part of the tag)
                w.Add((UInt64)(uint)rows);
                w.Add(columns.Hash64());
                if (ub != null)
                {
                    w.Add((UInt64)ub.Merges.Count);
                    foreach (var (member, op, compare) in ub.Merges)
                    {
                        w.Add((UInt64)(uint)map.Resolve(member).Index | ((UInt64)op << 32));
                        w.Add(compare == null ? 0UL : (UInt64)(uint)(map.Resolve(compare).Index + 1));
                    }
                    w.Add(ub.OnlySel == null ? 0UL : map.ResolveSet(ub.OnlySel).Hash64() | 1);
                    w.Add(ub.ConflictSel == null ? 0UL : map.ResolveSet(ub.ConflictSel).Hash64() | 1);
                }
                var version = DbShapeBuilder.KeyVersion(t);
                var key = new DbTableKey(t.RowType, t.Schema, t.Name, t.PartitionSelectionId, def.Id);
                var sk = kind switch
                {
                    DbWriteKind.Insert => DbStatementKind.Insert,
                    DbWriteKind.InsertIgnore => DbStatementKind.InsertIgnore,
                    DbWriteKind.Upsert => DbStatementKind.Upsert,
                    DbWriteKind.Update => DbStatementKind.Update,
                    _ => DbStatementKind.Delete,
                };
                if (db.Statements.Get(d.Id, key, version, sk, w.Hash, w.Span, default, false) is DbStatement cached)
                    return cached;
                var st = Build(t, kind, sk, explicitId, columns, ub, rows, version, noReturning);
                // A multi row statement (a bulk chunk: a new shape per row count and table) gets no slot unless the provider prepares multi row
                // statements: slots are never reused (an evicted statement is rebuilt with a new one) and every pooled session would keep its
                // command (the text and rows x columns parameter objects with their last values) in its slot arrays for the Database's lifetime.
                // Slot 0: a command per execution, disposed after it (bulk chunks in a window of their own run through NonQueryAsync).
                if (version >= 0 && (rows <= 1 || db.TheProvider.PreparesMultiRow))
                    st.SlotId = db.AllocSlot();
                return (DbStatement)db.Statements.Add(new DbStatementKey(d.Id, key, version, sk, w.Hash, w.Tokens.ToArray()), st);
            }
            finally
            {
                w.Return();
            }
        }

        /// <summary>
        /// Bind the values of one row (rowIndex = the row of a multi row statement)
        /// </summary>
        public static void Bind<T>(DbStatement st, ref T row, DbParamValues values, int rowIndex)
        {
            var plan = (DbRowPlan<T>)st.Extra;
            plan.Bind(ref row, values, rowIndex * plan.PerRow);
            if (rowIndex == 0 && st.Rows <= 1)
                values.CheckComplete(st.Params.Count, st.Id);
        }

        static DbStatement Build<T>(DbTable<T> t, DbWriteKind kind, DbStatementKind sk, bool explicitId, DbColumnSet columns, DbUpsertBuilder<T> ub, int rows, int version, bool noReturning = false)
        {
            var def = t.Def;
            var map = def.Map;
            var d = t.Db.Dialect;
            var binders = new List<DbRowBinder<T>>();
            var infos = new List<DbParamInfo>();
            var sens = new List<bool>();
            void Param(DbColumnDef c, bool negate = false)
            {
                binders.Add(Binder<T>(c, negate));
                infos.Add(new DbParamInfo(d.Placeholder(infos.Count), c.Member.Type, c.Type));
                sens.Add(c.Sensitive);
            }
            DbParameterNode Node(DbColumnDef c)
            {
                var n = new DbParameterNode { Index = infos.Count, Type = c.Type };
                Param(c);
                return n;
            }
            var staged = rows == StagedRows;
            var model = new DbWriteModel { Kind = kind, Table = def, Rows = staged ? 2 : rows, ExplicitIdentity = explicitId, Stage = staged ? d.StageName : null };
            var plan = new DbRowPlan<T>();
            switch (kind)
            {
                case DbWriteKind.Insert:
                case DbWriteKind.InsertIgnore:
                case DbWriteKind.Upsert:
                    {
                        var cols = map.InsertColumns;
                        if (explicitId)
                            cols = cols.With(def.Identity.Member.Index);
                        // only members with a column (AllowMissingColumns: a member without one has no ByMember entry and is not written)
                        DbColumnSet present = default;
                        foreach (var c in def.Columns)
                            if (cols.Contains(c.Member.Index))
                                present = present.With(c.Member.Index);
                        cols = present;
                        model.Columns = cols;
                        if (rows > 1 && d.Caps.ListParameters)
                        {
                            model.ListRows = true;
                            model.Rows = 0;
                        }
                        HashSet<DbColumnDef> subs = null;
                        if (kind == DbWriteKind.Upsert)
                            subs = Upsert(t, model, ub);
                        foreach (var c in def.Columns)
                            if (cols.Contains(c.Member.Index))
                                Param(c, subs != null && subs.Contains(c));
                        plan.PerRow = binders.Count;
                        plan.Negates = subs != null && subs.Count > 0;
                        plan.StageColumns = cols;
                        if (staged)
                        {
                            // no parameters: the rows are in the stage table
                            infos.Clear();
                            sens.Clear();
                        }
                        if (model.ListRows)
                        {
                            // one array parameter per column (bound by the bulk path)
                            for (var i = 0; i < infos.Count; ++i)
                                infos[i] = new DbParamInfo(infos[i].Name, DbLists.ArrayElement(infos[i].ClrType).MakeArrayType(), infos[i].DbType);
                        }
                        else
                            for (var r = 1; r < rows; ++r)
                                for (var i = 0; i < plan.PerRow; ++i)
                                {
                                    infos.Add(new DbParamInfo(d.Placeholder(infos.Count), infos[i].ClrType, infos[i].DbType));
                                    sens.Add(sens[i]);
                                }
                        if (def.Identity != null && !explicitId)
                        {
                            plan.Identity = def.Identity.Member;
                            if (d.IdentityStrategy == DbIdentityStrategy.Returning && !noReturning)
                                model.Returning = default(DbColumnSet).With(def.Identity.Member.Index);
                        }
                        if (kind == DbWriteKind.Upsert && rows == 1 && !model.ListRows && d.UpsertInsertedFlag != null)
                        {
                            model.ReturnInserted = true;
                            plan.InsertedFlag = true;
                        }
                        break;
                    }
                case DbWriteKind.Update:
                    {
                        if (def.PrimaryKey.Count == 0)
                            throw new DbUsageException(String.Concat("UpdateAsync(row) on ", t.Ref.Quoted, " needs a primary key"), DbUsageRule.UpdateWithoutWhere);
                        var setCols = columns.IsEmpty ? map.ValueColumns : columns & map.ValueColumns;
                        var set = new List<(DbColumnRef, DbExprNode)>();
                        var verCol = def.Version;
                        foreach (var c in def.Columns)
                        {
                            if (!setCols.Contains(c.Member.Index) || c == verCol || c.Computed != null)
                                continue;
                            set.Add((new DbColumnRef(c.Quoted ??= d.Quote(c.Name), c.Member), Node(c)));
                        }
                        if (verCol != null)
                            set.Add((new DbColumnRef(verCol.Quoted ??= d.Quote(verCol.Name), verCol.Member),
                                new DbBinaryNode { Op = DbBinaryOp.Add, Left = DbShapeBuilder.Col(verCol), Right = new DbLiteralNode { Value = 1, Type = verCol.Type }, Type = verCol.Type }));
                        if (set.Count == 0)
                            throw new DbUsageException(String.Concat("UpdateAsync(row) on ", t.Ref.Quoted, " has no column to set"), DbUsageRule.UpdateWithoutWhere);
                        model.Set = set;
                        model.Where = KeyWhere(def, Node);
                        if (verCol != null)
                        {
                            model.Where = new DbBinaryNode { Op = DbBinaryOp.And, Left = model.Where, Right = new DbBinaryNode { Op = DbBinaryOp.Equal, Left = DbShapeBuilder.Col(verCol), Right = Node(verCol), Type = new DbColumnType(DbTypeKind.Bool) }, Type = new DbColumnType(DbTypeKind.Bool) };
                            plan.Version = verCol.Member;
                        }
                        plan.PerRow = binders.Count;
                        break;
                    }
                default:
                    {
                        if (def.PrimaryKey.Count == 0)
                            throw new DbUsageException(String.Concat("DeleteAsync(row) on ", t.Ref.Quoted, " needs a primary key"), DbUsageRule.DeleteWithoutWhere);
                        model.Where = KeyWhere(def, Node);
                        plan.PerRow = binders.Count;
                        break;
                    }
            }
            plan.Binders = binders.ToArray();
            var st = DbShapeBuilder.Render(d, sk, t.Ref, null, model, t.Db);
            bool[] s = null;
            for (var i = 0; i < sens.Count; ++i)
                if (sens[i])
                    (s ??= new bool[sens.Count])[i] = true;
            return new DbStatement(st.Text, sk, infos.ToArray(), t.Ref, st.Id, 0, null) { Dialect = d, Sensitive = s, Extra = plan, Version = version, Rows = rows, FixedColumns = true, PrepareState = rows == StagedRows ? -1 : 0, Taggable = st.Taggable };
        }

        static DbExprNode KeyWhere(DbTableDef def, Func<DbColumnDef, DbParameterNode> node)
        {
            DbExprNode w = null;
            foreach (var k in def.PrimaryKey)
            {
                var e = new DbBinaryNode { Op = DbBinaryOp.Equal, Left = DbShapeBuilder.Col(k), Right = node(k), Type = new DbColumnType(DbTypeKind.Bool) };
                w = w == null ? e : new DbBinaryNode { Op = DbBinaryOp.And, Left = w, Right = e, Type = new DbColumnType(DbTypeKind.Bool) };
            }
            return w;
        }

        static bool IsCompareOp(DbMergeOp op) => op >= DbMergeOp.AddSameResetMax;

        /// <summary>
        /// The conflict target and merge list of an upsert (THE upsert conflict rule, IDbUpsert.OnConflict); returns the Sub columns (their
        /// inserted value is negated)
        /// </summary>
        static HashSet<DbColumnDef> Upsert<T>(DbTable<T> t, DbWriteModel model, DbUpsertBuilder<T> ub)
        {
            var def = t.Def;
            var map = def.Map;
            var uniques = def.PrimaryKey.Count > 0 ? 1 : 0;
            foreach (var ix in def.Indices)
                if (ix.Unique)
                    ++uniques;
            DbColumnSet target = default;
            if (ub?.ConflictSel != null)
                target = map.ResolveSet(ub.ConflictSel);
            var stated = default(DbColumnSet);
            if (def.UpsertTarget != null)
                foreach (var c in def.UpsertTarget)
                    stated = stated.With(c.Member.Index);
            if (uniques > 1)
            {
                // the attribute only permits naming the key, it doesn't pick one: OnConflict must name it (IDbUpsert.OnConflict, the one place of the rule)
                if (def.UpsertTarget == null || target.IsEmpty || !target.Equals(stated))
                    throw new DbUsageException(String.Concat("Upsert into ", t.Ref.Quoted, ": the table has ", uniques.ToString(), " unique keys (MySql would match any of them, PostgreSql only the named one): name the key with OnConflict and state it with [DbUpsertTarget] on ", def.RowType.Name), DbUsageRule.UpsertAmbiguousKeys);
            }
            if (target.IsEmpty)
                target = map.KeyColumns;
            if (target.IsEmpty)
                throw new DbUsageException(String.Concat("Upsert into ", t.Ref.Quoted, " needs a primary key or a unique key (OnConflict)"), DbUsageRule.UpsertAmbiguousKeys);
            model.ConflictTarget = target;
            var only = ub?.OnlySel != null ? map.ResolveSet(ub.OnlySel) : map.AllColumns;
            var subs = new HashSet<DbColumnDef>();
            var first = new List<DbMergeColumn>();
            var rest = new List<DbMergeColumn>();
            foreach (var c in def.Columns)
            {
                var idx = c.Member.Index;
                if (c.Member.IsKey || target.Contains(idx) || c.Identity || c.Computed != null || !only.Contains(idx))
                    continue;
                var op = c.Merge;
                var cmp = c.MergeCompareColumn;
                if (ub != null)
                    foreach (var (member, mop, compare) in ub.Merges)
                        if (map.Resolve(member).Index == idx)
                        {
                            op = mop;
                            if (compare != null)
                                cmp = def.ByMember[map.Resolve(compare).Index];
                        }
                if (op == DbMergeOp.Keep)
                    continue;
                if (IsCompareOp(op) && cmp == null)
                    throw new DbDefinitionException(String.Concat("Column ", c.Name, " of ", t.Ref.Quoted, ": merge op ", op.ToString(), " needs a compare member"), def.RowType, c.Member.Name);
                if (op == DbMergeOp.Sub)
                    subs.Add(c);
                var mc = new DbMergeColumn(c, op, cmp);
                if (IsCompareOp(op))
                    first.Add(mc);
                else
                    rest.Add(mc);
            }
            first.AddRange(rest);
            model.Merges = first;
            return subs;
        }
    }
}
