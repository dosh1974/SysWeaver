using System;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// The catalog and statistics queries per kind of server.
    /// </summary>
    /// <remarks>
    /// Rules: read only, catalog and statistics views only (never the rows of a table), no text that can contain values of the users (the running
    /// statements of other sessions are left out; statement digests have no values). A column alias is "Title" or "Title#Format", where the format is
    /// a TableData format. @schema and @table are parameters. A query that fails (rights, version) is listed as not available on the page.
    /// </remarks>
    static class DbExplorerQueries
    {
        /// <summary>
        /// A query and the title of its section
        /// </summary>
        /// <param name="Title">The title of the section (a table is a tab: keep it short, unique per page)</param>
        /// <param name="Sql">The SQL</param>
        /// <param name="Facts">True: the first row is shown as facts, else a table</param>
        /// <param name="Text">Explaining text</param>
        /// <param name="View">The column with the name of a table that the row can go to</param>
        /// <param name="ViewSchema">True: the column has the name of a schema</param>
        public sealed record Query(String Title, String Sql, bool Facts = false, String Text = null, String View = null, bool ViewSchema = false);

        /// <summary>
        /// All queries of a kind of server
        /// </summary>
        public sealed record Set(Query[] ServerInfo, Query[] ServerStats, Query[] SchemaInfo, Query[] SchemaStats, Query[] TableInfo, Query[] TableStats);

        /// <summary>
        /// The queries of a server.
        /// </summary>
        /// <param name="db">A ready database</param>
        /// <returns>The queries, never null</returns>
        public static Set Get(Database db) => db.Server.Flavor switch
        {
            DbServerFlavor.MySql or DbServerFlavor.MySqlCompatible or DbServerFlavor.MariaDb => MySql,
            DbServerFlavor.PostgreSql or DbServerFlavor.PostgreSqlCompatible => PostgreSql,
            _ => db.Provider.Name switch
            {
                "MsSql" => MsSql,
                "Sqlite" => Sqlite,
                _ => new Set([], [], [], [], [], []),
            },
        };

        #region MySql, MariaDB

        const String MySqlTableIo = """
            SELECT OBJECT_NAME AS `Table`, COUNT_READ AS `Rows read`, COUNT_INSERT AS `Rows inserted`, COUNT_UPDATE AS `Rows updated`, COUNT_DELETE AS `Rows deleted`,
              SUM_TIMER_READ / 1e9 AS `Read time#Number;1;{0} ms`, SUM_TIMER_WRITE / 1e9 AS `Write time#Number;1;{0} ms`
            FROM performance_schema.table_io_waits_summary_by_table
            WHERE LOWER(OBJECT_SCHEMA) = LOWER(@schema)
            """;

        const String MySqlIndexIo = """
            SELECT OBJECT_NAME AS `Table`, COALESCE(INDEX_NAME, '(no index)') AS `Index`, COUNT_STAR AS `Row operations`, COUNT_READ AS `Rows read`, COUNT_INSERT AS `Rows inserted`,
              COUNT_UPDATE AS `Rows updated`, COUNT_DELETE AS `Rows deleted`, SUM_TIMER_WAIT / 1e9 AS `Time#Number;1;{0} ms`
            FROM performance_schema.table_io_waits_summary_by_index_usage
            WHERE LOWER(OBJECT_SCHEMA) = LOWER(@schema)
            """;

        const String MySqlDigests = """
            SELECT DIGEST_TEXT AS `Statement`, COUNT_STAR AS `Count`, SUM_TIMER_WAIT / 1e9 AS `Total time#Number;1;{0} ms`, AVG_TIMER_WAIT / 1e9 AS `Average time#Number;2;{0} ms`,
              MAX_TIMER_WAIT / 1e9 AS `Longest time#Number;1;{0} ms`, SUM_LOCK_TIME / 1e9 AS `Lock time#Number;1;{0} ms`, SUM_ROWS_EXAMINED AS `Rows examined`, SUM_ROWS_SENT AS `Rows sent`,
              SUM_ROWS_AFFECTED AS `Rows affected`, SUM_NO_INDEX_USED AS `Without index`, SUM_CREATED_TMP_DISK_TABLES AS `Temporary tables on disk`, SUM_ERRORS AS `Errors`,
              FIRST_SEEN AS `First seen`, LAST_SEEN AS `Last seen`
            FROM performance_schema.events_statements_summary_by_digest
            WHERE LOWER(SCHEMA_NAME) = LOWER(@schema)
            """;

        const String MySqlForeignKeys = """
            SELECT k.CONSTRAINT_NAME AS `Name`, k.TABLE_NAME AS `Table`, GROUP_CONCAT(k.COLUMN_NAME ORDER BY k.ORDINAL_POSITION SEPARATOR ', ') AS `Columns`,
              CONCAT(MAX(k.REFERENCED_TABLE_SCHEMA), '.', MAX(k.REFERENCED_TABLE_NAME)) AS `Referenced table`,
              GROUP_CONCAT(k.REFERENCED_COLUMN_NAME ORDER BY k.ORDINAL_POSITION SEPARATOR ', ') AS `Referenced columns`,
              MAX(r.UPDATE_RULE) AS `On update`, MAX(r.DELETE_RULE) AS `On delete`
            FROM information_schema.KEY_COLUMN_USAGE k
            JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME AND r.TABLE_NAME = k.TABLE_NAME
            WHERE k.REFERENCED_TABLE_NAME IS NOT NULL AND
            """;

        const String MySqlForeignKeysEnd = " GROUP BY k.TABLE_SCHEMA, k.TABLE_NAME, k.CONSTRAINT_NAME ORDER BY k.TABLE_NAME, k.CONSTRAINT_NAME";

        static readonly Set MySql = new Set(
            //  Server info
            [
                new Query("Server", "SELECT @@hostname AS `Host name`, CAST(@@port AS CHAR) AS `Port`, @@version AS `Version`, @@version_comment AS `Edition`, @@version_compile_os AS `Operating system`, @@version_compile_machine AS `Architecture`, CURRENT_USER() AS `Signed in as`, UTC_TIMESTAMP() AS `Server time`", true),
                new Query("Rights", "SELECT GRANTEE AS `User`, 'Server' AS `Scope`, GROUP_CONCAT(PRIVILEGE_TYPE ORDER BY PRIVILEGE_TYPE SEPARATOR ', ') AS `Rights` FROM information_schema.USER_PRIVILEGES GROUP BY GRANTEE UNION ALL SELECT GRANTEE, TABLE_SCHEMA, GROUP_CONCAT(PRIVILEGE_TYPE ORDER BY PRIVILEGE_TYPE SEPARATOR ', ') FROM information_schema.SCHEMA_PRIVILEGES GROUP BY GRANTEE, TABLE_SCHEMA"),
                new Query("All schemas", "SELECT s.SCHEMA_NAME AS `Schema`, s.DEFAULT_CHARACTER_SET_NAME AS `Character set`, s.DEFAULT_COLLATION_NAME AS `Collation`, COUNT(t.TABLE_NAME) AS `Tables`, SUM(t.TABLE_ROWS) AS `Rows (estimate)`, SUM(t.DATA_LENGTH) AS `Data size#ByteSize`, SUM(t.INDEX_LENGTH) AS `Index size#ByteSize` FROM information_schema.SCHEMATA s LEFT JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = s.SCHEMA_NAME GROUP BY s.SCHEMA_NAME, s.DEFAULT_CHARACTER_SET_NAME, s.DEFAULT_COLLATION_NAME ORDER BY s.SCHEMA_NAME", View: "Schema", ViewSchema: true),
                new Query("Engines", "SELECT ENGINE AS `Engine`, SUPPORT AS `Support`, TRANSACTIONS AS `Transactions`, XA AS `XA`, SAVEPOINTS AS `Save points`, COMMENT AS `Comment` FROM information_schema.ENGINES ORDER BY ENGINE"),
                new Query("Variables", "SHOW GLOBAL VARIABLES"),
            ],
            //  Server statistics
            [
                new Query("Sessions", "SELECT ID AS `Id`, USER AS `User`, HOST AS `Host`, DB AS `Schema`, COMMAND AS `Command`, TIME AS `Time#Number;0;{0} s`, STATE AS `State` FROM information_schema.PROCESSLIST ORDER BY TIME DESC", false, "The sessions that this user may see. The running statements are not shown, they can contain personal data."),
                new Query("Users", "SELECT USER AS `User`, HOST AS `Host`, CURRENT_CONNECTIONS AS `Now`, TOTAL_CONNECTIONS AS `Total` FROM performance_schema.accounts WHERE USER IS NOT NULL ORDER BY CURRENT_CONNECTIONS DESC, TOTAL_CONNECTIONS DESC"),
                new Query("Waits", "SELECT EVENT_NAME AS `Event`, COUNT_STAR AS `Count`, SUM_TIMER_WAIT / 1e9 AS `Total time#Number;1;{0} ms`, AVG_TIMER_WAIT / 1e9 AS `Average time#Number;4;{0} ms`, MAX_TIMER_WAIT / 1e9 AS `Longest time#Number;1;{0} ms` FROM performance_schema.events_waits_summary_global_by_event_name WHERE COUNT_STAR > 0 AND EVENT_NAME <> 'idle' ORDER BY SUM_TIMER_WAIT DESC LIMIT 50", false, "What the whole server waited for the most."),
                new Query("Memory", "SELECT EVENT_NAME AS `Area`, CURRENT_NUMBER_OF_BYTES_USED AS `Used#ByteSize`, HIGH_NUMBER_OF_BYTES_USED AS `Highest#ByteSize`, CURRENT_COUNT_USED AS `Allocations` FROM performance_schema.memory_summary_global_by_event_name WHERE CURRENT_NUMBER_OF_BYTES_USED > 0 ORDER BY CURRENT_NUMBER_OF_BYTES_USED DESC LIMIT 50"),
                new Query("Counters", "SHOW GLOBAL STATUS"),
            ],
            //  Schema info
            [
                new Query("Foreign keys", MySqlForeignKeys + " k.TABLE_SCHEMA = @schema" + MySqlForeignKeysEnd, View: "Table"),
                new Query("Triggers", "SELECT TRIGGER_NAME AS `Name`, EVENT_OBJECT_TABLE AS `Table`, ACTION_TIMING AS `Timing`, EVENT_MANIPULATION AS `Event`, CREATED AS `Created` FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @schema ORDER BY TRIGGER_NAME", View: "Table"),
                new Query("Routines", "SELECT ROUTINE_NAME AS `Name`, ROUTINE_TYPE AS `Kind`, DTD_IDENTIFIER AS `Returns`, IS_DETERMINISTIC AS `Deterministic`, SQL_DATA_ACCESS AS `Data access`, CREATED AS `Created`, LAST_ALTERED AS `Changed`, ROUTINE_COMMENT AS `Comment` FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @schema ORDER BY ROUTINE_NAME"),
                new Query("Events", "SELECT EVENT_NAME AS `Name`, STATUS AS `Status`, EVENT_TYPE AS `Kind`, INTERVAL_VALUE AS `Interval`, INTERVAL_FIELD AS `Interval unit`, LAST_EXECUTED AS `Last run` FROM information_schema.EVENTS WHERE EVENT_SCHEMA = @schema ORDER BY EVENT_NAME"),
            ],
            //  Schema statistics
            [
                new Query("Slow statements", MySqlDigests + " ORDER BY SUM_TIMER_WAIT DESC LIMIT 200", false, "The 200 statements that used the most time since the server started (or the statistics were reset), from all clients. Values are replaced with ?."),
                new Query("Table use", MySqlTableIo + " ORDER BY SUM_TIMER_WAIT DESC", false, "Since the server started.", View: "Table"),
                new Query("Index use", MySqlIndexIo + " ORDER BY SUM_TIMER_WAIT DESC", false, "Since the server started. An index without row operations was not used.", View: "Table"),
            ],
            //  Table info
            [
                new Query("Foreign keys", MySqlForeignKeys + " k.TABLE_SCHEMA = @schema AND k.TABLE_NAME = @table" + MySqlForeignKeysEnd, View: "Referenced table"),
                new Query("Referenced by", MySqlForeignKeys + " k.REFERENCED_TABLE_SCHEMA = @schema AND k.REFERENCED_TABLE_NAME = @table" + MySqlForeignKeysEnd, View: "Table"),
                new Query("Checks", "SELECT c.CONSTRAINT_NAME AS `Name`, c.CHECK_CLAUSE AS `Condition` FROM information_schema.CHECK_CONSTRAINTS c JOIN information_schema.TABLE_CONSTRAINTS t ON t.CONSTRAINT_SCHEMA = c.CONSTRAINT_SCHEMA AND t.CONSTRAINT_NAME = c.CONSTRAINT_NAME WHERE t.TABLE_SCHEMA = @schema AND t.TABLE_NAME = @table"),
                new Query("Triggers", "SELECT TRIGGER_NAME AS `Name`, ACTION_TIMING AS `Timing`, EVENT_MANIPULATION AS `Event`, ACTION_STATEMENT AS `Statement`, CREATED AS `Created` FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_SCHEMA = @schema AND EVENT_OBJECT_TABLE = @table ORDER BY ACTION_ORDER"),
                new Query("View", "SELECT CHECK_OPTION AS `Check option`, IS_UPDATABLE AS `Can be updated`, SECURITY_TYPE AS `Security`, CHARACTER_SET_CLIENT AS `Character set`, COLLATION_CONNECTION AS `Collation` FROM information_schema.VIEWS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table", true),
            ],
            //  Table statistics
            [
                new Query("Storage", "SELECT ENGINE AS `Engine`, ROW_FORMAT AS `Row format`, TABLE_ROWS AS `Rows (estimate)`, AVG_ROW_LENGTH AS `Average row size#ByteSize`, DATA_LENGTH AS `Data size#ByteSize`, INDEX_LENGTH AS `Index size#ByteSize`, DATA_FREE AS `Free space#ByteSize`, AUTO_INCREMENT AS `Next auto increment`, CREATE_TIME AS `Created`, UPDATE_TIME AS `Last change` FROM information_schema.TABLES WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table", true, "Sizes and rows are the server's estimates. The time of the last change is lost when the server restarts."),
                new Query("Index values", "SELECT INDEX_NAME AS `Index`, SEQ_IN_INDEX AS `Position`, COLUMN_NAME AS `Column`, CARDINALITY AS `Distinct values (estimate)` FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY INDEX_NAME, SEQ_IN_INDEX", false, "Distinct values of the columns up to and including the position."),
                new Query("Index sizes", "SELECT index_name AS `Index`, stat_value * @@innodb_page_size AS `Size#ByteSize`, last_update AS `Updated` FROM mysql.innodb_index_stats WHERE LOWER(database_name) = LOWER(@schema) AND LOWER(table_name) = LOWER(@table) AND stat_name = 'size' ORDER BY stat_value DESC"),
                new Query("Use of the table", MySqlTableIo + " AND LOWER(OBJECT_NAME) = LOWER(@table)", true, "Since the server started."),
                new Query("Index use", MySqlIndexIo + " AND LOWER(OBJECT_NAME) = LOWER(@table) ORDER BY SUM_TIMER_WAIT DESC", false, "Since the server started. An index without row operations was not used."),
                new Query("Slow statements", MySqlDigests + " AND LOWER(DIGEST_TEXT) LIKE CONCAT('%`', LOWER(@table), '`%') ORDER BY SUM_TIMER_WAIT DESC LIMIT 100", false, "The 100 statements that mention the table and used the most time since the server started, from all clients. Values are replaced with ?."),
            ]);

        #endregion//MySql, MariaDB

        #region PostgreSql

        const String PgTable = "(SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table)";

        static readonly Set PostgreSql = new Set(
            //  Server info
            [
                new Query("Server", "SELECT version() AS \"Version\", current_database()::text AS \"Database\", current_user::text AS \"Signed in as\", pg_postmaster_start_time() AS \"Started\", pg_database_size(current_database()) AS \"Database size#ByteSize\"", true),
                new Query("Extensions", "SELECT extname::text AS \"Name\", extversion AS \"Version\" FROM pg_extension ORDER BY 1"),
                new Query("Databases", "SELECT datname::text AS \"Name\", pg_encoding_to_char(encoding)::text AS \"Encoding\", datcollate::text AS \"Collation\" FROM pg_database ORDER BY 1"),
                new Query("Variables", "SELECT name AS \"Name\", setting AS \"Value\", unit AS \"Unit\", category AS \"Category\", short_desc AS \"Description\" FROM pg_settings ORDER BY name"),
            ],
            //  Server statistics
            [
                new Query("Database", "SELECT numbackends AS \"Connections\", xact_commit AS \"Commits\", xact_rollback AS \"Rollbacks\", 100.0 * blks_hit / NULLIF(blks_hit + blks_read, 0) AS \"Cache hits#Number;2;{0} %\", tup_returned AS \"Rows read\", tup_inserted AS \"Rows inserted\", tup_updated AS \"Rows updated\", tup_deleted AS \"Rows deleted\", deadlocks AS \"Deadlocks\", temp_bytes AS \"Temporary files#ByteSize\", stats_reset AS \"Counted since\" FROM pg_stat_database WHERE datname = current_database()", true),
                new Query("Sessions", "SELECT pid AS \"Id\", usename::text AS \"User\", client_addr::text AS \"Host\", application_name AS \"Application\", state AS \"State\", wait_event_type AS \"Waits for\", backend_start AS \"Connected\", state_change AS \"State since\" FROM pg_stat_activity WHERE datname = current_database() ORDER BY backend_start", false, "The running statements are not shown, they can contain personal data."),
            ],
            //  Schema info
            [
                new Query("Constraints", "SELECT c.conname::text AS \"Name\", c.conrelid::regclass::text AS \"Table\", pg_get_constraintdef(c.oid) AS \"Definition\" FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace WHERE n.nspname = @schema ORDER BY 2, 1", View: "Table"),
                new Query("Routines", "SELECT p.proname::text AS \"Name\", pg_get_function_arguments(p.oid) AS \"Arguments\", pg_get_function_result(p.oid) AS \"Returns\" FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema ORDER BY 1"),
            ],
            //  Schema statistics
            [
                new Query("Slow statements", "SELECT query AS \"Statement\", calls AS \"Count\", total_exec_time AS \"Total time#Number;1;{0} ms\", mean_exec_time AS \"Average time#Number;2;{0} ms\", max_exec_time AS \"Longest time#Number;1;{0} ms\", rows AS \"Rows\" FROM pg_stat_statements WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) ORDER BY total_exec_time DESC LIMIT 200"),
                new Query("Table use", "SELECT relname::text AS \"Table\", seq_scan AS \"Table scans\", idx_scan AS \"Index scans\", n_tup_ins AS \"Rows inserted\", n_tup_upd AS \"Rows updated\", n_tup_del AS \"Rows deleted\", n_live_tup AS \"Live rows\", n_dead_tup AS \"Dead rows\", last_autovacuum AS \"Last vacuum\", last_autoanalyze AS \"Last analyze\" FROM pg_stat_user_tables WHERE schemaname = @schema ORDER BY 1", View: "Table"),
                new Query("Index use", "SELECT relname::text AS \"Table\", indexrelname::text AS \"Index\", idx_scan AS \"Scans\", idx_tup_read AS \"Entries read\", pg_relation_size(indexrelid) AS \"Size#ByteSize\" FROM pg_stat_user_indexes WHERE schemaname = @schema ORDER BY 3 DESC", View: "Table"),
            ],
            //  Table info
            [
                new Query("Constraints", "SELECT conname::text AS \"Name\", pg_get_constraintdef(oid) AS \"Definition\" FROM pg_constraint WHERE conrelid = " + PgTable + " ORDER BY 1"),
                new Query("Referenced by", "SELECT conname::text AS \"Name\", conrelid::regclass::text AS \"Table\", pg_get_constraintdef(oid) AS \"Definition\" FROM pg_constraint WHERE contype = 'f' AND confrelid = " + PgTable + " ORDER BY 2, 1", View: "Table"),
                new Query("Triggers", "SELECT tgname::text AS \"Name\", pg_get_triggerdef(oid) AS \"Definition\" FROM pg_trigger WHERE NOT tgisinternal AND tgrelid = " + PgTable + " ORDER BY 1"),
            ],
            //  Table statistics
            [
                new Query("Storage", "SELECT pg_total_relation_size(t.oid) AS \"Total size#ByteSize\", pg_relation_size(t.oid) AS \"Data size#ByteSize\", pg_indexes_size(t.oid) AS \"Index size#ByteSize\" FROM " + PgTable + " t", true),
                new Query("Use of the table", "SELECT seq_scan AS \"Table scans\", idx_scan AS \"Index scans\", n_tup_ins AS \"Rows inserted\", n_tup_upd AS \"Rows updated\", n_tup_del AS \"Rows deleted\", n_live_tup AS \"Live rows\", n_dead_tup AS \"Dead rows\", last_vacuum AS \"Last manual vacuum\", last_autovacuum AS \"Last vacuum\", last_autoanalyze AS \"Last analyze\" FROM pg_stat_user_tables WHERE schemaname = @schema AND relname = @table", true),
                new Query("Index use", "SELECT indexrelname::text AS \"Index\", idx_scan AS \"Scans\", idx_tup_read AS \"Entries read\", pg_relation_size(indexrelid) AS \"Size#ByteSize\" FROM pg_stat_user_indexes WHERE schemaname = @schema AND relname = @table ORDER BY 2 DESC"),
            ]);

        #endregion//PostgreSql

        #region SQL Server

        const String MsTable = "OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@table))";

        static readonly Set MsSql = new Set(
            //  Server info
            [
                new Query("Server", "SELECT CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS [Host name], CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS [Version], CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS [Edition], DB_NAME() AS [Database], SUSER_SNAME() AS [Signed in as], SYSUTCDATETIME() AS [Server time]", true),
                new Query("Files", "SELECT name AS [Name], type_desc AS [Kind], CAST(size AS bigint) * 8192 AS [Size#ByteSize] FROM sys.database_files"),
                new Query("Variables", "SELECT name AS [Name], CAST(value_in_use AS nvarchar(256)) AS [Value], description AS [Description] FROM sys.configurations ORDER BY name"),
            ],
            //  Server statistics
            [
                new Query("Sessions", "SELECT session_id AS [Id], login_name AS [User], host_name AS [Host], program_name AS [Application], status AS [State], cpu_time AS [Processor time#Number;0;{0} ms], reads AS [Reads], writes AS [Writes], login_time AS [Connected] FROM sys.dm_exec_sessions WHERE is_user_process = 1", false, "The running statements are not shown, they can contain personal data."),
                new Query("Waits", "SELECT TOP 50 wait_type AS [Event], waiting_tasks_count AS [Count], wait_time_ms AS [Total time#Number;0;{0} ms], max_wait_time_ms AS [Longest time#Number;0;{0} ms] FROM sys.dm_os_wait_stats WHERE waiting_tasks_count > 0 ORDER BY wait_time_ms DESC"),
            ],
            //  Schema info
            [
                new Query("Foreign keys", "SELECT f.name AS [Name], OBJECT_NAME(f.parent_object_id) AS [Table], OBJECT_NAME(f.referenced_object_id) AS [Referenced table], f.update_referential_action_desc AS [On update], f.delete_referential_action_desc AS [On delete] FROM sys.foreign_keys f WHERE SCHEMA_NAME(f.schema_id) = @schema ORDER BY 2, 1", View: "Table"),
                new Query("Routines", "SELECT name AS [Name], type_desc AS [Kind], create_date AS [Created], modify_date AS [Changed] FROM sys.objects WHERE type IN ('P', 'FN', 'IF', 'TF') AND SCHEMA_NAME(schema_id) = @schema ORDER BY 1"),
            ],
            //  Schema statistics
            [
                new Query("Index use", "SELECT OBJECT_NAME(i.object_id) AS [Table], i.name AS [Index], u.user_seeks AS [Seeks], u.user_scans AS [Scans], u.user_lookups AS [Lookups], u.user_updates AS [Updates] FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id LEFT JOIN sys.dm_db_index_usage_stats u ON u.object_id = i.object_id AND u.index_id = i.index_id AND u.database_id = DB_ID() WHERE SCHEMA_NAME(t.schema_id) = @schema ORDER BY 1, 2", View: "Table"),
            ],
            //  Table info
            [
                new Query("Foreign keys", "SELECT name AS [Name], OBJECT_NAME(referenced_object_id) AS [Referenced table], update_referential_action_desc AS [On update], delete_referential_action_desc AS [On delete] FROM sys.foreign_keys WHERE parent_object_id = " + MsTable, View: "Referenced table"),
                new Query("Referenced by", "SELECT name AS [Name], OBJECT_NAME(parent_object_id) AS [Table], update_referential_action_desc AS [On update], delete_referential_action_desc AS [On delete] FROM sys.foreign_keys WHERE referenced_object_id = " + MsTable, View: "Table"),
                new Query("Checks", "SELECT name AS [Name], definition AS [Condition] FROM sys.check_constraints WHERE parent_object_id = " + MsTable),
                new Query("Triggers", "SELECT name AS [Name], is_disabled AS [Disabled], create_date AS [Created], OBJECT_DEFINITION(object_id) AS [Definition] FROM sys.triggers WHERE parent_id = " + MsTable),
            ],
            //  Table statistics
            [
                new Query("Storage", "SELECT i.name AS [Index], i.type_desc AS [Kind], SUM(p.row_count) AS [Rows], SUM(p.used_page_count) * 8192 AS [Used#ByteSize], SUM(p.reserved_page_count) * 8192 AS [Reserved#ByteSize] FROM sys.dm_db_partition_stats p JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id WHERE p.object_id = " + MsTable + " GROUP BY i.name, i.type_desc"),
                new Query("Index use", "SELECT i.name AS [Index], u.user_seeks AS [Seeks], u.user_scans AS [Scans], u.user_lookups AS [Lookups], u.user_updates AS [Updates], u.last_user_seek AS [Last seek], u.last_user_scan AS [Last scan], u.last_user_update AS [Last update] FROM sys.indexes i LEFT JOIN sys.dm_db_index_usage_stats u ON u.object_id = i.object_id AND u.index_id = i.index_id AND u.database_id = DB_ID() WHERE i.object_id = " + MsTable),
            ]);

        #endregion//SQL Server

        #region SQLite

        static readonly Set Sqlite = new Set(
            //  Server info
            [
                new Query("Database file", "SELECT sqlite_version() AS \"Version\", (SELECT page_count FROM pragma_page_count) * (SELECT page_size FROM pragma_page_size) AS \"Size#ByteSize\", (SELECT freelist_count FROM pragma_freelist_count) * (SELECT page_size FROM pragma_page_size) AS \"Free space#ByteSize\", (SELECT page_size FROM pragma_page_size) AS \"Page size\", (SELECT journal_mode FROM pragma_journal_mode) AS \"Journal\", (SELECT encoding FROM pragma_encoding) AS \"Encoding\", (SELECT user_version FROM pragma_user_version) AS \"User version\"", true),
                new Query("Compile options", "SELECT compile_options AS \"Option\" FROM pragma_compile_options"),
            ],
            /* server statistics */ [],
            //  Schema info
            [
                new Query("Triggers", "SELECT name AS \"Name\", tbl_name AS \"Table\", sql AS \"Definition\" FROM sqlite_master WHERE type = 'trigger' ORDER BY name", View: "Table"),
            ],
            /* schema statistics */ [],
            //  Table info
            [
                new Query("Foreign keys", "SELECT id AS \"Id\", \"from\" AS \"Column\", \"table\" AS \"Referenced table\", \"to\" AS \"Referenced column\", on_update AS \"On update\", on_delete AS \"On delete\" FROM pragma_foreign_key_list(@table)", View: "Referenced table"),
                new Query("Triggers", "SELECT name AS \"Name\", sql AS \"Definition\" FROM sqlite_master WHERE type = 'trigger' AND tbl_name = @table ORDER BY name"),
            ],
            /* table statistics */ []);

        #endregion//SQLite
    }
}
