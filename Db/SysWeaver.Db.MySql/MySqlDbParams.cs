using System;

namespace SysWeaver.Db.MySql
{
    /// <summary>
    /// MySql / MariaDB parameters. The same property names work as DbParams.ProviderOptions keys (see MySqlDbProvider).
    /// </summary>
    public class MySqlDbParams : DbParams
    {
        public MySqlDbParams()
        {
            Provider = "MySql";
            Port = 3306;
            User = "root";
        }

        public String CharSet { get; set; } = "utf8mb4";

        /// <summary>
        /// Collations for NEW columns. null = resolved at init from the server flavor / version (so one config works on MySql and MariaDB):
        ///   case sensitive:   MySql 8 utf8mb4_0900_bin, MariaDB utf8mb4_nopad_bin  (NO PAD: 'a' and 'a ' are different, as on PostgreSql;
        ///                     utf8mb4_bin is PAD SPACE: 'a' = 'a ', a UNIQUE index rejects 'a ' and an upsert updates the 'a' row)
        ///   case insensitive: MySql 8 utf8mb4_0900_as_ci, MariaDB 10.10+ utf8mb4_uca1400_nopad_as_ci (NO PAD; older MariaDB: CI columns are refused with DbDefinitionException)
        ///   ascii:            ascii_bin (PAD SPACE, no NO PAD ascii collation exists: Ascii members are rejected on write when they end with a space:
        ///                     DbValidationException, Rule Charset)
        /// Existing columns keep their collation (adopted); PAD SPACE and accent insensitive collations are reported as Lossy.
        /// </summary>
        public String CharSetCollate { get; set; }

        /// <summary>
        /// Collation for [DbText(CaseInsensitive)] in NEW tables: case insensitive but accent SENSITIVE, the same semantics as the PostgreSql ICU
        /// "und-u-ks-level2" collation, so uniqueness / comparisons / upserts agree across providers. MariaDB: utf8mb4_uca1400_nopad_as_ci (10.10+, NO PAD like the case sensitive collations).
        /// Existing columns (ex: utf8mb4_unicode_ci, accent insensitive) are adopted as they are, the report notes the different semantics (Lossy).
        /// </summary>
        public String CharSetCollateCI { get; set; }

        /// <summary>
        /// Collation for [DbText(Ascii)] columns
        /// </summary>
        public String CharSetAsciiCollate { get; set; } = "ascii_bin";
        public String CharSetAsciiCollateCI { get; set; } = "ascii_general_ci";

        /// <summary>
        /// Default partition locations (DATA DIRECTORY) for partitioned tables.
        /// Per table override: DbTableOptions.PartitionLocations.
        /// </summary>
        public String[] Partitions { get; set; }

        /// <summary>
        /// The native bulk loader (LOAD DATA LOCAL INFILE, MySqlBulkCopy) for big imports without identities (DbBulkStrategy.Auto from 20000 rows, Native).
        /// null (default) = on, except with TlsMode "VerifyCA" / "VerifyFull"; true = on, false = off. Needs local_infile=ON on the server, else multi
        /// row inserts are used.
        /// </summary>
        /// <remarks>
        /// The connector only answers a server's request for a client file when it verified the server's certificate (never for a file name otherwise,
        /// tested): that is why the verifying TLS modes don't turn it on by themselves (a trusted server, or SQL injected into raw statements, could read files
        /// of the client). Against multi row inserts: about half the time at 100000 rows, about ten times the allocations (90 B per row); one
        /// OnProgress call at the end and no statement in the diagnostics.
        /// </remarks>
        public bool? AllowBulkLoad { get; set; }

        /// <summary>
        /// The server's RSA public key (PEM) for logins without TLS: only this key is trusted, it is never asked from the server
        /// </summary>
        public String ServerRSAPublicKeyFile { get; set; }

        /// <summary>
        /// Ask the server for its RSA public key when a login needs it. Always on with TlsMode "None" and no ServerRSAPublicKeyFile: otherwise (not on loopback)
        /// the first login after a server start fails (caching_sha2_password). Whoever can impersonate the server on the network can read the password then:
        /// use ServerRSAPublicKeyFile or TLS outside a closed network.
        /// </summary>
        public bool AllowPublicKeyRetrieval { get; set; }

        // The connection string is built by MySqlDbProvider.BuildConnectionString(p, withSchema) from any DbParams (these properties, or the
        // same names in DbParams.ProviderOptions when the config loads a plain DbParams).

        /// <summary>
        /// Credential masked description, safe for logging (DbParams.ToText plus the MySql settings that differ from the defaults): never the
        /// password, never the content of the credentials file
        /// </summary>
        public override String ToText()
        {
            var sb = new System.Text.StringBuilder(base.ToText());
            if (!String.Equals(CharSet, "utf8mb4", StringComparison.OrdinalIgnoreCase))
                sb.Append(", CharSet=").Append(CharSet);
            if (CharSetCollate != null)
                sb.Append(", Collate=").Append(CharSetCollate);
            if (CharSetCollateCI != null)
                sb.Append(", CollateCI=").Append(CharSetCollateCI);
            if (AllowBulkLoad.HasValue)
                sb.Append(AllowBulkLoad.Value ? ", AllowBulkLoad" : ", AllowBulkLoad=false");
            if (Partitions != null && Partitions.Length > 0)
                sb.Append(", Partitions=").Append(Partitions.Length);
            if (ServerRSAPublicKeyFile != null)
                sb.Append(", ServerRSAPublicKeyFile=").Append(ServerRSAPublicKeyFile.ToFilename());
            if (AllowPublicKeyRetrieval)
                sb.Append(", AllowPublicKeyRetrieval");
            return sb.ToString();
        }
    }
}
