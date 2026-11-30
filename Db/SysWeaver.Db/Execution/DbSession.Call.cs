using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    // Calling an existing stored procedure / set returning function (_docs/10_Functions.md): the first result set as typed rows.
    public sealed partial class DbSession
    {
        /// <summary>
        /// Call an existing routine and read its FIRST result set as rows of TRow, mapped by column name (case insensitive), like QueryAsync.
        /// MySql: CALL `db`.`name`(@p0, ...) (the other result sets and the status result are read and discarded); PostgreSql:
        /// SELECT * FROM "s"."name"($1, ...) (a set returning function: RETURNS TABLE / SETOF). The name is qualified with the database's
        /// schema ("schema.name" for another one) and quoted: on PostgreSql it must match the catalog's case. Arguments are positional
        /// parameters (null, numbers, bool, String, DateTime, DateOnly, Guid, byte[], enums as their number). It is a statement of its own and
        /// runs in the session's transaction. OUT parameters and several result sets are not supported.
        /// <code>
        /// List&lt;OrderLine&gt; lines = await s.CallAsync&lt;OrderLine&gt;("GetOrderLines", orderId, includeDeleted);
        /// </code>
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no stored procedures")]
        public ValueTask<List<TRow>> CallAsync<TRow>(String name, params ReadOnlySpan<Object> args) => CallCore<TRow>(name, args, null, 0, default);

        /// <summary>
        /// <see cref="CallAsync{TRow}(String, ReadOnlySpan{Object})"/> with a cancellation token (and the caller info of diagnostics)
        /// </summary>
        [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no stored procedures")]
        public ValueTask<List<TRow>> CallAsync<TRow>(String name, Object[] args, CancellationToken ct,
            [CallerFilePath] String file = null, [CallerLineNumber] int line = 0) => CallCore<TRow>(name, args, file, line, ct);

        ValueTask<List<TRow>> CallCore<TRow>(String name, ReadOnlySpan<Object> args, String file, int line, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            var db = TheDb ?? throw new DbUsageException("The session is not open", DbUsageRule.Disposed);
            var d = db.Dialect;
            String schema = db.Schema;
            var dot = name.IndexOf('.');
            if (dot >= 0)
            {
                schema = name.Substring(0, dot);
                name = name.Substring(dot + 1);
            }
            var values = DbParamValues.Rent();
            try
            {
                for (var i = 0; i < args.Length; ++i)
                    SetArgument(values, i, args[i]);
                var w = new DbSqlWriter(d, 64 + name.Length);
                String shape;
                try
                {
                    d.CallRoutine(ref w, schema, name, args.Length, DbSqlHandler.Marker);
                    shape = w.ToText();
                }
                finally
                {
                    w.Dispose();
                }
                var st = DbRawSql.Statement(db, d, shape.AsSpan(), args.Length, values, null, DbStatementKind.Raw);
                return CallRowsAsync<TRow>(st, values, file, line, ct);
            }
            catch
            {
                DbParamValues.Return(values);
                throw;
            }
        }

        async ValueTask<List<TRow>> CallRowsAsync<TRow>(DbStatement st, DbParamValues values, String file, int line, CancellationToken ct)
        {
            try
            {
                Enter(file, line);
                try
                {
                    return await RawRowsAsync<TRow>(st, values, null, file, line, int.MaxValue, ct);
                }
                finally
                {
                    Exit();
                }
            }
            finally
            {
                DbParamValues.Return(values);
            }
        }

        /// <summary>
        /// A routine argument as a typed parameter value (no boxing in the parameter slots)
        /// </summary>
        static void SetArgument(DbParamValues v, int i, Object a)
        {
            switch (a)
            {
                case null:
                    v.Set<String>(i, null);
                    return;
                case String s:
                    v.Set(i, s);
                    return;
                case long x:
                    v.Set(i, x);
                    return;
                case int x:
                    v.Set(i, x);
                    return;
                case short x:
                    v.Set(i, x);
                    return;
                case byte x:
                    v.Set(i, x);
                    return;
                case bool x:
                    v.Set(i, x);
                    return;
                case double x:
                    v.Set(i, x);
                    return;
                case float x:
                    v.Set(i, x);
                    return;
                case decimal x:
                    v.Set(i, x);
                    return;
                case DateTime x:
                    v.Set(i, x);
                    return;
                case DateOnly x:
                    v.Set(i, x);
                    return;
                case DateTimeOffset x:
                    v.Set(i, x);
                    return;
                case TimeSpan x:
                    v.Set(i, x);
                    return;
                case Guid x:
                    v.Set(i, x);
                    return;
                case byte[] x:
                    v.Set(i, x);
                    return;
                case Enum e:
                    v.Set(i, Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture));
                    return;
            }
            throw new ArgumentException(String.Concat("CallAsync argument ", i.ToString(), " has the type ", a.GetType().Name, ", which can't be sent as a routine argument"), nameof(a));
        }
    }
}
