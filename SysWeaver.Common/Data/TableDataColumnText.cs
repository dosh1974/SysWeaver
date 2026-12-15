using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// A text of a column format (ex: the words of a <see cref="TableDataBooleanAttribute"/>) that is translated to the language of the request.
    /// The web client replaces every format part equal to <see cref="Source"/> with <see cref="Text"/> before it renders the column.
    /// </summary>
    /// <remarks>
    /// Set by the format attributes (<see cref="TableDataRawFormatAttribute.Texts"/>), copied to <see cref="TableDataColumn.Texts"/>.
    /// The API translates a copy of the result, so the shared column objects are never changed.
    /// </remarks>
    public sealed class TableDataColumnText
    {
        /// <summary>
        /// A text of a column format
        /// </summary>
        public TableDataColumnText()
        {
        }

        /// <summary>
        /// A text of a column format
        /// </summary>
        /// <param name="text">The text, as it is written in the format (english, it can contain {0} style placeholders)</param>
        /// <param name="context">What the text is, for the translator (ex: "The text of a table cell when the phone number is enabled")</param>
        public TableDataColumnText(String text, String context)
        {
            Source = text;
            Text = text;
            Context = context;
        }

        /// <summary>
        /// The text as it is written in the format (not translated): the key the web client looks for
        /// </summary>
        public String Source;

        /// <summary>
        /// The text to show (translated to the language of the request)
        /// </summary>
        [AutoTranslate(false)]
        [AutoTranslateContext("This is a text shown in a cell of a table (a word or short phrase); keep the numbered placeholders in curly brackets as they are")]
        [AutoTranslateContext("{0}", nameof(Context))]
        public String Text;

        /// <summary>
        /// What the text is, for the translator
        /// </summary>
        public String Context;
    }
}
