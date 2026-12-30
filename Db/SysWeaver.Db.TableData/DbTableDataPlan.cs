using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// What DbTableData reads from a JSON plan (DbDialect.ExplainJson): the rows the table accesses read and the partitions they touch.
    /// Formats:
    /// - MySql JSON format 1 / MariaDB: "query_block" with "table" objects: "rows_examined_per_scan" (MariaDB "rows"), "partitions": [...]
    /// - MySql 8.3+ JSON format 2 (the 9.x default): an operator tree of "inputs", the table accesses have "table_name" and "estimated_rows"
    ///   (the rows the access reads: a table scan is the whole table, a range scan the range), no partition list
    /// - PostgreSql: [ { "Plan": { "Node Type", "Plan Rows", "Plans": [...] } } ], scans have "Relation Name"; "Plan Rows" of a sequential
    ///   scan is its output AFTER the filter, so a sequential scan counts the relation's catalog estimate instead (<see cref="ExaminedAsync"/>)
    /// </summary>
    internal sealed class DbTableDataPlan
    {
        /// <summary>
        /// The rows read by the table accesses (sequential scans of PostgreSql excluded, see FullScans), -1 = the plan has no table access
        /// the parser knows
        /// </summary>
        public long Rows = -1;

        /// <summary>
        /// The partitions read, -1 = the plan doesn't say (MySql JSON format 2, a table that is not partitioned on MySql)
        /// </summary>
        public int Partitions = -1;

        /// <summary>
        /// PostgreSql sequential scans: the relation and the plan's (filtered) row estimate
        /// </summary>
        public List<(String Relation, long PlanRows)> FullScans;

        /// <summary>
        /// Parse a JSON plan, null for no / unreadable text
        /// </summary>
        public static DbTableDataPlan Parse(String json)
        {
            if (String.IsNullOrWhiteSpace(json))
                return null;
            if (json.TrimStart().StartsWith('<'))
                return ParseShowPlan(json);
            try
            {
                using var doc = JsonDocument.Parse(json);
                var p = new DbTableDataPlan();
                var relations = new HashSet<String>(StringComparer.Ordinal);
                p.Walk(doc.RootElement, relations);
                if (relations.Count > 0)
                    p.Partitions = relations.Count;
                return p;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// A SQL Server estimated plan (SHOWPLAN_XML): the rows read by the table / index accesses (RelOp elements whose physical operator is
        /// a scan or seek: EstimatedRowsRead where the plan has it, else EstimateRows, times the executions 1 + EstimateRewinds +
        /// EstimateRebinds). Estimated plans don't list the partitions read (Partitions stays -1: the catalog rule applies). Null for unreadable XML.
        /// </summary>
        static DbTableDataPlan ParseShowPlan(String xml)
        {
            try
            {
                var doc = System.Xml.Linq.XDocument.Parse(xml);
                var p = new DbTableDataPlan();
                foreach (var e in doc.Descendants())
                {
                    if (e.Name.LocalName != "RelOp")
                        continue;
                    var op = (String)e.Attribute("PhysicalOp");
                    if (op == null || !(op.EndsWith("Scan", StringComparison.Ordinal) || op.EndsWith("Seek", StringComparison.Ordinal)) || op.StartsWith("Constant", StringComparison.Ordinal))
                        continue;
                    var rows = Attr(e, "EstimatedRowsRead");
                    if (rows < 0)
                        rows = Attr(e, "EstimateRows");
                    if (rows < 0)
                        continue;
                    var runs = 1 + Math.Max(0, Attr(e, "EstimateRewinds")) + Math.Max(0, Attr(e, "EstimateRebinds"));
                    p.AddRows((long)Math.Ceiling(Math.Min(rows * runs, long.MaxValue)));
                }
                return p;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        static double Attr(System.Xml.Linq.XElement e, String name)
            => e.Attribute(name) is { } a && Double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : -1;

        static long Number(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Number:
                    if (e.TryGetInt64(out var l))
                        return l;
                    return (long)Math.Ceiling(Math.Min(e.GetDouble(), long.MaxValue));
                case JsonValueKind.String:
                    if (Double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                        return (long)Math.Ceiling(Math.Min(d, long.MaxValue));
                    break;
            }
            return -1;
        }

        void AddRows(long n)
        {
            if (n < 0)
                return;
            Rows = Rows < 0 ? n : Rows + n;
        }

        void Walk(JsonElement e, HashSet<String> relations)
        {
            if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in e.EnumerateArray())
                    Walk(x, relations);
                return;
            }
            if (e.ValueKind != JsonValueKind.Object)
                return;
            if (e.TryGetProperty("table_name", out _))
            {
                // MySql / MariaDB table access
                long n = -1;
                if (e.TryGetProperty("rows_examined_per_scan", out var v1))
                    n = Number(v1);
                else if (e.TryGetProperty("rows", out var vm))
                    n = Number(vm);
                else if (e.TryGetProperty("estimated_rows", out var v2))
                    n = Number(v2);
                AddRows(n);
                if (e.TryGetProperty("partitions", out var parts) && parts.ValueKind == JsonValueKind.Array)
                    Partitions = Math.Max(0, Partitions) + parts.GetArrayLength();
            }
            else if (e.TryGetProperty("Relation Name", out var rel) && rel.ValueKind == JsonValueKind.String)
            {
                // PostgreSql scan
                var rows = e.TryGetProperty("Plan Rows", out var pr) ? Number(pr) : -1;
                var type = e.TryGetProperty("Node Type", out var nt) && nt.ValueKind == JsonValueKind.String ? nt.GetString() : null;
                var name = rel.GetString();
                relations.Add(name);
                if (type != null && type.EndsWith("Seq Scan", StringComparison.Ordinal))
                {
                    (FullScans ??= new()).Add((name, Math.Max(0, rows)));
                    AddRows(0);
                }
                else
                    AddRows(rows);
            }
            foreach (var p in e.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object || p.Value.ValueKind == JsonValueKind.Array)
                    Walk(p.Value, relations);
        }

        /// <summary>
        /// The estimated rows read: Rows plus, per PostgreSql sequential scan, the relation's catalog estimate (the table's, or the partition's
        /// by name; the plan's own estimate when the catalog has none)
        /// </summary>
        public async ValueTask<long> ExaminedAsync(DbSession s, DbDynTable table, long cap, CancellationToken ct)
        {
            if (FullScans == null || FullScans.Count == 0)
                return Rows;
            var info = await table.Db.Catalog.ReadTableAsync(s, table.Name, table.Ref.Schema, true, ct);
            var total = Math.Max(0, Rows);
            foreach (var (rel, planRows) in FullScans)
            {
                long n = -1;
                if (info != null)
                {
                    if (String.Equals(rel, table.Name, StringComparison.Ordinal))
                        n = info.Stats?.ApproxRows ?? -1;
                    else if (info.Partitioning?.Partitions != null)
                        foreach (var part in info.Partitioning.Partitions)
                            if (String.Equals(part.Name, rel, StringComparison.Ordinal) || String.Equals(String.Concat(table.Name, "_", part.Name), rel, StringComparison.Ordinal))
                                n = part.ApproxRows;
                }
                // never analyzed (reltuples -1, a new table before autovacuum): a bounded count, at most cap + 1 rows are read
                if (n <= 0 && cap > 0)
                    n = await s.QueryScalarAsync<long>($"SELECT COUNT(*) FROM (SELECT 1 FROM {new DbIdentifier(table.Ref.Schema)}.{new DbIdentifier(rel)} LIMIT {cap + 1}) x", ct);
                total += Math.Max(n, planRows);
            }
            return total;
        }

#if DEBUG
        /// <summary>
        /// Debug only: the estimates
        /// </summary>
        public override String ToString() => String.Concat(Rows.ToString(), " rows, ", Partitions.ToString(), " partitions", FullScans == null ? "" : ", " + FullScans.Count.ToString() + " sequential scans");
#endif//DEBUG
    }
}
