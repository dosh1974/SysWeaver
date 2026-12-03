using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A binary column whose values have a <see cref="DbBinaryHeader"/>: one row per column in the table swdb_binary_headers of the schema
    /// </summary>
    internal sealed class DbBinaryHeaderMark
    {
        /// <summary>
        /// The table (its bound name)
        /// </summary>
        [DbKey(0), DbLength(64)]
        public String TableName { get; set; }

        /// <summary>
        /// The column
        /// </summary>
        [DbKey(1), DbLength(64)]
        public String ColumnName { get; set; }

        /// <summary>
        /// The header the values of the column got, 0 = none (the column had no values without a header)
        /// </summary>
        public byte Header { get; set; }

        /// <summary>
        /// When the column was recorded (UTC)
        /// </summary>
        [DbPrecision(0)]
        public DateTime Converted { get; set; }
    }

    // The header conversion of existing binary columns (11_Types.md, "Existing binary columns"): every value of a member with a DbBinaryHeader
    // starts with the header byte. A column of an existing table that isn't recorded in swdb_binary_headers is checked (a sample of its values)
    // once: values without a header get one (one UPDATE per table), then the column is recorded. New tables and added columns are recorded the
    // same way (they have no values yet). The record is inserted first, in the transaction of the UPDATE: a second process that ensures the
    // same table waits for it and then finds the column recorded.
    public sealed partial class Database
    {
        /// <summary>
        /// The table that records the converted binary columns of a schema
        /// </summary>
        public const String BinaryHeaderTable = "swdb_binary_headers";

        /// <summary>
        /// The most values read to decide whether a column has headers
        /// </summary>
        const int HeaderSample = 64;

        /// <summary>
        /// A column whose sampled values all decode as header data, none of them compressed, has headers only with this many values (the
        /// Uncompressed header 1 is also the first byte of 1 in 256 random values)
        /// </summary>
        const int HeaderSureCount = 8;

        static readonly DbSchemaPolicy HeaderTableCreate = new DbSchemaPolicy { CreateSchema = false, CreateTables = true, ThrowOnError = false, ConvertBinaryHeaders = false };
        static readonly DbSchemaPolicy HeaderTableAdopt = new DbSchemaPolicy { CreateSchema = false, CreateTables = false, ThrowOnError = false, ConvertBinaryHeaders = false };

        /// <summary>
        /// The columns this process knows to have headers: schema \t table \t column (case insensitive)
        /// </summary>
        readonly ConcurrentDictionary<String, byte> HeadersDone = new(StringComparer.OrdinalIgnoreCase);

        static String HeaderKey(String schema, String table, String column) => String.Concat(schema, "\t", table, "\t", column);

        /// <summary>
        /// The header that values without one get: [DbBinary(HeaderlessCompressor)], else Uncompressed
        /// </summary>
        static byte HeaderlessHeader(DbMember m)
        {
            var c = m.Info?.GetCustomAttribute<DbBinaryAttribute>(true)?.HeaderlessCompressor;
            return String.IsNullOrEmpty(c) ? DbBinaryHeader.Uncompressed : DbBinaryHeader.Of(c);
        }

        /// <summary>
        /// The bound header table of a schema, null when it doesn't exist (and create is false or it couldn't be created)
        /// </summary>
        async ValueTask<DbTable<DbBinaryHeaderMark>> HeaderTableAsync(String schema, bool create, CancellationToken ct)
        {
            var t = Table<DbBinaryHeaderMark>(BinaryHeaderTable, null, Dialect.IdentifierComparer.Equals(schema, TheSchema) ? null : schema);
            var st = t.State;
            using (await st.Lock.Lock())
            {
                if (!st.Adopted)
                    await EnsureTablesAsync([t], create ? HeaderTableCreate : HeaderTableAdopt, EnsureMode.Ensure, ct);
                return st.Adopted ? t : null;
            }
        }

        /// <summary>
        /// The header table of a schema when it exists and can be adopted (nothing is created or changed), else null
        /// </summary>
        async ValueTask<DbTable<DbBinaryHeaderMark>> ExistingHeaderTableAsync(DbSession s, String schema, CancellationToken ct)
        {
            var found = await TheProvider.SchemaReader.ReadAsync(s, schema, [BinaryHeaderTable], false, ct);
            if (found == null || !found.TryGetValue(BinaryHeaderTable, out var i) || i == null)
                return null;
            try
            {
                return await HeaderTableAsync(schema, false, ct);
            }
            catch (DbSchemaException)
            {
                return null;
            }
        }

        /// <summary>
        /// The recorded columns of a table (case insensitive)
        /// </summary>
        static async ValueTask<HashSet<String>> HeaderMarksAsync(DbSession s, DbTable<DbBinaryHeaderMark> ht, String table, CancellationToken ct)
        {
            var res = new HashSet<String>(StringComparer.OrdinalIgnoreCase);
            if (ht == null)
                return res;
            foreach (var m in await s.SelectAsync(ht, ct: ct))
                if (String.Equals(m.TableName, table, StringComparison.OrdinalIgnoreCase))
                    res.Add(m.ColumnName);
            return res;
        }

        enum HeaderState
        {
            /// <summary>
            /// No values (all NULL / no rows)
            /// </summary>
            Empty,
            /// <summary>
            /// The values have headers
            /// </summary>
            Headers,
            /// <summary>
            /// The values have no headers
            /// </summary>
            Headerless,
            /// <summary>
            /// Some values have a (compressed) header, others can't have one: values written with and without headers
            /// </summary>
            Mixed,
        }

        static bool IsHeaderData(byte[] v)
        {
            if (v == null || v.Length == 0)
                return false;
            try
            {
                DbCodecs.Decode(v);
                return true;
            }
            catch
            {
                return false;
            }
        }

        static HeaderState Classify(List<byte[]> sample)
        {
            if (sample.Count == 0)
                return HeaderState.Empty;
            var all = true;
            var compressed = false;
            foreach (var v in sample)
            {
                if (!IsHeaderData(v))
                {
                    all = false;
                    continue;
                }
                compressed |= v.Length > 1 && v[0] > DbBinaryHeader.Uncompressed;
            }
            if (all && (compressed || sample.Count >= HeaderSureCount))
                return HeaderState.Headers;
            return compressed ? HeaderState.Mixed : HeaderState.Headerless;
        }

        /// <summary>
        /// The provider family the conversion SQL is written for
        /// </summary>
        String HeaderSqlKind()
        {
            foreach (var k in (ReadOnlySpan<String>)["MySql", "PostgreSql", "MsSql", "Sqlite"])
                if (TheProvider.Matches(k) > 0)
                    return k;
            return null;
        }

        static String SampleSql(String kind, String table, String col) => kind == "MsSql"
            ? String.Concat("SELECT TOP (", HeaderSample.ToString(), ") ", col, " FROM ", table, " WHERE ", col, " IS NOT NULL")
            : String.Concat("SELECT ", col, " FROM ", table, " WHERE ", col, " IS NOT NULL LIMIT ", HeaderSample.ToString());

        /// <summary>
        /// The new value of a column: empty = the Empty header alone, else the header in front of the bytes (NULL stays NULL)
        /// </summary>
        static String HeaderExpr(String kind, String col, byte header)
        {
            var h = header.ToString("X2");
            return kind switch
            {
                "MySql" => String.Concat("CASE WHEN LENGTH(", col, ") = 0 THEN X'00' ELSE CONCAT(X'", h, "', ", col, ") END"),
                "PostgreSql" => String.Concat("CASE WHEN octet_length(", col, ") = 0 THEN decode('00', 'hex') ELSE decode('", h, "', 'hex') || ", col, " END"),
                "MsSql" => String.Concat("CASE WHEN DATALENGTH(", col, ") = 0 THEN 0x00 ELSE 0x", h, " + ", col, " END"),
                _ => String.Concat("CASE WHEN length(", col, ") = 0 THEN X'00' ELSE unhex('", h, "' || hex(", col, ")) END"),
            };
        }

        static String UpdateSql(String kind, String table, List<(String Quoted, byte Header)> cols)
        {
            var sb = new StringBuilder(256);
            sb.Append("UPDATE ").Append(table).Append(" SET ");
            for (var i = 0; i < cols.Count; ++i)
                sb.Append(i == 0 ? "" : ", ").Append(cols[i].Quoted).Append(" = ").Append(HeaderExpr(kind, cols[i].Quoted, cols[i].Header));
            sb.Append(" WHERE ");
            for (var i = 0; i < cols.Count; ++i)
                sb.Append(i == 0 ? "" : " OR ").Append(cols[i].Quoted).Append(" IS NOT NULL");
            return sb.ToString();
        }

        async ValueTask<List<byte[]>> SampleAsync(DbSession s, String kind, String table, String col, CancellationToken ct)
        {
            var sql = SampleSql(kind, table, col);
            return await s.QueryAsync<byte[]>(x => x.For(TheProvider.Name, $"{new DbRaw(sql)}"), ct);
        }

        /// <summary>
        /// The header conversion of one adopted table (after the compare, before the adoption): see the class comment
        /// </summary>
        async ValueTask BinaryHeadersAsync(DbSession s, EnsureWork w, EnsureMode mode, CancellationToken ct)
        {
            var info = w.Info;
            var def = w.Physical.DeclaredDef;
            var tref = w.ActualRef ?? w.Physical.DeclaredRef;
            List<(DbColumnDef Def, String Name, byte Header)> cols = null;
            foreach (var c in def.Columns)
            {
                var m = c.Member;
                if (m == null || !m.HasBinaryHeader)
                    continue;
                var a = DbAdoption.Find(info, c, out _, out var ambiguous);
                if (a == null || ambiguous || HeadersDone.ContainsKey(HeaderKey(w.Schema, tref.Name, a.Name)))
                    continue;
                byte h;
                try
                {
                    h = HeaderlessHeader(m);
                }
                catch (ArgumentException ex)
                {
                    w.Issues.Add(new DbSchemaIssue
                    {
                        Table = tref, Kind = DbIssueKind.BinaryHeaders, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = a.Name, Column = a.Name,
                        Note = ex.Message,
                    });
                    continue;
                }
                (cols ??= new()).Add((c, a.Name, h));
            }
            if (cols == null)
                return;
            var kind = HeaderSqlKind();
            if (kind == null)
                return;
            var convert = w.Policy.ConvertBinaryHeaders && !w.Strict && !w.Policy.DryRun && mode != EnsureMode.Validate && w.Physical.Role == DbTableRole.Table;
            var ht = convert ? await HeaderTableAsync(w.Schema, true, ct) : await ExistingHeaderTableAsync(s, w.Schema, ct);
            var table = tref.Quoted;
            for (var attempt = 0; ; ++attempt)
            {
                var marks = await HeaderMarksAsync(s, ht, tref.Name, ct);
                var todo = new List<(DbColumnDef Def, String Name, byte Header)>();
                foreach (var c in cols)
                    if (marks.Contains(c.Name))
                        HeadersDone[HeaderKey(w.Schema, tref.Name, c.Name)] = 0;
                    else
                        todo.Add(c);
                if (todo.Count == 0)
                    return;
                if (!convert || ht == null)
                {
                    // report: a column with values without a header can't be read
                    foreach (var c in todo)
                    {
                        var q = Dialect.Quote(c.Name);
                        var state = Classify(await SampleAsync(s, kind, table, q, ct));
                        if (state is HeaderState.Empty or HeaderState.Headers)
                            continue;
                        w.Issues.Add(new DbSchemaIssue
                        {
                            Table = tref, Kind = DbIssueKind.BinaryHeaders, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = c.Name, Column = c.Name,
                            Expected = "values with a binary header", Actual = state == HeaderState.Mixed ? "values with and without a header" : "values without a header",
                            FixSql = state == HeaderState.Mixed ? null : UpdateSql(kind, table, [(q, c.Header)]),
                            Note = state == HeaderState.Mixed ? "can't be converted (which values have a header?)" : convert ? "the header table can't be created" : WhyNot(w, mode),
                        });
                    }
                    return;
                }
                var timeout = s.TimeoutSeconds;
                try
                {
                    await using var tx = await s.BeginAsync(DbTxMode.Default, ct);
                    var now = DateTime.UtcNow;
                    now = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
                    var rows = new List<DbBinaryHeaderMark>(todo.Count);
                    foreach (var c in todo)
                    {
                        var row = new DbBinaryHeaderMark { TableName = tref.Name, ColumnName = c.Name, Header = c.Header, Converted = now };
                        // first: a concurrent ensure of the same column waits here until this transaction ends
                        await s.InsertAsync(ht, row, ct);
                        rows.Add(row);
                    }
                    var update = new List<(String Quoted, byte Header)>();
                    var mixed = new List<String>();
                    for (var i = 0; i < todo.Count; ++i)
                    {
                        var q = Dialect.Quote(todo[i].Name);
                        switch (Classify(await SampleAsync(s, kind, table, q, ct)))
                        {
                            case HeaderState.Headerless:
                                update.Add((q, todo[i].Header));
                                break;
                            case HeaderState.Mixed:
                                mixed.Add(todo[i].Name);
                                break;
                            default:
                                if (rows[i].Header != 0)
                                {
                                    rows[i].Header = 0;
                                    await s.UpdateAsync(ht, rows[i], ct);
                                }
                                break;
                        }
                    }
                    if (mixed.Count > 0)
                    {
                        // nothing is recorded or changed (rolled back)
                        foreach (var m in mixed)
                            w.Issues.Add(new DbSchemaIssue
                            {
                                Table = tref, Kind = DbIssueKind.BinaryHeaders, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = m, Column = m,
                                Expected = "values with a binary header", Actual = "values with and without a header", Note = "can't be converted (which values have a header?)",
                            });
                        return;
                    }
                    long n = 0;
                    String sql = null;
                    if (update.Count > 0)
                    {
                        sql = UpdateSql(kind, table, update);
                        s.TimeoutSeconds = w.Policy.DdlTimeoutSeconds;
                        n = await s.ExecuteAsync(x => x.For(TheProvider.Name, $"{new DbRaw(sql)}"), ct);
                    }
                    await tx.CommitAsync(ct);
                    foreach (var c in todo)
                        HeadersDone[HeaderKey(w.Schema, tref.Name, c.Name)] = 0;
                    if (update.Count > 0)
                    {
                        var names = new List<String>(update.Count);
                        foreach (var u in update)
                            names.Add(u.Quoted);
                        Msg?.AddMessage(String.Concat(TheLogPrefix, "Binary headers added to ", table, " (", String.Join(", ", names), "): ", n.ToString(), " rows"), MessageLevels.Info);
                        foreach (var c in todo)
                            if (update.Exists(u => u.Quoted == Dialect.Quote(c.Name)))
                                w.Issues.Add(new DbSchemaIssue
                                {
                                    Table = tref, Kind = DbIssueKind.BinaryHeaders, Compat = DbCompat.Compatible, Severity = DbIssueSeverity.Info, Object = c.Name, Column = c.Name,
                                    Expected = "values with a binary header", Actual = "values without a header", FixSql = sql, Applied = true,
                                    Note = String.Concat("converted (", n.ToString(), " rows of the table)"),
                                });
                    }
                    return;
                }
                catch (DbStatementException ex) when (ex.IsDuplicateKey && attempt < 3)
                {
                    // another process recorded (some of) the columns: read the records again
                }
                catch (DbStatementException ex)
                {
                    // ex: a value plus its header is longer than the column, a lock wait timeout (nothing recorded or changed: rolled back)
                    Msg?.AddMessage(String.Concat(TheLogPrefix, "Binary header conversion of ", table, " failed"), ex, MessageLevels.Warning);
                    foreach (var c in todo)
                        w.Issues.Add(new DbSchemaIssue
                        {
                            Table = tref, Kind = DbIssueKind.BinaryHeaders, Compat = DbCompat.Incompatible, Severity = DbIssueSeverity.Error, Object = c.Name, Column = c.Name,
                            Expected = "values with a binary header", Note = String.Concat("conversion failed: ", ex.InnerException?.Message ?? ex.Message),
                        });
                    return;
                }
                finally
                {
                    s.TimeoutSeconds = timeout;
                }
            }
        }
    }
}
