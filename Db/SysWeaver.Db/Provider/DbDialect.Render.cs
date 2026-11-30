using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db
{
    // The provider neutral expression rendering of DbDialect (WriteExpression) and the shared helpers the dialects build on.
    public abstract partial class DbDialect
    {
        /// <summary>
        /// The callback the hooks write their arguments with (renders through the writer's dialect)
        /// </summary>
        internal static readonly DbExprWriter ArgWriter = static (ref DbSqlWriter w, in DbExprArg a) => w.Owner.WriteExpression(ref w, a.Node);

        const int PrecOr = 1;
        const int PrecAnd = 2;
        const int PrecNot = 3;
        const int PrecCompare = 4;
        const int PrecBitOr = 5;
        const int PrecBitAnd = 6;
        const int PrecAdd = 7;
        const int PrecMul = 8;
        const int PrecUnary = 9;
        const int PrecPrimary = 10;

        static int Prec(DbBinaryOp op) => op switch
        {
            DbBinaryOp.Or => PrecOr,
            DbBinaryOp.And => PrecAnd,
            DbBinaryOp.Equal or DbBinaryOp.NotEqual or DbBinaryOp.Less or DbBinaryOp.LessOrEqual or DbBinaryOp.Greater or DbBinaryOp.GreaterOrEqual or DbBinaryOp.Like => PrecCompare,
            DbBinaryOp.BitOr or DbBinaryOp.BitXor => PrecBitOr,
            DbBinaryOp.BitAnd => PrecBitAnd,
            DbBinaryOp.Add or DbBinaryOp.Subtract => PrecAdd,
            _ => PrecMul,
        };

        static bool IsBitwise(DbBinaryOp op) => op == DbBinaryOp.BitAnd || op == DbBinaryOp.BitOr || op == DbBinaryOp.BitXor;

        /// <summary>
        /// The precedence of a node (how tightly it binds), for minimal parentheses
        /// </summary>
        static int PrecOf(DbExprNode n)
        {
            if (n.Grouped)
                return PrecPrimary;
            switch (n.Kind)
            {
                case DbExprKind.Binary:
                    return Prec(((DbBinaryNode)n).Op);
                case DbExprKind.Unary:
                    {
                        var u = (DbUnaryNode)n;
                        return u.Op switch
                        {
                            DbUnaryOp.Not => PrecNot,
                            DbUnaryOp.IsNull or DbUnaryOp.IsNotNull => PrecCompare,
                            _ => PrecUnary,
                        };
                    }
                case DbExprKind.InList:
                    return PrecCompare;
                case DbExprKind.Function:
                    return ((DbFunctionNode)n).IsPredicate ? PrecCompare : PrecPrimary;
                case DbExprKind.Json:
                    // the array / existence tests may render a conjunction (the indexable form, rule P)
                    return ((DbJsonNode)n).Op is DbJsonOp.Exists or DbJsonOp.Contains or DbJsonOp.Any ? PrecAnd : PrecPrimary;
                case DbExprKind.Raw:
                    return PrecPrimary;
                default:
                    return PrecPrimary;
            }
        }

        /// <summary>
        /// Write a node, in parentheses when it binds weaker than its position needs
        /// </summary>
        internal void WriteOperand(ref DbSqlWriter w, DbExprNode n, int need)
        {
            if (PrecOf(n) < need)
            {
                w.Append('(');
                WriteNode(ref w, n, 0);
                w.Append(')');
                return;
            }
            WriteNode(ref w, n, need);
        }

        static String OpText(DbBinaryOp op) => op switch
        {
            DbBinaryOp.Equal => " = ",
            DbBinaryOp.NotEqual => " <> ",
            DbBinaryOp.Less => " < ",
            DbBinaryOp.LessOrEqual => " <= ",
            DbBinaryOp.Greater => " > ",
            DbBinaryOp.GreaterOrEqual => " >= ",
            DbBinaryOp.And => " AND ",
            DbBinaryOp.Or => " OR ",
            DbBinaryOp.Add => " + ",
            DbBinaryOp.Subtract => " - ",
            DbBinaryOp.Multiply => " * ",
            DbBinaryOp.Divide => " / ",
            DbBinaryOp.Modulo => " % ",
            DbBinaryOp.BitAnd => " & ",
            DbBinaryOp.BitOr => " | ",
            DbBinaryOp.BitXor => " ^ ",
            DbBinaryOp.Like => " LIKE ",
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };

        /// <summary>
        /// The text of a binary operator (a dialect overrides XOR etc.; null for XOR: rendered as (a | b) - (a &amp; b))
        /// </summary>
        internal virtual String BinaryOperator(DbBinaryOp op) => OpText(op);

        /// <summary>
        /// The opening of the two argument minimum / maximum of the upsert merges ("LEAST(" / "GREATEST("; SQLite "min(" / "max(")
        /// </summary>
        internal virtual String MinMaxCall(bool min) => min ? "LEAST(" : "GREATEST(";

        /// <summary>
        /// The ticks resolution of the server's date time (10 = microseconds, SQLite 10000 = milliseconds): Sql.AddMonths of a ticks value adds
        /// back the digits below it
        /// </summary>
        internal virtual long NativeDateTicks => 10;

        /// <summary>
        /// The plan of Explain is a tree of (id, parent, notused, detail) rows (SQLite) instead of one text column per row
        /// </summary>
        internal virtual bool ExplainRows => false;

        /// <summary>
        /// The statement that empties a table (TRUNCATE TABLE "s"."t"; SQLite: DELETE + the AUTOINCREMENT counter)
        /// </summary>
        internal virtual String Truncate(DbTableDef table) => String.Concat("TRUNCATE TABLE ", table.Ref.Quoted);

        /// <summary>
        /// A C# double constant of an expression (a [DbFunction] body) as a DOUBLE literal: a plain 0.25 is DECIMAL / numeric on the servers,
        /// which changes the result type and the rounding. Standard / MySql: 0.25E0 (NaN / Infinity can't be written)
        /// </summary>
        internal virtual void DoubleLiteral(ref DbSqlWriter w, double d)
        {
            if (!double.IsFinite(d))
                throw new DbValidationException("NaN / Infinity can't be written as a literal", DbValidationRule.NotANumber, null, d.ToString(CultureInfo.InvariantCulture));
            var s = d.ToString("R", CultureInfo.InvariantCulture);
            w.Append(s);
            if (s.IndexOf('E') < 0)
                w.Append(s.IndexOf('.') < 0 ? ".0E0" : "E0");
        }

        /// <summary>
        /// The statement of DbSession.CallAsync: a call of a stored routine returning rows, with count marker placeholders. Standard /
        /// PostgreSql: SELECT * FROM "s"."name"(m, ...) (a set returning function); MySql: CALL `s`.`name`(m, ...)
        /// </summary>
        internal virtual void CallRoutine(ref DbSqlWriter w, String schema, String name, int count, char marker)
        {
            w.Append("SELECT * FROM ");
            RoutineCall(ref w, schema, name, count, marker);
        }

        /// <summary>
        /// "schema"."name"(m, m, ...) (identifiers validated and quoted)
        /// </summary>
        internal void RoutineCall(ref DbSqlWriter w, String schema, String name, int count, char marker)
        {
            if (!String.IsNullOrEmpty(schema))
            {
                ValidateIdentifier(schema, "schema");
                QuoteIdentifier(ref w, schema.AsSpan());
                w.Append('.');
            }
            ValidateIdentifier(name, "routine");
            QuoteIdentifier(ref w, name.AsSpan());
            w.Append('(');
            for (var i = 0; i < count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append(marker);
            }
            w.Append(')');
        }

        /// <summary>
        /// Write an argument of a function rendering, in parentheses unless it is a primary (a column, a parameter, a call ...)
        /// </summary>
        internal void Primary(ref DbSqlWriter w, in DbExprArg a) => WriteOperand(ref w, a.Node, PrecPrimary);

        /// <summary>
        /// The node has an explicit collation already (the result of Lower / Upper / Ordinal / Replace of an ordinal argument)
        /// </summary>
        internal static bool HasCollation(DbExprNode n) => n is DbFunctionNode f && f.TemplateText == null
            && (f.Function == DbSqlFunction.Lower || f.Function == DbSqlFunction.Upper || f.Function == DbSqlFunction.Ordinal || f.Function == DbSqlFunction.Replace);

        /// <summary>
        /// True for a node that renders a predicate (a comparison, LIKE, AND / OR / NOT, IS NULL, IN, EXISTS, a predicate function)
        /// </summary>
        bool IsPredicateNode(DbExprNode n)
        {
            switch (n.Kind)
            {
                case DbExprKind.Binary:
                    return ((DbBinaryNode)n).Op is DbBinaryOp.Equal or DbBinaryOp.NotEqual or DbBinaryOp.Less or DbBinaryOp.LessOrEqual or DbBinaryOp.Greater
                        or DbBinaryOp.GreaterOrEqual or DbBinaryOp.Like or DbBinaryOp.And or DbBinaryOp.Or;
                case DbExprKind.Unary:
                    return ((DbUnaryNode)n).Op is DbUnaryOp.Not or DbUnaryOp.IsNull or DbUnaryOp.IsNotNull;
                case DbExprKind.InList:
                    return true;
                case DbExprKind.SubQuery:
                    return ((DbSubQueryNode)n).Select.SubQuery == DbSubQueryKind.Exists;
                case DbExprKind.Function:
                    {
                        var f = (DbFunctionNode)n;
                        return f.TemplateText == null && (f.IsPredicate || FunctionIsPredicate(f.Function));
                    }
                case DbExprKind.Json:
                    return ((DbJsonNode)n).Op is DbJsonOp.Exists or DbJsonOp.Contains or DbJsonOp.Any;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Servers without a boolean value type (<see cref="BoolValues"/> false): write a node whose form depends on its position (a bool literal,
        /// a bool value in a predicate position, a predicate in a value position). Returns false when the node renders as is.
        /// </summary>
        bool Adapt(ref DbSqlWriter w, DbExprNode n, bool predicate, int need)
        {
            if (n.Kind == DbExprKind.Literal && ((DbLiteralNode)n).Value is bool b)
            {
                var paren = predicate && need > PrecCompare;
                if (paren)
                    w.Append('(');
                BoolLiteral(ref w, b, predicate);
                if (paren)
                    w.Append(')');
                return true;
            }
            if (predicate)
            {
                if (n.Kind == DbExprKind.Raw || n.Type.Kind != DbTypeKind.Bool || IsPredicateNode(n))
                    return false;
                var paren = need > PrecCompare;
                if (paren)
                    w.Append('(');
                BoolPredicate(ref w, new DbExprArg(n), false, ArgWriter);
                if (paren)
                    w.Append(')');
                return true;
            }
            if (!IsPredicateNode(n))
                return false;
            PredicateValue(ref w, n);
            return true;
        }

        /// <summary>
        /// Write a child node in a predicate / value position with the minimal parentheses of <see cref="WriteOperand"/>
        /// </summary>
        void Child(ref DbSqlWriter w, DbExprNode n, int need, bool predicate)
        {
            if (!BoolValues && Adapt(ref w, n, predicate, need))
                return;
            WriteOperand(ref w, n, need);
        }

        void WriteNode(ref DbSqlWriter w, DbExprNode node, int parent)
        {
            if (node.Grouped)
            {
                w.Append('(');
                WriteNodeCore(ref w, node);
                w.Append(')');
                return;
            }
            WriteNodeCore(ref w, node);
        }

        void WriteNodeCore(ref DbSqlWriter w, DbExprNode node)
        {
            switch (node.Kind)
            {
                case DbExprKind.Column:
                    {
                        var c = (DbColumnNode)node;
                        if (c.Alias != null)
                        {
                            w.Append(c.Alias);
                            w.Append('.');
                        }
                        QuoteIdentifier(ref w, c.Column.Name.AsSpan());
                        return;
                    }
                case DbExprKind.Parameter:
                    Parameter(ref w, ((DbParameterNode)node).Index);
                    return;
                case DbExprKind.Literal:
                    {
                        var v = ((DbLiteralNode)node).Value;
                        if (v is bool b)
                            BoolLiteral(ref w, b, false);
                        else if (v is double d)
                            DoubleLiteral(ref w, d);
                        else if (v is float f)
                            DoubleLiteral(ref w, f);
                        else
                            Literal(ref w, v);
                        return;
                    }
                case DbExprKind.Unary:
                    {
                        var u = (DbUnaryNode)node;
                        switch (u.Op)
                        {
                            case DbUnaryOp.Not:
                                if (u.Operand.Kind == DbExprKind.Column)
                                {
                                    BoolPredicate(ref w, new DbExprArg(u.Operand), true, ArgWriter);
                                    return;
                                }
                                if (u.Operand.Grouped)
                                {
                                    w.Append("NOT ");
                                    if (BoolValues || !Adapt(ref w, u.Operand, true, PrecPrimary))
                                        WriteNode(ref w, u.Operand, 0);
                                    return;
                                }
                                w.Append("NOT (");
                                if (BoolValues || !Adapt(ref w, u.Operand, true, 0))
                                    WriteNode(ref w, u.Operand, 0);
                                w.Append(')');
                                return;
                            case DbUnaryOp.IsNull:
                                Child(ref w, u.Operand, PrecCompare + 1, false);
                                w.Append(" IS NULL");
                                return;
                            case DbUnaryOp.IsNotNull:
                                Child(ref w, u.Operand, PrecCompare + 1, false);
                                w.Append(" IS NOT NULL");
                                return;
                            case DbUnaryOp.Negate:
                                w.Append('-');
                                WriteOperand(ref w, u.Operand, PrecUnary);
                                return;
                            default:
                                w.Append('~');
                                WriteOperand(ref w, u.Operand, PrecUnary);
                                return;
                        }
                    }
                case DbExprKind.Binary:
                    {
                        var b = (DbBinaryNode)node;
                        if (b.Op == DbBinaryOp.Divide)
                        {
                            Divide(ref w, new DbExprArg(b.Left), new DbExprArg(b.Right), b.Integer, ArgWriter);
                            return;
                        }
                        var p = Prec(b.Op);
                        if (b.Op == DbBinaryOp.BitXor && BinaryOperator(b.Op) == null)
                        {
                            // no XOR operator (SQLite): (a | b) - (a & b)
                            w.Append("((");
                            WriteOperand(ref w, b.Left, PrecPrimary);
                            w.Append(" | ");
                            WriteOperand(ref w, b.Right, PrecPrimary);
                            w.Append(") - (");
                            WriteOperand(ref w, b.Left, PrecPrimary);
                            w.Append(" & ");
                            WriteOperand(ref w, b.Right, PrecPrimary);
                            w.Append("))");
                            return;
                        }
                        WriteBinaryOperand(ref w, b.Left, b.Op, p, false);
                        w.Append(BinaryOperator(b.Op));
                        WriteBinaryOperand(ref w, b.Right, b.Op, p, true);
                        if (b.Op == DbBinaryOp.Like && LikeEscapeClause != null)
                            w.Append(LikeEscapeClause);
                        return;
                    }
                case DbExprKind.Function:
                    {
                        var f = (DbFunctionNode)node;
                        var args = ToArgs(f.Args);
                        if (f.TemplateText != null)
                        {
                            WriteTemplate(ref w, f.TemplateText, args);
                            return;
                        }
                        var ok = f.IsPredicate ? Predicate(ref w, f.Function, args, ArgWriter) : Function(ref w, f.Function, args, ArgWriter);
                        if (!ok)
                            throw new DbTranslationException(String.Concat("Sql.", f.Function.ToString(), " is not supported by ", GetType().Name), null);
                        return;
                    }
                case DbExprKind.Case:
                    {
                        var c = (DbCaseNode)node;
                        w.Append("CASE");
                        foreach (var (when, then) in c.Cases)
                        {
                            w.Append(" WHEN ");
                            if (BoolValues || !Adapt(ref w, when, true, 0))
                                WriteNode(ref w, when, 0);
                            w.Append(" THEN ");
                            if (BoolValues || !Adapt(ref w, then, false, 0))
                                WriteNode(ref w, then, 0);
                        }
                        w.Append(" ELSE ");
                        if (c.Else == null)
                            w.Append("NULL");
                        else if (BoolValues || !Adapt(ref w, c.Else, false, 0))
                            WriteNode(ref w, c.Else, 0);
                        w.Append(" END");
                        return;
                    }
                case DbExprKind.Cast:
                    {
                        var c = (DbCastNode)node;
                        CastTo(ref w, new DbExprArg(c.Value), c.Type, ArgWriter);
                        return;
                    }
                case DbExprKind.Concat:
                    Concat(ref w, ToArgs(((DbConcatNode)node).Parts), ArgWriter);
                    return;
                case DbExprKind.InList:
                    {
                        var l = (DbInListNode)node;
                        if (l.Empty)
                        {
                            BoolLiteral(ref w, l.Not, true);
                            return;
                        }
                        WriteInList(ref w, l);
                        return;
                    }
                case DbExprKind.SubQuery:
                    {
                        var s = (DbSubQueryNode)node;
                        if (s.Select.SubQuery == DbSubQueryKind.Exists)
                        {
                            w.Append(s.Not ? "NOT EXISTS(" : "EXISTS(");
                            WriteSubSelect(ref w, s.Select);
                            w.Append(')');
                            return;
                        }
                        w.Append('(');
                        WriteSubSelect(ref w, s.Select);
                        w.Append(')');
                        return;
                    }
                case DbExprKind.Raw:
                    w.Append(((DbRawNode)node).Sql);
                    return;
                case DbExprKind.Json:
                    Json(ref w, (DbJsonNode)node);
                    return;
            }
            throw new ArgumentOutOfRangeException(nameof(node), node.Kind, "Unknown expression node");
        }

        void WriteBinaryOperand(ref DbSqlWriter w, DbExprNode n, DbBinaryOp op, int p, bool right)
        {
            // AND / OR operands are predicates, every other operator's operands are values
            if (!BoolValues && Adapt(ref w, n, op is DbBinaryOp.And or DbBinaryOp.Or, p + 1))
                return;
            var cp = PrecOf(n);
            var paren = cp < p;
            if (!paren && n.Kind == DbExprKind.Binary && !n.Grouped)
            {
                var cop = ((DbBinaryNode)n).Op;
                if (cp == p && right && op != DbBinaryOp.And && op != DbBinaryOp.Or && !(op == cop && (op == DbBinaryOp.Add || op == DbBinaryOp.Multiply)))
                    paren = true;
                // bitwise operators: different precedence rules per server, always explicit
                if ((IsBitwise(op) || IsBitwise(cop)) && cop != op && cp >= PrecBitOr && p >= PrecBitOr)
                    paren = true;
                if (p == PrecCompare && cp == PrecCompare)
                    paren = true;
            }
            if (paren)
            {
                w.Append('(');
                WriteNode(ref w, n, 0);
                w.Append(')');
            }
            else
                WriteNode(ref w, n, p);
        }

        static DbExprArg[] ToArgs(IReadOnlyList<DbExprNode> nodes)
        {
            if (nodes == null || nodes.Count == 0)
                return Array.Empty<DbExprArg>();
            var a = new DbExprArg[nodes.Count];
            for (var i = 0; i < a.Length; ++i)
                a[i] = new DbExprArg(nodes[i]);
            return a;
        }

        void WriteTemplate(ref DbSqlWriter w, String template, DbExprArg[] args)
        {
            var s = template.AsSpan();
            for (var i = 0; i < s.Length; ++i)
            {
                var c = s[i];
                if (c == '{')
                {
                    var e = s.Slice(i + 1).IndexOf('}');
                    if (e > 0 && int.TryParse(s.Slice(i + 1, e), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 0 && n < args.Length)
                    {
                        WriteOperand(ref w, args[n].Node, PrecPrimary);
                        i += e + 1;
                        continue;
                    }
                }
                w.Append(c);
            }
        }

        /// <summary>
        /// value IN list (the fragment hook), a dialect overrides it for list forms the hook can't express (MySql JSON_TABLE)
        /// </summary>
        internal virtual void WriteInList(ref DbSqlWriter w, DbInListNode l)
        {
            Child(ref w, l.Value, PrecCompare + 1, false);
            w.Append(' ');
            InList(ref w, l.FirstParameter, l.Count, l.Not);
        }

        /// <summary>
        /// A select used inside an expression (EXISTS / scalar sub query): the dialect's select without the top level parts
        /// </summary>
        internal virtual void WriteSubSelect(ref DbSqlWriter w, DbSelectModel select) => WriteSelect(ref w, select);

        /// <summary>
        /// The set of a raw SQL collection hole (the text after IN in $"x IN {list}"), with markers for the parameters:
        /// bucket: "(m, m, ...)", array: "(SELECT unnest(m))", JSON: the dialect's JSON form, empty (bucket 0): an empty sub select
        /// </summary>
        internal virtual void RawInList(ref DbSqlWriter w, int bucket, DbListMode mode, in DbColumnType elementType, char marker)
        {
            if (bucket == 0)
            {
                w.Append("(SELECT NULL WHERE FALSE)");
                return;
            }
            if (mode == DbListMode.Array)
            {
                w.Append("(SELECT unnest(");
                w.Append(marker);
                w.Append("))");
                return;
            }
            w.Append('(');
            for (var i = 0; i < bucket; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                w.Append(marker);
            }
            w.Append(')');
        }

        String QuoteText(String identifier)
        {
            ArgumentNullException.ThrowIfNull(identifier);
            var w = new DbSqlWriter(this, identifier.Length + 8);
            try
            {
                QuoteIdentifier(ref w, identifier.AsSpan());
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        String PlaceholderText(int index)
        {
            var w = new DbSqlWriter(this, 16);
            try
            {
                Parameter(ref w, index);
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// The LIKE meta characters of the portable pattern rule: % _ and the escape \ everywhere, [ ] (a character class on SQL Server) are
        /// reserved on every provider (\[ is a plain [ on MySql / PostgreSql too)
        /// </summary>
        static readonly System.Buffers.SearchValues<char> LikeMeta = System.Buffers.SearchValues.Create("\\%_[]");

        static String EscapeLikeDefault(String value)
        {
            if (value == null)
                return null;
            if (value.AsSpan().IndexOfAny(LikeMeta) < 0)
                return value;
            var sb = new StringBuilder(value.Length + 8);
            foreach (var c in value)
            {
                if (LikeMeta.Contains(c))
                    sb.Append('\\');
                sb.Append(c);
            }
            return sb.ToString();
        }

        static void TagDefault(ref DbSqlWriter w, String file, int line)
        {
            w.Append("/* ");
            if (file != null)
            {
                var f = file.AsSpan();
                var i = f.LastIndexOfAny('\\', '/');
                f = i >= 0 ? f.Slice(i + 1) : f;
                foreach (var c in f)
                    w.Append(c == '*' ? '_' : c);
                if (line > 0)
                {
                    w.Append(':');
                    w.Append(line);
                }
            }
            w.Append(" */ ");
        }

        /// <summary>
        /// Quote a string as a standard SQL literal ('...' with ' doubled, and \ doubled when the server treats it as an escape): comments, DDL text
        /// </summary>
        internal void QuotedString(ref DbSqlWriter w, String s, bool backslashEscapes)
        {
            w.Append('\'');
            foreach (var c in s)
            {
                if (c == '\'')
                    w.Append('\'');
                else if (c == '\\' && backslashEscapes)
                    w.Append('\\');
                w.Append(c);
            }
            w.Append('\'');
        }

        /// <summary>
        /// Shared identifier validation: empty, too long (UTF-8 bytes or chars), control / quote / separator characters
        /// </summary>
        internal void ValidateIdentifierCore(String name, String what, int maxLength, bool lengthInBytes)
        {
            what ??= "identifier";
            if (String.IsNullOrEmpty(name))
                throw new DbDefinitionException(String.Concat("The ", what, " name is empty"), null);
            var len = lengthInBytes ? Encoding.UTF8.GetByteCount(name) : name.Length;
            if (maxLength > 0 && len > maxLength)
                throw new DbDefinitionException(String.Concat("The ", what, " name \"", name.Length > 80 ? name.Substring(0, 80) + "..." : name, "\" is too long: ", len.ToString(), lengthInBytes ? " bytes" : " chars", ", the limit is ", maxLength.ToString()), null);
            foreach (var c in name)
            {
                if (Char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '-')
                    continue;
                throw new DbDefinitionException(String.Concat("The ", what, " name \"", name, "\" contains the character '", Char.IsControl(c) ? "\\u" + ((int)c).ToString("X4") : c.ToString(), "' (allowed: letters, digits, _ $ -)"), null);
            }
        }

        /// <summary>
        /// snake_case / lower naming shared by the dialects
        /// </summary>
        internal static String ApplyNamingCore(String codeName, DbNaming naming)
        {
            if (codeName == null)
                return null;
            switch (naming)
            {
                case DbNaming.Lower:
                    return codeName.ToLowerInvariant();
                case DbNaming.SnakeCase:
                    {
                        var sb = new StringBuilder(codeName.Length + 8);
                        for (var i = 0; i < codeName.Length; ++i)
                        {
                            var c = codeName[i];
                            if (Char.IsUpper(c))
                            {
                                if (i > 0 && codeName[i - 1] != '_' && (Char.IsLower(codeName[i - 1]) || Char.IsDigit(codeName[i - 1]) || (i + 1 < codeName.Length && Char.IsLower(codeName[i + 1]))))
                                    sb.Append('_');
                                sb.Append(Char.ToLowerInvariant(c));
                            }
                            else
                                sb.Append(c);
                        }
                        return sb.ToString();
                    }
                default:
                    return codeName;
            }
        }

        #region Merge expressions (shared by the upsert tails)

        void MergeOld(ref DbSqlWriter w, DbColumnDef c, String oldPrefix)
        {
            if (oldPrefix != null)
                w.Append(oldPrefix);
            QuoteIdentifier(ref w, c.Name.AsSpan());
        }

        void MergeNew(ref DbSqlWriter w, DbColumnDef c, String newPrefix, bool valuesFunction)
        {
            if (valuesFunction)
            {
                w.Append("VALUES(");
                QuoteIdentifier(ref w, c.Name.AsSpan());
                w.Append(')');
                return;
            }
            w.Append(newPrefix);
            QuoteIdentifier(ref w, c.Name.AsSpan());
        }

        /// <summary>
        /// The incoming value, NULLIF(new, default) when a not set (CLR default) value must never win (IgnoreDefault)
        /// </summary>
        void MergeNewGuarded(ref DbSqlWriter w, DbColumnDef c, bool ignoreDefault, String newPrefix, bool valuesFunction)
        {
            if (ignoreDefault && c.ClrDefault != null)
            {
                w.Append("NULLIF(");
                MergeNew(ref w, c, newPrefix, valuesFunction);
                w.Append(", ");
                Literal(ref w, c.ClrDefault);
                w.Append(')');
                return;
            }
            MergeNew(ref w, c, newPrefix, valuesFunction);
        }

        /// <summary>
        /// Write "col = merge expression" for one upsert column (DbMergeOp semantics, the NULL rule). oldPrefix: how the existing row's column is
        /// referenced (null = unqualified, MySql; "t." / "\"T\"." PostgreSql), newPrefix: the incoming row (new. / EXCLUDED.), valuesFunction:
        /// VALUES(c) (MariaDB), guardMinMax: LEAST / GREATEST return NULL for a NULL argument (MySql): COALESCE guards both sides.
        /// The compare based ops always read the OLD compare column; Sub: the inserted value is the negated incoming value (the stored value is
        /// minus the sum of everything written), so the update subtracts the original incoming value: old - (-new).
        /// </summary>
        internal void MergeExpressionCore(ref DbSqlWriter w, in DbMergeColumn merge, String oldPrefix, String newPrefix, bool valuesFunction, bool guardMinMax)
        {
            var c = merge.Column;
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(" = ");
            var ignore = c.MergeIgnoreDefault;
            switch (merge.Op)
            {
                case DbMergeOp.Set:
                case DbMergeOp.Keep:
                    MergeNew(ref w, c, newPrefix, valuesFunction);
                    return;
                case DbMergeOp.Add:
                case DbMergeOp.Sub:
                    w.Append("COALESCE(");
                    MergeOld(ref w, c, oldPrefix);
                    w.Append(", 0) ");
                    w.Append(merge.Op == DbMergeOp.Add ? "+" : "-");
                    w.Append(merge.Op == DbMergeOp.Add ? " COALESCE(" : " COALESCE(-");
                    MergeNew(ref w, c, newPrefix, valuesFunction);
                    w.Append(", 0)");
                    return;
                case DbMergeOp.Min:
                case DbMergeOp.Max:
                    w.Append(MinMaxCall(merge.Op == DbMergeOp.Min));
                    if (guardMinMax)
                    {
                        w.Append("COALESCE(");
                        MergeOld(ref w, c, oldPrefix);
                        w.Append(", ");
                        MergeNewGuarded(ref w, c, ignore, newPrefix, valuesFunction);
                        w.Append("), COALESCE(");
                        MergeNewGuarded(ref w, c, ignore, newPrefix, valuesFunction);
                        w.Append(", ");
                        MergeOld(ref w, c, oldPrefix);
                        w.Append("))");
                    }
                    else
                    {
                        MergeOld(ref w, c, oldPrefix);
                        w.Append(", ");
                        MergeNewGuarded(ref w, c, ignore, newPrefix, valuesFunction);
                        w.Append(')');
                    }
                    return;
            }
            // compare based ops: CASE on the OLD compare column
            var cmp = merge.Compare ?? throw new DbDefinitionException(String.Concat("Merge op ", merge.Op.ToString(), " of ", c.Name, " needs a compare column"), null, c.Name);
            var max = merge.Op == DbMergeOp.AddSameResetMax || merge.Op == DbMergeOp.SetIfNewMax || merge.Op == DbMergeOp.SetIfNewOrEqualMax;
            var orEqual = merge.Op == DbMergeOp.SetIfNewOrEqualMax || merge.Op == DbMergeOp.SetIfNewOrEqualMin;
            var addSame = merge.Op == DbMergeOp.AddSameResetMax || merge.Op == DbMergeOp.AddSameResetMin;
            w.Append("CASE WHEN ");
            MergeNewGuarded(ref w, cmp, ignore, newPrefix, valuesFunction);
            w.Append(" IS NULL THEN ");
            MergeOld(ref w, c, oldPrefix);
            w.Append(" WHEN ");
            MergeOld(ref w, cmp, oldPrefix);
            w.Append(" IS NULL OR ");
            MergeNewGuarded(ref w, cmp, ignore, newPrefix, valuesFunction);
            w.Append(max ? (orEqual ? " >= " : " > ") : (orEqual ? " <= " : " < "));
            MergeOld(ref w, cmp, oldPrefix);
            w.Append(" THEN ");
            MergeNew(ref w, c, newPrefix, valuesFunction);
            if (addSame)
            {
                w.Append(" WHEN ");
                MergeNewGuarded(ref w, cmp, ignore, newPrefix, valuesFunction);
                w.Append(" = ");
                MergeOld(ref w, cmp, oldPrefix);
                w.Append(" THEN COALESCE(");
                MergeOld(ref w, c, oldPrefix);
                w.Append(", 0) + COALESCE(");
                MergeNew(ref w, c, newPrefix, valuesFunction);
                w.Append(", 0)");
            }
            w.Append(" ELSE ");
            MergeOld(ref w, c, oldPrefix);
            w.Append(" END");
        }

        /// <summary>
        /// The aggregate of a merge op in a GROUP BY select (Merged()): Add / Sub -> COALESCE(SUM(c), 0) cast to the column type, Min / Max ->
        /// MIN / MAX(NULLIF(c, default)), Set / Keep / compare ops -> the any value function (ANY_VALUE, or the dialect's fallback)
        /// </summary>
        internal void MergeAggregateCore(ref DbSqlWriter w, in DbMergeColumn merge, String anyValue)
        {
            var c = merge.Column;
            switch (merge.Op)
            {
                case DbMergeOp.Add:
                case DbMergeOp.Sub:
                    {
                        var sum = new DbFunctionNode
                        {
                            Function = DbSqlFunction.Coalesce,
                            Args = [new DbFunctionNode { Function = DbSqlFunction.Sum, Args = [new DbColumnNode { Column = c, Type = c.Type }], Type = c.Type }, new DbLiteralNode { Value = 0, Type = c.Type }],
                            Type = c.Type,
                        };
                        CastTo(ref w, new DbExprArg(sum), c.Type, ArgWriter);
                        return;
                    }
                case DbMergeOp.Min:
                case DbMergeOp.Max:
                    w.Append(merge.Op == DbMergeOp.Min ? "MIN(" : "MAX(");
                    if (c.MergeIgnoreDefault && c.ClrDefault != null)
                    {
                        w.Append("NULLIF(");
                        QuoteIdentifier(ref w, c.Name.AsSpan());
                        w.Append(", ");
                        Literal(ref w, c.ClrDefault);
                        w.Append(')');
                    }
                    else
                        QuoteIdentifier(ref w, c.Name.AsSpan());
                    w.Append(')');
                    return;
            }
            w.Append(anyValue);
            w.Append('(');
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(')');
        }

        #endregion//Merge expressions

#if DEBUG
        /// <summary>
        /// Debug only: the dialect type, id and the profile's main flags
        /// </summary>
        public override String ToString() => String.Concat(GetType().Name, " #", Id.ToString(), Caps == null ? "" : String.Concat(" (max identifier ", Caps.MaxIdentifierLength.ToString(), ", list parameters ", Caps.ListParameters ? "yes" : "no", ")"));
#endif//DEBUG
    }
}
