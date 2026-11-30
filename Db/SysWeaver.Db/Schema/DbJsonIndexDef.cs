using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace SysWeaver.Db
{
    /// <summary>
    /// One [DbJsonIndex] path of a JSON document column (_docs/09_Json.md): a SCALAR path (an expression index on the canonical typed
    /// expression the queries render) or an ARRAY of strings (an array index used by Contains). The dialect decides the physical indexes
    /// (MySql: one functional / multi valued index per path; PostgreSql: an expression index per scalar path, one GIN per column for the arrays;
    /// SQL Server: a computed column + index per scalar path, one JSON index per column for the arrays).
    /// </summary>
    public sealed class DbJsonIndexDef
    {
        /// <summary>
        /// The most characters of an indexed string path / array element (SQL Server: 1700 key bytes / 4; MySql allows 512, PostgreSql ~676)
        /// </summary>
        public const int MaxLength = 425;

        /// <summary>
        /// The document column
        /// </summary>
        public DbColumnDef Column { get; init; }

        /// <summary>
        /// The path from the document root
        /// </summary>
        public DbJsonPath Path { get; init; }

        /// <summary>
        /// The canonical typed expression of a scalar path (null for an array index)
        /// </summary>
        public DbJsonNode Value { get; init; }

        /// <summary>
        /// Array index: the most characters of an element
        /// </summary>
        public int Length { get; init; }

        /// <summary>
        /// A short stable hash of (table, column, path, kind, length): the physical names derive from it
        /// </summary>
        public String Hash { get; init; }

        /// <summary>
        /// True for an array of strings (Contains)
        /// </summary>
        public bool IsArray => Value == null;

        /// <summary>
        /// The [DbJsonIndex] paths of the document columns of a table
        /// </summary>
        internal static IReadOnlyList<DbJsonIndexDef> Of(DbTableDef def)
        {
            List<DbJsonIndexDef> l = null;
            foreach (var c in def.Columns)
            {
                if (c.Type.Kind != DbTypeKind.Json || c.Member == null)
                    continue;
                var doc = new DbColumnNode { Column = c, Type = c.Type };
                Walk(def, c, doc, c.Member.Type, new List<DbJsonStep>(), new HashSet<Type>(), ref l);
            }
            return l ?? (IReadOnlyList<DbJsonIndexDef>)Array.Empty<DbJsonIndexDef>();
        }

        static void Walk(DbTableDef def, DbColumnDef c, DbColumnNode doc, Type t, List<DbJsonStep> steps, HashSet<Type> seen, ref List<DbJsonIndexDef> l)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t.IsPrimitive || t == typeof(String) || t.IsEnum || typeof(IEnumerable).IsAssignableFrom(t) || steps.Count > 8 || !seen.Add(t))
                return;
            try
            {
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.GetIndexParameters().Length > 0 || p.GetMethod == null)
                        continue;
                    if (DbJson.PropertyName(p) is not { } name)
                    {
                        if (Attribute.IsDefined(p, typeof(DbJsonIndexAttribute), true))
                            throw new DbDefinitionException(String.Concat(def.RowType?.Name, ".", c.Member.Name, ": [DbJsonIndex] on ", p.DeclaringType?.Name, ".", p.Name, ", which ", DbJson.Serializer.Name, " doesn't store"), def.RowType);
                        continue;
                    }
                    steps.Add(new DbJsonStep(name));
                    try
                    {
                        var a = (DbJsonIndexAttribute)Attribute.GetCustomAttribute(p, typeof(DbJsonIndexAttribute), true);
                        if (a != null && a.Index)
                            l = Add(def, c, doc, p, a, steps, l);
                        Walk(def, c, doc, p.PropertyType, steps, seen, ref l);
                    }
                    finally
                    {
                        steps.RemoveAt(steps.Count - 1);
                    }
                }
            }
            finally
            {
                seen.Remove(t);
            }
        }

        static List<DbJsonIndexDef> Add(DbTableDef def, DbColumnDef c, DbColumnNode doc, PropertyInfo p, DbJsonIndexAttribute a, List<DbJsonStep> steps, List<DbJsonIndexDef> l)
        {
            DbDefinitionException Fail(String why) => new(String.Concat(def.RowType?.Name, ".", c.Member.Name, ": [DbJsonIndex] on ", p.DeclaringType?.Name, ".", p.Name, " ", why), def.RowType);
            if (a.Length < 1 || a.Length > MaxLength)
                throw Fail(String.Concat("has Length ", a.Length.ToString(CultureInfo.InvariantCulture), ": 1 .. ", MaxLength.ToString(CultureInfo.InvariantCulture), " (the portable index key limit)"));
            var path = new DbJsonPath(steps.ToArray());
            var value = DbJsonPaths.Scalar(DbJsonOp.Value, doc, path, p.PropertyType, p);
            if (value?.Scalar == DbJsonScalar.Instant)
                throw Fail("is a DateTimeOffset: the server converts its text (not indexable), use DateTime");
            if (value == null)
            {
                var et = ElementOf(p.PropertyType);
                if (et != typeof(String))
                    throw Fail("must be on a scalar member or a list of strings (array indexes of other element types change results on MySql)");
            }
            var text = String.Concat(def.Ref.Schema, ".", def.Ref.Name, "|", c.Name, "|", path.SqlJson(), "|", value?.Scalar.ToString() ?? "array", "|", (value?.Length ?? a.Length).ToString(CultureInfo.InvariantCulture));
            l ??= new List<DbJsonIndexDef>();
            l.Add(new DbJsonIndexDef
            {
                Column = c,
                Path = path,
                Value = value,
                Length = a.Length,
                Hash = DbHash.Text(text).ToString("x16", CultureInfo.InvariantCulture),
            });
            return l;
        }

        static Type ElementOf(Type t)
        {
            if (t.IsArray)
                return t.GetElementType();
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    return i.GetGenericArguments()[0];
            return null;
        }

        /// <inheritdoc/>
        public override String ToString() => String.Concat(Column?.Name, " ", Path?.SqlJson(), IsArray ? " (array)" : String.Concat(" (", Value.Scalar.ToString(), ")"));
    }
}
