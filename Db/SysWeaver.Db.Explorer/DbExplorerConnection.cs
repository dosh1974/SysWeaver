using System;

namespace SysWeaver.Db.Explorer
{
    /// <summary>
    /// A database server, with the connections of the services to it.
    /// </summary>
    public sealed class DbExplorerServer
    {
        /// <summary>
        /// The id of the server, used in the other apis.
        /// </summary>
        public String Id;

        /// <summary>
        /// The name: host and port (or the file).
        /// </summary>
        public String Name;

        /// <summary>
        /// The database provider, ex: "MySql".
        /// </summary>
        public String Provider;

        /// <summary>
        /// The connections, one per service that uses the server.
        /// </summary>
        public DbExplorerConnection[] Connections;

        /// <summary>
        /// Every schema that can be seen: the ones that the connections use first, then the others, the server's own last.
        /// PostgreSql, SQL Server: the schemas in the databases that the connections use.
        /// </summary>
        public DbExplorerSchema[] Schemas;

        /// <summary>
        /// True if the schemas could not be read from the server, then <see cref="Schemas"/> only has the ones that the connections use.
        /// </summary>
        public bool SchemasFailed;
    }

    /// <summary>
    /// A schema on a server.
    /// </summary>
    public sealed class DbExplorerSchema
    {
        /// <summary>
        /// The id of the schema, used in the other apis: the id of the first connection that uses it, or "connection id/schema name" if none does
        /// (the schema is read with the user of that connection).
        /// </summary>
        public String Id;

        /// <summary>
        /// The name.
        /// </summary>
        public String Name;

        /// <summary>
        /// True if a connection uses the schema.
        /// </summary>
        public bool Used;

        /// <summary>
        /// True if the schema is the server's own, ex: "information_schema".
        /// </summary>
        public bool System;
    }

    /// <summary>
    /// A database connection that can be explored (the database of a service).
    /// </summary>
    public sealed class DbExplorerConnection
    {
        /// <summary>
        /// The id of the connection, used in the other apis.
        /// </summary>
        public String Id;

        /// <summary>
        /// The name of the service that uses the database.
        /// </summary>
        public String Name;

        /// <summary>
        /// The full type name of the service.
        /// </summary>
        public String Service;

        /// <summary>
        /// The database provider, ex: "MySql".
        /// </summary>
        public String Provider;

        /// <summary>
        /// The schema that is explored.
        /// </summary>
        public String Schema;

        /// <summary>
        /// The id of the schema, see <see cref="DbExplorerSchema"/>.
        /// </summary>
        public String SchemaId;
    }

    /// <summary>
    /// A table (or view) in an explored schema.
    /// </summary>
    public sealed class DbExplorerTable
    {
        /// <summary>
        /// The name of the table.
        /// </summary>
        public String Name;

        /// <summary>
        /// The kind of table, ex: "Table" or "View".
        /// </summary>
        public String Kind;

        /// <summary>
        /// The comment of the table (if any).
        /// </summary>
        public String Comment;

        /// <summary>
        /// The estimated number of rows (from the catalog, not counted), null if unknown.
        /// </summary>
        public long? Rows;
    }
}
