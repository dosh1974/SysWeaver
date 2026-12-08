using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.IsoData;
using SysWeaver.MicroService;

[assembly: SysWeaver.ResourceOrder(-100)]

namespace SysWeaver.Net.IsoDataModule
{
    /// <summary>
    /// Publishes the ISO reference data of SysWeaver.IsoData to the web: the generated scripts iso_data/languages.js, countries.js,
    /// currencies.js and phone_prefixes.js, the flag urls iso_data/country/..., iso_data/language/..., iso_data/phone_prefix/...
    /// and iso_data/currency/... (the flag of the country using the currency) (the flags of the icon module, else iso_data/icons/unknown.svg), and the debug tables of the data.
    /// </summary>
    public sealed class IsoDataHttpServerModule : IHttpServerModule
    {
        static readonly DateTime AsmTime = typeof(IsoLanguage).Assembly.GetLastWriteTimerUtc();
        static readonly String AsmETag = HttpServerTools.ToEtag(AsmTime);


        /// <summary>
        /// Create the module and register the generated scripts in the static data module.
        /// </summary>
        /// <param name="data">The static data module that serves the scripts and the flag icons (if null, nothing is registered).</param>
        public IsoDataHttpServerModule(StaticDataHttpServerModule data)
        {
            if (data == null)
                return;
            var lwt = AsmTime;
            var etag = AsmETag;
            var comp = HttpCompressionPriority.GetSupportedEncoders(WebDefaults.StaticCompression);
            data.AddText("iso_data/languages.js",
                "[IsoData]",
                GetLanguageCode(),
                "text/javascript; charset=UTF-8",
                null,
                30,
                comp, 
                false, 
                lwt, 
                etag);

            data.AddText("iso_data/countries.js",
                "[IsoData]",
                GetCountryCode(),
                "text/javascript; charset=UTF-8",
                null,
                30,
                comp,
                false,
                lwt,
                etag);

            data.AddText("iso_data/currencies.js",
                "[IsoData]",
                GetCurrencyCode(),
                "text/javascript; charset=UTF-8",
                null,
                30,
                comp,
                false,
                lwt,
                etag);
            data.AddText("iso_data/phone_prefixes.js",
                "[IsoData]",
                GetPhonePrefixCodes(),
                "text/javascript; charset=UTF-8",
                null,
                30,
                comp,
                false,
                lwt,
                etag);

            IntUnknown = data.TryGetHandler("iso_data/icons/unknown.svg");
            Data = data;
        }

        IHttpRequestHandler IntUnknown;

        IHttpRequestHandler Unknown
        {
            get
            {
                var u = IntUnknown;
                if (u != null)
                    return u;
                u = Data.TryGetHandler("iso_data/icons/unknown.svg");
                IntUnknown = u;
                return u;
            }
        }

        readonly StaticDataHttpServerModule Data;

        static String GetLanguageCode()
        {
            var sb = new StringBuilder();
            sb.Append(
@"class IsoLanguage
{
    constructor(n,i1,i2)
    {
        this.Name = n;
        this.Iso639_1 = i1;
        this.Iso639_2 = i2;
    }
    static Languages = [
");

            var c = IsoLanguage.Languages;
            var l = c.Count;
            for (int i = 0; i < l; ++ i)
            {
                var data = c[i];
                sb.Append("      new IsoLanguage('").Append(data.Name).Append("','").Append(data.Iso639_1).Append("','").Append(data.Iso639_2);
                if ((i+ 1) >= l)
                    sb.AppendLine("')");
                else
                    sb.AppendLine("'),");
            }
            sb.Append(
@"      ];  
    static Lookup = function()
        {
            const l = IsoLanguage.Languages;
            const c = l.length;
            const map = new Map();
            for (let i = 0; i < c; ++ i)
            {
                const la = l[i];
                map.set(la.Name.toLowerCase(), la);
                map.set(la.Iso639_1.toLowerCase(), la);
                map.set(la.Iso639_2.toLowerCase(), la);
            }
            return map;
        }();

    static Get(languageCode)
    {
        if (!languageCode)
            return null;
        return IsoLanguage.Lookup.get(languageCode.toLowerCase());
    };
}
");
            var code = sb.ToString();
            return code;
        }


        static String GetCountryCode()
        {
            var sb = new StringBuilder();
            sb.Append(
@"class IsoCountry
{
    constructor(i,o,c,cc)
    {
        this.Iso3166a2 = i;
        this.OfficialName = o;
        this.CommonName = c;
        this.Currency = cc;
    }
    static Countries = [
");

            var c = IsoCountry.Countries;
            var l = c.Count;
            for (int i = 0; i < l; ++i)
            {
                var data = c[i];
                sb.Append("      new IsoCountry(\"").Append(data.Iso3166a2).Append("\",\"").Append(data.OfficialName).Append("\",\"").Append(data.CommonName).Append("\",\"").Append(data.Currency);
                if ((i + 1) >= l)
                    sb.AppendLine("\")");
                else
                    sb.AppendLine("\"),");
            }
            sb.Append(
@"      ];  
    static Lookup = function()
        {
            const l = IsoCountry.Countries;
            const c = l.length;
            const map = new Map();
            for (let i = 0; i < c; ++ i)
            {
                const la = l[i];
                map.set(la.Iso3166a2.toLowerCase(), la);
                map.set(la.CommonName.toLowerCase(), la);
                map.set(la.OfficialName.toLowerCase(), la);
            }
            return map;
        }();

    static Get(countryCode)
    {
        if (!countryCode)
            return null;
        return IsoCountry.Lookup.get(countryCode.toLowerCase());
    };
}
");
            var code = sb.ToString();
            return code;
        }

        static String GetCurrencyCode()
        {
            var sb = new StringBuilder();
            sb.Append(
@"class IsoCurrency
{
    constructor(i,c,n,s,u,dn,dd,sp,ss,t,d,nn)
    {
        this.Iso4217 = i;
        this.Country = c;
        this.Number = n;
        this.Symbol = s;
        this.UnderUnits = u;
        this.DecimalNumbers = dn;
        this.DecimalDigits = dd;
        this.SymbolPrefix = sp;
        this.SymbolSuffix = ss;
        this.ThousandsSeparator = t;
        this.DecimalSeparator = d;
        this.Name = nn;
    }
    static Currencies = [
");

            var c = IsoCurrency.Currencies;
            var l = c.Count;
            for (int i = 0; i < l; ++i)
            {
                var data = c[i];
                sb.Append("      new IsoCurrency('").Append(data.Iso4217).Append("','").Append(data.Country).Append("','").Append(data.Number)
                            .Append("','").Append(data.Symbol).Append("','").Append(data.UnderUnits).Append("','").Append(data.DecimalNumbers)
                            .Append("','").Append(data.DecimalDigits).Append("','").Append(data.SymbolPrefix).Append("','").Append(data.SymbolSuffix)
                            .Append("','").Append(data.ThousandsSeparator).Append("','").Append(data.DecimalSeparator).Append("','").Append(data.Name)
                    ;
                if ((i + 1) >= l)
                    sb.AppendLine("')");
                else
                    sb.AppendLine("'),");
            }
            sb.Append(
@"      ];  
    
    static Lookup = function()
        {
            const l = IsoCurrency.Currencies;
            const c = l.length;
            const map = new Map();
            for (let i = 0; i < c; ++ i)
            {
                const la = l[i];
                map.set(la.Iso4217.toLowerCase(), la);
                map.set(('' + la.Number), la);
                map.set(la.Name.toLowerCase(), la);
            }
            return map;
        }();

    /**
     * Get information about a currency
     * @param {string} currencyCode The ISO-4217 currency code to get intformation about
     * @returns {IsoCurrency} The information or null
    */
    static Get(currencyCode)
    {
        if (!currencyCode)
            return null;
        return IsoCurrency.Lookup.get(('' + currencyCode).toLowerCase());
    }

    /**
     * Convert a value into an amount string for the supplied currency
     * @param {number} amount The value to convert into an amount string
     * @param {integer} options The formatting rules to apply, see CurrencyFormatOptions.
     * @param {string} decimalSeparatorOverride Optionally forcefully set a specific decimal separator
     * @param {string} thousandSeparatorOverride Optionally forcefully set a specific thousand separator
     * @returns {string} The amount formatted according to the currency info and options
     */
    toString(amount, options, decimalSeparatorOverride, thousandSeparatorOverride)
    {
        return Sw.Format.Amount(this, amount, options, decimalSeparatorOverride, thousandSeparatorOverride);
    }

 }

");
            var code = sb.ToString();
            return code;
        }

        static String GetPhonePrefixCodes()
        {
            var sb = new StringBuilder();
            sb.Append(
@"class PhonePrefix
{
    constructor(c,n,i,ip,np,rp,l,r)
    {
        this.CountryCode = c;
        this.Name = n;
        this.IsoCountry = i;
        this.IntPrefix = ip;
        this.NatPrefix = np;
        this.RegionPrefix = rp;
        this.LocalCounts = l;
        this.Rank = r;
    }
    static Codes = [
");

            var c = PhonePrefix.Codes;
            var l = c.Count;
            for (int i = 0; i < l; ++i)
            {
                var data = c[i];
                //  (a ' in a name, "Côte d'Ivoire", is written as ’: the file stays valid js, and readers that parse the text with a regex keep working)
                sb.Append("      new PhonePrefix('").Append(data.CountryCode).Append("','").Append(data.Name?.Replace('\'', '’').Replace("\\", "")).Append("','").Append(data.IsoCountry)
                            .Append("','").Append(data.IntPrefix).Append("','").Append(data.NatPrefix).Append("','").Append(data.RegionPrefix)
                            .Append("',[").Append(String.Join(',', data.LocalCounts)).Append("],").Append(data.Rank)
                    ;
                if ((i + 1) >= l)
                    sb.AppendLine(")");
                else
                    sb.AppendLine("),");
            }
            sb.Append(
@"      ];

    // The lookups of the C# PhonePrefix class (the same results): Identify, IdentifyEx, GetCountry, plus Format.
    // Null / empty fields of the C# class are empty strings here.

    static #Root = null;

    /** The digit trie of all country codes + region prefixes (built once, as the C# static constructor). */
    static #GetRoot()
    {
        let root = PhonePrefix.#Root;
        if (root)
            return root;
        const level = () => ({ Next: new Array(10).fill(null), Partial: [], Exact: [] });
        root = level();
        for (const x of PhonePrefix.Codes)
        {
            const prefixes = x.RegionPrefix ? x.RegionPrefix.split(',') : [''];
            for (const pre of prefixes)
            {
                let node = root;
                for (const c of x.CountryCode + pre)
                {
                    const v = c.charCodeAt(0) - 48;
                    let next = node.Next[v];
                    if (!next)
                        next = node.Next[v] = level();
                    next.Partial.push(x);
                    node = next;
                }
                node.Exact.push(x);
            }
        }
        const fix = codes =>
        {
            codes.sort((a, b) => b.Rank - a.Rank);
            let o = 0;
            for (let i = 1; i < codes.length; ++i)
                if (codes[i] !== codes[o])
                    codes[++o] = codes[i];
            codes.length = codes.length > 0 ? o + 1 : 0;
        };
        const fixRec = l =>
        {
            if (!l)
                return;
            fix(l.Partial);
            fix(l.Exact);
            if (!l.Next.some(x => x))
            {
                l.Next = null;
                return;
            }
            l.Next.forEach(fixRec);
        };
        fixRec(root);
        PhonePrefix.#Root = root;
        return root;
    }

    /**
     * Given the start of an international phone number (without an international dialing prefix such as ""00""; only digits count, other
     * characters are skipped), identify which phone code(s) it can be (longest match of the country code + region prefix).
     * @param {string} internationalNumber The number, ex: ""+46 70 123"".
     * @param {boolean} [matchExact] Only the exact matches (the longest complete prefix found); also the result when the number has more
     * digits than any matching prefix.
     * @returns {{Prefixes: PhonePrefix[]|null, NextChar: number}} Prefixes: null if the input is empty or no digit matches, else the phone
     * codes (highest Rank first; may be empty in exact mode, don't modify it). NextChar: the position in the input of the first character
     * that isn't a part of the prefix, -1 if nothing was parsed.
     */
    static IdentifyEx(internationalNumber, matchExact = false)
    {
        const s = internationalNumber == null ? '' : String(internationalNumber);
        if (!s)
            return { Prefixes: null, NextChar: -1 };
        const root = PhonePrefix.#GetRoot();
        let node = root;
        let exact = node;
        let exactIndex = 0;
        let i;
        for (i = 0; i < s.length; ++i)
        {
            const nexts = node.Next;
            if (!nexts)
                break;
            const v = s.charCodeAt(i) - 48;
            if (v < 0 || v > 9)
                continue;
            const next = nexts[v];
            if (!next)
            {
                matchExact = true;
                break;
            }
            node = next;
            if (node.Exact.length > 0)
            {
                exact = node;
                exactIndex = i + 1;
            }
        }
        if (node === root)
            return { Prefixes: null, NextChar: -1 };
        if (matchExact)
            return { Prefixes: exact.Exact, NextChar: exactIndex };
        if (exact !== node)
        {
            const comb = exact.Exact.concat(node.Partial);
            comb.sort((a, b) => b.Rank - a.Rank);
            return { Prefixes: comb, NextChar: i };
        }
        return { Prefixes: node.Partial, NextChar: i };
    }

    /**
     * Given the start of an international phone number, identify which phone code(s) it can be. Ex: ""+4"" returns all codes starting with 4,
     * ""+46 70 123"" returns Sweden.
     * @param {string} internationalNumber The number, only digits count.
     * @param {boolean} [matchExact] Only the exact matches.
     * @returns {PhonePrefix[]|null} Null if no digit matches, else the phone codes, highest Rank first (don't modify it).
     */
    static Identify(internationalNumber, matchExact = false)
    {
        return PhonePrefix.IdentifyEx(internationalNumber, matchExact).Prefixes;
    }

    /**
     * The phone code of the country of an international phone number: the first (highest ranked, the most populated) match that is a country
     * (the country of the flag iso_data/phone_prefix/{digits}.svg).
     * @param {string} internationalNumber The number, only digits count.
     * @returns {PhonePrefix|null} The phone code (IsoCountry, Name, CountryCode ...), null if unknown.
     */
    static GetCountry(internationalNumber)
    {
        const l = PhonePrefix.Identify(internationalNumber);
        if (l)
            for (const x of l)
                if (x.IsoCountry)
                    return x;
        return null;
    }

    /**
     * Format an international phone number for people: ""+"", the country code, a space, then the rest of the digits in groups of at most
     * 3 digits (a last group of 1 digit joins the group before it), ex: ""+46 701 234 567"", ""+1 684 123 4567"".
     * @param {string} internationalNumber The number, only digits count.
     * @returns {string} The formatted number, the value as is when it has no digits or no known country code.
     */
    static Format(internationalNumber)
    {
        const s = internationalNumber == null ? '' : String(internationalNumber);
        const digits = s.replace(/\D/g, '');
        const l = PhonePrefix.Identify(digits, true);
        const cc = l && l.length > 0 ? l[0].CountryCode : null;
        if (!cc)
            return s.trim();
        const rest = digits.substring(cc.length);
        const groups = [];
        for (let i = 0; i < rest.length; i += 3)
            groups.push(rest.substring(i, i + 3));
        if (groups.length > 1 && groups[groups.length - 1].length === 1)
            groups[groups.length - 2] += groups.pop();
        return '+' + cc + (groups.length > 0 ? ' ' + groups.join(' ') : '');
    }
}
");
            var code = sb.ToString();
            return code;
        }


        public override string ToString() => String.Concat(
            "Currencies: ", IsoCurrency.Currencies.Count
            , ", Countries: ", IsoCountry.Countries.Count
            , ", Languages: ", IsoLanguage.Languages.Count
            , ", Phone prefixes: ", PhonePrefix.Codes.Count
            );

        /// <summary>
        /// Get information about all currencies known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic(WebApiCaches.Globally)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, "Data/{0}", "Currencies", null, "IconTableCurrency", 2)]
        public TableData IsoCurrencyTable(TableDataRequest r) => TableDataTools.Get(r, 30000, IsoCurrency.Currencies);

        /// <summary>
        /// Get information about all countries known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic(WebApiCaches.Globally)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, "Data/{0}", "Countries", null, "IconTableCountry", 1)]
        public TableData IsoCountryTable(TableDataRequest r) => TableDataTools.Get(r, 30000, IsoCountry.Countries);

        /// <summary>
        /// Get information about all languages known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <param name="context"></param>
        /// <returns></returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic(WebApiCaches.Globally)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, "Data/{0}", "Languages", null, "IconTableLanguage", 3)]
        public Task<TableData> IsoLanguageTable(TableDataRequest r, HttpServerRequest context) => TableDataTools.Get(context, r, 30000, IsoLanguage.Languages);


        /// <summary>
        /// Get information about all international phone number prefixes known to the service
        /// </summary>
        /// <param name="r">Parameters</param>
        /// <returns></returns>
        [WebApi("debug/data/{0}")]
        [WebApiAuth(Roles.Debug)]
        [WebApiClientCacheStatic]
        [WebApiRequestCacheStatic(WebApiCaches.Globally)]
        [WebApiCompression("br:Best, deflate:Best, gzip:Best")]
        [WebMenuTable(null, "Data/{0}", "Phone number prefixes", null, "IconTablePhone", 4)]
        public TableData PhonePrefixTable(TableDataRequest r) => TableDataTools.Get(r, 30000, PhonePrefix.Codes);

        const String FlagPrefix = "icons/flags/";
        const String FlagSuffix = ".svg";

        /// <summary>
        /// Urls up to this length are built on the stack
        /// </summary>
        const int MaxStackUrl = 256;

        /// <summary>
        /// Get the handler of a flag icon, the same as Data.TryGetHandler("icons/flags/" + code.FastToLower() + ".svg") with the url built on the stack (no allocation)
        /// </summary>
        /// <param name="code">The country code (or any name)</param>
        /// <returns>The handler or null if there is no such flag</returns>
        IStaticHttpRequestHandler GetFlag(ReadOnlySpan<Char> code)
        {
            var cl = code.Length;
            var l = FlagPrefix.Length + cl + FlagSuffix.Length;
            if (l > MaxStackUrl)
                return Data.TryGetHandler(String.Concat(FlagPrefix, code.ToString().FastToLower(), FlagSuffix));
            Span<Char> url = stackalloc Char[l];
            FlagPrefix.CopyTo(url);
            //  The same chars as FastToLower (invariant culture)
            code.ToLowerInvariant(url.Slice(FlagPrefix.Length, cl));
            FlagSuffix.CopyTo(url.Slice(FlagPrefix.Length + cl));
            return Data.TryGetHandler(url);
        }

        /// <summary>
        /// The same as <paramref name="csv"/>.Split(',').Contains(<paramref name="value"/>) without the split
        /// </summary>
        /// <exception cref="NullReferenceException"><paramref name="csv"/> is null</exception>
        static bool ContainsPart(String csv, String value)
        {
            var s = csv.AsSpan(0, csv.Length);
            if (value == null)
                return false;
            foreach (var r in s.Split(','))
                if (s[r].SequenceEqual(value))
                    return true;
            return false;
        }

        /// <summary>
        /// The same as l?.Where(x => x.IsoCountry != null)?.FirstOrDefault()?.IsoCountry without the enumerators
        /// </summary>
        static String FirstIsoCountry(IReadOnlyList<PhonePrefix> l)
        {
            if (l == null)
                return null;
            var c = l.Count;
            for (int i = 0; i < c; ++i)
            {
                var ic = l[i].IsoCountry;
                if (ic != null)
                    return ic;
            }
            return null;
        }

        /// <summary>
        /// The text before the first '.' (the file name of a request url without the extension)
        /// </summary>
        static ReadOnlySpan<Char> RemoveExtension(ReadOnlySpan<Char> name)
        {
            var i = name.IndexOf('.');
            return i >= 0 ? name.Slice(0, i) : name;
        }

        IHttpRequestHandler HandleCountry(ReadOnlySpan<Char> name)
        {
            if (name.SequenceEqual("explore"))
                return null;
            name = RemoveExtension(name);
            var ci = IsoCountry.TryGetName(name);
            if (ci == null)
                return GetFlag(name) ?? Unknown;
            return GetFlag(ci.Iso3166a2);
        }

        IEnumerable<IHttpServerEndPoint> EnumCountries()
        {
            foreach (var x in IsoCountry.Aliases)
            {
                IHttpServerEndPoint t = GetFlag(x.Value.Iso3166a2);
                if (t != null)
                    yield return new HttpServerEndPoint(
                        String.Concat("iso_data/country/", x.Key, ".svg"),
                        t.Method,
                        t.ClientCacheDuration,
                        t.RequestCacheDuration,
                        t.CompPreference,
                        t.PreCompressed,
                        t.Auth,
                        t.Type,
                        String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                        t.LastModified,
                        t.ETag,
                        t.Mime,
                        null
                        );
            }
        }

        static readonly IReadOnlyDictionary<String, String> LangMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            {  "en", "GB" },
            {  "ko", "KR" },
        }.Freeze();

        /// <summary>
        /// Get the country whose flag represents a language: the country with the same ISO code if the language is spoken there, a hard coded country or the first known country where the language is spoken
        /// </summary>
        /// <returns>The country or null</returns>
        static IsoCountry GetLanguageCountry(IsoLanguage lang)
        {
            var name = lang.Iso639_1;
            //  Same iso
            var ci = IsoCountry.TryGet(name);
            if (ci != null)
            {
                if (!ContainsPart(ci.Languages, name))
                    ci = null;
            }
        //  Hardcoded map
            if ((ci == null) && LangMap.TryGetValue(name, out var cname))
                ci = IsoCountry.TryGet(cname);
            if (ci == null)
            {
                foreach (var x in lang.GetCountries())
                {
                    ci = IsoCountry.TryGet(x);
                    if (ci != null)
                        break;
                }
            }
            return ci;
        }

        IHttpRequestHandler HandleLanguage(ReadOnlySpan<Char> name)
        {
            if (name.SequenceEqual("explore"))
                return null;
            name = RemoveExtension(name);
            var lang = IsoLanguage.TryGet(out var ci, name);
            if (ci != null)
                return GetFlag(ci.Iso3166a2);
            if (lang == null)
            {
                lang = IsoLanguage.TryGetName(name);
                if (lang == null)
                    return Unknown;
            }
            ci = GetLanguageCountry(lang);
            if (ci == null)
                return Unknown;
            return GetFlag(ci.Iso3166a2);
        }


        IEnumerable<IHttpServerEndPoint> EnumLanguages()
        {
            foreach (var x in IsoCountry.Countries)
            {
                var ll = x.Languages;
                if (ll == null)
                    continue;
                var cc = x.Iso3166a2;
                IHttpServerEndPoint t = GetFlag(cc);
                if (t == null)
                    continue;
                //  The same parts as ll.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), without the split
                var lll = ll.Length;
                for (int s = 0; ;)
                {
                    var e = ll.IndexOf(',', s);
                    if (e < 0)
                        e = lll;
                    var url = GetLanguageUrl(ll, s, e, cc);
                    s = e + 1;
                    if (url != null)
                        yield return new HttpServerEndPoint(
                        url,
                        t.Method,
                        t.ClientCacheDuration,
                        t.RequestCacheDuration,
                        t.CompPreference,
                        t.PreCompressed,
                        t.Auth,
                        t.Type,
                        String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                        t.LastModified,
                        t.ETag,
                        t.Mime,
                        null
                        );
                    if (e >= lll)
                        break;
                }
            }
            foreach (var ln in IsoLanguage.Aliases)
            {
                var ci = GetLanguageCountry(ln.Value);
                if (ci != null)
                {
                    IHttpServerEndPoint t = GetFlag(ci.Iso3166a2);
                    if (t == null)
                        continue;
                    yield return new HttpServerEndPoint(
                        String.Concat("iso_data/language/", ln.Key, ".svg"),
                        t.Method,
                        t.ClientCacheDuration,
                        t.RequestCacheDuration,
                        t.CompPreference,
                        t.PreCompressed,
                        t.Auth,
                        t.Type,
                        String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                        t.LastModified,
                        t.ETag,
                        t.Mime,
                        null
                        );
                }
            }
        }



        /// <summary>
        /// The same as String.Concat("iso_data/language/", part, '-', cc, ".svg") where part is the trimmed text from <paramref name="s"/> to <paramref name="e"/> (one allocation)
        /// </summary>
        /// <returns>The url or null if the trimmed part is empty</returns>
        static String GetLanguageUrl(String ll, int s, int e, String cc)
        {
            const String prefix = "iso_data/language/";
            var part = ll.AsSpan(s, e - s).Trim();
            if (part.IsEmpty)
                return null;
            var pl = part.Length;
            var l = prefix.Length + pl + 1 + cc.Length + FlagSuffix.Length;
            Span<Char> b = l <= MaxStackUrl ? stackalloc Char[l] : new Char[l];
            prefix.CopyTo(b);
            var o = prefix.Length;
            part.CopyTo(b.Slice(o));
            o += pl;
            b[o++] = '-';
            cc.CopyTo(b.Slice(o));
            FlagSuffix.CopyTo(b.Slice(o + cc.Length));
            return new String(b);
        }

        /// <summary>
        /// The flag of a currency: the flag of the (biggest) country using it (<see cref="IsoCurrency.Country"/>, "EU" for the Euro), else the unknown icon
        /// </summary>
        /// <param name="name">The ISO 4217 code followed by an extension, ex: "sek.svg"</param>
        IHttpRequestHandler HandleCurrency(ReadOnlySpan<Char> name)
        {
            if (name.SequenceEqual("explore"))
                return null;
            name = RemoveExtension(name);
            var cur = IsoCurrency.TryGet(name.ToString());
            var cc = cur?.Country;
            if (String.IsNullOrEmpty(cc))
                return Unknown;
            return GetFlag(cc) ?? Unknown;
        }

        IEnumerable<IHttpServerEndPoint> EnumCurrencies()
        {
            foreach (var x in IsoCurrency.Currencies)
            {
                var cc = x.Country;
                if (String.IsNullOrEmpty(cc))
                    continue;
                IHttpServerEndPoint t = GetFlag(cc);
                if (t != null)
                    yield return new HttpServerEndPoint(
                        String.Concat("iso_data/currency/", x.Iso4217.FastToLower(), ".svg"),
                        t.Method,
                        t.ClientCacheDuration,
                        t.RequestCacheDuration,
                        t.CompPreference,
                        t.PreCompressed,
                        t.Auth,
                        t.Type,
                        String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                        t.LastModified,
                        t.ETag,
                        t.Mime,
                        null
                        );
            }
        }

        IHttpRequestHandler HandlePhonePrefix(ReadOnlySpan<Char> name)
        {
            if (name.SequenceEqual("explore"))
                return null;
            name = RemoveExtension(name);
            try
            {
                var ci = IsoCountry.TryGet(FirstIsoCountry(PhonePrefix.Identify(out _, name)));
                if (ci == null)
                    return GetFlag(name) ?? Unknown;
                return GetFlag(ci.Iso3166a2);
            }catch
            {
                return GetFlag(name) ?? Unknown;
            }
        }

        IEnumerable<IHttpServerEndPoint> EnumPhonePrefixes()
        {
            foreach (var x in PhonePrefix.Codes)
            {
                var name = x.CountryCode;
                var ci = IsoCountry.TryGet(FirstIsoCountry(PhonePrefix.Identify(out _, name)));
                if (ci != null)
                {
                    IHttpServerEndPoint t = GetFlag(ci.Iso3166a2);
                    if (t != null)
                    {
                        yield return new HttpServerEndPoint(
                            String.Concat("iso_data/phone_prefix/", name, ".svg"),
                            t.Method,
                            t.ClientCacheDuration,
                            t.RequestCacheDuration,
                            t.CompPreference,
                            t.PreCompressed,
                            t.Auth,
                            t.Type,
                            String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                            t.LastModified,
                            t.ETag,
                            t.Mime,
                            null
                            );
                        yield return new HttpServerEndPoint(
                            String.Concat("iso_data/phone_prefix/+", name, ".svg"),
                            t.Method,
                            t.ClientCacheDuration,
                            t.RequestCacheDuration,
                            t.CompPreference,
                            t.PreCompressed,
                            t.Auth,
                            t.Type,
                            String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                            t.LastModified,
                            t.ETag,
                            t.Mime,
                            null
                            );
                    }
                }
                var rp = x.RegionPrefix;
                if (String.IsNullOrEmpty(rp))
                    continue;
                //  The same parts as rp.Split(','), without the split
                var rpl = rp.Length;
                for (int s = 0; s <= rpl; )
                {
                    var e = rp.IndexOf(',', s);
                    if (e < 0)
                        e = rpl;
                    name = String.Concat(x.CountryCode, rp.AsSpan(s, e - s));
                    s = e + 1;
                    ci = IsoCountry.TryGet(FirstIsoCountry(PhonePrefix.Identify(out _, name)));
                    if (ci != null)
                    {
                        IHttpServerEndPoint t = GetFlag(ci.Iso3166a2);
                        if (t != null)
                        {
                            yield return new HttpServerEndPoint(
                                String.Concat("iso_data/phone_prefix/", name, ".svg"),
                                t.Method,
                                t.ClientCacheDuration,
                                t.RequestCacheDuration,
                                t.CompPreference,
                                t.PreCompressed,
                                t.Auth,
                                t.Type,
                                String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                                t.LastModified,
                                t.ETag,
                                t.Mime,
                                null
                                );
                            yield return new HttpServerEndPoint(
                                String.Concat("iso_data/phone_prefix/+", name, ".svg"),
                                t.Method,
                                t.ClientCacheDuration,
                                t.RequestCacheDuration,
                                t.CompPreference,
                                t.PreCompressed,
                                t.Auth,
                                t.Type,
                                String.Concat("[Internal redirect] => ", t.Uri, " @ ", t.Location), t.Size,
                                t.LastModified,
                                t.ETag,
                                t.Mime,
                                null
                                );
                        }
                    }
                }
            }
        }


        public String[] OnlyForPrefixes { get; } = ["iso_data/"];


        public IHttpRequestHandler Handler(HttpServerRequest context)
        {
            //if (!context.LocalUrl.FastStartsWith("iso_data/"))
                //return null;
            //  Same as context.LocalUrl.Substring(9) and ordinal starts with tests, the sub paths are spans (the flag urls are built on the stack, no allocation)
            var localUrl = context.LocalUrl;
            //  Substring throws the same exception as before if the url is too short
            var url = localUrl.Length >= 9 ? localUrl.AsSpan(9) : localUrl.Substring(9);
            if (url.StartsWith("country/", StringComparison.Ordinal))
                return HandleCountry(url.Slice(8));
            if (url.StartsWith("language/", StringComparison.Ordinal))
                return HandleLanguage(url.Slice(9));
            if (url.StartsWith("phone_prefix/", StringComparison.Ordinal))
                return HandlePhonePrefix(url.Slice(13));
            if (url.StartsWith("currency/", StringComparison.Ordinal))
                return HandleCurrency(url.Slice(9));
            return null;
        }

        static readonly String ImpLocation = "[Implicit Folder] from " + typeof(IsoDataHttpServerModule).Name;




        //static readonly IHttpServerEndPoint BaseFolder = new HttpServerEndPoint("iso_data", ImpLocation, Lwt);
        static readonly IHttpServerEndPoint CountryFolder = new HttpServerEndPoint("iso_data/country", ImpLocation, AsmTime, AsmETag);
        static readonly IHttpServerEndPoint LanguageFolder = new HttpServerEndPoint("iso_data/language", ImpLocation, AsmTime, AsmETag);
        static readonly IHttpServerEndPoint PhonePrefixFolder = new HttpServerEndPoint("iso_data/phone_prefix", ImpLocation, AsmTime, AsmETag);
        static readonly IHttpServerEndPoint CurrencyFolder = new HttpServerEndPoint("iso_data/currency", ImpLocation, AsmTime, AsmETag);





        public IEnumerable<IHttpServerEndPoint> EnumEndPoints(string root = null)
        {
            if (root == null)
            {
                yield return CountryFolder;
                yield return LanguageFolder;
                yield return PhonePrefixFolder;
                yield return CurrencyFolder;
                foreach (var x in EnumCountries())
                    yield return x;
                foreach (var x in EnumLanguages())
                    yield return x;
                foreach (var x in EnumPhonePrefixes())
                    yield return x;
                foreach (var x in EnumCurrencies())
                    yield return x;
            }
            else
            {
                if (root.FastStartsWith("iso_data/"))
                {
                    if (root.Length == 9)
                    {
                        yield return CountryFolder;
                        yield return LanguageFolder;
                        yield return PhonePrefixFolder;
                        yield return CurrencyFolder;
                    }
                    else
                    {
                        root = root.Substring(9);
                        if (root.FastEquals("country/"))
                        {
                            foreach (var x in EnumCountries())
                                yield return x;
                        }
                        else
                        {
                            if (root.FastEquals("language/"))
                            {
                                foreach (var x in EnumLanguages())
                                    yield return x;
                            }else
                            {
                                if (root.FastEquals("phone_prefix/"))
                                {
                                    foreach (var x in EnumPhonePrefixes())
                                        yield return x;
                                }
                                else if (root.FastEquals("currency/"))
                                {
                                    foreach (var x in EnumCurrencies())
                                        yield return x;
                                }
                            }
                        }
                    }

                }
            }


        }


    }

}
