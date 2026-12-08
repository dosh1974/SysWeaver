using System;

namespace SysWeaver.Data
{

    #region Text 

    /// <summary>
    /// Format values (ISO 3166 alpha-2 country codes) as the flag of the country and the code, a link to information about the country.
    /// The flag comes from the IsoDataModule (iso_data/country/), without it only the code is shown.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIsoCountryAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataIsoCountryAttribute();

        /// <summary>
        /// Format values (ISO 3166 alpha-2 country codes) as the flag of the country and the code, a link to information about the country.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataIsoCountryAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.ExternalInfoRoot + "country/{0}",
                  "Click show information about the country with the ISO 3166 Alpha 2 country code: {0}",
                  "../iso_data/country/{_0}.svg"
            )
        {
        }
    }

    /// <summary>
    /// Format values (ISO 4217 currency codes) as the flag of the (biggest) country using the currency and the code, a link to information about the currency.
    /// The flag comes from the IsoDataModule (iso_data/currency/), without it only the code is shown.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIsoCurrencyAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataIsoCurrencyAttribute();

        /// <summary>
        /// Format values (ISO 4217 currency codes) as the flag of the (biggest) country using the currency and the code, a link to information about the currency.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataIsoCurrencyAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.ExternalInfoRoot + "currency/{0}",
                  "Click show information about the currency with the ISO 4217 currency code: {0}",
                  "../iso_data/currency/{_0}.svg"
            )
        {
        }
    }

    /// <summary>
    /// Format values (language codes: ISO 639-1, optionally with a region, ex: "sv", "en-US") as a flag for the language and the code, a link to information about the language.
    /// The flag comes from the IsoDataModule (iso_data/language/), without it only the code is shown.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIsoLanguageAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataIsoLanguageAttribute();


        /// <summary>
        /// Format values (language codes: ISO 639-1, optionally with a region, ex: "sv", "en-US") as a flag for the language and the code, a link to information about the language.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataIsoLanguageAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.ExternalInfoRoot + "language/{0}",
                  "Click show information about the language with the code: {0}",
                  "../iso_data/language/{0}.svg"
            )
        {
        }
    }

    /// <summary>
    /// Format values (international phone numbers, ex: "+46 701234567") as the flag of the country of the number and the number.
    /// The flag comes from the IsoDataModule (iso_data/phone_prefix/, the longest matching country code and region prefix, the most populated country
    /// when several share it), without it only the number is shown. Only the digits of the number are used in the icon and the link ({#0}), so spaces,
    /// dashes and brackets don't matter.
    /// The web client (with iso_data/phone_prefixes.js of the IsoDataModule) shows the number grouped ("+46 701 234 567": a space after the country
    /// code, then groups of at most 3 digits, a last group of 1 digit joins the one before); the flag links to information about the country of the
    /// number, the number to a lookup of the number (<see cref="TableDataConsts.PhoneLookupFormat"/>: externalInfo/phone/{digits}).
    /// Other clients (and the web client without the IsoDataModule) show the value as is, the flag and the number one link to the lookup.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataPhoneAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataPhoneAttribute();


        /// <summary>
        /// Format values (international phone numbers, ex: "+46 701234567") as the flag of the country of the number and the number, a link to a lookup of the number (the web client: the flag links to the country).
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataPhoneAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.PhoneLookupFormat,
                  "Click to look up the phone number {0}",
                  "../iso_data/phone_prefix/{#0}.svg",
                  "Phone"
            )
        {
        }
    }

    /// <summary>
    /// Format values (user agent strings) as a link to information about the user agent.
        /// The server sends the full string, Sw.Cells shows it short ("Edge 140 on Windows") with the full string in the tool tip.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataUserAgentAttribute : TableDataRawFormatAttribute
    {
        public static readonly TableDataRawFormatAttribute Default = new TableDataUserAgentAttribute();

        /// <summary>
        /// Format values (user agent strings) as a link to information about the user agent.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataUserAgentAttribute(String textFormat = "{0}")
            : base(
                  TableDataFormats.Url,
                  textFormat,
                  TableDataConsts.ExternalInfoRoot + "useragent/{0}",
                  "Click show information about this user agent",
                  "UserAgent"
            )
        {
        }
    }
   

    /// <summary>
    /// Format values as a link to a wikipedia page.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataWikipediaAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataWikipediaAttribute();

        /// <summary>
        /// Format values as a link to a wikipedia page.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        /// <param name="searchFormat">The wikipedia page name format, {0} = This value.</param>
        public TableDataWikipediaAttribute(String textFormat = "{0}", String searchFormat = "{0}")
            : base(
                  textFormat,
                  String.Format(TableDataConsts.WikipediaFormat, searchFormat ?? "{0}"),
                  String.Format(TableDataConsts.WikipediaTitleFormat, searchFormat ?? "{0}")
            )
        {
        }
    }

    /// <summary>
    /// Format values as a link to a google search.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataGoogleSearchAttribute : TableDataUrlAttribute
    {

        public static new readonly TableDataRawFormatAttribute Default = new TableDataGoogleSearchAttribute();

        /// <summary>
        /// Format values as a link to a google search.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        /// <param name="searchFormat">The search term format, {0} = This value.</param>
        public TableDataGoogleSearchAttribute(String textFormat = "{0}", String searchFormat = "{0}")
            : base(
                  textFormat,
                  String.Format(TableDataConsts.GoogleSearchFormat, searchFormat ?? "{0}"),
                  String.Format(TableDataConsts.GoogleSearchTitleFormat, searchFormat ?? "{0}")
            )
        {
        }
    }

    /// <summary>
    /// Format values (file extensions without the leading dot) as a link to a google search about the file extension.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataFileExtensionAttribute : TableDataGoogleSearchAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataFileExtensionAttribute();


        /// <summary>
        /// Format values (file extensions without the leading dot) as a link to a google search about the file extension.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataFileExtensionAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.FileExtensionSearchFormat
            )
        {
        }
    }


    /// <summary>
    /// Format values (mime types) as a link to a google search about the mime type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataMimeAttribute : TableDataGoogleSearchAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataMimeAttribute();

        /// <summary>
        /// Format values (mime types) as a link to a google search about the mime type.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataMimeAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.MimeSearchFormat
            )
        {
        }
    }


    /// <summary>
    /// Format values (text encoding names) as a link to a google search about the text encoding.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataEncodingAttribute : TableDataGoogleSearchAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataEncodingAttribute();


        /// <summary>
        /// Format values (text encoding names) as a link to a google search about the text encoding.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataEncodingAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.EncodingSearchFormat
            )
        {
        }
    }


    /// <summary>
    /// Format values (IP addresses) as a link to information about the IP address.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIpAttribute : TableDataUrlAttribute
    {
        public static new readonly TableDataRawFormatAttribute Default = new TableDataIpAttribute();


        /// <summary>
        /// Format values (IP addresses) as a link to information about the IP address.
        /// </summary>
        /// <param name="textFormat">The text to display, {0} = This value.</param>
        public TableDataIpAttribute(String textFormat = "{0}")
            : base(
                  textFormat,
                  TableDataConsts.ExternalInfoRoot + "ip/{0}",
                  "Click show information about the IP \"{0}\""
            )
        {
        }
    }

    #endregion// Text

    #region Image

    /// <summary>
    /// Format values (ISO 3166 alpha-2 country codes) as a country flag linking to information about the country.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIsoCountryImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values (ISO 3166 alpha-2 country codes) as a country flag linking to information about the country.
        /// </summary>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataIsoCountryImageAttribute(int rounding = 0, int border = 0)
            : base(
                  "../iso_data/country/{_0}.svg",
                  TableDataConsts.ExternalInfoRoot + "country/{0}",
                  "Click show information about the country with the ISO 3166 Alpha 2 country code: {0}", TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }

    /// <summary>
    /// Format values (ISO language codes) as a language flag.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataIsoLanguageImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values (ISO language codes) as a language flag.
        /// </summary>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataIsoLanguageImageAttribute(int rounding = 0, int border = 0)
            : base(
                  "../iso_data/language/{_0}.svg",
                  null,
                  null, TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }



    /// <summary>
    /// Format values as a wikipedia icon linking to a wikipedia page.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataWikipediaImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values as a wikipedia icon linking to a wikipedia page.
        /// </summary>
        /// <param name="searchFormat">The wikipedia page name format, {0} = This value.</param>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataWikipediaImageAttribute(String searchFormat = "{0}", int rounding = 0, int border = 0)
            : base(
                  "../icons/external/Wikipedia.svg",
                  String.Format(TableDataConsts.WikipediaFormat, searchFormat ?? "{0}"),
                  String.Format(TableDataConsts.WikipediaTitleFormat, searchFormat ?? "{0}"), TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }

    /// <summary>
    /// Format values as a google search icon linking to a google search.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataGoogleSearchImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values as a google search icon linking to a google search.
        /// </summary>
        /// <param name="searchFormat">The search term format, {0} = This value.</param>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataGoogleSearchImageAttribute(String searchFormat = "{0}", int rounding = 0, int border = 0)
            : base(
                  "../icons/external/GoogleSearch.svg",
                  String.Format(TableDataConsts.GoogleSearchFormat, searchFormat ?? "{0}"),
                  String.Format(TableDataConsts.GoogleSearchTitleFormat, searchFormat ?? "{0}"), TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }


    /// <summary>
    /// Format values (file extensions without the leading dot) as a file type icon linking to a google search about the file extension.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataFileExtensionImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values (file extensions without the leading dot) as a file type icon linking to a google search about the file extension.
        /// </summary>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataFileExtensionImageAttribute(int rounding = 0, int border = 0)
            : base(
                  "../icons/ext/{_0}.svg",
                  String.Format(TableDataConsts.GoogleSearchFormat, TableDataConsts.FileExtensionSearchFormat),
                  String.Format(TableDataConsts.GoogleSearchTitleFormat, TableDataConsts.FileExtensionSearchFormat), TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }


    /// <summary>
    /// Format values as a google maps icon linking to a google maps place page.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class TableDataGoogleMapsPlaceImageAttribute : TableDataImgAttribute
    {
        /// <summary>
        /// Format values as a google maps icon linking to a google maps place page.
        /// </summary>
        /// <param name="searchFormat">The place format, {0} = This value.</param>
        /// <param name="rounding">The rounding of the image corners in percent [0, 100], see <see cref="TableDataImgAttribute.Rounding"/></param>
        /// <param name="border">The width of the border around the image in px [0, 8], see <see cref="TableDataImgAttribute.Border"/></param>
        public TableDataGoogleMapsPlaceImageAttribute(String searchFormat = "{0}", int rounding = 0, int border = 0)
            : base(
                  "../icons/external/GoogleMaps.svg",
                  String.Format(TableDataConsts.GoogleMapsPlaceFormat, searchFormat ?? "{0}"),
                  String.Format(TableDataConsts.GoogleMapsPlaceTitleFormat, searchFormat ?? "{0}"), TableDataConsts.ImgMaxWidth, TableDataConsts.ImgMaxHeight, null, rounding, border
            )
        {
        }
    }


    #endregion//Image


}



