using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Show a date (a DateTime value) as the time left until it, kept up to date: "9 hours", "2 days" (one unit, as the Uptime format), ex:
    /// [TableDataCountdown("in {0}", "Due now")] for a next run. The tool tip is the date in the time zone of the user.
    /// The texts are translated to the language of the request (see <see cref="TableDataColumn.Texts"/>).
    /// </summary>
    /// <remarks>
    /// The value still sorts and filters as a date. The minimum date shows a dimmed "-" (not set), the maximum "∞" (never).
    /// For the time elapsed since a date use <see cref="TableDataUptimeAttribute"/>.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataCountdownAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// Show a date as the time left until it.
        /// </summary>
        /// <param name="template">The text, {0} is the time left (ex: "in {0}" gives "in 9 hours"); null: the time left alone. Can't contain ';'.</param>
        /// <param name="pastText">The text when the date has passed (ex: "Due now"); null: the default translated "Now". Can't contain ';'.</param>
        /// <param name="context">What the date is, for the translator of the texts (ex: "The next draw of a raffle"), null: none.</param>
        public TableDataCountdownAttribute(String template = null, String pastText = null, String context = null)
            : base(TableDataFormats.Countdown, template, pastText)
        {
            var c = String.IsNullOrWhiteSpace(context) ? "" : (" The date is: " + context.Trim());
            Texts = MakeTexts(
                template, "The text of a table cell showing the time left until a date, the number in curly brackets is the time left (ex: 9 hours, 2 days)." + c,
                pastText, "The text of a table cell showing the time left until a date, when the date has passed." + c);
        }
    }
}
