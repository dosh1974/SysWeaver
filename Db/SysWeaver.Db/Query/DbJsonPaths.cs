using System;
using System.Linq.Expressions;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// Paths inside [DbJson] members as builder targets (partial updates, _docs/09_Json.md): recognizing a member lambda that points INTO
    /// a document, and the value of a Set in the document's representation (bound as the parameter)
    /// </summary>
    internal static class DbJsonPaths
    {
        /// <summary>
        /// The most characters of a date time text (7 fraction digits and an offset)
        /// </summary>
        const int DateTimeLength = 33;

        /// <summary>
        /// True when the lambda body is a member / indexer chain that goes INTO a [DbJson] member (x => x.Profile.City, x => x.Tags[0])
        /// </summary>
        public static bool IsPath(LambdaExpression member) => IsPath(member.Body);

        /// <summary>
        /// True when the expression is a member / indexer chain INTO a [DbJson] member
        /// </summary>
        public static bool IsPath(Expression body)
        {
            var e = Strip(body);
            var depth = 0;
            for (; ; )
            {
                switch (e)
                {
                    case MemberExpression m:
                        if (Strip(m.Expression) is ParameterExpression)
                            return depth > 0 && Attribute.IsDefined(m.Member, typeof(DbJsonAttribute), true);
                        e = Strip(m.Expression);
                        break;
                    case MethodCallExpression c when c.Method.Name == "get_Item" && c.Object != null && c.Arguments.Count == 1:
                        e = Strip(c.Object);
                        break;
                    case BinaryExpression b when b.NodeType == ExpressionType.ArrayIndex:
                        e = Strip(b.Left);
                        break;
                    default:
                        return false;
                }
                ++depth;
            }
        }

        /// <summary>
        /// True for a member that IS a scalar document ([DbJson] int, String ...): compared by its value
        /// </summary>
        public static bool IsScalarDocument(Expression e)
            => Strip(e) is MemberExpression m && Strip(m.Expression) is ParameterExpression && DbJson.IsQueryable(m.Type)
                && Attribute.GetCustomAttribute(m.Member, typeof(DbJsonAttribute), true) is DbJsonAttribute { Raw: false };

        static Expression Strip(Expression e)
        {
            while (e != null && (e.NodeType == ExpressionType.Convert || e.NodeType == ExpressionType.ConvertChecked) && ((UnaryExpression)e).Method == null)
                e = ((UnaryExpression)e).Operand;
            return e;
        }

        /// <summary>
        /// The typed scalar node of a path (the canonical expression of section 5: queries and [DbJsonIndex] DDL build it HERE so they render
        /// the same text). Strings: the length of [DbJsonIndex(Length)] / [DbLength] on the last member; text formats: their fixed width.
        /// Null when the type is no scalar.
        /// </summary>
        public static DbJsonNode Scalar(DbJsonOp op, DbExprNode doc, DbJsonPath path, Type type, MemberInfo last)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            DbJsonNode Text(int length) => new() { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.String, Length = length, Type = new DbColumnType(DbTypeKind.String, length) };
            if (t == typeof(String))
            {
                var len = 0;
                if (last != null)
                {
                    if (Attribute.GetCustomAttribute(last, typeof(DbJsonIndexAttribute), true) is DbJsonIndexAttribute ji)
                        len = ji.Length;
                    else if (Attribute.GetCustomAttribute(last, typeof(DbLengthAttribute), true) is DbLengthAttribute dl && dl.Length != int.MaxValue)
                        len = dl.Length;
                }
                return Text(len);
            }
            if (t == typeof(char))
                return Text(1);
            if (t == typeof(DateTime))
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.String, Length = DateTimeLength, Utc = true, Type = new DbColumnType(DbTypeKind.String, DateTimeLength) };
            if (t == typeof(DateTimeOffset))
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.Instant, Length = DateTimeLength, Type = new DbColumnType(DbTypeKind.DateTime, 0, 6) };
            if (t == typeof(DateOnly))
                return Text(10);
            if (t == typeof(TimeOnly))
                return Text(16);
            if (t == typeof(Guid))
                return Text(36);
            if (t == typeof(TimeSpan))
                return Text(0);
            if (t.IsEnum && DbJson.EnumsAsNames(t))
                return Text(0);
            if (t == typeof(bool))
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.Bool, Type = new DbColumnType(DbTypeKind.Bool) };
            if (t == typeof(double) || t == typeof(float))
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.Double, Type = new DbColumnType(DbTypeKind.Float64) };
            if (t == typeof(decimal) || t == typeof(ulong))
            {
                var scale = (byte)(t == typeof(ulong) ? 0 : 10);
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.Decimal, Precision = 38, Scale = scale, Type = new DbColumnType(DbTypeKind.Decimal, 0, 38, scale) };
            }
            if (t.IsEnum || t == typeof(long) || t == typeof(int) || t == typeof(short) || t == typeof(sbyte) || t == typeof(byte) || t == typeof(ushort) || t == typeof(uint))
                return new DbJsonNode { Op = op, Doc = doc, Path = path, Scalar = DbJsonScalar.Integer, Type = new DbColumnType(DbTypeKind.Int64) };
            return null;
        }

        /// <summary>
        /// The scalar kind a CLR type has inside a document (Json: an object / array / dictionary, serialized)
        /// </summary>
        public static DbJsonScalar KindOf(Type t)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t == typeof(String) || t == typeof(char) || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(DateOnly)
                || t == typeof(TimeOnly) || t == typeof(Guid) || t == typeof(TimeSpan) || (t.IsEnum && DbJson.EnumsAsNames(t)))
                return DbJsonScalar.String;
            if (t == typeof(bool))
                return DbJsonScalar.Bool;
            if (t == typeof(double) || t == typeof(float))
                return DbJsonScalar.Double;
            if (t == typeof(decimal) || t == typeof(ulong))
                return DbJsonScalar.Decimal;
            if (t.IsEnum || t == typeof(long) || t == typeof(int) || t == typeof(short) || t == typeof(sbyte) || t == typeof(byte) || t == typeof(ushort) || t == typeof(uint))
                return DbJsonScalar.Integer;
            return DbJsonScalar.Json;
        }

        /// <summary>
        /// Record the value of a Set on a path as a direct parameter in the document's representation of its kind: text formats as their text,
        /// numbers widened (long / decimal / double), objects / arrays serialized; null stays null (JSON null)
        /// </summary>
        public static int AddValue<T, TValue>(DbBuilderBase<T> b, TValue value)
        {
            Object v = value;
            switch (KindOf(typeof(TValue)))
            {
                case DbJsonScalar.String:
                    return b.AddDirect(DbJson.StoredText(value));
                case DbJsonScalar.Bool:
                    return b.AddDirect(v == null ? (bool?)null : (bool)v);
                case DbJsonScalar.Double:
                    return b.AddDirect(v == null ? (double?)null : Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture));
                case DbJsonScalar.Decimal:
                    return b.AddDirect(v == null ? (decimal?)null : Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture));
                case DbJsonScalar.Integer:
                    return b.AddDirect(v == null ? (long?)null : Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture));
                default:
                    return b.AddDirect(v == null ? null : b.TheDb.Dialect.JsonDocumentText(DbJsonText<TValue>.Of(value)));
            }
        }

        /// <summary>
        /// True when a projected part reads a JSON path / Sql.JsonValue / Sql.JsonQuery whose SQL value is TEXT that must be read with the
        /// document's formats (DateTime / Guid / DateOnly ... text, sub documents)
        /// </summary>
        public static bool ReadsAsJsonText(Expression part)
        {
            var e = Strip(part);
            var t = e.Type;
            if (t == typeof(String) || t == typeof(DateTimeOffset) || t == typeof(DateTimeOffset?) || KindOf(t) != DbJsonScalar.String && KindOf(t) != DbJsonScalar.Json)
                return false;
            if (e is MethodCallExpression c && c.Method.DeclaringType == typeof(Sql) && (c.Method.Name == nameof(Sql.JsonValue) || c.Method.Name == nameof(Sql.JsonQuery)))
                return true;
            return IsPath(e) || IsScalarDocument(e);
        }

        /// <summary>
        /// The converter of a projected column (null = read as it is); a scalar document is projected as its value
        /// </summary>
        public static IDbValueConverter ColumnConverter(Expression part)
        {
            var e = Strip(part);
            if (e is not MemberExpression m || Strip(m.Expression) is not ParameterExpression p || IsScalarDocument(e))
                return null;
            var c = DbTypeMap.Get(p.Type).Find(m.Member.Name);
            return c == null || c.Info.Name != m.Member.Name ? null : c.Converter;
        }

        static readonly MethodInfo ReadTextMethod = typeof(DbJsonPaths).GetMethod(nameof(ReadText), BindingFlags.NonPublic | BindingFlags.Static);

        /// <summary>
        /// r.IsDBNull(i) ? default : ReadText&lt;T&gt;(r.GetString(i))
        /// </summary>
        public static Expression ReadExpression(Expression reader, int ordinal, Type target)
        {
            var i = Expression.Constant(ordinal);
            var text = Expression.Call(reader, typeof(System.Data.Common.DbDataReader).GetMethod(nameof(System.Data.Common.DbDataReader.GetString), [typeof(int)]), i);
            var isNull = Expression.Call(reader, typeof(System.Data.Common.DbDataReader).GetMethod(nameof(System.Data.Common.DbDataReader.IsDBNull), [typeof(int)]), i);
            return Expression.Condition(isNull, Expression.Default(target), Expression.Call(ReadTextMethod.MakeGenericMethod(target), text));
        }

        /// <summary>
        /// A value read as text from a JSON path: a sub document is deserialized, a text format scalar is read as the JSON string it is in the
        /// document (a DateTime is UTC)
        /// </summary>
        internal static T ReadTextValue<T>(String text) => ReadText<T>(text);

        static T ReadText<T>(String text)
        {
            if (KindOf(typeof(T)) == DbJsonScalar.Json)
                return DbJsonText<T>.From(text);
            return DbJson.FromText<T>(text);
        }

        /// <summary>
        /// The CLR type of the parameter AddValue binds for a member type
        /// </summary>
        public static Type ValueType(Type member) => KindOf(member) switch
        {
            DbJsonScalar.Bool => typeof(bool?),
            DbJsonScalar.Double => typeof(double?),
            DbJsonScalar.Decimal => typeof(decimal?),
            DbJsonScalar.Integer => typeof(long?),
            _ => typeof(String),
        };
    }

    /// <summary>
    /// Sub documents by type (JsonNode / JsonElement / JsonDocument as they are, the rest through the serializer)
    /// </summary>
    internal static class DbJsonText<T>
    {
        static readonly bool IsDocument = DbJson.IsDocumentType(typeof(T)) && Nullable.GetUnderlyingType(typeof(T)) == null;

        public static String Of(T value) => IsDocument ? DbJsonDocumentConverter<T>.Instance.ToProvider(value) : DbJson.Serialize(value);
        public static T From(String text) => IsDocument ? DbJsonDocumentConverter<T>.Instance.FromProvider(text) : DbJson.Deserialize<T>(text);
    }
}
