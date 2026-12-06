using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// The standard SQL rendering of whole statements from the fragment hooks: SELECT ... FROM ... WHERE ... GROUP BY ... ORDER BY ... {Limit} {Lock},
    /// INSERT ... VALUES ... {UpsertTail} {returning}, UPDATE ... SET ... WHERE, DELETE ... (KeepFirst as a ROW_NUMBER join / key sub select).
    /// MySql and PostgreSql derive from it and only implement fragments. A provider with another statement shape derives from DbDialect directly
    /// (or from this class and overrides only WriteSelect / WriteWrite).
    /// </summary>
    /// <remarks>
    /// Lifetime and thread safety: as <see cref="DbDialect"/> (immutable, thread safe, one per capability profile). The provider author implements
    /// only the fragments below (LIMIT, IN list, upsert tail, lock, partition selection, identity strategy) plus the identifier / type / DDL members
    /// of <see cref="DbDialect"/>; the statement layout, grouping, KeepFirst and parameter order are shared, so MySql and PostgreSql render the
    /// same shapes and the golden SQL tests (14_Contributing.md) exist once per fragment, not once per statement.
    /// Where MySql and PostgreSql need a different statement SHAPE (INSERT IGNORE vs ON CONFLICT DO NOTHING, UPDATE / DELETE ... LIMIT vs a key sub
    /// select, the KeepFirst join vs IN, query hints before / inside the SELECT, multi row inserts as unnest arrays) the standard rendering
    /// asks small internal switches the two dialects set.
    /// </remarks>
    public abstract partial class DbStandardDialect : DbDialect
    {
        /// <summary>
        /// For derived dialects (MySql, PostgreSql, ...).
        /// </summary>
        /// <param name="caps">The capability profile this dialect renders for</param>
        protected DbStandardDialect(DbCapabilities caps) : base(caps) { }

        #region Shape switches (internal: the core's own dialects)

        /// <summary>
        /// UPDATE / DELETE support ORDER BY ... LIMIT natively (MySql); else a key sub select (PostgreSql)
        /// </summary>
        internal virtual bool NativeWriteLimit => false;

        /// <summary>
        /// KeepFirst deletes join the ranked keys (MySql: a sub select on the deleted table is not allowed); else a key IN (...) (PostgreSql)
        /// </summary>
        internal virtual bool DeleteJoin => false;

        /// <summary>
        /// Insert ignore is a keyword (MySql INSERT IGNORE); else a tail (ON CONFLICT DO NOTHING)
        /// </summary>
        internal virtual bool InsertIgnoreKeyword => false;

        /// <summary>
        /// Write the query hints before the statement (before = true, PostgreSql SET LOCAL ...;) or inside the SELECT (before = false, MySql /*+ */)
        /// </summary>
        internal virtual void QueryHints(ref DbSqlWriter w, IReadOnlyList<DbHint> hints, bool before) { }

        /// <summary>
        /// The tail of an upsert, with the whole model (the conflict target): calls the public UpsertTail by default
        /// </summary>
        internal virtual void UpsertTail(ref DbSqlWriter w, DbWriteModel write) => UpsertTail(ref w, write.Table, write.Merges);

        /// <summary>
        /// The rows of a multi row insert with list parameters (one array per column, PostgreSql unnest)
        /// </summary>
        internal virtual void ListRows(ref DbSqlWriter w, DbWriteModel write) => throw new NotSupportedException(String.Concat(GetType().Name, " has no list parameter rows"));

        /// <summary>
        /// The tail of an INSERT that skips existing keys (when it is not a keyword)
        /// </summary>
        internal virtual void InsertIgnoreTail(ref DbSqlWriter w, DbWriteModel write) => w.Append(" ON CONFLICT DO NOTHING");

        #endregion//Shape switches

        /// <summary>
        /// Standard SELECT: <c>SELECT list FROM table [partition] [hints] WHERE .. GROUP BY .. HAVING .. ORDER BY .. [paging] [lock]</c>.
        /// The Exists form renders <c>SELECT EXISTS(SELECT 1 FROM ...)</c>.
        /// </summary>
        public override void WriteSelect(ref DbSqlWriter w, DbSelectModel select)
        {
            ArgumentNullException.ThrowIfNull(select);
            if (select.Hints != null)
                QueryHints(ref w, select.Hints, true);
            if (select.SubQuery == DbSubQueryKind.Exists)
            {
                w.Append("SELECT EXISTS(");
                WriteSelectCore(ref w, select, true);
                w.Append(')');
                return;
            }
            WriteSelectCore(ref w, select, false);
        }

        internal override void WriteSubSelect(ref DbSqlWriter w, DbSelectModel select) => WriteSelectCore(ref w, select, true);

        void WriteSelectCore(ref DbSqlWriter w, DbSelectModel m, bool nested)
        {
            w.Append("SELECT ");
            if (!nested && m.Hints != null)
                QueryHints(ref w, m.Hints, false);
            if (m.Distinct)
                w.Append("DISTINCT ");
            if (m.SubQuery == DbSubQueryKind.Exists)
                w.Append('1');
            else
                WriteList(ref w, m.Columns);
            w.Append(" FROM ");
            if (m.Partitions != null && m.Partitions.Count > 0)
                PartitionSelection(ref w, m.Table, m.TableDef, ToArray(m.Partitions));
            else
                w.Table(m.Table);
            if (m.Alias != null)
            {
                w.Append(' ');
                w.Append(m.Alias);
            }
            if (m.Hints != null)
                foreach (var h in m.Hints)
                    if (h.Placement == DbHintPlacement.Table)
                    {
                        w.Append(' ');
                        w.Append(h.Text);
                    }
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            if (m.GroupBy != null && m.GroupBy.Count > 0)
            {
                w.Append(" GROUP BY ");
                WriteList(ref w, m.GroupBy);
            }
            if (m.Having != null)
            {
                w.Append(" HAVING ");
                WritePredicate(ref w, m.Having);
            }
            WriteOrder(ref w, m.OrderBy);
            if (m.LimitLiteral != null)
            {
                w.Append(" LIMIT ");
                w.Append(m.LimitLiteral.Value);
            }
            else if (m.LimitParameter != null || m.SkipParameter != null)
            {
                w.Append(' ');
                Limit(ref w, m.LimitParameter, m.SkipParameter);
            }
            var lockMode = m.Lock;
            if (lockMode == DbLockMode.None && m.TxMode == DbTxMode.Locked && m.SubQuery == DbSubQueryKind.None)
                lockMode = DbLockMode.ForUpdate;
            if (lockMode != DbLockMode.None && !nested)
            {
                w.Append(' ');
                Lock(ref w, lockMode);
            }
        }

        static String[] ToArray(IReadOnlyList<String> l)
        {
            if (l is String[] a)
                return a;
            var r = new String[l.Count];
            for (var i = 0; i < r.Length; ++i)
                r[i] = l[i];
            return r;
        }

        void WriteList(ref DbSqlWriter w, IReadOnlyList<DbExprNode> nodes)
        {
            for (var i = 0; i < nodes.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                WriteExpression(ref w, nodes[i]);
            }
        }

        void WriteOrder(ref DbSqlWriter w, IReadOnlyList<(DbExprNode Term, bool Descending)> order)
        {
            if (order == null || order.Count == 0)
                return;
            w.Append(" ORDER BY ");
            for (var i = 0; i < order.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                OrderTerm(ref w, new DbExprArg(order[i].Term), order[i].Descending, ArgWriter);
            }
        }

        void WriteColumnList(ref DbSqlWriter w, DbTableDef t, in DbColumnSet cols, String prefix)
        {
            var first = true;
            foreach (var c in t.Columns)
            {
                if (!cols.Contains(c.Member.Index))
                    continue;
                if (!first)
                    w.Append(", ");
                first = false;
                if (prefix != null)
                    w.Append(prefix);
                QuoteIdentifier(ref w, c.Name.AsSpan());
            }
        }

        void WriteKeyList(ref DbSqlWriter w, DbTableDef t, String prefix)
        {
            var pk = t.PrimaryKey;
            for (var i = 0; i < pk.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                if (prefix != null)
                    w.Append(prefix);
                QuoteIdentifier(ref w, pk[i].Name.AsSpan());
            }
        }

        /// <summary>
        /// Standard INSERT / UPDATE / DELETE / upsert / KeepFirst rendering from the fragments.
        /// </summary>
        public override void WriteWrite(ref DbSqlWriter w, DbWriteModel write)
        {
            ArgumentNullException.ThrowIfNull(write);
            switch (write.Kind)
            {
                case DbWriteKind.Insert:
                case DbWriteKind.InsertIgnore:
                case DbWriteKind.Upsert:
                    WriteInsert(ref w, write);
                    return;
                case DbWriteKind.Update:
                    WriteUpdate(ref w, write);
                    return;
                case DbWriteKind.Delete:
                    WriteDelete(ref w, write);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(write), write.Kind, "Unknown write kind");
        }

        void WriteInsert(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            w.Append(m.Kind == DbWriteKind.InsertIgnore && InsertIgnoreKeyword ? "INSERT IGNORE INTO " : "INSERT INTO ");
            w.Table(t.Ref);
            w.Append(" (");
            WriteColumnList(ref w, t, m.Columns, null);
            w.Append(')');
            if (m.Source != null)
            {
                w.Append(' ');
                WriteSelect(ref w, m.Source);
            }
            else if (m.ListRows)
            {
                w.Append(' ');
                ListRows(ref w, m);
            }
            else
            {
                w.Append(" VALUES ");
                var n = m.Columns.Count;
                var rows = Math.Max(1, m.Rows);
                var p = 0;
                for (var r = 0; r < rows; ++r)
                {
                    if (r > 0)
                        w.Append(", ");
                    w.Append('(');
                    for (var i = 0; i < n; ++i)
                    {
                        if (i > 0)
                            w.Append(", ");
                        Parameter(ref w, p++);
                    }
                    w.Append(')');
                }
            }
            if (m.Kind == DbWriteKind.Upsert)
                UpsertTail(ref w, m);
            else if (m.Kind == DbWriteKind.InsertIgnore && !InsertIgnoreKeyword)
                InsertIgnoreTail(ref w, m);
            if (!m.Returning.IsEmpty || m.ReturnInserted)
            {
                w.Append(" RETURNING ");
                if (!m.Returning.IsEmpty)
                {
                    WriteColumnList(ref w, t, m.Returning, null);
                    if (m.ReturnInserted)
                        w.Append(", ");
                }
                if (m.ReturnInserted)
                    w.Append(UpsertInsertedFlag);
            }
        }

        void WriteSet(ref DbSqlWriter w, DbWriteModel m)
        {
            var s = m.Set;
            for (var i = 0; i < s.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append(s[i].Column.Quoted);
                w.Append(" = ");
                WriteExpression(ref w, s[i].Value);
            }
        }

        /// <summary>
        /// WHERE (pk) IN (SELECT pk FROM t WHERE .. ORDER BY .. LIMIT ..): the key sub select of writes with a limit
        /// </summary>
        void WriteKeySubSelect(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            w.Append(" WHERE ");
            var multi = t.PrimaryKey.Count != 1;
            if (multi)
                w.Append('(');
            WriteKeyList(ref w, t, null);
            if (multi)
                w.Append(')');
            w.Append(" IN (SELECT ");
            WriteKeyList(ref w, t, null);
            w.Append(" FROM ");
            w.Table(t.Ref);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            WriteOrder(ref w, m.Order);
            w.Append(' ');
            Limit(ref w, m.LimitParameter, null);
            w.Append(')');
        }

        void WriteUpdate(ref DbSqlWriter w, DbWriteModel m)
        {
            w.Append("UPDATE ");
            w.Table(m.Table.Ref);
            w.Append(" SET ");
            WriteSet(ref w, m);
            if (m.LimitParameter != null && !NativeWriteLimit && m.Table.PrimaryKey.Count > 0)
            {
                WriteKeySubSelect(ref w, m);
                return;
            }
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            if (m.LimitParameter != null)
            {
                WriteOrder(ref w, m.Order);
                w.Append(' ');
                Limit(ref w, m.LimitParameter, null);
            }
        }

        void WriteDelete(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            if (m.KeepFirst != null)
            {
                WriteKeepFirst(ref w, m);
                return;
            }
            w.Append("DELETE FROM ");
            w.Table(t.Ref);
            if (m.LimitParameter != null && !NativeWriteLimit && t.PrimaryKey.Count > 0)
            {
                WriteKeySubSelect(ref w, m);
                return;
            }
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
            if (m.LimitParameter != null)
            {
                WriteOrder(ref w, m.Order);
                w.Append(' ');
                Limit(ref w, m.LimitParameter, null);
            }
        }

        void WriteRanked(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            var k = m.KeepFirst.Value;
            // a server known to lack window functions (MySql 5.7, MariaDB before 10.2): a usage error before anything is sent
            if (!Caps.WindowFunctions && Caps.ServerVersion != null)
                throw new DbUsageException(String.Concat("KeepFirst is not supported by this server (", Caps.ServerVersion.ToString(), "): it needs window functions (ROW_NUMBER)"), DbUsageRule.NotSupportedByProvider);
            w.Append("SELECT ");
            WriteKeyList(ref w, t, null);
            w.Append(", ROW_NUMBER() OVER (");
            if (k.Group != null)
            {
                w.Append("PARTITION BY ");
                WriteExpression(ref w, k.Group);
                w.Append(' ');
            }
            w.Append("ORDER BY ");
            for (var i = 0; i < k.Order.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                OrderTerm(ref w, new DbExprArg(k.Order[i].Term), k.Order[i].Descending, ArgWriter);
            }
            KeepFirstTieBreak(ref w, t, k.Order);
            w.Append(") AS rn FROM ");
            w.Table(t.Ref);
            if (m.Where != null)
            {
                w.Append(" WHERE ");
                WritePredicate(ref w, m.Where);
            }
        }

        /// <summary>
        /// KeepFirst: the primary key columns the order doesn't name are appended (ascending), so rows that tie on the order rank the same
        /// way on every run and every server (the kept rows are deterministic)
        /// </summary>
        protected void KeepFirstTieBreak(ref DbSqlWriter w, DbTableDef t, IReadOnlyList<(DbExprNode Term, bool Descending)> order)
        {
            foreach (var pk in t.PrimaryKey)
            {
                var named = false;
                foreach (var (term, _) in order)
                    if (term is DbColumnNode c && c.Column.Name == pk.Name)
                    {
                        named = true;
                        break;
                    }
                if (named)
                    continue;
                w.Append(", ");
                QuoteIdentifier(ref w, pk.Name.AsSpan());
            }
        }

        void WriteKeepFirst(ref DbSqlWriter w, DbWriteModel m)
        {
            var t = m.Table;
            var n = m.KeepFirst.Value.N;
            if (DeleteJoin)
            {
                // DELETE b FROM t b JOIN (SELECT pk, ROW_NUMBER() OVER (...) AS rn FROM t WHERE ...) r ON b.pk = r.pk WHERE r.rn > n
                w.Append("DELETE b FROM ");
                w.Table(t.Ref);
                w.Append(" b JOIN (");
                WriteRanked(ref w, m);
                w.Append(") r ON ");
                var pk = t.PrimaryKey;
                for (var i = 0; i < pk.Count; ++i)
                {
                    if (i > 0)
                        w.Append(" AND ");
                    w.Append("b.");
                    QuoteIdentifier(ref w, pk[i].Name.AsSpan());
                    w.Append(" = r.");
                    QuoteIdentifier(ref w, pk[i].Name.AsSpan());
                }
                w.Append(" WHERE r.rn > ");
                w.Append(n);
                return;
            }
            // DELETE FROM t WHERE (pk) IN (SELECT pk FROM (SELECT pk, ROW_NUMBER() OVER (...) AS rn FROM t WHERE ...) r WHERE r.rn > n)
            w.Append("DELETE FROM ");
            w.Table(t.Ref);
            w.Append(" WHERE (");
            WriteKeyList(ref w, t, null);
            w.Append(") IN (SELECT ");
            WriteKeyList(ref w, t, null);
            w.Append(" FROM (");
            WriteRanked(ref w, m);
            w.Append(") r WHERE r.rn > ");
            w.Append(n);
            w.Append(')');
        }

        // The fragments the standard rendering is built from (abstract here: MySql / PostgreSql implement them; DbDialect has throwing defaults
        // so a dialect rendering whole statements itself never has to implement them)

        /// <inheritdoc/>
        public abstract override void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter);
        /// <inheritdoc/>
        public abstract override void InList(ref DbSqlWriter w, int firstParameter, int count, bool not);
        /// <inheritdoc/>
        public abstract override void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges);
        /// <inheritdoc/>
        public abstract override void Lock(ref DbSqlWriter w, DbLockMode mode);
        /// <inheritdoc/>
        public abstract override void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions);
        /// <inheritdoc/>
        public abstract override DbIdentityStrategy IdentityStrategy { get; }
    }
}
