using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace SysWeaver.Db
{
    /// <summary>
    /// The support matrix of the API, from the [DbSupport] attributes (_docs/12_Support.md is this text)
    /// </summary>
    public static class DbSupportMatrix
    {
        static readonly (DbTargets Target, String Name)[] Columns =
        {
            (DbTargets.MySql, "MySQL"), (DbTargets.PostgreSql, "PostgreSQL"), (DbTargets.MsSql, "SQL Server"),
            (DbTargets.MariaDb, "MariaDB"), (DbTargets.Sqlite, "SQLite"), (DbTargets.Oracle, "Oracle *"), (DbTargets.Db2, "Db2 *"),
        };

        /// <summary>
        /// Every marked member of the assembly: its name and its marks, in name order (overloads with the same marks once)
        /// </summary>
        public static IReadOnlyList<(String Member, IReadOnlyList<DbSupportAttribute> Marks)> Members(Assembly assembly = null)
        {
            var found = new SortedDictionary<String, List<DbSupportAttribute>>(StringComparer.Ordinal);
            void Add(String name, MemberInfo m)
            {
                List<DbSupportAttribute> l = null;
                foreach (var a in m.GetCustomAttributes<DbSupportAttribute>(false))
                    (l ??= new()).Add(a);
                if (l == null)
                    return;
                l.Sort((x, y) => String.CompareOrdinal(x.Argument, y.Argument) is var c && c != 0 ? c : x.Targets.CompareTo(y.Targets));
                found.TryAdd(name, l);
            }
            foreach (var t in (assembly ?? typeof(DbSupportMatrix).Assembly).GetExportedTypes())
            {
                var tn = Name(t);
                Add(typeof(Attribute).IsAssignableFrom(t) ? String.Concat("[", tn, "]") : tn, t);
                foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    if (m is not Type)
                        Add(String.Concat(typeof(Attribute).IsAssignableFrom(t) ? String.Concat("[", tn, "]") : tn, ".", m.Name), m);
            }
            var r = new List<(String, IReadOnlyList<DbSupportAttribute>)>(found.Count);
            foreach (var kv in found)
                r.Add((kv.Key, kv.Value));
            return r;
        }

        static String Name(Type t)
        {
            var n = t.Name;
            var i = n.IndexOf('`');
            if (i >= 0)
                n = n.Substring(0, i);
            return typeof(Attribute).IsAssignableFrom(t) && n.EndsWith("Attribute", StringComparison.Ordinal) ? n.Substring(0, n.Length - 9) : n;
        }

        /// <summary>
        /// The matrix as markdown: a table (yes / partial / NO) and the notes
        /// </summary>
        public static String ToMarkdown(Assembly assembly = null)
        {
            var sb = new StringBuilder();
            sb.Append("| Member |");
            foreach (var c in Columns)
                sb.Append(' ').Append(c.Name).Append(" |");
            sb.Append("\n|---|");
            foreach (var _ in Columns)
                sb.Append("---|");
            sb.Append('\n');
            var notes = new StringBuilder();
            foreach (var (member, marks) in Members(assembly))
            {
                foreach (var arg in Arguments(marks))
                {
                    var name = arg == null ? member : String.Concat(member, " (", arg, ")");
                    sb.Append("| `").Append(name).Append("` |");
                    notes.Append("- `").Append(name).Append("`\n");
                    foreach (var c in Columns)
                    {
                        DbSupportAttribute hit = null;
                        foreach (var m in marks)
                            if (m.Argument == arg && (m.Targets & c.Target) != 0 && (hit == null || m.Level < hit.Level))
                                hit = m;
                        sb.Append(hit == null ? " yes |" : hit.Level == DbSupportLevel.None ? " **NO** |" : " partial |");
                    }
                    sb.Append('\n');
                    foreach (var m in marks)
                        if (m.Argument == arg)
                        {
                            notes.Append("  - ");
                            var first = true;
                            foreach (var c in Columns)
                                if ((m.Targets & c.Target) != 0)
                                {
                                    notes.Append(first ? "" : ", ").Append(c.Name);
                                    first = false;
                                }
                            notes.Append(m.Level == DbSupportLevel.None ? ": **not available**, " : ": partial, ").Append(m.Note).Append('\n');
                        }
                }
            }
            return sb.Append("\n### Notes\n\n").Append(notes).ToString();
        }

        static List<String> Arguments(IReadOnlyList<DbSupportAttribute> marks)
        {
            var l = new List<String>();
            foreach (var m in marks)
                if (!l.Contains(m.Argument))
                    l.Add(m.Argument);
            return l;
        }
    }
}
