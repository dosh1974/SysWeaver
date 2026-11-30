using System;

namespace SysWeaver.Db.PostgreSql
{
    /// <summary>
    /// PostgreSql parameters.
    /// </summary>
    public class PostgreSqlDbParams : DbParams
    {
        /// <summary>
        /// Collation for case sensitive text columns of NEW tables. Default "C" = code point order, the same ORDER BY / keyset paging as MySql
        /// (utf8mb4_0900_bin). null = the database default (ex: en_US sorts "a" before "B": ordering differs from MySql). "C" gives code point order (same ORDER BY as
        /// MySql utf8mb4_0900_bin), the database default (ex: en_US) sorts "a" before "B".
        /// </summary>
        public String TextCollation { get; set; }       // null = from DbParams.TextOrder (CodePoint -> "C"); set only to force a specific collation

        public PostgreSqlDbParams()
        {
            Provider = "PostgreSql";
            Port = 5432;
            User = "postgres";
        }

        /// <summary>
        /// ICU collation used for [DbText(CaseInsensitive)] columns (a nondeterministic collation created once per database if missing:
        /// CREATE COLLATION IF NOT EXISTS ci (provider = icu, locale = 'und-u-ks-level2', deterministic = false)).
        /// Note: LIKE / StartsWith on nondeterministic collations needs PG 18+: rejected with DbTranslationException on older servers (never rewritten to ILIKE,
        /// whose case folding differs from the collation).
        /// </summary>
        public String CaseInsensitiveCollation { get; set; } = "ci";

        /// <summary>
        /// Tablespaces to spread partitions over (the PostgreSql equivalent of MySql DATA DIRECTORY), must exist.
        /// </summary>
        public String[] Tablespaces { get; set; }

        /// <summary>
        /// Auto prepare statements used at least this many times (Npgsql "Max Auto Prepare" / "Auto Prepare Min Usages"), 0 = off.
        /// The core keeps statement texts stable, so automatic preparation pays off.
        /// </summary>
        public int AutoPrepareMinUsages { get; set; } = 3;
        public int MaxAutoPrepare { get; set; } = 256;

        // The connection string is built by PostgreSqlDbProvider.BuildConnectionString(p, withSchema) from any DbParams (these properties, or
        // the same names in DbParams.ProviderOptions when the config loads a plain DbParams).

        /// <summary>
        /// Credential masked description, safe for logging (DbParams.ToText plus the PostgreSql settings)
        /// </summary>
        public override String ToText() => String.Concat(base.ToText(), ", textCollation: ", TextCollation ?? (TextOrder == DbTextOrder.CodePoint ? "C" : "database default"),
            ", ciCollation: ", CaseInsensitiveCollation ?? "none", Tablespaces == null || Tablespaces.Length == 0 ? "" : String.Concat(", tablespaces: ", String.Join('/', Tablespaces)),
            ", autoPrepare: ", AutoPrepareMinUsages > 0 && MaxAutoPrepare > 0 ? String.Concat(AutoPrepareMinUsages.ToString(), "x/", MaxAutoPrepare.ToString()) : "off");
    }
}
