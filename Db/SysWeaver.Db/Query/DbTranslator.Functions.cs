using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    // [DbFunction] expansion and the Sql.* function library (see _docs/10_Functions.md):
    // - a call to an inline [DbFunction] is expanded by SUBSTITUTION per call site: the generated expansion lambda is cloned with its
    //   parameters replaced by the argument expressions and Sql.Let(v, x => b) replaced by b[x := v] (fresh nodes per call site keep the
    //   RowFree cache and the ParameterExpression scoping correct); the result is translated like any expression, inside an "expansion"
    //   (InExpansion > 0) where the function rules apply: body constants are literals (DOUBLE literal forms), comparisons are null safe
    //   and ordinal, divisors are NULLIF guarded, (long)x truncates, hoisted values are computed under the row free conditions that guard
    //   them in C# (guard ? value : default),
    // - extern mappings render a call of the (quoted, schema qualified) server function,
    // - Sql.* functions are composed from the dialect's DbSqlFunction primitives.
    internal sealed partial class DbExpressionTranslator
    {
        /// <summary>
        /// &gt; 0 while translating the body of a [DbFunction] expansion
        /// </summary>
        int InExpansion;

        /// <summary>
        /// The row free conditions that guard the current position in C# (?: tests, the left side of &amp;&amp; / ||)
        /// </summary>
        readonly List<Expression> Guards = new(2);

        /// <summary>
        /// The [DbFunction]s being expanded (recursion guard)
        /// </summary>
        readonly List<MethodInfo> Expanding = new(2);

        /// <summary>
        /// Constants of expansion bodies (by reference): rendered as literals, never parameters
        /// </summary>
        HashSet<ConstantExpression> BodyConsts;

        /// <summary>
        /// Integer divisions / remainders of expansion bodies by a non constant: never computed in C# (C# throws for 0, SQL gives NULL)
        /// </summary>
        HashSet<Expression> NoHoist;

        static readonly ConcurrentDictionary<MethodInfo, bool> Evaluable = new();
        static readonly MethodInfo CharLengthMethod = typeof(Sql).GetMethod(nameof(Sql.CharLength), [typeof(String)]);
        static readonly MethodInfo CheckSeparatorMethod = typeof(Sql).GetMethod(nameof(Sql.CheckSeparator), BindingFlags.Static | BindingFlags.NonPublic);

        static readonly DbColumnType BoolType = new DbColumnType(DbTypeKind.Bool);
        static readonly DbColumnType DoubleType = new DbColumnType(DbTypeKind.Float64);
        static readonly DbColumnType LongType = new DbColumnType(DbTypeKind.Int64);
        static readonly DbColumnType IntType = new DbColumnType(DbTypeKind.Int32);

        /// <summary>
        /// A Sql.* function with a C# implementation that equals its rendering ([DbClientEvaluable])
        /// </summary>
        static bool IsClientEvaluable(MethodInfo m)
        {
            if (Evaluable.TryGetValue(m, out var r))
                return r;
            r = m.IsDefined(typeof(DbClientEvaluableAttribute), false);
            Evaluable.TryAdd(m, r);
            return r;
        }

        static bool IsFloating(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t == typeof(double) || t == typeof(float) || t == typeof(decimal);
        }

        static bool IsDouble(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            return t == typeof(double) || t == typeof(float);
        }

        #region Literals and guards

        /// <summary>
        /// A constant of an expansion body (or a default value): a literal of the SQL text
        /// </summary>
        bool TryBodyLiteral(Expression e, out DbExprNode lit)
        {
            lit = null;
            var s = e;
            while ((s.NodeType == ExpressionType.Convert || s.NodeType == ExpressionType.ConvertChecked) && ((UnaryExpression)s).Method == null)
                s = ((UnaryExpression)s).Operand;
            if (s is DefaultExpression)
            {
                lit = DefaultLiteral(e.Type);
                return true;
            }
            if (s is not ConstantExpression ce || BodyConsts == null || !BodyConsts.Contains(ce))
                return false;
            var v = ce.Value;
            var target = Nullable.GetUnderlyingType(e.Type) ?? e.Type;
            if (v != null && v.GetType() != target && target.IsPrimitive && v is IConvertible)
                v = Convert.ChangeType(v, target, CultureInfo.InvariantCulture);
            lit = new DbLiteralNode { Value = v, Type = DbMapping.OfClr(e.Type) };
            return true;
        }

        bool IsBodyConstant(Expression e)
        {
            e = StripConvert(e);
            return e is DefaultExpression || (e is ConstantExpression c && BodyConsts != null && BodyConsts.Contains(c));
        }

        static DbExprNode DefaultLiteral(Type t)
        {
            Object v = t.IsValueType && Nullable.GetUnderlyingType(t) == null ? Activator.CreateInstance(t) : null;
            return new DbLiteralNode { Value = v, Type = DbMapping.OfClr(t) };
        }

        /// <summary>
        /// A hoisted value under the current guards: guard ? value : default (a dead branch is never evaluated)
        /// </summary>
        Expression Guarded(Expression e)
        {
            var n = Guards.Count;
            if (n == 0)
                return e;
            var g = Guards[0];
            for (var i = 1; i < n; ++i)
                g = Expression.AndAlso(g, Guards[i]);
            return Expression.Condition(g, e, Expression.Default(e.Type));
        }

        /// <summary>
        /// test ? a : b inside an expansion: a row free test is computed in C# (a parameter) and guards the values hoisted from the branches
        /// </summary>
        DbExprNode GuardedConditional(ConditionalExpression c)
        {
            var test = Expr(c.Test);
            DbExprNode then, other;
            if (IsRowFree(c.Test) && c.Test.Type == typeof(bool))
            {
                Guards.Add(c.Test);
                try
                {
                    then = Expr(c.IfTrue);
                    Guards[^1] = Expression.Not(c.Test);
                    other = Expr(c.IfFalse);
                }
                finally
                {
                    Guards.RemoveAt(Guards.Count - 1);
                }
            }
            else
            {
                then = Expr(c.IfTrue);
                other = Expr(c.IfFalse);
            }
            return new DbCaseNode { Cases = [(test, then)], Else = other, Type = DbMapping.OfClr(c.Type) };
        }

        /// <summary>
        /// An int / enum constant that is part of the SQL text (Round digits, shift counts, time units ...): a call site value (part of the
        /// statement shape) or a constant of an expansion body
        /// </summary>
        Object ShapeConstant(Expression e, Expression whole, String what)
        {
            if (InExpansion > 0 && !IsBodyConstant(e))
                throw new DbTranslationException(String.Concat("\"", whole.ToString(), "\": ", what, " must be a constant inside a [DbFunction] body"), whole);
            if (!IsRowFree(e))
                throw new DbTranslationException(String.Concat("\"", whole.ToString(), "\": ", what, " must be a constant (it is part of the SQL text)"), whole);
            return DbEval.Evaluate(e);
        }

        int ShapeInt(Expression e, Expression whole, String what) => Convert.ToInt32(ShapeConstant(e, whole, what), CultureInfo.InvariantCulture);

        static DbLiteralNode Lit(Object v, in DbColumnType t) => new DbLiteralNode { Value = v, Type = t };

        static DbFunctionNode F(DbSqlFunction f, in DbColumnType t, params DbExprNode[] args) => new DbFunctionNode { Function = f, Args = args, Type = t };

        static DbExprNode Bin(DbBinaryOp op, DbExprNode l, DbExprNode r, in DbColumnType t, bool integer = false) => new DbBinaryNode { Op = op, Left = l, Right = r, Type = t, Integer = integer };

        /// <summary>
        /// The argument compared / searched by code point
        /// </summary>
        static DbExprNode Ord(DbExprNode n) => F(DbSqlFunction.Ordinal, n.Type, n);

        /// <summary>
        /// CASE WHEN when THEN then END (ELSE NULL)
        /// </summary>
        static DbExprNode CaseNull(DbExprNode when, DbExprNode then, in DbColumnType t) => new DbCaseNode { Cases = [(when, then)], Else = null, Type = t };

        static bool IsNonZeroLiteral(DbExprNode n) => n is DbLiteralNode l && l.Value is IConvertible c && l.Value is not String && l.Value is not bool && c.ToDouble(CultureInfo.InvariantCulture) != 0;

        #endregion//Literals and guards

        #region Operators inside expansions

        /// <summary>
        /// A comparison inside an expansion: null safe like C# (null == null is true, null &gt; 1 is false), text ordinal
        /// </summary>
        DbExprNode ExpansionCompare(Expression l, Expression r, DbBinaryOp op)
        {
            var left = Expr(l);
            var right = Expr(r);
            if (StripConvert(l).Type == typeof(String) || StripConvert(r).Type == typeof(String))
                left = Ord(left);
            var nullable = (CanBeNull(l.Type) && left is not DbLiteralNode { Value: not null }) || (CanBeNull(r.Type) && right is not DbLiteralNode { Value: not null });
            if (op == DbBinaryOp.Equal || op == DbBinaryOp.NotEqual)
            {
                if (nullable)
                    return new DbFunctionNode { Function = op == DbBinaryOp.Equal ? DbSqlFunction.NullSafeEqual : DbSqlFunction.NullSafeNotEqual, Args = [left, right], IsPredicate = true, Type = BoolType };
                return Bin(op, left, right, BoolType);
            }
            var cmp = Bin(op, left, right, BoolType);
            return nullable ? F(DbSqlFunction.FalseIfNull, BoolType, cmp) : cmp;
        }

        static bool IsIntegerConvert(Expression e) => e is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null } u && IsIntegerType(u.Operand.Type);

        /// <summary>
        /// Arithmetic inside an expansion: integers converted to double are cast where the server would compute in integers / decimals,
        /// a divisor that isn't a non zero constant is NULLIF(b, 0) (NULL on every server, never a PostgreSql error)
        /// </summary>
        void ExpansionArith(BinaryExpression b, DbBinaryOp op, ref DbExprNode l, ref DbExprNode r)
        {
            if (IsDouble(b.Type))
            {
                var li = IsIntegerConvert(b.Left) && l is not DbLiteralNode && l is not DbParameterNode;
                var ri = IsIntegerConvert(b.Right) && r is not DbLiteralNode && r is not DbParameterNode;
                var both = IsIntegerConvert(b.Left) && IsIntegerConvert(b.Right);
                if (li && (op == DbBinaryOp.Divide || both))
                    l = new DbCastNode { Value = l, Type = DoubleType };
                if (ri && op == DbBinaryOp.Divide && !(both && li))
                    r = new DbCastNode { Value = r, Type = DoubleType };
            }
            if ((op == DbBinaryOp.Divide || op == DbBinaryOp.Modulo) && !IsNonZeroLiteral(r))
                r = F(DbSqlFunction.NullIf, r.Type, r, Lit(0, r.Type));
        }

        /// <summary>
        /// Bit operators on integers: signed 64 bit on every server
        /// </summary>
        DbExprNode Bits(BinaryExpression b, DbSqlFunction f)
        {
            var l = Expr(b.Left);
            var r = IsRowFree(b.Right) ? ValueHole(b.Right, l as DbColumnNode) : Expr(b.Right);
            return F(f, DbMapping.OfClr(b.Type), l, r);
        }

        /// <summary>
        /// a &lt;&lt; n / a &gt;&gt; n: n is a constant 0 .. 63 (part of the SQL text)
        /// </summary>
        DbExprNode Shift(BinaryExpression b, DbSqlFunction f)
        {
            var n = ShapeInt(b.Right, b, "a shift count");
            if (n < 0 || n > 63)
                throw new DbTranslationException(String.Concat("\"", b.ToString(), "\": the shift count must be 0 .. 63"), b);
            return F(f, DbMapping.OfClr(b.Type), Expr(b.Left), Lit(n, IntType));
        }

        #endregion//Operators inside expansions

        #region [DbFunction] calls

        /// <summary>
        /// Substitutes the parameters of an expansion lambda (and the Sql.Let locals) with expressions, collecting the body constants
        /// </summary>
        sealed class Expander : ExpressionVisitor
        {
            readonly DbExpressionTranslator T;
            readonly Dictionary<ParameterExpression, Expression> Map;

            public Expander(DbExpressionTranslator t, Dictionary<ParameterExpression, Expression> map)
            {
                T = t;
                Map = map;
            }

            protected override Expression VisitParameter(ParameterExpression node) => Map.TryGetValue(node, out var v) ? v : node;

            protected override Expression VisitConstant(ConstantExpression node)
            {
                (T.BodyConsts ??= new HashSet<ConstantExpression>(ReferenceEqualityComparer.Instance)).Add(node);
                return node;
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.DeclaringType == typeof(Sql) && node.Method.Name == nameof(Sql.Let) && node.Arguments.Count == 2)
                {
                    var value = Visit(node.Arguments[0]);
                    var l = AsLambda(node.Arguments[1]);
                    Map[l.Parameters[0]] = value;
                    return Visit(l.Body);
                }
                return base.VisitMethodCall(node);
            }

            protected override Expression VisitBinary(BinaryExpression node)
            {
                var r = base.VisitBinary(node);
                if ((r.NodeType == ExpressionType.Divide || r.NodeType == ExpressionType.Modulo) && IsIntegerType(Nullable.GetUnderlyingType(r.Type) ?? r.Type))
                {
                    var right = StripConvert(((BinaryExpression)r).Right);
                    if (!(right is ConstantExpression c && c.Value is IConvertible v && v.ToDouble(CultureInfo.InvariantCulture) != 0))
                        (T.NoHoist ??= new HashSet<Expression>(ReferenceEqualityComparer.Instance)).Add(r);
                }
                return r;
            }
        }

        /// <summary>
        /// Sql.Let(value, x => body) in a query expression: body with x = value
        /// </summary>
        DbExprNode Let(MethodCallExpression c)
        {
            var l = AsLambda(c.Arguments[1]);
            var map = new Dictionary<ParameterExpression, Expression> { [l.Parameters[0]] = c.Arguments[0] };
            return Expr(new Expander(this, map).Visit(l.Body));
        }

        DbExprNode FunctionCall(MethodCallExpression c, DbFunctionInfo fi)
        {
            if (fi.Error != null)
                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": [DbFunction] ", fi.Text, ": ", fi.Error), c);
            if (fi.Extern)
                return ExternCall(c, fi);
            if (Expanding.Contains(fi.Method))
                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": [DbFunction] ", fi.Text, " calls itself (directly or through other functions): recursion can't be expanded"), c);
            var l = fi.Expansion;
            var map = new Dictionary<ParameterExpression, Expression>();
            for (var i = 0; i < l.Parameters.Count; ++i)
                map[l.Parameters[i]] = c.Arguments[i];
            var body = new Expander(this, map).Visit(l.Body);
            if (body.Type != c.Type)
                body = Expression.Convert(body, c.Type);
            Expanding.Add(fi.Method);
            ++InExpansion;
            try
            {
                return Expr(body);
            }
            finally
            {
                --InExpansion;
                Expanding.RemoveAt(Expanding.Count - 1);
            }
        }

        /// <summary>
        /// An extern mapping: a call of the server function, quoted and schema qualified
        /// </summary>
        DbExprNode ExternCall(MethodCallExpression c, DbFunctionInfo fi)
        {
            var a = fi.Attribute;
            var db = C.Db;
            var provider = db?.Provider?.Name;
            if (a.Provider != null && (db?.Provider != null ? db.Provider.Matches(a.Provider) == 0 : !String.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase)))
                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the extern function ", fi.Text, " (", a.Name, ") only exists on ", a.Provider, ", not on ", provider), c);
            var types = db?.Params?.FunctionTypes;
            if (types == null || !types.Contains(fi.Method.DeclaringType))
                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the extern function ", fi.Text, " (", a.Name, ") is not checked: add typeof(", fi.Method.DeclaringType?.Name, ") to DbParams.FunctionTypes"), c);
            var args = c.Arguments;
            var list = new DbExprNode[args.Count];
            for (var i = 0; i < list.Length; ++i)
                list[i] = Expr(args[i]);
            var sb = new System.Text.StringBuilder();
            var schema = a.Schema ?? db?.Schema;
            if (!String.IsNullOrEmpty(schema) && D.SchemaFunctions)
                sb.Append(D.Quote(schema)).Append('.');
            sb.Append(D.Quote(a.Name)).Append('(');
            for (var i = 0; i < list.Length; ++i)
            {
                if (i > 0)
                    sb.Append(", ");
                sb.Append('{').Append(i.ToString(CultureInfo.InvariantCulture)).Append('}');
            }
            sb.Append(')');
            return new DbFunctionNode { TemplateText = sb.ToString(), Args = list, Type = DbMapping.OfClr(c.Type) };
        }

        #endregion//[DbFunction] calls

        #region Math.* and Sql.* library

        /// <summary>
        /// The whitelisted Math members with a column argument (null = not one of them)
        /// </summary>
        DbExprNode MathCall(MethodCallExpression c)
        {
            var a = c.Arguments;
            var rt = DbMapping.OfClr(c.Type);
            switch (c.Method.Name)
            {
                case nameof(Math.Abs) when a.Count == 1:
                    return F(DbSqlFunction.Abs, rt, Expr(a[0]));
                case nameof(Math.Sign) when a.Count == 1:
                    return F(DbSqlFunction.Sign, IntType, Expr(a[0]));
                case nameof(Math.Floor) when a.Count == 1:
                    return F(DbSqlFunction.Floor, rt, Expr(a[0]));
                case nameof(Math.Ceiling) when a.Count == 1:
                    return F(DbSqlFunction.Ceiling, rt, Expr(a[0]));
                case nameof(Math.Truncate) when a.Count == 1:
                    return F(DbSqlFunction.Truncate, rt, Expr(a[0]));
                case nameof(Math.Min) when a.Count == 2:
                    return F(DbSqlFunction.Least, rt, Expr(a[0]), Expr(a[1]));
                case nameof(Math.Max) when a.Count == 2:
                    return F(DbSqlFunction.Greatest, rt, Expr(a[0]), Expr(a[1]));
                case nameof(Math.Clamp) when a.Count == 3:
                    return F(DbSqlFunction.Least, rt, F(DbSqlFunction.Greatest, rt, Expr(a[0]), Expr(a[1])), Expr(a[2]));
            }
            return null;
        }

        /// <summary>
        /// SIGN(x) * FLOOR(ABS(x) * 10^d + 0.5) / 10^d (the same formula as the C# implementation of Sql.Round(double, int))
        /// </summary>
        static DbExprNode RoundDouble(DbExprNode x, int d)
        {
            var p = Lit(Sql.PowerOf10(d), DoubleType);
            var scaled = Bin(DbBinaryOp.Add, Bin(DbBinaryOp.Multiply, F(DbSqlFunction.Abs, DoubleType, x), p, DoubleType), Lit(0.5, DoubleType), DoubleType);
            var num = Bin(DbBinaryOp.Multiply, F(DbSqlFunction.Sign, IntType, x), F(DbSqlFunction.Floor, DoubleType, scaled), DoubleType);
            return Bin(DbBinaryOp.Divide, num, p, DoubleType);
        }

        static readonly DbColumnType DateTimeType = new DbColumnType(DbTypeKind.DateTime, 0, 6);

        static DbExprNode Between(DbExprNode x, DbExprNode lo, DbExprNode hi) => new DbFunctionNode { Function = DbSqlFunction.Between, Args = [x, lo, hi], Type = BoolType, IsPredicate = true };

        /// <summary>
        /// Floored integer division of d by a positive k (C# Sql.FloorDiv: -1 tick is -1 s), exact on 64 bit integers: (d - ((d % k) + k) % k) / k
        /// </summary>
        static DbExprNode FloorDiv(DbExprNode d, long k)
        {
            var kn = Lit(k, LongType);
            var mod = Bin(DbBinaryOp.Modulo, Bin(DbBinaryOp.Add, Bin(DbBinaryOp.Modulo, d, kn, LongType), kn, LongType), kn, LongType);
            return Bin(DbBinaryOp.Divide, Bin(DbBinaryOp.Subtract, d, mod, LongType), kn, LongType, true);
        }

        /// <summary>
        /// Sql.AddSeconds / AddHours / AddDays / AddMonths of ticks ([DbRoundtrip] on MySql / PostgreSql): ticks + n * unit (exact), months on the
        /// server's date time with the 100 ns digit added back; NULL outside Sql.MinDate .. Sql.MaxDate like the C# functions
        /// </summary>
        DbExprNode AddTicks(DbSqlFunction f, DbExprNode ticks, Expression count)
        {
            var n = Expr(count);
            if (f == DbSqlFunction.AddMonths)
            {
                var r = F(DbSqlFunction.AddMonths, DateTimeType, F(DbSqlFunction.TicksToDateTime, DateTimeType, ticks), n);
                var back = Bin(DbBinaryOp.Add, F(DbSqlFunction.DateTimeToTicks, LongType, r), Bin(DbBinaryOp.Modulo, ticks, Lit(D.NativeDateTicks, LongType), LongType), LongType);
                return CaseNull(Between(r, Lit(Sql.MinDate, DateTimeType), Lit(Sql.MaxDate, DateTimeType)), back, LongType);
            }
            var unit = f switch
            {
                DbSqlFunction.AddSeconds => TimeSpan.TicksPerSecond,
                DbSqlFunction.AddHours => TimeSpan.TicksPerHour,
                _ => TimeSpan.TicksPerDay,
            };
            var limit = Sql.MaxDate.Ticks / unit;
            var sum = Bin(DbBinaryOp.Add, ticks, Bin(DbBinaryOp.Multiply, n, Lit(unit, LongType), LongType), LongType);
            var inRange = CaseNull(Between(sum, Lit(Sql.MinDate.Ticks, LongType), Lit(Sql.MaxDate.Ticks, LongType)), sum, LongType);
            return CaseNull(Between(n, Lit(-limit, LongType), Lit(limit, LongType)), inRange, LongType);
        }

        /// <summary>
        /// The Sql.* library functions (null = not one of them)
        /// </summary>
        DbExprNode LibraryCall(MethodCallExpression c)
        {
            var a = c.Arguments;
            var n = a.Count;
            var rt = DbMapping.OfClr(c.Type);
            switch (c.Method.Name)
            {
                case nameof(Sql.Let) when n == 2:
                    return Let(c);
                case nameof(Sql.CharLength):
                    return F(DbSqlFunction.Length, LongType, Expr(a[0]));
                case nameof(Sql.TrimSpaces):
                    return F(DbSqlFunction.TrimSpaces, rt, Expr(a[0]));
                case nameof(Sql.Substring) when n == 3:
                    return F(DbSqlFunction.SubstringClamped, rt, Expr(a[0]), Expr(a[1]), Expr(a[2]));
                case nameof(Sql.Left):
                    return F(DbSqlFunction.Left, rt, Expr(a[0]), Expr(a[1]));
                case nameof(Sql.Right):
                    return F(DbSqlFunction.Right, rt, Expr(a[0]), Expr(a[1]));
                case nameof(Sql.PadLeft):
                    return F(DbSqlFunction.PadLeft, rt, Expr(a[0]), Expr(a[1]), Expr(a[2]));
                case nameof(Sql.PadRight):
                    return F(DbSqlFunction.PadRight, rt, Expr(a[0]), Expr(a[1]), Expr(a[2]));
                case nameof(Sql.Repeat):
                    return F(DbSqlFunction.Repeat, rt, Expr(a[0]), Expr(a[1]));
                case nameof(Sql.SplitPart):
                    {
                        var sep = a[1];
                        if (!IsRowFree(sep))
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the separator of Sql.SplitPart must be a C# value or a constant"), c);
                        DbExprNode sepNode;
                        if (TryBodyLiteral(sep, out var lit))
                        {
                            if (lit is DbLiteralNode { Value: String s } && s.Length == 0)
                                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the separator of Sql.SplitPart can't be empty"), c);
                            sepNode = lit;
                        }
                        else
                            sepNode = ValueHole(Expression.Call(CheckSeparatorMethod, sep), null);
                        var s0 = Ord(Expr(a[0]));
                        return F(DbSqlFunction.SplitPart, rt, s0, sepNode, Expr(a[2]), Expr(Expression.Call(CharLengthMethod, sep)));
                    }
                case nameof(Sql.Position):
                    return F(DbSqlFunction.Position, LongType, Ord(Expr(a[0])), Expr(a[1]));
                case nameof(Sql.Contains):
                    return new DbFunctionNode { Function = DbSqlFunction.Contains, Args = [Ord(Expr(a[0])), Expr(a[1])], Type = BoolType, IsPredicate = true };
                case nameof(Sql.StartsWith):
                    return new DbFunctionNode { Function = DbSqlFunction.StartsWith, Args = [Ord(Expr(a[0])), Expr(a[1]), Expr(Expression.Call(CharLengthMethod, a[1]))], Type = BoolType, IsPredicate = true };
                case nameof(Sql.EndsWith):
                    return new DbFunctionNode { Function = DbSqlFunction.EndsWith, Args = [Ord(Expr(a[0])), Expr(a[1]), Expr(Expression.Call(CharLengthMethod, a[1]))], Type = BoolType, IsPredicate = true };
                case nameof(Sql.Occurrences):
                    return F(DbSqlFunction.Occurrences, LongType, Ord(Expr(a[0])), Expr(a[1]), Expr(Expression.Call(CharLengthMethod, a[1])));
                case nameof(Sql.Replace):
                    return F(DbSqlFunction.Replace, rt, Ord(Expr(a[0])), Expr(a[1]), Expr(a[2]));
                case nameof(Sql.Concat):
                    {
                        var parts = new List<DbExprNode>();
                        if (n == 1 && StripConvert(a[0]) is NewArrayExpression na)
                            foreach (var x in na.Expressions)
                                parts.Add(Expr(x));
                        else if (n == 1)
                            throw Unsupported(c, "Sql.Concat with an array that isn't listed in the call");
                        else
                            foreach (var x in a)
                                parts.Add(Expr(x));
                        return new DbConcatNode { Parts = parts, Type = rt };
                    }
                case nameof(Sql.ToText):
                    return F(DbSqlFunction.ToText, rt, Expr(a[0]));
                case nameof(Sql.FormatFixed):
                    {
                        var d = ShapeInt(a[1], c, "the digits of Sql.FormatFixed");
                        if (d < 0 || d > 10)
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the digits of Sql.FormatFixed must be 0 .. 10"), c);
                        var x = Expr(a[0]);
                        var r = IsDouble(a[0].Type) ? RoundDouble(x, d) : F(DbSqlFunction.RoundDecimal, x.Type, x, Lit(d, IntType));
                        return F(DbSqlFunction.FormatFixed, rt, r, Lit(d, IntType));
                    }
                case nameof(Sql.TryParseInt):
                    return F(DbSqlFunction.TryParseInt, rt, Expr(a[0]));
                case nameof(Sql.TryParseLong):
                    return F(DbSqlFunction.TryParseLong, rt, Expr(a[0]));
                case nameof(Sql.Sha256Hex):
                    return F(DbSqlFunction.Sha256Hex, rt, Expr(a[0]));
                case nameof(Sql.NullIf):
                    {
                        var x = Expr(a[0]);
                        if (a[0].Type == typeof(String))
                            x = Ord(x);
                        return F(DbSqlFunction.NullIf, rt, x, Expr(a[1]));
                    }
                case nameof(Sql.SafeDivide):
                    {
                        var integer = IsIntegerType(a[0].Type);
                        var div = Expr(a[1]);
                        var num = Expr(a[0]);
                        var zero = Expr(a[2]);
                        return new DbCaseNode { Cases = [(Bin(DbBinaryOp.Equal, div, Lit(0, div.Type), BoolType), zero)], Else = Bin(DbBinaryOp.Divide, num, div, rt, integer), Type = rt };
                    }
                case nameof(Sql.Mod):
                    {
                        var x = Expr(a[0]);
                        var y = Expr(a[1]);
                        return Bin(DbBinaryOp.Modulo, x, F(DbSqlFunction.NullIf, y.Type, y, Lit(0, y.Type)), rt);
                    }
                case nameof(Sql.Round) when n == 2:
                    {
                        var d = ShapeInt(a[1], c, "the digits of Sql.Round");
                        if (d < 0 || d > 10)
                            throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": the digits of Sql.Round must be 0 .. 10"), c);
                        var x = Expr(a[0]);
                        return IsDouble(a[0].Type) ? RoundDouble(x, d) : F(DbSqlFunction.RoundDecimal, rt, x, Lit(d, IntType));
                    }
                case nameof(Sql.Floor):
                    return F(DbSqlFunction.Floor, rt, Expr(a[0]));
                case nameof(Sql.Ceiling):
                    return F(DbSqlFunction.Ceiling, rt, Expr(a[0]));
                case nameof(Sql.Truncate) when n == 1:
                    return F(DbSqlFunction.Truncate, rt, Expr(a[0]));
                case nameof(Sql.Truncate) when n == 2:
                    {
                        var unit = (DbTimeUnit)ShapeConstant(a[1], c, "the unit of Sql.Truncate");
                        // (a ticks argument as a server date time: the truncated result has no digit below the microsecond, it is exact)
                        return F(DbSqlFunction.TruncateTime, DateTimeType, NativeDate(Expr(a[0]), a[0].Type), Lit(unit, IntType));
                    }
                case nameof(Sql.Abs):
                    return F(DbSqlFunction.Abs, rt, Expr(a[0]));
                case nameof(Sql.Sign):
                    return F(DbSqlFunction.Sign, IntType, Expr(a[0]));
                case nameof(Sql.Clamp):
                    {
                        var nullable = CanBeNull(a[0].Type);
                        var g = F(nullable ? DbSqlFunction.GreatestNullable : DbSqlFunction.Greatest, rt, Expr(a[0]), Expr(a[1]));
                        return F(nullable ? DbSqlFunction.LeastNullable : DbSqlFunction.Least, rt, g, Expr(a[2]));
                    }
                case nameof(Sql.Ln):
                case nameof(Sql.Log10):
                    {
                        var x = Expr(a[0]);
                        return CaseNull(Bin(DbBinaryOp.Greater, x, Lit(0, IntType), BoolType), F(c.Method.Name == nameof(Sql.Ln) ? DbSqlFunction.Ln : DbSqlFunction.Log10, DoubleType, x), DoubleType);
                    }
                case nameof(Sql.Sqrt):
                    {
                        var x = Expr(a[0]);
                        return CaseNull(Bin(DbBinaryOp.GreaterOrEqual, x, Lit(0, IntType), BoolType), F(DbSqlFunction.Sqrt, DoubleType, x), DoubleType);
                    }
                case nameof(Sql.Asin):
                    {
                        var x = Expr(a[0]);
                        var between = new DbFunctionNode { Function = DbSqlFunction.Between, Args = [x, Lit(-1, IntType), Lit(1, IntType)], Type = BoolType, IsPredicate = true };
                        return CaseNull(between, F(DbSqlFunction.Asin, DoubleType, x), DoubleType);
                    }
                case nameof(Sql.Exp):
                    return F(DbSqlFunction.Exp, DoubleType, Expr(a[0]));
                case nameof(Sql.Sin):
                    return F(DbSqlFunction.Sin, DoubleType, Expr(a[0]));
                case nameof(Sql.Cos):
                    return F(DbSqlFunction.Cos, DoubleType, Expr(a[0]));
                case nameof(Sql.Atan2):
                    return F(DbSqlFunction.Atan2, DoubleType, Expr(a[0]), Expr(a[1]));
                case nameof(Sql.Radians):
                    return F(DbSqlFunction.Radians, DoubleType, Expr(a[0]));
                case nameof(Sql.UtcNow):
                    return F(DbSqlFunction.Now, DateTimeType);
                case nameof(Sql.AddSeconds):
                case nameof(Sql.AddHours):
                case nameof(Sql.AddDays):
                case nameof(Sql.AddMonths):
                    {
                        var f = c.Method.Name switch
                        {
                            nameof(Sql.AddSeconds) => DbSqlFunction.AddSeconds,
                            nameof(Sql.AddHours) => DbSqlFunction.AddHours,
                            nameof(Sql.AddDays) => DbSqlFunction.AddDays,
                            _ => DbSqlFunction.AddMonths,
                        };
                        // a ticks argument ([DbRoundtrip] on MySql / PostgreSql): exact tick arithmetic, the result is ticks too
                        if (TicksArg(a[0], out var x0) is { } tk)
                            return AddTicks(f, tk, a[1]);
                        // (the result has the digits of the argument: datetime2(7) on SQL Server for a [DbRoundtrip] column)
                        var xa = x0 ?? Expr(a[0]);
                        var dt = xa.Type.Kind == DbTypeKind.DateTime && xa.Type.Precision > 6 ? xa.Type : DateTimeType;
                        var r = F(f, dt, xa, Expr(a[1]));
                        // out of range date math is NULL on every side (MySql DATETIME's range)
                        var range = new DbFunctionNode { Function = DbSqlFunction.Between, Args = [r, Lit(Sql.MinDate, DateTimeType), Lit(Sql.MaxDate, DateTimeType)], Type = BoolType, IsPredicate = true };
                        return CaseNull(range, r, dt);
                    }
                case nameof(Sql.DiffSeconds):
                    {
                        var t0 = TicksArg(a[0], out var x0);
                        var t1 = TicksArg(a[1], out var x1);
                        // a ticks argument: both as ticks, floored division (exact; the 100 ns digits count like in C#)
                        if (t0 != null || t1 != null)
                            return FloorDiv(Bin(DbBinaryOp.Subtract, t1 ?? TicksValue(a[1], x1), t0 ?? TicksValue(a[0], x0), LongType), TimeSpan.TicksPerSecond);
                        return F(DbSqlFunction.DiffSeconds, LongType, x0 ?? Expr(a[0]), x1 ?? Expr(a[1]));
                    }
                case nameof(Sql.UnixSeconds):
                    {
                        if (TicksArg(a[0], out var x0) is { } tk)
                            return FloorDiv(Bin(DbBinaryOp.Subtract, tk, Lit(DateTime.UnixEpoch.Ticks, LongType), LongType), TimeSpan.TicksPerSecond);
                        return F(DbSqlFunction.UnixSeconds, LongType, x0 ?? Expr(a[0]));
                    }
                case nameof(Sql.DatePart):
                    {
                        var part = (DbDatePart)ShapeConstant(a[1], c, "the part of Sql.DatePart");
                        return F(DbSqlFunction.DatePart, IntType, NativeDate(Expr(a[0]), a[0].Type), Lit(part, IntType));
                    }
                case nameof(Sql.ToDateOnly):
                    return F(DbSqlFunction.ToDateOnly, new DbColumnType(DbTypeKind.Date), NativeDate(Expr(a[0]), a[0].Type));
            }
            return null;
        }

        #endregion//Math.* and Sql.* library
    }
}
