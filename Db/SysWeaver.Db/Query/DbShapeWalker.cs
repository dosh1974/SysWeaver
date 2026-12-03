using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// The shape walk of a statement's recorded builder ops: a token stream (node kinds, types, members, closure types, parameter positions)
    /// hashed on the fly, and the constants of the expression trees in walk order (closure objects, literals: the hole sources of the call).
    /// One instance per thread (the walk is synchronous), no allocation once the lists have grown.
    /// Values are never part of the shape, except the "shape constants" of a few Sql markers (Sql.Raw text, Sql.Call name, Sql.Regex flag,
    /// Sql.Match columns, the table of a sub query), which are part of the SQL text.
    /// </summary>
    internal sealed class DbShapeWalker
    {
        [ThreadStatic]
        static DbShapeWalker Cached;

        public readonly List<UInt64> Tokens = new(64);
        public readonly List<ConstantExpression> Consts = new(16);
        public UInt64 Hash;
        readonly List<ParameterExpression> Params = new(4);
        Object[] ConstBuffer = new Object[16];

        public static DbShapeWalker Rent()
        {
            var w = Cached ?? new DbShapeWalker();
            Cached = null;
            w.Hash = 0x243F6A8885A308D3UL;
            return w;
        }

        public void Return()
        {
            Tokens.Clear();
            Consts.Clear();
            Params.Clear();
            Array.Clear(ConstBuffer);
            Cached = this;
        }

        /// <summary>
        /// The constant values of the walk (a reused buffer: valid until Return)
        /// </summary>
        public Object[] ConstValues()
        {
            var n = Consts.Count;
            if (ConstBuffer.Length < n)
                ConstBuffer = new Object[Math.Max(n, ConstBuffer.Length * 2)];
            var b = ConstBuffer;
            for (var i = 0; i < n; ++i)
                b[i] = Consts[i].Value;
            return b;
        }

        public ReadOnlySpan<UInt64> Span => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Tokens);

        public void Add(UInt64 v)
        {
            Tokens.Add(v);
            Hash = DbHash.Mix(Hash, v);
        }

        public void Add(String s) => Add(s == null ? 0x5A5AUL : DbHash.Text(s));

        /// <summary>
        /// A shape constant (an integer / enum value that is part of the SQL text)
        /// </summary>
        void AddValue(Object v) => Add(v switch
        {
            null => 0x5A5BUL,
            String s => DbHash.Text(s),
            Enum e => 0x1000000000UL ^ (UInt64)Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture),
            IConvertible c => 0x2000000000UL ^ (UInt64)c.ToInt64(System.Globalization.CultureInfo.InvariantCulture),
            _ => DbHash.Text(v.ToString()),
        });

        static UInt64 TypeToken(Type t) => (UInt64)t.TypeHandle.Value;

        static UInt64 MemberToken(MemberInfo m) => m switch
        {
            FieldInfo f => (UInt64)f.FieldHandle.Value,
            MethodBase mb => (UInt64)mb.MethodHandle.Value,
            PropertyInfo p => p.GetMethod != null ? (UInt64)p.GetMethod.MethodHandle.Value : DbHash.Mix((UInt64)p.MetadataToken, TypeToken(p.DeclaringType)),
            _ => DbHash.Mix((UInt64)m.MetadataToken, TypeToken(m.DeclaringType)),
        };

        /// <summary>
        /// Walk a lambda (its parameters are numbered by position)
        /// </summary>
        public void Lambda(LambdaExpression l)
        {
            if (l == null)
            {
                Add(0x77UL);
                return;
            }
            Add(0x4C414D42UL);
            var n = Params.Count;
            var count = DbLambdaParams.Count(l);
            for (var i = 0; i < count; ++i)
            {
                var p = DbLambdaParams.Get(l, i);
                Params.Add(p);
                Add(TypeToken(p.Type));
            }
            Visit(l.Body);
            Params.RemoveRange(n, Params.Count - n);
        }

        void Visit(Expression e)
        {
            if (e == null)
            {
                Add(0x99UL);
                return;
            }
            var nt = e.NodeType;
            Add(((UInt64)(uint)nt << 32) ^ TypeToken(e.Type));
            // the most common nodes by node type first (a type test against BinaryExpression / UnaryExpression ... walks the class hierarchy)
            switch (nt)
            {
                case ExpressionType.MemberAccess:
                    {
                        var m = (MemberExpression)e;
                        Add(MemberToken(m.Member));
                        Visit(m.Expression);
                        return;
                    }
                case ExpressionType.Constant:
                    {
                        var c = (ConstantExpression)e;
                        Consts.Add(c);
                        // a null LITERAL is part of the shape: the translator turns "== null" into IS NULL without a hole (a captured null is a
                        // hole and probed per call), so "x.A == null" and "x.A == \"a\"" must not share a cached statement
                        if (c.Value == null)
                            Add(0x4E554C4CUL);
                        return;
                    }
                case ExpressionType.Parameter:
                    {
                        var i = Params.LastIndexOf((ParameterExpression)e);
                        Add((UInt64)(i + 1));
                        return;
                    }
            }
            switch (e)
            {
                case BinaryExpression b:
                    Visit(b.Left);
                    Visit(b.Right);
                    if (b.Method != null)
                        Add(MemberToken(b.Method));
                    if (b.NodeType == ExpressionType.LeftShift || b.NodeType == ExpressionType.RightShift)
                        AddValue(DbEval.TryEvaluate(b.Right));     // the shift count is a literal of the SQL text
                    if (b.NodeType == ExpressionType.ArrayIndex && HasRow(b.Left))
                        AddKey(b.Right);                            // an index into a JSON document is part of the path text
                    return;
                case UnaryExpression u:
                    Visit(u.Operand);
                    if (u.Method != null)
                        Add(MemberToken(u.Method));
                    return;
                case MemberExpression m:
                    Add(MemberToken(m.Member));
                    Visit(m.Expression);
                    return;
                case ConstantExpression c:
                    Consts.Add(c);
                    return;
                case ParameterExpression p:
                    {
                        var i = Params.LastIndexOf(p);
                        Add((UInt64)(i + 1));
                        return;
                    }
                case MethodCallExpression c:
                    Add(MemberToken(c.Method));
                    Visit(c.Object);
                    if (c.Method.DeclaringType == typeof(Sql))
                        ShapeArgs(c);
                    // an indexer key into a JSON document (x.Tags[0], x.Counters["a"]) is part of the path text
                    if (c.Method.Name == "get_Item" && c.Object != null && c.Arguments.Count == 1 && HasRow(c.Object))
                        AddKey(c.Arguments[0]);
                    else if (c.Method.Name == nameof(System.Linq.Enumerable.ElementAt) && c.Object == null && c.Arguments.Count == 2 && HasRow(c.Arguments[0]))
                        AddKey(c.Arguments[1]);
                    foreach (var a in c.Arguments)
                        Visit(a);
                    return;
                case ConditionalExpression c:
                    Visit(c.Test);
                    Visit(c.IfTrue);
                    Visit(c.IfFalse);
                    return;
                case NewExpression n:
                    if (n.Constructor != null)
                        Add(MemberToken(n.Constructor));
                    foreach (var a in n.Arguments)
                        Visit(a);
                    if (n.Members != null)
                        foreach (var m in n.Members)
                            Add(MemberToken(m));
                    return;
                case NewArrayExpression na:
                    Add((UInt64)na.Expressions.Count);
                    foreach (var a in na.Expressions)
                        Visit(a);
                    return;
                case MemberInitExpression mi:
                    Visit(mi.NewExpression);
                    foreach (var b in mi.Bindings)
                    {
                        Add(MemberToken(b.Member));
                        if (b is MemberAssignment ma)
                            Visit(ma.Expression);
                    }
                    return;
                case ListInitExpression li:
                    Visit(li.NewExpression);
                    foreach (var i in li.Initializers)
                        foreach (var a in i.Arguments)
                            Visit(a);
                    return;
                case LambdaExpression l:
                    Lambda(l);
                    return;
                case TypeBinaryExpression tb:
                    Add(TypeToken(tb.TypeOperand));
                    Visit(tb.Expression);
                    return;
                case InvocationExpression iv:
                    Visit(iv.Expression);
                    foreach (var a in iv.Arguments)
                        Visit(a);
                    return;
                case IndexExpression ix:
                    Visit(ix.Object);
                    foreach (var a in ix.Arguments)
                        Visit(a);
                    return;
                default:
                    Add(DbHash.Text(e.ToString()));
                    return;
            }
        }

        /// <summary>
        /// True when the expression reads a lambda parameter (the row)
        /// </summary>
        static bool HasRow(Expression e)
        {
            for (; ; )
            {
                switch (e)
                {
                    case ParameterExpression:
                        return true;
                    case MemberExpression m:
                        e = m.Expression;
                        continue;
                    case UnaryExpression u:
                        e = u.Operand;
                        continue;
                    case MethodCallExpression c:
                        e = c.Object ?? (c.Arguments.Count > 0 ? c.Arguments[0] : null);
                        continue;
                    case BinaryExpression b when b.NodeType == ExpressionType.ArrayIndex:
                        e = b.Left;
                        continue;
                    default:
                        return false;
                }
            }
        }

        /// <summary>
        /// A key / index value as a shape constant (text keys hashed)
        /// </summary>
        void AddKey(Expression key)
        {
            var v = DbEval.TryEvaluate(key);
            if (v is String s)
                Add(s);
            else
                AddValue(v);
        }

        /// <summary>
        /// The shape constants of Sql markers (their value changes the text)
        /// </summary>
        void ShapeArgs(MethodCallExpression c)
        {
            var name = c.Method.Name;
            var args = c.Arguments;
            switch (name)
            {
                case nameof(Sql.Raw):
                case nameof(Sql.Call):
                    Add(DbEval.Evaluate(args[0]) as String);
                    return;
                case nameof(Sql.JsonValue):
                case nameof(Sql.JsonExists):
                case nameof(Sql.JsonQuery):
                case nameof(Sql.JsonContains):
                case nameof(Sql.JsonCount):
                    Add(DbEval.Evaluate(args[1]) as String);     // the path is part of the SQL text
                    return;
                case nameof(Sql.Regex):
                    if (args.Count > 2)
                        Add(DbEval.Evaluate(args[2]) is true ? 1UL : 2UL);
                    return;
                case nameof(Sql.Match):
                case nameof(Sql.MatchRank):
                    if (DbEval.Evaluate(args[1]) is String[] cols)
                        foreach (var s in cols)
                            Add(s);
                    return;
                // constants that change the SQL text (Round(x, 2) and Round(x, 3) are two statements)
                case nameof(Sql.Round):
                case nameof(Sql.FormatFixed):
                case nameof(Sql.DatePart):
                    if (args.Count == 2)
                        AddValue(DbEval.TryEvaluate(args[1]));
                    return;
                case nameof(Sql.Truncate):
                    if (args.Count == 2)
                        AddValue(DbEval.TryEvaluate(args[1]));
                    return;
            }
            if (args.Count > 0 && typeof(DbTable).IsAssignableFrom(args[0].Type))
            {
                var t = (DbTable)DbEval.Evaluate(args[0]);
                if (t != null)
                {
                    var k = t.Key;
                    Add((UInt64)(uint)k.GetHashCode());
                    Add((UInt64)(uint)t.Version);
                }
            }
        }
    }

    /// <summary>
    /// Slow path evaluation of expression parts that are part of the shape (Sql marker arguments) or have no parameter (constant folding)
    /// </summary>
    internal static class DbEval
    {
        /// <summary>
        /// Evaluate, null when it can't be evaluated without a row (the translator reports the expression)
        /// </summary>
        public static Object TryEvaluate(Expression e)
        {
            try
            {
                return Evaluate(e);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        public static Object Evaluate(Expression e)
        {
            switch (e)
            {
                case null:
                    return null;
                case ConstantExpression c:
                    return c.Value;
                case MemberExpression m:
                    {
                        var o = m.Expression == null ? null : Evaluate(m.Expression);
                        if (m.Expression != null && o == null)
                            return null;
                        return m.Member switch
                        {
                            FieldInfo f => f.GetValue(o),
                            PropertyInfo p => p.GetValue(o),
                            _ => Compile(e),
                        };
                    }
                case UnaryExpression u when u.NodeType == ExpressionType.Convert && u.Method == null && !u.Type.IsValueType:
                    return Evaluate(u.Operand);
                case NewArrayExpression na when na.NodeType == ExpressionType.NewArrayInit:
                    {
                        var a = Array.CreateInstance(na.Type.GetElementType(), na.Expressions.Count);
                        for (var i = 0; i < a.Length; ++i)
                            a.SetValue(Evaluate(na.Expressions[i]), i);
                        return a;
                    }
            }
            return Compile(e);
        }

        static Object Compile(Expression e) => Expression.Lambda<Func<Object>>(Expression.Convert(e, typeof(Object))).Compile()();
    }
}
