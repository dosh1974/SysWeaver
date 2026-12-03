using System;
using System.Collections.Generic;

namespace SysWeaver.Db
{
    /// <summary>
    /// How one declared column maps onto its actual column (the compat matrix of _docs/03_Schema.md, "Mapping onto existing tables")
    /// </summary>
    internal readonly struct DbColumnAdoption
    {
        /// <summary>
        /// The worst of the type, nullability and charset results
        /// </summary>
        public readonly DbCompat Compat;
        /// <summary>
        /// The type comparison (Exact / Wider / Narrower / Collation / Different)
        /// </summary>
        public readonly DbTypeMatch Match;
        /// <summary>
        /// Compat of the type alone
        /// </summary>
        public readonly DbCompat TypeCompat;
        /// <summary>
        /// Compat of the nullability alone
        /// </summary>
        public readonly DbCompat NullCompat;
        /// <summary>
        /// Compat of the charset / collation alone
        /// </summary>
        public readonly DbCompat TextCompat;
        /// <summary>
        /// Statements must use the ACTUAL type (parameter types, conversions, validation), not the declared one
        /// </summary>
        public readonly bool UseActual;
        /// <summary>
        /// The column can't store every character (utf8mb3 / latin1 ...): the adopted type is marked Unicode = false
        /// </summary>
        public readonly bool NotUnicode;
        /// <summary>
        /// The column is an ASCII column (CHARACTER SET ascii) for a member that isn't declared [DbText(Ascii)]: the adopted type is marked
        /// Ascii (non ASCII values are rejected before the write, text functions convert the column before a utf8mb4 collation)
        /// </summary>
        public readonly bool AsciiOnly;
        /// <summary>
        /// Why the type is not Compatible (null when it is)
        /// </summary>
        public readonly String Note;
        /// <summary>
        /// The comparison rules (case sensitivity) of a text column differ from the declared ones (part of TextCompat; the rest of a Lossy
        /// TextCompat is the character set: NotUnicode)
        /// </summary>
        public readonly bool CollationDiffers;

        public DbColumnAdoption(DbCompat typeCompat, DbTypeMatch match, bool useActual, String note, DbCompat nullCompat, DbCompat textCompat, bool notUnicode, bool asciiOnly = false, bool collationDiffers = false)
        {
            CollationDiffers = collationDiffers;
            AsciiOnly = asciiOnly;
            TypeCompat = typeCompat;
            Match = match;
            UseActual = useActual;
            Note = note;
            NullCompat = nullCompat;
            TextCompat = textCompat;
            NotUnicode = notUnicode;
            Compat = Worst(Worst(typeCompat, nullCompat), textCompat);
        }

        public static DbCompat Worst(DbCompat a, DbCompat b) => a > b ? a : b;

#if DEBUG
        /// <summary>
        /// Debug only: the result and why
        /// </summary>
        public override String ToString() => String.Concat(Compat.ToString(), " (type ", TypeCompat.ToString(), " ", Match.ToString(), ", null ", NullCompat.ToString(), ", text ", TextCompat.ToString(), ")",
            UseActual ? " actual" : "", NotUnicode ? " not unicode" : "", Note == null ? "" : " " + Note);
#endif//DEBUG
    }


    /// <summary>
    /// The adoption rules: which actual column a member maps onto (names, [DbRenamedFrom]) and what the difference means for the code
    /// (DbCompat), plus the adopted definition statements are rendered from (actual names, types and nullability).
    /// </summary>
    internal static class DbAdoption
    {
        static bool IsInt(DbTypeKind k) => k >= DbTypeKind.Int8 && k <= DbTypeKind.UInt64;
        static bool IsText(DbTypeKind k) => k == DbTypeKind.String || k == DbTypeKind.FixedString || k == DbTypeKind.Text;
        static bool IsBinary(DbTypeKind k) => k == DbTypeKind.Binary || k == DbTypeKind.FixedBinary || k == DbTypeKind.Blob;
        static bool IsTime(DbTypeKind k) => k == DbTypeKind.DateTime || k == DbTypeKind.LocalDateTime || k == DbTypeKind.DateTimeOffset;

        static bool Is(String custom, String what) => custom != null && custom.StartsWith(what, StringComparison.OrdinalIgnoreCase);

        static DbCompat ByMatch(DbTypeMatch m) => m switch
        {
            DbTypeMatch.Exact => DbCompat.Compatible,
            DbTypeMatch.Wider => DbCompat.Compatible,
            DbTypeMatch.Collation => DbCompat.Compatible,
            DbTypeMatch.Narrower => DbCompat.Lossy,
            _ => DbCompat.Incompatible,
        };

        /// <summary>
        /// The time precision of a DateTime column (0 when the dialect left it at the default, which is 6 for the layer's own columns)
        /// </summary>
        static int Precision(in DbColumnType t) => t.Precision == 0 ? 6 : t.Precision;

        static bool HasConverter(DbMember m) => m.Converter != null || Attribute.IsDefined(m.Info, typeof(DbConverterAttribute), true);

        /// <summary>
        /// The enum labels of a MySql ENUM('a','b') column type text (null if it isn't one)
        /// </summary>
        internal static List<String> EnumLabels(String custom)
        {
            if (custom == null)
                return null;
            var p = custom.IndexOf('(');
            var e = custom.LastIndexOf(')');
            if (p < 0 || e < p)
                return null;
            var l = new List<String>();
            var s = custom.AsSpan(p + 1, e - p - 1);
            var i = 0;
            while (i < s.Length)
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == ','))
                    ++i;
                if (i >= s.Length || s[i] != '\'')
                    break;
                ++i;
                var sb = new System.Text.StringBuilder();
                while (i < s.Length)
                {
                    if (s[i] == '\'')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i += 2;
                            continue;
                        }
                        ++i;
                        break;
                    }
                    sb.Append(s[i++]);
                }
                l.Add(sb.ToString());
            }
            return l;
        }

        /// <summary>
        /// The compat of a member type on an actual column type (without nullability / charset)
        /// </summary>
        public static DbCompat TypeCompat(DbColumnDef c, in DbColumnType actual, out DbTypeMatch match, out bool useActual, out String note)
        {
            var m = c.Member;
            var t = m.UnderlyingType;
            var d = c.Type;
            var a = actual;
            var ak = a.Kind;
            match = DbColumnType.Compare(d, a);
            useActual = false;
            note = null;
            var sameCustom = String.Equals(d.Custom, a.Custom, StringComparison.OrdinalIgnoreCase);
            // a ticks column (the stored form of a date / time member: [DbRoundtrip], SQLite) in any BIGINT column
            if (d.Kind == DbTypeKind.Int64 && ak == DbTypeKind.Int64 && DbRoundtrip.Form(t, d) == DbStoredForm.Ticks)
            {
                match = DbTypeMatch.Exact;
                return DbCompat.Compatible;
            }
            // a declared provider type ([DbType("...")]): compared as text after the reader's normalization
            if (d.Kind == DbTypeKind.Custom)
            {
                if (sameCustom || (ak != DbTypeKind.Custom && match != DbTypeMatch.Different))
                    return DbCompat.Compatible;
                note = "declared provider type differs";
                return DbCompat.Lossy;
            }
            if (m.Converter is IDbCodec)
            {
                // JSON text / compressed or serialized bytes: the stored form decides, not the member type
                if (d.Kind == DbTypeKind.Json)
                {
                    if (IsText(ak) || ak == DbTypeKind.Json)
                        return DbCompat.Compatible;
                    note = "a JSON document needs a JSON / text column";
                    return DbCompat.Incompatible;
                }
                return Bytes(d, ak, match, ref useActual, ref note);
            }
            if (match == DbTypeMatch.Exact && sameCustom && d.Text == a.Text && !IsText(ak))
                return DbCompat.Compatible;
            if (t == typeof(Guid))
            {
                if (ak == DbTypeKind.Guid)
                    return DbCompat.Compatible;
                if ((ak == DbTypeKind.FixedBinary || ak == DbTypeKind.Binary) && a.Length == 16)
                {
                    match = DbTypeMatch.Exact;
                    // the actual binary column decides the converter: a Guid column IS binary(16) on MySql (the same converter either
                    // way), but a uniqueidentifier / uuid server needs the binary layout converter for an adopted binary(16)
                    useActual = d.Kind != DbTypeKind.FixedBinary;
                    return DbCompat.Compatible;
                }
                if ((ak == DbTypeKind.FixedString || ak == DbTypeKind.String) && (a.Length == 36 || a.Length == 32))
                {
                    useActual = true;
                    return DbCompat.Compatible;
                }
                if (ak == DbTypeKind.Blob && (a.Length == 0 || a.Length >= 16))
                {
                    // PostgreSql bytea (no length: a value of another length fails the conversion when read)
                    useActual = true;
                    return DbCompat.Compatible;
                }
                note = "a Guid needs BINARY(16) / bytea / uuid or CHAR(36) / CHAR(32)";
                return DbCompat.Incompatible;
            }
            if (t == typeof(TimeSpan))
            {
                if (ak == DbTypeKind.Int64 || ak == DbTypeKind.TimeSpan)
                    return DbCompat.Compatible;
                if (ak == DbTypeKind.Time)
                {
                    useActual = true;
                    note = "TIME is limited to +-838 h";
                    return DbCompat.Lossy;
                }
                note = "a TimeSpan needs BIGINT ticks";
                return DbCompat.Incompatible;
            }
            if (t == typeof(bool))
            {
                if (ak == DbTypeKind.Bool)
                {
                    useActual = !sameCustom;
                    return DbCompat.Compatible;
                }
                if (ak == DbTypeKind.Int8 || ak == DbTypeKind.UInt8)
                {
                    // MySql BOOL is TINYINT(1): a plain TINYINT differs in the display width only (legacy tables, columns added by older tools):
                    // false / true are stored as 0 / 1 and read as value != 0, nothing is lost
                    useActual = true;
                    note = "an 8 bit integer column read as value != 0";
                    return DbCompat.Compatible;
                }
                if (IsInt(ak))
                {
                    useActual = true;
                    note = "an integer column read as value != 0";
                    return DbCompat.Lossy;
                }
                note = "a bool needs a boolean / TINYINT(1) / BIT(1) column";
                return DbCompat.Incompatible;
            }
            if (t.IsEnum)
            {
                var names = Enum.GetNames(t);
                if (IsInt(ak) || ak == DbTypeKind.Bool)
                {
                    useActual = !IsInt(d.Kind) || !sameCustom || match != DbTypeMatch.Exact;
                    if (!IsInt(d.Kind))
                        return DbCompat.Compatible;
                    var r = ByMatch(match);
                    if (r != DbCompat.Compatible)
                        note = "the integer column is narrower than the enum's underlying type";
                    return r;
                }
                if (IsText(ak))
                {
                    useActual = !IsText(d.Kind) || match == DbTypeMatch.Narrower;
                    var max = 0;
                    foreach (var n in names)
                        max = Math.Max(max, n.Length);
                    if (a.Length > 0 && a.Length < max)
                    {
                        note = "the column is shorter than the longest enum name";
                        return DbCompat.Lossy;
                    }
                    match = IsText(d.Kind) ? match : DbTypeMatch.Exact;
                    return DbCompat.Compatible;
                }
                if (ak == DbTypeKind.Enum)
                {
                    useActual = true;
                    match = DbTypeMatch.Exact;
                    var labels = EnumLabels(a.Custom);
                    if (labels == null)
                        return DbCompat.Compatible;
                    var missing = 0;
                    foreach (var n in names)
                        if (labels.FindIndex(x => String.Equals(x, n, StringComparison.OrdinalIgnoreCase)) < 0)
                            ++missing;
                    var unknown = 0;
                    foreach (var l in labels)
                        if (Array.FindIndex(names, x => String.Equals(x, l, StringComparison.OrdinalIgnoreCase)) < 0)
                            ++unknown;
                    if (missing == 0 && unknown == 0)
                        return DbCompat.Compatible;
                    note = missing > 0 ? "some enum names are no label of the column (writing them fails)" : "the column has labels that are no enum name";
                    return DbCompat.Lossy;
                }
                note = "an enum needs an integer, text or ENUM column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(String) || t == typeof(char))
            {
                if (IsText(ak))
                {
                    if (!IsText(d.Kind))
                        useActual = true;
                    var r = ByMatch(match);
                    if (r == DbCompat.Lossy)
                    {
                        useActual = true;
                        note = "the column is shorter than declared";
                    }
                    return r;
                }
                if (ak == DbTypeKind.Json || ak == DbTypeKind.Enum)
                {
                    useActual = true;
                    return ak == DbTypeKind.Json ? DbCompat.Compatible : DbCompat.Lossy;
                }
                note = "a string needs a text column";
                return DbCompat.Incompatible;
            }
            if (DbMapping.IsInteger(t))
            {
                if (IsInt(ak))
                {
                    var r = ByMatch(match);
                    if (r != DbCompat.Compatible)
                    {
                        useActual = true;
                        note = "the integer column is narrower than the member";
                    }
                    else if (Is(a.Custom, "mediumint"))
                    {
                        useActual = true;
                        note = "MEDIUMINT holds 24 bits";
                        return DbCompat.Lossy;
                    }
                    return r;
                }
                if (ak == DbTypeKind.Bool || ak == DbTypeKind.Decimal || ak == DbTypeKind.Float32 || ak == DbTypeKind.Float64)
                {
                    useActual = true;
                    note = "not an integer column of the member's range";
                    return DbCompat.Lossy;
                }
                note = "an integer needs an integer column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(decimal))
            {
                if (ak == DbTypeKind.Decimal)
                {
                    var r = ByMatch(match);
                    if (r != DbCompat.Compatible)
                    {
                        useActual = true;
                        note = "a smaller precision / scale rounds or overflows";
                    }
                    return r;
                }
                if (IsInt(ak) || ak == DbTypeKind.Float32 || ak == DbTypeKind.Float64)
                {
                    useActual = true;
                    note = "fractions / digits are lost";
                    return DbCompat.Lossy;
                }
                note = "a decimal needs a DECIMAL column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(double))
            {
                if (ak == DbTypeKind.Float64)
                    return DbCompat.Compatible;
                if (ak == DbTypeKind.Float32 || ak == DbTypeKind.Decimal || IsInt(ak))
                {
                    useActual = true;
                    note = "fewer significant digits";
                    return DbCompat.Lossy;
                }
                note = "a double needs a DOUBLE column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(float))
            {
                if (ak == DbTypeKind.Float32 || ak == DbTypeKind.Float64)
                {
                    match = DbTypeMatch.Exact;
                    return DbCompat.Compatible;
                }
                if (ak == DbTypeKind.Decimal || IsInt(ak))
                {
                    useActual = true;
                    note = "not a floating point column";
                    return DbCompat.Lossy;
                }
                note = "a float needs a FLOAT column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(DateTime) || t == typeof(DateTimeOffset))
            {
                if (IsTime(ak))
                {
                    if (Is(a.Custom, "timestamp"))
                    {
                        note = "TIMESTAMP is converted through the session time zone and ends in 2038";
                        return DbCompat.Lossy;
                    }
                    if (ak == DbTypeKind.LocalDateTime && d.Kind != DbTypeKind.LocalDateTime)
                        useActual = true;
                    if (a.Precision < Precision(d))
                    {
                        useActual = true;
                        match = DbTypeMatch.Narrower;
                        note = "fractions of a second are cut";
                        return DbCompat.Lossy;
                    }
                    match = a.Precision == Precision(d) ? DbTypeMatch.Exact : DbTypeMatch.Wider;
                    return DbCompat.Compatible;
                }
                if (ak == DbTypeKind.Date)
                {
                    useActual = true;
                    note = "the time of day is lost";
                    return DbCompat.Lossy;
                }
                note = "a DateTime needs a DATETIME / timestamp column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(DateOnly))
            {
                if (ak == DbTypeKind.Date)
                    return DbCompat.Compatible;
                if (IsTime(ak))
                {
                    useActual = true;
                    note = "a time part other than midnight is cut on read";
                    return DbCompat.Lossy;
                }
                note = "a DateOnly needs a DATE column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(TimeOnly))
            {
                if (ak == DbTypeKind.Time)
                {
                    if (a.Precision < Precision(d))
                    {
                        useActual = true;
                        note = "fractions of a second are cut";
                        return DbCompat.Lossy;
                    }
                    return DbCompat.Compatible;
                }
                note = "a TimeOnly needs a TIME column";
                return DbCompat.Incompatible;
            }
            if (t == typeof(byte[]))
                return Bytes(d, ak, match, ref useActual, ref note);
            // JSON, blobs, arrays and converter types
            if (ak == DbTypeKind.Custom && !sameCustom)
            {
                if (HasConverter(m))
                    return DbCompat.Compatible;
                note = String.Concat("no known conversion to ", a.Custom ?? "the column type", " (declare a converter)");
                return DbCompat.Incompatible;
            }
            if (d.Kind == DbTypeKind.Json && (IsText(ak) || ak == DbTypeKind.Json))
                return DbCompat.Compatible;
            var res = ByMatch(match);
            if (res == DbCompat.Incompatible && HasConverter(m))
                res = DbCompat.Lossy;
            if (res != DbCompat.Compatible)
            {
                useActual = true;
                note ??= "the column type differs";
            }
            return res;
        }

        static DbCompat Bytes(in DbColumnType d, DbTypeKind ak, DbTypeMatch match, ref bool useActual, ref String note)
        {
            if (!IsBinary(ak))
            {
                note = "binary data needs a binary column";
                return DbCompat.Incompatible;
            }
            var r = ByMatch(match);
            // a wider column keeps the declared type: the declared length is checked before writing (PostgreSql: bytea has none)
            if (r != DbCompat.Compatible || (ak != d.Kind && match != DbTypeMatch.Wider))
                useActual = true;
            if (r != DbCompat.Compatible)
                note = "the column is shorter than declared";
            return r;
        }

        /// <summary>
        /// The character set of a text column holds every character (utf8mb4 / UTF8); null / unknown = yes
        /// </summary>
        static bool FullUnicode(String charSet)
        {
            if (String.IsNullOrEmpty(charSet))
                return true;
            return charSet.StartsWith("utf8mb4", StringComparison.OrdinalIgnoreCase) || String.Equals(charSet, "UTF8", StringComparison.OrdinalIgnoreCase)
                || charSet.StartsWith("utf16", StringComparison.OrdinalIgnoreCase) || charSet.StartsWith("utf32", StringComparison.OrdinalIgnoreCase)
                || String.Equals(charSet, "UTF-8", StringComparison.OrdinalIgnoreCase) || String.Equals(charSet, "UTF-16", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Compare a declared column with its actual column
        /// </summary>
        public static DbColumnAdoption Compare(DbColumnDef c, DbColumnInfo a)
        {
            var tc = TypeCompat(c, a.Type, out var match, out var useActual, out var note);
            // nullability: a NULL read into a non nullable member becomes the default, a null member value can't be written
            var nc = DbCompat.Compatible;
            if (c.Computed == null && !c.Identity && a.Nullable != c.Nullable)
                nc = DbCompat.Lossy;
            // character set and comparison rules of text columns
            var xc = DbCompat.Compatible;
            var notUnicode = false;
            var asciiOnly = false;
            var collationDiffers = false;
            if (IsText(a.Type.Kind) && (c.Member.UnderlyingType == typeof(String) || c.Member.UnderlyingType == typeof(char)))
            {
                // [DbText(Collation = "...")] naming the column's own collation states its character set (ex: a legacy latin1 / utf8mb3 table)
                var declared = c.Type.Collation != null && SameCollation(c.Type.Collation, a.Collation);
                if (!declared && (c.Type.Text & DbTextOptions.Ascii) == 0 && !FullUnicode(a.CharSet) && !String.Equals(a.CharSet, "ascii", StringComparison.OrdinalIgnoreCase))
                {
                    xc = DbCompat.Lossy;
                    notUnicode = true;
                }
                if ((c.Type.Text & DbTextOptions.Ascii) == 0 && String.Equals(a.CharSet, "ascii", StringComparison.OrdinalIgnoreCase))
                    asciiOnly = true;
                var wantCi = (c.Type.Text & DbTextOptions.CaseInsensitive) != 0;
                var isCi = (a.Type.Text & DbTextOptions.CaseInsensitive) != 0;
                if (wantCi != isCi && c.Type.Collation == null)
                {
                    xc = DbCompat.Lossy;
                    collationDiffers = true;
                }
            }
            return new DbColumnAdoption(tc, match, useActual, note, nc, xc, notUnicode, asciiOnly, collationDiffers);
        }

        /// <summary>
        /// Two collation names are the same collation (MySql 8.0.30+ reports utf8_* as utf8mb3_*)
        /// </summary>
        static bool SameCollation(String declared, String actual)
        {
            if (actual == null)
                return false;
            static String Norm(String x) => x.StartsWith("utf8mb3_", StringComparison.OrdinalIgnoreCase) ? String.Concat("utf8_", x.AsSpan(8)) : x;
            return String.Equals(Norm(declared), Norm(actual), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The old names of a member ([DbRenamedFrom], newest first)
        /// </summary>
        public static String[] OldNames(System.Reflection.MemberInfo info)
        {
            var a = Attribute.GetCustomAttributes(info, typeof(DbRenamedFromAttribute), true);
            if (a.Length == 0)
                return Array.Empty<String>();
            var l = new String[a.Length];
            for (var i = 0; i < l.Length; ++i)
                l[i] = ((DbRenamedFromAttribute)a[i]).OldName;
            return l;
        }

        /// <summary>
        /// Find the actual column of a declared column: by name, else through [DbRenamedFrom] when exactly one old name exists.
        /// renamedFrom = the old name used, ambiguous = several of the names exist (the current one included): no column is returned then.
        /// </summary>
        public static DbColumnInfo Find(DbTableInfo info, DbColumnDef c, out String renamedFrom, out bool ambiguous)
        {
            renamedFrom = null;
            ambiguous = false;
            var cur = info.Column(c.Name);
            var old = OldNames(c.Member.Info);
            if (old.Length == 0)
                return cur;
            DbColumnInfo found = null;
            String foundName = null;
            var count = cur == null ? 0 : 1;
            foreach (var o in old)
            {
                if (String.IsNullOrEmpty(o))
                    continue;
                var x = info.Column(o);
                if (x == null || ReferenceEquals(x, cur) || ReferenceEquals(x, found))
                    continue;
                ++count;
                found ??= x;
                foundName ??= o;
            }
            if (count > 1)
            {
                ambiguous = true;
                return null;
            }
            if (cur != null)
                return cur;
            if (found != null)
                renamedFrom = found.Name;
            return found;
        }

        /// <summary>
        /// The adopted column for a declared one (the same instance when nothing that statements use differs)
        /// </summary>
        public static DbColumnDef AdoptColumn(DbColumnDef c, DbColumnInfo a)
        {
            var r = Compare(c, a);
            var renamed = !String.Equals(c.Name, a.Name, StringComparison.OrdinalIgnoreCase);
            var nullable = c.Computed != null || c.Identity ? c.Nullable : a.Nullable;
            if (!renamed && !r.UseActual && !r.NotUnicode && !r.AsciiOnly && nullable == c.Nullable)
                return c;
            var type = r.UseActual ? a.Type : c.Type;
            if (r.NotUnicode)
                type = type with { Unicode = false };
            if (r.AsciiOnly)
                type = type with { Text = type.Text | DbTextOptions.Ascii };
            return c.CloneAdopted(renamed ? a.Name : c.Name, type, nullable, nullable == c.Nullable ? c.Default : a.Default);
        }

        /// <summary>
        /// The definition statements of a table are rendered from after adoption: actual names ([DbRenamedFrom]), types and nullability, missing
        /// columns left out when the table allows them. Returns the declared definition itself when nothing differs.
        /// </summary>
        public static DbTableDef AdoptDef(DbTableDef declared, DbTableInfo info, DbTableRef actualRef)
        {
            if (info == null)
                return declared;
            var cs = declared.Columns;
            var map = new DbColumnDef[cs.Count];
            var changed = actualRef != null && !ReferenceEquals(actualRef, declared.Ref);
            for (var i = 0; i < map.Length; ++i)
            {
                var c = cs[i];
                var a = Find(info, c, out _, out _);
                if (a == null)
                {
                    if (declared.AllowMissingColumns)
                    {
                        map[i] = null;
                        changed = true;
                    }
                    else
                        map[i] = c;
                    continue;
                }
                var n = AdoptColumn(c, a);
                map[i] = n;
                changed |= !ReferenceEquals(n, c);
            }
            if (!changed)
                return declared;
            return declared.CloneAdopted(map, actualRef ?? declared.Ref);
        }

        /// <summary>
        /// The column bindings of a table: each member with its declared and actual type, converter and compat
        /// </summary>
        public static DbColumnBinding[] Bindings(DbTableDef declared, DbTableInfo info, DbDialect dialect)
        {
            var cs = declared.Columns;
            var l = new DbColumnBinding[cs.Count];
            for (var i = 0; i < l.Length; ++i)
            {
                var c = cs[i];
                var a = info == null ? null : Find(info, c, out _, out _);
                if (a == null)
                {
                    l[i] = new DbColumnBinding { Member = c.Member, Declared = c.Type, Actual = c.Type, Converter = c.Member.Converter == null ? c.Converter : null, Compat = info == null || declared.AllowMissingColumns ? DbCompat.Compatible : DbCompat.Incompatible, Exists = info == null, Column = info == null ? c.Name : null };
                    continue;
                }
                var r = Compare(c, a);
                IDbValueConverter conv = null;
                if (c.Member.Converter == null)
                {
                    try
                    {
                        conv = dialect?.GetConverter(c.Member.UnderlyingType, r.UseActual ? a.Type : c.Type);
                    }
                    catch (Exception)
                    {
                        conv = null;
                    }
                    if (conv != null && conv.ClrType != c.Member.UnderlyingType)
                        conv = null;
                }
                l[i] = new DbColumnBinding { Member = c.Member, Declared = c.Type, Actual = a.Type, Converter = conv, Compat = r.Compat, Exists = true, Column = a.Name, NotNull = !a.Nullable };
            }
            return l;
        }
    }
}
