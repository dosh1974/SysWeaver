using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// The per statement translation state: the single parameter counter (shared with sub queries), the holes (ordinal = DFS order of the
    /// translation, reused from the cached shape when the shape exists), the staged hole values of this call and the parameter infos.
    /// </summary>
    internal sealed class DbTranslateContext
    {
        public DbDialect Dialect;
        public Database Db;
        public DbEvalContext Eval;
        public DbParamValues Staging;
        public Dictionary<ConstantExpression, int> ConstIndex;
        public List<DbHoleSource> Holes;
        public bool Fresh;
        public readonly List<bool> Evaluated = new();
        public readonly List<int> HoleIndex = new();
        public readonly List<int> HoleBucket = new();
        public readonly List<DbParamInfo> Params = new();
        public readonly List<bool> Sensitive = new();
        public int NextOrdinal;
        public int NextParam;
        public int NextAlias;
        /// <summary>
        /// The statement selects named partitions (copied to DbStatement.SelectsPartitions)
        /// </summary>
        public bool SelectsPartitions;

        /// <summary>
        /// The hole of the next ordinal (reused from the cached shape, or created)
        /// </summary>
        public int Hole(Func<DbHoleSource> make)
        {
            var ord = NextOrdinal++;
            if (ord >= Holes.Count)
            {
                if (!Fresh)
                    throw new InvalidOperationException("The statement shape produced more holes than its cached shape (internal error)");
                Holes.Add(make());
            }
            while (Evaluated.Count <= ord)
            {
                Evaluated.Add(false);
                HoleIndex.Add(-1);
                HoleBucket.Add(1);
            }
            return ord;
        }

        public void EnsureEval(int ord)
        {
            if (Evaluated[ord])
                return;
            Holes[ord].Eval(Eval, Staging, ord);
            Evaluated[ord] = true;
        }

        /// <summary>
        /// The variant code of a sensitive hole for this call (evaluates it)
        /// </summary>
        public UInt64 Probe(int ord)
        {
            EnsureEval(ord);
            return Holes[ord].Variant(Staging, ord, Dialect);
        }

        /// <summary>
        /// Allocate the next parameter for a hole
        /// </summary>
        public DbParameterNode Param(int ord, Type clr, in DbColumnType type, bool sensitive)
        {
            var idx = NextParam++;
            HoleIndex[ord] = idx;
            HoleBucket[ord] = 1;
            AddInfo(clr, type, sensitive);
            return new DbParameterNode { Index = idx, Type = type };
        }

        public void AddInfo(Type clr, in DbColumnType type, bool sensitive)
        {
            Params.Add(new DbParamInfo(Dialect.Placeholder(Params.Count), clr, type));
            Sensitive.Add(sensitive);
        }

        /// <summary>
        /// Compile an extractor of a parameterless (row independent) expression over the call's constants
        /// </summary>
        public Func<Object[], TV> Compile<TV>(Expression e)
        {
            if (e is ConstantExpression ce && ConstIndex.TryGetValue(ce, out var k))
                return c => (TV)c[k];
            var p = Expression.Parameter(typeof(Object[]), "c");
            var body = new ConstReplacer(ConstIndex, p).Visit(e);
            if (body.Type != typeof(TV))
                body = Expression.Convert(body, typeof(TV));
            return Expression.Lambda<Func<Object[], TV>>(body, p).Compile();
        }

        sealed class ConstReplacer : ExpressionVisitor
        {
            readonly Dictionary<ConstantExpression, int> Map;
            readonly ParameterExpression P;

            public ConstReplacer(Dictionary<ConstantExpression, int> map, ParameterExpression p)
            {
                Map = map;
                P = p;
            }

            protected override Expression VisitConstant(ConstantExpression node)
            {
                if (!Map.TryGetValue(node, out var k))
                    return node;
                return Expression.Convert(Expression.ArrayIndex(P, Expression.Constant(k)), node.Type);
            }
        }
    }

    /// <summary>
    /// A table scope of the translation: the lambda parameter of a row, its definition and alias (sub queries)
    /// </summary>
    internal sealed class DbScope
    {
        public ParameterExpression Row;
        public DbTableDef Def;
        public String Alias;
        public int Depth;
    }

    /// <summary>
    /// Translates recorded builder expressions to expression nodes (DbExprNode). The translator is the ONLY parameter allocator: every
    /// DbParameterNode gets the next index of the statement's single counter (DbTranslateContext, shared with sub queries), in the order the
    /// nodes appear in the text (the shape builder translates the clauses in text order).
    ///
    /// Node support (others throw DbTranslationException naming the node and the expression):
    ///   Binary: == != (null aware: a null literal or a null captured value renders IS [NOT] NULL), &lt; &lt;= &gt; &gt;= (a constant on the left is moved right,
    ///           the operator flipped), &amp;&amp; ||, + - * / %, &amp; | ^ (logical on bools), ?? (COALESCE)
    ///   Unary: ! (NOT (...), NOT col, NOT IN), Convert (enum / nullable / widening, transparent), - (negation), ~
    ///   Member: mapped column (through views / interfaces / base classes), captured value (a hole), DateTime parts, string.Length,
    ///           Nullable.HasValue (IS NOT NULL) / .Value
    ///   Call: Contains (collections -> IN, string -> LIKE), StartsWith, EndsWith, string.IsNullOrEmpty, Equals, Sql.*; any call that doesn't
    ///         depend on the row is evaluated client side (a hole). C# 14 first class spans: array.Contains(x) binds to
    ///         MemoryExtensions.Contains(ReadOnlySpan, x) with an implicit array -> span conversion: recognized as IN like Enumerable.Contains.
    ///   Conditional: CASE WHEN
    ///   Constant: a parameter (a hole)
    /// </summary>
    internal sealed partial class DbExpressionTranslator
    {
        readonly DbTranslateContext C;
        readonly DbDialect D;
        readonly List<DbScope> Scopes = new(2);
        readonly Dictionary<Expression, bool> RowFree = new(ReferenceEqualityComparer.Instance);
        int Depth;

        public DbExpressionTranslator(DbTranslateContext c)
        {
            C = c;
            D = c.Dialect;
        }

        static DbTranslationException Unsupported(Expression e, String what, String hint = null)
            => new DbTranslationException(String.Concat("\"", e?.ToString(), "\": ", what, " can't be translated to SQL", hint == null ? "" : String.Concat(" (", hint, ")")), e);

        /// <summary>
        /// Push the row scope of a lambda (its first parameter is a row of def)
        /// </summary>
        public void Push(ParameterExpression row, DbTableDef def, String alias = null) => Scopes.Add(new DbScope { Row = row, Def = def, Alias = alias, Depth = Depth });

        public void Pop() => Scopes.RemoveAt(Scopes.Count - 1);

        /// <summary>
        /// Translate the body of a lambda of the main table
        /// </summary>
        public DbExprNode Lambda(LambdaExpression l, DbTableDef def)
        {
            Push(l.Parameters[0], def);
            try
            {
                return Expr(l.Body);
            }
            finally
            {
                Pop();
            }
        }

        /// <summary>
        /// A predicate (bool) lambda
        /// </summary>
        public DbExprNode Predicate(LambdaExpression l, DbTableDef def) => Lambda(l, def);

        DbScope ScopeOf(ParameterExpression p)
        {
            for (var i = Scopes.Count - 1; i >= 0; --i)
                if (Scopes[i].Row == p)
                    return Scopes[i];
            return null;
        }

        #region Row dependency

        /// <summary>
        /// True when the expression doesn't read a row and has no Sql marker: it is evaluated client side (a hole)
        /// </summary>
        public bool IsRowFree(Expression e)
        {
            if (e == null)
                return true;
            if (RowFree.TryGetValue(e, out var r))
                return r;
            r = ComputeRowFree(e);
            RowFree[e] = r;
            return r;
        }

        bool ComputeRowFree(Expression e)
        {
            switch (e)
            {
                case ConstantExpression:
                case DefaultExpression:
                    return true;
                case ParameterExpression p:
                    return ScopeOf(p) == null && !IsAnyRow(p);
                case MemberExpression m:
                    return IsRowFree(m.Expression);
                case UnaryExpression u:
                    return IsRowFree(u.Operand);
                case BinaryExpression b:
                    if (NoHoist != null && NoHoist.Contains(b))
                        return false;
                    return IsRowFree(b.Left) && IsRowFree(b.Right);
                case MethodCallExpression c:
                    if (c.Method.DeclaringType == typeof(Sql))
                    {
                        // the allow list: deterministic Sql.* functions with a C# implementation (aggregates, sub queries, UtcNow ... are rendered)
                        if (!IsClientEvaluable(c.Method))
                            return false;
                        foreach (var a in c.Arguments)
                            if (!IsRowFree(a))
                                return false;
                        return true;
                    }
                    {
                        // extern mappings and nondeterministic [DbFunction]s are never computed in C#
                        var fi = DbFunctionRegistry.Get(c.Method);
                        if (fi != null && (fi.Extern || !fi.Deterministic || fi.Error != null))
                            return false;
                    }
                    if (!IsRowFree(c.Object))
                        return false;
                    foreach (var a in c.Arguments)
                        if (!IsRowFree(a))
                            return false;
                    return true;
                case ConditionalExpression c:
                    return IsRowFree(c.Test) && IsRowFree(c.IfTrue) && IsRowFree(c.IfFalse);
                case NewExpression n:
                    foreach (var a in n.Arguments)
                        if (!IsRowFree(a))
                            return false;
                    return true;
                case NewArrayExpression na:
                    foreach (var a in na.Expressions)
                        if (!IsRowFree(a))
                            return false;
                    return true;
                case MemberInitExpression mi:
                    if (!IsRowFree(mi.NewExpression))
                        return false;
                    foreach (var b in mi.Bindings)
                        if (b is MemberAssignment ma && !IsRowFree(ma.Expression))
                            return false;
                    return true;
                case ListInitExpression li:
                    if (!IsRowFree(li.NewExpression))
                        return false;
                    foreach (var i in li.Initializers)
                        foreach (var a in i.Arguments)
                            if (!IsRowFree(a))
                                return false;
                    return true;
                case LambdaExpression l:
                    return IsRowFree(l.Body);
                case TypeBinaryExpression tb:
                    return IsRowFree(tb.Expression);
                case InvocationExpression iv:
                    if (!IsRowFree(iv.Expression))
                        return false;
                    foreach (var a in iv.Arguments)
                        if (!IsRowFree(a))
                            return false;
                    return true;
                case IndexExpression ix:
                    if (!IsRowFree(ix.Object))
                        return false;
                    foreach (var a in ix.Arguments)
                        if (!IsRowFree(a))
                            return false;
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Parameters of lambdas nested in row free code are row free; only the scope rows are rows
        /// </summary>
        bool IsAnyRow(ParameterExpression p) => p == JsonElement && p != null;

        #endregion//Row dependency

        #region Holes

        static readonly MethodInfo ValueHoleMethod = typeof(DbExpressionTranslator).GetMethod(nameof(MakeValueHole), BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly MethodInfo ListHoleMethod = typeof(DbExpressionTranslator).GetMethod(nameof(MakeListHole), BindingFlags.NonPublic | BindingFlags.Instance);

        DbHoleSource MakeValueHole<TV>(Expression e, bool nullSensitive) => new DbExprHole<TV>(C.Compile<TV>(e), nullSensitive);

        DbHoleSource MakeListHole<TE>(Expression e) => new DbCollectionHole<TE>(C.Compile<IEnumerable<TE>>(e), D);

        static bool CanBeNull(Type t) => !t.IsValueType || Nullable.GetUnderlyingType(t) != null;

        static Expression StripConvert(Expression e)
        {
            while (e != null && (e.NodeType == ExpressionType.Convert || e.NodeType == ExpressionType.ConvertChecked) && ((UnaryExpression)e).Method == null)
                e = ((UnaryExpression)e).Operand;
            return e;
        }

        static bool IsNullLiteral(Expression e)
        {
            e = StripConvert(e);
            return e is ConstantExpression c && c.Value == null;
        }

        /// <summary>
        /// A captured value / computed expression as a parameter (typed as the compared column when known)
        /// </summary>
        DbExprNode ValueHole(Expression e, DbColumnNode column) => ValueHole(e, column, null);

        /// <summary>
        /// A captured value as a parameter of an explicit type (null = the compared column's, else the value's)
        /// </summary>
        DbExprNode ValueHole(Expression e, DbColumnNode column, DbColumnType? explicitType)
        {
            if (TryBodyLiteral(e, out var lit))
                return lit;
            e = Guarded(e);
            var t = e.Type;
            var ord = C.Hole(() => (DbHoleSource)ValueHoleMethod.MakeGenericMethod(t).Invoke(this, [e, false]));
            var type = explicitType ?? column?.Type ?? DbMapping.OfClr(t);
            return C.Param(ord, t, type, column?.Column?.Sensitive ?? false);
        }

        /// <summary>
        /// A direct value of the builder (Limit, Skip, Set) as a parameter
        /// </summary>
        public DbParameterNode Direct(int slot, Type type, in DbColumnType dbType, bool sensitive = false)
        {
            var ord = C.Hole(() => new DbDirectHole(slot, type));
            return C.Param(ord, type, dbType, sensitive);
        }

        /// <summary>
        /// A raw SQL piece of the builder (Where($"...")): its parameters follow the counter
        /// </summary>
        public DbExprNode Raw(int piece)
        {
            var raw = C.Eval.Raws[piece];
            var ord = C.Hole(() => new DbRawHole(piece));
            var first = C.NextParam;
            C.HoleIndex[ord] = raw.ParamCount == 0 ? -1 : first;
            C.HoleBucket[ord] = raw.ParamCount;
            for (var i = 0; i < raw.ParamCount; ++i)
            {
                var t = raw.Values.TypeOf(i) ?? typeof(Object);
                C.AddInfo(t, DbMapping.OfClr(t), false);
            }
            C.NextParam += raw.ParamCount;
            return new DbRawNode { Sql = raw.Text(first), Type = new DbColumnType(DbTypeKind.Bool) };
        }

        #endregion//Holes

        #region Expressions

        /// <summary>
        /// Translate an expression of the current scopes
        /// </summary>
        public DbExprNode Expr(Expression e)
        {
            if (IsRowFree(e))
                return ValueHole(e, null);
            switch (e.NodeType)
            {
                case ExpressionType.Convert:
                case ExpressionType.ConvertChecked:
                case ExpressionType.TypeAs:
                    {
                        var u = (UnaryExpression)e;
                        if (u.Method != null && !(u.Method.Name is "op_Implicit" or "op_Explicit" && (u.Type == typeof(decimal) || u.Type == typeof(decimal?) || u.Operand.Type == typeof(decimal) || u.Operand.Type == typeof(decimal?))))
                            throw Unsupported(e, "the conversion " + u.Method.Name);
                        if (InExpansion > 0 && IsFloating(u.Operand.Type) && IsIntegerType(u.Type))
                        {
                            // (long)x truncates toward zero like C# (a bare cast rounds on both servers)
                            return new DbFunctionNode { Function = DbSqlFunction.ToLong, Args = [Expr(u.Operand)], Type = DbMapping.OfClr(u.Type) };
                        }
                        var inner = Expr(u.Operand);
                        // a char used as a number (C# compares and computes chars by their code: (int)x.C): a char code column as its code
                        if (IsChar(u.Operand.Type) && !IsChar(u.Type) && Stored(inner) is DbColumnNode { Column.Stored: DbStoredForm.CharCode } code)
                            return code;
                        return inner;
                    }
                case ExpressionType.LeftShift:
                    return Shift((BinaryExpression)e, DbSqlFunction.ShiftLeft);
                case ExpressionType.RightShift:
                    return Shift((BinaryExpression)e, DbSqlFunction.ShiftRight);
                case ExpressionType.Quote:
                    return Expr(((UnaryExpression)e).Operand);
                case ExpressionType.Not:
                    return Not((UnaryExpression)e);
                case ExpressionType.Negate:
                case ExpressionType.NegateChecked:
                    return new DbUnaryNode { Op = DbUnaryOp.Negate, Operand = Expr(((UnaryExpression)e).Operand), Type = DbMapping.OfClr(e.Type) };
                case ExpressionType.OnesComplement:
                    return new DbFunctionNode { Function = DbSqlFunction.BitNot, Args = [Expr(((UnaryExpression)e).Operand)], Type = DbMapping.OfClr(e.Type) };
                case ExpressionType.AndAlso:
                    return Logic((BinaryExpression)e, DbBinaryOp.And);
                case ExpressionType.OrElse:
                    return Logic((BinaryExpression)e, DbBinaryOp.Or);
                case ExpressionType.And:
                    return IsBool(e.Type) ? Logic((BinaryExpression)e, DbBinaryOp.And) : Bits((BinaryExpression)e, DbSqlFunction.BitAnd);
                case ExpressionType.Or:
                    return IsBool(e.Type) ? Logic((BinaryExpression)e, DbBinaryOp.Or) : Bits((BinaryExpression)e, DbSqlFunction.BitOr);
                case ExpressionType.ExclusiveOr:
                    return IsBool(e.Type) ? Compare((BinaryExpression)e, DbBinaryOp.NotEqual) : Bits((BinaryExpression)e, DbSqlFunction.BitXor);
                case ExpressionType.Equal:
                    return Compare((BinaryExpression)e, DbBinaryOp.Equal);
                case ExpressionType.NotEqual:
                    return Compare((BinaryExpression)e, DbBinaryOp.NotEqual);
                case ExpressionType.LessThan:
                    return Compare((BinaryExpression)e, DbBinaryOp.Less);
                case ExpressionType.LessThanOrEqual:
                    return Compare((BinaryExpression)e, DbBinaryOp.LessOrEqual);
                case ExpressionType.GreaterThan:
                    return Compare((BinaryExpression)e, DbBinaryOp.Greater);
                case ExpressionType.GreaterThanOrEqual:
                    return Compare((BinaryExpression)e, DbBinaryOp.GreaterOrEqual);
                case ExpressionType.Add:
                case ExpressionType.AddChecked:
                    {
                        var b = (BinaryExpression)e;
                        if (b.Type == typeof(String))
                            return Concat(b);
                        return Arith(b, DbBinaryOp.Add);
                    }
                case ExpressionType.Subtract:
                case ExpressionType.SubtractChecked:
                    return Arith((BinaryExpression)e, DbBinaryOp.Subtract);
                case ExpressionType.Multiply:
                case ExpressionType.MultiplyChecked:
                    return Arith((BinaryExpression)e, DbBinaryOp.Multiply);
                case ExpressionType.Divide:
                    return Arith((BinaryExpression)e, DbBinaryOp.Divide);
                case ExpressionType.Modulo:
                    return Arith((BinaryExpression)e, DbBinaryOp.Modulo);
                case ExpressionType.Coalesce:
                    {
                        var b = (BinaryExpression)e;
                        var l = Expr(b.Left);
                        return new DbFunctionNode { Function = DbSqlFunction.Coalesce, Args = [l, Expr(b.Right)], Type = l.Type };
                    }
                case ExpressionType.Conditional:
                    {
                        var c = (ConditionalExpression)e;
                        if (InExpansion > 0)
                            return GuardedConditional(c);
                        var then = Expr(c.IfTrue);
                        return new DbCaseNode { Cases = [(Expr(c.Test), then)], Else = Expr(c.IfFalse), Type = then.Type };
                    }
                case ExpressionType.Default:
                    return DefaultLiteral(e.Type);
                case ExpressionType.MemberAccess:
                    return Member((MemberExpression)e);
                case ExpressionType.Call:
                    return Call((MethodCallExpression)e);
                case ExpressionType.Parameter:
                    if (JsonElement != null && e == JsonElement && TryJsonRef(e, out var je))
                        return JsonScalar(je, e);
                    throw Unsupported(e, "the whole row as a value", "use its members");
            }
            throw Unsupported(e, String.Concat("the ", e.NodeType.ToString(), " node"));
        }

        static bool IsBool(Type t) => t == typeof(bool) || t == typeof(bool?);

        DbExprNode Logic(BinaryExpression b, DbBinaryOp op)
        {
            var left = Expr(b.Left);
            DbExprNode right;
            if (InExpansion > 0 && (b.NodeType == ExpressionType.AndAlso || b.NodeType == ExpressionType.OrElse) && IsRowFree(b.Left) && b.Left.Type == typeof(bool))
            {
                // C# short circuits: values hoisted from the right side are computed only when the left side lets C# get there
                Guards.Add(b.NodeType == ExpressionType.AndAlso ? b.Left : Expression.Not(b.Left));
                try
                {
                    right = Expr(b.Right);
                }
                finally
                {
                    Guards.RemoveAt(Guards.Count - 1);
                }
            }
            else
                right = Expr(b.Right);
            return new DbBinaryNode { Op = op, Left = left, Right = right, Type = new DbColumnType(DbTypeKind.Bool) };
        }

        DbExprNode Not(UnaryExpression u)
        {
            if (!IsBool(u.Type))     // ~x of an integer (the C# compiler emits Not): signed 64 bit on every server
                return new DbFunctionNode { Function = DbSqlFunction.BitNot, Args = [Expr(u.Operand)], Type = DbMapping.OfClr(u.Type) };
            var o = StripConvert(u.Operand);
            if (o is MemberExpression m && m.Member.Name == "HasValue" && m.Expression != null && Nullable.GetUnderlyingType(m.Expression.Type) != null)
                return new DbUnaryNode { Op = DbUnaryOp.IsNull, Operand = Expr(m.Expression), Type = new DbColumnType(DbTypeKind.Bool) };
            var n = Expr(u.Operand);
            if (n is DbInListNode l)
                return new DbInListNode { Value = l.Value, FirstParameter = l.FirstParameter, Count = l.Count, Not = !l.Not, Empty = l.Empty, Json = l.Json, Type = l.Type };
            if (n is DbSubQueryNode s)
                return new DbSubQueryNode { Select = s.Select, Not = !s.Not, Type = s.Type };
            return new DbUnaryNode { Op = DbUnaryOp.Not, Operand = n, Type = new DbColumnType(DbTypeKind.Bool) };
        }

        static DbBinaryOp Flip(DbBinaryOp op) => op switch
        {
            DbBinaryOp.Less => DbBinaryOp.Greater,
            DbBinaryOp.LessOrEqual => DbBinaryOp.GreaterOrEqual,
            DbBinaryOp.Greater => DbBinaryOp.Less,
            DbBinaryOp.GreaterOrEqual => DbBinaryOp.LessOrEqual,
            _ => op,
        };

        DbExprNode Compare(BinaryExpression b, DbBinaryOp op)
        {
            var l = b.Left;
            var r = b.Right;
            if (IsRowFree(l) && !IsRowFree(r))
            {
                (l, r) = (r, l);
                op = Flip(op);
            }
            var eq = op == DbBinaryOp.Equal || op == DbBinaryOp.NotEqual;
            if (eq && IsNullLiteral(l) && !IsNullLiteral(r))
                (l, r) = (r, l);
            if (eq && IsNullLiteral(r))
                return new DbUnaryNode { Op = op == DbBinaryOp.Equal ? DbUnaryOp.IsNull : DbUnaryOp.IsNotNull, Operand = Stored(Expr(l)), Type = new DbColumnType(DbTypeKind.Bool) };
            if (InExpansion > 0)
                return ExpansionCompare(l, r, op);
            var left = Expr(l);
            DbExprNode right;
            if (IsRowFree(r))
            {
                // a column in a stored form ([DbRoundtrip] ticks, char codes, sql_variant) is compared as it is stored: the value is converted
                // (exact, and an index on the column is used); a ticks expression (Sql.AddDays of such a column) likewise
                left = Stored(left);
                IDbValueConverter tickConv = null;
                if (left is not DbColumnNode && TicksOf(left, StripConvert(l).Type) != null)
                    tickConv = DbRoundtrip.Converter(StripConvert(l).Type, DbStoredForm.Ticks);
                if (tickConv != null)
                {
                    var tv = Stored(r, tickConv);
                    right = ValueHole(tv, null, new DbColumnType(DbTypeKind.Int64));
                    return new DbBinaryNode { Op = op, Left = left, Right = right, Type = new DbColumnType(DbTypeKind.Bool) };
                }
            }
            else
            {
                right = Expr(r);
                Align(ref left, ref right, StripConvert(l).Type, StripConvert(r).Type);
                RejectOpaque(left, b);
                RejectOpaque(right, b);
                return new DbBinaryNode { Op = op, Left = left, Right = right, Type = new DbColumnType(DbTypeKind.Bool) };
            }
            var col = left as DbColumnNode;
            // a value compared with a date expression of 7 digits (SQL Server datetime2(7) / time(7): Sql.AddDays of a [DbRoundtrip] column) keeps them
            DbColumnType? exprType = col == null && left.Type.Kind is DbTypeKind.DateTime or DbTypeKind.Time && left.Type.Precision > 6 ? left.Type : null;
            {
                // an enum member compared with a value: C# compares the underlying numbers (Convert(x.C, Int32) == 2 / Convert(v, Int32)),
                // the value is bound as the ENUM (the provider writes the name for text / ENUM columns, the number otherwise)
                var ls = StripConvert(l);
                var et = Nullable.GetUnderlyingType(ls.Type) ?? ls.Type;
                if (et.IsEnum && r.Type != ls.Type)
                {
                    var r0 = StripConvert(r);
                    r = r0.Type == ls.Type || r0.Type == et ? r0 : Expression.Convert(r0, ls.Type);
                }
                // a member with a converter ([DbGuid] layouts, [DbConverter]): the value is compared in its stored form (ToProvider, as written)
                // a char compared with a value: C# compares numbers (Convert(x.C, Int32) == 97), the column holds text: bound as the char
                if (et == typeof(char) && r.Type != ls.Type)
                {
                    var r0 = StripConvert(r);
                    r = (Nullable.GetUnderlyingType(r0.Type) ?? r0.Type) == typeof(char) ? r0 : Expression.Convert(r, ls.Type);
                }
                RejectOpaque(left, b, eq);
                if (col?.Column?.Converter is { } conv)
                    r = Stored(r, conv);
                // a typed JSON path: the value in the document's representation (DateTime / Guid text, enum numbers)
                if (left is DbJsonNode jl && jl.Op is DbJsonOp.Value or DbJsonOp.Element)
                    r = JsonValueExpression(jl, r);
                var rs = StripConvert(r);
                var re = CanBeNull(r.Type) ? r : rs;
                if (eq && CanBeNull(re.Type))
                {
                    var t = re.Type;
                    var ord = C.Hole(() => (DbHoleSource)ValueHoleMethod.MakeGenericMethod(t).Invoke(this, [re, true]));
                    if (C.Probe(ord) == 1)
                        return new DbUnaryNode { Op = op == DbBinaryOp.Equal ? DbUnaryOp.IsNull : DbUnaryOp.IsNotNull, Operand = left, Type = new DbColumnType(DbTypeKind.Bool) };
                    right = C.Param(ord, t, col?.Type ?? exprType ?? DbMapping.OfClr(t), col?.Column?.Sensitive ?? false);
                }
                else
                    right = ValueHole(r, col, exprType);
            }
            if (left is DbJsonNode { Scalar: DbJsonScalar.Decimal, Op: DbJsonOp.Value or DbJsonOp.Element } jd && right is DbParameterNode)
                right = new DbCastNode { Value = right, Type = jd.Type };
            return new DbBinaryNode { Op = op, Left = left, Right = right, Type = new DbColumnType(DbTypeKind.Bool) };
        }

        /// <summary>
        /// A row free value in the stored form of a member with a converter (null stays null); other types unchanged
        /// </summary>
        static Expression Stored(Expression value, IDbValueConverter conv)
        {
            // (a value of the member type as it is: Convert(97, Char) of a char compare is the char, its operand isn't)
            var v = value.Type == conv.ClrType || Nullable.GetUnderlyingType(value.Type) == conv.ClrType ? value : StripConvert(value);
            var cdt = typeof(DbValueConverter<,>).MakeGenericType(conv.ClrType, conv.ProviderType);
            // a nullable value of a value type converter: null stays null (Nullable of the provider type)
            if (Nullable.GetUnderlyingType(v.Type) == conv.ClrType && conv.ProviderType.IsValueType)
            {
                var np = typeof(Nullable<>).MakeGenericType(conv.ProviderType);
                var inner = Expression.Call(Expression.Constant(conv, cdt), "ToProvider", null, Expression.Property(v, "Value"));
                return Expression.Condition(Expression.Property(v, "HasValue"), Expression.Convert(inner, np), Expression.Constant(null, np));
            }
            if (v.Type != conv.ClrType)
                return value;
            var call = Expression.Call(Expression.Constant(conv, cdt), "ToProvider", null, v);
            return v.Type.IsValueType ? call : Expression.Condition(Expression.Equal(v, Expression.Constant(null, v.Type)), Expression.Default(conv.ProviderType), call);
        }

        /// <summary>
        /// The value of a Set on a member: a row free value in the member's stored form; an expression of other columns only from columns stored the same way
        /// </summary>
        public DbExprNode SetValue(LambdaExpression value, DbTableDef def, DbColumnDef target)
        {
            var conv = target.Converter;
            var stored = target.Stored != DbStoredForm.None;
            if (conv == null && !stored && target.Type.Kind != DbTypeKind.Decimal)
                return Lambda(value, def);
            Push(value.Parameters[0], def);
            try
            {
                // a value as the column's type (a decimal parameter with the column's precision, not the default (19, 4))
                if (IsRowFree(value.Body))
                    return ValueHole(conv == null ? value.Body : Stored(value.Body, conv), null, conv == null ? target.Type : null);
            }
            finally
            {
                Pop();
            }
            var n = Lambda(value, def);
            if (conv is IDbCodec { Opaque: true } codec && !(n is DbColumnNode c && (c.Column.Member.Converter as IDbCodec)?.Format == codec.Format))
                throw new DbTranslationException(String.Concat("\"", value.ToString(), "\": ", target.Name, " is stored as ", codec.Format, ", only a value or a column stored the same way can be set"), value, target.Name);
            if (!stored)
                return n;
            var clr = StripConvert(value.Body).Type;
            switch (target.Stored)
            {
                case DbStoredForm.Ticks:
                    return ToTicks(n, clr);
                case DbStoredForm.Variant:
                    // any decimal expression converts to sql_variant by itself (exact); another such column as it is
                    return Stored(n);
                case DbStoredForm.CharCode:
                    if (Stored(n) is DbColumnNode { Column.Stored: DbStoredForm.CharCode } code)
                        return code;
                    if (!IsChar(clr))
                        return n;
                    break;
            }
            throw new DbTranslationException(String.Concat("\"", value.ToString(), "\": ", target.Name, " holds UTF-16 codes ([DbRoundtrip] char), only a value or a column stored the same way can be set"), value, target.Name);
        }

        #region Stored forms ([DbRoundtrip])

        static bool IsChar(Type t) => t == typeof(char) || t == typeof(char?);

        /// <summary>
        /// DateTime, DateTimeOffset, TimeOnly (or their Nullable): the types a ticks column holds
        /// </summary>
        static bool DateLike(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeOnly);
        }

        static bool IsTime(Type t) => (Nullable.GetUnderlyingType(t) ?? t) == typeof(TimeOnly);

        static readonly DbColumnType TicksType = new DbColumnType(DbTypeKind.Int64);

        /// <summary>
        /// A column in a stored form where SQL needs its value (an argument of a function, arithmetic, text): ticks as the server's date time /
        /// time (microseconds), a char code as a one character text, a sql_variant decimal as decimal(38, 10). The places that work on the
        /// stored form (comparisons, IN, ORDER BY, GROUP BY, MIN / MAX, the select list, Set) take the column back out (<see cref="Stored(DbExprNode)"/>).
        /// </summary>
        static DbExprNode ValueForm(DbColumnNode c)
        {
            switch (c.Column.Stored)
            {
                case DbStoredForm.Ticks:
                    return new DbFunctionNode { Function = DbSqlFunction.StoredValue, Args = [c], Type = IsTime(c.Column.Member.Type) ? new DbColumnType(DbTypeKind.Time, 0, 6) : DateTimeType };
                case DbStoredForm.CharCode:
                    return new DbFunctionNode { Function = DbSqlFunction.StoredValue, Args = [c], Type = new DbColumnType(DbTypeKind.String, 1) };
                case DbStoredForm.Variant:
                    return new DbCastNode { Value = c, Type = DbRoundtrip.VariantValueType };
            }
            return c;
        }

        /// <summary>
        /// The column of a value form (<see cref="ValueForm"/>), else the node itself
        /// </summary>
        internal static DbExprNode Stored(DbExprNode n)
            => n is DbFunctionNode { Function: DbSqlFunction.StoredValue } f && f.Args.Count == 1 && f.Args[0] is DbColumnNode c ? c
            : n is DbCastNode { Value: DbColumnNode { Column.Stored: DbStoredForm.Variant } v } ? v : n;

        /// <summary>
        /// The node as ticks when it is in ticks form (a ticks column, a ticks expression such as Sql.AddDays of one), else null
        /// </summary>
        static DbExprNode TicksOf(DbExprNode n, Type clr)
        {
            if (!DateLike(clr))
                return null;
            var s = Stored(n);
            if (s is DbColumnNode { Column.Stored: DbStoredForm.Ticks })
                return s;
            return s.Type.Kind == DbTypeKind.Int64 ? s : null;
        }

        /// <summary>
        /// A date / time node as the server's date time / time: a ticks expression (Sql.AddDays of a ticks column) is converted (microseconds),
        /// a value form is one already
        /// </summary>
        internal static DbExprNode NativeDate(DbExprNode n, Type clr)
        {
            if (!DateLike(clr) || n.Type.Kind != DbTypeKind.Int64)
                return n;
            if (Stored(n) is DbColumnNode { Column.Stored: DbStoredForm.Ticks } c)
                return ValueForm(c);
            return IsTime(clr)
                ? new DbFunctionNode { Function = DbSqlFunction.TicksToTime, Args = [n], Type = new DbColumnType(DbTypeKind.Time, 0, 6) }
                : new DbFunctionNode { Function = DbSqlFunction.TicksToDateTime, Args = [n], Type = DateTimeType };
        }

        /// <summary>
        /// A date / time node as ticks (a server date time / time is converted: microseconds)
        /// </summary>
        static DbExprNode ToTicks(DbExprNode n, Type clr)
            => TicksOf(n, clr) ?? new DbFunctionNode { Function = IsTime(clr) ? DbSqlFunction.TimeToTicks : DbSqlFunction.DateTimeToTicks, Args = [n], Type = TicksType };

        /// <summary>
        /// The ticks of a date argument of a Sql date function: a C# value converted in C#, a node in ticks form as it is, null when the
        /// argument is a server date time (the function is rendered as without stored forms)
        /// </summary>
        DbExprNode TicksArg(Expression e, out DbExprNode node)
        {
            node = null;
            if (IsRowFree(e))
                return null;
            node = Expr(e);
            return TicksOf(node, StripConvert(e).Type);
        }

        /// <summary>
        /// A date argument as ticks (both arguments of a two date function when one of them is in ticks form)
        /// </summary>
        DbExprNode TicksValue(Expression e, DbExprNode node)
        {
            var t = StripConvert(e).Type;
            if (node == null)
                return ValueHole(Stored(e, DbRoundtrip.Converter(t, DbStoredForm.Ticks)), null, TicksType);
            return ToTicks(node, t);
        }

        /// <summary>
        /// Both sides of a comparison in the same form: ticks with ticks (a server date time is converted to ticks, the ticks column keeps its
        /// index), a sql_variant decimal as it is (SQL Server compares it as a number), char codes with char codes (with a text char: as text)
        /// </summary>
        void Align(ref DbExprNode left, ref DbExprNode right, Type lt, Type rt)
        {
            if (DateLike(lt) && DateLike(rt))
            {
                var lk = TicksOf(left, lt);
                var rk = TicksOf(right, rt);
                if (lk != null || rk != null)
                {
                    left = lk ?? ToTicks(left, lt);
                    right = rk ?? ToTicks(right, rt);
                }
                return;
            }
            var ls = Stored(left);
            var rs = Stored(right);
            var lv = ls is DbColumnNode { Column.Stored: DbStoredForm.Variant };
            var rv = rs is DbColumnNode { Column.Stored: DbStoredForm.Variant };
            if (lv || rv)
            {
                if (lv)
                    left = ls;
                if (rv)
                    right = rs;
                return;
            }
            var lc = ls is DbColumnNode { Column.Stored: DbStoredForm.CharCode };
            var rc = rs is DbColumnNode { Column.Stored: DbStoredForm.CharCode };
            if (lc && rc)
            {
                left = ls;
                right = rs;
            }
            // a char code column with a text char (a char column without [DbRoundtrip]): compared as text
            else if (lc && rs.Type.Kind is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text)
                left = ValueForm((DbColumnNode)ls);
            else if (rc && ls.Type.Kind is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text)
                right = ValueForm((DbColumnNode)rs);
        }

        #endregion//Stored forms

        /// <summary>
        /// Compressed / serialized / encrypted bytes can't be compared, ordered or grouped by the server (IS NULL works); equality only columns (an
        /// uncompressed String, [DbProtect(Find = true)]): == / != / IN against a value (equality = true), nothing else
        /// </summary>
        internal static void RejectOpaque(DbExprNode n, Expression e, bool equality = false)
        {
            if (n is not DbColumnNode { Column.Member.Converter: IDbCodec codec } c)
                return;
            if (codec.Opaque)
                throw new DbTranslationException(String.Concat("\"", e?.ToString(), "\": ", c.Column.Name, " is stored as ", codec.Format, ": the server can't compare such bytes (comparable: [DbBinary(Compressor = null)], findable encrypted: [DbProtect(Find = true)])"), e, c.Column.Name);
            if (codec.EqualityOnly && !equality)
                throw new DbTranslationException(String.Concat("\"", e?.ToString(), "\": ", c.Column.Name, " is stored as ", codec.Format, ": only == / != / Contains (IN) against a value work on it (no order, range or string function)"), e, c.Column.Name);
        }

        static bool IsIntegerType(Type t) => DbMapping.IsInteger(t) || (Nullable.GetUnderlyingType(t) ?? t).IsEnum;

        DbExprNode Arith(BinaryExpression b, DbBinaryOp op)
        {
            var l = Expr(b.Left);
            var r = IsRowFree(b.Right) ? ValueHole(b.Right, l as DbColumnNode) : Expr(b.Right);
            // C# integer division: the RESULT type is an integer ((double)a / b divides doubles)
            var integer = op == DbBinaryOp.Divide && IsIntegerType(Nullable.GetUnderlyingType(b.Type) ?? b.Type);
            if (InExpansion > 0)
                ExpansionArith(b, op, ref l, ref r);
            return new DbBinaryNode { Op = op, Left = l, Right = r, Integer = integer, Type = DbMapping.OfClr(b.Type) };
        }

        DbExprNode Concat(BinaryExpression b)
        {
            var parts = new List<DbExprNode>();
            void Add(Expression e)
            {
                e = StripConvert(e);
                if (e is BinaryExpression x && x.NodeType == ExpressionType.Add && x.Type == typeof(String) && !IsRowFree(x))
                {
                    Add(x.Left);
                    Add(x.Right);
                    return;
                }
                if (e is MethodCallExpression mc && mc.Method.DeclaringType == typeof(String) && mc.Method.Name == nameof(String.Concat) && !IsRowFree(mc))
                {
                    foreach (var a in mc.Arguments)
                        Add(a);
                    return;
                }
                parts.Add(Expr(e));
            }
            Add(b.Left);
            Add(b.Right);
            return new DbConcatNode { Parts = parts, Type = new DbColumnType(DbTypeKind.String) };
        }

        DbColumnNode Column(DbScope s, MemberInfo member, Expression e)
        {
            var def = s.Def;
            var m = def.Map.Find(member.Name);
            var c = m == null ? null : def.ByMember[m.Index];
            if (c == null)
                throw new DbTranslationException(String.Concat("\"", e.ToString(), "\": ", member.Name, " is not a mapped member of ", def.RowType.Name, " (ignored, computed or not public)"), e, member.Name);
            String alias = s.Alias;
            if (alias == null && s.Depth < Depth)
                alias = def.Ref.Quoted;
            return new DbColumnNode { Column = c, Alias = alias, Type = c.Type };
        }

        DbExprNode Member(MemberExpression m)
        {
            if (TryJsonMember(m, out var json))
                return json;
            var inner = StripConvert(m.Expression);
            if (inner is ParameterExpression p)
            {
                var s = ScopeOf(p);
                if (s != null)
                {
                    // a column in a stored form ([DbRoundtrip] ticks, char codes, sql_variant): its value form, the callers that work on the
                    // stored form take the column back out
                    var col = Column(s, m.Member, m);
                    return col.Column.Stored == DbStoredForm.None ? col : ValueForm(col);
                }
            }
            var decl = m.Member.DeclaringType;
            var name = m.Member.Name;
            if (inner != null && Nullable.GetUnderlyingType(inner.Type) != null)
            {
                if (name == "HasValue")
                    return new DbUnaryNode { Op = DbUnaryOp.IsNotNull, Operand = Stored(Expr(inner)), Type = new DbColumnType(DbTypeKind.Bool) };
                if (name == "Value")
                    return Expr(inner);
            }
            if (decl == typeof(DateTime) || decl == typeof(DateTimeOffset) || decl == typeof(DateOnly))
            {
                DbSqlFunction? f = name switch
                {
                    "Year" => DbSqlFunction.Year,
                    "Month" => DbSqlFunction.Month,
                    "Day" => DbSqlFunction.Day,
                    "Hour" => DbSqlFunction.Hour,
                    "Minute" => DbSqlFunction.Minute,
                    "Second" => DbSqlFunction.Second,
                    "Date" => DbSqlFunction.Date,
                    _ => null,
                };
                if (f != null)
                    return new DbFunctionNode { Function = f.Value, Args = [NativeDate(Expr(m.Expression), m.Expression.Type)], Type = f == DbSqlFunction.Date ? new DbColumnType(DbTypeKind.Date) : new DbColumnType(DbTypeKind.Int32) };
            }
            if (decl == typeof(String) && name == "Length")
            {
                var s = Expr(m.Expression);
                RejectOpaque(s, m);
                return new DbFunctionNode { Function = DbSqlFunction.Length, Args = [s], Type = new DbColumnType(DbTypeKind.Int32) };
            }
            throw Unsupported(m, String.Concat("the member ", decl?.Name, ".", name));
        }

        static Expression StripSpan(Expression e)
        {
            for (; ; )
            {
                if (e is MethodCallExpression c && c.Method.Name == "op_Implicit" && c.Arguments.Count == 1)
                {
                    e = c.Arguments[0];
                    continue;
                }
                if (e is UnaryExpression u && (u.NodeType == ExpressionType.Convert) && u.Type.IsValueType && u.Type.IsGenericType
                    && (u.Type.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) || u.Type.GetGenericTypeDefinition() == typeof(Span<>)))
                {
                    e = u.Operand;
                    continue;
                }
                return e;
            }
        }

        static Type ElementOf(Type t)
        {
            if (t.IsArray)
                return t.GetElementType();
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                return t.GetGenericArguments()[0];
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    return i.GetGenericArguments()[0];
            return null;
        }

        /// <summary>
        /// The elements of an IN list in the stored form of what they are compared with (a member with a converter, text formats of a JSON path); null = as they are
        /// </summary>
        (Type ProviderType, Func<Expression, Expression> Apply)? ListConversion(Expression item, Type element)
        {
            var i = StripConvert(item);
            var u = Nullable.GetUnderlyingType(element) ?? element;
            Delegate f = null;
            if (DbJsonPaths.IsPath(i) || DbJsonPaths.IsScalarDocument(i))
            {
                if (u == typeof(DateTimeOffset))
                    return (typeof(DateTime), s => DbListConvert.Apply(s, element, typeof(DateTime), typeof(DbListConvert).GetMethod(element == u ? nameof(DbListConvert.Instant) : nameof(DbListConvert.InstantOrNull)).CreateDelegate(typeof(Func<,>).MakeGenericType(element, typeof(DateTime)))));
                if (u != typeof(String) && DbJsonPaths.KindOf(u) == DbJsonScalar.String)
                    f = JsonCompareMethod.MakeGenericMethod(element).CreateDelegate(typeof(Func<,>).MakeGenericType(element, typeof(String)));
                return f == null ? null : (typeof(String), s => DbListConvert.Apply(s, element, typeof(String), f));
            }
            if (i is MemberExpression m && StripConvert(m.Expression) is ParameterExpression p && ScopeOf(p) is { } scope
                && scope.Def.Map.Find(m.Member.Name) is { } mm && (scope.Def.ByMember[mm.Index]?.Converter ?? mm.Converter) is { } conv && conv is not IDbCodec { Opaque: true } && conv.ClrType == element)
            {
                f = conv.GetType().GetMethod("ToProvider", [conv.ClrType]).CreateDelegate(typeof(Func<,>).MakeGenericType(element, conv.ProviderType), conv);
                return (conv.ProviderType, s => DbListConvert.Apply(s, element, conv.ProviderType, f));
            }
            return null;
        }

        /// <summary>
        /// item IN (collection)
        /// </summary>
        DbExprNode InList(Expression source, Expression item, Expression whole)
        {
            source = StripSpan(source);
            if (!IsRowFree(source))
                throw Unsupported(whole, "Contains on a collection that depends on the row");
            var te = ElementOf(source.Type) ?? item.Type;
            if (ListConversion(item, te) is { } convert)
            {
                te = convert.ProviderType;
                source = convert.Apply(source);
            }
            var ord = C.Hole(() => (DbHoleSource)ListHoleMethod.MakeGenericMethod(te).Invoke(this, [source]));
            var code = C.Probe(ord);
            // a column in a stored form: compared as stored (the list is converted by ListConversion); a ticks expression as a server date
            var value = Expr(item);
            value = Stored(value) is DbColumnNode { Column.Stored: not DbStoredForm.None } sc ? sc : NativeDate(value, StripConvert(item).Type);
            RejectOpaque(value, whole, true);
            var bool_ = new DbColumnType(DbTypeKind.Bool);
            if (code == 0)
            {
                C.HoleIndex[ord] = -1;
                return new DbInListNode { Value = value, Empty = true, Type = bool_ };
            }
            var mode = DbLists.Mode(D, code);
            var first = C.NextParam;
            var count = mode == DbListMode.Bucket ? (int)code : 1;
            C.NextParam += count;
            C.HoleIndex[ord] = first;
            C.HoleBucket[ord] = mode == DbListMode.Json ? -1 : count;
            var vt = value.Type;
            var sens = (value as DbColumnNode)?.Column?.Sensitive ?? false;
            switch (mode)
            {
                case DbListMode.Bucket:
                    for (var i = 0; i < count; ++i)
                        C.AddInfo(te, vt, sens);
                    break;
                case DbListMode.Array:
                    C.AddInfo(DbLists.ArrayElement(te).MakeArrayType(), new DbColumnType(DbTypeKind.Array), sens);
                    break;
                default:
                    C.AddInfo(typeof(String), new DbColumnType(DbTypeKind.Json), sens);
                    break;
            }
            return new DbInListNode { Value = value, FirstParameter = first, Count = count, Json = mode == DbListMode.Json, Type = bool_ };
        }

        DbExprNode Call(MethodCallExpression c)
        {
            if (TryJsonCall(c, out var json))
                return json;
            var mi = c.Method;
            var decl = mi.DeclaringType;
            var name = mi.Name;
            if (decl == typeof(Sql))
                return SqlCall(c);
            var fi = DbFunctionRegistry.Get(mi);
            if (fi != null)
                return FunctionCall(c, fi);
            if (decl == typeof(Math))
            {
                var m = MathCall(c);
                if (m != null)
                    return m;
            }
            var args = c.Arguments;
            if (decl == typeof(String))
            {
                // a String stored as binary ([DbBinary]: compressed UTF-8 with a header): no string function of the server applies
                if (c.Object != null && StripConvert(c.Object) is MemberExpression)
                    RejectOpaque(Expr(c.Object), c);
                foreach (var a0 in args)
                    if (StripConvert(a0) is MemberExpression && !IsRowFree(a0))
                        RejectOpaque(Expr(a0), c);
                if (c.Object != null && args.Count == 1 && args[0].Type == typeof(String) && (name == nameof(String.StartsWith) || name == nameof(String.EndsWith) || name == nameof(String.Contains)))
                {
                    var target = Expr(c.Object);
                    if (!IsRowFree(args[0]))
                        throw Unsupported(c, String.Concat("string.", name, " with a pattern that depends on the row"));
                    var mode = name == nameof(String.StartsWith) ? 1 : name == nameof(String.EndsWith) ? 2 : 3;
                    var a = args[0];
                    var ord = C.Hole(() => new DbLikeHole(C.Compile<String>(a), mode, D));
                    var p = C.Param(ord, typeof(String), target.Type, (target as DbColumnNode)?.Column?.Sensitive ?? false);
                    return new DbBinaryNode { Op = DbBinaryOp.Like, Left = target, Right = p, Type = new DbColumnType(DbTypeKind.Bool) };
                }
                if (c.Object == null && args.Count == 1 && name == nameof(String.IsNullOrEmpty))
                {
                    var x = Expr(args[0]);
                    var x2 = Expr(args[0]);
                    return new DbBinaryNode
                    {
                        Op = DbBinaryOp.Or,
                        Left = new DbUnaryNode { Op = DbUnaryOp.IsNull, Operand = x, Type = new DbColumnType(DbTypeKind.Bool) },
                        Right = new DbBinaryNode { Op = DbBinaryOp.Equal, Left = x2, Right = new DbLiteralNode { Value = "", Type = x.Type }, Type = new DbColumnType(DbTypeKind.Bool) },
                        Type = new DbColumnType(DbTypeKind.Bool),
                        Grouped = true,
                    };
                }
                if (name == nameof(String.Equals) && c.Object != null && args.Count == 1)
                    return Compare(Expression.Equal(c.Object, args[0]), DbBinaryOp.Equal);
                if (name == nameof(String.Concat) && c.Object == null)
                {
                    var parts = new List<DbExprNode>();
                    foreach (var a in args)
                        parts.Add(Expr(a));
                    return new DbConcatNode { Parts = parts, Type = new DbColumnType(DbTypeKind.String) };
                }
                throw Unsupported(c, String.Concat("string.", name), name == "ToUpper" || name == "ToLower" ? "the column collation decides case sensitivity, see [DbText], or use Sql.Lower / Sql.Upper" : null);
            }
            if (name == "Contains")
            {
                if (c.Object == null && args.Count == 2)
                    return InList(args[0], args[1], c);
                if (c.Object != null && args.Count == 1)
                    return InList(c.Object, args[0], c);
            }
            if (name == nameof(Object.Equals) && c.Object != null && args.Count == 1)
                return Compare(Expression.Equal(StripConvert(c.Object), Expression.Convert(StripConvert(args[0]), StripConvert(c.Object).Type)), DbBinaryOp.Equal);
            throw Unsupported(c, String.Concat("the method ", decl?.Name, ".", name));
        }

        /// <summary>
        /// MIN / MAX: of the stored values of a column in a stored form (same order as the values, exact; the reader converts the result)
        /// </summary>
        DbExprNode MinMax(DbSqlFunction f, DbColumnType type, Expression arg)
        {
            var x = Expr(arg);
            var s = Stored(x);
            if (ReferenceEquals(s, x) && TicksOf(x, StripConvert(arg).Type) == null)
                return new DbFunctionNode { Function = f, Args = [x], Type = type };
            return new DbFunctionNode { Function = f, Args = [s], Type = s.Type };
        }

        DbExprNode Fn(DbSqlFunction f, DbColumnType type, params Expression[] args)
        {
            var a = new DbExprNode[args.Length];
            for (var i = 0; i < a.Length; ++i)
                a[i] = Expr(args[i]);
            return new DbFunctionNode { Function = f, Args = a, Type = type };
        }

        static LambdaExpression AsLambda(Expression e)
        {
            e = StripConvert(e);
            if (e is UnaryExpression u && u.NodeType == ExpressionType.Quote)
                e = u.Operand;
            return e as LambdaExpression ?? throw new DbTranslationException(String.Concat("\"", e?.ToString(), "\" must be a lambda expression"), e);
        }

        DbExprNode SubQuery(MethodCallExpression c, DbSqlFunction? aggregate, bool exists)
        {
            var args = c.Arguments;
            var table = DbEval.Evaluate(args[0]) as DbTable ?? throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the table of a sub query is null"), c);
            var alias = String.Concat("t", (++C.NextAlias).ToString());
            var where = AsLambda(args[args.Count - 1]);
            LambdaExpression value = args.Count == 3 ? AsLambda(args[1]) : null;
            ++Depth;
            Push(where.Parameters[0], table.Def, alias);
            if (value != null)
                Scopes.Add(new DbScope { Row = value.Parameters[0], Def = table.Def, Alias = alias, Depth = Depth });
            try
            {
                DbExprNode col;
                if (exists)
                    col = new DbLiteralNode { Value = 1 };
                else if (value == null)
                    col = new DbFunctionNode { Function = aggregate.Value, Args = Array.Empty<DbExprNode>(), Type = new DbColumnType(DbTypeKind.Int64) };
                else
                {
                    var v = Expr(value.Body);
                    // MIN / MAX of a column in a stored form: of the stored values (same order, exact)
                    if (aggregate is DbSqlFunction.Min or DbSqlFunction.Max)
                        v = Stored(v);
                    col = new DbFunctionNode { Function = aggregate.Value, Args = [v], Type = aggregate == DbSqlFunction.CountDistinct ? new DbColumnType(DbTypeKind.Int64) : v.Type };
                }
                var w = Expr(where.Body);
                var m = new DbSelectModel
                {
                    Table = table.Ref,
                    TableDef = table.Def,
                    Alias = alias,
                    Columns = [col],
                    Where = w,
                    SubQuery = exists ? DbSubQueryKind.Exists : DbSubQueryKind.Scalar,
                    Partitions = table.PartitionNames,
                };
                return new DbSubQueryNode { Select = m, Type = exists ? new DbColumnType(DbTypeKind.Bool) : col.Type };
            }
            finally
            {
                if (value != null)
                    Scopes.RemoveAt(Scopes.Count - 1);
                Pop();
                --Depth;
            }
        }

        DbExprNode SqlCall(MethodCallExpression c)
        {
            var args = c.Arguments;
            var name = c.Method.Name;
            var rt = DbMapping.OfClr(c.Type);
            var sub = args.Count > 0 && typeof(DbTable).IsAssignableFrom(args[0].Type);
            switch (name)
            {
                case nameof(Sql.Count):
                    if (sub)
                        return SubQuery(c, DbSqlFunction.Count, false);
                    return args.Count == 0 ? new DbFunctionNode { Function = DbSqlFunction.Count, Args = Array.Empty<DbExprNode>(), Type = rt } : Fn(DbSqlFunction.Count, rt, args[0]);
                case nameof(Sql.CountDistinct):
                    return sub ? SubQuery(c, DbSqlFunction.CountDistinct, false) : Fn(DbSqlFunction.CountDistinct, rt, args[0]);
                case nameof(Sql.Sum):
                    return sub ? SubQuery(c, DbSqlFunction.Sum, false) : Fn(DbSqlFunction.Sum, rt, args[0]);
                case nameof(Sql.Min):
                    return sub ? SubQuery(c, DbSqlFunction.Min, false) : MinMax(DbSqlFunction.Min, rt, args[0]);
                case nameof(Sql.Max):
                    return sub ? SubQuery(c, DbSqlFunction.Max, false) : MinMax(DbSqlFunction.Max, rt, args[0]);
                case nameof(Sql.Exists):
                    return SubQuery(c, null, true);
                case nameof(Sql.Avg):
                    return Fn(DbSqlFunction.Avg, new DbColumnType(DbTypeKind.Float64), args[0]);
                case nameof(Sql.AnyValue):
                    return Fn(DbSqlFunction.AnyValue, rt, args[0]);
                case nameof(Sql.In):
                    return InList(args[1], args[0], c);
                case nameof(Sql.Between):
                    {
                        var v = Expr(args[0]);
                        var col = v as DbColumnNode;
                        var lo = IsRowFree(args[1]) ? ValueHole(args[1], col) : Expr(args[1]);
                        var hi = IsRowFree(args[2]) ? ValueHole(args[2], col) : Expr(args[2]);
                        return new DbFunctionNode { Function = DbSqlFunction.Between, Args = [v, lo, hi], Type = new DbColumnType(DbTypeKind.Bool), IsPredicate = true };
                    }
                case nameof(Sql.JsonValue):
                case nameof(Sql.JsonExists):
                case nameof(Sql.JsonQuery):
                case nameof(Sql.JsonContains):
                case nameof(Sql.JsonCount):
                    return SqlJson(c);
                case nameof(Sql.Like):
                    {
                        var v = Expr(args[0]);
                        var p = IsRowFree(args[1]) ? ValueHole(args[1], v as DbColumnNode) : Expr(args[1]);
                        return new DbBinaryNode { Op = DbBinaryOp.Like, Left = v, Right = p, Type = new DbColumnType(DbTypeKind.Bool) };
                    }
                case nameof(Sql.Regex):
                    {
                        var v = Expr(args[0]);
                        var p = IsRowFree(args[1]) ? ValueHole(args[1], null) : Expr(args[1]);
                        var ci = args.Count > 2 && DbEval.Evaluate(args[2]) is true;
                        return new DbFunctionNode { Function = DbSqlFunction.Regex, Args = [v, p, new DbLiteralNode { Value = ci, Type = new DbColumnType(DbTypeKind.Bool) }], Type = new DbColumnType(DbTypeKind.Bool), IsPredicate = true };
                    }
                case nameof(Sql.Match):
                case nameof(Sql.MatchRank):
                    {
                        var qe = args[0];
                        if (!IsRowFree(qe))
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the query text must be a C# value or a constant"), c);
                        var cols = DbEval.Evaluate(args[1]) as String[] ?? Array.Empty<String>();
                        var a = new DbExprNode[cols.Length + 1];
                        var s = Scopes[Scopes.Count - 1];
                        var colNames = new String[cols.Length];
                        for (var i = 0; i < cols.Length; ++i)
                        {
                            var m = s.Def.Map.Find(cols[i]);
                            var cd = m != null ? s.Def.ByMember[m.Index] : s.Def.Find(cols[i]);
                            if (cd == null)
                                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": ", cols[i], " is not a column of ", s.Def.RowType.Name), c, cols[i]);
                            a[i + 1] = new DbColumnNode { Column = cd, Alias = s.Alias, Type = cd.Type, Table = s.Def };
                            colNames[i] = cd.Name;
                        }
                        // the portable rule on every server (MySql needs the index, PostgreSql would silently scan)
                        var index = DbFullTextQuery.FindIndex(s.Def, colNames)
                            ?? throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": ", s.Def.RowType.Name, " has no [DbFullText] index of exactly these columns (", String.Join(", ", cols), ")"), c);
                        if (D.FullTextRewrite(index) is { } rewrite)
                            qe = Expression.Call(Expression.Constant(rewrite), nameof(Func<String, String>.Invoke), null, qe);
                        a[0] = ValueHole(qe, null);
                        var isMatch = name == nameof(Sql.Match);
                        return new DbFunctionNode { Function = isMatch ? DbSqlFunction.Match : DbSqlFunction.MatchRank, Args = a, IsPredicate = isMatch, Type = isMatch ? new DbColumnType(DbTypeKind.Bool) : new DbColumnType(DbTypeKind.Float64) };
                    }
                case nameof(Sql.Now):
                    return new DbFunctionNode { Function = DbSqlFunction.Now, Args = Array.Empty<DbExprNode>(), Type = new DbColumnType(DbTypeKind.DateTime, 0, 6) };
                case nameof(Sql.Coalesce):
                    {
                        var a = Expr(args[0]);
                        var b = IsRowFree(args[1]) ? ValueHole(args[1], a as DbColumnNode) : Expr(args[1]);
                        return new DbFunctionNode { Function = DbSqlFunction.Coalesce, Args = [a, b], Type = a.Type };
                    }
                case nameof(Sql.If):
                    {
                        if (InExpansion > 0)
                            return GuardedConditional(Expression.Condition(args[0], args[1], args[2]));
                        var then = Expr(args[1]);
                        return new DbCaseNode { Cases = [(Expr(args[0]), then)], Else = Expr(args[2]), Type = then.Type };
                    }
                case nameof(Sql.Greatest):
                    return Fn(CanBeNull(args[0].Type) || CanBeNull(args[1].Type) ? DbSqlFunction.GreatestNullable : DbSqlFunction.Greatest, rt, args[0], args[1]);
                case nameof(Sql.Least):
                    return Fn(CanBeNull(args[0].Type) || CanBeNull(args[1].Type) ? DbSqlFunction.LeastNullable : DbSqlFunction.Least, rt, args[0], args[1]);
                case nameof(Sql.Quarter):
                    return Fn(DbSqlFunction.Quarter, rt, args[0]);
                case nameof(Sql.Lower):
                    return Fn(DbSqlFunction.Lower, rt, args[0]);
                case nameof(Sql.Upper):
                    return Fn(DbSqlFunction.Upper, rt, args[0]);
                case nameof(Sql.Raw):
                    {
                        var sql = DbEval.Evaluate(args[0]) as String;
                        if (String.IsNullOrEmpty(sql))
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": Sql.Raw needs SQL text"), c);
                        return new DbRawNode { Sql = sql, Type = rt };
                    }
                case nameof(Sql.Call):
                    {
                        var fname = DbEval.Evaluate(args[0]) as String;
                        DbFunctionDef def = null;
                        var fs = C.Db?.Params?.Functions;
                        if (fs != null)
                            foreach (var f in fs)
                                if (String.Equals(f.Name, fname, StringComparison.OrdinalIgnoreCase))
                                    def = f;
                        if (def == null)
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": no function \"", fname, "\" is registered in DbParams.Functions"), c, fname);
                        // the provider's own template first, then its family's (DbProvider.Family: "MySql" for "MariaDb")
                        String template = null;
                        var prov = C.Db?.Provider;
                        var provider = prov?.Name;
                        if (def.Templates != null && prov != null)
                        {
                            var score = 0;
                            foreach (var kv in def.Templates)
                            {
                                var m = prov.Matches(kv.Key);
                                if (m > score)
                                {
                                    template = kv.Value;
                                    score = m;
                                }
                            }
                        }
                        if (template == null)
                            throw new DbUsageException(String.Concat("Function ", fname, " has no template for provider ", provider), DbUsageRule.MissingProviderVariant);
                        var list = new List<DbExprNode>();
                        if (StripConvert(args[1]) is NewArrayExpression na)
                            foreach (var a in na.Expressions)
                                list.Add(Expr(StripConvert(a)));
                        else
                            throw Unsupported(c, "Sql.Call arguments that aren't listed in the call");
                        var fnode = new DbFunctionNode { Template = def, TemplateText = template, Args = list, Type = rt };
                        return new DbCastNode { Value = fnode, Type = rt };
                    }
                case nameof(Sql.New):
                    return Fn(DbSqlFunction.New, rt, args[0]);
            }
            return LibraryCall(c) ?? throw Unsupported(c, "Sql." + name);
        }

        #endregion//Expressions

        #region Structural equality (GROUP BY by ordinal)

        /// <summary>
        /// Two expressions of (possibly) different lambdas are the same (rows compared by scope position, constants by reference)
        /// </summary>
        public static bool Same(Expression a, Expression b, ParameterExpression pa, ParameterExpression pb)
        {
            a = StripConvert(a);
            b = StripConvert(b);
            if (a == null || b == null)
                return a == b;
            if (a.NodeType != b.NodeType || a.Type != b.Type)
                return false;
            switch (a)
            {
                case ParameterExpression x:
                    return (x == pa && b == pb) || x == b;
                case ConstantExpression x:
                    return Equals(x.Value, ((ConstantExpression)b).Value);
                case MemberExpression x:
                    {
                        var y = (MemberExpression)b;
                        return x.Member == y.Member && Same(x.Expression, y.Expression, pa, pb);
                    }
                case BinaryExpression x:
                    {
                        var y = (BinaryExpression)b;
                        return x.Method == y.Method && Same(x.Left, y.Left, pa, pb) && Same(x.Right, y.Right, pa, pb);
                    }
                case UnaryExpression x:
                    return Same(x.Operand, ((UnaryExpression)b).Operand, pa, pb);
                case MethodCallExpression x:
                    {
                        var y = (MethodCallExpression)b;
                        if (x.Method != y.Method || x.Arguments.Count != y.Arguments.Count || !Same(x.Object, y.Object, pa, pb))
                            return false;
                        for (var i = 0; i < x.Arguments.Count; ++i)
                            if (!Same(x.Arguments[i], y.Arguments[i], pa, pb))
                                return false;
                        return true;
                    }
                case ConditionalExpression x:
                    {
                        var y = (ConditionalExpression)b;
                        return Same(x.Test, y.Test, pa, pb) && Same(x.IfTrue, y.IfTrue, pa, pb) && Same(x.IfFalse, y.IfFalse, pa, pb);
                    }
            }
            return false;
        }

        #endregion//Structural equality
    }

    /// <summary>
    /// Converts the elements of an IN list
    /// </summary>
    internal static class DbListConvert
    {
        static readonly MethodInfo ConvertMethod = typeof(DbListConvert).GetMethod(nameof(Convert), BindingFlags.NonPublic | BindingFlags.Static);

        public static Expression Apply(Expression source, Type from, Type to, Delegate f)
            => Expression.Call(ConvertMethod.MakeGenericMethod(from, to), Expression.Convert(source, typeof(IEnumerable<>).MakeGenericType(from)), Expression.Constant(f));

        static TO[] Convert<TI, TO>(IEnumerable<TI> source, Func<TI, TO> f)
        {
            var l = new List<TO>();
            foreach (var x in source)
                l.Add(x is null ? default : f(x));
            return l.ToArray();
        }

        public static DateTime Instant(DateTimeOffset d) => d.UtcDateTime;
        public static DateTime InstantOrNull(DateTimeOffset? d) => d?.UtcDateTime ?? default;
    }
}
