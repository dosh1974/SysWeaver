using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Show a boolean (read only) with its own words and / or icons instead of the default checked "True" / unchecked "False", ex:
    /// [TableDataBoolean("Yes", "No")] or [TableDataBoolean("Enabled", "Disabled", "check", "-")].
    /// The words are translated to the language of the request (see <see cref="TableDataColumn.Texts"/>); the icons are Sw icon names.
    /// </summary>
    /// <remarks>
    /// The value still filters and sorts as a boolean; a null value (a nullable column) shows nothing.
    /// For an editable boolean (a click toggles it) use <see cref="TableDataBooleanToggleAttribute"/>.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataBooleanAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Show a boolean (read only) with its own words and / or icons.
        /// </summary>
        /// <param name="trueText">The text when the value is true (null: the default translated "True"). {0} is the value, {1} the next value.</param>
        /// <param name="falseText">The text when the value is false (null: the default translated "False"). {0} is the value, {1} the next value.</param>
        /// <param name="trueIcon">The icon when the value is true: a Sw icon name (ex: "check"), null for the default check box mark, "-" for no icon.</param>
        /// <param name="falseIcon">The icon when the value is false: a Sw icon name (ex: "close"), null for the default empty check box, "-" for no icon.</param>
        /// <param name="trueTitle">The title (tool tip) when the value is true (null: none). {0} is the value, {1} the next value.</param>
        /// <param name="falseTitle">The title (tool tip) when the value is false (null: none). {0} is the value, {1} the next value.</param>
        /// <param name="context">What the value is, for the translator of the texts (ex: "If the phone number can receive SMS"), null: none.
        /// Can't contain ';'.</param>
        public TableDataBooleanAttribute(String trueText = null, String falseText = null, String trueIcon = null, String falseIcon = null, String trueTitle = null, String falseTitle = null, String context = null)
            : base(TableDataFormats.Boolean, trueText, falseText, trueIcon, falseIcon, trueTitle, falseTitle)
        {
            var c = String.IsNullOrWhiteSpace(context) ? "" : (" The value is: " + context.Trim());
            Texts = MakeTexts(
                trueText, "The text of a table cell when a yes / no value is true (yes)." + c,
                falseText, "The text of a table cell when a yes / no value is false (no)." + c,
                trueTitle, "The tool tip of a table cell when a yes / no value is true (yes)." + c,
                falseTitle, "The tool tip of a table cell when a yes / no value is false (no)." + c);
        }
    }
}
