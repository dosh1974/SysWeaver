using System;
using System.Collections.Generic;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// A row of a plan that is a tree of (id, parent, notused, detail) rows (SQLite EXPLAIN QUERY PLAN, see DbDialect.ExplainRows)
    /// </summary>
    internal sealed record DbExplainRow(long Id, long Parent, long NotUsed, String Detail)
    {
        /// <summary>
        /// The details, indented by their depth in the tree
        /// </summary>
        public static String ToText(List<DbExplainRow> rows)
        {
            var depth = new Dictionary<long, int>();
            var sb = new StringBuilder();
            foreach (var r in rows)
            {
                var d = depth.TryGetValue(r.Parent, out var p) ? p + 1 : 0;
                depth[r.Id] = d;
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(' ', d * 2).Append(r.Detail);
            }
            return sb.ToString();
        }
    }
}
