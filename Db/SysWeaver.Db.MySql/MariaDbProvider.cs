using System;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// MariaDB provider (<c>DbParams.Provider = "MariaDb"</c>): the MySql provider on the same connector (MySqlConnector) with the MariaDB
    /// dialect, the MariaDB 11.4 offline profile and a check that the server is a MariaDB server. Supported: MariaDB 10.6+ (JSON_TABLE, SKIP
    /// LOCKED); 11.4+ recommended (innodb_snapshot_isolation, UUID_v4 from 11.7).
    /// Family "MySql": raw SQL variants, routine definitions, [DbType] / [DbComputed] / [DbDefault] / [DbProviderOption] written for "MySql"
    /// apply when there is no "MariaDb" one.
    /// What differs from MySql (DbSupport marks, _docs/12_Support.md): JSON is LONGTEXT (validated by a CHECK), no functional or multi valued
    /// indexes ([DbJsonIndex] is ignored), Regex is PCRE, no server side statement time limit, case insensitive collations need 10.10+.
    /// </summary>
    public sealed class MariaDbProvider : MySqlDbProvider
    {
        /// <summary>
        /// "MariaDb"
        /// </summary>
        public override String Name => "MariaDb";

        /// <summary>
        /// "MySql": its variants apply when there is no MariaDb one
        /// </summary>
        public override String Family => "MySql";

        /// <inheritdoc/>
        protected override bool ForMariaDb => true;
    }
}
