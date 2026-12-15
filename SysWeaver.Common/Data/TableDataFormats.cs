namespace SysWeaver.Data
{
    /// <summary>
    /// The built in formats that can be used in a <see cref="TableDataColumn.Format"/> string.
    /// </summary>
    /// <remarks>
    /// The format string is the name of the format followed by the arguments, separated by ';', ex: "Number;2;{0}%".
    /// The name (not the numeric value) is used by the web client, so names must not be changed.
    /// Typically created using one of the attributes derived from <see cref="TableDataRawFormatAttribute"/>.
    /// </remarks>
    public enum TableDataFormats
    {
        /// <summary>
        /// First argument is the text formatting:
        /// {0} = Value.
        /// {1} = Next value (must exist). 
        /// The second argument is the         /// text|title|getUri|icon[|confirm|visible[|done[|final]]]
        /// The optional confirm and visible parts are set by <see cref="TableDataActionsExAttribute"/> (and <see cref="TableDataActionsFullAttribute"/>): formatting. 
        /// {0} = Formatted value.
        /// {1} = Next value (must exist). 
        /// {2} = Value before formatting.
        /// The third argument is the click to copy formatting (with the same arguments as the title), if missing the value before formatting is copied, if empty nothing is copied.
        /// </summary>
        Default = 0,
        /// <summary>
        /// The first argument is the number of decimals. 
        /// The second argument is the text formatting.
        /// {0} = Formatted value (decimals and thousands separator applied)
        /// {1} = Next value (must exist). 
        /// {2} = Value before formatting.
        /// The third argument is the title formatting:
        /// {0} = Formatted value (decimals and thousands separator applied)
        /// {1} = Next value (must exist). 
        /// {2} = Value before formatting.
        /// {3} = The text (after formatting). 
        /// If the fourth argument is true, the original value will be copied to the clipboard on click.
        /// The optional fifth argument is a currency (ISO 4217 code) format, if not empty the value is an amount in that currency (see <see cref="TableDataCurrencyAttribute"/>):
        /// {0} = Formatted value.
        /// {1} = Next value (must exist).
        /// {2} = Value before formatting.
        /// </summary>
        Number,
        /// <summary>
        /// First argument is the string format of the text to display where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// Second argument is the string format of the url where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The text (after formatting). 
        /// Third argument is the string format of the title where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The text (after formatting). 
        /// {3} = The url (after formatting). 
        /// </summary>
        Url,

        /// <summary>
        /// List of tags separated by a comma, ex: "Banana, Apple, Orange". 
        /// An optional value can be present using a colon, ex: "Banana:Yellow, Apple:Green, Orange:Orange". 
        /// First argument is the value formatting: 
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange". 
        /// Second argument is the title formatting: 
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange". 
        /// {3} = The text (after formatting). 
        /// Third argument is the click to copy formatting: 
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange". 
        /// {3} = The text (after formatting). 
        /// {4} = The title (after formatting).
        /// Fourth argument: "true" = clicking the cell copies the raw value.
        /// Fifth argument: "Auth" = the value is an auth requirement (<see cref="TableDataAuthAttribute"/>): null = open to anyone (an accent "Open" tag),
        /// "" = any signed in user (a tag), else the tokens where one is required.
        /// </summary>
        Tags,

        /// <summary>
        /// The type and format is found in the next column instead of in the header, the next column value must be "TypeName|Format"
        /// </summary>
        PerRowFormat,

        /// <summary>
        /// Format the value using bytes, KB, MB and so on
        /// </summary>
        ByteSize,

        /// <summary>
        /// Format the value using bytes/s, KB/s, MB/s and so on
        /// </summary>
        ByteSpeed,

        /// <summary>
        /// Add a boolean toggle button.
        /// First argument is the true text.
        /// {0} is the value (its first part when it is a comma separated string).
        /// {1} is the next value.
        /// Optionally {2} to {x} are the following comma separated parts of the value (ex: "token,who": {0} = token, {2} = who).
        /// Second argument is the false text.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// Third argument is the true title.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// Fourth argument is the false title.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// Fifth argument is the toggle api call.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// Sixth argument (optional) is the question asked before switching off (empty: none).
        /// Seventh argument (optional, opt in) is the reason of a disabled row: a value that starts with '!' ("!true", "!false") shows its state but
        /// can't be switched, see <see cref="TableDataBooleanToggleAttribute"/>.
        /// </summary>
        Toggle,

        /// <summary>
        /// Action buttons.
        /// Each argument is a button, the button is a string with the following format:
        /// text|title|getUri|icon[|confirm|visible[|done[|final]]]
        /// The optional confirm and visible parts are set by <see cref="TableDataActionsExAttribute"/> (all three by <see cref="TableDataActionsFullAttribute"/>):
        /// confirm = the confirmation question (empty = the renderer decides, "-" = never ask),
        /// visible = empty for always visible, else the action is hidden on a row when the formatted text is empty, "0", "false" or "no".
        /// done = the text shown after the action succeeded (empty = the generic text), set by <see cref="TableDataActionsFullAttribute"/>.
        /// final = the declared flags, comma separated: "final" when the action ends or removes the row's item (Delete, Kill, Withdraw ...), "main" for a main action of the row (the button of a row with a menu), else empty;
        /// set by <see cref="TableDataActionsFullAttribute"/> (<see cref="TableDataActionFlags.Final"/>, <see cref="TableDataActionFlags.Main"/>). Without the part the action is neither.
        /// {0} is the value (its first part when it is a comma separated string).
        /// {1} is the next value.
        /// Optionally {2} to {x} are the following comma separated parts of the value (ex: "token,who": {0} = token, {2} = who).
        /// </summary>
        Actions,


        /// <summary>
        /// First argument is the string format of the image source url where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// Second argument is the string format of the url where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image source url (after formatting). 
        /// Third argument is the string format of the title where: 
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The image source url (after formatting). 
        /// {3} = The url (after formatting).
        /// Fourth and fifth arguments are the max width and max height of the image (ignored if zero or less).
        /// The sixth argument is a prefix to add to relative image urls.
        /// The optional seventh argument is the rounding of the corners in percent [0, 100] (0 square, 100 round: border-radius rounding * 0.5%),
        /// the optional eighth argument the width of a border around the image in px [0, 8] (0 none), see <see cref="TableDataImgAttribute"/>.
        /// </summary>
        Img,

        /// <summary>
        /// Format as duration.
        /// The first and second arguments are the text and title formatting, the third the click to copy formatting and the fourth a text to replace an exact zero with.
        /// </summary>
        Duration,

        /// <summary>
        /// Format as json, only the first line (or max length) is shown.
        /// Full text on hover (and click).
        /// </summary>
        Json,

        /// <summary>
        /// Format as multiline text, only the first line (or max length) is shown.
        /// </summary>
        Text,

        /// <summary>
        /// Format as multiline Markdown, only the first line (or max length) is shown.
        /// </summary>
        MD,

        /// <summary>
        /// Format a DateTime value as the dynamic measure time since the time
        /// </summary>
        Uptime,

        /// <summary>
        /// Format a string value as a web color
        /// </summary>
        WebColor,

        /// <summary>
        /// A colored mark (a dot, a ring or a double ring) whose color is a hash of a text (Sw.Color.Hash: the same text always has the same
        /// color), before an optional text; see <see cref="TableDataHashColorAttribute"/>
        /// </summary>
        HashColor,

        /// <summary>
        /// A read only boolean with its own words and icons, see <see cref="TableDataBooleanAttribute"/>.
        /// The first argument is the text when true, the second the text when false (empty: the default translated "True" / "False").
        /// The third argument is the icon when true, the fourth the icon when false (a Sw icon name; empty: the default check box mark, "-": no icon).
        /// The fifth argument is the title (tool tip) when true, the sixth the title when false (empty: none).
        /// In the texts and titles: {0} = The value, {1} = Next value (must exist).
        /// </summary>
        Boolean,

        /// <summary>
        /// The time left until a date (a DateTime value), kept up to date, ex: "9 hours", "2 days", see <see cref="TableDataCountdownAttribute"/>.
        /// The first argument is the text template ({0} = the time left, ex: "in {0}"; empty: "{0}").
        /// The second argument is the text when the date has passed (empty: the default translated "Now").
        /// The tool tip is the date (the time zone of the user).
        /// </summary>
        Countdown,

    }


    public static class TableDataFormat
    {
        public static readonly string Url = TableDataUrlAttribute.Default.Value;
        public static readonly string Percentage = TableDataNumberAttribute.Percentage.Value;
        public static readonly string Multiplier = TableDataNumberAttribute.Multiplier.Value;
        public static readonly string IsoCountry = TableDataIsoCountryAttribute.Default.Value;
        public static readonly string IsoCurrency = TableDataIsoCurrencyAttribute.Default.Value;
        public static readonly string IsoLanguage = TableDataIsoLanguageAttribute.Default.Value;
        public static readonly string Phone = TableDataPhoneAttribute.Default.Value;
        public static readonly string UserAgent = TableDataUserAgentAttribute.Default.Value;
        public static readonly string Wikipedia = TableDataWikipediaAttribute.Default.Value;

        public static readonly string Google = TableDataGoogleSearchAttribute.Default.Value;

        public static readonly string Mime = TableDataMimeAttribute.Default.Value;

        public static readonly string Encoding = TableDataEncodingAttribute.Default.Value;


        public static readonly string Ip = TableDataIpAttribute.Default.Value;




    }


}
