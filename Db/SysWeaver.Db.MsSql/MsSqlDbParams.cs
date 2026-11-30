using System;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// SQL Server parameters.
    /// </summary>
    /// <remarks>
    /// <see cref="DbParams.Server"/>: "host", "host,port", "host\instance", "." / "(local)" (shared memory), "np:\.\pipe\..." (named pipes).
    /// Without a user / CredFile the connection uses Windows integrated security (no credential in configs).
    /// <see cref="DbParams.Database"/> (or Schema) is the database, <see cref="DbParams.Schema"/> the schema inside it (dbo when not set).
    /// </remarks>
    public class MsSqlDbParams : DbParams
    {
        public MsSqlDbParams()
        {
            Provider = "MsSql";
            Port = 0;
        }

        /// <summary>
        /// Collation of case sensitive text columns of NEW tables. Null = from DbParams.TextOrder: CodePoint -> Latin1_General_100_BIN2_UTF8 (UTF-8,
        /// code point order: the same order as MySql utf8mb4_0900_bin / PostgreSql "C"), Database -> the database default collation.
        /// </summary>
        public String TextCollation { get; set; }

        /// <summary>
        /// Collation of [DbText(CaseInsensitive)] columns. Default Latin1_General_100_CI_AS_SC_UTF8 (case insensitive, accent sensitive,
        /// supplementary character aware, UTF-8).
        /// </summary>
        public String CaseInsensitiveCollation { get; set; } = MsSqlTypes.CaseInsensitiveCollation;

        /// <summary>
        /// Trust the server certificate without validation (local development servers with self signed certificates). Default: true unless
        /// DbParams.TlsMode is VerifyCA / VerifyFull.
        /// </summary>
        public bool? TrustServerCertificate { get; set; }

        /// <summary>
        /// Force Windows integrated security (Integrated Security=True) even when a user is configured. Null = integrated when no user / CredFile.
        /// </summary>
        public bool? IntegratedSecurity { get; set; }

        /// <summary>
        /// Filegroups to spread partitions over (the SQL Server equivalent of MySql DATA DIRECTORY / PostgreSql tablespaces), must exist.
        /// Null = every partition on [PRIMARY].
        /// </summary>
        public String[] Filegroups { get; set; }

        /// <summary>
        /// Credential masked description, safe for logging (DbParams.ToText plus the SQL Server settings)
        /// </summary>
        public override String ToText() => String.Concat(base.ToText(), ", textCollation: ", TextCollation ?? (TextOrder == DbTextOrder.CodePoint ? MsSqlTypes.CodePointCollation : "database default"),
            ", ciCollation: ", CaseInsensitiveCollation ?? "none", Filegroups == null || Filegroups.Length == 0 ? "" : String.Concat(", filegroups: ", String.Join('/', Filegroups)),
            IntegratedSecurity == true ? ", integrated security" : "");
    }
}
