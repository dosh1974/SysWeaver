using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace SysWeaver.Db
{
    /// <summary>
    /// Builds statements from recorded builder ops: hashes the shape (DbShapeWalker), finds the cached shape and variant (DbStatementCache),
    /// translates on a miss (DbExpressionTranslator, the single parameter counter), renders the model through the dialect and binds the hole
    /// values of the call into the statement's parameter slots.
    ///
    /// Clause translation order is the TEXT order (select list, where, group, having, order, limit, offset; set list, where, limit), so the
    /// parameter indices are numbered in order of appearance.
    /// Statements rendered from DECLARED types (a table not adopted yet: ToSelectSql, the fake before adoption) are cached under version -1:
    /// they are never served to an execution of an adopted table (its key holds the adoption version).
    /// </summary>
    /// <summary>
    /// A shape a shared (compiled query) builder resolved to, for one set of call options (immutable once published)
    /// </summary>
    internal sealed class DbFastShape
    {
        public DbShapeEntry Entry;
        public Object[] Consts;
        public DbDialect Dialect;
        public int Version;
        public int SelId;
        public int Mode;
        public LambdaExpression Projection;
        public DbTxMode TxMode;
    }

    internal static class DbShapeBuilder
    {
        #region Entry points of DbTable (render without executing)

        public static DbSql ToSelectSql<T>(DbTable<T> t, Action<IDbSelect<T>> query)
        {
            ArgumentNullException.ThrowIfNull(query);
            var b = DbBuilderPool<DbSelectBuilder<T>>.Rent();
            b.Init(t.Db, t);
            try
            {
                query(b);
                var values = DbParamValues.Rent();
                try
                {
                    var st = Select(b, DbSelectMode.Rows, null, DbTxMode.Default, values);
                    return new DbSql(st, values) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = t.Db.LogValues };
                }
                catch
                {
                    DbParamValues.Return(values);
                    throw;
                }
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbSelectBuilder<T>>.Return(b);
            }
        }

        public static DbSql ToUpdateSql<T>(DbTable<T> t, Action<IDbUpdate<T>> update)
        {
            ArgumentNullException.ThrowIfNull(update);
            var b = DbBuilderPool<DbUpdateBuilder<T>>.Rent();
            b.Init(t.Db, t);
            try
            {
                update(b);
                var values = DbParamValues.Rent();
                try
                {
                    var st = Update(b, values);
                    return new DbSql(st, values) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = t.Db.LogValues };
                }
                catch
                {
                    DbParamValues.Return(values);
                    throw;
                }
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbUpdateBuilder<T>>.Return(b);
            }
        }

        public static DbSql ToDeleteSql<T>(DbTable<T> t, Action<IDbDelete<T>> delete)
        {
            ArgumentNullException.ThrowIfNull(delete);
            var b = DbBuilderPool<DbDeleteBuilder<T>>.Rent();
            b.Init(t.Db, t);
            try
            {
                delete(b);
                var values = DbParamValues.Rent();
                try
                {
                    var st = Delete(b, values);
                    return new DbSql(st, values) { TimeoutSeconds = b.Timeout, Declared = st.Version < 0, LogValues = t.Db.LogValues };
                }
                catch
                {
                    DbParamValues.Return(values);
                    throw;
                }
            }
            finally
            {
                b.Reset();
                DbBuilderPool<DbDeleteBuilder<T>>.Return(b);
            }
        }

        public static DbSql ToUpdateRowSql<T>(DbTable<T> t, T row, DbColumnSet columns)
        {
            var values = DbParamValues.Rent();
            try
            {
                var st = DbRowWrites.Statement(t, DbWriteKind.Update, ref row, columns, null, 1);
                DbRowWrites.Bind(st, ref row, values, 0);
                return new DbSql(st, values) { Declared = st.Version < 0, LogValues = t.Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(values);
                throw;
            }
        }

        public static DbSql ToRowWriteSql<T>(DbTable<T> t, T row, DbWriteKind kind, Action<IDbUpsert<T>> merge)
        {
            DbUpsertBuilder<T> ub = null;
            if (merge != null)
            {
                ub = new DbUpsertBuilder<T>();
                merge(ub);
            }
            var values = DbParamValues.Rent();
            try
            {
                var st = DbRowWrites.Statement(t, kind, ref row, default, ub, 1);
                DbRowWrites.Bind(st, ref row, values, 0);
                return new DbSql(st, values) { Declared = st.Version < 0, LogValues = t.Db.LogValues };
            }
            catch
            {
                DbParamValues.Return(values);
                throw;
            }
        }

        #endregion//Entry points of DbTable

        #region Shared

        /// <summary>
        /// The key version of a table: the adoption version, -1 while the table renders with its declared types
        /// </summary>
        internal static int KeyVersion(DbTable t) => t.State != null && t.State.Adopted ? t.Version : -1;

        static int Selection<T>(DbBuilderBase<T> b, DbTable<T> t, out String[] names)
        {
            if (b.Partitions != null)
            {
                names = b.Partitions;
                return t.Db.InternPartitionSelection(b.Partitions);
            }
            names = t.PartitionNames;
            return t.PartitionSelectionId;
        }

        static void WalkCommon<T>(DbShapeWalker w, DbBuilderBase<T> b)
        {
            w.Add((UInt64)b.Wheres.Count);
            foreach (var op in b.Wheres)
            {
                w.Add(op.Or ? 0x0Au : 0x0Bu);
                if (op.Lambda != null)
                    w.Lambda(op.Lambda);
                else
                    w.Add(b.Raws[op.Raw].Shape);
            }
            var hints = b.Hints;
            w.Add((UInt64)(hints?.Count ?? 0));
            if (hints != null)
                foreach (var h in hints)
                {
                    w.Add(h.Text);
                    w.Add((UInt64)h.Placement);
                }
        }


        /// <summary>
        /// Find (or build) the statement of a shape for this call, and bind the hole values
        /// </summary>
        static DbStatement Build<TStep>(Database db, DbDialect d, in DbTableKey key, int version, DbStatementKind kind, DbShapeWalker w, DbEvalContext eval, DbParamValues values,
            ref TStep translate) where TStep : struct, IDbTranslateStep
        {
            var cache = db.Statements;
            var staging = DbParamValues.Rent();
            try
            {
                var entry = cache.Get(d.Id, key, version, kind, w.Hash, w.Span, default, false) as DbShapeEntry;
                DbStatement st = null;
                UInt64 variant = 0;
                if (entry != null)
                {
                    var holes = entry.Holes;
                    for (var i = 0; i < holes.Count; ++i)
                    {
                        var h = holes[i];
                        h.Eval(eval, staging, i);
                        if (h.Sensitive)
                            variant = DbHash.Mix(DbHash.Mix(variant, (UInt64)i), h.Variant(staging, i, d));
                    }
                    entry.Variants.TryGetValue(variant, out st);
                }
                if (st == null)
                {
                    var ctx = new DbTranslateContext
                    {
                        Dialect = d,
                        Db = db,
                        Eval = eval,
                        Staging = staging,
                        Holes = entry != null ? new List<DbHoleSource>(entry.Holes) : new List<DbHoleSource>(),
                        Fresh = entry == null,
                    };
                    if (entry != null)
                        for (var i = 0; i < entry.Holes.Count; ++i)
                        {
                            ctx.Evaluated.Add(true);
                            ctx.HoleIndex.Add(-1);
                            ctx.HoleBucket.Add(1);
                        }
                    else
                    {
                        var map = new Dictionary<ConstantExpression, int>(ReferenceEqualityComparer.Instance);
                        var cs = w.Consts;
                        for (var i = 0; i < cs.Count; ++i)
                            map.TryAdd(cs[i], i);
                        ctx.ConstIndex = map;
                    }
                    st = translate.Translate(ctx);
                    var holeList = new DbHole[ctx.Holes.Count];
                    variant = 0;
                    for (var i = 0; i < holeList.Length; ++i)
                    {
                        var h = ctx.Holes[i];
                        while (ctx.Evaluated.Count <= i)
                        {
                            ctx.Evaluated.Add(false);
                            ctx.HoleIndex.Add(-1);
                            ctx.HoleBucket.Add(1);
                        }
                        ctx.EnsureEval(i);
                        if (h.Sensitive)
                            variant = DbHash.Mix(DbHash.Mix(variant, (UInt64)i), h.Variant(staging, i, d));
                        holeList[i] = new DbHole(h, i, ctx.HoleIndex[i], ctx.HoleBucket[i]);
                    }
                    st = Finish(st, holeList, ctx, version);
                    if (entry == null)
                    {
                        entry = new DbShapeEntry(ctx.Holes.ToArray());
                        entry = (DbShapeEntry)cache.Add(new DbStatementKey(d.Id, key, version, kind, w.Hash, w.Tokens.ToArray()), entry);
                    }
                    if (version >= 0)
                        st.SlotId = db.AllocSlot();
                    st = entry.Variants.GetOrAdd(variant, st);
                }
                var stHoles = st.Holes;
                for (var hi = 0; hi < stHoles.Count; ++hi)
                    stHoles[hi].Bind(staging, values);
                values.CheckComplete(st.Params.Count, st.Id);
                LastEntry = entry;
                return st;
            }
            finally
            {
                DbParamValues.Return(staging);
            }
        }

        /// <summary>
        /// The shape entry the last Build of this thread resolved to (read right after Build by the compiled query fast path)
        /// </summary>
        [ThreadStatic]
        static DbShapeEntry LastEntry;

        /// <summary>
        /// The compiled query fast path: a known shape entry, its constants and direct values (all fixed for a shared builder) are evaluated and
        /// bound without walking or hashing. Null = the variant isn't cached yet (the caller takes the full path).
        /// </summary>
        static DbStatement Hit(DbDialect d, DbFastShape f, DbParamValues direct, List<DbRawSql> raws, DbParamValues values)
        {
            var e = CachedEval ??= new DbEvalContext();
            e.Consts = f.Consts;
            e.Direct = direct;
            e.Raws = raws;
            var staging = DbParamValues.Rent();
            try
            {
                UInt64 variant = 0;
                var holes = f.Entry.Holes;
                for (var i = 0; i < holes.Count; ++i)
                {
                    var h = holes[i];
                    h.Eval(e, staging, i);
                    if (h.Sensitive)
                        variant = DbHash.Mix(DbHash.Mix(variant, (UInt64)i), h.Variant(staging, i, d));
                }
                if (!f.Entry.Variants.TryGetValue(variant, out var st))
                    return null;
                var stHoles = st.Holes;
                for (var hi = 0; hi < stHoles.Count; ++hi)
                    stHoles[hi].Bind(staging, values);
                values.CheckComplete(st.Params.Count, st.Id);
                return st;
            }
            finally
            {
                DbParamValues.Return(staging);
            }
        }

        /// <summary>
        /// The fast shape of a shared builder for these call options, null = not known yet
        /// </summary>
        static DbFastShape FindFast<T>(DbBuilderBase<T> b, DbDialect d, int version, int selId, int mode, LambdaExpression projection, DbTxMode txMode)
        {
            var all = b.FastShapes;
            if (all == null)
                return null;
            for (var i = 0; i < all.Length; ++i)
            {
                var f = all[i];
                if (f.Mode == mode && f.Version == version && f.SelId == selId && f.TxMode == txMode && ReferenceEquals(f.Projection, projection) && ReferenceEquals(f.Dialect, d))
                    return f;
            }
            return null;
        }

        /// <summary>
        /// Remember the shape a shared builder resolved to (at most 8 per builder: modes x tx modes x adoption versions in practice)
        /// </summary>
        static void AddFast<T>(DbBuilderBase<T> b, DbShapeWalker w, DbDialect d, int version, int selId, int mode, LambdaExpression projection, DbTxMode txMode)
        {
            var entry = LastEntry;
            LastEntry = null;
            var all = b.FastShapes;
            if (entry == null || (all != null && all.Length >= 8) || FindFast(b, d, version, selId, mode, projection, txMode) != null)
                return;
            var n = w.Consts.Count;
            var consts = new Object[n];
            Array.Copy(w.ConstValues(), consts, n);
            var f = new DbFastShape { Entry = entry, Consts = consts, Dialect = d, Version = version, SelId = selId, Mode = mode, Projection = projection, TxMode = txMode };
            var next = new DbFastShape[(all?.Length ?? 0) + 1];
            all?.CopyTo(next, 0);
            next[^1] = f;
            b.FastShapes = next;
        }

        /// <summary>
        /// The translation of a statement kind, called on a cache miss only (a struct: no closure per call)
        /// </summary>
        internal interface IDbTranslateStep
        {
            DbStatement Translate(DbTranslateContext ctx);
        }

        struct SelectStep<T> : IDbTranslateStep
        {
            public DbSelectBuilder<T> B;
            public DbSelectMode Mode;
            public LambdaExpression Projection;
            public DbTxMode TxMode;
            public String[] Parts;
            public DbStatement Translate(DbTranslateContext ctx) => TranslateSelect(ctx, B, Mode, Projection, TxMode, Parts);
        }

        struct UpdateStep<T> : IDbTranslateStep
        {
            public DbUpdateBuilder<T> B;
            public DbStatement Translate(DbTranslateContext ctx) => TranslateUpdate(ctx, B);
        }

        struct DeleteStep<T> : IDbTranslateStep
        {
            public DbDeleteBuilder<T> B;
            public DbStatement Translate(DbTranslateContext ctx) => TranslateDelete(ctx, B);
        }

        [ThreadStatic]
        static DbEvalContext CachedEval;

        /// <summary>
        /// The per thread evaluation context of a call (no allocation per call; valid until the next statement of the thread is built)
        /// </summary>
        static DbEvalContext Eval(DbShapeWalker w, DbParamValues direct, List<DbRawSql> raws)
        {
            var e = CachedEval ??= new DbEvalContext();
            e.Consts = w.ConstValues();
            e.Direct = direct;
            e.Raws = raws;
            return e;
        }

        static DbStatement Finish(DbStatement st, DbHole[] holes, DbTranslateContext ctx, int version)
        {
            bool[] sens = null;
            for (var i = 0; i < ctx.Sensitive.Count; ++i)
                if (ctx.Sensitive[i])
                    (sens ??= new bool[ctx.Sensitive.Count])[i] = true;
            return new DbStatement(st.Text, st.Kind, ctx.Params.ToArray(), st.Table, st.Id, 0, holes) { Dialect = st.Dialect, Sensitive = sens, Version = version, FixedColumns = true, SelectsPartitions = ctx.SelectsPartitions, Taggable = st.Taggable };
        }

        internal static DbStatement Render(DbDialect d, DbStatementKind kind, DbTableRef table, DbSelectModel select, DbWriteModel write, Database db)
        {
            var w = new DbSqlWriter(d, 512);
            try
            {
                if (select != null)
                    d.WriteSelect(ref w, select);
                else
                    d.WriteWrite(ref w, write);
                var text = w.ToText();
                var id = DbStatement.MakeId(kind, table, text);
                if (db.TagMode == DbTagMode.Id)
                {
                    var t = new DbSqlWriter(d, text.Length + id.Length + 8);
                    try
                    {
                        t.Append("/* ");
                        t.Append(id);
                        t.Append(" */ ");
                        t.Append(text);
                        text = t.ToText();
                    }
                    finally
                    {
                        t.Dispose();
                    }
                }
                return new DbStatement(text, kind, null, table, id, 0, null) { Dialect = d, FixedColumns = true, Taggable = db.TagMode == DbTagMode.Caller };
            }
            finally
            {
                w.Dispose();
            }
        }

        static DbExprNode And(DbExprNode a, DbExprNode b) => a == null ? b : b == null ? a : new DbBinaryNode { Op = DbBinaryOp.And, Left = a, Right = b, Type = new DbColumnType(DbTypeKind.Bool) };

        /// <summary>
        /// The where clause: stacked Where calls AND-ed, Or calls OR-ed with everything so far
        /// </summary>
        static DbExprNode Where<T>(DbExpressionTranslator tr, DbBuilderBase<T> b, DbTableDef def)
        {
            DbExprNode where = null;
            foreach (var op in b.Wheres)
            {
                var n = op.Lambda != null ? tr.Predicate(op.Lambda, def) : tr.Raw(op.Raw);
                if (op.Or && where != null)
                    where = new DbBinaryNode { Op = DbBinaryOp.Or, Left = where, Right = n, Type = new DbColumnType(DbTypeKind.Bool) };
                else
                    where = And(where, n);
            }
            // rule P: the JSON tests that are conjuncts of the WHERE render their indexable form
            if (where != null)
                DbExpressionTranslator.MarkJsonPositive(where);
            return where;
        }

        internal static DbColumnNode Col(DbColumnDef c, String alias = null) => new DbColumnNode { Column = c, Alias = alias, Type = c.Type };

        #endregion//Shared

        #region Select

        /// <summary>
        /// The statement of a select builder for this call (values bound into values)
        /// </summary>
        /// <param name="b">The recorded builder</param>
        /// <param name="mode">What the session method returns</param>
        /// <param name="projection">The projection (Project / Scalar), null = the row type's columns</param>
        /// <param name="txMode">The transaction mode the statement runs in (Locked: locking reads)</param>
        /// <param name="values">The parameter slots to fill</param>
        public static DbStatement Select<T>(DbSelectBuilder<T> b, DbSelectMode mode, LambdaExpression projection, DbTxMode txMode, DbParamValues values)
        {
            var t = b.Table;
            var db = t.Db;
            var d = db.Dialect;
            var selId = Selection(b, t, out var partNames);
            var version = KeyVersion(t);
            if (b.Shared && FindFast(b, d, version, selId, (int)mode, projection, txMode) is DbFastShape fast && Hit(d, fast, b.Direct, b.Raws, values) is DbStatement hit)
                return hit;
            var key = new DbTableKey(t.RowType, t.Schema, t.Name, selId, t.Def.Id);
            var w = DbShapeWalker.Rent();
            try
            {
                w.Add(0x53454C00UL | (UInt64)mode);
                w.Add((UInt64)b.LockMode | ((UInt64)txMode << 8) | (b.IsDistinct ? 1UL << 16 : 0) | (b.IsMerged ? 1UL << 17 : 0));
                w.Add((UInt64)(uint)(b.LimitSlot + 1) | ((UInt64)(uint)(b.SkipSlot + 1) << 32));
                w.Lambda(b.LimitArg);
                w.Lambda(b.SkipArg);
                WalkCommon(w, b);
                w.Lambda(b.ColumnsSel);
                w.Add((UInt64)b.Groups.Count);
                foreach (var g in b.Groups)
                    w.Lambda(g);
                w.Add((UInt64)b.Havings.Count);
                foreach (var h in b.Havings)
                    w.Lambda(h);
                w.Lambda(b.MergedConstant);
                w.Add((UInt64)b.Orders.Count);
                foreach (var o in b.Orders)
                {
                    w.Add(o.Desc ? 1UL : 2UL);
                    if (o.Key != null)
                        w.Lambda(o.Key);
                    else
                        w.Add(o.Name);
                }
                w.Lambda(projection);
                var eval = Eval(w, b.Direct, b.Raws);
                var step = new SelectStep<T> { B = b, Mode = mode, Projection = projection, TxMode = txMode, Parts = partNames };
                var st = Build(db, d, key, version, DbStatementKind.Select, w, eval, values, ref step);
                if (b.Shared)
                    AddFast(b, w, d, version, selId, (int)mode, projection, txMode);
                return st;
            }
            finally
            {
                w.Return();
            }
        }

        static DbStatement TranslateSelect<T>(DbTranslateContext ctx, DbSelectBuilder<T> b, DbSelectMode mode, LambdaExpression projection, DbTxMode txMode, String[] partNames)
        {
            var t = b.Table;
            var def = t.Def;
            var d = ctx.Dialect;
            var tr = new DbExpressionTranslator(ctx);
            var m = new DbSelectModel { Table = t.Ref, TableDef = def, Distinct = b.IsDistinct, Lock = b.LockMode, TxMode = txMode, Partitions = partNames, PartitionSelectionId = 0, Hints = b.Hints };
            ctx.SelectsPartitions = partNames != null && partNames.Length > 0;

            // select list (text order: first)
            List<DbExprNode> cols;
            List<Expression> projExprs = null;
            ParameterExpression projRow = null;
            switch (mode)
            {
                case DbSelectMode.Count:
                    cols = [new DbFunctionNode { Function = DbSqlFunction.Count, Args = Array.Empty<DbExprNode>(), Type = new DbColumnType(DbTypeKind.Int64) }];
                    break;
                case DbSelectMode.Exists:
                    m.SubQuery = DbSubQueryKind.Exists;
                    cols = null;
                    break;
                case DbSelectMode.Scalar:
                case DbSelectMode.Project:
                    if (projection == null)
                        throw new ArgumentNullException(nameof(projection));
                    projRow = projection.Parameters[0];
                    projExprs = ProjectionParts(projection.Body);
                    cols = new List<DbExprNode>(projExprs.Count);
                    tr.Push(projRow, def);
                    foreach (var e in projExprs)
                        cols.Add(DbExpressionTranslator.Stored(tr.Expr(e)));
                    tr.Pop();
                    break;
                default:
                    cols = RowColumns(tr, b, def, d);
                    break;
            }
            m.Columns = cols;
            m.Where = Where(tr, b, def);

            // group by (by ordinal of the select list when the expression is selected)
            if (b.Groups.Count > 0)
            {
                var g = new List<DbExprNode>();
                var terms = new List<DbExprNode>();
                foreach (var gl in b.Groups)
                    foreach (var ge in ProjectionParts(gl.Body))
                    {
                        var ord = -1;
                        if (projExprs != null)
                        {
                            for (var i = 0; i < projExprs.Count && ord < 0; ++i)
                                if (DbExpressionTranslator.Same(ge, projExprs[i], gl.Parameters[0], projRow))
                                    ord = i;
                        }
                        else if (cols != null)
                        {
                            tr.Push(gl.Parameters[0], def);
                            var probe = ge is MemberExpression ? DbExpressionTranslator.Stored(tr.Expr(ge)) as DbColumnNode : null;
                            tr.Pop();
                            if (probe != null)
                                for (var i = 0; i < cols.Count && ord < 0; ++i)
                                    if (cols[i] is DbColumnNode cn && cn.Column == probe.Column)
                                        ord = i;
                        }
                        if (ord >= 0)
                        {
                            g.Add(new DbLiteralNode { Value = ord + 1, Type = new DbColumnType(DbTypeKind.Int32) });
                            DbExpressionTranslator.RejectOpaque(cols[ord], ge);
                            terms.Add(cols[ord]);
                        }
                        else
                        {
                            tr.Push(gl.Parameters[0], def);
                            var e = DbExpressionTranslator.Stored(tr.Expr(ge));
                            tr.Pop();
                            DbExpressionTranslator.RejectOpaque(e, ge);
                            g.Add(e);
                            terms.Add(e);
                        }
                    }
                m.GroupBy = g;
                m.GroupByTerms = terms;
            }
            else if (mode == DbSelectMode.Project && cols != null && cols.Count > 1)
            {
                // ProjectAsync without GroupBy: plain (column, no aggregate) members are the group key when the projection has aggregates
                List<DbExprNode> g = null;
                List<DbExprNode> terms = null;
                var anyAggregate = false;
                for (var i = 0; i < cols.Count; ++i)
                {
                    var u = Usage(cols[i]);
                    if ((u & 2) != 0)
                        anyAggregate = true;
                    else if ((u & 1) != 0)
                    {
                        (g ??= new List<DbExprNode>()).Add(new DbLiteralNode { Value = i + 1, Type = new DbColumnType(DbTypeKind.Int32) });
                        (terms ??= new List<DbExprNode>()).Add(cols[i]);
                    }
                }
                if (anyAggregate && g != null)
                {
                    m.GroupBy = g;
                    m.GroupByTerms = terms;
                }
            }
            DbExprNode having = null;
            foreach (var h in b.Havings)
                having = And(having, tr.Predicate(h, def));
            m.Having = having;

            // order
            var paging = b.LimitSlot >= 0 || b.SkipSlot >= 0 || b.LimitArg != null || b.SkipArg != null;
            // only aggregates without GROUP BY: one result row, an ORDER BY of the query is meaningless (and an error on PostgreSql / SQL
            // Server: the ordered column is neither grouped nor aggregated), so it is not rendered
            var aggregateRow = m.GroupBy == null && cols != null && cols.Count > 0;
            if (aggregateRow)
                foreach (var c in cols)
                {
                    var u = Usage(c);
                    aggregateRow &= (u & 2) != 0 && (u & 1) == 0;
                }
            if (mode != DbSelectMode.Count)
            {
                var order = new List<(DbExprNode Term, bool Descending)>(b.Orders.Count + 1);
                foreach (var o in b.Orders)
                {
                    if (o.Key != null)
                        order.Add((DbExpressionTranslator.Stored(tr.Lambda(o.Key, def)), o.Desc));
                    else
                    {
                        var mem = def.Map.Find(o.Name);
                        var c = mem == null ? null : def.ByMember[mem.Index];
                        if (c == null)
                            throw new DbTranslationException(String.Concat("OrderBy(\"", o.Desc ? "-" : "", o.Name, "\"): ", o.Name, " is not a mapped member of ", def.RowType.Name), null, o.Name);
                        order.Add((Col(c), o.Desc));
                    }
                }
                if (paging && mode != DbSelectMode.Exists && (b.SkipSlot >= 0 || b.SkipArg != null) && b.Orders.Count == 0 && def.PrimaryKey.Count == 0)
                    throw new DbTranslationException(String.Concat("Skip on ", t.Ref.Quoted, " needs an OrderBy (stable pages)"), null);
                if (paging && mode != DbSelectMode.Exists && m.GroupBy != null)
                {
                    // grouped rows: a key column is neither grouped nor aggregated (ONLY_FULL_GROUP_BY / PostgreSql / SQL Server reject it in the
                    // ORDER BY); the grouped columns identify a row, they are the stable tie break
                    if (m.GroupByTerms != null)
                        foreach (var gt in m.GroupByTerms)
                        {
                            if (gt is not DbColumnNode gc)
                                continue;
                            var present = false;
                            foreach (var o in order)
                                present |= o.Term is DbColumnNode cn && cn.Column == gc.Column;
                            if (!present)
                                order.Add((gt, false));
                        }
                }
                else if (paging && mode != DbSelectMode.Exists && def.PrimaryKey.Count > 0)
                {
                    var last = order.Count > 0 ? order[^1].Term as DbColumnNode : null;
                    var lastIsKey = false;
                    if (last != null)
                        foreach (var k in def.PrimaryKey)
                            lastIsKey |= last.Column == k;
                    if (!lastIsKey)
                        foreach (var k in def.PrimaryKey)
                        {
                            var present = false;
                            foreach (var o in order)
                                present |= o.Term is DbColumnNode cn && cn.Column == k;
                            if (!present)
                                order.Add((Col(k), false));
                        }
                }
                foreach (var o in order)
                    DbExpressionTranslator.RejectOpaque(o.Term, null);
                if (order.Count > 0 && !aggregateRow)
                    m.OrderBy = order;
                // paging (LIMIT before OFFSET in the text)
                if (mode == DbSelectMode.First)
                    m.LimitLiteral = 1;
                else
                {
                    if (b.LimitSlot >= 0)
                        m.LimitParameter = tr.Direct(b.LimitSlot, typeof(int), new DbColumnType(DbTypeKind.Int32)).Index;
                    else if (b.LimitArg != null)
                        m.LimitParameter = ArgParameter(tr, b.LimitArg);
                    if (b.SkipSlot >= 0)
                        m.SkipParameter = tr.Direct(b.SkipSlot, typeof(long), new DbColumnType(DbTypeKind.Int64)).Index;
                    else if (b.SkipArg != null)
                        m.SkipParameter = ArgParameter(tr, b.SkipArg);
                }
            }
            return Render(d, DbStatementKind.Select, t.Ref, m, null, ctx.Db);
        }

        /// <summary>
        /// The parameter of a value read from the compiled query's arguments (Limit / Skip of a compiled select)
        /// </summary>
        static int ArgParameter(DbExpressionTranslator tr, LambdaExpression l)
            => tr.Expr(l.Body) is DbParameterNode p ? p.Index : throw new DbTranslationException(String.Concat("\"", l.ToString(), "\": a row limit / offset must be a value of the arguments"), l);

        /// <summary>
        /// What an expression node uses: 1 = a column (outside an aggregate), 2 = an aggregate function (sub queries are self contained: 0)
        /// </summary>
        static int Usage(DbExprNode n)
        {
            switch (n)
            {
                case null:
                    return 0;
                case DbColumnNode:
                    return 1;
                case DbFunctionNode f:
                    switch (f.Function)
                    {
                        case DbSqlFunction.Count:
                        case DbSqlFunction.CountDistinct:
                        case DbSqlFunction.Sum:
                        case DbSqlFunction.Min:
                        case DbSqlFunction.Max:
                        case DbSqlFunction.Avg:
                        case DbSqlFunction.AnyValue:
                            // a template call (a [DbFunction] body or an extern mapping: Function is left at its default, Count) is no aggregate
                            if (f.Template == null && f.TemplateText == null)
                                return 2;
                            break;
                    }
                    {
                        var u = 0;
                        if (f.Args != null)
                            foreach (var a in f.Args)
                                u |= Usage(a);
                        return u;
                    }
                case DbUnaryNode un:
                    return Usage(un.Operand);
                case DbBinaryNode bn:
                    return Usage(bn.Left) | Usage(bn.Right);
                case DbCaseNode cn:
                    {
                        var u = Usage(cn.Else);
                        foreach (var (when, then) in cn.Cases)
                            u |= Usage(when) | Usage(then);
                        return u;
                    }
                case DbCastNode cast:
                    return Usage(cast.Value);
                case DbConcatNode cc:
                    {
                        var u = 0;
                        foreach (var p in cc.Parts)
                            u |= Usage(p);
                        return u;
                    }
                case DbInListNode il:
                    return Usage(il.Value);
            }
            return 0;
        }

        /// <summary>
        /// The parts of a projection / group key body: new { a, b } / new X(a, b) { C = c } / a single expression
        /// </summary>
        internal static List<Expression> ProjectionParts(Expression body)
        {
            var l = new List<Expression>();
            switch (body)
            {
                case NewExpression ne when ne.Arguments.Count > 0:
                    l.AddRange(ne.Arguments);
                    break;
                case MemberInitExpression mi:
                    l.AddRange(mi.NewExpression.Arguments);
                    foreach (var bi in mi.Bindings)
                        if (bi is MemberAssignment ma)
                            l.Add(ma.Expression);
                    break;
                case UnaryExpression u when u.NodeType == ExpressionType.Convert && u.Type == typeof(Object):
                    return ProjectionParts(u.Operand);
                default:
                    l.Add(body);
                    break;
            }
            return l;
        }

        static List<DbExprNode> RowColumns<T>(DbExpressionTranslator tr, DbSelectBuilder<T> b, DbTableDef def, DbDialect d)
        {
            var set = b.ColumnsSel != null ? def.Map.ResolveSet(b.ColumnsSel) : def.Map.AllColumns;
            DbColumnSet grouped = default;
            DbColumnSet constant = default;
            if (b.IsMerged)
            {
                foreach (var g in b.Groups)
                    foreach (var e in ProjectionParts(g.Body))
                        if (def.Map.ResolveNode(e, g.Parameters[0]) is DbMember gm)
                            grouped = grouped.With(gm.Index);
                if (b.MergedConstant != null)
                    constant = def.Map.ResolveSet(b.MergedConstant);
            }
            var cols = new List<DbExprNode>(def.Columns.Count);
            foreach (var c in def.Columns)
            {
                var idx = c.Member.Index;
                if (!set.Contains(idx))
                    continue;
                if (!b.IsMerged || grouped.Contains(idx))
                {
                    cols.Add(Col(c));
                    continue;
                }
                if (constant.Contains(idx))
                {
                    cols.Add(new DbLiteralNode { Value = c.ClrDefault, Type = c.Type });
                    continue;
                }
                var w = new DbSqlWriter(d, 64);
                try
                {
                    d.MergeAggregate(ref w, new DbMergeColumn(c, c.Merge, c.MergeCompareColumn));
                    cols.Add(new DbRawNode { Sql = w.ToText(), Type = c.Type });
                }
                finally
                {
                    w.Dispose();
                }
            }
            return cols;
        }

        #endregion//Select

        #region Update / delete (set based)

        internal static void CheckWritable(DbTable t)
        {
            if (t.Role == DbTableRole.ReadOnly || (t.Db.Params?.ReadOnly ?? false))
                throw new DbStatementException(String.Concat("Table ", t.Ref.Quoted, " is read only: writes are rejected before anything is sent"), null, DbErrorKind.ReadOnly, null, null, t.Ref, null);
        }

        public static DbStatement Update<T>(DbUpdateBuilder<T> b, DbParamValues values)
        {
            var t = b.Table;
            CheckWritable(t);
            if (b.Sets.Count == 0)
                throw new DbUsageException(String.Concat("Update of ", t.Ref.Quoted, " sets nothing (call Set / Add)"), DbUsageRule.UpdateWithoutWhere);
            if (b.Wheres.Count == 0 && !b.All)
                throw new DbUsageException(String.Concat("Update of ", t.Ref.Quoted, " has no Where: call AllRows() to update every row"), DbUsageRule.UpdateWithoutWhere);
            var db = t.Db;
            var d = db.Dialect;
            var selId = Selection(b, t, out _);
            var version = KeyVersion(t);
            if (b.Shared && FindFast(b, d, version, selId, -1, null, DbTxMode.Default) is DbFastShape fast && Hit(d, fast, b.Direct, b.Raws, values) is DbStatement hit)
                return hit;
            var key = new DbTableKey(t.RowType, t.Schema, t.Name, selId, t.Def.Id);
            var w = DbShapeWalker.Rent();
            try
            {
                w.Add(0x55504400UL | (b.All ? 1UL : 0));
                w.Add((UInt64)(uint)(b.LimitSlot + 1));
                w.Add((UInt64)b.Sets.Count);
                foreach (var s in b.Sets)
                {
                    w.Add((UInt64)(uint)s.Kind | ((UInt64)(uint)(s.Slot + 1) << 8));
                    w.Lambda(s.Member);
                    w.Lambda(s.Value);
                }
                WalkCommon(w, b);
                var eval = Eval(w, b.Direct, b.Raws);
                var step = new UpdateStep<T> { B = b };
                var st = Build(db, d, key, version, DbStatementKind.Update, w, eval, values, ref step);
                if (b.Shared)
                    AddFast(b, w, d, version, selId, -1, null, DbTxMode.Default);
                return st;
            }
            finally
            {
                w.Return();
            }
        }

        /// <summary>
        /// Order assignments so that no expression reads a column assigned before it (MySql evaluates SET left to right)
        /// </summary>
        static List<int> AssignmentOrder(List<(DbMember Target, HashSet<DbMember> Reads)> sets)
        {
            var n = sets.Count;
            var done = new bool[n];
            var order = new List<int>(n);
            for (var k = 0; k < n; ++k)
            {
                var pick = -1;
                for (var i = 0; i < n && pick < 0; ++i)
                {
                    if (done[i])
                        continue;
                    var readByOther = false;
                    for (var j = 0; j < n && !readByOther; ++j)
                        if (j != i && !done[j] && sets[j].Reads != null && sets[j].Reads.Contains(sets[i].Target))
                            readByOther = true;
                    if (!readByOther)
                        pick = i;
                }
                if (pick < 0)
                    for (var i = 0; i < n && pick < 0; ++i)
                        if (!done[i])
                            pick = i;
                done[pick] = true;
                order.Add(pick);
            }
            return order;
        }

        static HashSet<DbMember> Reads(DbTypeMap map, LambdaExpression l)
        {
            if (l == null)
                return null;
            var r = new HashSet<DbMember>();
            var p = l.Parameters[0];
            void Visit(Expression e)
            {
                switch (e)
                {
                    case null:
                        return;
                    case MemberExpression me:
                        if (map.ResolveNode(me, p) is DbMember m)
                            r.Add(m);
                        else
                            Visit(me.Expression);
                        return;
                    case BinaryExpression be:
                        Visit(be.Left);
                        Visit(be.Right);
                        return;
                    case UnaryExpression ue:
                        Visit(ue.Operand);
                        return;
                    case MethodCallExpression mc:
                        Visit(mc.Object);
                        foreach (var a in mc.Arguments)
                            Visit(a);
                        return;
                    case ConditionalExpression ce:
                        Visit(ce.Test);
                        Visit(ce.IfTrue);
                        Visit(ce.IfFalse);
                        return;
                }
            }
            Visit(l.Body);
            return r;
        }

        static DbStatement TranslateUpdate<T>(DbTranslateContext ctx, DbUpdateBuilder<T> b)
        {
            var t = b.Table;
            var def = t.Def;
            var tr = new DbExpressionTranslator(ctx);
            // plain sets (kind 0 - 2) and JSON path sets (3: Set into a document, 4: Unset)
            var plain = new List<int>(b.Sets.Count);
            for (var i = 0; i < b.Sets.Count; ++i)
                if (b.Sets[i].Kind < 3)
                    plain.Add(i);
            var info = new List<(DbMember Target, HashSet<DbMember> Reads)>(plain.Count);
            foreach (var i in plain)
                info.Add((def.Map.Resolve(b.Sets[i].Member), b.Sets[i].Kind == 1 ? Reads(def.Map, b.Sets[i].Value) : null));
            var order = AssignmentOrder(info);
            var set = new List<(DbColumnRef Column, DbExprNode Value)>(b.Sets.Count);
            // JSON paths: ONE assignment per document column, the path sets applied in call order (each reads the result of the previous)
            List<(DbColumnDef Column, DbExprNode Doc)> docs = null;
            foreach (var s in b.Sets)
            {
                if (s.Kind < 3)
                    continue;
                var (c, path, type) = tr.JsonTarget(s.Member, def);
                foreach (var x in info)
                    if (x.Target.Index == c.Member.Index)
                        throw new DbUsageException(String.Concat("Update of ", t.Ref.Quoted, " sets ", c.Name, " and a path inside it: use one or the other"), DbUsageRule.UnknownColumn);
                docs ??= new List<(DbColumnDef, DbExprNode)>();
                var di = docs.FindIndex(d => ReferenceEquals(d.Column, c));
                var doc = di >= 0 ? docs[di].Doc : Col(c);
                DbExprNode node;
                if (s.Kind == 4)
                    node = new DbJsonNode { Op = DbJsonOp.Remove, Doc = doc, Path = path, Type = c.Type };
                else
                {
                    var kind = DbJsonPaths.KindOf(type);
                    var pt = kind switch
                    {
                        DbJsonScalar.Integer => new DbColumnType(DbTypeKind.Int64),
                        DbJsonScalar.Decimal => new DbColumnType(DbTypeKind.Decimal, 0, 38, 10),
                        DbJsonScalar.Double => new DbColumnType(DbTypeKind.Float64),
                        DbJsonScalar.Bool => new DbColumnType(DbTypeKind.Bool),
                        _ => new DbColumnType(DbTypeKind.Text),
                    };
                    var p = tr.Direct(s.Slot, b.Direct.TypeOf(s.Slot) ?? DbJsonPaths.ValueType(type), pt, c.Sensitive);
                    node = new DbJsonNode { Op = DbJsonOp.Set, Doc = doc, Path = path, Scalar = kind, Precision = 38, Scale = 10, Arg = p, Type = c.Type };
                }
                if (di >= 0)
                    docs[di] = (c, node);
                else
                    docs.Add((c, node));
            }
            if (docs != null)
                foreach (var (c, node) in docs)
                    set.Add((new DbColumnRef(c.Quoted ??= ctx.Dialect.Quote(c.Name), c.Member), node));
            foreach (var oi in order)
            {
                var i = plain[oi];
                var s = b.Sets[i];
                var m = info[oi].Target;
                var c = def.ByMember[m.Index];
                if (c.Computed != null || c.Identity)
                    throw new DbUsageException(String.Concat("Column ", c.Name, " of ", t.Ref.Quoted, " is ", c.Identity ? "an identity" : "computed", ": it can't be set"), DbUsageRule.UnknownColumn);
                var q = c.Quoted ??= ctx.Dialect.Quote(c.Name);
                DbExprNode v;
                switch (s.Kind)
                {
                    case 0:
                        v = tr.Direct(s.Slot, b.Direct.TypeOf(s.Slot) ?? m.Type, c.Type, c.Sensitive);
                        break;
                    case 1:
                        v = tr.SetValue(s.Value, def, c);
                        break;
                    default:
                        {
                            DbExprNode col = Col(c);
                            if (c.Nullable)
                                col = new DbFunctionNode { Function = DbSqlFunction.Coalesce, Args = [col, new DbLiteralNode { Value = 0, Type = c.Type }], Type = c.Type };
                            var p = tr.Direct(s.Slot, b.Direct.TypeOf(s.Slot) ?? m.Type, c.Type, c.Sensitive);
                            v = new DbBinaryNode { Op = DbBinaryOp.Add, Left = col, Right = p, Type = c.Type };
                            break;
                        }
                }
                set.Add((new DbColumnRef(q, m), v));
            }
            var model = new DbWriteModel { Kind = DbWriteKind.Update, Table = def, Set = set, Where = Where(tr, b, def), Returning = default };
            if (b.LimitSlot >= 0)
                model.LimitParameter = tr.Direct(b.LimitSlot, typeof(int), new DbColumnType(DbTypeKind.Int32)).Index;
            return Render(ctx.Dialect, DbStatementKind.Update, t.Ref, null, model, ctx.Db);
        }

        public static DbStatement Delete<T>(DbDeleteBuilder<T> b, DbParamValues values)
        {
            var t = b.Table;
            CheckWritable(t);
            if (b.Wheres.Count == 0 && !b.All && b.KeepN < 0)
                throw new DbUsageException(String.Concat("Delete from ", t.Ref.Quoted, " has no Where: call AllRows() to delete every row"), DbUsageRule.DeleteWithoutWhere);
            var db = t.Db;
            var d = db.Dialect;
            var selId = Selection(b, t, out _);
            var version = KeyVersion(t);
            if (b.Shared && FindFast(b, d, version, selId, -2, null, DbTxMode.Default) is DbFastShape fast && Hit(d, fast, b.Direct, b.Raws, values) is DbStatement hit)
                return hit;
            var key = new DbTableKey(t.RowType, t.Schema, t.Name, selId, t.Def.Id);
            var w = DbShapeWalker.Rent();
            try
            {
                w.Add(0x44454C00UL | (b.All ? 1UL : 0) | (b.KeepDesc ? 2UL : 0));
                w.Add((UInt64)(uint)(b.LimitSlot + 1) | ((UInt64)(uint)(b.KeepN + 1) << 32));
                w.Add((UInt64)b.Orders.Count);
                foreach (var o in b.Orders)
                {
                    w.Add(o.Desc ? 1UL : 2UL);
                    w.Lambda(o.Key);
                }
                w.Lambda(b.KeepOrder);
                w.Lambda(b.KeepGroup);
                WalkCommon(w, b);
                var eval = Eval(w, b.Direct, b.Raws);
                var step = new DeleteStep<T> { B = b };
                var st = Build(db, d, key, version, DbStatementKind.Delete, w, eval, values, ref step);
                if (b.Shared)
                    AddFast(b, w, d, version, selId, -2, null, DbTxMode.Default);
                return st;
            }
            finally
            {
                w.Return();
            }
        }

        static DbStatement TranslateDelete<T>(DbTranslateContext ctx, DbDeleteBuilder<T> b)
        {
            var t = b.Table;
            var def = t.Def;
            var tr = new DbExpressionTranslator(ctx);
            var model = new DbWriteModel { Kind = DbWriteKind.Delete, Table = def };
            if (b.KeepN >= 0)
            {
                if (def.PrimaryKey.Count == 0)
                    throw new DbUsageException(String.Concat("KeepFirst on ", t.Ref.Quoted, " needs a primary key"), DbUsageRule.DeleteWithoutWhere);
                // the ranked select: PARTITION BY, ORDER BY, then WHERE (text order)
                var group = b.KeepGroup != null ? DbExpressionTranslator.Stored(tr.Lambda(b.KeepGroup, def)) : null;
                var korder = new List<(DbExprNode, bool)> { (DbExpressionTranslator.Stored(tr.Lambda(b.KeepOrder, def)), b.KeepDesc) };
                model.Where = Where(tr, b, def);
                model.KeepFirst = (b.KeepN, korder, group);
                return Render(ctx.Dialect, DbStatementKind.Delete, t.Ref, null, model, ctx.Db);
            }
            model.Where = Where(tr, b, def);
            if (b.Orders.Count > 0)
            {
                var order = new List<(DbExprNode, bool)>(b.Orders.Count);
                foreach (var o in b.Orders)
                    order.Add((DbExpressionTranslator.Stored(tr.Lambda(o.Key, def)), o.Desc));
                model.Order = order;
            }
            if (b.LimitSlot >= 0)
                model.LimitParameter = tr.Direct(b.LimitSlot, typeof(int), new DbColumnType(DbTypeKind.Int32)).Index;
            return Render(ctx.Dialect, DbStatementKind.Delete, t.Ref, null, model, ctx.Db);
        }

        #endregion//Update / delete
    }
}
