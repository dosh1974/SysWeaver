using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// JSON documents (_docs/09_Json.md): member chains / indexers on [DbJson] members become typed paths (DbJsonNode), Contains / Count /
    /// Any on arrays inside documents become array tests, Any(e => ...) predicates are translated with the element as their row.
    /// </summary>
    internal sealed partial class DbExpressionTranslator
    {
        /// <summary>
        /// The element parameter of the Any(e => ...) predicate being translated (null outside one)
        /// </summary>
        ParameterExpression JsonElement;

        static readonly MethodInfo JsonCompareMethod = typeof(DbJson).GetMethod(nameof(DbJson.CompareText), BindingFlags.NonPublic | BindingFlags.Static);
        static readonly MethodInfo JsonStoredMethod = typeof(DbJson).GetMethod(nameof(DbJson.StoredText), BindingFlags.NonPublic | BindingFlags.Static);
        static readonly MethodInfo JsonInstantMethod = typeof(DbJson).GetMethod(nameof(DbJson.Instant), BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>
        /// A place inside a JSON document: the document node (null = the current Any element), the steps, the CLR type there, the member
        /// the last step came from (attributes: length)
        /// </summary>
        struct JsonRef
        {
            public DbExprNode Doc;
            public List<DbJsonStep> Steps;
            public Type Type;
            public MemberInfo Last;

            public readonly bool IsElement => Doc == null;
            public readonly DbJsonPath Path => new(Steps.ToArray());
        }

        bool TryJsonRef(Expression e, out JsonRef r)
        {
            r = default;
            if (e == null)
                return false;
            var s = StripConvert(e);
            switch (s)
            {
                case ParameterExpression p when p == JsonElement:
                    r = new JsonRef { Steps = new List<DbJsonStep>(), Type = p.Type };
                    return true;
                case MemberExpression m:
                    {
                        var inner = StripConvert(m.Expression);
                        if (inner is ParameterExpression p && p != JsonElement)
                        {
                            var scope = ScopeOf(p);
                            if (scope == null)
                                return false;
                            var col = Column(scope, m.Member, m);
                            if (col.Type.Kind != DbTypeKind.Json)
                                return false;
                            r = new JsonRef { Doc = col, Steps = new List<DbJsonStep>(), Type = m.Type, Last = m.Member };
                            return true;
                        }
                        if (inner != null && Nullable.GetUnderlyingType(inner.Type) != null && m.Member.Name == "Value")
                            return TryJsonRef(inner, out r);
                        if (!TryJsonRef(inner, out r))
                            return false;
                        if (IsCollection(r.Type) || IsScalar(r.Type))
                            return false;
                        var name = DbJson.PropertyName(m.Member)
                            ?? throw new DbTranslationException(String.Concat("\"", e.ToString(), "\": ", m.Member.Name, " is not stored in the document (", DbJson.Serializer.Name, " doesn't write it)"), e, m.Member.Name);
                        r.Steps.Add(new DbJsonStep(name));
                        r.Type = m.Type;
                        r.Last = m.Member;
                        return true;
                    }
                case MethodCallExpression c when c.Arguments.Count == 1 && c.Object != null && c.Method.Name == "get_Item"
                        || c.Arguments.Count == 2 && c.Object == null && c.Method.DeclaringType == typeof(Enumerable) && c.Method.Name == nameof(Enumerable.ElementAt):
                    {
                        var src = c.Object ?? c.Arguments[0];
                        var key = c.Object != null ? c.Arguments[0] : c.Arguments[1];
                        if (!TryJsonRef(src, out r))
                            return false;
                        if (!IsRowFree(key))
                            throw Unsupported(e, "a JSON index / key that depends on the row", "use a constant");
                        r.Steps.Add(StepOf(DbEval.Evaluate(key), e));
                        r.Type = c.Type;
                        r.Last = null;
                        return true;
                    }
                case BinaryExpression b when b.NodeType == ExpressionType.ArrayIndex:
                    {
                        if (!TryJsonRef(b.Left, out r))
                            return false;
                        if (!IsRowFree(b.Right))
                            throw Unsupported(e, "a JSON index that depends on the row", "use a constant");
                        r.Steps.Add(StepOf(DbEval.Evaluate(b.Right), e));
                        r.Type = b.Type;
                        r.Last = null;
                        return true;
                    }
            }
            return false;
        }

        static DbJsonStep StepOf(Object key, Expression e) => key switch
        {
            int i when i >= 0 => new DbJsonStep(i),
            long l when l >= 0 && l <= int.MaxValue => new DbJsonStep((int)l),
            String s => new DbJsonStep(s),
            _ => throw Unsupported(e, String.Concat("the JSON key ", key?.ToString() ?? "null"), "an array index >= 0 or a member name"),
        };

        static bool IsScalar(Type t) => DbJson.IsQueryable(t);

        static bool IsCollection(Type t) => t != typeof(String) && !IsDictionary(t) && typeof(IEnumerable).IsAssignableFrom(t);

        static bool IsDictionary(Type t)
        {
            if (typeof(IDictionary).IsAssignableFrom(t))
                return true;
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
                    return true;
            return false;
        }

        /// <summary>
        /// The typed scalar node of a place (Value, or Element inside an Any predicate)
        /// </summary>
        DbJsonNode JsonScalar(in JsonRef r, Expression e)
            => DbJsonPaths.Scalar(r.IsElement ? DbJsonOp.Element : DbJsonOp.Value, r.Doc, r.Path, r.Type, r.Last)
               ?? throw Unsupported(e, String.Concat("a JSON value of type ", (Nullable.GetUnderlyingType(r.Type) ?? r.Type).Name));

        /// <summary>
        /// A place as an expression: a scalar (typed value) or a sub document
        /// </summary>
        DbExprNode JsonPlace(in JsonRef r, Expression e)
        {
            if (IsScalar(r.Type))
                return JsonScalar(r, e);
            if (r.IsElement)
                throw Unsupported(e, "a sub document of an array element", "compare its scalar members");
            return new DbJsonNode { Op = DbJsonOp.Query, Doc = r.Doc, Path = r.Path, Type = new DbColumnType(DbTypeKind.Json) };
        }

        /// <summary>
        /// Member access inside a document: a typed value, a sub document, Count / Length of an array, HasValue
        /// </summary>
        bool TryJsonMember(MemberExpression m, out DbExprNode node)
        {
            node = null;
            var name = m.Member.Name;
            var inner = StripConvert(m.Expression);
            if (inner == null)
                return false;
            if ((name == "Count" || name == "Length") && IsCollection(inner.Type) && TryJsonRef(inner, out var a))
            {
                node = JsonArray(DbJsonOp.Count, a, null, m);
                return true;
            }
            if (name == "HasValue" && Nullable.GetUnderlyingType(inner.Type) != null && TryJsonRef(inner, out var h) && (h.Steps.Count > 0 || h.IsElement))
            {
                node = new DbUnaryNode { Op = DbUnaryOp.IsNotNull, Operand = JsonPlace(h, inner), Type = new DbColumnType(DbTypeKind.Bool) };
                return true;
            }
            // a scalar document ([DbJson] int, String ...) is compared by its value; other documents are the column
            if (!TryJsonRef(m, out var r) || (r.Steps.Count == 0 && !r.IsElement && !IsScalarDocument(r)))
                return false;
            node = JsonPlace(r, m);
            return true;
        }

        static bool IsScalarDocument(in JsonRef r) => r.Steps.Count == 0 && r.Doc is DbColumnNode { Column.Type.IsJsonScalar: true } && IsScalar(r.Type);

        /// <summary>
        /// An array test of a place (Contains / Count / Any); the place must be an array in the document
        /// </summary>
        DbJsonNode JsonArray(DbJsonOp op, in JsonRef r, DbExprNode arg, Expression e, DbJsonScalar scalar = DbJsonScalar.String)
        {
            if (r.IsElement)
                throw Unsupported(e, "an array inside an array element", "only scalar members of the elements can be tested");
            return new DbJsonNode
            {
                Op = op,
                Doc = r.Doc,
                Path = r.Path,
                Arg = arg,
                Scalar = scalar,
                Type = op == DbJsonOp.Count ? new DbColumnType(DbTypeKind.Int32) : new DbColumnType(DbTypeKind.Bool),
            };
        }

        /// <summary>
        /// Calls on places inside a document: indexers, Contains / Any / Count on arrays
        /// </summary>
        bool TryJsonCall(MethodCallExpression c, out DbExprNode node)
        {
            node = null;
            var name = c.Method.Name;
            var args = c.Arguments;
            var linq = c.Method.DeclaringType == typeof(Enumerable);
            if (name == "get_Item" || (linq && name == nameof(Enumerable.ElementAt)))
            {
                if (!TryJsonRef(c, out var r))
                    return false;
                node = JsonPlace(r, c);
                return true;
            }
            Expression src;
            if (name == nameof(Enumerable.Contains))
            {
                Expression item;
                if (linq && args.Count == 2)
                    (src, item) = (args[0], args[1]);
                else if (!linq && c.Object != null && args.Count == 1 && !IsDictionary(c.Object.Type))
                    (src, item) = (c.Object, args[0]);
                else
                    return false;
                if (!IsCollection(StripConvert(src).Type) || !TryJsonRef(src, out var r))
                    return false;
                var et = ElementOf(StripConvert(src).Type) ?? item.Type;
                if (!IsScalar(et))
                    throw Unsupported(c, "Contains of a non scalar element in a JSON array", "use Any(e => ...) on its members");
                if (!IsRowFree(item))
                    throw Unsupported(c, "Contains of a value that depends on the row in a JSON array");
                var probe = JsonProbe(r.Doc, et, c);
                node = JsonArray(DbJsonOp.Contains, r, JsonParameter(probe, item), c, probe.Scalar);
                return true;
            }
            if (linq && (name == nameof(Enumerable.Any) || name == nameof(Enumerable.Count) || name == nameof(Enumerable.LongCount)) && args.Count >= 1)
            {
                src = args[0];
                if (!IsCollection(StripConvert(src).Type) || !TryJsonRef(src, out var r))
                    return false;
                if (name != nameof(Enumerable.Any))
                {
                    if (args.Count != 1)
                        throw Unsupported(c, "Count with a predicate on a JSON array", "use Any(e => ...)");
                    node = JsonArray(DbJsonOp.Count, r, null, c);
                    return true;
                }
                if (args.Count == 1)
                {
                    node = JsonArray(DbJsonOp.Any, r, null, c);
                    return true;
                }
                if (JsonElement != null)
                    throw Unsupported(c, "Any inside the predicate of Any on a JSON array");
                var pred = AsLambda(args[1]);
                JsonElement = pred.Parameters[0];
                try
                {
                    var body = Expr(pred.Body);
                    node = JsonArray(DbJsonOp.Any, r, body, c);
                }
                finally
                {
                    JsonElement = null;
                    RowFree.Clear();
                }
                return true;
            }
            return false;
        }

        /// <summary>
        /// How an element of an array is tested (a date time with an offset: by its stored text)
        /// </summary>
        DbJsonNode JsonProbe(DbExprNode doc, Type element, Expression e)
        {
            var n = JsonScalar(new JsonRef { Doc = doc, Steps = new List<DbJsonStep>(), Type = element }, e);
            return n.Scalar != DbJsonScalar.Instant ? n : new DbJsonNode { Op = n.Op, Doc = n.Doc, Path = n.Path, Scalar = DbJsonScalar.String, Type = new DbColumnType(DbTypeKind.String, 0) };
        }

        /// <summary>
        /// The parameter an array element is compared with: text formats (DateTime, Guid ...) as the document's text, enums as numbers (or names),
        /// decimals cast to the path's decimal type (MySql uses the index only for a DECIMAL value)
        /// </summary>
        DbExprNode JsonParameter(DbJsonNode path, Expression value)
        {
            var hole = ValueHole(JsonValueExpression(path, value, true), null);
            return path.Scalar == DbJsonScalar.Decimal && hole is DbParameterNode ? new DbCastNode { Value = hole, Type = path.Type } : hole;
        }

        /// <summary>
        /// The value expression in the document's representation of the path's scalar kind
        /// </summary>
        static Expression JsonValueExpression(DbJsonNode path, Expression value, bool stored = false)
        {
            var v = StripConvert(value);
            var t = Nullable.GetUnderlyingType(v.Type) ?? v.Type;
            if (path.Scalar == DbJsonScalar.String && t != typeof(String))
                return Expression.Call((stored ? JsonStoredMethod : JsonCompareMethod).MakeGenericMethod(v.Type), v);
            if (path.Scalar == DbJsonScalar.Instant)
                return Expression.Call(JsonInstantMethod, Expression.Convert(v, typeof(DateTimeOffset?)));
            if (path.Scalar == DbJsonScalar.Integer && t.IsEnum)
                return Expression.Convert(v, v.Type == t ? typeof(long) : typeof(long?));
            return value;
        }

        /// <summary>
        /// Sql.JsonValue / JsonExists / JsonQuery / JsonContains / JsonCount: a constant path on any document expression
        /// </summary>
        DbExprNode SqlJson(MethodCallExpression c)
        {
            var args = c.Arguments;
            var doc = Expr(StripConvert(args[0]));
            if (doc.Type.Kind != DbTypeKind.Json)
                throw Unsupported(c, String.Concat("Sql.", c.Method.Name, " on a value that is no JSON document"), "a [DbJson] member");
            if (!IsRowFree(args[1]) || DbEval.Evaluate(args[1]) is not String text)
                throw Unsupported(c, "a JSON path that isn't a constant string");
            DbJsonPath path;
            try
            {
                path = DbJsonPath.Parse(text);
            }
            catch (FormatException ex)
            {
                throw new DbTranslationException(String.Concat("\"", c.ToString(), "\": ", ex.Message), c);
            }
            var r = new JsonRef { Doc = doc, Steps = new List<DbJsonStep>(path.Steps), Type = typeof(Object) };
            switch (c.Method.Name)
            {
                case nameof(Sql.JsonValue):
                    r.Type = c.Method.GetGenericArguments()[0];
                    return JsonScalar(r, c);
                case nameof(Sql.JsonExists):
                    return new DbJsonNode { Op = DbJsonOp.Exists, Doc = doc, Path = path, Type = new DbColumnType(DbTypeKind.Bool) };
                case nameof(Sql.JsonQuery):
                    return new DbJsonNode { Op = DbJsonOp.Query, Doc = doc, Path = path, Type = new DbColumnType(DbTypeKind.Json) };
                case nameof(Sql.JsonCount):
                    return JsonArray(DbJsonOp.Count, r, null, c);
                default:
                    {
                        var et = c.Method.GetGenericArguments()[0];
                        if (!IsRowFree(args[2]))
                            throw Unsupported(c, "Sql.JsonContains of a value that depends on the row");
                        var probe = JsonProbe(doc, et, c);
                        return JsonArray(DbJsonOp.Contains, r, JsonParameter(probe, args[2]), c, probe.Scalar);
                    }
            }
        }

        /// <summary>
        /// The target of a Set / Unset on a path inside a document: the document column, the path, the CLR type there
        /// </summary>
        public (DbColumnDef Column, DbJsonPath Path, Type Type) JsonTarget(LambdaExpression member, DbTableDef def)
        {
            Push(member.Parameters[0], def);
            try
            {
                if (!TryJsonRef(member.Body, out var r) || r.IsElement || r.Steps.Count == 0 || r.Doc is not DbColumnNode col)
                    throw Unsupported(member.Body, "the target of a JSON update", "a member / indexer chain into a [DbJson] member");
                return (col.Column, r.Path, r.Type);
            }
            finally
            {
                Pop();
            }
        }

        /// <summary>
        /// Position rule P (_docs/09_Json.md): the JSON array / existence tests under AND / OR of a WHERE (not under NOT / CASE / a value) render their indexable form
        /// </summary>
        internal static void MarkJsonPositive(DbExprNode where)
        {
            switch (where)
            {
                case DbBinaryNode b when b.Op is DbBinaryOp.And or DbBinaryOp.Or:
                    MarkJsonPositive(b.Left);
                    MarkJsonPositive(b.Right);
                    return;
                case DbJsonNode j when j.Op is DbJsonOp.Contains or DbJsonOp.Any or DbJsonOp.Exists:
                    j.Positive = true;
                    return;
            }
        }
    }
}
