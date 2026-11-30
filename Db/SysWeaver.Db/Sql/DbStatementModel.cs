using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// Provider neutral statement models: what the core decides (tables, columns, predicates as expression nodes, order, paging, locking,
    /// merge rules), never how it's spelled. A dialect renders a WHOLE statement from a model (DbDialect.WriteSelect / WriteInsert / ...).
    ///
    /// Why whole statements and not fragments: the fragment hooks of the first sketch (Limit, UpsertTail, Lock suffix) were shaped after MySql /
    /// PostgreSql. SQL Server puts TOP after SELECT, needs ORDER BY for OFFSET / FETCH, writes locks as table hints after the table name and
    /// upserts with MERGE; Oracle / SQLite differ again. With models, a new provider overrides whole statements where it must and inherits the
    /// standard rendering (DbStandardDialect) everywhere else: no core change for a new provider.
    /// The models are pooled, built once per statement shape (the result is cached as DbStatement), never per execution.
    /// </summary>
    public sealed class DbSelectModel
    {
        public DbTableRef Table { get; set; }
        /// <summary>
        /// The definition of the table (partitioning, columns) when the core has it: a partition selection on a server without a PARTITION
        /// clause is rendered from it (SQL Server: a range predicate on the partition column)
        /// </summary>
        public DbTableDef TableDef { get; set; }
        /// <summary>
        /// Selected columns / expressions (with aliases), null = the mapped columns of the row type
        /// </summary>
        public IReadOnlyList<DbExprNode> Columns { get; set; }
        public DbExprNode Where { get; set; }
        public IReadOnlyList<DbExprNode> GroupBy { get; set; }
        /// <summary>
        /// The GROUP BY terms as expressions, parallel to <see cref="GroupBy"/> (an ordinal literal there is the select list column here): for
        /// servers without GROUP BY ordinals (SQL Server re-renders the expression, same parameters). Null when the core built no group.
        /// </summary>
        public IReadOnlyList<DbExprNode> GroupByTerms { get; set; }
        public DbExprNode Having { get; set; }
        public IReadOnlyList<(DbExprNode Term, bool Descending)> OrderBy { get; set; }
        /// <summary>
        /// Parameter indices of the paging values (null = none). The core rejects Skip without OrderBy on EVERY provider (portable rule,
        /// SQL Server can't page without an order anyway), except where the order can't matter (ExistsAsync / CountAsync: "more than n rows?").
        /// The core appends the primary key as the last ORDER BY term whenever Skip / Limit is used, so pages are stable on every provider even
        /// when the ordered column has ties (case insensitive collations make "Ann" and "ann" equal).
        /// </summary>
        public int? LimitParameter { get; set; }
        public int? SkipParameter { get; set; }
        public bool Distinct { get; set; }
        public DbLockMode Lock { get; set; }
        /// <summary>
        /// The transaction mode the statement runs in (DbTxMode.Locked makes every select a locking read; the dialect renders it as a suffix
        /// or as table hints)
        /// </summary>
        public DbTxMode TxMode { get; set; }
        /// <summary>
        /// The explicitly selected partitions (null = none), by name
        /// </summary>
        public IReadOnlyList<String> Partitions { get; set; }
        /// <summary>
        /// The partition selection interned to an int id per Database (0 = none): part of the statement cache key instead of the names, so a
        /// selection costs one int compare and never allocates a key string per call
        /// </summary>
        public int PartitionSelectionId { get; set; }
        public int? TimeoutSeconds { get; set; }
        /// <summary>
        /// Provider hints for the active provider only (others dropped and reported once)
        /// </summary>
        public IReadOnlyList<DbHint> Hints { get; set; }
        /// <summary>
        /// Select used as EXISTS / scalar sub query / IN set
        /// </summary>
        public DbSubQueryKind SubQuery { get; set; }

        /// <summary>
        /// A LIMIT that is part of the shape (FirstOrDefault: LIMIT 1), null = none
        /// </summary>
        internal int? LimitLiteral { get; set; }

        /// <summary>
        /// The table to read is a child table / partition expression rendered by the dialect (PostgreSql partition selection)
        /// </summary>
        internal String Alias { get; set; }

#if DEBUG
        /// <summary>
        /// Debug only: the table and the clauses that are set
        /// </summary>
        public override String ToString() => String.Concat("SELECT ", SubQuery == DbSubQueryKind.None ? "" : SubQuery.ToString() + " ", Columns == null ? "*" : Columns.Count.ToString() + " cols", " FROM ", Table?.Quoted, Where == null ? "" : " WHERE", GroupBy == null ? "" : " GROUP BY", OrderBy == null ? "" : " ORDER BY", LimitParameter == null ? "" : " LIMIT", SkipParameter == null ? "" : " OFFSET", Lock == DbLockMode.None ? "" : " " + Lock.ToString());
#endif//DEBUG
    }

    public enum DbSubQueryKind
    {
        None,
        Exists,
        Scalar,
        InSet,
    }

    public sealed class DbWriteModel
    {
        /// <summary>
        /// The rows are in this (quoted) stage table instead of parameters (DbSession.Staged.cs)
        /// </summary>
        internal String Stage { get; set; }
        public DbWriteKind Kind { get; set; }
        public DbTableDef Table { get; set; }
        public DbColumnSet Columns { get; set; }
        /// <summary>
        /// Rows per statement (Statements strategy) or 0 for a set based statement / list parameters
        /// </summary>
        public int Rows { get; set; }
        /// <summary>
        /// Upsert: conflict target (the primary key unless IDbUpsert.OnConflict) and the merge rule per updated column
        /// </summary>
        public DbColumnSet ConflictTarget { get; set; }
        public IReadOnlyList<DbMergeColumn> Merges { get; set; }
        /// <summary>
        /// Columns to return (generated identity, RETURNING / OUTPUT), empty = none
        /// </summary>
        public DbColumnSet Returning { get; set; }
        /// <summary>
        /// Single row upsert: the dialect's inserted flag (DbDialect.UpsertInsertedFlag) is returned as the last RETURNING column
        /// </summary>
        public bool ReturnInserted { get; set; }
        /// <summary>
        /// Update / delete: SET expressions and the predicate, KeepFirst (n, order, group), Limit
        /// </summary>
        public IReadOnlyList<(DbColumnRef Column, DbExprNode Value)> Set { get; set; }
        public DbExprNode Where { get; set; }
        public (int N, IReadOnlyList<(DbExprNode Term, bool Descending)> Order, DbExprNode Group)? KeepFirst { get; set; }
        public int? LimitParameter { get; set; }
        /// <summary>
        /// The rows carry explicit identity values (dialect: SET IDENTITY_INSERT / setval / nothing)
        /// </summary>
        public bool ExplicitIdentity { get; set; }
        /// <summary>
        /// Set based writes from another table / select (bulk upsert from a staging table: INSERT ... SELECT / MERGE ... USING), null = VALUES rows
        /// </summary>
        public DbSelectModel Source { get; set; }
        /// <summary>
        /// Order of an update / delete with a limit (chunked deletes: "the oldest 10000"): MySql ORDER BY ... LIMIT, PostgreSql key sub select,
        /// SQL Server WITH c AS (SELECT TOP (n) ... ORDER BY ...) DELETE ...
        /// </summary>
        public IReadOnlyList<(DbExprNode Term, bool Descending)> Order { get; set; }

        /// <summary>
        /// Rows of an INSERT whose parameters are arrays (one per column: PostgreSql unnest), Rows is 0 then
        /// </summary>
        internal bool ListRows { get; set; }

#if DEBUG
        /// <summary>
        /// Debug only: kind, table, rows and the clauses that are set
        /// </summary>
        public override String ToString() => String.Concat(Kind.ToString(), " ", Table?.Ref?.Quoted, " rows ", Rows.ToString(), ListRows ? " (lists)" : "", Set == null ? "" : " SET " + Set.Count.ToString(), Where == null ? "" : " WHERE", KeepFirst == null ? "" : " KEEPFIRST", LimitParameter == null ? "" : " LIMIT", Merges == null ? "" : " merges " + Merges.Count.ToString());
#endif//DEBUG
    }

    /// <summary>
    /// The kind of a write: THE one write kind enum (statement models, write batches, diagnostics)
    /// </summary>
    public enum DbWriteKind
    {
        /// <summary>
        /// INSERT
        /// </summary>
        Insert,
        /// <summary>
        /// INSERT that skips rows whose key exists (MySql INSERT IGNORE after client side validation, PostgreSql ON CONFLICT DO NOTHING)
        /// </summary>
        InsertIgnore,
        /// <summary>
        /// INSERT or merge into the existing row ([DbMerge] semantics)
        /// </summary>
        Upsert,
        /// <summary>
        /// UPDATE (by key or set based)
        /// </summary>
        Update,
        /// <summary>
        /// DELETE (by key or set based)
        /// </summary>
        Delete,
    }

    /// <summary>
    /// The kind of an expression node: dialects switch on it in DbDialect.WriteExpression (no type tests)
    /// </summary>
    public enum DbExprKind : byte
    {
        /// <summary>
        /// A column of a table (DbColumnNode)
        /// </summary>
        Column,
        /// <summary>
        /// A parameter placeholder by index (DbParameterNode)
        /// </summary>
        Parameter,
        /// <summary>
        /// A constant that is part of the statement shape, ex: NULL, TRUE (DbLiteralNode)
        /// </summary>
        Literal,
        /// <summary>
        /// NOT, negation, bitwise NOT, IS [NOT] NULL (DbUnaryNode)
        /// </summary>
        Unary,
        /// <summary>
        /// Comparison, arithmetic, AND / OR, bitwise operators, LIKE (DbBinaryNode); Divide is rendered through DbDialect.Divide
        /// </summary>
        Binary,
        /// <summary>
        /// A Sql.* function or a DbFunctionDef template call (DbFunctionNode), rendered through DbDialect.Function / Predicate
        /// </summary>
        Function,
        /// <summary>
        /// CASE WHEN ... THEN ... ELSE ... END (DbCaseNode)
        /// </summary>
        Case,
        /// <summary>
        /// CAST to a column type (DbCastNode), rendered through DbDialect.CastTo
        /// </summary>
        Cast,
        /// <summary>
        /// String concatenation with C# NULL semantics (DbConcatNode), rendered through DbDialect.Concat
        /// </summary>
        Concat,
        /// <summary>
        /// value IN (list) (DbInListNode), rendered through DbDialect.InList
        /// </summary>
        InList,
        /// <summary>
        /// A sub query: EXISTS, a scalar sub select, an IN set (DbSubQueryNode)
        /// </summary>
        SubQuery,
        /// <summary>
        /// A raw SQL fragment with its parameters (Sql.Raw, raw predicates: DbRawNode)
        /// </summary>
        Raw,
        /// <summary>
        /// A path into a JSON document column (DbJsonNode, _docs/09_Json.md), rendered through DbDialect.Json
        /// </summary>
        Json,
    }

    /// <summary>
    /// A node of a translated expression. The translator builds them (once per statement shape), dialects render them through
    /// DbDialect.WriteExpression by switching on <see cref="Kind"/>. Nodes are immutable and hold no per call values: values are parameters (indices).
    /// </summary>
    public abstract class DbExprNode
    {
        /// <summary>
        /// The node kind (each kind has exactly one concrete class)
        /// </summary>
        public abstract DbExprKind Kind { get; }

        /// <summary>
        /// The provider neutral type of the value this node produces (for casts, parameters and comparisons with adopted columns)
        /// </summary>
        public DbColumnType Type { get; init; }

        /// <summary>
        /// Always rendered in parentheses (a predicate the translator expanded, ex: IsNullOrEmpty)
        /// </summary>
        internal bool Grouped { get; init; }

#if DEBUG
        /// <summary>
        /// Debug only: a provider neutral pseudo SQL text of the node tree (parameters as @index)
        /// </summary>
        public override String ToString() => DbExprText.Of(this);
#endif//DEBUG
    }

    /// <summary>
    /// Provider neutral text of expression nodes (debug output only)
    /// </summary>
    internal static class DbExprText
    {
        public static String Of(DbExprNode n)
        {
            var sb = new System.Text.StringBuilder();
            Write(sb, n);
            return sb.ToString();
        }

        static void List(System.Text.StringBuilder sb, IReadOnlyList<DbExprNode> l)
        {
            if (l == null)
                return;
            for (var i = 0; i < l.Count; ++i)
            {
                if (i > 0)
                    sb.Append(", ");
                Write(sb, l[i]);
            }
        }

        static void Write(System.Text.StringBuilder sb, DbExprNode n)
        {
            switch (n)
            {
                case null:
                    sb.Append("null");
                    return;
                case DbColumnNode c:
                    sb.Append(c.Alias == null ? "" : c.Alias + ".").Append('[').Append(c.Column?.Name).Append(']');
                    return;
                case DbParameterNode p:
                    sb.Append('@').Append(p.Index);
                    return;
                case DbLiteralNode l:
                    sb.Append(l.Value == null ? "NULL" : l.Value is String s ? "'" + s + "'" : l.Value.ToString());
                    return;
                case DbUnaryNode u:
                    sb.Append(u.Op.ToString()).Append('(');
                    Write(sb, u.Operand);
                    sb.Append(')');
                    return;
                case DbBinaryNode b:
                    sb.Append('(');
                    Write(sb, b.Left);
                    sb.Append(' ').Append(b.Op.ToString()).Append(' ');
                    Write(sb, b.Right);
                    sb.Append(')');
                    return;
                case DbFunctionNode f:
                    sb.Append(f.TemplateText ?? f.Function.ToString()).Append('(');
                    List(sb, f.Args);
                    sb.Append(')');
                    return;
                case DbInListNode i:
                    Write(sb, i.Value);
                    sb.Append(i.Not ? " NOT IN " : " IN ").Append(i.Empty ? "()" : String.Concat("(@", i.FirstParameter.ToString(), " x", i.Count.ToString(), i.Json ? " json" : "", ")"));
                    return;
                case DbRawNode r:
                    sb.Append("RAW(").Append(r.Sql).Append(')');
                    return;
                case DbSubQueryNode q:
                    sb.Append(q.Not ? "NOT " : "").Append(q.Select.SubQuery.ToString()).Append("(SELECT ... FROM ").Append(q.Select.Table?.Quoted).Append(')');
                    return;
                case DbCaseNode k:
                    sb.Append("CASE");
                    foreach (var (when, then) in k.Cases)
                    {
                        sb.Append(" WHEN ");
                        Write(sb, when);
                        sb.Append(" THEN ");
                        Write(sb, then);
                    }
                    sb.Append(" ELSE ");
                    Write(sb, k.Else);
                    sb.Append(" END");
                    return;
                case DbCastNode x:
                    sb.Append("CAST(");
                    Write(sb, x.Value);
                    sb.Append(" AS ").Append(x.Type.ToText()).Append(')');
                    return;
                case DbConcatNode cc:
                    sb.Append("CONCAT(");
                    List(sb, cc.Parts);
                    sb.Append(')');
                    return;
            }
            sb.Append(n.Kind.ToString());
        }
    }

    /// <summary>
    /// A column, optionally qualified with an alias (sub queries, self joins)
    /// </summary>
    public sealed class DbColumnNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Column;
        /// <summary>
        /// The column definition (its name and adopted type)
        /// </summary>
        public DbColumnDef Column { get; init; }
        /// <summary>
        /// Table alias, null = unqualified
        /// </summary>
        public String Alias { get; init; }
        /// <summary>
        /// The table definition (only set for the columns of Sql.Match / Sql.MatchRank: the dialect needs the index and the key)
        /// </summary>
        internal DbTableDef Table { get; init; }
    }

    /// <summary>
    /// A parameter placeholder (the value lives in DbParamValues at Index)
    /// </summary>
    public sealed class DbParameterNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Parameter;
        /// <summary>
        /// The parameter index in the statement
        /// </summary>
        public int Index { get; init; }
    }

    /// <summary>
    /// A literal that is part of the shape (NULL, TRUE / FALSE, constants that never vary per call)
    /// </summary>
    public sealed class DbLiteralNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Literal;
        /// <summary>
        /// The value (null = SQL NULL), rendered with DbDialect.Literal
        /// </summary>
        public Object Value { get; init; }
    }

    /// <summary>
    /// Unary operators
    /// </summary>
    public enum DbUnaryOp : byte
    {
        /// <summary>NOT x</summary>
        Not,
        /// <summary>-x</summary>
        Negate,
        /// <summary>~x</summary>
        BitNot,
        /// <summary>x IS NULL</summary>
        IsNull,
        /// <summary>x IS NOT NULL</summary>
        IsNotNull,
    }

    /// <summary>
    /// A unary operator applied to an operand
    /// </summary>
    public sealed class DbUnaryNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Unary;
        /// <summary>
        /// The operator
        /// </summary>
        public DbUnaryOp Op { get; init; }
        /// <summary>
        /// The operand
        /// </summary>
        public DbExprNode Operand { get; init; }
    }

    /// <summary>
    /// Binary operators
    /// </summary>
    public enum DbBinaryOp : byte
    {
        /// <summary>=</summary>
        Equal,
        /// <summary>&lt;&gt;</summary>
        NotEqual,
        /// <summary>&lt;</summary>
        Less,
        /// <summary>&lt;=</summary>
        LessOrEqual,
        /// <summary>&gt;</summary>
        Greater,
        /// <summary>&gt;=</summary>
        GreaterOrEqual,
        /// <summary>AND</summary>
        And,
        /// <summary>OR</summary>
        Or,
        /// <summary>+</summary>
        Add,
        /// <summary>-</summary>
        Subtract,
        /// <summary>*</summary>
        Multiply,
        /// <summary>/ with C# semantics (rendered by DbDialect.Divide)</summary>
        Divide,
        /// <summary>% (MOD)</summary>
        Modulo,
        /// <summary>&amp;</summary>
        BitAnd,
        /// <summary>|</summary>
        BitOr,
        /// <summary>^ (XOR)</summary>
        BitXor,
        /// <summary>LIKE with an escaped pattern (ESCAPE '!')</summary>
        Like,
    }

    /// <summary>
    /// A binary operator
    /// </summary>
    public sealed class DbBinaryNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Binary;
        /// <summary>
        /// The operator
        /// </summary>
        public DbBinaryOp Op { get; init; }
        /// <summary>
        /// Left operand
        /// </summary>
        public DbExprNode Left { get; init; }
        /// <summary>
        /// Right operand
        /// </summary>
        public DbExprNode Right { get; init; }
        /// <summary>
        /// Division of two integer operands (C# truncation), see DbDialect.Divide
        /// </summary>
        public bool Integer { get; init; }
    }

    /// <summary>
    /// A function call: a Sql.* marker (Function) or a custom template (Template != null)
    /// </summary>
    public sealed class DbFunctionNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Function;
        /// <summary>
        /// The function (ignored when Template is set)
        /// </summary>
        public DbSqlFunction Function { get; init; }
        /// <summary>
        /// A DbFunctionDef call (Sql.Call), null for built in functions
        /// </summary>
        public DbFunctionDef Template { get; init; }
        /// <summary>
        /// The template text of the active provider ({0}..{n} = the arguments), resolved by the translator
        /// </summary>
        internal String TemplateText { get; init; }
        /// <summary>
        /// True for predicate style functions (Match, Regex, Like): rendered through DbDialect.Predicate
        /// </summary>
        public bool IsPredicate { get; init; }
        /// <summary>
        /// The arguments
        /// </summary>
        public IReadOnlyList<DbExprNode> Args { get; init; }
    }

    /// <summary>
    /// CASE WHEN c1 THEN v1 [WHEN ...] ELSE e END
    /// </summary>
    public sealed class DbCaseNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Case;
        /// <summary>
        /// The WHEN / THEN pairs in order
        /// </summary>
        public IReadOnlyList<(DbExprNode When, DbExprNode Then)> Cases { get; init; }
        /// <summary>
        /// The ELSE value (null = ELSE NULL)
        /// </summary>
        public DbExprNode Else { get; init; }
    }

    /// <summary>
    /// CAST(value AS type), rendered through DbDialect.CastTo
    /// </summary>
    public sealed class DbCastNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Cast;
        /// <summary>
        /// The value to convert (the target type is <see cref="DbExprNode.Type"/>)
        /// </summary>
        public DbExprNode Value { get; init; }
    }

    /// <summary>
    /// String concatenation (C# semantics: NULL parts are empty), rendered through DbDialect.Concat
    /// </summary>
    public sealed class DbConcatNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Concat;
        /// <summary>
        /// The parts in order
        /// </summary>
        public IReadOnlyList<DbExprNode> Parts { get; init; }
    }

    /// <summary>
    /// value [NOT] IN (list): Count parameters starting at FirstParameter (bucketed list / one array / one JSON parameter, per dialect)
    /// </summary>
    public sealed class DbInListNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.InList;
        /// <summary>
        /// The tested value
        /// </summary>
        public DbExprNode Value { get; init; }
        /// <summary>
        /// Index of the first list parameter
        /// </summary>
        public int FirstParameter { get; init; }
        /// <summary>
        /// Number of list parameters (after bucketing)
        /// </summary>
        public int Count { get; init; }
        /// <summary>
        /// NOT IN
        /// </summary>
        public bool Not { get; init; }
        /// <summary>
        /// The list is empty: rendered as a constant FALSE (TRUE for NOT IN), never "IN (NULL)"
        /// </summary>
        public bool Empty { get; init; }

        /// <summary>
        /// The list is ONE parameter holding a JSON array (MySql above DbCapabilities.MaxInListItems values)
        /// </summary>
        internal bool Json { get; init; }
    }

    /// <summary>
    /// A sub query (Sql.Exists / Sql.Count(table, ...) and the other correlated aggregates)
    /// </summary>
    public sealed class DbSubQueryNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.SubQuery;
        /// <summary>
        /// The select (its SubQuery kind says how it's used)
        /// </summary>
        public DbSelectModel Select { get; init; }
        /// <summary>
        /// NOT EXISTS / NOT IN
        /// </summary>
        public bool Not { get; init; }
    }

    /// <summary>
    /// Raw SQL text (Sql.Raw, raw predicates), parameters already allocated
    /// </summary>
    public sealed class DbRawNode : DbExprNode
    {
        /// <inheritdoc/>
        public override DbExprKind Kind => DbExprKind.Raw;
        /// <summary>
        /// The SQL text with the dialect's placeholders
        /// </summary>
        public String Sql { get; init; }

        /// <summary>
        /// A column argument of a full text function (DbSqlFunction.Match / MatchPrefixes / MatchRank) given as raw SQL (TableData over a
        /// DbDynTable, no table definition): the table of the column, null otherwise. Dialects whose full text search is a separate object
        /// (SQLite: the FTS5 table of the index) find it from this and <see cref="FullTextIndex"/>.
        /// </summary>
        public DbTableRef FullTextTable { get; init; }

        /// <summary>
        /// With <see cref="FullTextTable"/>: the name of the full text index the column belongs to
        /// </summary>
        public String FullTextIndex { get; init; }
    }
}

namespace SysWeaver.Db
{
    /// <summary>
    /// A provider hint: rendered only for its provider, at its placement (others are skipped and reported once)
    /// </summary>
    public readonly record struct DbHint(String Provider, String Text, DbHintPlacement Placement);

    public enum DbHintPlacement
    {
        /// <summary>
        /// After the table (MySql FORCE INDEX (...), SQL Server WITH (INDEX(...)))
        /// </summary>
        Table,
        /// <summary>
        /// For the whole statement (MySql /*+ ... */ after SELECT, PostgreSql SET LOCAL before it, SQL Server OPTION (...) at the end)
        /// </summary>
        Query,
    }
}
