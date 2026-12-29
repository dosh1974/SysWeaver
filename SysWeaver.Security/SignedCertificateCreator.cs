using System.Security.Cryptography.X509Certificates;
using System;
using System.Text;
using System.Collections.Generic;
using System.Net;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace SysWeaver.Security
{

    /// <summary>
    /// Creates RSA TLS server certificates (self-signed or signed by a CA certificate) from validated <see cref="CertificateParams"/>.
    /// </summary>
    /// <remarks>
    /// Generated certificates use SHA256 with PKCS#1 padding, are not CA certificates, have the "TLS server authentication" extended key usage,
    /// and are valid from 4 days ago (to tolerate clock skew).
    /// The subject alternative names are built from localhost, the machine name, <see cref="Names"/> and the local IP addresses (as configured).
    /// The returned certificates are loaded with <see cref="CertificateTools.InMemoryKeyStorageFlags"/> (<see cref="X509KeyStorageFlags.MachineKeySet"/> and <see cref="X509KeyStorageFlags.Exportable"/>, the key isn't persisted:
    /// on Windows the temporary key file is deleted when the certificate is disposed, <see cref="CertificateTools.Install(X509Certificate2)"/> installs a copy with a persisted key).
    /// Immutable after construction and thread safe.
    /// </remarks>
    public sealed class SignedCertificateCreator
    {
        /// <inheritdoc/>
        public override string ToString() => CommonName;

        /// <summary>
        /// Create a new certificate creator, resolving EnvInfo variables and validating all subject fields.
        /// </summary>
        /// <param name="p">The parameters to use when generating the certificate, null uses the <see cref="SelfSignedCertificateProviderParams"/> defaults.</param>
        /// <exception cref="ArgumentException">A subject field is invalid, see <see cref="ValidateString(string, string)"/>, or the country is unknown, see <see cref="GetValidatedCountry(string, string)"/> (the parameter name is the name of the field).</exception>
        public SignedCertificateCreator(CertificateParams p)
        {
            p = p ?? new SelfSignedCertificateProviderParams();
            ValidDays = Math.Max(5, p.ValidDays);

            CommonName = GetValidatedCommonName(p.CommonName, nameof(p.CommonName));
            Locality = ValidateString(EnvInfo.ResolveText(p.Locality), nameof(p.Locality));
            Organization = ValidateString(EnvInfo.ResolveText(p.Organization), nameof(p.Organization));
            Unit = ValidateString(EnvInfo.ResolveText(p.Unit), nameof(p.Unit));
            Country = GetValidatedCountry(p.Country, nameof(p.Country));
            State = ValidateString(EnvInfo.ResolveText(p.State), nameof(p.State));

            DistinguishedNameQualifier = ValidateString(EnvInfo.ResolveText(p.DistinguishedNameQualifier), nameof(p.DistinguishedNameQualifier));
            SerialNumber = ValidateString(EnvInfo.ResolveText(p.SerialNumber), nameof(p.SerialNumber));
            Title = ValidateString(EnvInfo.ResolveText(p.Title), nameof(p.Title));
            SurName = ValidateString(EnvInfo.ResolveText(p.SurName), nameof(p.SurName));
            GivenName = ValidateString(EnvInfo.ResolveText(p.GivenName), nameof(p.GivenName));
            Initials = ValidateString(EnvInfo.ResolveText(p.Initials), nameof(p.Initials));
            Pseudonym = ValidateString(EnvInfo.ResolveText(p.Pseudonym), nameof(p.Pseudonym));
            GenerationQualifier = ValidateString(EnvInfo.ResolveText(p.GenerationQualifier), nameof(p.GenerationQualifier));
            Email = ValidateString(EnvInfo.ResolveText(p.Email?.Trim()), nameof(p.Email));

            Names = p.Names ?? [];
            var b = p.RsaBits;
            if (b <= 0)
                b = 2048;
            RsaBits = b.EnsurePow2();
            IncludeLanIPs = p.IncludeLanIPs;
            IncludeLocalHost = p.IncludeLocalHost;
            IncludeMachineName = p.IncludeMachineName;
        }

        /// <summary>
        /// Get a common name, using "SysWeaver.App.$(AppName)" if none is supplied, with EnvInfo variables resolved and the result validated.
        /// </summary>
        /// <param name="cn">The configured common name, may be null or empty.</param>
        /// <param name="propertyName">Name of the property (used in the exception message).</param>
        /// <returns>The resolved common name.</returns>
        /// <exception cref="ArgumentException">The common name is invalid, see <see cref="ValidateString(string, string)"/>.</exception>
        public static String GetValidatedCommonName(String cn, String propertyName)
        {
            if (String.IsNullOrEmpty(cn))
                cn = "SysWeaver.App.$(AppName)";
            return ValidateString(EnvInfo.ResolveText(cn), propertyName);
        }

        /// <summary>
        /// Get an ISO 3166 alpha-2 country code from a country value, using the current region if none is supplied.
        /// </summary>
        /// <param name="country">The configured country, a two letter ISO 3166 alpha-2 code or a country name / nick name (case insensitive, looked up using <c>IsoCountry.TryGetName</c>, ex: "se", "Sweden", "UK"),
        /// can use EnvInfo variables, may be null or empty (the current region is then used).</param>
        /// <param name="propertyName">Name of the property (used in the exception message).</param>
        /// <returns>The two letter country code (upper case), null if no country is supplied and the current region is unknown (or the supplied value resolves to an empty string).</returns>
        /// <exception cref="ArgumentException">A supplied (non empty) country isn't known (the <see cref="ArgumentException.ParamName"/> is <paramref name="propertyName"/>).</exception>
        public static String GetValidatedCountry(String country, String propertyName)
        {
            if (String.IsNullOrEmpty(country))
                return IsoData.IsoCountry.TryGet(EnvInfo.GetCurrentRegion())?.Iso3166a2;
            var c = EnvInfo.ResolveText(country);
            if (String.IsNullOrEmpty(c))
                return null;
            var info = IsoData.IsoCountry.TryGetName(c);
            if (info == null)
                throw new ArgumentException("Unknown country " + c.ToQuoted() + "! Use a two letter ISO 3166 code or a country name for parameter " + propertyName.ToQuoted(), propertyName);
            return info.Iso3166a2;
        }

        /// <summary>
        /// Validate that a subject field value can be used as is in a distinguished name, i.e. it doesn't contain characters that are special in a distinguished name
        /// (they would break the subject, or be escaped / quoted in the certificate so that <see cref="IsSame(X509Certificate2)"/> is false).
        /// </summary>
        /// <param name="s">The value to validate, null or empty is allowed.</param>
        /// <param name="pname">Name of the property (used in the exception message).</param>
        /// <returns>The input value.</returns>
        /// <exception cref="ArgumentException"><paramref name="s"/> contains one of the chars '=', ',', '+', ';', '"', '#', '&lt;', '&gt;' or a control char,
        /// or starts / ends with white space (the <see cref="ArgumentException.ParamName"/> is <paramref name="pname"/>).</exception>
        public static String ValidateString(String s, String pname)
        {
            if (String.IsNullOrEmpty(s))
                return s;
            if (Char.IsWhiteSpace(s[0]) || Char.IsWhiteSpace(s[s.Length - 1]))
                throw new ArgumentException("Invalid value! A value may not start or end with white space for parameter " + pname.ToQuoted(), pname);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '=':
                    case ',':
                    case '+':
                    case ';':
                    case '"':
                    case '#':
                    case '<':
                    case '>':
                        throw new ArgumentException("Invalid character! '" + c + "' is not allowed for parameter " + pname.ToQuoted(), pname);
                }
                if (Char.IsControl(c))
                    throw new ArgumentException("Invalid character! Control characters (" + ((int)c).ToString("x4") + ") are not allowed for parameter " + pname.ToQuoted(), pname);
            }
            return s;
        }

        /// <summary>
        /// Number of days that generated certificates are valid (at least 5).
        /// </summary>
        public readonly int ValidDays;
        /// <summary>
        /// The resolved common name (CN).
        /// </summary>
        public readonly string CommonName;
        /// <summary>
        /// The resolved locality (L), may be null.
        /// </summary>
        public readonly String Locality;
        /// <summary>
        /// The resolved organization (O), may be null.
        /// </summary>
        public readonly String Organization;
        /// <summary>
        /// The resolved organizational unit (OU), may be null.
        /// </summary>
        public readonly String Unit;
        /// <summary>
        /// The ISO 3166 alpha-2 country code (C), may be null.
        /// </summary>
        public readonly String Country;
        /// <summary>
        /// The resolved state or province (ST), may be null.
        /// </summary>
        public readonly String State;

        /// <summary>
        /// The resolved distinguished name qualifier (dnQualifier), may be null.
        /// </summary>
        public readonly String DistinguishedNameQualifier;
        /// <summary>
        /// The resolved subject serial number attribute (serialNumber), may be null. This is not the certificate serial number.
        /// </summary>
        public readonly String SerialNumber;
        /// <summary>
        /// The resolved title, may be null.
        /// </summary>
        public readonly String Title;
        /// <summary>
        /// The resolved surname (SN), may be null.
        /// </summary>
        public readonly String SurName;
        /// <summary>
        /// The resolved given name (GN), may be null.
        /// </summary>
        public readonly String GivenName;
        /// <summary>
        /// The resolved initials, may be null.
        /// </summary>
        public readonly String Initials;
        /// <summary>
        /// The resolved pseudonym, may be null.
        /// </summary>
        public readonly String Pseudonym;
        /// <summary>
        /// The resolved generation qualifier, may be null.
        /// </summary>
        public readonly String GenerationQualifier;
        /// <summary>
        /// The resolved email (E), may be null.
        /// </summary>
        public readonly String Email;


        /// <summary>
        /// Additional DNS names to add as SAN's (never null).
        /// </summary>
        public readonly String[] Names;
        /// <summary>
        /// The RSA key size in bits (a power of two).
        /// </summary>
        public readonly int RsaBits;
        /// <summary>
        /// True if the local IP addresses are added as SAN's.
        /// </summary>
        public readonly bool IncludeLanIPs;
        /// <summary>
        /// True if "localhost" and the loopback addresses are added as SAN's.
        /// </summary>
        public readonly bool IncludeLocalHost;
        /// <summary>
        /// True if the machine name is added as a SAN.
        /// </summary>
        public readonly bool IncludeMachineName;



        /// <summary>
        /// Build the subject distinguished name, ex: "CN=SysWeaver.App.MyService,C=SE,O=SysWeaver,OU=Platform".
        /// Only non-empty fields are included, in a fixed order: CN, C, ST, L, O, OU, dnQualifier, serialNumber, title, SN, GN, initials, pseudonym (as "OID.2.5.4.65") , generationQualifier (as "OID.2.5.4.44") and E.
        /// </summary>
        /// <returns>The subject distinguished name.</returns>
        [SkipLocalsInit]
        public String GetSubject()
        {
            //  Built on the stack (a subject is short), only the result is allocated
            var sb = new DefaultInterpolatedStringHandler(0, 0, null, stackalloc Char[512]);
            sb.AppendLiteral("CN=");
            sb.AppendFormatted(CommonName);
            AddField(ref sb, ",C=", Country);
            AddField(ref sb, ",ST=", State);
            AddField(ref sb, ",L=", Locality);
            AddField(ref sb, ",O=", Organization);
            AddField(ref sb, ",OU=", Unit);
            AddField(ref sb, ", dnQualifier=", DistinguishedNameQualifier);
            AddField(ref sb, ", serialNumber=", SerialNumber);
            AddField(ref sb, ", title=", Title);
            AddField(ref sb, ", SN=", SurName);
            AddField(ref sb, ", GN=", GivenName);
            AddField(ref sb, ", initials=", Initials);
            //  The names "pseudonym" and "generationQualifier" aren't understood by the platform X500 parser (security-cov-1), use the OID's
            AddField(ref sb, ", OID.2.5.4.65=", Pseudonym);
            AddField(ref sb, ", OID.2.5.4.44=", GenerationQualifier);
            AddField(ref sb, ", E=", Email);
            return sb.ToStringAndClear();
        }

        /// <summary>
        /// Add a field of the subject, if it has a value
        /// </summary>
        static void AddField(ref DefaultInterpolatedStringHandler sb, String name, String value)
        {
            if (String.IsNullOrEmpty(value))
                return;
            sb.AppendLiteral(name);
            sb.AppendFormatted(value);
        }


        /// <summary>
        /// Test if a certificate was generated using the same parameters as this creator, i.e. it has the same subject alternative names (in the same order)
        /// and all non-empty subject fields of this creator are present in the certificate subject with the same value.
        /// Used to decide if a cached certificate can be reused.
        /// </summary>
        /// <param name="cert">Certificate to test, may not be null.</param>
        /// <returns>True if it's the same, else false.</returns>
        /// <remarks>
        /// The certificate subject is parsed by splitting on ',' and matches both the attribute names as formatted by the platform (ex: "S", "G", "T", "I", "OID.2.5.4.46")
        /// and the names used by <see cref="GetSubject"/>.
        /// A subject containing duplicate attribute names is considered different (returns false).
        /// </remarks>
        [SkipLocalsInit]
        public bool IsSame(X509Certificate2 cert)
        {
            var expectedNames = cert.GetSubjectAlternativeNames().ToList();
            var configNames = GetSanNames();
            var l = expectedNames.Count;
            if (l != configNames.Length)
                return false;
            for (int i = 0; i < l; i++)
            {
                if (!String.Equals(expectedNames[i], configNames[i], StringComparison.Ordinal))
                    return false;
            }
            var subject = cert.Subject;
            var fields = new SubjectFields(subject, stackalloc Range[SubjectFields.MaxFields * 2]);
            var parsed = fields.Parse();
            if (parsed == 0)
                return false;
            if (parsed < 0)
                return IsSameSubject(subject);
            if (fields.Differs(CommonName, "cn", "commonname"))
                return false;
            if (fields.Differs(Country, "c", "countryname"))
                return false;
            //  .NET formats some attribute names Windows style (S, T, G, I, OID.2.5.4.x), test those as well
            if (fields.Differs(State, "s", "st", "stateorprovincename"))
                return false;
            if (fields.Differs(Locality, "l", "locality"))
                return false;
            if (fields.Differs(Organization, "o", "organizationname"))
                return false;
            if (fields.Differs(Unit, "ou", "organizationalunitname"))
                return false;
            if (fields.Differs(DistinguishedNameQualifier, "oid.2.5.4.46", "dnqualifier"))
                return false;
            if (fields.Differs(SerialNumber, "serialnumber"))
                return false;
            if (fields.Differs(Title, "t", "title"))
                return false;
            if (fields.Differs(SurName, "sn", "surname"))
                return false;
            if (fields.Differs(GivenName, "g", "gn", "givenname"))
                return false;
            if (fields.Differs(Initials, "i", "initials"))
                return false;
            if (fields.Differs(Pseudonym, "oid.2.5.4.65", "pseudonym"))
                return false;
            if (fields.Differs(GenerationQualifier, "oid.2.5.4.44", "generationqualifier"))
                return false;
            if (fields.Differs(Email, "e"))
                return false;
            return true;
        }

        /// <summary>
        /// The fields ("name=value", separated by ',') of the subject of a certificate, without creating any strings.
        /// Only for subjects with plain ASCII field names (they all are), else <see cref="IsSameSubject"/> is used.
        /// </summary>
        ref struct SubjectFields
        {
            /// <summary>
            /// The most fields that are handled
            /// </summary>
            public const int MaxFields = 32;

            /// <param name="subject">The subject</param>
            /// <param name="ranges">Room for the ranges of the names and the values (<see cref="MaxFields"/> * 2)</param>
            public SubjectFields(String subject, Span<Range> ranges)
            {
                Subject = subject;
                Ranges = ranges;
                Count = 0;
            }

            readonly ReadOnlySpan<Char> Subject;
            /// <summary>
            /// The range of the trimmed name and the trimmed value of every field
            /// </summary>
            readonly Span<Range> Ranges;
            int Count;

            static Range Trim(ReadOnlySpan<Char> s, int start, int end)
            {
                while ((start < end) && Char.IsWhiteSpace(s[start]))
                    ++start;
                while ((end > start) && Char.IsWhiteSpace(s[end - 1]))
                    --end;
                return new Range(start, end);
            }

            /// <summary>
            /// Find the fields of the subject.
            /// </summary>
            /// <returns>1 = ok, 0 = not a subject that a creator makes (a field without a '=' or two fields with the same name), -1 = can't be handled here</returns>
            public int Parse()
            {
                var s = Subject;
                var ranges = Ranges;
                int count = 0;
                int pos = 0;
                for (; ; )
                {
                    var e = s.Slice(pos).IndexOf(',');
                    var end = e < 0 ? s.Length : pos + e;
                    var t = s.Slice(pos, end - pos).IndexOf('=');
                    if (t < 0)
                        return 0;
                    t += pos;
                    var nameRange = Trim(s, pos, t);
                    var name = s[nameRange];
                    if (!Ascii.IsValid(name))
                        return -1;
                    //  Field names never repeat in the subject of a creator, so it's not the same
                    for (int i = 0; i < count; ++i)
                    {
                        if (Ascii.EqualsIgnoreCase(s[ranges[i * 2]], name))
                            return 0;
                    }
                    if (count >= MaxFields)
                        return -1;
                    ranges[count * 2] = nameRange;
                    ranges[count * 2 + 1] = Trim(s, t + 1, end);
                    ++count;
                    if (e < 0)
                        break;
                    pos = end + 1;
                }
                Count = count;
                return 1;
            }

            /// <summary>
            /// Test a field of the creator against the subject.
            /// </summary>
            /// <param name="value">The value of the creator</param>
            /// <param name="name1">The name of the field in a subject (lower case)</param>
            /// <param name="name2">Another name of the field, optional</param>
            /// <param name="name3">Another name of the field, optional</param>
            /// <returns>True if the creator has a value, and the subject doesn't have the field or has it with another value (the first name that exists is used)</returns>
            public readonly bool Differs(String value, String name1, String name2 = null, String name3 = null)
            {
                if (String.IsNullOrEmpty(value))
                    return false;
                var i = Find(name1);
                if ((i < 0) && (name2 != null))
                    i = Find(name2);
                if ((i < 0) && (name3 != null))
                    i = Find(name3);
                if (i < 0)
                    return true;
                return !Subject[Ranges[i * 2 + 1]].SequenceEqual(value);
            }

            readonly int Find(String name)
            {
                var s = Subject;
                var ranges = Ranges;
                var count = Count;
                for (int i = 0; i < count; ++i)
                {
                    if (Ascii.EqualsIgnoreCase(s[ranges[i * 2]], name))
                        return i;
                }
                return -1;
            }
        }

        /// <summary>
        /// The subject alternative names that a certificate of this creator has now, for a machine name and local addresses
        /// </summary>
        sealed class SanNames
        {
            public String MachineName;
            public IPAddress[] LocalIps;
            /// <summary>
            /// A copy of the additional names that were used
            /// </summary>
            public String[] DnsNames;
            public String[] Names;
        }

        /// <summary>
        /// The names last built by <see cref="GetSanNames"/>
        /// </summary>
        volatile SanNames LastSanNames;

        /// <summary>
        /// The subject alternative names that a certificate made now would have (as <see cref="CertificateTools.GetSubjectAlternativeNames(X509Extension)"/> returns them).
        /// The names are only built again when the machine name or the local addresses have changed (building them is the expensive part of <see cref="IsSame"/>).
        /// </summary>
        String[] GetSanNames()
        {
            var machineName = IncludeMachineName ? Environment.MachineName : null;
            var ips = IncludeLanIPs ? NetworkTools.GetLocalIps().ToArray() : [];
            var last = LastSanNames;
            if ((last != null) && String.Equals(last.MachineName, machineName, StringComparison.Ordinal))
            {
                var lastIps = last.LocalIps;
                bool same = lastIps.Length == ips.Length;
                for (int i = 0; same && (i < ips.Length); ++i)
                    same = ips[i].Equals(lastIps[i]);
                //  The array of names is the one of the parameters (it can be changed by the owner of the parameters)
                var dnsNames = Names;
                var lastDnsNames = last.DnsNames;
                same &= lastDnsNames.Length == dnsNames.Length;
                for (int i = 0; same && (i < dnsNames.Length); ++i)
                    same = String.Equals(dnsNames[i], lastDnsNames[i], StringComparison.Ordinal);
                if (same)
                    return last.Names;
            }
            var copy = (String[])Names.Clone();
            var names = GetSans(machineName, ips, copy).Build().GetSubjectAlternativeNames().ToArray();
            LastSanNames = new SanNames
            {
                MachineName = machineName,
                LocalIps = ips,
                DnsNames = copy,
                Names = names,
            };
            return names;
        }

        /// <summary>
        /// Test the subject of a certificate against the fields of this creator (for subjects that <see cref="SubjectFields"/> doesn't handle).
        /// </summary>
        bool IsSameSubject(String subject)
        {
            Dictionary<String, String> vals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var s in subject.Split(','))
            {
                var t = s.IndexOf('=');
                if (t < 0)
                    return false;
                var key = s.Substring(0, t).FastTrimToLower();
                //  Duplicate attribute names are never created by this creator, so it's not the same
                if (!vals.TryAdd(key, s.Substring(t + 1).Trim()))
                    return false;
            }
            bool Test(String value, params String[] keys)
            {
                if (String.IsNullOrEmpty(value))
                    return false;
                foreach (var key in keys)
                {
                    if (vals.TryGetValue(key, out var val))
                        return !String.Equals(value, val, StringComparison.Ordinal);
                }
                return true;
            }
            if (Test(CommonName, "cn", "commonname"))
                return false;
            if (Test(Country, "c", "countryname"))
                return false;
            //  .NET formats some attribute names Windows style (S, T, G, I, OID.2.5.4.x), test those as well
            if (Test(State, "s", "st", "stateorprovincename"))
                return false;
            if (Test(Locality, "l", "locality"))
                return false;
            if (Test(Organization, "o", "organizationname"))
                return false;
            if (Test(Unit, "ou", "organizationalunitname"))
                return false;
            if (Test(DistinguishedNameQualifier, "oid.2.5.4.46", "dnqualifier"))
                return false;
            if (Test(SerialNumber, "serialnumber"))
                return false;
            if (Test(Title, "t", "title"))
                return false;
            if (Test(SurName, "sn", "surname"))
                return false;
            if (Test(GivenName, "g", "gn", "givenname"))
                return false;
            if (Test(Initials, "i", "initials"))
                return false;
            if (Test(Pseudonym, "oid.2.5.4.65", "pseudonym"))
                return false;
            if (Test(GenerationQualifier, "oid.2.5.4.44", "generationqualifier"))
                return false;
            if (Test(Email, "e"))
                return false;
            return true;
        }

        SubjectAlternativeNameBuilder GetSans()
            => GetSans(IncludeMachineName ? Environment.MachineName : null, IncludeLanIPs ? NetworkTools.GetLocalIps() : null, Names);

        /// <summary>
        /// Build the subject alternative names: localhost, the machine name, the additional names (sorted) and the local addresses (as configured), every name once.
        /// </summary>
        /// <param name="machineName">The machine name, null if it's not included</param>
        /// <param name="localIps">The local addresses, null if they are not included</param>
        /// <param name="dnsNames">The additional names (<see cref="Names"/>)</param>
        SubjectAlternativeNameBuilder GetSans(String machineName, IEnumerable<IPAddress> localIps, String[] dnsNames)
        {
            var sanBuilder = new SubjectAlternativeNameBuilder();
            HashSet<String> seen = new HashSet<string>(StringComparer.Ordinal);
            void AddDns(String s)
            {
                s = s.Trim();
                if (s.Length <= 0)
                    return;
                if (seen.Add(s.FastToLower()))
                    sanBuilder.AddDnsName(s);
            }
            void AddIP(IPAddress s)
            {
                if (seen.Add(s.ToString().FastToLower()))
                    sanBuilder.AddIpAddress(s);
            }
            if (IncludeLocalHost)
            {
                AddDns("localhost");
                AddIP(IPAddress.Loopback);
                AddIP(IPAddress.IPv6Loopback);
            }
            if (machineName != null)
                AddDns(machineName);
            foreach (var x in dnsNames.OrderBy(x => x))
                AddDns(x);
            if (localIps != null)
            {
                foreach (var x in localIps)
                    AddIP(x);
            }
            return sanBuilder;
        }

        /// <summary>
        /// Creates a new self-signed certificate (with a new RSA key) using the parameters of this creator.
        /// </summary>
        /// <returns>A new certificate including the private key, the caller owns it and should dispose it.</returns>
        public X509Certificate2 CreateSelfSigned()
        {
            var subject = GetSubject();
            using (RSA rsa = RSA.Create(RsaBits))
            {
                CertificateRequest req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, false));
                var sb = GetSans().Build();
                req.CertificateExtensions.Add(sb);
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection 
                    {   
                        new Oid("1.3.6.1.5.5.7.3.1"),  // TLS Server auth
                    },true));
                req.CertificateExtensions.Add(
                    new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
                var now = DateTime.Now;
                var from = now.AddDays(-4);
                var to = now.AddDays(ValidDays);
                using (var temp = req.CreateSelfSigned(from, to))
                {
                    using (var tc = temp.HasPrivateKey ? null : temp.CopyWithPrivateKey(rsa))
                    {
                        var pp = tc ?? temp;
                        var wk = X509CertificateLoader.LoadPkcs12(pp.Export(X509ContentType.Pfx), (String)null, CertificateTools.InMemoryKeyStorageFlags);
                        //var wk = new X509Certificate2(pp.Export(X509ContentType.Pfx), (String)null, X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
                        return wk;
                    }
                }
            }
        }


        /// <summary>
        /// Create a new certificate (with a new RSA key) using the parameters of this creator, signed by a parent (CA) certificate.
        /// The validity period is clamped to the validity period of the parent certificate.
        /// </summary>
        /// <param name="parentCert">The parent certificate to use for signing (must have a private key).</param>
        /// <returns>A new certificate including the private key, the caller owns it and should dispose it.</returns>
        /// <remarks>
        /// Every certificate is issued with a random 128 bit serial number.
        /// </remarks>
        public X509Certificate2 Create(X509Certificate2 parentCert)
        {
            var subject = GetSubject();
            using (RSA rsa = RSA.Create(RsaBits))
            {
                CertificateRequest req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, false));
                var sb = GetSans().Build();
                req.CertificateExtensions.Add(sb);
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
                    {
                        new Oid("1.3.6.1.5.5.7.3.1"),  // TLS Server auth
                    }, true));
                req.CertificateExtensions.Add(
                    new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
                var now = DateTime.Now;
                var from = now.AddDays(-4);
                var to = now.AddDays(ValidDays);
                if (from < parentCert.NotBefore)
                    from = parentCert.NotBefore;
                if (to > parentCert.NotAfter)
                    to = parentCert.NotAfter;
                //  Random positive serial number (unique per issuer as required by RFC 5280), the leading byte is kept in 0x40-0x7F for a minimal DER encoding
                var serial = RandomNumberGenerator.GetBytes(16);
                serial[0] = (Byte)((serial[0] & 0x7f) | 0x40);
                using (var temp = req.Create(parentCert, from, to, serial))
                using (var tc = temp.CopyWithPrivateKey(rsa))
                {
                    var wk = X509CertificateLoader.LoadPkcs12(tc.Export(X509ContentType.Pfx), (String)null, CertificateTools.InMemoryKeyStorageFlags);
                    //var wk = new X509Certificate2(tc.Export(X509ContentType.Pfx), (String)null, X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable);
                    return wk;
                }
            }
        }


    }



}
