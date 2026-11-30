using System;

namespace SysWeaver.Db
{
    // The standard SQL renderings of the Sql.* library primitives (DbSqlFunction members for [DbFunction]s, see _docs/10_Functions.md).
    // MySql and PostgreSql render their own spelling where it differs (collations, DIV, bit operators, dates, regular
    // expressions) and call base.Function for the rest; the translator composes the guards (CASE, NULLIF, COALESCE), so these are small.
    public abstract partial class DbStandardDialect
    {
        /// <summary>
        /// The name of a plain function (name(args)) in this dialect, null = not a plain function. Standard / MySql: upper case.
        /// </summary>
        internal virtual String FunctionName(DbSqlFunction f) => f switch
        {
            DbSqlFunction.Length => "CHAR_LENGTH",
            DbSqlFunction.Abs => "ABS",
            DbSqlFunction.Floor => "FLOOR",
            DbSqlFunction.Ceiling => "CEILING",
            DbSqlFunction.Ln => "LN",
            DbSqlFunction.Log10 => "LOG10",
            DbSqlFunction.Sqrt => "SQRT",
            DbSqlFunction.Exp => "EXP",
            DbSqlFunction.Sin => "SIN",
            DbSqlFunction.Cos => "COS",
            DbSqlFunction.Asin => "ASIN",
            DbSqlFunction.Atan2 => "ATAN2",
            DbSqlFunction.Radians => "RADIANS",
            DbSqlFunction.Repeat => "REPEAT",
            DbSqlFunction.Replace => "REPLACE",
            DbSqlFunction.NullIf => "NULLIF",
            DbSqlFunction.Coalesce => "COALESCE",
            DbSqlFunction.Greatest => "GREATEST",
            DbSqlFunction.Least => "LEAST",
            DbSqlFunction.Left => "LEFT",
            DbSqlFunction.Right => "RIGHT",
            DbSqlFunction.PadLeft => "LPAD",
            DbSqlFunction.PadRight => "RPAD",
            DbSqlFunction.RoundDecimal => "ROUND",
            DbSqlFunction.SubstringClamped => "SUBSTRING",
            DbSqlFunction.Sign => "SIGN",
            DbSqlFunction.Truncate => "TRUNC",
            _ => null,
        };

        /// <summary>
        /// name(a, b, ...)
        /// </summary>
        internal static void CallFunction(ref DbSqlWriter w, String name, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            w.Append(name);
            w.Append('(');
            for (var i = 0; i < args.Length; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                writeArg(ref w, args[i]);
            }
            w.Append(')');
        }

        /// <summary>
        /// The length in code points of an argument
        /// </summary>
        void CharLength(ref DbSqlWriter w, in DbExprArg a, DbExprWriter writeArg)
        {
            w.Append(FunctionName(DbSqlFunction.Length));
            w.Append('(');
            writeArg(ref w, a);
            w.Append(')');
        }

        /// <summary>
        /// An argument compared / searched by code point (standard: as is; MySql COLLATE utf8mb4_0900_bin, PostgreSql COLLATE "C" on columns)
        /// </summary>
        internal virtual void OrdinalArg(ref DbSqlWriter w, in DbExprArg a, DbExprWriter writeArg)
        {
            var n = a.Node;
            if (n is DbFunctionNode f && f.Function == DbSqlFunction.Ordinal && f.TemplateText == null)
                n = f.Args[0];
            writeArg(ref w, new DbExprArg(n));
        }

        /// <summary>
        /// The standard renderings of the library primitives (false = not supported by this dialect)
        /// </summary>
        public override bool Function(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.GreatestNullable:
                case DbSqlFunction.LeastNullable:
                    w.Append(function == DbSqlFunction.GreatestNullable ? "GREATEST(COALESCE(" : "LEAST(COALESCE(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append("), COALESCE(");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    writeArg(ref w, args[0]);
                    w.Append("))");
                    return true;
                case DbSqlFunction.Ordinal:
                    OrdinalArg(ref w, args[0], writeArg);
                    return true;
                case DbSqlFunction.NullSafeEqual:
                case DbSqlFunction.NullSafeNotEqual:
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(function == DbSqlFunction.NullSafeEqual ? " IS NOT DISTINCT FROM " : " IS DISTINCT FROM ");
                    WriteOperand(ref w, args[1].Node, 5);
                    return true;
                case DbSqlFunction.FalseIfNull:
                    w.Append("COALESCE(");
                    writeArg(ref w, args[0]);
                    w.Append(", FALSE)");
                    return true;
                case DbSqlFunction.TrimSpaces:
                    w.Append("TRIM(BOTH ' ' FROM ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.SubstringClamped:
                    w.Append(FunctionName(DbSqlFunction.SubstringClamped));
                    w.Append('(');
                    writeArg(ref w, args[0]);
                    w.Append(", GREATEST(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0) + 1, GREATEST(");
                    writeArg(ref w, args[2]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.Left:
                case DbSqlFunction.Right:
                    w.Append(FunctionName(function));
                    w.Append('(');
                    writeArg(ref w, args[0]);
                    w.Append(", GREATEST(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.PadLeft:
                case DbSqlFunction.PadRight:
                    w.Append("CASE WHEN ");
                    CharLength(ref w, args[0], writeArg);
                    w.Append(" >= ");
                    Primary(ref w, args[1]);
                    w.Append(" OR ");
                    CharLength(ref w, args[2], writeArg);
                    w.Append(" = 0 THEN ");
                    writeArg(ref w, args[0]);
                    w.Append(" ELSE ");
                    CallFunction(ref w, FunctionName(function), args, writeArg);
                    w.Append(" END");
                    return true;
                case DbSqlFunction.Occurrences:
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" = 0 THEN 0 ELSE (");
                    CharLength(ref w, args[0], writeArg);
                    w.Append(" - ");
                    w.Append(FunctionName(DbSqlFunction.Length));
                    w.Append('(');
                    w.Append(FunctionName(DbSqlFunction.Replace));
                    w.Append('(');
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ''))) ");
                    IntDivideTail(ref w, args[2], writeArg);
                    w.Append(" END");
                    return true;
                case DbSqlFunction.StartsWith:
                case DbSqlFunction.EndsWith:
                    w.Append(function == DbSqlFunction.StartsWith ? FunctionName(DbSqlFunction.Left) : FunctionName(DbSqlFunction.Right));
                    w.Append('(');
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[2]);
                    w.Append(") = ");
                    Primary(ref w, args[1]);
                    return true;
                case DbSqlFunction.Position:
                    w.Append("(POSITION(");
                    Primary(ref w, args[1]);
                    w.Append(" IN ");
                    Primary(ref w, args[0]);
                    w.Append(") - 1)");
                    return true;
                case DbSqlFunction.Contains:
                    w.Append("POSITION(");
                    Primary(ref w, args[1]);
                    w.Append(" IN ");
                    Primary(ref w, args[0]);
                    w.Append(") > 0");
                    return true;
                case DbSqlFunction.SplitPart:
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" < 0 THEN '' ELSE SPLIT_PART(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    Primary(ref w, args[2]);
                    w.Append(" + 1) END");
                    return true;
                case DbSqlFunction.ToText:
                    CastTo(ref w, args[0], new DbColumnType(DbTypeKind.String), writeArg);
                    return true;
                case DbSqlFunction.BitAnd:
                case DbSqlFunction.BitOr:
                case DbSqlFunction.BitXor:
                case DbSqlFunction.ShiftLeft:
                case DbSqlFunction.ShiftRight:
                    w.Append('(');
                    Primary(ref w, args[0]);
                    w.Append(function switch
                    {
                        DbSqlFunction.BitAnd => " & ",
                        DbSqlFunction.BitOr => " | ",
                        DbSqlFunction.BitXor => BinaryOperator(DbBinaryOp.BitXor),
                        DbSqlFunction.ShiftLeft => " << ",
                        _ => " >> ",
                    });
                    Primary(ref w, args[1]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.BitNot:
                    w.Append("(~");
                    Primary(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.ToLong:
                    {
                        var t = new DbFunctionNode { Function = DbSqlFunction.Truncate, Args = [args[0].Node], Type = args[0].Node.Type };
                        CastTo(ref w, new DbExprArg(t), new DbColumnType(DbTypeKind.Int64), writeArg);
                        return true;
                    }
            }
            var name = FunctionName(function);
            if (name == null)
                return false;
            CallFunction(ref w, name, args, writeArg);
            return true;
        }

        /// <summary>
        /// "OP b" of the integer division in Occurrences (standard "/ b", MySql "DIV b")
        /// </summary>
        internal virtual void IntDivideTail(ref DbSqlWriter w, in DbExprArg b, DbExprWriter writeArg)
        {
            w.Append("/ ");
            Primary(ref w, b);
        }

        /// <summary>
        /// The predicate style primitives are rendered by Function
        /// </summary>
        public override bool Predicate(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg) => Function(ref w, function, args, writeArg);
    }
}
