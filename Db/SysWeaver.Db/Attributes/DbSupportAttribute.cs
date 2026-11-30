using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// The databases a code base can target (the analyzer SWDB1101 - SWDB1104, the support matrix). Not the providers of a running database.
    /// </summary>
    [Flags]
    public enum DbTargets
    {
        None = 0,
        /// <summary>MySQL (implemented: the MySql provider)</summary>
        MySql = 1,
        /// <summary>PostgreSQL (implemented: the PostgreSql provider)</summary>
        PostgreSql = 2,
        /// <summary>SQL Server (implemented: the MsSql provider)</summary>
        MsSql = 4,
        /// <summary>MariaDB (implemented: the MariaDb provider, MySqlConnector)</summary>
        MariaDb = 8,
        /// <summary>SQLite (implemented: the Sqlite provider, System.Data.SQLite)</summary>
        Sqlite = 16,
        /// <summary>Oracle 23ai+ (no provider: speculative)</summary>
        Oracle = 32,
        /// <summary>IBM Db2 LUW (no provider: speculative)</summary>
        Db2 = 64,

        /// <summary>The databases with a provider: the statements about them are facts</summary>
        Implemented = MySql | PostgreSql | MsSql | MariaDb | Sqlite,
        /// <summary>No provider: the statements about them are expectations</summary>
        Speculative = Oracle | Db2,
        All = Implemented | Speculative,
    }

    /// <summary>
    /// How far a database supports a member (not listed = full support)
    /// </summary>
    public enum DbSupportLevel
    {
        /// <summary>Not available: an error, or ignored with another meaning</summary>
        None,
        /// <summary>Available with a restriction, an emulation or another result (see the note)</summary>
        Partial,
    }

    /// <summary>
    /// A member of the API that some databases don't support (fully). Read by the analyzer (a diagnostic where the member is used) and by
    /// <see cref="DbSupportMatrix"/>. Databases that aren't listed support it. Code of your own can use it too (ex: a method with raw SQL).
    /// </summary>
    [AttributeUsage(AttributeTargets.All, AllowMultiple = true, Inherited = false)]
    public sealed class DbSupportAttribute : Attribute
    {
        /// <summary>
        /// What the databases support, and why not more
        /// </summary>
        public DbSupportAttribute(DbTargets targets, DbSupportLevel level, String note)
        {
            Targets = targets;
            Level = level;
            Note = note;
        }

        public readonly DbTargets Targets;
        public readonly DbSupportLevel Level;
        public readonly String Note;

        /// <summary>
        /// Only when this parameter of the method gets another value than the constant false / null (ex: "analyze")
        /// </summary>
        public String Argument { get; set; }
    }
}
