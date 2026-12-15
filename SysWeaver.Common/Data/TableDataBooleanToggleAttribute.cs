using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Add a boolean toggle button.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataBooleanToggleAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Add a boolean toggle button.
        /// </summary>
        /// <param name="toggleApiUrl">The get request to perform to toggle the value.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// Starting with "!" it is a client action of the page instead ("!name:arg", the page registers Sw.Cells.ClientActions[name]), ex: "!myToggle:{0},{2}".
        /// </param>
        /// <param name="trueText">The text to display when the value is true.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// </param>
        /// <param name="falseText">The text to display when the value is false.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// </param>
        /// <param name="trueTitle">The title (tooltip) when the value is true.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// </param>
        /// <param name="falseTitle">The title (tooltip) when the value is false.
        /// {0} is the current value.
        /// {1} is the next value.
        /// Optionally {2} to {x} is populated from the value if it's a comma separated string.
        /// </param>
        /// <param name="confirmOff">Ask this question before switching off (null: no question). Optionally "question\nexplanation". Can't contain ';'.</param>
        /// <param name="disabledReason">Opt in to disabled rows: a row whose value starts with '!' ("!true" or "!false", ex: "!false,code") shows its state
        /// but can't be switched; this is the reason shown as its tool tip and when it is clicked (ex: "{2} has one outlet, so it is always out").
        /// {0} is the current value (without the '!'), {1} the next value, {2} to {x} from the value. Null: no disabled rows (a '!' is not read). Can't contain ';'.</param>
        public TableDataBooleanToggleAttribute(String toggleApiUrl, String trueText = "True", String falseText = "False", String trueTitle = "Click to uncheck", String falseTitle = "Click to check", String confirmOff = null, String disabledReason = null)
            :
            base(TableDataFormats.Toggle,
                disabledReason != null
                    ? new Object[] { trueText, falseText, trueTitle, falseTitle, toggleApiUrl, confirmOff ?? "", disabledReason }
                    : confirmOff == null
                    ? new Object[] { trueText, falseText, trueTitle, falseTitle, toggleApiUrl }
                    : new Object[] { trueText, falseText, trueTitle, falseTitle, toggleApiUrl, confirmOff })
        {
            //  The words are translated to the language of the request (the defaults are translated by the web client)
            Texts = MakeTexts(
                trueText == "True" ? null : trueText, "The text of a switch in a table cell when it is on (checked)",
                falseText == "False" ? null : falseText, "The text of a switch in a table cell when it is off (unchecked)",
                trueTitle == "Click to uncheck" ? null : trueTitle, "The tool tip of a switch in a table cell when it is on: what a click does",
                falseTitle == "Click to check" ? null : falseTitle, "The tool tip of a switch in a table cell when it is off: what a click does",
                confirmOff, "The question asked before a switch in a table cell is switched off (a line break separates the question from its explanation)",
                disabledReason, "The tool tip of a switch in a table cell that can't be switched on this row: why. Keep the words of the source (they are the terms of the page, ex: the texts of the switch), don't use synonyms");
        }
    }


}
