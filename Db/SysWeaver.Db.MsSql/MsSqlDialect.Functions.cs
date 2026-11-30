using System;
using System.Collections.Generic;

namespace SysWeaver.Db.MsSql
{
    // The Sql.* library in T-SQL (_docs/06_Providers.md): text by code point through a supplementary character aware collation,
    // date math in UTC with DATEADD / DATEDIFF_BIG / DATETRUNC, bit operators of SQL Server 2022.
    public sealed partial class MsSqlDialect
    {
        static void Call(ref DbSqlWriter w, String name, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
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

        static bool IsInteger(DbTypeKind k) => k is DbTypeKind.Int8 or DbTypeKind.UInt8 or DbTypeKind.Int16 or DbTypeKind.UInt16 or DbTypeKind.Int32
            or DbTypeKind.UInt32 or DbTypeKind.Int64 or DbTypeKind.Enum;

        /// <summary> x COLLATE Latin1_General_100_CS_AS_SC: LEN / SUBSTRING / CHARINDEX count code points, case and accent sensitive </summary>
        void CodePoints(ref DbSqlWriter w, in DbExprArg a) => Collated(ref w, a, CodePointSearch);

        /// <summary>
        /// An argument in an explicit collation (every text argument of one call gets the same one: two different explicit collations are a
        /// collation conflict error on SQL Server)
        /// </summary>
        void Collated(ref DbSqlWriter w, in DbExprArg a, String collation)
        {
            // an Ordinal(x) argument is x (this collation is case and accent sensitive already); an expression with a collation of its own
            // (Lower / Upper / Replace) is parenthesized: two COLLATE clauses in a row are a syntax error
            var n = a.Node;
            if (n is DbFunctionNode f && f.Function == DbSqlFunction.Ordinal && f.TemplateText == null)
                n = f.Args[0];
            if (HasCollation(n))
            {
                w.Append('(');
                WriteExpression(ref w, n);
                w.Append(')');
            }
            else
                Primary(ref w, new DbExprArg(n));
            w.Append(" COLLATE ");
            w.Append(collation);
        }

        /// <summary>
        /// DATEADD(unit, n, x) that is NULL instead of an overflow error (MySql / PostgreSql give NULL / the guard of the translator handles
        /// out of range results; T-SQL fails the statement): n is checked against the unit boundaries between x and the datetime2 range ends
        /// </summary>
        void SafeDateAdd(ref DbSqlWriter w, String unit, in DbExprArg n, in DbExprArg x, DbExprWriter writeArg, bool composite)
        {
            w.Append("CASE WHEN ");
            Primary(ref w, n);
            w.Append(" BETWEEN DATEDIFF_BIG(");
            w.Append(unit);
            w.Append(", ");
            writeArg(ref w, x);
            w.Append(", CAST('0001-01-01' AS datetime2(7))) AND DATEDIFF_BIG(");
            w.Append(unit);
            w.Append(", ");
            writeArg(ref w, x);
            w.Append(", CAST('9999-12-31T23:59:59.9999999' AS datetime2(7))) THEN ");
            if (composite)
            {
                // DATEADD takes an int: whole days and the remaining seconds (exact for any bigint that fits a datetime2)
                w.Append("DATEADD(second, CAST(");
                Primary(ref w, n);
                w.Append(" % 86400 AS int), DATEADD(day, CAST(");
                Primary(ref w, n);
                w.Append(" / 86400 AS int), ");
                writeArg(ref w, x);
                w.Append("))");
            }
            else
            {
                w.Append("DATEADD(");
                w.Append(unit);
                w.Append(", ");
                writeArg(ref w, n);
                w.Append(", ");
                writeArg(ref w, x);
                w.Append(')');
            }
            w.Append(" END");
        }

        /// <summary> The length in code points, trailing spaces included: (LEN(x COLLATE .._SC + N'x') - 1) </summary>
        void Length(ref DbSqlWriter w, in DbExprArg a)
        {
            w.Append("(LEN(");
            CodePoints(ref w, a);
            w.Append(" + N'x') - 1)");
        }

        /// <summary>
        /// COUNT_BIG, SUM(CAST(x AS bigint)) for integers (SUM(int) overflows at 2^31 on SQL Server), AVG(CAST(x AS float)), MIN / MAX of bit
        /// through tinyint, DATEPART, SYSUTCDATETIME(), the code point text functions
        /// </summary>
        public override bool Function(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Count:
                    if (args.Length == 0)
                        w.Append("COUNT_BIG(*)");
                    else
                        Call(ref w, "COUNT_BIG", args, writeArg);
                    return true;
                case DbSqlFunction.CountDistinct:
                    w.Append("COUNT_BIG(DISTINCT ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Sum:
                    if (IsInteger(args[0].Node.Type.Kind))
                    {
                        w.Append("SUM(CAST(");
                        writeArg(ref w, args[0]);
                        w.Append(" AS bigint))");
                    }
                    else
                        Call(ref w, "SUM", args, writeArg);
                    return true;
                case DbSqlFunction.Min:
                case DbSqlFunction.Max:
                case DbSqlFunction.AnyValue:
                    {
                        var name = function == DbSqlFunction.Min ? "MIN(" : "MAX(";
                        if (args[0].Node.Type.Kind == DbTypeKind.Bool)
                        {
                            w.Append("CAST(");
                            w.Append(name);
                            w.Append("CAST(");
                            writeArg(ref w, args[0]);
                            w.Append(" AS tinyint)) AS bit)");
                        }
                        else
                        {
                            w.Append(name);
                            writeArg(ref w, args[0]);
                            w.Append(')');
                        }
                        return true;
                    }
                case DbSqlFunction.Avg:
                    w.Append("AVG(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS float))");
                    return true;
                case DbSqlFunction.Between:
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(" BETWEEN ");
                    WriteOperand(ref w, args[1].Node, 5);
                    w.Append(" AND ");
                    WriteOperand(ref w, args[2].Node, 5);
                    return true;
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.MatchRank:
                    return FullText(ref w, function, args, writeArg);
                case DbSqlFunction.Now:
                    w.Append("SYSUTCDATETIME()");
                    return true;
                case DbSqlFunction.Coalesce:
                    Call(ref w, "COALESCE", args, writeArg);
                    return true;
                case DbSqlFunction.Greatest:
                case DbSqlFunction.GreatestNullable:
                    Call(ref w, "GREATEST", args, writeArg);
                    return true;
                case DbSqlFunction.Least:
                case DbSqlFunction.LeastNullable:
                    Call(ref w, "LEAST", args, writeArg);
                    return true;
                case DbSqlFunction.Year:
                    DatePart(ref w, "year", args[0], writeArg);
                    return true;
                case DbSqlFunction.Quarter:
                    DatePart(ref w, "quarter", args[0], writeArg);
                    return true;
                case DbSqlFunction.Month:
                    DatePart(ref w, "month", args[0], writeArg);
                    return true;
                case DbSqlFunction.Day:
                    DatePart(ref w, "day", args[0], writeArg);
                    return true;
                case DbSqlFunction.Hour:
                    DatePart(ref w, "hour", args[0], writeArg);
                    return true;
                case DbSqlFunction.Minute:
                    DatePart(ref w, "minute", args[0], writeArg);
                    return true;
                case DbSqlFunction.Second:
                    DatePart(ref w, "second", args[0], writeArg);
                    return true;
                case DbSqlFunction.Date:
                case DbSqlFunction.ToDateOnly:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS date)");
                    return true;
                case DbSqlFunction.Length:
                    Length(ref w, args[0]);
                    return true;
                case DbSqlFunction.Lower:
                case DbSqlFunction.Upper:
                    w.Append(function == DbSqlFunction.Lower ? "LOWER(" : "UPPER(");
                    CodePoints(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Trim:
                    Call(ref w, "TRIM", args, writeArg);
                    return true;
                case DbSqlFunction.Substring:
                    w.Append("SUBSTRING(");
                    CodePoints(ref w, args[0]);
                    for (var i = 1; i < args.Length; ++i)
                    {
                        w.Append(", ");
                        writeArg(ref w, args[i]);
                    }
                    if (args.Length == 2)
                        w.Append(", 2147483647");
                    w.Append(')');
                    return true;
                case DbSqlFunction.New:
                    if (args[0].Node is DbColumnNode c)
                    {
                        w.Append("s.");
                        QuoteIdentifier(ref w, c.Column.Name.AsSpan());
                        return true;
                    }
                    return false;
                case DbSqlFunction.Like:
                case DbSqlFunction.Regex:
                    return Predicate(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        static void DatePart(ref DbSqlWriter w, String part, in DbExprArg a, DbExprWriter writeArg)
        {
            w.Append("DATEPART(");
            w.Append(part);
            w.Append(", ");
            writeArg(ref w, a);
            w.Append(')');
        }

        /// <summary> T-SQL names of the plain functions </summary>
        internal override String FunctionName(DbSqlFunction f) => f switch
        {
            DbSqlFunction.Length => null,
            DbSqlFunction.Ln => "LOG",
            DbSqlFunction.Atan2 => "ATN2",
            DbSqlFunction.Repeat => "REPLICATE",
            DbSqlFunction.PadLeft => null,
            DbSqlFunction.PadRight => null,
            DbSqlFunction.Truncate => null,
            _ => base.FunctionName(f),
        };

        /// <summary> A column compared by code unit (BIN2), values as is </summary>
        internal override void OrdinalArg(ref DbSqlWriter w, in DbExprArg a, DbExprWriter writeArg)
        {
            var n = a.Node;
            if (n is DbFunctionNode f && f.Function == DbSqlFunction.Ordinal && f.TemplateText == null)
                n = f.Args[0];
            if (n is DbColumnNode)
            {
                writeArg(ref w, new DbExprArg(n));
                w.Append(" COLLATE ");
                w.Append(MsSqlTypes.CodePointCollation);
                return;
            }
            writeArg(ref w, new DbExprArg(n));
        }

        /// <summary> OP b of the integer division in Occurrences: / b </summary>
        internal override void IntDivideTail(ref DbSqlWriter w, in DbExprArg b, DbExprWriter writeArg)
        {
            w.Append("/ ");
            Primary(ref w, b);
        }

        bool LibraryFunction(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.FalseIfNull:
                    w.Append("COALESCE(");
                    writeArg(ref w, args[0]);
                    w.Append(", CAST(0 AS bit))");
                    return true;
                case DbSqlFunction.TrimSpaces:
                    w.Append("TRIM(' ' FROM ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.SubstringClamped:
                    w.Append("SUBSTRING(");
                    CodePoints(ref w, args[0]);
                    w.Append(", GREATEST(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0) + 1, GREATEST(");
                    writeArg(ref w, args[2]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.Left:
                case DbSqlFunction.Right:
                    w.Append(function == DbSqlFunction.Left ? "LEFT(" : "RIGHT(");
                    CodePoints(ref w, args[0]);
                    w.Append(", GREATEST(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.PadLeft:
                case DbSqlFunction.PadRight:
                    // CASE WHEN len(s) >= w OR len(pad) = 0 THEN s ELSE RIGHT(REPLICATE(pad, w) + s, w) / LEFT(s + REPLICATE(pad, w), w) END
                    w.Append("CASE WHEN ");
                    Length(ref w, args[0]);
                    w.Append(" >= ");
                    Primary(ref w, args[1]);
                    w.Append(" OR ");
                    Length(ref w, args[2]);
                    w.Append(" = 0 THEN ");
                    writeArg(ref w, args[0]);
                    if (function == DbSqlFunction.PadLeft)
                    {
                        // the pad text repeated from its start, cut to the missing width, then s: LEFT(REPLICATE(pad, w), w - len(s)) + s
                        w.Append(" ELSE LEFT(REPLICATE(");
                        writeArg(ref w, args[2]);
                        w.Append(", ");
                        writeArg(ref w, args[1]);
                        w.Append(") COLLATE ");
                        w.Append(CodePointSearch);
                        w.Append(", ");
                        Primary(ref w, args[1]);
                        w.Append(" - ");
                        Length(ref w, args[0]);
                        w.Append(") + ");
                        writeArg(ref w, args[0]);
                        w.Append(" END");
                        return true;
                    }
                    else
                    {
                        w.Append(" ELSE LEFT(");
                        CodePoints(ref w, args[0]);
                        w.Append(" + REPLICATE(");
                        writeArg(ref w, args[2]);
                        w.Append(", ");
                        writeArg(ref w, args[1]);
                        w.Append(')');
                    }
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") END");
                    return true;
                case DbSqlFunction.Position:
                    // 0 based, -1 not found; CHARINDEX('', s) is 0 but '' is found at 0
                    w.Append("CASE WHEN ");
                    Length(ref w, args[1]);
                    w.Append(" = 0 THEN 0 ELSE CHARINDEX(");
                    CodePoints(ref w, args[1]);
                    w.Append(", ");
                    CodePoints(ref w, args[0]);
                    w.Append(") - 1 END");
                    return true;
                case DbSqlFunction.Contains:
                    w.Append("(CHARINDEX(");
                    CodePoints(ref w, args[1]);
                    w.Append(", ");
                    CodePoints(ref w, args[0]);
                    w.Append(") > 0 OR ");
                    Length(ref w, args[1]);
                    w.Append(" = 0)");
                    return true;
                case DbSqlFunction.StartsWith:
                case DbSqlFunction.EndsWith:
                    w.Append(function == DbSqlFunction.StartsWith ? "LEFT(" : "RIGHT(");
                    CodePoints(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[2]);
                    w.Append(") = ");
                    Primary(ref w, args[1]);
                    return true;
                case DbSqlFunction.Occurrences:
                    // the number of non overlapping occurrences: (len(s) - len(REPLACE(s, f, ''))) / len(f) in code points (UTF-8 varchar and
                    // nvarchar arguments mix: byte lengths can't be compared), 0 for an empty f
                    w.Append("CASE WHEN ");
                    Length(ref w, args[1]);
                    w.Append(" = 0 THEN 0 ELSE (");
                    Length(ref w, args[0]);
                    w.Append(" - (LEN((REPLACE(");
                    Collated(ref w, args[0], MsSqlTypes.CodePointCollation);
                    w.Append(", ");
                    Collated(ref w, args[1], MsSqlTypes.CodePointCollation);
                    w.Append(", N'')) COLLATE ");
                    w.Append(CodePointSearch);
                    w.Append(" + N'x') - 1)) / ");
                    Length(ref w, args[1]);
                    w.Append(" END");
                    return true;
                case DbSqlFunction.Replace:
                    w.Append("REPLACE(");
                    Collated(ref w, args[0], MsSqlTypes.CodePointCollation);
                    w.Append(", ");
                    Collated(ref w, args[1], MsSqlTypes.CodePointCollation);
                    w.Append(", ");
                    Collated(ref w, args[2], MsSqlTypes.CodePointCollation);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Repeat:
                    // a negative count repeats nothing (C# and MySql give ''; REPLICATE gives NULL)
                    w.Append("REPLICATE(");
                    writeArg(ref w, args[0]);
                    w.Append(", GREATEST(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.SplitPart:
                    // a multi character separator: the parts as a JSON array, the index'th element ('' beyond the last part, like split_part)
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[0]);
                    w.Append(" IS NULL OR ");
                    Primary(ref w, args[1]);
                    w.Append(" IS NULL THEN NULL WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" < 0 THEN N'' ELSE COALESCE(JSON_VALUE(N'[\"' + REPLACE(STRING_ESCAPE(");
                    writeArg(ref w, args[0]);
                    w.Append(", 'json'), STRING_ESCAPE(");
                    writeArg(ref w, args[1]);
                    w.Append(", 'json'), N'\",\"') + N'\"]', CONCAT('$[', ");
                    writeArg(ref w, args[2]);
                    w.Append(", ']')), N'') END");
                    return true;
                case DbSqlFunction.ToText:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS nvarchar(4000))");
                    return true;
                case DbSqlFunction.FormatFixed:
                    {
                        var d = (int)((DbLiteralNode)args[1].Node).Value;
                        w.Append("CAST(CAST(");
                        writeArg(ref w, args[0]);
                        w.Append(" AS decimal(38, ");
                        w.Append(Math.Clamp(d, 0, 38));
                        w.Append(")) AS nvarchar(50))");
                        return true;
                    }
                case DbSqlFunction.TryParseInt:
                case DbSqlFunction.TryParseLong:
                    {
                        // ^-?[0-9]{1,9}$ (int) / {1,18} (long): only digits after an optional minus, never an error
                        var digits = function == DbSqlFunction.TryParseInt ? 9 : 18;
                        var type = function == DbSqlFunction.TryParseInt ? "int" : "bigint";
                        w.Append("CASE WHEN ");
                        Collated(ref w, args[0], MsSqlTypes.CodePointCollation);
                        w.Append(" LIKE '[0-9]%' AND ");
                        Length(ref w, args[0]);
                        w.Append(" <= ");
                        w.Append(digits);
                        w.Append(" AND ");
                        Collated(ref w, args[0], MsSqlTypes.CodePointCollation);
                        w.Append(" NOT LIKE '%[^0-9]%' THEN CAST(");
                        writeArg(ref w, args[0]);
                        w.Append(" AS ");
                        w.Append(type);
                        w.Append(") WHEN ");
                        Collated(ref w, args[0], MsSqlTypes.CodePointCollation);
                        w.Append(" LIKE '-[0-9]%' AND ");
                        Length(ref w, args[0]);
                        w.Append(" <= ");
                        w.Append(digits + 1);
                        w.Append(" AND SUBSTRING(");
                        writeArg(ref w, args[0]);
                        w.Append(", 2, 4000) COLLATE Latin1_General_100_BIN2_UTF8 NOT LIKE '%[^0-9]%' THEN CAST(");
                        writeArg(ref w, args[0]);
                        w.Append(" AS ");
                        w.Append(type);
                        w.Append(") END");
                        return true;
                    }
                case DbSqlFunction.Sha256Hex:
                    // the hash of the UTF-8 bytes: the cast to varchar through a UTF-8 collation encodes the text (only the encoding matters here;
                    // measured: Latin1_General_100_BIN2_UTF8 still converts to code page 1252 at run time, _CI_AS_SC_UTF8 to UTF-8)
                    w.Append("LOWER(CONVERT(char(64), HASHBYTES('SHA2_256', CAST(");
                    Collated(ref w, args[0], "Latin1_General_100_CI_AS_SC_UTF8");
                    w.Append(" AS varchar(max))), 2))");
                    return true;
                case DbSqlFunction.Truncate:
                    w.Append("ROUND(");
                    writeArg(ref w, args[0]);
                    w.Append(", 0, 1)");
                    return true;
                case DbSqlFunction.Sign:
                    w.Append("CAST(SIGN(");
                    writeArg(ref w, args[0]);
                    w.Append(") AS int)");
                    return true;
                case DbSqlFunction.Radians:
                    w.Append("RADIANS(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS float))");
                    return true;
                case DbSqlFunction.ToLong:
                    w.Append("CAST(ROUND(");
                    writeArg(ref w, args[0]);
                    w.Append(", 0, 1) AS bigint)");
                    return true;
                case DbSqlFunction.TruncateTime:
                    {
                        var unit = (DbTimeUnit)((DbLiteralNode)args[1].Node).Value;
                        w.Append(unit switch
                        {
                            DbTimeUnit.Minute => "DATETRUNC(minute, ",
                            DbTimeUnit.Hour => "DATETRUNC(hour, ",
                            DbTimeUnit.Day => "DATETRUNC(day, ",
                            DbTimeUnit.IsoWeek => "DATETRUNC(iso_week, ",
                            DbTimeUnit.Month => "DATETRUNC(month, ",
                            _ => "DATETRUNC(year, ",
                        });
                        writeArg(ref w, args[0]);
                        w.Append(')');
                        return true;
                    }
                case DbSqlFunction.AddSeconds:
                    SafeDateAdd(ref w, "second", args[1], args[0], writeArg, true);
                    return true;
                case DbSqlFunction.AddHours:
                    SafeDateAdd(ref w, "hour", args[1], args[0], writeArg, false);
                    return true;
                case DbSqlFunction.AddDays:
                    SafeDateAdd(ref w, "day", args[1], args[0], writeArg, false);
                    return true;
                case DbSqlFunction.AddMonths:
                    SafeDateAdd(ref w, "month", args[1], args[0], writeArg, false);
                    return true;
                case DbSqlFunction.ShiftRight:
                    // C# >> on a signed integer is arithmetic, T-SQL >> on bigint logical: a negative value is shifted as ~((~a) >> b)
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[0]);
                    w.Append(" < 0 THEN ~((~");
                    Primary(ref w, args[0]);
                    w.Append(") >> ");
                    Primary(ref w, args[1]);
                    w.Append(") ELSE ");
                    Primary(ref w, args[0]);
                    w.Append(" >> ");
                    Primary(ref w, args[1]);
                    w.Append(" END");
                    return true;
                case DbSqlFunction.DiffSeconds:
                    // elapsed whole seconds (DATEDIFF counts boundaries): microseconds floored
                    w.Append("CAST(FLOOR(DATEDIFF_BIG(microsecond, ");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") / 1000000.0) AS bigint)");
                    return true;
                case DbSqlFunction.UnixSeconds:
                    w.Append("CAST(FLOOR(DATEDIFF_BIG(microsecond, CAST('1970-01-01' AS datetime2(6)), ");
                    writeArg(ref w, args[0]);
                    w.Append(") / 1000000.0) AS bigint)");
                    return true;
                case DbSqlFunction.DatePart:
                    {
                        var part = (DbDatePart)((DbLiteralNode)args[1].Node).Value;
                        if (part == DbDatePart.IsoDayOfWeek)
                        {
                            // Monday = 1 .. Sunday = 7 whatever @@DATEFIRST is
                            w.Append("((DATEPART(weekday, ");
                            writeArg(ref w, args[0]);
                            w.Append(") + @@DATEFIRST + 5) % 7 + 1)");
                            return true;
                        }
                        DatePart(ref w, part switch
                        {
                            DbDatePart.Year => "year",
                            DbDatePart.Month => "month",
                            DbDatePart.Day => "day",
                            DbDatePart.Hour => "hour",
                            DbDatePart.Minute => "minute",
                            DbDatePart.Second => "second",
                            _ => "dayofyear",
                        }, args[0], writeArg);
                        return true;
                    }
                case DbSqlFunction.StoredValue:
                    {
                        // a column in a stored form where SQL needs its value: a char code (the [DbRoundtrip] char of SQL Server) or ticks (an
                        // adopted bigint column of a DateTime / TimeOnly member: [DbRoundtrip] uses datetime2(7) / time(7) here)
                        var c = (DbColumnNode)args[0].Node;
                        if (c.Column.Stored == DbStoredForm.CharCode)
                        {
                            w.Append("NCHAR(");
                            writeArg(ref w, args[0]);
                            w.Append(')');
                            return true;
                        }
                        if ((Nullable.GetUnderlyingType(c.Column.Member.Type) ?? c.Column.Member.Type) == typeof(TimeOnly))
                            TicksToTime(ref w, args[0], writeArg);
                        else
                            TicksToDateTime(ref w, args[0], writeArg);
                        return true;
                    }
                case DbSqlFunction.TicksToDateTime:
                    TicksToDateTime(ref w, args[0], writeArg);
                    return true;
                case DbSqlFunction.TicksToTime:
                    TicksToTime(ref w, args[0], writeArg);
                    return true;
                case DbSqlFunction.DateTimeToTicks:
                    // whole microseconds since 0001-01-01 and the 100 ns digit
                    w.Append("(DATEDIFF_BIG(microsecond, CAST('0001-01-01' AS datetime2(7)), ");
                    writeArg(ref w, args[0]);
                    w.Append(") * 10 + DATEPART(nanosecond, ");
                    writeArg(ref w, args[0]);
                    w.Append(") / 100 % 10)");
                    return true;
                case DbSqlFunction.TimeToTicks:
                    w.Append("(DATEDIFF_BIG(second, CAST('00:00' AS time(7)), ");
                    writeArg(ref w, args[0]);
                    w.Append(") * 10000000 + DATEPART(nanosecond, ");
                    writeArg(ref w, args[0]);
                    w.Append(") / 100)");
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Ticks (100 ns since 0001-01-01) as a datetime2(7): days, seconds and the 100 ns rest added separately (DATEADD takes an int)
        /// </summary>
        void TicksToDateTime(ref DbSqlWriter w, in DbExprArg ticks, DbExprWriter writeArg)
        {
            w.Append("DATEADD(nanosecond, ");
            Primary(ref w, ticks);
            w.Append(" % 10000000 * 100, DATEADD(second, ");
            Primary(ref w, ticks);
            w.Append(" % 864000000000 / 10000000, DATEADD(day, ");
            Primary(ref w, ticks);
            w.Append(" / 864000000000, CAST('0001-01-01' AS datetime2(7)))))");
        }

        /// <summary>
        /// Ticks since midnight as a time(7)
        /// </summary>
        void TicksToTime(ref DbSqlWriter w, in DbExprArg ticks, DbExprWriter writeArg)
        {
            w.Append("DATEADD(nanosecond, ");
            Primary(ref w, ticks);
            w.Append(" % 10000000 * 100, DATEADD(second, ");
            Primary(ref w, ticks);
            w.Append(" / 10000000, CAST('00:00' AS time(7))))");
        }

        /// <summary> Integer operands truncate natively, a decimal / float division divides; an integer divided as a non integer is cast to float first </summary>
        public override void Divide(ref DbSqlWriter w, in DbExprArg a, in DbExprArg b, bool integer, DbExprWriter writeArg)
        {
            if (!integer && IsInteger(a.Node.Type.Kind) && IsInteger(b.Node.Type.Kind))
            {
                w.Append("CAST(");
                writeArg(ref w, a);
                w.Append(" AS float)");
            }
            else
                WriteOperand(ref w, a.Node, 9);
            w.Append(" / ");
            WriteOperand(ref w, b.Node, 9);
        }

        /// <summary> [c] / [c] DESC (NULLs sort first ascending, like MySql) </summary>
        public override void OrderTerm(ref DbSqlWriter w, in DbExprArg term, bool descending, DbExprWriter writeArg)
        {
            writeArg(ref w, term);
            if (descending)
                w.Append(" DESC");
        }

        /// <summary> CAST(x AS type) (text: nvarchar(max) without a collation) </summary>
        public override void CastTo(ref DbSqlWriter w, in DbExprArg value, in DbColumnType type, DbExprWriter writeArg)
        {
            w.Append("CAST(");
            writeArg(ref w, value);
            w.Append(" AS ");
            var k = type.Kind;
            if (k is DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Enum)
                w.Append(type.Length > 0 && type.Length <= MsSqlTypes.MaxNVarChar / 2 && k == DbTypeKind.String ? String.Concat("nvarchar(", MsSqlTypes.NVarCharUnits(type.Length).ToString(System.Globalization.CultureInfo.InvariantCulture), ")") : "nvarchar(max)");
            else
                TypeName(ref w, type, false);
            w.Append(')');
        }

        /// <summary> CONCAT(a, b, ...) (NULL as ''), COALESCE(a, N'') for a single part </summary>
        public override void Concat(ref DbSqlWriter w, ReadOnlySpan<DbExprArg> parts, DbExprWriter writeArg)
        {
            if (parts.Length == 1)
            {
                w.Append("COALESCE(");
                writeArg(ref w, parts[0]);
                w.Append(", N'')");
                return;
            }
            Call(ref w, "CONCAT", parts, writeArg);
        }

        /// <summary> LIKE .. ESCAPE '\', REGEXP_LIKE (2025, compatibility 170), BETWEEN </summary>
        public override bool Predicate(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Like:
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(" LIKE ");
                    WriteOperand(ref w, args[1].Node, 5);
                    w.Append(LikeEscapeClause);
                    return true;
                case DbSqlFunction.Regex:
                    if (!Caps.Regex)
                        return false;
                    w.Append("REGEXP_LIKE(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    if (args.Length > 2 && args[2].Node is DbLiteralNode { Value: true })
                        w.Append(", 'i'");
                    else
                        w.Append(", 'c'");
                    w.Append(')');
                    return true;
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.Between:
                    return Function(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        #region DDL

        /// <summary> IF SCHEMA_ID(N's') IS NULL EXEC(N'CREATE SCHEMA [s]') (CREATE SCHEMA must be alone in its batch) </summary>
        public override void CreateSchema(ref DbSqlWriter w, String schema, bool ifNotExists)
        {
            if (ifNotExists)
            {
                w.Append("IF SCHEMA_ID(");
                NString(ref w, schema);
                w.Append(") IS NULL ");
            }
            w.Append("EXEC(");
            NString(ref w, String.Concat("CREATE SCHEMA ", Quote(schema)));
            w.Append(')');
        }

        void Default(ref DbSqlWriter w, DbTableDef table, DbColumnDef c)
        {
            if (c.Computed != null || c.Identity)
                return;
            String expr = null;
            if (c.Default != null)
                expr = c.Default;
            else
                switch (c.DefaultKind)
                {
                    case DbDefaultKind.Now:
                        expr = "SYSUTCDATETIME()";
                        break;
                    case DbDefaultKind.NewGuid:
                        expr = "NEWID()";
                        break;
                    case DbDefaultKind.Empty:
                        {
                            var lw = new DbSqlWriter(this, 32);
                            try
                            {
                                Literal(ref lw, c.ClrDefault ?? (c.Member.UnderlyingType == typeof(String) ? "" : null));
                                expr = lw.ToText();
                            }
                            finally
                            {
                                lw.Dispose();
                            }
                            break;
                        }
                }
            if (expr == null)
                return;
            w.Append(" CONSTRAINT ");
            QuoteIdentifier(ref w, DefaultName(table.Ref.Name, c.Name).AsSpan());
            w.Append(" DEFAULT (");
            w.Append(expr);
            w.Append(')');
        }

        /// <summary> The name of a column's default constraint: DF_&lt;table&gt;_&lt;column&gt; (defaults are named constraints on SQL Server) </summary>
        internal static String DefaultName(String table, String column) => String.Concat("DF_", table, "_", column);

        void ColumnDefinition(ref DbSqlWriter w, DbTableDef table, DbColumnDef c)
        {
            QuoteIdentifier(ref w, c.Name.AsSpan());
            if (c.Computed != null)
            {
                // a computed column has no declared type
                w.Append(" AS (");
                w.Append(c.Computed);
                w.Append(')');
                if (c.ComputedStored)
                {
                    w.Append(" PERSISTED");
                    if (!c.Nullable)
                        w.Append(" NOT NULL");
                }
                return;
            }
            w.Append(' ');
            ColumnType(ref w, c.Type);
            if (c.Identity)
                w.Append(" IDENTITY(1,1)");
            w.Append(c.Nullable ? " NULL" : " NOT NULL");
            Default(ref w, table, c);
            // a JSON document stored as text (SQL Server 2022): the server validates it
            if (c.Type.IsJsonScalar || (!Caps.Json && c.Type.Kind is DbTypeKind.Json or DbTypeKind.Array))
            {
                w.Append(" CHECK (ISJSON(");
                QuoteIdentifier(ref w, c.Name.AsSpan());
                w.Append(c.Type.IsJsonScalar ? ", VALUE) = 1)" : ") = 1)");
            }
        }

        void Key(ref DbSqlWriter w, IReadOnlyList<DbColumnDef> pk)
        {
            for (var i = 0; i < pk.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, pk[i].Name.AsSpan());
            }
        }

        /// <summary> The name of a table's primary key constraint: PK_&lt;table&gt; </summary>
        internal static String PrimaryKeyName(String table) => String.Concat("PK_", table);

        String Filegroup(DbTableDef table, int i)
        {
            var l = table.PartitionLocations ?? (IReadOnlyList<String>)Filegroups;
            return l == null || l.Count == 0 ? null : l[i % l.Count];
        }

        /// <summary>
        /// IF OBJECT_ID(N'[s].[t]', N'U') IS NULL CREATE TABLE [s].[t] ([Id] bigint IDENTITY(1,1) NOT NULL, [Name] nvarchar(128) COLLATE
        /// Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_t_Name] DEFAULT (N''), CONSTRAINT [PK_t] PRIMARY KEY CLUSTERED ([Id])) [ON [ps_t_mo]([Time])];
        /// IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE ...) CREATE INDEX [IX_t_a] ON [s].[t] ([a], [b] DESC) INCLUDE (..) WHERE ..;
        /// range partitioned: CREATE PARTITION FUNCTION [pf_t_mo] (datetime2(6)) AS RANGE RIGHT FOR VALUES (...) and CREATE PARTITION SCHEME
        /// [ps_t_mo] AS PARTITION [pf_t_mo] ALL TO ([PRIMARY]) first (see MsSqlPartitions); comments as MS_Description extended properties.
        /// </summary>
        public override void CreateTable(ref DbSqlWriter w, DbTableDef table, bool ifNotExists)
        {
            var rp = table.Partitioning as DbRangePartitioning;
            String scheme = null, partCol = null;
            if (rp != null)
            {
                var col = ColumnOf(table, rp);
                partCol = col.Name;
                var pf = MsSqlPartitions.Function(table.Ref.Name, rp);
                scheme = MsSqlPartitions.Scheme(table.Ref.Name, rp);
                var parts = rp.Initial(table.Time.GetUtcNow().UtcDateTime);
                w.Append("IF NOT EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = ");
                NString(ref w, pf);
                w.Append(") CREATE PARTITION FUNCTION ");
                QuoteIdentifier(ref w, pf.AsSpan());
                w.Append(" (");
                TypeName(ref w, col.Type, false);
                w.Append(") AS RANGE RIGHT FOR VALUES (");
                // the first range (-inf, b1) is the first partition, the ranges up to the last bound follow, [bn, +inf) is the overflow
                for (var i = 0; i < parts.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    Literal(ref w, parts[i].UpperBound);
                }
                w.Append(')');
                w.StatementEnd();
                w.Append("IF NOT EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = ");
                NString(ref w, scheme);
                w.Append(") CREATE PARTITION SCHEME ");
                QuoteIdentifier(ref w, scheme.AsSpan());
                w.Append(" AS PARTITION ");
                QuoteIdentifier(ref w, pf.AsSpan());
                if (Filegroup(table, 0) == null)
                    w.Append(" ALL TO ([PRIMARY])");
                else
                {
                    w.Append(" TO (");
                    for (var i = 0; i <= parts.Count; ++i)
                    {
                        if (i > 0)
                            w.Append(", ");
                        QuoteIdentifier(ref w, Filegroup(table, i).AsSpan());
                    }
                    w.Append(')');
                }
                w.StatementEnd();
            }
            if (ifNotExists)
            {
                w.Append("IF OBJECT_ID(");
                NString(ref w, table.Ref.Quoted);
                w.Append(", N'U') IS NULL ");
            }
            w.Append("CREATE TABLE ");
            w.Table(table.Ref);
            w.Append(" (");
            var first = true;
            foreach (var c in table.Columns)
            {
                if (!first)
                    w.Append(", ");
                first = false;
                ColumnDefinition(ref w, table, c);
            }
            if (table.PrimaryKey.Count > 0)
            {
                w.Append(", CONSTRAINT ");
                QuoteIdentifier(ref w, PrimaryKeyName(table.Ref.Name).AsSpan());
                w.Append(" PRIMARY KEY CLUSTERED (");
                Key(ref w, table.PrimaryKey);
                w.Append(')');
            }
            w.Append(')');
            if (scheme != null)
            {
                w.Append(" ON ");
                QuoteIdentifier(ref w, scheme.AsSpan());
                w.Append('(');
                QuoteIdentifier(ref w, partCol.AsSpan());
                w.Append(')');
            }
            if (table.Options != null)
            {
                var any = false;
                foreach (var kv in table.Options)
                {
                    if (kv.Value == null || kv.Key.Equals("COMMENT", StringComparison.OrdinalIgnoreCase))
                        continue;
                    w.Append(any ? ", " : " WITH (");
                    any = true;
                    w.Append(kv.Key);
                    w.Append(" = ");
                    w.Append(kv.Value);
                }
                if (any)
                    w.Append(')');
            }
            foreach (var ix in table.Indices)
            {
                w.StatementEnd();
                CreateIndexCore(ref w, table, ix, true);
            }
            if (table.Comment != null)
            {
                w.StatementEnd();
                Description(ref w, table.Ref, null, table.Comment, false);
            }
            foreach (var c in table.Columns)
            {
                if (c.Comment == null)
                    continue;
                w.StatementEnd();
                Description(ref w, table.Ref, c.Name, c.Comment, false);
            }
        }

        /// <summary>
        /// The MS_Description extended property of a table / column (add, or update when it exists: replace)
        /// </summary>
        void Description(ref DbSqlWriter w, DbTableRef table, String column, String text, bool replace)
        {
            var schema = table.Schema ?? "dbo";
            if (replace)
            {
                w.Append("IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE name = N'MS_Description' AND major_id = OBJECT_ID(");
                NString(ref w, table.Quoted);
                w.Append(") AND minor_id = ");
                if (column == null)
                    w.Append('0');
                else
                {
                    w.Append("COLUMNPROPERTY(OBJECT_ID(");
                    NString(ref w, table.Quoted);
                    w.Append("), ");
                    NString(ref w, column);
                    w.Append(", 'ColumnId')");
                }
                w.Append(") EXEC sys.sp_dropextendedproperty @name = N'MS_Description'");
                Levels(ref w, schema, table.Name, column);
                w.Append("; ");
            }
            w.Append("EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = ");
            NString(ref w, text);
            Levels(ref w, schema, table.Name, column);
        }

        static void Levels(ref DbSqlWriter w, String schema, String table, String column)
        {
            w.Append(", @level0type = N'SCHEMA', @level0name = ");
            NString(ref w, schema);
            w.Append(", @level1type = N'TABLE', @level1name = ");
            NString(ref w, table);
            if (column != null)
            {
                w.Append(", @level2type = N'COLUMN', @level2name = ");
                NString(ref w, column);
            }
        }

        /// <summary> DROP TABLE [IF EXISTS] [s].[t] </summary>
        public override void DropTable(ref DbSqlWriter w, DbTableRef table, bool ifExists)
        {
            w.Append(ifExists ? "DROP TABLE IF EXISTS " : "DROP TABLE ");
            w.Table(table);
        }

        /// <summary> ALTER TABLE [s].[t] ADD [c] type NULL CONSTRAINT [DF_t_c] DEFAULT (..) (metadata only for NULL / constant defaults) </summary>
        public override void AddColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ADD ");
            ColumnDefinition(ref w, table, column);
        }

        /// <summary>
        /// ALTER TABLE .. DROP CONSTRAINT [the default] (when there is one); ALTER TABLE .. ALTER COLUMN [c] type [COLLATE ..] NULL / NOT NULL;
        /// ALTER TABLE .. ADD CONSTRAINT [DF_t_c] DEFAULT (..) FOR [c] (SQL Server can't change a column that has a default constraint)
        /// </summary>
        public override void AlterColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column, DbColumnInfo actual)
        {
            // the hidden text column of a full text index depends on the column: dropped, and created again (the index is populated again)
            var fullText = FullTextOf(table, column);
            if (fullText != null)
                foreach (var ix in fullText)
                {
                    DropFullText(ref w, table, ix);
                    w.StatementEnd();
                }
            if (actual?.DefaultName != null)
            {
                w.Append("ALTER TABLE ");
                w.Table(table.Ref);
                w.Append(" DROP CONSTRAINT ");
                QuoteIdentifier(ref w, actual.DefaultName.AsSpan());
                w.StatementEnd();
            }
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ALTER COLUMN ");
            QuoteIdentifier(ref w, column.Name.AsSpan());
            w.Append(' ');
            ColumnType(ref w, column.Type);
            w.Append(column.Nullable ? " NULL" : " NOT NULL");
            var dw = new DbSqlWriter(this, 64);
            String def;
            try
            {
                Default(ref dw, table, column);
                def = dw.ToText();
            }
            finally
            {
                dw.Dispose();
            }
            if (def.Length > 0)
            {
                w.StatementEnd();
                w.Append("ALTER TABLE ");
                w.Table(table.Ref);
                w.Append(" ADD");
                // " CONSTRAINT [DF_..] DEFAULT (..)" + " FOR [c]"
                w.Append(def);
                w.Append(" FOR ");
                QuoteIdentifier(ref w, column.Name.AsSpan());
            }
            if (fullText != null)
                foreach (var ix in fullText)
                {
                    w.StatementEnd();
                    CreateFullText(ref w, table, ix);
                }
        }

        /// <summary>
        /// The column's default constraint is dropped first (found by catalog, its name may be generated), then ALTER TABLE .. DROP COLUMN [c]
        /// (one batch: the variable lives in it)
        /// </summary>
        public override void DropColumn(ref DbSqlWriter w, DbTableDef table, String column)
        {
            w.Append("DECLARE @df sysname = (SELECT d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id WHERE d.parent_object_id = OBJECT_ID(");
            NString(ref w, table.Ref.Quoted);
            w.Append(") AND c.name = ");
            NString(ref w, column);
            w.Append("); IF @df IS NOT NULL BEGIN DECLARE @q nvarchar(max) = N'ALTER TABLE ' + ");
            NString(ref w, table.Ref.Quoted);
            w.Append(" + N' DROP CONSTRAINT ' + QUOTENAME(@df); EXEC(@q) END; ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP COLUMN ");
            QuoteIdentifier(ref w, column.AsSpan());
        }

        void CreateIndexCore(ref DbSqlWriter w, DbTableDef table, DbIndexDef index, bool ifNotExists)
        {
            if (index.FullText)
            {
                CreateFullText(ref w, table, index);
                return;
            }
            if (ifNotExists)
            {
                w.Append("IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(");
                NString(ref w, table.Ref.Quoted);
                w.Append(") AND name = ");
                NString(ref w, index.Name);
                w.Append(") ");
            }
            w.Append(index.Unique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ");
            QuoteIdentifier(ref w, index.Name.AsSpan());
            w.Append(" ON ");
            w.Table(table.Ref);
            w.Append(" (");
            for (var i = 0; i < index.Columns.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                QuoteIdentifier(ref w, index.Columns[i].Column.AsSpan());
                if (index.Columns[i].Descending)
                    w.Append(" DESC");
            }
            w.Append(')');
            if (index.Include != null && index.Include.Count > 0)
            {
                w.Append(" INCLUDE (");
                for (var i = 0; i < index.Include.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    QuoteIdentifier(ref w, index.Include[i].AsSpan());
                }
                w.Append(')');
            }
            if (index.Where != null)
            {
                w.Append(" WHERE ");
                w.Append(index.Where);
            }
        }

        /// <summary> IF NOT EXISTS (..) CREATE [UNIQUE] INDEX [ix] ON [s].[t] (..) (index names are per table on SQL Server) </summary>
        public override void CreateIndex(ref DbSqlWriter w, DbTableDef table, DbIndexDef index) => CreateIndexCore(ref w, table, index, true);

        /// <summary> DROP INDEX IF EXISTS [ix] ON [s].[t] </summary>
        public override void DropIndex(ref DbSqlWriter w, DbTableDef table, String index)
        {
            var drop = String.Concat("DROP INDEX IF EXISTS ", Quote(index), " ON ", table.Ref.Quoted);
            if (!DropFullText(ref w, table, index, drop))
                w.Append(drop);
        }

        /// <summary>
        /// The current primary key constraint (any name) is dropped, then ALTER TABLE .. ADD CONSTRAINT [PK_t] PRIMARY KEY CLUSTERED (..)
        /// </summary>
        public override void ReplacePrimaryKey(ref DbSqlWriter w, DbTableDef table)
        {
            w.Append("DECLARE @pk sysname = (SELECT name FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(");
            NString(ref w, table.Ref.Quoted);
            w.Append(") AND type = 'PK'); IF @pk IS NOT NULL BEGIN DECLARE @q nvarchar(max) = N'ALTER TABLE ' + ");
            NString(ref w, table.Ref.Quoted);
            w.Append(" + N' DROP CONSTRAINT ' + QUOTENAME(@pk); EXEC(@q) END");
            if (table.PrimaryKey.Count == 0)
                return;
            w.Append("; ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ADD CONSTRAINT ");
            QuoteIdentifier(ref w, PrimaryKeyName(table.Ref.Name).AsSpan());
            w.Append(" PRIMARY KEY CLUSTERED (");
            Key(ref w, table.PrimaryKey);
            w.Append(')');
        }

        /// <summary>
        /// COMMENT -> the MS_Description extended property; DATA_COMPRESSION -> ALTER TABLE .. REBUILD WITH (DATA_COMPRESSION = ..); other
        /// options -> ALTER TABLE .. REBUILD WITH (option = value)
        /// </summary>
        public override void AlterTableOptions(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbOptionDiff> changes)
        {
            var first = true;
            foreach (var c in changes)
            {
                if (c.Expected == null)
                    continue;
                if (c.Option.Equals("COMMENT", StringComparison.OrdinalIgnoreCase))
                {
                    if (w.Length > 0)
                        w.StatementEnd();
                    Description(ref w, table.Ref, null, c.Expected, true);
                    continue;
                }
                if (first)
                {
                    if (w.Length > 0)
                        w.StatementEnd();
                    w.Append("ALTER TABLE ");
                    w.Table(table.Ref);
                    w.Append(" REBUILD WITH (");
                }
                else
                    w.Append(", ");
                first = false;
                w.Append(c.Option);
                w.Append(" = ");
                w.Append(c.Expected);
            }
            if (!first)
                w.Append(')');
        }

        /// <summary>
        /// Add:  /* p202701 */ ALTER PARTITION SCHEME [ps] NEXT USED [fg]; ALTER PARTITION FUNCTION [pf]() SPLIT RANGE (upper) - metadata only:
        ///       maintenance keeps the open ended last partition empty ("ahead" ranges)
        /// Drop: /* p202401 */ TRUNCATE TABLE .. WITH (PARTITIONS (n)) (n found by $PARTITION), then MERGE RANGE of its lower bound (or of its upper
        ///       bound for the first range) - partition numbers shift after a merge, the layer's names never do
        /// </summary>
        public override void Partition(ref DbSqlWriter w, DbTableDef table, DbPartitionPlan plan)
        {
            if (plan == null || plan.IsEmpty)
                return;
            if (table.Partitioning is not DbRangePartitioning rp)
                return;
            var col = ColumnOf(table, rp);
            var pf = MsSqlPartitions.Function(table.Ref.Name, rp);
            var ps = MsSqlPartitions.Scheme(table.Ref.Name, rp);
            foreach (var op in plan.Ops)
            {
                switch (op.Kind)
                {
                    case DbPartitionOpKind.Add:
                    case DbPartitionOpKind.SplitOverflow:
                        if (w.Length > 0)
                            w.StatementEnd();
                        w.Append("/* ");
                        w.Append(op.Name);
                        w.Append(" */ ALTER PARTITION SCHEME ");
                        QuoteIdentifier(ref w, ps.AsSpan());
                        w.Append(" NEXT USED ");
                        QuoteIdentifier(ref w, (op.Location ?? "PRIMARY").AsSpan());
                        w.Append("; ALTER PARTITION FUNCTION ");
                        QuoteIdentifier(ref w, pf.AsSpan());
                        w.Append("() SPLIT RANGE (");
                        Literal(ref w, op.UpperBound);
                        w.Append(')');
                        break;
                    case DbPartitionOpKind.Drop:
                    case DbPartitionOpKind.SwitchOut:
                        {
                            var lower = rp.Lower(op.UpperBound);
                            if (w.Length > 0)
                                w.StatementEnd();
                            w.Append("/* ");
                            w.Append(op.Name);
                            w.Append(" */ DECLARE @n int = $PARTITION.");
                            QuoteIdentifier(ref w, pf.AsSpan());
                            w.Append('(');
                            Literal(ref w, lower);
                            w.Append("); DECLARE @q nvarchar(max) = N'TRUNCATE TABLE ' + ");
                            NString(ref w, table.Ref.Quoted);
                            w.Append(" + N' WITH (PARTITIONS (' + CAST(@n AS nvarchar(10)) + N'))'; EXEC(@q); IF EXISTS (SELECT 1 FROM sys.partition_range_values v JOIN sys.partition_functions f ON f.function_id = v.function_id WHERE f.name = ");
                            NString(ref w, pf);
                            w.Append(" AND CAST(v.value AS ");
                            TypeName(ref w, col.Type, false);
                            w.Append(") = ");
                            Literal(ref w, lower);
                            w.Append(") ALTER PARTITION FUNCTION ");
                            QuoteIdentifier(ref w, pf.AsSpan());
                            w.Append("() MERGE RANGE (");
                            Literal(ref w, lower);
                            w.Append(") ELSE ALTER PARTITION FUNCTION ");
                            QuoteIdentifier(ref w, pf.AsSpan());
                            w.Append("() MERGE RANGE (");
                            Literal(ref w, op.UpperBound);
                            w.Append(')');
                            break;
                        }
                }
            }
        }

        /// <summary> ALTER INDEX ALL ON [s].[t] REBUILD / UPDATE STATISTICS [s].[t] </summary>
        public override void Maintenance(ref DbSqlWriter w, DbTableRef table, DbMaintenance op)
        {
            if (op == DbMaintenance.Optimize)
            {
                w.Append("ALTER INDEX ALL ON ");
                w.Table(table);
                w.Append(" REBUILD");
                return;
            }
            w.Append("UPDATE STATISTICS ");
            w.Table(table);
        }

        #endregion//DDL
    }
}
