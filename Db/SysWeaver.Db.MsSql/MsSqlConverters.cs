using System;

namespace SysWeaver.Db.MsSql
{
    /// <summary>
    /// Value converters of the SQL Server provider for ADOPTED columns: an existing table whose column type differs from what the dialect
    /// writes for the member (the core binds the converter to the column when it adopts the table). Npgsql reads / writes everything the
    /// dialect creates natively, so a new table never needs one.
    /// </summary>
    public static class MsSqlConverters
    {
        /// <summary>
        /// The converter for a member of CLR type <paramref name="clrType"/> stored in a column of type <paramref name="type"/>, null = none needed.
        /// Handles the adoption cases of SQL Server: a Guid stored as text / varchar(36) / char(36) (lower case hyphenated "D" format).
        /// </summary>
        public static IDbValueConverter For(Type clrType, in DbColumnType type)
        {
            var t = Nullable.GetUnderlyingType(clrType) ?? clrType;
            if (t == typeof(Guid))
            {
                var k = type.Kind;
                if (k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text)
                    return GuidText.Instance;
                if (k == DbTypeKind.Blob || k == DbTypeKind.Binary || k == DbTypeKind.FixedBinary)
                    return GuidBytes.Instance;
            }
            return null;
        }

        /// <summary>
        /// A Guid in a binary(16) column (adopted, ex: migrated from a MySql BINARY(16)): the 16 bytes in RFC 4122 big endian order, the bytes
        /// of the uuid type and of MySql UUID_TO_BIN(x); any other length throws
        /// </summary>
        public sealed class GuidBytes : DbValueConverter<Guid, byte[]>
        {
            /// <summary>
            /// The shared instance (stateless)
            /// </summary>
            public static readonly GuidBytes Instance = new();

            /// <summary>
            /// binary
            /// </summary>
            public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.Blob);

            /// <summary>
            /// RFC 4122 big endian bytes
            /// </summary>
            public override byte[] ToProvider(Guid value) => value.ToByteArray(true);

            /// <summary>
            /// 16 bytes, big endian
            /// </summary>
            public override Guid FromProvider(byte[] value)
            {
                if (value == null || value.Length != 16)
                    throw new DbValidationException(String.Concat("A binary guid must have 16 bytes, got ", value?.Length.ToString() ?? "none"), DbValidationRule.Conversion, null, null);
                return new Guid(value, true);
            }

#if DEBUG
            /// <summary>
            /// Debug only: what the converter does
            /// </summary>
            public override String ToString() => "SQL Server Guid <-> binary(16) converter (adopted binary columns, big endian like MySql UUID_TO_BIN)";
#endif//DEBUG
        }

        /// <summary>
        /// A Guid in a text column, as the 36 character lower case hyphenated text (what uuid::text shows, so the text sorts and compares like the uuid)
        /// </summary>
        public sealed class GuidText : DbValueConverter<Guid, String>
        {
            /// <summary>
            /// The shared instance (stateless)
            /// </summary>
            public static readonly GuidText Instance = new();

            /// <summary>
            /// String(36), the length of the "D" format
            /// </summary>
            public override DbColumnType ColumnType => new DbColumnType(DbTypeKind.String, 36);

            /// <summary>
            /// Lower case "D" format
            /// </summary>
            public override String ToProvider(Guid value) => value.ToString("D");

            /// <summary>
            /// Any format Guid.Parse accepts, the empty text is Guid.Empty
            /// </summary>
            public override Guid FromProvider(String value)
            {
                if (String.IsNullOrEmpty(value))
                    return Guid.Empty;
                if (Guid.TryParse(value, out var g))
                    return g;
                throw new DbValidationException("A text guid column holds a value that isn't a guid", DbValidationRule.Conversion, null, null);
            }

#if DEBUG
            /// <summary>
            /// Debug only: what the converter does
            /// </summary>
            public override String ToString() => "SQL Server Guid <-> text converter (adopted text columns)";
#endif//DEBUG
        }
    }
}
