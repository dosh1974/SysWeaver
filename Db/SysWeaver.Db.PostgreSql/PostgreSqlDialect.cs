using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// PostgreSql SQL vocabulary. Comments show the generated SQL.
    /// </summary>
    public sealed partial class PostgreSqlDialect : DbStandardDialect
    {
        public PostgreSqlDialect(DbCapabilities caps, PostgreSqlDbParams p) : base(caps ?? new DbCapabilities())
        {
            var order = p?.TextOrder ?? DbTextOrder.CodePoint;
            TextCollation = p?.TextCollation ?? (order == DbTextOrder.CodePoint ? "C" : null);
            CICollation = p?.CaseInsensitiveCollation ?? "ci";
            Tablespaces = p?.Tablespaces;
        }

        readonly String TextCollation;
        readonly String CICollation;
        readonly String[] Tablespaces;

        /// <summary> PostgreSqlDbParams.Tablespaces (ByKey with Count 0: one partition per tablespace) </summary>
        public override IReadOnlyList<String> DefaultPartitionLocations => Tablespaces == null || Tablespaces.Length == 0 ? null : Tablespaces;

        /// <summary> PARTITION BY HASH (PostgreSql 11+) </summary>
        public override bool KeyPartitioning => true;

        int MaxIdentifier => Caps.MaxIdentifierLength > 0 ? Caps.MaxIdentifierLength : 63;

        /// <summary>
        /// Exact (ordinal): quoted identifiers are case sensitive on PostgreSql
        /// </summary>
        public override StringComparer IdentifierComparer => StringComparer.Ordinal;

        /// <summary>
        /// 0 -> 0, else always 1 (one array parameter, any list size, one statement text)
        /// </summary>
        public override int InBucket(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            return count == 0 ? 0 : 1;
        }

        /// <summary> "name" (double quotes doubled). Not validated: names from config / user input go through ValidateIdentifier (over 63 bytes: DbDefinitionException, PG would silently truncate them), every bound name is validated at bind. </summary>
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

        public override void ValidateIdentifier(String name, String what) => ValidateIdentifierCore(name, what, MaxIdentifier, true);

        /// <summary> Default AsIs (names exactly as in code, always quoted: "UserGuid"). SnakeCase opt in: UserGuid -> user_guid </summary>
        public override String ApplyNaming(String codeName, DbNaming naming) => ApplyNamingCore(codeName, naming);

        /// <summary> $1, $2 ... </summary>
        public override void Parameter(ref DbSqlWriter w, int index)
        {
            w.Append('$');
            w.Append(index + 1);
        }

        static void EString(ref DbSqlWriter w, String s)
        {
            var escape = s.AsSpan().IndexOfAny('\\', '\'') >= 0;
            foreach (var c in s)
                if (c < ' ')
                {
                    escape = true;
                    break;
                }
            if (!escape)
            {
                w.Append('\'');
                w.Append(s);
                w.Append('\'');
                return;
            }
            w.Append("E'");
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\'':
                        w.Append("''");
                        break;
                    case '\\':
                        w.Append("\\\\");
                        break;
                    case '\n':
                        w.Append("\\n");
                        break;
                    case '\r':
                        w.Append("\\r");
                        break;
                    case '\t':
                        w.Append("\\t");
                        break;
                    default:
                        if (c < ' ')
                        {
                            w.Append("\\x");
                            w.Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                        }
                        else
                            w.Append(c);
                        break;
                }
            }
            w.Append('\'');
        }

        /// <summary>
        /// Literals (DbDialect.Literal rule: shape constants, DDL and debug output, never query values): '' / E'' strings, '\x..'::bytea, ISO
        /// timestamps, TRUE / FALSE, NULL
        /// </summary>
        public override void Literal<T>(ref DbSqlWriter w, T value)
        {
            switch ((Object)value)
            {
                case null:
                    w.Append("NULL");
                    return;
                case bool b:
                    w.Append(b ? "TRUE" : "FALSE");
                    return;
                case String s:
                    EString(ref w, s);
                    return;
                case char ch:
                    EString(ref w, ch.ToString());
                    return;
                case byte[] bytes:
                    w.Append("'\\x");
                    w.Append(Convert.ToHexString(bytes));
                    w.Append("'::bytea");
                    return;
                case Guid g:
                    w.Append('\'');
                    w.Append(g.ToString("D"));
                    w.Append("'::uuid");
                    return;
                case DateTime dt:
                    if (dt.Kind == DateTimeKind.Local)
                        dt = dt.ToUniversalTime();
                    w.Append('\'');
                    w.Append(dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                    w.Append(dt.Kind == DateTimeKind.Unspecified ? "'" : "+00'");
                    return;
                case DateTimeOffset dto:
                    w.Append('\'');
                    w.Append(dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                    w.Append("+00'");
                    return;
                case DateOnly d:
                    w.Append('\'');
                    w.Append(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeOnly to:
                    w.Append('\'');
                    w.Append(to.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture));
                    w.Append('\'');
                    return;
                case TimeSpan ts:
                    w.Append(ts.Ticks);
                    return;
                case Enum e:
                    w.Append(Convert.ToString(Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
                    return;
                case double d:
                    if (double.IsNaN(d))
                        w.Append("'NaN'::float8");
                    else if (double.IsInfinity(d))
                        w.Append(d > 0 ? "'Infinity'::float8" : "'-Infinity'::float8");
                    else
                        w.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case float f:
                    if (!float.IsFinite(f))
                        w.Append(float.IsNaN(f) ? "'NaN'::float4" : f > 0 ? "'Infinity'::float4" : "'-Infinity'::float4");
                    else
                        w.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case Array a:
                    {
                        w.Append("ARRAY[");
                        var i = 0;
                        foreach (var x in a)
                        {
                            if (i++ > 0)
                                w.Append(", ");
                            Literal(ref w, x);
                        }
                        w.Append(']');
                        return;
                    }
                case IFormattable n:
                    w.Append(n.ToString(null, CultureInfo.InvariantCulture));
                    return;
            }
            EString(ref w, value.ToString());
        }

        void Collate(ref DbSqlWriter w, in DbColumnType type)
        {
            var c = type.Collation ?? ((type.Text & DbTextOptions.CaseInsensitive) != 0 ? CICollation : (type.Text & DbTextOptions.Ascii) != 0 ? "C" : TextCollation);
            if (c == null)
                return;
            w.Append(" COLLATE ");
            QuoteIdentifier(ref w, c.AsSpan());
        }

        static void Sized(ref DbSqlWriter w, String name, int n)
        {
            w.Append(name);
            w.Append('(');
            w.Append(n);
            w.Append(')');
        }

        /// <summary>
        /// Bool -> boolean, Int8/UInt8 -> smallint, UInt16 -> integer, UInt32 -> bigint, UInt64 -> numeric(20,0)
        /// String(n) -> varchar(n), Text -> text, Ascii -> varchar(n) COLLATE "C" (byte order, fast comparisons) + optional CHECK (col ~ '^[\x00-\x7F]*$')
        /// CaseInsensitive -> COLLATE "ci" (nondeterministic ICU), CaseSensitive (default) -> an EXPLICIT COLLATE "C" on every text column
        /// (DbParams.TextOrder = CodePoint: the same order as MySql's binary collations; never the database default, which differs per server);
        /// the database collation only with TextOrder = Database or an explicit PostgreSqlDbParams.TextCollation (also rendered explicitly).
        /// Binary / Blob -> bytea (byte[] is always bytea, [DbLength(n)] adds a CHECK only with Enforce), Guid -> uuid,
        /// DateTime -> timestamptz(6) (UTC instants: Npgsql maps Kind Utc to timestamptz, the converter guarantees the kind),
        /// LocalDateTime -> timestamp, Date -> date (DateOnly), TimeOnly -> time, TimeSpan -> bigint ticks (same as MySql; interval can't round trip months), Json -> jsonb, Array -> T[]
        /// </summary>
        public override void ColumnType(ref DbSqlWriter w, in DbColumnType type)
        {
            switch (type.Kind)
            {
                case DbTypeKind.Bool:
                    w.Append("boolean");
                    return;
                case DbTypeKind.Int8:
                case DbTypeKind.UInt8:
                case DbTypeKind.Int16:
                    w.Append("smallint");
                    return;
                case DbTypeKind.UInt16:
                case DbTypeKind.Int32:
                    w.Append("integer");
                    return;
                case DbTypeKind.UInt32:
                case DbTypeKind.Int64:
                case DbTypeKind.TimeSpan:
                    w.Append("bigint");
                    return;
                case DbTypeKind.UInt64:
                    w.Append("numeric(20,0)");
                    return;
                case DbTypeKind.Float32:
                    w.Append("real");
                    return;
                case DbTypeKind.Float64:
                    w.Append("double precision");
                    return;
                case DbTypeKind.Decimal:
                    if (type.IsUnboundedDecimal)
                    {
                        w.Append("numeric");
                        return;
                    }
                    w.Append("numeric(");
                    w.Append(type.Precision == 0 ? 19 : type.Precision);
                    w.Append(',');
                    w.Append(type.Precision == 0 ? 4 : type.Scale);
                    w.Append(')');
                    return;
                case DbTypeKind.String:
                    if (type.Length == int.MaxValue)
                        w.Append("text");
                    else
                        Sized(ref w, "varchar", type.Length == 0 ? DbMapping.DefaultStringLength : type.Length);
                    Collate(ref w, type);
                    return;
                case DbTypeKind.FixedString:
                    Sized(ref w, "char", type.Length == 0 ? 1 : type.Length);
                    Collate(ref w, type);
                    return;
                case DbTypeKind.Text:
                case DbTypeKind.Enum:
                    w.Append("text");
                    Collate(ref w, type);
                    return;
                case DbTypeKind.Binary:
                case DbTypeKind.FixedBinary:
                case DbTypeKind.Blob:
                    w.Append("bytea");
                    return;
                case DbTypeKind.Guid:
                    w.Append("uuid");
                    return;
                case DbTypeKind.DateTime:
                case DbTypeKind.DateTimeOffset:
                    Sized(ref w, "timestamptz", type.Precision);
                    return;
                case DbTypeKind.LocalDateTime:
                    Sized(ref w, "timestamp", type.Precision);
                    return;
                case DbTypeKind.Date:
                    w.Append("date");
                    return;
                case DbTypeKind.Time:
                    Sized(ref w, "time", type.Precision);
                    return;
                case DbTypeKind.Json:
                    w.Append("jsonb");
                    return;
                case DbTypeKind.Array:
                    w.Append(type.Custom ?? "jsonb");
                    return;
                case DbTypeKind.Custom:
                    w.Append(type.Custom);
                    return;
            }
            throw new DbDefinitionException(String.Concat("The column type ", type.ToText(), " has no PostgreSql mapping"), null);
        }

        /// <summary>
        /// DateTime -> timestamptz(6), TimeSpan -> bigint (ticks), byte[] -> bytea, Guid -> uuid, UInt64 -> numeric(20,0) (see ColumnType)
        /// </summary>
        public override DbColumnType MapType(Type clrType, in DbColumnType wanted)
        {
            // a char is a varchar(1): trailing spaces of a char(1) are insignificant and removed by a cast to text (IN lists)
            if (wanted.Kind == DbTypeKind.FixedString && (Nullable.GetUnderlyingType(clrType) ?? clrType) == typeof(char))
                return wanted with { Kind = DbTypeKind.String };
            return wanted.Kind == DbTypeKind.Default ? DbMapping.OfClr(clrType) : wanted;
        }

        /// <summary>
        /// TimeSpan -> bigint ticks, UInt64 -> numeric (decimal); null = no conversion needed (Npgsql reads / writes the type natively)
        /// </summary>
        public override IDbValueConverter GetConverter(Type clrType, in DbColumnType type) => DbConverters.Builtin(clrType, type, true) ?? PostgreSqlConverters.For(clrType, type);

        /// <summary>
        /// [DbRoundtrip]: decimal -> numeric without a precision (every C# decimal, the stored size follows the value), the rest as the default
        /// (DateTime / DateTimeOffset / TimeOnly -> bigint ticks: timestamptz / time keep microseconds only; char -> integer code)
        /// </summary>
        /// <summary> pg_proc of the schema (the search_path's first schema when none is given): a function or procedure (prokind 'p') </summary>
        internal override String RoutineLookup(String schema, String name)
            => String.Concat("SELECT n.nspname, CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, obj_description(p.oid, 'pg_proc') FROM pg_proc p",
                " JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = ", schema == null ? "current_schema()" : TextLiteral(schema), " AND p.proname = ", TextLiteral(name));

        /// <summary> COMMENT ON FUNCTION / PROCEDURE "s"."name" IS 'marker' (no argument list: the routine name must not be overloaded) </summary>
        internal override String RoutineMark(String schema, String name, String kind, String marker)
            => String.Concat("COMMENT ON ", kind, " ", Quote(schema), ".", Quote(name), " IS ", TextLiteral(marker));

        public override DbColumnType RoundtripType(Type clrType, in DbColumnType wanted)
            => (Nullable.GetUnderlyingType(clrType) ?? clrType) == typeof(decimal) ? new DbColumnType(DbTypeKind.Decimal, Custom: DbColumnType.Unbounded) : base.RoundtripType(clrType, wanted);

        /// <summary> LIMIT $n OFFSET $m (parameters: no extra statement variants) </summary>
        public override void Limit(ref DbSqlWriter w, int? limitParameter, int? skipParameter)
        {
            if (limitParameter != null)
            {
                w.Append("LIMIT ");
                Parameter(ref w, limitParameter.Value);
            }
            if (skipParameter != null)
            {
                if (limitParameter != null)
                    w.Append(' ');
                w.Append("OFFSET ");
                Parameter(ref w, skipParameter.Value);
            }
        }

        /// <summary> col = ANY($1) / col &lt;&gt; ALL($1) with an array parameter: one statement text for any list size </summary>
        public override void InList(ref DbSqlWriter w, int firstParameter, int count, bool not)
        {
            w.Append(not ? "<> ALL(" : "= ANY(");
            Parameter(ref w, firstParameter);
            w.Append(')');
        }

        internal override void RawInList(ref DbSqlWriter w, int bucket, DbListMode mode, in DbColumnType elementType, char marker)
        {
            if (bucket == 0)
            {
                w.Append("(SELECT unnest('{}'::");
                w.Append(ArrayType(this, elementType));
                w.Append(") WHERE FALSE)");
                return;
            }
            base.RawInList(ref w, bucket, DbListMode.Array, elementType, marker);
        }

        internal override void QueryHints(ref DbSqlWriter w, IReadOnlyList<DbHint> hints, bool before)
        {
            if (!before)
                return;
            foreach (var h in hints)
            {
                if (h.Placement != DbHintPlacement.Query)
                    continue;
                w.Append(h.Text);
                w.Append("; ");
            }
        }

        static String ArrayType(DbDialect d, in DbColumnType t)
        {
            var w = new DbSqlWriter(d, 32);
            try
            {
                var k = t.Kind;
                if (k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text || k == DbTypeKind.Enum)
                    w.Append("text");
                else if (k == DbTypeKind.DateTime || k == DbTypeKind.DateTimeOffset)
                    w.Append("timestamptz");
                else if (k == DbTypeKind.LocalDateTime)
                    w.Append("timestamp");
                else
                    d.ColumnType(ref w, t);
                w.Append("[]");
                return w.ToText();
            }
            finally
            {
                w.Dispose();
            }
        }

        /// <summary>
        /// Multi row inserts: ALWAYS INSERT INTO "s"."t" ("a", "b") SELECT * FROM unnest($1::bigint[], $2::text[]) (one array parameter per
        /// column, ONE statement shape at any row count)
        /// </summary>
        internal override void ListRows(ref DbSqlWriter w, DbWriteModel write)
        {
            // generated identities are RETURNED: the rows are inserted in input order (WITH ORDINALITY ... ORDER BY), so the sequence hands
            // out ascending ids in input order and the core sorts the returned ids (RETURNING itself has no defined order)
            var ordered = !write.Returning.IsEmpty;
            var n = 0;
            foreach (var c in write.Table.Columns)
                if (write.Columns.Contains(c.Member.Index))
                    ++n;
            if (ordered)
            {
                w.Append("SELECT ");
                for (var i = 0; i < n; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    w.Append("u.c");
                    w.Append(i);
                }
                w.Append(" FROM unnest(");
            }
            else
                w.Append("SELECT * FROM unnest(");
            var p = 0;
            foreach (var c in write.Table.Columns)
            {
                if (!write.Columns.Contains(c.Member.Index))
                    continue;
                if (p > 0)
                    w.Append(", ");
                Parameter(ref w, p++);
                w.Append("::");
                w.Append(ArrayType(this, c.Type));
            }
            w.Append(')');
            if (!ordered)
                return;
            w.Append(" WITH ORDINALITY AS u(");
            for (var i = 0; i < n; ++i)
            {
                w.Append('c');
                w.Append(i);
                w.Append(", ");
            }
            w.Append("o) ORDER BY u.o");
        }

        // Writes are rendered whole by WriteWrite (DbStandardDialect) from DbWriteModel:
        //   Insert:       INSERT INTO "s"."t" ("a", "b") VALUES ($1, $2) [RETURNING "id", "key"]   (one row)
        //   Multi row:    ALWAYS INSERT INTO "s"."t" ("a", "b") SELECT * FROM unnest($1::bigint[], $2::text[]) [RETURNING ...] (one parameter per
        //                 column, ONE statement shape at any row count, never VALUES (...), (...); returned rows matched to the input by key)
        //   InsertIgnore: ... ON CONFLICT DO NOTHING (affected rows = rows inserted)
        //   Explicit ids: SELECT setval(pg_get_serial_sequence(...), GREATEST(max, nextval - 1)) after the insert: the sequence only moves FORWARD

        /// <summary>
        /// ... ON CONFLICT ("pk1","pk2") DO UPDATE SET "count" = COALESCE("t"."count", 0) + COALESCE(EXCLUDED."count", 0),
        /// "best" = GREATEST("t"."best", EXCLUDED."best") (Max; LEAST for Min: PostgreSql's GREATEST / LEAST ignore NULL, so no COALESCE guard is
        /// needed and the result equals MySql's guarded form; a not set incoming value is NULLIF(EXCLUDED."c", default)), "last" = CASE ... END
        /// (compare based ops, the DbMergeOp NULL rule). The existing row is referenced by the table name ("t"."c").
        /// PostgreSql evaluates all SET expressions against the OLD row (no left to right dependency issue).
        /// Rows with the same key in one statement are not allowed ("cannot affect row a second time"): the core pre merges duplicates.
        /// This form targets the primary key; the core renders the named conflict target (IDbUpsert.OnConflict) through the same tail.
        /// </summary>
        public override void UpsertTail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges) => Tail(ref w, table, merges, default);

        internal override void UpsertTail(ref DbSqlWriter w, DbWriteModel write) => Tail(ref w, write.Table, write.Merges, write.ConflictTarget);

        void Tail(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges, DbColumnSet target)
        {
            var prev = CurrentOld;
            CurrentOld = OldPrefix(table);
            try
            {
                TailCore(ref w, table, merges, target);
            }
            finally
            {
                CurrentOld = prev;
            }
        }

        void TailCore(ref DbSqlWriter w, DbTableDef table, IReadOnlyList<DbMergeColumn> merges, DbColumnSet target)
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

        String OldPrefix(DbTableDef t) => String.Concat(Quote(t.Ref.Name), ".");

        public override void MergeExpression(ref DbSqlWriter w, in DbMergeColumn merge)
        {
            var t = merge.Column.Member != null ? FindTable(merge) : null;
            MergeExpressionCore(ref w, merge, t, "EXCLUDED.", false, false);
        }

        // The table of a merge column: the column definitions don't link back to their table, the upsert tail passes the table name prefix
        [ThreadStatic]
        static String CurrentOld;

        String FindTable(in DbMergeColumn merge) => CurrentOld;


        /// <summary> See DbMergeOp: Add / Sub -> COALESCE(SUM(c), 0)::type, Min / Max -> MIN / MAX(NULLIF(c, default)) (uuid / bool: no min() on PG, Min / Max merges on them are rejected at bind with DbDefinitionException), Set / Keep -> ANY_VALUE (PG16+) else (array_agg(c))[1] </summary>
        public override void MergeAggregate(ref DbSqlWriter w, in DbMergeColumn merge)
        {
            if (!Caps.AnyValue && (merge.Op == DbMergeOp.Set || merge.Op == DbMergeOp.Keep || merge.Op >= DbMergeOp.AddSameResetMax))
            {
                w.Append("(array_agg(");
                QuoteIdentifier(ref w, merge.Column.Name.AsSpan());
                w.Append("))[1]");
                return;
            }
            MergeAggregateCore(ref w, merge, "ANY_VALUE");
        }

        public override DbIdentityStrategy IdentityStrategy => DbIdentityStrategy.Returning;

        /// <summary>
        /// ON CONFLICT DO UPDATE affects 1 row either way: xmax is 0 only for a row version created by an INSERT (the documented idiom)
        /// </summary>
        internal override String UpsertInsertedFlag => "(xmax = 0)";

        /// <summary>
        /// Npgsql's typed getters (GetInt32 ... GetString, GetFieldValue&lt;T&gt;) throw InvalidCastException on NULL: NOT NULL columns skip IsDBNull
        /// </summary>
        internal override bool NullReadThrows(System.Data.Common.DbDataReader r) => r is Npgsql.NpgsqlDataReader;

        /// <summary>
        /// Text columns read from the value's UTF-8 bytes through a <see cref="DbTextCache"/> (see <see cref="PostgreSqlText"/>)
        /// </summary>
        internal override System.Reflection.MethodInfo TextRead => PostgreSqlText.ReadMethod;

        internal override System.Reflection.MethodInfo Utf8Read => PostgreSqlText.Utf8Method;

        /// <summary>
        /// to_tsquery text: every word a quoted lexeme with a prefix match, AND-ed ('w1':* &amp; 'w2':*); quotes and backslashes are escaped,
        /// so a word is never tsquery syntax
        /// </summary>
        internal override String PrefixSearchQuery(IReadOnlyList<String> words)
        {
            var parts = new String[words.Count];
            for (var i = 0; i < parts.Length; ++i)
                parts[i] = String.Concat("'", words[i].Replace("\\", "\\\\").Replace("'", "''"), "':*");
            return String.Join(" & ", parts);
        }

        /// <summary>
        /// NpgsqlBatch reports RecordsAffected per batch command and skips the commands after a failure (one Sync per batch): bulk chunks are
        /// pipelined in one round trip
        /// </summary>
        internal override bool BatchAffected => true;

        /// <summary> FOR UPDATE [SKIP LOCKED | NOWAIT] / FOR SHARE </summary>
        public override void Lock(ref DbSqlWriter w, DbLockMode mode)
        {
            switch (mode)
            {
                case DbLockMode.ForUpdate:
                    w.Append("FOR UPDATE");
                    return;
                case DbLockMode.ForUpdateSkipLocked:
                    w.Append("FOR UPDATE SKIP LOCKED");
                    return;
                case DbLockMode.ForUpdateNoWait:
                    w.Append("FOR UPDATE NOWAIT");
                    return;
                case DbLockMode.ForShare:
                    w.Append("FOR SHARE");
                    return;
            }
        }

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

        static void Extract(ref DbSqlWriter w, String part, in DbExprArg arg, DbExprWriter writeArg)
        {
            w.Append("EXTRACT(");
            w.Append(part);
            w.Append(" FROM ");
            writeArg(ref w, arg);
            w.Append(')');
        }

        static readonly Func<String, String> ToTsQueryText = TsQuery;

        internal override Func<String, String> FullTextRewrite(DbIndexDef index) => ToTsQueryText;

        /// <summary>
        /// The portable grammar as a to_tsquery text: quick "brown fox" -dog jum* -> 'quick' &amp; 'brown fox' &amp; !'dog' &amp; 'jum':* (a quoted text of
        /// several words is a phrase). Quotes and backslashes are escaped: a word is never tsquery syntax. '' matches nothing.
        /// </summary>
        internal static String TsQuery(String query)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var t in DbFullTextQuery.Parse(query))
            {
                if (sb.Length > 0)
                    sb.Append(" & ");
                if (t.Exclude)
                    sb.Append('!');
                sb.Append('\'').Append(t.Text.Replace("\\", "\\\\").Replace("'", "''")).Append('\'');
                if (t.Prefix)
                    sb.Append(":*");
            }
            return sb.ToString();
        }

        /// <summary>
        /// The text search config of the searched index (its expression must be the same to be used)
        /// </summary>
        static String TsConfig(ReadOnlySpan<DbExprArg> args)
        {
            DbTableDef table = null;
            var names = new String[args.Length - 1];
            for (var i = 0; i < names.Length; ++i)
            {
                if (args[i + 1].Node is not DbColumnNode c || c.Table == null)
                    return "simple";
                table = c.Table;
                names[i] = c.Column.Name;
            }
            return (table == null ? null : DbFullTextQuery.FindIndex(table, names)?.Config) ?? "simple";
        }

        void TsQueryCall(ref DbSqlWriter w, String config, in DbExprArg query, DbExprWriter writeArg)
        {
            w.Append("to_tsquery(");
            EString(ref w, config);
            w.Append(", ");
            writeArg(ref w, query);
            w.Append(')');
        }

        void TsVector(ref DbSqlWriter w, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            w.Append("to_tsvector(");
            EString(ref w, TsConfig(args));
            w.Append(", ");
            for (var i = 1; i < args.Length; ++i)
            {
                if (i > 1)
                    w.Append(" || ' ' || ");
                w.Append("coalesce(");
                writeArg(ref w, args[i]);
                w.Append(", '')");
            }
            w.Append(')');
        }

        /// <summary>
        /// Sql.Match -> to_tsvector('cfg', coalesce(a,'') || ' ' || coalesce(b,'')) @@ to_tsquery('cfg', $1)
        /// Year -> EXTRACT(YEAR FROM x), Now -> now() (timestamptz, the session TimeZone is pinned to UTC: dates, EXTRACT and partition bounds don't shift)
        /// </summary>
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
                    w.Append("AVG(");
                    writeArg(ref w, args[0]);
                    w.Append("::float8)");
                    return true;
                case DbSqlFunction.AnyValue:
                    if (Caps.AnyValue)
                        Call(ref w, "ANY_VALUE", args, writeArg);
                    else
                    {
                        w.Append("(array_agg(");
                        writeArg(ref w, args[0]);
                        w.Append("))[1]");
                    }
                    return true;
                case DbSqlFunction.Between:
                    writeArg(ref w, args[0]);
                    w.Append(" BETWEEN ");
                    writeArg(ref w, args[1]);
                    w.Append(" AND ");
                    writeArg(ref w, args[2]);
                    return true;
                case DbSqlFunction.Match:
                    TsVector(ref w, args, writeArg);
                    w.Append(" @@ ");
                    TsQueryCall(ref w, TsConfig(args), args[0], writeArg);
                    return true;
                case DbSqlFunction.MatchPrefixes:
                    TsVector(ref w, args, writeArg);
                    w.Append(" @@ ");
                    TsQueryCall(ref w, TsConfig(args), args[0], writeArg);
                    return true;
                case DbSqlFunction.MatchRank:
                    w.Append("ts_rank(");
                    TsVector(ref w, args, writeArg);
                    w.Append(", ");
                    TsQueryCall(ref w, TsConfig(args), args[0], writeArg);
                    w.Append(')');
                    return true;
                case DbSqlFunction.Now:
                    w.Append("now()");
                    return true;
                case DbSqlFunction.Coalesce:
                    Call(ref w, "COALESCE", args, writeArg);
                    return true;
                case DbSqlFunction.Greatest:
                    Call(ref w, "GREATEST", args, writeArg);
                    return true;
                case DbSqlFunction.Least:
                    Call(ref w, "LEAST", args, writeArg);
                    return true;
                case DbSqlFunction.Year:
                    Extract(ref w, "YEAR", args[0], writeArg);
                    return true;
                case DbSqlFunction.Quarter:
                    Extract(ref w, "QUARTER", args[0], writeArg);
                    return true;
                case DbSqlFunction.Month:
                    Extract(ref w, "MONTH", args[0], writeArg);
                    return true;
                case DbSqlFunction.Day:
                    Extract(ref w, "DAY", args[0], writeArg);
                    return true;
                case DbSqlFunction.Hour:
                    Extract(ref w, "HOUR", args[0], writeArg);
                    return true;
                case DbSqlFunction.Minute:
                    Extract(ref w, "MINUTE", args[0], writeArg);
                    return true;
                case DbSqlFunction.Second:
                    // whole seconds like DateTime.Second (EXTRACT(SECOND) has the fraction: 56.123456), as Sql.DatePart(Second)
                    w.Append("floor(");
                    Extract(ref w, "SECOND", args[0], writeArg);
                    w.Append(")::int");
                    return true;
                case DbSqlFunction.Date:
                    w.Append("CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS date)");
                    return true;
                case DbSqlFunction.Length:
                    Call(ref w, "char_length", args, writeArg);
                    return true;
                case DbSqlFunction.Lower:
                case DbSqlFunction.Upper:
                    // Unicode simple case mapping (pg_c_utf8, 17+; "und-x-icu" before: full mapping, a listed deviation), the collation
                    // around the argument only (index use)
                    w.Append(function == DbSqlFunction.Lower ? "lower(" : "upper(");
                    Primary(ref w, args[0]);
                    w.Append(Caps.SimpleCaseMapping ? " COLLATE pg_c_utf8)" : " COLLATE \"und-x-icu\")");
                    return true;
                case DbSqlFunction.Trim:
                    Call(ref w, "TRIM", args, writeArg);
                    return true;
                case DbSqlFunction.Substring:
                    Call(ref w, "SUBSTRING", args, writeArg);
                    return true;
                case DbSqlFunction.New:
                    if (args[0].Node is DbColumnNode c)
                    {
                        w.Append("EXCLUDED.");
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

        /// <summary> # (PostgreSql's ^ is the power operator) </summary>
        internal override String BinaryOperator(DbBinaryOp op) => op == DbBinaryOp.BitXor ? " # " : base.BinaryOperator(op);

        /// <summary> 0.25::float8 (a plain 0.25 is numeric) </summary>
        internal override void DoubleLiteral(ref DbSqlWriter w, double d)
        {
            if (!double.IsFinite(d))
                throw new DbValidationException("NaN / Infinity can't be written as a literal", DbValidationRule.NotANumber, null, d.ToString(CultureInfo.InvariantCulture));
            w.Append(d.ToString("R", CultureInfo.InvariantCulture));
            w.Append("::float8");
        }

        /// <summary> Lower case names </summary>
        internal override String FunctionName(DbSqlFunction f) => f switch
        {
            DbSqlFunction.Length => "char_length",
            DbSqlFunction.Abs => "abs",
            DbSqlFunction.Floor => "floor",
            DbSqlFunction.Ceiling => "ceil",
            DbSqlFunction.Ln => "ln",
            DbSqlFunction.Log10 => "log",
            DbSqlFunction.Sqrt => "sqrt",
            DbSqlFunction.Exp => "exp",
            DbSqlFunction.Sin => "sin",
            DbSqlFunction.Cos => "cos",
            DbSqlFunction.Asin => "asin",
            DbSqlFunction.Atan2 => "atan2",
            DbSqlFunction.Radians => "radians",
            DbSqlFunction.Repeat => "repeat",
            DbSqlFunction.Replace => "replace",
            DbSqlFunction.Left => "left",
            DbSqlFunction.Right => "right",
            DbSqlFunction.PadLeft => "lpad",
            DbSqlFunction.PadRight => "rpad",
            DbSqlFunction.RoundDecimal => "round",
            DbSqlFunction.SubstringClamped => "substr",
            DbSqlFunction.Truncate => "trunc",
            DbSqlFunction.Sign => null,
            _ => base.FunctionName(f),
        };

        /// <summary> A column gets COLLATE "C" (nondeterministic collations raise errors in searches; "C" compares like pg_c_utf8), values as is </summary>
        internal override void OrdinalArg(ref DbSqlWriter w, in DbExprArg a, DbExprWriter writeArg)
        {
            var n = a.Node;
            if (n is DbFunctionNode f && f.Function == DbSqlFunction.Ordinal && f.TemplateText == null)
                n = f.Args[0];
            if (n is DbColumnNode)
            {
                writeArg(ref w, new DbExprArg(n));
                w.Append(" COLLATE \"C\"");
                return;
            }
            writeArg(ref w, new DbExprArg(n));
        }

        static void AtUtc(ref DbSqlWriter w, DbDialect d, in DbExprArg a)
        {
            w.Append('(');
            d.Primary(ref w, a);
            w.Append(" AT TIME ZONE 'UTC')");
        }

        /// <summary>
        /// The PostgreSql spelling of the Sql.* library primitives (_docs/10_Functions.md): searches with strpos / replace /
        /// split_part / starts_with, # for xor, UTC pinned date math (date_trunc(.., 'UTC'), AT TIME ZONE 'UTC')
        /// </summary>
        bool LibraryFunction(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.GreatestNullable:
                    Call(ref w, "GREATEST", args, writeArg);
                    return true;
                case DbSqlFunction.LeastNullable:
                    Call(ref w, "LEAST", args, writeArg);
                    return true;
                case DbSqlFunction.TrimSpaces:
                    w.Append("btrim(");
                    writeArg(ref w, args[0]);
                    w.Append(", ' ')");
                    return true;
                case DbSqlFunction.Position:
                    w.Append("(strpos(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") - 1)");
                    return true;
                case DbSqlFunction.Contains:
                    w.Append("strpos(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(") > 0");
                    return true;
                case DbSqlFunction.StartsWith:
                    w.Append("starts_with(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.SplitPart:
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[2]);
                    w.Append(" < 0 THEN '' ELSE split_part(");
                    writeArg(ref w, args[0]);
                    w.Append(", ");
                    writeArg(ref w, args[1]);
                    w.Append(", ");
                    Primary(ref w, args[2]);
                    w.Append(" + 1) END");
                    return true;
                case DbSqlFunction.FormatFixed:
                    w.Append("round(CAST(CAST(");
                    writeArg(ref w, args[0]);
                    w.Append(" AS text) AS numeric), ");
                    w.Append((int)((DbLiteralNode)args[1].Node).Value);
                    w.Append(")::text");
                    return true;
                case DbSqlFunction.TryParseInt:
                case DbSqlFunction.TryParseLong:
                    w.Append("CASE WHEN ");
                    Primary(ref w, args[0]);
                    w.Append(function == DbSqlFunction.TryParseInt ? " ~ '^-?[0-9]{1,9}$' THEN " : " ~ '^-?[0-9]{1,18}$' THEN ");
                    Primary(ref w, args[0]);
                    w.Append(function == DbSqlFunction.TryParseInt ? "::int4 END" : "::int8 END");
                    return true;
                case DbSqlFunction.Sha256Hex:
                    w.Append("encode(sha256(convert_to(");
                    writeArg(ref w, args[0]);
                    w.Append(", 'UTF8')), 'hex')");
                    return true;
                case DbSqlFunction.Sign:
                    w.Append("sign(");
                    writeArg(ref w, args[0]);
                    w.Append(")::int");
                    return true;
                case DbSqlFunction.BitXor:
                    w.Append('(');
                    Primary(ref w, args[0]);
                    w.Append(" # ");
                    Primary(ref w, args[1]);
                    w.Append(')');
                    return true;
                case DbSqlFunction.TruncateTime:
                    {
                        var unit = (DbTimeUnit)((DbLiteralNode)args[1].Node).Value;
                        w.Append(unit switch
                        {
                            DbTimeUnit.Minute => "date_trunc('minute', ",
                            DbTimeUnit.Hour => "date_trunc('hour', ",
                            DbTimeUnit.Day => "date_trunc('day', ",
                            DbTimeUnit.IsoWeek => "date_trunc('week', ",
                            DbTimeUnit.Month => "date_trunc('month', ",
                            _ => "date_trunc('year', ",
                        });
                        writeArg(ref w, args[0]);
                        w.Append(", 'UTC')");
                        return true;
                    }
                case DbSqlFunction.AddSeconds:
                case DbSqlFunction.AddHours:
                    w.Append('(');
                    Primary(ref w, args[0]);
                    w.Append(" + ");
                    Primary(ref w, args[1]);
                    w.Append(function == DbSqlFunction.AddSeconds ? " * interval '1 second')" : " * interval '1 hour')");
                    return true;
                case DbSqlFunction.AddDays:
                case DbSqlFunction.AddMonths:
                    // calendar steps in UTC (a timestamptz + interval '1 day' follows the session time zone)
                    w.Append("((");
                    AtUtc(ref w, this, args[0]);
                    w.Append(" + ");
                    Primary(ref w, args[1]);
                    w.Append(function == DbSqlFunction.AddDays ? " * interval '1 day') AT TIME ZONE 'UTC')" : " * interval '1 month') AT TIME ZONE 'UTC')");
                    return true;
                case DbSqlFunction.DiffSeconds:
                    w.Append("floor(extract(epoch FROM ");
                    Primary(ref w, args[1]);
                    w.Append(" - ");
                    Primary(ref w, args[0]);
                    w.Append("))::int8");
                    return true;
                case DbSqlFunction.UnixSeconds:
                    w.Append("floor(extract(epoch FROM ");
                    writeArg(ref w, args[0]);
                    w.Append("))::int8");
                    return true;
                case DbSqlFunction.DatePart:
                    {
                        var part = (DbDatePart)((DbLiteralNode)args[1].Node).Value;
                        if (part == DbDatePart.Second)
                        {
                            w.Append("floor(extract(second FROM ");
                            AtUtc(ref w, this, args[0]);
                            w.Append("))::int");
                            return true;
                        }
                        w.Append(part switch
                        {
                            DbDatePart.Year => "extract(year FROM ",
                            DbDatePart.Month => "extract(month FROM ",
                            DbDatePart.Day => "extract(day FROM ",
                            DbDatePart.Hour => "extract(hour FROM ",
                            DbDatePart.Minute => "extract(minute FROM ",
                            DbDatePart.IsoDayOfWeek => "extract(isodow FROM ",
                            _ => "extract(doy FROM ",
                        });
                        AtUtc(ref w, this, args[0]);
                        w.Append(")::int");
                        return true;
                    }
                case DbSqlFunction.ToDateOnly:
                    AtUtc(ref w, this, args[0]);
                    w.Append("::date");
                    return true;
                case DbSqlFunction.StoredValue:
                    {
                        // a [DbRoundtrip] column where SQL needs its value
                        var c = (DbColumnNode)args[0].Node;
                        if (c.Column.Stored == DbStoredForm.CharCode)
                        {
                            // (chr refuses 0 and surrogate codes: such a char has no text value on PostgreSql)
                            w.Append("chr(");
                            writeArg(ref w, args[0]);
                            w.Append(')');
                            return true;
                        }
                        if ((Nullable.GetUnderlyingType(c.Column.Member.Type) ?? c.Column.Member.Type) == typeof(TimeOnly))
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
                case DbSqlFunction.TimeToTicks:
                    // EXTRACT(EPOCH ...) is numeric (exact microseconds)
                    w.Append("((EXTRACT(EPOCH FROM ");
                    writeArg(ref w, args[0]);
                    w.Append(function == DbSqlFunction.TimeToTicks ? ") * 10000000)::bigint)" : ") * 10000000)::bigint + 621355968000000000)");
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Ticks (100 ns since 0001-01-01 UTC) as a timestamptz: whole days as an interval of days, the rest as microseconds (both exact; an
        /// interval times a bigint of microseconds would go through a double)
        /// </summary>
        void TicksToDateTime(ref DbSqlWriter w, in DbExprArg ticks)
        {
            w.Append("((TIMESTAMP '0001-01-01 00:00:00' + make_interval(days => (");
            Primary(ref w, ticks);
            w.Append(" / 864000000000)::int) + (");
            Primary(ref w, ticks);
            w.Append(" % 864000000000 / 10) * INTERVAL '1 microsecond') AT TIME ZONE 'UTC')");
        }

        /// <summary>
        /// Ticks since midnight as a time (microseconds, floored)
        /// </summary>
        void TicksToTime(ref DbSqlWriter w, in DbExprArg ticks)
        {
            w.Append("(TIME '00:00:00' + (");
            Primary(ref w, ticks);
            w.Append(" / 10) * INTERVAL '1 microsecond')");
        }

        /// <summary> a / b: integer operands truncate natively, decimals divide as numeric (a::numeric / b), doubles as is </summary>
        public override void Divide(ref DbSqlWriter w, in DbExprArg a, in DbExprArg b, bool integer, DbExprWriter writeArg)
        {
            WriteOperand(ref w, a.Node, 9);
            if (!integer && a.Node.Type.Kind == DbTypeKind.Decimal)
                w.Append("::numeric");
            w.Append(" / ");
            WriteOperand(ref w, b.Node, 9);
        }

        /// <summary> "c" / "c" DESC: no NULLS clause for a plain order (NULLS FIRST / LAST only when keyset paging needs it) </summary>
        public override void OrderTerm(ref DbSqlWriter w, in DbExprArg term, bool descending, DbExprWriter writeArg)
        {
            writeArg(ref w, term);
            if (descending)
                w.Append(" DESC");
        }

        /// <summary> x::type (the column type without collation) </summary>
        public override void CastTo(ref DbSqlWriter w, in DbExprArg value, in DbColumnType type, DbExprWriter writeArg)
        {
            WriteOperand(ref w, value.Node, 10);
            w.Append("::");
            var k = type.Kind;
            if (k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text || k == DbTypeKind.Enum)
                w.Append("text");
            else
                ColumnType(ref w, type);
        }

        /// <summary> COALESCE(a, '') || ' ' || COALESCE(b, '') </summary>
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

        /// <summary> LIKE (never ILIKE), ~ / ~* (POSIX regex, case sensitivity explicit), full text @@, BETWEEN </summary>
        public override bool Predicate(ref DbSqlWriter w, DbSqlFunction function, ReadOnlySpan<DbExprArg> args, DbExprWriter writeArg)
        {
            switch (function)
            {
                case DbSqlFunction.Like:
                    writeArg(ref w, args[0]);
                    w.Append(" LIKE ");
                    writeArg(ref w, args[1]);
                    return true;
                case DbSqlFunction.Regex:
                    WriteOperand(ref w, args[0].Node, 5);
                    w.Append(args.Length > 2 && args[2].Node is DbLiteralNode { Value: true } ? " ~* " : " ~ ");
                    WriteOperand(ref w, args[1].Node, 5);
                    return true;
                case DbSqlFunction.Match:
                case DbSqlFunction.MatchPrefixes:
                case DbSqlFunction.Between:
                    return Function(ref w, function, args, writeArg);
            }
            return LibraryFunction(ref w, function, args, writeArg) || base.Function(ref w, function, args, writeArg);
        }

        /// <summary> Nothing: the session settings are startup options of the connection string (search_path, TimeZone, lock_timeout) </summary>
        public override void SessionPrologue(ref DbSqlWriter w, DbParams p) { }

        /// <summary> BEGIN ISOLATION LEVEL READ COMMITTED (Default, Locked) / REPEATABLE READ (Snapshot) / SERIALIZABLE </summary>
        public override void BeginTransaction(ref DbSqlWriter w, DbTxMode mode)
        {
            w.Append("BEGIN ISOLATION LEVEL ");
            w.Append(mode switch
            {
                DbTxMode.Snapshot => "REPEATABLE READ",
                DbTxMode.Serializable => "SERIALIZABLE",
                _ => "READ COMMITTED",
            });
        }

        /// <summary> SET name = value (DbDialect.SessionValue: DEFAULT for null, a number as is, else a string literal) </summary>
        public override void SetSession(ref DbSqlWriter w, String name, String value)
        {
            ValidateIdentifier(name, "session setting");
            w.Append("SET ");
            w.Append(name);
            w.Append(" = ");
            SessionValue(ref w, value);
        }

        /// <summary> SET lock_timeout = 'ns' (DbSession.LockWaitSeconds / DbRunOptions.LockWaitSeconds; 0 = wait forever, as PostgreSql defines it) </summary>
        internal override void LockWaitSetting(ref DbSqlWriter w, int seconds)
        {
            w.Append("SET lock_timeout = '");
            w.Append(Math.Max(0, seconds));
            w.Append("s'");
        }

        /// <summary> EXPLAIN (FORMAT JSON) (one row, one JSON text: an array with one "Plan" object) </summary>
        internal override bool ExplainJson(ref DbSqlWriter w)
        {
            w.Append("EXPLAIN (FORMAT JSON) ");
            return true;
        }

        /// <summary>
        /// SELECT set_config('statement_timeout', 'ms', true): SET LOCAL statement_timeout = ms as a function call (transaction scoped, reverted by
        /// COMMIT / ROLLBACK / ROLLBACK TO SAVEPOINT)
        /// </summary>
        internal override bool LocalTimeLimit(ref DbSqlWriter w, int milliseconds)
        {
            if (milliseconds <= 0)
                return false;
            w.Append("SELECT set_config('statement_timeout', '");
            w.Append(milliseconds);
            w.Append("', true)");
            return true;
        }

        /// <summary>
        /// Before: nothing. After: SELECT setval(pg_get_serial_sequence('"s"."t"', 'id'), GREATEST(COALESCE(MAX("id"), 0), nextval(...) - 1), true)
        /// FROM "s"."t": the sequence only moves forward past explicitly written ids
        /// </summary>
        public override void ExplicitIdentity(ref DbSqlWriter w, DbTableDef table, bool before)
        {
            if (before || table.Identity == null)
                return;
            var id = table.Identity.Name;
            var seq = new DbSqlWriter(this, 128);
            String fn;
            try
            {
                seq.Append("pg_get_serial_sequence(");
                EString(ref seq, table.Ref.Quoted);
                seq.Append(", ");
                EString(ref seq, id);
                seq.Append(')');
                fn = seq.ToText();
            }
            finally
            {
                seq.Dispose();
            }
            w.Append("SELECT setval(");
            w.Append(fn);
            w.Append(", GREATEST(COALESCE(MAX(");
            QuoteIdentifier(ref w, id.AsSpan());
            w.Append("), 0), nextval(");
            w.Append(fn);
            w.Append(") - 1), true) FROM ");
            w.Table(table.Ref);
        }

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

        /// <summary> COLLATE "C" text sorts by code point (ordinal), uuid by its bytes in big endian order (Guid.CompareTo differs), the rest naturally </summary>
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

        DbTableRef Child(DbTableRef table, String partition) => DbTableRefs.Child(this, table, partition);

        /// <summary> Child table name instead of the parent: "s"."Products_p202611" (&lt;table&gt;_&lt;partition name&gt;, single partition), UNION ALL for several (rare) </summary>
        public override void PartitionSelection(ref DbSqlWriter w, DbTableRef table, DbTableDef def, ReadOnlySpan<String> partitions)
        {
            if (partitions.Length == 1)
            {
                w.Table(Child(table, partitions[0]));
                return;
            }
            w.Append('(');
            for (var i = 0; i < partitions.Length; ++i)
            {
                if (i > 0)
                    w.Append(" UNION ALL ");
                w.Append("SELECT * FROM ");
                w.Table(Child(table, partitions[i]));
            }
            w.Append(") AS ");
            QuoteIdentifier(ref w, table.Name.AsSpan());
        }

        /// <summary> CREATE SCHEMA [IF NOT EXISTS] "s" (the database itself must be ENCODING 'UTF8': checked at init, an error otherwise) </summary>
        public override void CreateSchema(ref DbSqlWriter w, String schema, bool ifNotExists)
        {
            w.Append(ifNotExists ? "CREATE SCHEMA IF NOT EXISTS " : "CREATE SCHEMA ");
            QuoteIdentifier(ref w, schema.AsSpan());
        }

        void ColumnDefinition(ref DbSqlWriter w, DbColumnDef c)
        {
            QuoteIdentifier(ref w, c.Name.AsSpan());
            w.Append(' ');
            ColumnType(ref w, c.Type);
            if (c.Identity)
                w.Append(" GENERATED BY DEFAULT AS IDENTITY");
            else if (c.Computed != null)
            {
                w.Append(" GENERATED ALWAYS AS (");
                w.Append(c.Computed);
                w.Append(c.ComputedStored ? ") STORED" : ") VIRTUAL");
            }
            w.Append(c.Nullable ? " NULL" : " NOT NULL");
            if (c.Computed == null && !c.Identity)
            {
                if (c.Default != null)
                {
                    w.Append(" DEFAULT ");
                    w.Append(c.Default);
                }
                else
                    switch (c.DefaultKind)
                    {
                        case DbDefaultKind.Now:
                            w.Append(" DEFAULT now()");
                            break;
                        case DbDefaultKind.NewGuid:
                            w.Append(" DEFAULT gen_random_uuid()");
                            break;
                        case DbDefaultKind.Empty:
                            w.Append(" DEFAULT ");
                            Literal(ref w, c.ClrDefault ?? (c.Member.UnderlyingType == typeof(String) ? "" : null));
                            break;
                    }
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

        void Bound(ref DbSqlWriter w, Object v)
        {
            if (v is DateTime dt)
            {
                w.Append('\'');
                w.Append(dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                w.Append("+00'");
                return;
            }
            Literal(ref w, v);
        }

        String Location(DbTableDef table, int i)
        {
            var l = table.PartitionLocations ?? (IReadOnlyList<String>)Tablespaces;
            return l == null || l.Count == 0 ? null : l[i % l.Count];
        }

        void Tablespace(ref DbSqlWriter w, String location)
        {
            if (location == null)
                return;
            w.Append(" TABLESPACE ");
            QuoteIdentifier(ref w, location.AsSpan());
        }

        void ChildOf(ref DbSqlWriter w, DbTableDef table, String name, Object lower, Object upper, String location, bool ifNotExists)
        {
            w.StatementEnd();
            w.Append(ifNotExists ? "CREATE TABLE IF NOT EXISTS " : "CREATE TABLE ");
            w.Table(Child(table.Ref, name));
            w.Append(" PARTITION OF ");
            w.Table(table.Ref);
            if (upper == null)
                w.Append(" DEFAULT");
            else
            {
                w.Append(" FOR VALUES FROM (");
                if (lower == null)
                    w.Append("MINVALUE");
                else
                    Bound(ref w, lower);
                w.Append(") TO (");
                Bound(ref w, upper);
                w.Append(')');
            }
            Tablespace(ref w, location);
        }

        /// <summary>
        /// CREATE TABLE IF NOT EXISTS "s"."t" (
        ///   "id" bigint GENERATED BY DEFAULT AS IDENTITY,   (explicit ids don't advance the sequence: after any write with explicit ids the layer runs
        ///                                                SELECT setval(pg_get_serial_sequence('"s"."t"', 'id'), max) in the same transaction; an id of 0 / default
        ///                                                is never sent, on both providers, so the db generates it)
        ///   "name" varchar(64) COLLATE "C" NOT NULL DEFAULT '',
        ///   PRIMARY KEY ("id", "time")
        /// ) PARTITION BY RANGE ("time");
        /// CREATE INDEX IF NOT EXISTS "IX_t_UserId_Time" ON "s"."t" ("UserId", "Time" DESC);   -- default names IX_&lt;table&gt;_&lt;members&gt; / UX_...: they contain the table (index names are schema global in PG)
        /// CREATE TABLE IF NOT EXISTS "s"."t_p202611" PARTITION OF "s"."t" FOR VALUES FROM ('2026-11-01') TO ('2026-12-01');
        /// CREATE TABLE IF NOT EXISTS "s"."t_pmax" PARTITION OF "s"."t" DEFAULT;   (overflow: true, the default on every provider; overflow: false
        /// omits it: then DETACH CONCURRENTLY is possible; child tables are &lt;table&gt;_&lt;partition name&gt;, the overflow &lt;table&gt;_pmax. A DEFAULT partition makes every later
        ///  CREATE ... PARTITION OF scan it; without it an insert beyond the last range fails loudly, maintenance keeps "ahead" ranges so it doesn't happen)
        /// COMMENT ON TABLE "s"."t" IS '...';
        /// (all in one transaction: PostgreSql DDL is transactional; only for NEW tables, maintenance DDL on existing ones runs statement by statement)
        /// The statements are separated by DbSqlWriter.StatementEnd.
        /// </summary>
        public override void CreateTable(ref DbSqlWriter w, DbTableDef table, bool ifNotExists)
        {
            w.Append(ifNotExists ? "CREATE TABLE IF NOT EXISTS " : "CREATE TABLE ");
            w.Table(table.Ref);
            w.Append(" (");
            var first = true;
            foreach (var c in table.Columns)
            {
                if (!first)
                    w.Append(", ");
                first = false;
                ColumnDefinition(ref w, c);
            }
            if (table.PrimaryKey.Count > 0)
            {
                w.Append(", PRIMARY KEY (");
                Key(ref w, table.PrimaryKey);
                w.Append(')');
            }
            w.Append(')');
            var rp = table.Partitioning as DbRangePartitioning;
            if (rp != null)
            {
                w.Append(" PARTITION BY RANGE (");
                QuoteIdentifier(ref w, table.ByMember[table.Map.Find(rp.Member).Index].Name.AsSpan());
                w.Append(')');
            }
            var kp = table.Partitioning as DbKeyPartitioning;
            if (kp != null)
            {
                w.Append(" PARTITION BY HASH (");
                for (var i = 0; i < kp.Members.Count; ++i)
                {
                    if (i > 0)
                        w.Append(", ");
                    QuoteIdentifier(ref w, table.ByMember[table.Map.Find(kp.Members[i]).Index].Name.AsSpan());
                }
                w.Append(')');
            }
            if (table.Options != null)
            {
                var any = false;
                foreach (var kv in table.Options)
                {
                    if (kv.Value == null || kv.Key.Equals("TABLESPACE", StringComparison.OrdinalIgnoreCase))
                        continue;
                    w.Append(any ? ", " : " WITH (");
                    any = true;
                    w.Append(kv.Key);
                    w.Append(" = ");
                    w.Append(kv.Value);
                }
                if (any)
                    w.Append(')');
                if (table.Options.TryGetValue("TABLESPACE", out var ts))
                    Tablespace(ref w, ts);
            }
            foreach (var ix in table.Indices)
            {
                w.StatementEnd();
                CreateIndexCore(ref w, table, ix, true);
            }
            if (rp != null)
            {
                var parts = rp.Initial(table.Time.GetUtcNow().UtcDateTime);
                Object lower = rp.Interval != null ? rp.Lower(parts[0].UpperBound) : 0L;
                var i = 0;
                for (; i < parts.Count; ++i)
                {
                    ChildOf(ref w, table, parts[i].Name, lower, parts[i].UpperBound, Location(table, i), ifNotExists);
                    lower = parts[i].UpperBound;
                }
                if (rp.Overflow)
                    ChildOf(ref w, table, "pmax", null, null, Location(table, i), ifNotExists);
            }
            if (kp != null)
            {
                // CREATE TABLE "s"."t_p0" PARTITION OF "s"."t" FOR VALUES WITH (MODULUS 4, REMAINDER 0) [TABLESPACE "x"], tablespaces round robin
                var n = kp.Count.ToString(CultureInfo.InvariantCulture);
                for (var i = 0; i < kp.Count; ++i)
                {
                    w.StatementEnd();
                    w.Append(ifNotExists ? "CREATE TABLE IF NOT EXISTS " : "CREATE TABLE ");
                    w.Table(Child(table.Ref, String.Concat("p", i.ToString(CultureInfo.InvariantCulture))));
                    w.Append(" PARTITION OF ");
                    w.Table(table.Ref);
                    w.Append(" FOR VALUES WITH (MODULUS ");
                    w.Append(n);
                    w.Append(", REMAINDER ");
                    w.Append(i.ToString(CultureInfo.InvariantCulture));
                    w.Append(')');
                    Tablespace(ref w, Location(table, i));
                }
            }
            if (table.Comment != null)
            {
                w.StatementEnd();
                w.Append("COMMENT ON TABLE ");
                w.Table(table.Ref);
                w.Append(" IS ");
                EString(ref w, table.Comment);
            }
            foreach (var c in table.Columns)
            {
                if (c.Comment == null)
                    continue;
                w.StatementEnd();
                w.Append("COMMENT ON COLUMN ");
                w.Table(table.Ref);
                w.Append('.');
                QuoteIdentifier(ref w, c.Name.AsSpan());
                w.Append(" IS ");
                EString(ref w, c.Comment);
            }
        }

        /// <summary> DROP TABLE [IF EXISTS] "s"."t" </summary>
        public override void DropTable(ref DbSqlWriter w, DbTableRef table, bool ifExists)
        {
            w.Append(ifExists ? "DROP TABLE IF EXISTS " : "DROP TABLE ");
            w.Table(table);
        }

        /// <summary> ALTER TABLE ... ADD COLUMN (instant for defaults that are constants since PG11) </summary>
        public override void AddColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ADD COLUMN ");
            ColumnDefinition(ref w, column);
        }

        /// <summary>
        /// ALTER TABLE ... ALTER COLUMN "c" TYPE ... [USING "c"::...], SET/DROP NOT NULL (only when it changes), SET/DROP DEFAULT.
        /// Text to text (varchar(200) to varchar(500) or text) has no USING: the server's own coercion is then seen to be binary compatible
        /// and the change is a catalog update; a USING "c"::text hides the old length and forces a rewrite of the table and its indexes
        /// </summary>
        public override void AlterColumn(ref DbSqlWriter w, DbTableDef table, DbColumnDef column, DbColumnInfo actual)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" ALTER COLUMN ");
            QuoteIdentifier(ref w, column.Name.AsSpan());
            w.Append(" TYPE ");
            ColumnType(ref w, column.Type);
            var k = column.Type.Kind;
            var text = k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text;
            var ak = actual?.Type.Kind;
            var fromText = ak == DbTypeKind.String || ak == DbTypeKind.Text;
            if (!(text && k != DbTypeKind.FixedString && fromText))
            {
                w.Append(" USING ");
                QuoteIdentifier(ref w, column.Name.AsSpan());
                w.Append("::");
                if (text)
                    w.Append("text");
                else
                    ColumnType(ref w, column.Type);
            }
            if (actual == null || actual.Nullable != column.Nullable)
            {
                w.Append(", ALTER COLUMN ");
                QuoteIdentifier(ref w, column.Name.AsSpan());
                w.Append(column.Nullable ? " DROP NOT NULL" : " SET NOT NULL");
            }
            w.Append(", ALTER COLUMN ");
            QuoteIdentifier(ref w, column.Name.AsSpan());
            if (column.Default != null)
            {
                w.Append(" SET DEFAULT ");
                w.Append(column.Default);
            }
            else if (column.DefaultKind == DbDefaultKind.Now)
                w.Append(" SET DEFAULT now()");
            else
                w.Append(" DROP DEFAULT");
        }

        /// <summary> ALTER TABLE ... DROP COLUMN "c" </summary>
        public override void DropColumn(ref DbSqlWriter w, DbTableDef table, String column)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP COLUMN ");
            QuoteIdentifier(ref w, column.AsSpan());
        }

        /// <summary>
        /// Index names are per TABLE in the layer (as on MySql and SQL Server), PostgreSql index names are schema global: a name that doesn't
        /// contain the table name (or starts with "table_") is stored as table_name (the schema reader removes one table_ prefix again: bijective), so [DbIndex("IX_by_time")] on two
        /// tables are two indexes. Default names (IX_table_member) contain the table and are used as they are.
        /// </summary>
        internal static String PhysicalIndexName(String table, String name)
            => name.Contains(table, StringComparison.OrdinalIgnoreCase) && !(name.Length > table.Length && name.StartsWith(table, StringComparison.Ordinal) && name[table.Length] == '_')
                ? name : String.Concat(table, "_", name);

        void CreateIndexCore(ref DbSqlWriter w, DbTableDef table, DbIndexDef index, bool ifNotExists)
        {
            w.Append(index.Unique ? "CREATE UNIQUE INDEX " : "CREATE INDEX ");
            if (ifNotExists)
                w.Append("IF NOT EXISTS ");
            QuoteIdentifier(ref w, PhysicalIndexName(table.Ref.Name, index.Name).AsSpan());
            w.Append(" ON ");
            w.Table(table.Ref);
            if (index.FullText)
            {
                w.Append(" USING GIN (to_tsvector(");
                EString(ref w, index.Config ?? "simple");
                w.Append(", ");
                for (var i = 0; i < index.Columns.Count; ++i)
                {
                    if (i > 0)
                        w.Append(" || ' ' || ");
                    w.Append("coalesce(");
                    QuoteIdentifier(ref w, index.Columns[i].Column.AsSpan());
                    w.Append(", '')");
                }
                w.Append("))");
                return;
            }
            if (index.Method != null)
            {
                w.Append(" USING ");
                w.Append(index.Method.ToUpperInvariant());
            }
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

        /// <summary> CREATE INDEX [CONCURRENTLY] (concurrently when not in a transaction and the table is large; not possible on partitioned parents) </summary>
        public override void CreateIndex(ref DbSqlWriter w, DbTableDef table, DbIndexDef index) => CreateIndexCore(ref w, table, index, true);

        /// <summary> DROP INDEX IF EXISTS "s"."ix" (index names are schema global) </summary>
        public override void DropIndex(ref DbSqlWriter w, DbTableDef table, String index)
        {
            w.Append("DROP INDEX IF EXISTS ");
            if (table.Ref.Schema != null)
            {
                QuoteIdentifier(ref w, table.Ref.Schema.AsSpan());
                w.Append('.');
            }
            QuoteIdentifier(ref w, PhysicalIndexName(table.Ref.Name, index).AsSpan());
        }

        /// <summary> ALTER TABLE t DROP CONSTRAINT "t_pkey", ADD PRIMARY KEY (...) </summary>
        public override void ReplacePrimaryKey(ref DbSqlWriter w, DbTableDef table)
        {
            w.Append("ALTER TABLE ");
            w.Table(table.Ref);
            w.Append(" DROP CONSTRAINT ");
            QuoteIdentifier(ref w, String.Concat(table.Ref.Name, "_pkey").AsSpan());
            if (table.PrimaryKey.Count == 0)
                return;
            w.Append(", ADD PRIMARY KEY (");
            Key(ref w, table.PrimaryKey);
            w.Append(')');
        }

        /// <summary> ALTER TABLE ... SET (fillfactor = 90), ALTER TABLE ... SET TABLESPACE (MySql row format / compression options are ignored with an Info) </summary>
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
                    w.Append("COMMENT ON TABLE ");
                    w.Table(table.Ref);
                    w.Append(" IS ");
                    EString(ref w, c.Expected);
                    continue;
                }
                if (c.Option.Equals("TABLESPACE", StringComparison.OrdinalIgnoreCase))
                {
                    if (w.Length > 0)
                        w.StatementEnd();
                    w.Append("ALTER TABLE ");
                    w.Table(table.Ref);
                    w.Append(" SET TABLESPACE ");
                    QuoteIdentifier(ref w, c.Expected.AsSpan());
                    continue;
                }
                if (first)
                {
                    if (w.Length > 0)
                        w.StatementEnd();
                    w.Append("ALTER TABLE ");
                    w.Table(table.Ref);
                    w.Append(" SET (");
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
        /// Add:           SET lock_timeout = '3s'; CREATE TABLE "t_p202701" (LIKE "t" INCLUDING INDEXES INCLUDING COMMENTS, CHECK ("time" >= ... AND "time" &lt; ...));
        ///                ALTER TABLE "t" ATTACH PARTITION "t_p202701" FOR VALUES FROM (...) TO (...)   (SHARE UPDATE EXCLUSIVE, no scan: the CHECK proves the bounds)
        ///                (CREATE ... PARTITION OF is only used inside CREATE TABLE of a new table)
        /// All partition DDL: SET lock_timeout = '3s' (ACCESS EXCLUSIVE waits behind long readers would stall the parent), retry with backoff.
        /// Drop:          ALTER TABLE "t" DETACH PARTITION "t_p202401" CONCURRENTLY (PG14+, outside a transaction, no DEFAULT partition); DROP TABLE "t_p202401"
        ///                (plain DETACH only when CONCURRENTLY isn't possible, with the short lock_timeout)
        /// Create / Repartition of an existing table: new partitioned table + INSERT ... SELECT + rename swap (big operation, never automatic on non empty tables).
        /// </summary>
        public override void Partition(ref DbSqlWriter w, DbTableDef table, DbPartitionPlan plan)
        {
            if (plan == null || plan.IsEmpty)
                return;
            var rp = table.Partitioning as DbRangePartitioning;
            var col = rp == null ? null : table.ByMember[table.Map.Find(rp.Member).Index].Name;
            if (w.Length > 0)
                w.StatementEnd();
            w.Append("SET lock_timeout = '3s'");
            foreach (var op in plan.Ops)
            {
                var child = Child(table.Ref, op.Name);
                switch (op.Kind)
                {
                    case DbPartitionOpKind.Add:
                    case DbPartitionOpKind.SplitOverflow:
                        {
                            var lower = rp?.Lower(op.UpperBound);
                            w.StatementEnd();
                            w.Append("CREATE TABLE ");
                            w.Table(child);
                            w.Append(" (LIKE ");
                            w.Table(table.Ref);
                            w.Append(" INCLUDING INDEXES INCLUDING COMMENTS");
                            if (col != null && op.UpperBound != null)
                            {
                                w.Append(", CHECK (");
                                QuoteIdentifier(ref w, col.AsSpan());
                                w.Append(" >= ");
                                Bound(ref w, lower);
                                w.Append(" AND ");
                                QuoteIdentifier(ref w, col.AsSpan());
                                w.Append(" < ");
                                Bound(ref w, op.UpperBound);
                                w.Append(')');
                            }
                            w.Append(')');
                            Tablespace(ref w, op.Location);
                            w.StatementEnd();
                            w.Append("ALTER TABLE ");
                            w.Table(table.Ref);
                            w.Append(" ATTACH PARTITION ");
                            w.Table(child);
                            w.Append(" FOR VALUES FROM (");
                            Bound(ref w, lower);
                            w.Append(") TO (");
                            Bound(ref w, op.UpperBound);
                            w.Append(')');
                            break;
                        }
                    case DbPartitionOpKind.Drop:
                    case DbPartitionOpKind.SwitchOut:
                        w.StatementEnd();
                        w.Append("ALTER TABLE ");
                        w.Table(table.Ref);
                        w.Append(" DETACH PARTITION ");
                        w.Table(child);
                        if (Caps.DetachConcurrently && (rp == null || !rp.Overflow))
                            w.Append(" CONCURRENTLY");
                        w.StatementEnd();
                        w.Append("DROP TABLE ");
                        w.Table(child);
                        break;
                }
            }
        }

        /// <summary> VACUUM (ANALYZE) "t" / ANALYZE "t" (outside transactions) </summary>
        public override void Maintenance(ref DbSqlWriter w, DbTableRef table, DbMaintenance op)
        {
            w.Append(op == DbMaintenance.Optimize ? "VACUUM (ANALYZE) " : "ANALYZE ");
            w.Table(table);
        }
    }
}
