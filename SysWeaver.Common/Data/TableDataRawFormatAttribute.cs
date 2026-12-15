using System;
using System.Globalization;
using System.Linq;

namespace SysWeaver.Data
{
    /// <summary>
    /// Format hint, the value is copied to <see cref="TableDataColumn.Format"/> and interpreted by the renderer (the web client).
    /// Base class of all the table data format attributes.
    /// </summary>
    /// <remarks>
    /// The format string is the name of a <see cref="TableDataFormats"/> value followed by the options, all separated with ';'.
    /// Since ';' is used as the separator, options can't contain a ';'.
    /// Only one format attribute can be applied to a member.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataRawFormatAttribute : Attribute
    {
        /// <summary>
        /// Use a raw format string.
        /// </summary>
        /// <param name="value">The format string, ex: "Number;2"</param>
        public TableDataRawFormatAttribute(String value)
        {
            Value = value;
        }

        /// <summary>
        /// Build a format string from a format and options.
        /// </summary>
        /// <param name="format">The format</param>
        /// <param name="options">The format specific options (converted using ToString with the invariant culture, null is converted to an empty string), see <see cref="TableDataFormats"/> for details</param>
        public TableDataRawFormatAttribute(TableDataFormats format, params Object[] options)
        {
            String opt = "";
            if ((options != null) && (options.Length > 0))
                opt = ";" + String.Join(';', options.Select(x => x is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : (x?.ToString() ?? "")));
            Value = format + opt;
        }

        /// <summary>
        /// The format string, ex: "Number;2;{0};Raw: {2};True"
        /// </summary>
        public readonly String Value;

        /// <summary>
        /// The texts of the format that are translated to the language of the request (null: none), copied to <see cref="TableDataColumn.Texts"/>.
        /// Set by the derived attributes that show words (ex: <see cref="TableDataBooleanAttribute"/>).
        /// </summary>
        public TableDataColumnText[] Texts { get; protected set; }

        /// <summary>
        /// The translatable texts of a format: the non empty texts that are not null, with their translator context.
        /// </summary>
        /// <param name="textAndContext">Pairs of a text and its context (what it is, for the translator)</param>
        /// <returns>The texts, null if there are none</returns>
        protected static TableDataColumnText[] MakeTexts(params String[] textAndContext)
        {
            var l = textAndContext?.Length ?? 0;
            if (l < 2)
                return null;
            var res = new System.Collections.Generic.List<TableDataColumnText>(l >> 1);
            for (int i = 0; i + 1 < l; i += 2)
            {
                var t = textAndContext[i];
                if (String.IsNullOrWhiteSpace(t) || !t.Any(Char.IsLetter))
                    continue;
                res.Add(new TableDataColumnText(t, textAndContext[i + 1]));
            }
            return res.Count > 0 ? res.ToArray() : null;
        }

        /// <summary>
        /// The translatable texts of action buttons (<see cref="TableDataFormats.Actions"/>): the text, the title (tool tip) and, when the
        /// buttons have them, the confirmation question and the done text of every button.
        /// </summary>
        /// <param name="buttons">The button strings, <paramref name="stride"/> strings per button: "text", "title", "url", "icon" [, "confirm", "visible" [, "done"]]</param>
        /// <param name="stride">The number of strings per button (4, 6 or 7)</param>
        /// <returns>The texts, null if there are none</returns>
        protected static TableDataColumnText[] ActionTexts(String[] buttons, int stride)
        {
            var l = buttons?.Length ?? 0;
            if ((l <= 0) || (stride < 4))
                return null;
            var pairs = new System.Collections.Generic.List<String>();
            for (int i = 0; i + stride <= l; i += stride)
            {
                pairs.Add(buttons[i]);
                pairs.Add("The text of an action button in a row of a table");
                pairs.Add(buttons[i + 1]);
                pairs.Add("The tool tip of an action button in a row of a table: what a click does");
                if (stride >= 5)
                {
                    pairs.Add(buttons[i + 4]);
                    pairs.Add("The question asked before an action of a row of a table is done (a line break separates the question from its explanation)");
                }
                if (stride >= 7)
                {
                    pairs.Add(buttons[i + 6]);
                    pairs.Add("The text shown after an action of a row of a table was done");
                }
            }
            return MakeTexts(pairs.ToArray());
        }
    }


}



