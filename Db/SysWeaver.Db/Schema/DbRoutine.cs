using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.Db
{
    /// <summary>
    /// A stored function / procedure owned by code (ex: ranking functions created at startup): its name and its CREATE statement per provider
    /// (the key is the provider name, "MySql", "PostgreSql", "MsSql"; case insensitive).
    /// Ensured by EnsureAsync after the tables, like a table: created when missing (DbSchemaPolicy.CreateTables), compared by a marker (a hash
    /// of the definition with whitespace runs collapsed, kept with the routine: MySql its COMMENT, PostgreSql COMMENT ON, SQL Server the extended
    /// property swdb_hash), dropped and created again only when the definition changed AND the policy allows it (DbSchemaPolicy.Routines), else
    /// reported (DbIssueKind.RoutineMissing / RoutineChanged). Nothing is sent for a current routine; a failing CREATE is an ensure error with the
    /// server message. PostgreSql: the name must not be overloaded. SQL Server: qualify the name in the CREATE statement with the schema the
    /// code calls it with (an unqualified routine goes to the login's default schema).
    /// <code>
    /// db.Routines.Add(new DbRoutine("QuestionRank", new()
    /// {
    ///     ["MySql"] = "CREATE FUNCTION QuestionRank(votes INT, age INT) RETURNS DOUBLE DETERMINISTIC NO SQL RETURN votes / POW(age + 2, 1.5)",
    ///     ["PostgreSql"] = "CREATE FUNCTION QuestionRank(votes integer, age integer) RETURNS double precision LANGUAGE sql IMMUTABLE AS $$ ... $$",
    ///     ["MsSql"] = "CREATE FUNCTION [app].[QuestionRank](@votes int, @age int) RETURNS float AS BEGIN RETURN ... END",
    /// }));
    /// await db.EnsureAsync&lt;Question&gt;();     // the tables, then the routines (db.EnsureAsync(): only the routines)
    /// </code>
    /// Prefer an inline DbFunctionDef template when the function is a single expression (no DDL at all, portable, the optimizer sees through it).
    /// </summary>
    [DbSupport(DbTargets.Sqlite, DbSupportLevel.None, "no stored routines: ensuring one is a definition error")]
    public sealed record DbRoutine(String Name, Dictionary<String, String> Definitions);

    /// <summary>
    /// Routines owned by a Database: ensured by every explicit EnsureAsync / ValidateAsync (once per routine list and policy), never by the implicit
    /// ensure of a default table on first use. Add them before the first EnsureAsync.
    /// </summary>
    public sealed class DbRoutineList : List<DbRoutine>
    {
    }
}
