using System;
using System.Collections.Generic;
using System.Globalization;

namespace SysWeaver.Db.Sqlite
{
    /// <summary>
    /// SQLite SQL vocabulary (3.46+: RETURNING, upserts, unixepoch, the month 'floor' modifier, JSON, the math functions). Comments show the
    /// generated SQL.
    /// Storage: every integer, bool and enum is an INTEGER, DateTime / DateTimeOffset / TimeOnly / TimeSpan are INTEGER ticks (exact to 100 ns:
    /// the date functions are lowered to ticks arithmetic like [DbRoundtrip] on MySql / PostgreSql), double / float / decimal are REAL (a
    /// decimal must read back exactly: at most 15 significant digits), DateOnly is TEXT 'yyyy-MM-dd', a Guid the 16 big endian bytes.
    /// A schema is a database file attached under the schema's name (CREATE SCHEMA = ATTACH DATABASE '{folder}/{schema}.db').
    /// </summary>
    public sealed partial class SqliteDialect : DbStandardDialect
    {
        /// <summary>
        /// The dialect of a profile. folder: where the schema files are (null: offline rendering, ATTACH names the file only)
        /// </summary>
        public SqliteDialect(DbCapabilities caps, String folder) : base(caps ?? new DbCapabilities())
        {
            Folder = folder;
        }

        readonly String Folder;

        /// <summary>
        /// The column type name of an exact decimal ([DbRoundtrip]): the invariant text (TEXT affinity)
        /// </summary>
        public const String DecimalText = "DECIMAL TEXT";

        /// <summary>
        /// The column definition of an exact decimal: compared, ordered, grouped and indexed by value (the SWDB_DECIMAL collation)
        /// </summary>
        const String DecimalTextColumn = DecimalText + " COLLATE " + SqliteFunctions.DecimalOrder;

        /// <summary>
        /// The first statement of a table rebuild (the command rolls back to it when a later statement fails)
        /// </summary>
        internal const String RebuildStart = "SAVEPOINT swdb_rebuild";

        int MaxIdentifier => Caps.MaxIdentifierLength > 0 ? Caps.MaxIdentifierLength : 128;

        /// <summary>
        /// OrdinalIgnoreCase: SQLite identifiers are case insensitive (ASCII)
        /// </summary>
        public override StringComparer IdentifierComparer => StringComparer.OrdinalIgnoreCase;

        /// <summary>
        /// 0 -> 0, else the next power of two up to 16384 (padded with the last value), above it the count itself (SQLite has no array
        /// parameters; at most 32766 parameters per statement)
        /// </summary>
        public override int InBucket(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0)
                return 0;
            if (count > 16384)
                return count;
            return (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)count);
        }

        /// <summary> "name" (double quotes doubled) </summary>
        public override void QuoteIdentifier(ref DbSqlWriter w, ReadOnlySpan<char> name)
        {
            w.Append('"');
            if (name.IndexOf('"') < 0)
                w.Append(name);
            else
                foreach (var c in name)
                {
                    if (c == '"')
                        w.Append('"');
                    w.Append(c);
                }
            w.Append('"');
        }

        public override void ValidateIdentifier(String name, String what) => ValidateIdentifierCore(name, what, MaxIdentifier, false);

        /// <summary> Default AsIs (names exactly as in code, always quoted) </summary>
        public override String ApplyNaming(String codeName, DbNaming naming) => ApplyNamingCore(codeName, naming);

        /// <summary> ?1, ?2 ... (numbered: a parameter can be used more than once) </summary>
        public override void Parameter(ref DbSqlWriter w, int index)
        {
            w.Append('?');
            w.Append(index + 1);
        }

        static void Text(ref DbSqlWriter w, String s)
        {
            w.Append('\'');
            if (s.IndexOf('\'') < 0)
                w.Append(s);
            else
                foreach (var c in s)
                {
                    if (c == '\'')
                        w.Append('\'');
                    w.Append(c);
                }
            w.Append('\'');
        }

        static void Hex(ref DbSqlWriter w, byte[] b)
        {
            w.Append("X'");
            w.Append(Convert.ToHexString(b));
            w.Append('\'');
        }

        /// <summary>
        /// Literals (DbDialect.Literal rule: shape constants, DDL and debug output, never query values): 'text', X'hex' (Guid: the big
        /// endian bytes), a date time as the server's text (stored values and defaults are converted to ticks before), DateOnly 'yyyy-MM-dd', 1 / 0, NULL
        /// </summary>
        public override void Literal<T>(ref DbSqlWriter w, T value)
        {
            switch ((Object)value)
            {
                case null:
                case DBNull:
                    w.Append("NULL");
                    return;
                case bool b:
                    w.Append(b ? "1" : "0");
                    return;
                case String s:
                    Text(ref w, s);
                    return;
                case char ch:
                    Text(ref w, ch.ToString());
                    return;
                case byte[] bytes:
                    Hex(ref w, bytes);
                    return;
                case Guid g:
                    Hex(ref w, g.ToByteArray(true));
                    return;
                case DateTime dt:
                    // a date time in an expression is the server's date time text (stored values reach here as ticks already)
                    Text(ref w, (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    return;
                case DateTimeOffset dto:
                    Text(ref w, dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    return;
                case DateOnly d:
                    Text(ref w, d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    return;
                case TimeOnly to:
                    Text(ref w, to.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    return;
                case TimeSpan ts:
                    w.Append(ts.Ticks);
                    return;
                case Enum e:
                    w.Append(Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                    return;
                case double d:
                    DoubleText(ref w, d);
                    return;
                case float f:
                    DoubleText(ref w, f);
                    return;
                case IFormattable n:
                    w.Append(n.ToString(null, CultureInfo.InvariantCulture));
                    return;
            }
            Text(ref w, value.ToString());
        }

        static void DoubleText(ref DbSqlWriter w, double d)
        {
            if (double.IsNaN(d))
                w.Append("NULL");
            else if (double.IsInfinity(d))
                w.Append(d > 0 ? "9e999" : "-9e999");
            else
            {
                var s = d.ToString("R", CultureInfo.InvariantCulture);
                w.Append(s);
                // a REAL literal (1.0, not the INTEGER 1)
                if (s.IndexOfAny(['.', 'E', 'e']) < 0)
                    w.Append(".0");
            }
        }

        /// <summary> Functions belong to the connection (built in, extensions, the provider's C# functions): an extern call is the bare name </summary>
        internal override bool SchemaFunctions => false;

        /// <summary> 0.25 (an INTEGER looking double gets ".0": 1 would be an INTEGER) </summary>
        internal override void DoubleLiteral(ref DbSqlWriter w, double d)
        {
            if (!double.IsFinite(d))
                throw new DbValidationException("NaN / Infinity can't be written as a literal", DbValidationRule.NotANumber, null, d.ToString(CultureInfo.InvariantCulture));
            DoubleText(ref w, d);
        }

        static void Collate(ref DbSqlWriter w, in DbColumnType type)
        {
            var c = type.Collation ?? ((type.Text & DbTextOptions.CaseInsensitive) != 0 ? SqliteFunctions.CaseInsensitive : null);
            if (c == null)
                return;
            w.Append(" COLLATE ");
            w.Append(c);
        }

        static void Sized(ref DbSqlWriter w, String name, int n)
        {
            w.Append(name);
            w.Append('(');
            w.Append(n);
            w.Append(')');
        }

        /// <summary>
        /// Declared types that keep the layer's type in the catalog (sqlite_schema keeps the text) and have the right affinity:
        /// Bool -> BOOLEAN, Int8 TINYINT, UInt8 UNSIGNED TINYINT, Int16 SMALLINT, UInt16 UNSIGNED SMALLINT, Int32 INT, UInt32 UNSIGNED INT,
        /// Int64 / ticks BIGINT, UInt64 UNSIGNED BIGINT, Float32 FLOAT, Float64 DOUBLE, Decimal DECIMAL(p,s) (REAL values), String(n) VARCHAR(n),
        /// Text / Enum TEXT, FixedString(n) CHAR(n) (case insensitive: COLLATE SWDB_CI; BINARY, the default, is code point order), Binary(n)
        /// VARBINARY(n), FixedBinary(n) BINARY(n), Blob BLOB, Guid GUID (the 16 bytes), Date DATE ('yyyy-MM-dd'), Json / Array JSON TEXT.
        /// Lengths are not enforced by SQLite: the layer checks them before writing.
        /// </summary>
        public override void ColumnType(ref DbSqlWriter w, in DbColumnType type)
        {
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                    w.Append("BOOLEAN");
                    return;
                case DbTypeKind.Int8:
                    w.Append("TINYINT");
                    return;
                case DbTypeKind.UInt8:
                    w.Append("UNSIGNED TINYINT");
                    return;
                case DbTypeKind.Int16:
                    w.Append("SMALLINT");
                    return;
                case DbTypeKind.UInt16:
                    w.Append("UNSIGNED SMALLINT");
                    return;
                case DbTypeKind.Int32:
                    w.Append("INT");
                    return;
                case DbTypeKind.UInt32:
                    w.Append("UNSIGNED INT");
                    return;
                case DbTypeKind.Int64:
                    // ticks of a date / time member: "DATETIME BIGINT" (INTEGER affinity; the catalog reports the CLR type)
                    if (type.Custom != null)
                    {
                        w.Append(type.Custom);
                        w.Append(' ');
                    }
                    w.Append("BIGINT");
                    return;
                case DbTypeKind.TimeSpan:
                case DbTypeKind.DateTime:
                case DbTypeKind.DateTimeOffset:
                case DbTypeKind.LocalDateTime:
                case DbTypeKind.Time:
                    w.Append("BIGINT");
                    return;
                case DbTypeKind.UInt64:
                    w.Append("UNSIGNED BIGINT");
                    return;
                case DbTypeKind.Float32:
                    w.Append("FLOAT");
                    return;
                case DbTypeKind.Float64:
                    w.Append("DOUBLE");
                    return;
                case DbTypeKind.Decimal:
                    if (type.IsUnboundedDecimal)
                    {
                        w.Append(DecimalTextColumn);
                        return;
                    }
                    w.Append("DECIMAL(");
                    w.Append(type.Precision == 0 ? 19 : type.Precision);
                    w.Append(',');
                    w.Append(type.Precision == 0 ? 4 : type.Scale);
                    w.Append(')');
                    return;
                case DbTypeKind.String:
                    if (type.Length == int.MaxValue)
                        w.Append("TEXT");
                    else
                        Sized(ref w, "VARCHAR", type.Length == 0 ? DbMapping.DefaultStringLength : type.Length);
                    Collate(ref w, type);
                    return;
                case DbTypeKind.FixedString:
                    Sized(ref w, "CHAR", type.Length == 0 ? 1 : type.Length);
                    Collate(ref w, type);
                    return;
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                    w.Append("TEXT");
                    Collate(ref w, type);
                    return;
                case DbTypeKind.Binary:
                    if (type.Length > 0 && type.Length != int.MaxValue)
                        Sized(ref w, "VARBINARY", type.Length);
                    else
                        w.Append("BLOB");
                    return;
                case DbTypeKind.FixedBinary:
                    Sized(ref w, "BINARY", type.Length == 0 ? 16 : type.Length);
                    return;
                case DbTypeKind.Blob:
                    w.Append("BLOB");
                    return;
                case DbTypeKind.Guid:
                    w.Append("GUID");
                    return;
                case DbTypeKind.Date:
                    w.Append("DATE");
                    return;
                case DbTypeKind.Json:
                case DbTypeKind.Array:
                    w.Append("JSON TEXT");
                    return;
                case DbTypeKind.Custom:
                    w.Append(String.Equals(type.Custom, DecimalText, StringComparison.OrdinalIgnoreCase) ? DecimalTextColumn : type.Custom);
                    return;
            }
            throw new DbDefinitionException(String.Concat("The column type ", type.ToText(), " has no SQLite mapping"), null);
        }

        static Type Clr(Type t) => Nullable.GetUnderlyingType(t) ?? t;

        /// <summary>
        /// The marker of a ticks column (the first word of its declared type): DATETIME, DATETIMEOFFSET, TIME
        /// </summary>
        internal static String TicksOf(Type t) => t == typeof(DateTime) ? TicksDateTime : t == typeof(DateTimeOffset) ? TicksOffset : TicksTime;

        internal const String TicksDateTime = "DATETIME";
        internal const String TicksOffset = "DATETIMEOFFSET";
        internal const String TicksTime = "TIME";

        /// <summary>
        /// DateTime / DateTimeOffset / TimeOnly -> Int64 ticks (SQLite has no date time type: the stored form of [DbRoundtrip], exact),
        /// char -> Int32 (its code unit), a native enum -> TEXT, the rest as wanted / the CLR default
        /// </summary>
        public override DbColumnType MapType(Type clrType, in DbColumnType wanted)
        {
            var w = wanted.Kind == DbTypeKind.Default ? DbMapping.OfClr(clrType) : wanted;
            if (w.Kind == DbTypeKind.Custom)
                return w;
            var t = Clr(clrType);
            if ((t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeOnly))
                && w.Kind is DbTypeKind.DateTime or DbTypeKind.DateTimeOffset or DbTypeKind.LocalDateTime or DbTypeKind.Time)
                return new DbColumnType(DbTypeKind.Int64, Custom: TicksOf(t));
            if (t == typeof(char) && w.Kind is DbTypeKind.FixedString or DbTypeKind.String && w.Length <= 1)
                return new DbColumnType(DbTypeKind.Int32);
            return w;
        }

        /// <summary>
        /// The core's converters (ticks, char codes, TimeSpan) and the text forms of Guid / enum columns (SqliteConverters): the provider's command binds and reads everything else by storage class
        /// </summary>
        public override IDbValueConverter GetConverter(Type clrType, in DbColumnType type) => SqliteConverters.Get(clrType, type);

        /// <summary>
        /// [DbRoundtrip]: decimal -> DECIMAL TEXT COLLATE SWDB_DECIMAL (the exact invariant text: compared, sorted and indexed by value, computed as REAL in SQL), the rest
        /// stores exactly anyway (date times are ticks, char codes, float a REAL)
        /// </summary>
        public override DbColumnType RoundtripType(Type clrType, in DbColumnType wanted)
            => Clr(clrType) == typeof(decimal) ? new DbColumnType(DbTypeKind.Custom, Custom: DecimalText) : wanted;

        /// <summary> LIMIT ?n OFFSET ?m (LIMIT -1 for an offset only) </summary>
        public override void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter)
        {
            w.Append("LIMIT ");
            if (limitParameter != null)
                Parameter(ref w, limitParameter.Value);
            else
                w.Append("-1");
            if (skipParameter != null)
            {
                w.Append(" OFFSET ");
                Parameter(ref w, skipParameter.Value);
            }
        }

        /// <summary> IN (?1, ?2, ...) </summary>
        public override void InList(ref DbSqlWriter w, int firstParameter, int count, bool not)
        {
            w.Append(not ? "NOT IN (" : "IN (");
            for (var i = 0; i < count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                Parameter(ref w, firstParameter + i);
            }
            w.Append(')');
        }

        internal override void RawInList(ref DbSqlWriter w, int bucket, DbListMode mode, in DbColumnType elementType, char marker)
        {
            if (bucket == 0)
            {
                w.Append("(SELECT NULL WHERE 0)");
                return;
            }
            base.RawInList(ref w, bucket, mode, elementType, marker);
        }

        // Writes are rendered whole by WriteWrite (DbStandardDialect) from DbWriteModel:
        //   Insert:       INSERT INTO "s"."t" ("a", "b") VALUES (?1, ?2), (?3, ?4) [RETURNING "id"]
        //   InsertIgnore: ... ON CONFLICT DO NOTHING
        //   Upsert:       ... ON CONFLICT ("pk") DO UPDATE SET "c" = excluded."c", ...

        /// <summary>
        /// ... ON CONFLICT ("pk1", "pk2") DO UPDATE SET "count" = COALESCE("count", 0) + COALESCE(excluded."count", 0), "best" = max(COALESCE(...),
        /// COALESCE(...)) (min / max are NULL for a NULL argument: guarded like MySql); an unqualified column is the existing row
        /// </summary>
        public override void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges) => Tail(ref w, table, merges, default);

        internal override void UpsertTail(ref DbSqlWriter w, DbWriteModel write) => Tail(ref w, write.Table, write.Merges, write.ConflictTarget);

        void Tail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges, DbColumnSet target)
        {
            w.Append(" ON CONFLICT (");
            var first = true;
            if (target.IsEmpty)
                foreach (var k in table.PrimaryKey)
                {
                    if (!first)
                        w.Append(", ");
                    first = false;
                    QuoteIdentifier(ref w, k.Name.AsSpan());
                }
            else
                foreach (var c in table.Columns)
                {
                    if (!target.Contains(c.Member.Index))
                        continue;
                    if (!first)
                        w.Append(", ");
                    first = false;
                    QuoteIdentifier(ref w, c.Name.AsSpan());
                }
            w.Append(')');
            var n = 0;
            if (merges != null)
                foreach (var m in merges)
                {
                    if (m.Op == DbMergeOp.Keep)
                        continue;
                    w.Append(n++ == 0 ? " DO UPDATE SET " : ", ");
                    MergeExpression(ref w, m);
                }
            if (n == 0)
                w.Append(" DO NOTHING");
        }

        public override void MergeExpression(ref DbSqlWriter w, in DbMergeColumn merge) => MergeExpressionCore(ref w, merge, null, "excluded.", false, true);

        /// <summary> See DbMergeOp: Add / Sub -> CAST(COALESCE(SUM(c), 0) AS type), Min / Max -> MIN / MAX(NULLIF(c, default)), Set / Keep -> MAX(c) </summary>
        public override void MergeAggregate(ref DbSqlWriter w, in DbMergeColumn merge) => MergeAggregateCore(ref w, merge, "MAX");

        internal override String MinMaxCall(bool min) => min ? "min(" : "max(";

        internal override long NativeDateTicks => TimeSpan.TicksPerMillisecond;

        public override DbIdentityStrategy IdentityStrategy => DbIdentityStrategy.Returning;

        /// <summary>
        /// The marker of a single row upsert's inserted flag: an insert sets last_insert_rowid to the new row, the update path leaves it (the
        /// command sets it to -1 before such a statement, see SqliteDbCommand)
        /// </summary>
        internal const String InsertedFlag = "(rowid = last_insert_rowid())";

        /// <summary> (rowid = last_insert_rowid()): true when the upsert inserted the row </summary>
        internal override String UpsertInsertedFlag => InsertedFlag;

        /// <summary> No row locks: nothing (DbTxMode.Locked / Serializable begin IMMEDIATE: the database is locked for writers) </summary>
        public override void Lock(ref DbSqlWriter w, DbLockMode mode) { }

        /// <summary> No XOR operator: rendered as (a | b) - (a &amp; b) </summary>
        internal override String BinaryOperator(DbBinaryOp op) => op == DbBinaryOp.BitXor ? null : base.BinaryOperator(op);

        /// <summary> SQLite has no default LIKE escape: the portable backslash is declared (LIKE is case sensitive: PRAGMA case_sensitive_like) </summary>
        internal override String LikeEscapeClause => " ESCAPE '\\'";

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

        /// <summary>
        /// CAST(strftime('%Y', x) AS INTEGER) (x: a date time text of the server, see TicksToDateTime)
        /// </summary>
        static void Part(ref DbSqlWriter w, String format, in DbExprArg x, DbExprWriter writeArg)
        {
            w.Append("CAST(strftime('");
            w.Append(format);
            w.Append("', ");
            writeArg(ref w, x);
            w.Append(") AS INTEGER)");
        }

        /// <summary> A date time text with milliseconds ('yyyy-MM-dd HH:mm:ss.fff') </summary>
        const String DateTimeFormat = "%Y-%m-%d %H:%M:%f";

        public override bool Function(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Count:
                    if (args.Length == 0)
                        w.Append("COUNT(*)");
                    else
                        Call(ref w, "COUNT", args, writeArg);
                    return true;
                case DbSqlFunction.CountDistinct:
                    w.Append("COUNT(DISTINCT ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Sum:
                    Call(ref w, "SUM", args, writeArg);
                    return true;
                case DbSqlFunction.Min:
                    Call(ref w, "MIN", args, writeArg);
                    return true;
                case DbSqlFunction.Max:
                    Call(ref w, "MAX", args, writeArg);
                    return true;
                case DbSqlFunction.Avg:
                    w.Append("AVG(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS REAL))");
                    return true;
                case DbSqlFunction.AnyValue:
                    // (a bare column of an aggregate query is any value of the group: MAX is deterministic)
                    Call(ref w, "MAX", args, writeArg);
                    return true;
                case DbSqlFunction.Between:
                    writeArg(ref w, args[0]);
                    w.Append(" BETWEEN ");
                    writeArg(ref w, args[1]);
                    w.Append(" AND ");
                    writeArg(ref w, args[2]);
                    return true;
                case DbSqlFunction.Now:
                    w.Append("strftime('");
                    w.Append(DateTimeFormat);
                    w.Append("', 'now')");
                    return true;
                case DbSqlFunction.Coalesce:
                    Call(ref w, "COALESCE", args, writeArg);
                    return true;
                case DbSqlFunction.Greatest:
                    Call(ref w, "max", args, writeArg);
                    return true;
                case DbSqlFunction.Least:
                    Call(ref w, "min", args, writeArg);
                    return true;
                case DbSqlFunction.Year:
                    Part(ref w, "%Y", args[0], writeArg);
                    return true;
                case DbSqlFunction.Quarter:
                    w.Append("((");
                    Part(ref w, "%m", args[0], writeArg);
                    w.Append(" + 2) / 3)");
                    return true;
                case DbSqlFunction.Month:
                    Part(ref w, "%m", args[0], writeArg);
                    return true;
                case DbSqlFunction.Day:
                    Part(ref w, "%d", args[0], writeArg);
                    return true;
                case DbSqlFunction.Hour:
                    Part(ref w, "%H", args[0], writeArg);
                    return true;
                case DbSqlFunction.Minute:
                    Part(ref w, "%M", args[0], writeArg);
                    return true;
                case DbSqlFunction.Second:
                    Part(ref w, "%S", args[0], writeArg);
                    return true;
                case DbSqlFunction.Date:
                    Call(ref w, "date", args, writeArg);
                    return true;
                case DbSqlFunction.Length:
                    Call(ref w, "length", args, writeArg);
                    return true;
                case DbSqlFunction.Lower:
                case DbSqlFunction.Upper:
                    // Unicode simple case mapping (C#: SQLite's lower / upper are ASCII only)
                    w.Append(function == DbSqlFunction.Lower ? "swdb_lower(" : "swdb_upper(");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Trim:
                    Call(ref w, "trim", args, writeArg);
                    return true;
                case DbSqlFunction.Substring:
                    Call(ref w, "substr", args, writeArg);
                    return true;
                case DbSqlFunction.New:
                    if (args[0].Node is DbColumnNode c)
                    {
                        w.Append("excluded.");
                        QuoteIdentifier(ref w, c.Column.Name.AsSpan());
                        return true;
                    }
                    return false;
                case DbSqlFunction.Like:
                case DbSqlFunction.Regex:
                    return Predicate(ref w, function, args, writeArg);
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.MatchRank:
                    return FullTextFunction(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        /// <summary> Lower case names of the SQLite core / math functions </summary>
        internal override String FunctionName(DbSqlFunction f) => f switch
        {
            DbSqlFunction.Length => "length",
            DbSqlFunction.Abs => "abs",
            DbSqlFunction.Floor => "floor",
            DbSqlFunction.Ceiling => "ceil",
            DbSqlFunction.Ln => "ln",
            DbSqlFunction.Log10 => "log10",
            DbSqlFunction.Sqrt => "sqrt",
            DbSqlFunction.Exp => "exp",
            DbSqlFunction.Sin => "sin",
            DbSqlFunction.Cos => "cos",
            DbSqlFunction.Asin => "asin",
            DbSqlFunction.Atan2 => "atan2",
            DbSqlFunction.Radians => "radians",
            DbSqlFunction.Replace => "replace",
            DbSqlFunction.NullIf => "NULLIF",
            DbSqlFunction.Coalesce => "COALESCE",
            DbSqlFunction.Greatest => "max",
            DbSqlFunction.Least => "min",
            DbSqlFunction.RoundDecimal => "round",
            DbSqlFunction.SubstringClamped => "substr",
            DbSqlFunction.Sign => "sign",
            DbSqlFunction.Truncate => "trunc",
            _ => null,
        };

        /// <summary> x repeated n times (no repeat / lpad on SQLite): replace(hex(zeroblob(n)), '00', x) </summary>
        static void Repeat(ref DbSqlWriter w, DbDialect d, in DbExprArg x, in DbExprArg n, DbExprWriter writeArg)
        {
            w.Append("replace(hex(zeroblob(max(");
            writeArg(ref w, n);
            w.Append(", 0))), '00', ");
            writeArg(ref w, x);
            w.Append(')');
        }

        /// <summary>
        /// The SQLite spelling of the Sql.* library primitives (_docs/10_Functions.md): instr searches, substr for LEFT / RIGHT, zeroblob
        /// repeats, C# functions for regular expressions / SHA-256 / split_part, date times as 'yyyy-MM-dd HH:MM:SS.SSS' texts in UTC
        /// </summary>
        bool LibraryFunction(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.GreatestNullable:
                case DbSqlFunction.LeastNullable:
                    w.Append(function == DbSqlFunction.GreatestNullable ? "max(COALESCE(" : "min(COALESCE(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append("), COALESCE(");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    writeArg(ref w, args[0]);
                    w.Append("))");
                    return true;
                case DbSqlFunction.TrimSpaces:
                    w.Append("trim(");
                    writeArg(ref w, args[0]);
                    w.Append(", ' ')");
                    return true;
                case DbSqlFunction.SubstringClamped:
                    w.Append("substr(");
                    writeArg(ref w, args[0]);
                    w.Append(", max(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0) + 1, max(");
                    writeArg(ref w, args[2]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.Left:
                    w.Append("substr(");
                    writeArg(ref w, args[0]);
                    w.Append(", 1, max(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0))");
                    return true;
                case DbSqlFunction.Right:
                    // the last n characters: substr from length - n + 1 (at least 1)
                    w.Append("substr(");
                    writeArg(ref w, args[0]);
                    w.Append(", max(length(");
                    writeArg(ref w, args[0]);
                    w.Append(") - max(");
                    writeArg(ref w, args[1]);
                    w.Append(", 0), 0) + 1)");
                    return true;
                case DbSqlFunction.Repeat:
                    Repeat(ref w, this, args[0], args[1], writeArg);
                    return true;
                case DbSqlFunction.PadLeft:
                case DbSqlFunction.PadRight:
                    {
                        // (the translator guards the cases without padding: x is shorter than n, the pad is not empty)
                        w.Append("CASE WHEN length(");
                        writeArg(ref w, args[0]);
                        w.Append(") >= ");
                        Primary(ref w, args[1]);
                        w.Append(" OR length(");
                        writeArg(ref w, args[2]);
                        w.Append(") = 0 THEN ");
                        writeArg(ref w, args[0]);
                        w.Append(" ELSE ");
                        if (function == DbSqlFunction.PadRight)
                        {
                            writeArg(ref w, args[0]);
                            w.Append(" || ");
                        }
                        w.Append("substr(");
                        Repeat(ref w, this, args[2], args[1], writeArg);
                        w.Append(", 1, ");
                        Primary(ref w, args[1]);
                        w.Append(" - length(");
                        writeArg(ref w, args[0]);
                        w.Append("))");
                        if (function == DbSqlFunction.PadLeft)
                        {
                            w.Append(" || ");
                            writeArg(ref w, args[0]);
                        }
                        w.Append(" END");
                        return true;
                    }
                case DbSqlFunction.Position:
                    w.Append("(instr(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") - 1)");
                    return true;
                case DbSqlFunction.Contains:
                    w.Append("instr(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") > 0");
                    return true;
                case DbSqlFunction.StartsWith:
                    w.Append("substr(");
                    writeArg(ref w, args[0]);
                    w.Append(", 1, ");
                    writeArg(ref w, args[2]);
                    w.Append(") = ");
                    Primary(ref w, args[1]);
                    return true;
                case DbSqlFunction.EndsWith:
                    w.Append("substr(");
                    writeArg(ref w, args[0]);
                    w.Append(", length(");
                    writeArg(ref w, args[0]);
                    w.Append(") - ");
                    Primary(ref w, args[2]);
                    w.Append(" + 1) = ");
                    Primary(ref w, args[1]);
                    return true;
                case DbSqlFunction.SplitPart:
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" < 0 THEN '' ELSE swdb_split_part(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    Primary(ref w, args[2]);
                    w.Append(" + 1) END");
                    return true;
                case DbSqlFunction.FormatFixed:
                    w.Append("printf('%.");
                    w.Append((int)((DbLiteralNode)args[1].Node).Value);
                    w.Append("f', ");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.TryParseInt:
                case DbSqlFunction.TryParseLong:
                    w.Append("CASE WHEN swdb_regex(");
                    writeArg(ref w, args[0]);
                    // \z, not $: .NET's $ also matches before a final line break ("12\n" would parse)
                    w.Append(function == DbSqlFunction.TryParseInt ? ", '^-?[0-9]{1,9}\\z', 0) THEN CAST(" : ", '^-?[0-9]{1,18}\\z', 0) THEN CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS INTEGER) END");
                    return true;
                case DbSqlFunction.Sha256Hex:
                    w.Append("swdb_sha256(");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.BitXor:
                    w.Append("((");
                    Primary(ref w, args[0]);
                    w.Append(" | ");
                    Primary(ref w, args[1]);
                    w.Append(") - (");
                    Primary(ref w, args[0]);
                    w.Append(" & ");
                    Primary(ref w, args[1]);
                    w.Append("))");
                    return true;
                case DbSqlFunction.ToLong:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS INTEGER)");
                    return true;
                case DbSqlFunction.ToText:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS TEXT)");
                    return true;
                case DbSqlFunction.TruncateTime:
                    {
                        var unit = (DbTimeUnit)((DbLiteralNode)args[1].Node).Value;
                        if (unit == DbTimeUnit.IsoWeek)
                        {
                            // the Monday on or before the day
                            w.Append("(date(");
                            writeArg(ref w, args[0]);
                            w.Append(", '-6 days', 'weekday 1') || ' 00:00:00.000')");
                            return true;
                        }
                        w.Append(unit switch
                        {
                            DbTimeUnit.Minute => "strftime('%Y-%m-%d %H:%M:00.000', ",
                            DbTimeUnit.Hour => "strftime('%Y-%m-%d %H:00:00.000', ",
                            DbTimeUnit.Day => "strftime('%Y-%m-%d 00:00:00.000', ",
                            DbTimeUnit.Month => "strftime('%Y-%m-01 00:00:00.000', ",
                            _ => "strftime('%Y-01-01 00:00:00.000', ",
                        });
                        writeArg(ref w, args[0]);
                        w.Append(')');
                        return true;
                    }
                case DbSqlFunction.AddSeconds:
                case DbSqlFunction.AddHours:
                case DbSqlFunction.AddDays:
                case DbSqlFunction.AddMonths:
                    {
                        // modifiers: '+n days'; months clamp to the last day of the month ('floor', 3.46+) like DateTime.AddMonths
                        var date = args[0].Node.Type.Kind == DbTypeKind.Date;
                        w.Append(date ? "date(" : "strftime('" + DateTimeFormat + "', ");
                        writeArg(ref w, args[0]);
                        w.Append(", ");
                        Primary(ref w, args[1]);
                        w.Append(function switch
                        {
                            DbSqlFunction.AddSeconds => " || ' seconds')",
                            DbSqlFunction.AddHours => " || ' hours')",
                            DbSqlFunction.AddDays => " || ' days')",
                            _ => " || ' months', 'floor')",
                        });
                        return true;
                    }
                case DbSqlFunction.DiffSeconds:
                    w.Append("(unixepoch(");
                    writeArg(ref w, args[1]);
                    w.Append(") - unixepoch(");
                    writeArg(ref w, args[0]);
                    w.Append("))");
                    return true;
                case DbSqlFunction.UnixSeconds:
                    w.Append("unixepoch(");
                    writeArg(ref w, args[0]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.DatePart:
                    {
                        var part = (DbDatePart)((DbLiteralNode)args[1].Node).Value;
                        Part(ref w, part switch
                        {
                            DbDatePart.Year => "%Y",
                            DbDatePart.Month => "%m",
                            DbDatePart.Day => "%d",
                            DbDatePart.Hour => "%H",
                            DbDatePart.Minute => "%M",
                            DbDatePart.Second => "%S",
                            DbDatePart.IsoDayOfWeek => "%u",
                            _ => "%j",
                        }, args[0], writeArg);
                        return true;
                    }
                case DbSqlFunction.ToDateOnly:
                    Call(ref w, "date", args, writeArg);
                    return true;
                case DbSqlFunction.StoredValue:
                    {
                        // a ticks / char code column where SQL needs its value
                        var c = (DbColumnNode)args[0].Node;
                        if (c.Column.Stored == DbStoredForm.CharCode)
                        {
                            w.Append("char(");
                            writeArg(ref w, args[0]);
                            w.Append(')');
                            return true;
                        }
                        if (Clr(c.Column.Member.Type) == typeof(TimeOnly))
                            TicksToTime(ref w, args[0]);
                        else
                            TicksToDateTime(ref w, args[0]);
                        return true;
                    }
                case DbSqlFunction.TicksToDateTime:
                    TicksToDateTime(ref w, args[0]);
                    return true;
                case DbSqlFunction.TicksToTime:
                    TicksToTime(ref w, args[0]);
                    return true;
                case DbSqlFunction.DateTimeToTicks:
                    // milliseconds of the text (unixepoch 'subsec': a REAL of seconds, rounded to whole milliseconds)
                    w.Append("(CAST(round(unixepoch(");
                    writeArg(ref w, args[0]);
                    w.Append(", 'subsec') * 1000) AS INTEGER) * 10000 + 621355968000000000)");
                    return true;
                case DbSqlFunction.TimeToTicks:
                    w.Append("(CAST(round(unixepoch('1970-01-01 ' || ");
                    writeArg(ref w, args[0]);
                    w.Append(", 'subsec') * 1000) AS INTEGER) * 10000)");
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Ticks (100 ns since 0001-01-01 UTC) as the date time text with milliseconds: strftime('%Y-%m-%d %H:%M:%f', ms / 1000.0 - 62135596800, 'unixepoch')
        /// </summary>
        void TicksToDateTime(ref DbSqlWriter w, in DbExprArg ticks)
        {
            w.Append("strftime('");
            w.Append(DateTimeFormat);
            w.Append("', (");
            Primary(ref w, ticks);
            w.Append(" / 10000) / 1000.0 - 62135596800, 'unixepoch')");
        }

        /// <summary>
        /// Ticks since midnight as 'HH:MM:SS.SSS'
        /// </summary>
        void TicksToTime(ref DbSqlWriter w, in DbExprArg ticks)
        {
            w.Append("strftime('%H:%M:%f', (");
            Primary(ref w, ticks);
            w.Append(" / 10000) / 1000.0, 'unixepoch')");
        }

        /// <summary> a / b: integer operands truncate natively, everything else divides as REAL (a decimal 5.0 is stored as the INTEGER 5) </summary>
        public override void Divide(ref DbSqlWriter w, in DbExprArg a, in DbExprArg b, bool integer, DbExprWriter writeArg)
        {
            if (integer)
            {
                WriteOperand(ref w, a.Node, 9);
                w.Append(" / ");
                WriteOperand(ref w, b.Node, 9);
                return;
            }
            w.Append("CAST(");
            writeArg(ref w, a);
            w.Append(" AS REAL) / ");
            WriteOperand(ref w, b.Node, 9);
        }

        /// <summary> "c" / "c" DESC (NULL is the smallest value, as on MySql) </summary>
        public override void OrderTerm(ref DbSqlWriter w, in DbExprArg term, bool descending, DbExprWriter writeArg)
        {
            writeArg(ref w, term);
            if (descending)
                w.Append(" DESC");
        }

        /// <summary> CAST(x AS INTEGER / REAL / TEXT / BLOB) by the type's storage class </summary>
        public override void CastTo(ref DbSqlWriter w, in DbExprArg value, in DbColumnType type, DbExprWriter writeArg)
        {
            // a decimal / double parameter is bound as a REAL already (SqliteValues): no CAST, which would keep an expression index from
            // being used (WHERE expr = CAST(?1 AS REAL) scans, WHERE expr = ?1 seeks)
            if (value.Node is DbParameterNode && type.Kind is DbTypeKind.Decimal or DbTypeKind.Float64 or DbTypeKind.Float32)
            {
                writeArg(ref w, value);
                return;
            }
            w.Append("CAST(");
            writeArg(ref w, value);
            w.Append(type.Kind switch
            {
                DbTypeKind.Bool or DbTypeKind.Int8 or DbTypeKind.UInt8 or DbTypeKind.Int16 or DbTypeKind.UInt16 or DbTypeKind.Int32 or DbTypeKind.UInt32
                    or DbTypeKind.Int64 or DbTypeKind.UInt64 or DbTypeKind.TimeSpan or DbTypeKind.DateTime or DbTypeKind.DateTimeOffset
                    or DbTypeKind.LocalDateTime or DbTypeKind.Time => " AS INTEGER)",
                DbTypeKind.Float32 or DbTypeKind.Float64 or DbTypeKind.Decimal => " AS REAL)",
                DbTypeKind.Binary or DbTypeKind.FixedBinary or DbTypeKind.Blob or DbTypeKind.Guid => " AS BLOB)",
                _ => " AS TEXT)",
            });
        }

        /// <summary> (COALESCE(a, '') || COALESCE(b, '')) </summary>
        public override void Concat(ref DbSqlWriter w, ReadOnlySpan<DbExprArg> parts, DbExprWriter writeArg)
        {
            w.Append('(');
            for (var i = 0; i < parts.Length; ++i)
            {
                if (i > 0)
                    w.Append(" || ");
                w.Append("COALESCE(");
                writeArg(ref w, parts[i]);
                w.Append(", '')");
            }
            w.Append(')');
        }

        /// <summary> "Enabled" / NOT "Enabled" </summary>
        public override void BoolPredicate(ref DbSqlWriter w, in DbExprArg value, bool negate, DbExprWriter writeArg)
        {
            if (negate)
                w.Append("NOT ");
            writeArg(ref w, value);
        }

        /// <summary> LIKE ... ESCAPE '\' (case sensitive: PRAGMA case_sensitive_like = ON), swdb_regex(v, p, ci) (.NET), BETWEEN </summary>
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
                    w.Append("swdb_regex(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(args.Length > 2 && args[2].Node is DbLiteralNode { Value: true } ? ", 1)" : ", 0)");
                    return true;
                case DbSqlFunction.Between:
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                    return Function(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        /// <summary>
        /// PRAGMA busy_timeout = DbParams.LockWaitSeconds * 1000; PRAGMA case_sensitive_like = ON (LIKE compares like =); PRAGMA
        /// foreign_keys = ON
        /// </summary>
        public override void SessionPrologue(ref DbSqlWriter w, DbParams p)
        {
            LockWaitSetting(ref w, p?.LockWaitSeconds ?? 30);
            w.StatementEnd();
            w.Append("PRAGMA case_sensitive_like = ON");
            w.StatementEnd();
            w.Append("PRAGMA foreign_keys = ON");
        }

        /// <summary>
        /// BEGIN IMMEDIATE (Default, Locked, Serializable: the write lock of the database is taken at the start, so a transaction never fails
        /// half way because another one wrote; readers never wait in WAL mode) / BEGIN (Snapshot: reads see the database as of the first read, a
        /// write after another transaction's commit fails with SQLITE_BUSY_SNAPSHOT, DbErrorKind.Serialization)
        /// </summary>
        public override void BeginTransaction(ref DbSqlWriter w, DbTxMode mode) => w.Append(mode == DbTxMode.Snapshot ? "BEGIN DEFERRED" : "BEGIN IMMEDIATE");

        /// <summary> PRAGMA name = value </summary>
        public override void SetSession(ref DbSqlWriter w, String name, String value)
        {
            ValidateIdentifier(name, "session setting");
            w.Append("PRAGMA ");
            w.Append(name);
            w.Append(" = ");
            SessionValue(ref w, value);
        }

        /// <summary> PRAGMA busy_timeout = ms (how long a writer waits for the database lock; 0 = fail at once) </summary>
        internal override void LockWaitSetting(ref DbSqlWriter w, int seconds)
        {
            w.Append("PRAGMA busy_timeout = ");
            w.Append((long)Math.Max(0, seconds) * 1000);
        }

        /// <summary> EXPLAIN QUERY PLAN returns (id, parent, notused, detail) rows: the core indents the details by their depth </summary>
        internal override bool ExplainRows => true;

        /// <summary> EXPLAIN QUERY PLAN (no costs, no analyze) </summary>
        internal override void Explain(ref DbSqlWriter w, bool analyze)
        {
            if (analyze)
                throw new DbUsageException("SQLite has no EXPLAIN ANALYZE: use ExplainAsync without analyze (EXPLAIN QUERY PLAN)", DbUsageRule.NotSupportedByProvider);
            w.Append("EXPLAIN QUERY PLAN ");
        }

        /// <summary> Nothing: SQLite accepts explicit INTEGER PRIMARY KEY values and continues after the largest </summary>
        public override void ExplicitIdentity(ref DbSqlWriter w, DbTableDef table, bool before) { }

        /// <summary> SAVEPOINT "n" / RELEASE SAVEPOINT "n" / ROLLBACK TO SAVEPOINT "n" </summary>
        public override void Savepoint(ref DbSqlWriter w, String name, DbSavepointOp op)
        {
            w.Append(op switch
            {
                DbSavepointOp.Create => "SAVEPOINT ",
                DbSavepointOp.Release => "RELEASE SAVEPOINT ",
                _ => "ROLLBACK TO SAVEPOINT ",
            });
            QuoteIdentifier(ref w, name.AsSpan());
        }

        /// <summary> BINARY text sorts by code point (ordinal), SWDB_CI ignoring case, BINARY(16) guids by their big endian bytes </summary>
        public override IComparer<T> KeyComparer<T>(in DbColumnType type)
        {
            if (typeof(T) == typeof(String))
                return (IComparer<T>)(Object)((type.Text & DbTextOptions.CaseInsensitive) != 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (typeof(T) == typeof(Guid))
                return (IComparer<T>)(Object)Comparer<Guid>.Create(static (x, y) =>
                {
                    Span<byte> a = stackalloc byte[16];
                    Span<byte> b = stackalloc byte[16];
                    x.TryWriteBytes(a, true, out _);
                    y.TryWriteBytes(b, true, out _);
                    return a.SequenceCompareTo(b);
                });
            return Comparer<T>.Default;
        }

        /// <summary> No partitions on SQLite </summary>
        public override void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions)
            => throw new DbUsageException("SQLite has no partitions", DbUsageRule.NotSupportedByProvider);

        /// <summary>
        /// The file of a schema: {folder}/{schema}.db
        /// </summary>
        internal String SchemaFile(String schema) => Folder == null ? schema + ".db" : SqliteDbProvider.SchemaFile(Folder, schema);

        /// <summary> ATTACH DATABASE '{folder}/{schema}.db' AS "s" (creates the file; the provider attaches it to every connection after this) </summary>
        public override void CreateSchema(ref DbSqlWriter w, String schema, bool ifNotExists)
        {
            SqliteDbProvider.CheckSchemaName(schema);
            w.Append("ATTACH DATABASE ");
            Text(ref w, SchemaFile(schema));
            w.Append(" AS ");
            QuoteIdentifier(ref w, schema.AsSpan());
        }

        void ColumnDefinition(ref DbSqlWriter w, DbTableDef table, DbColumnDef c, bool inlineKey)
        {
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(' ');
            if (c.Identity)
            {
                // the rowid: ids never reused (AUTOINCREMENT)
                if (!inlineKey)
                    throw new DbDefinitionException(String.Concat("The identity column ", c.Name, " of ", table.Ref.Quoted, " must be the only primary key column on SQLite (an INTEGER PRIMARY KEY)"), null, c.Name);
                w.Append("INTEGER PRIMARY KEY AUTOINCREMENT");
                return;
            }
            ColumnType(ref w, c.Type);
            if (c.Computed != null)
            {
                w.Append(" GENERATED ALWAYS AS (");
                w.Append(c.Computed);
                w.Append(c.ComputedStored ? ") STORED" : ") VIRTUAL");
            }
            w.Append(c.Nullable ? " NULL" : " NOT NULL");
            // a JSON column only takes JSON (also raw SQL writes): CHECK (json_valid("c"))
            if (c.Type.Kind == DbTypeKind.Json && c.Computed == null)
            {
                w.Append(" CHECK (json_valid(");
                QuoteIdentifier(ref w, c.Name.AsSpan());
                w.Append("))");
            }
            if (c.Computed == null)
                Default(ref w, c);
        }

        void Default(ref DbSqlWriter w, DbColumnDef c)
        {
            if (c.Default != null)
            {
                w.Append(" DEFAULT ");
                var d = c.Default;
                // an expression default is in parentheses (literals as they are)
                if (d.Length > 0 && d[0] != '(' && d[0] != '\'' && d[0] != '-' && d[0] != 'X' && !char.IsDigit(d[0]) && d != "NULL")
                {
                    w.Append('(');
                    w.Append(d);
                    w.Append(')');
                }
                else
                    w.Append(d);
                return;
            }
            switch (c.DefaultKind)
            {
                case DbDefaultKind.Now:
                    w.Append(" DEFAULT (strftime('");
                    w.Append(DateTimeFormat);
                    w.Append("', 'now'))");
                    break;
                case DbDefaultKind.NewGuid:
                    // a random RFC 4122 version 4 Guid (version nibble 4, variant 8 - b), big endian like the parameters
                    w.Append(" DEFAULT (unhex(hex(randomblob(6)) || '4' || substr(hex(randomblob(2)), 2) || substr('89AB', 1 + (abs(random()) % 4), 1) || substr(hex(randomblob(2)), 2) || hex(randomblob(6))))");
                    break;
                case DbDefaultKind.Empty:
                    w.Append(" DEFAULT ");
                    Literal(ref w, c.ClrDefault ?? (c.Member.UnderlyingType == typeof(String) ? "" : null));
                    break;
            }
        }

        static void Key(ref DbSqlWriter w, IReadOnlyList<DbColumnDef> pk, DbDialect d)
        {
            for (var i = 0; i < pk.Count; ++i)
            {
                if (i > 0)
                    w.Append(", ");
                d.QuoteIdentifier(ref w, pk[i].Name.AsSpan());
            }
        }

        static bool InlineKey(DbTableDef table) => table.PrimaryKey.Count == 1 && table.PrimaryKey[0].Identity;

        void Columns(ref DbSqlWriter w, DbTableDef table, DbColumnDef changed = null)
        {
            var inline = InlineKey(table);
            var first = true;
            foreach (var c0 in table.Columns)
            {
                // (a rebuild: the changed column's new definition, the others as they are)
                var c = changed != null && String.Equals(c0.Name, changed.Name, StringComparison.OrdinalIgnoreCase) ? changed : c0;
                if (!first)
                    w.Append(", ");
                first = false;
                ColumnDefinition(ref w, table, c, inline);
            }
            if (table.PrimaryKey.Count > 0 && !inline)
            {
                w.Append(", PRIMARY KEY (");
                Key(ref w, table.PrimaryKey, this);
                w.Append(')');
            }
        }

        /// <summary>
        /// CREATE TABLE IF NOT EXISTS "s"."t" ("id" INTEGER PRIMARY KEY AUTOINCREMENT, "name" VARCHAR(64) NOT NULL DEFAULT '', ...);
        /// CREATE INDEX IF NOT EXISTS "s"."t_IX_by_time" ON "t" ("Time" DESC) (index names are per schema: the table name is added as for
        /// PostgreSql); a full text index is an FTS5 table with its triggers. An identity must be the only primary key column. No comments, no
        /// partitions (DbSupport), no table options.
        /// </summary>
        public override void CreateTable(ref DbSqlWriter w, DbTableDef table, bool ifNotExists)
        {
            if (table.Partitioning != null)
                throw new DbDefinitionException(String.Concat(table.Ref.Quoted, " is partitioned: SQLite has no partitions"), null);
            w.Append(ifNotExists ? "CREATE TABLE IF NOT EXISTS " : "CREATE TABLE ");
            w.Table(table.Ref);
            w.Append(" (");
            Columns(ref w, table);
            w.Append(')');
            foreach (var ix in table.Indices)
            {
                w.StatementEnd();
                CreateIndexCore(ref w, table.Ref, table, ix, true, false);
            }
        }

        /// <summary> DELETE FROM "s"."t" (SQLite's truncate optimization) + the AUTOINCREMENT counter of an identity table (ids start at 1 again, as after TRUNCATE) </summary>
        internal override String Truncate(DbTableDef table)
        {
            var del = String.Concat("DELETE FROM ", table.Ref.Quoted);
            if (table.Identity == null)
                return del;
            var schema = table.Ref.Schema == null ? "" : Quote(table.Ref.Schema) + ".";
            return String.Concat(del, ";\nDELETE FROM ", schema, "sqlite_sequence WHERE name = ", TextLiteral(table.Ref.Name));
        }

        /// <summary> DROP TABLE [IF EXISTS] "s"."t" </summary>
        public override void DropTable(ref DbSqlWriter w, DbTableRef table, bool ifExists)
        {
            w.Append(ifExists ? "DROP TABLE IF EXISTS " : "DROP TABLE ");
            w.Table(table);
        }

        /// <summary> ALTER TABLE ... ADD COLUMN (SQLite: a NOT NULL column needs a default, no stored computed column, no key) </summary>
        public override void AddColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ADD COLUMN ");
            ColumnDefinition(ref w, table, column, false);
            // SQLite refuses a NOT NULL column without a default even on an empty table: the zero value of its type
            if (!column.Nullable && column.Computed == null && column.Default == null && column.DefaultKind == DbDefaultKind.None)
                w.Append(column.Type.Kind switch
                {
                    DbTypeKind.Json or DbTypeKind.Array => " DEFAULT 'null'",
                    DbTypeKind.String or DbTypeKind.FixedString or DbTypeKind.Text or DbTypeKind.Enum or DbTypeKind.Date => " DEFAULT ''",
                    DbTypeKind.Binary or DbTypeKind.FixedBinary or DbTypeKind.Blob or DbTypeKind.Guid => " DEFAULT X''",
                    _ => " DEFAULT 0",
                });
        }

        /// <summary>
        /// SQLite can't change a column: the table is rebuilt (SAVEPOINT swdb_rebuild; CREATE TABLE "s"."t_swdb_new" (...the definition...);
        /// INSERT INTO it SELECT the columns of the definition FROM the table; DROP TABLE; ALTER TABLE ... RENAME TO; the indexes again;
        /// RELEASE). Every column of the definition must exist in the table (missing ones are added first), dropped columns are lost
        /// </summary>
        public override void AlterColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column, DbColumnInfo actual) => Rebuild(ref w, table, column);

        /// <summary> A table rebuild, see AlterColumn </summary>
        public override void ReplacePrimaryKey(ref DbSqlWriter w, DbTableDef table) => Rebuild(ref w, table, null);

        void Rebuild(ref DbSqlWriter w, DbTableDef table, DbColumnDef changed)
        {
            var t = table.Ref;
            var tmpName = String.Concat(t.Name, "_swdb_new");
            var tmp = DbTableRefs.Child(this, t, "swdb_new");
            w.Append(RebuildStart);
            w.StatementEnd();
            w.Append("DROP TABLE IF EXISTS ");
            w.Table(tmp);
            w.StatementEnd();
            w.Append("CREATE TABLE ");
            w.Table(tmp);
            w.Append(" (");
            Columns(ref w, table, changed);
            w.Append(')');
            w.StatementEnd();
            w.Append("INSERT INTO ");
            w.Table(tmp);
            w.Append(" (");
            var names = new List<String>();
            foreach (var c in table.Columns)
                if (c.Computed == null)
                    names.Add(Quote(c.Name));
            var list = String.Join(", ", names);
            // the rowids stay (the FTS5 tables of full text indexes refer to them); an INTEGER PRIMARY KEY is the rowid already
            if (!InlineKey(table))
                list = "rowid, " + list;
            w.Append(list);
            w.Append(") SELECT ");
            w.Append(list);
            w.Append(" FROM ");
            w.Table(t);
            w.StatementEnd();
            w.Append("DROP TABLE ");
            w.Table(t);
            w.StatementEnd();
            w.Append("ALTER TABLE ");
            w.Table(tmp);
            w.Append(" RENAME TO ");
            QuoteIdentifier(ref w, t.Name.AsSpan());
            foreach (var ix in table.Indices)
            {
                w.StatementEnd();
                CreateIndexCore(ref w, t, table, ix, true, true);
            }
            foreach (var (_, sql) in JsonIndexes(table))
            {
                w.StatementEnd();
                w.Append(sql);
            }
            w.StatementEnd();
            w.Append("RELEASE SAVEPOINT swdb_rebuild");
            _ = tmpName;
        }

        /// <summary> ALTER TABLE ... DROP COLUMN "c" (fails for an indexed / key column) </summary>
        public override void DropColumn(ref DbSqlWriter w, DbTableDef table, String column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP COLUMN ");
            QuoteIdentifier(ref w, column.AsSpan());
        }

        /// <summary> ALTER TABLE "s"."a" RENAME TO "b" (the new name has no schema: a table stays in its database file) </summary>
        public override void RenameTable(ref DbSqlWriter w, DbTableRef from, DbTableRef to)
        {
            w.Append("ALTER TABLE ");
            w.Table(from);
            w.Append(" RENAME TO ");
            QuoteIdentifier(ref w, to.Name.AsSpan());
        }

        /// <summary>
        /// Index names are per TABLE in the layer, per schema in SQLite: a name that doesn't contain the table name (or starts with "table_")
        /// is stored as table_name (as PostgreSqlDialect.PhysicalIndexName; the schema reader removes the prefix again)
        /// </summary>
        internal static String PhysicalIndexName(String table, String name)
            => name.Contains(table, StringComparison.OrdinalIgnoreCase) && !(name.Length > table.Length && name.StartsWith(table, StringComparison.Ordinal) && name[table.Length] == '_')
                ? name : String.Concat(table, "_", name);

        /// <summary> "s"."name" (the schema of an index is on its name, the table of ON has none) </summary>
        void IndexName(ref DbSqlWriter w, DbTableRef table, String name)
        {
            if (table.Schema != null)
            {
                QuoteIdentifier(ref w, table.Schema.AsSpan());
                w.Append('.');
            }
            QuoteIdentifier(ref w, name.AsSpan());
        }

        void CreateIndexCore(ref DbSqlWriter w, DbTableRef t, DbTableDef table, DbIndexDef index, bool ifNotExists, bool populate)
        {
            if (index.FullText)
            {
                // an FTS5 table + triggers (SqliteDialect.FullText.cs); populate: the rows of an existing table are indexed
                FullTextDdl(ref w, t, index, populate);
                return;
            }
            w.Append(index.Unique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ");
            if (ifNotExists)
                w.Append("IF NOT EXISTS ");
            IndexName(ref w, t, PhysicalIndexName(t.Name, index.Name));
            w.Append(" ON ");
            QuoteIdentifier(ref w, t.Name.AsSpan());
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
            if (index.Where != null)
            {
                w.Append(" WHERE ");
                w.Append(index.Where);
            }
        }

        /// <summary> CREATE INDEX IF NOT EXISTS (Include is ignored: SQLite has no covering columns; Method is ignored); a full text index: its FTS5 table, filled with the rows </summary>
        public override void CreateIndex(ref DbSqlWriter w, DbTableDef table, DbIndexDef index) => CreateIndexCore(ref w, table.Ref, table, index, true, true);

        /// <summary> DROP INDEX IF EXISTS "s"."ix" (and the FTS5 table and triggers of a full text index of that name) </summary>
        public override void DropIndex(ref DbSqlWriter w, DbTableDef table, String index)
        {
            w.Append("DROP INDEX IF EXISTS ");
            IndexName(ref w, table.Ref, PhysicalIndexName(table.Ref.Name, index));
            DropFullText(ref w, table.Ref, index);
        }

        /// <summary> Nothing: SQLite tables have no options or comments </summary>
        public override void AlterTableOptions(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbOptionDiff> changes) { }

        /// <summary> No partitions on SQLite </summary>
        public override void Partition(ref DbSqlWriter w, DbTableDef table, DbPartitionPlan plan)
        {
            if (plan == null || plan.IsEmpty)
                return;
            throw new DbUsageException("SQLite has no partitions", DbUsageRule.NotSupportedByProvider);
        }

        /// <summary>
        /// Optimize: PRAGMA "s".optimize (never VACUUM: it can renumber the rowids of a table without an INTEGER PRIMARY KEY, which the FTS5
        /// tables of full text indexes refer to); Analyze: ANALYZE "s"."t"
        /// </summary>
        public override void Maintenance(ref DbSqlWriter w, DbTableRef table, DbMaintenance op)
        {
            if (op == DbMaintenance.Optimize)
            {
                w.Append("PRAGMA ");
                if (table.Schema != null)
                {
                    QuoteIdentifier(ref w, table.Schema.AsSpan());
                    w.Append('.');
                }
                w.Append("optimize");
                return;
            }
            w.Append("ANALYZE ");
            w.Table(table);
        }
    }
}
