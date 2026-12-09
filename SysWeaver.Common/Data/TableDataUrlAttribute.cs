using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Format values as:
    /// A clickable link.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataUrlAttribute : TableDataRawFormatAttribute
    {
        public static readonly TableDataRawFormatAttribute Default = new TableDataUrlAttribute();
        
        /// <summary>
        /// A clickable link.
        /// </summary>
        /// <param name="textFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// </param>
        /// <param name="urlFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The text (after formatting). 
        /// The target for the link can (optionally) be controlled by prefixing (the evaluated) url with:
        /// '+' open in a new tab: "_blank" (default).
        /// '*' open in same frame: "_self".
        /// '^' open in same window: "_top".
        /// '-' open in parent frame: "_parent".
        /// </param>
        /// <param name="titleFormat">
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = The text (after formatting). 
        /// {3} = The url (after formatting). 
        /// </param>
        public TableDataUrlAttribute(String textFormat = "{0}", String urlFormat = "{2}", String titleFormat = "Click to open \"{3}\".") : base(TableDataFormats.Url, textFormat ?? "{0}", urlFormat ?? "{2}", titleFormat ?? "Click to open \"{3}\".")
        {
        }

        /// <summary>
        /// A clickable link with an icon before the text (ex: a flag before a country code).
        /// The icon is left out (no gap) if it can't be loaded, ex: when the module that serves it isn't loaded.
        /// </summary>
        /// <param name="textFormat">{0} = This value, {1} = Next value (must exist).</param>
        /// <param name="urlFormat">{0} = This value, {1} = Next value (must exist), {2} = The text (after formatting), a target prefix is allowed (see the other constructor).</param>
        /// <param name="titleFormat">{0} = This value, {1} = Next value (must exist), {2} = The text (after formatting), {3} = The url (after formatting).</param>
        /// <param name="iconFormat">The url of the icon (relative to the table page), {0} = This value, {1} = Next value (must exist), {_0} = This value in lower case.
        /// No icon is shown for an empty value.</param>
        protected TableDataUrlAttribute(String textFormat, String urlFormat, String titleFormat, String iconFormat)
            : base(TableDataFormats.Url, textFormat ?? "{0}", urlFormat ?? "{2}", titleFormat ?? "Click to open \"{3}\".", "", iconFormat ?? "")
        {
        }

        /// <summary>
        /// A clickable link with an icon before the text and a kind: the 5th format part, telling the web client how to render the value (ex: "Phone": a phone number,
        /// see <see cref="TableDataPhoneAttribute"/>). Clients that don't know the kind render the link with the icon.
        /// </summary>
        /// <param name="textFormat">{0} = This value, {1} = Next value (must exist).</param>
        /// <param name="urlFormat">{0} = This value, {1} = Next value (must exist), {2} = The text (after formatting), a target prefix is allowed.</param>
        /// <param name="titleFormat">{0} = This value, {1} = Next value (must exist), {2} = The text (after formatting), {3} = The url (after formatting).</param>
        /// <param name="iconFormat">The url of the icon (relative to the table page), {0} = This value, {1} = Next value, {_0} = lower case, {#0} = the digits of the value.</param>
        /// <param name="kind">The kind of value (the 5th format part), ex: "Phone".</param>
        protected TableDataUrlAttribute(String textFormat, String urlFormat, String titleFormat, String iconFormat, String kind)
            : base(TableDataFormats.Url, textFormat ?? "{0}", urlFormat ?? "{2}", titleFormat ?? "Click to open \"{3}\".", kind ?? "", iconFormat ?? "")
        {
        }
    }




    /// <summary>
    /// Format values as a web color
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataWebColorAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// A web color.
        /// </summary>
        /// <param name="valueFormat">How to format the value.
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// </param>
        /// <param name="titleFormat">How to format the title
        /// {0} = This value. 
        /// {1} = Next value (must exist). 
        /// {2} = Formatted value.
        /// </param>
        public TableDataWebColorAttribute(String valueFormat = "{0}", String titleFormat = null) 
            
            : base(TableDataFormats.WebColor, valueFormat ?? "{0}", titleFormat)
        {
        }
    }


    /// <summary>
    /// Show a colored mark (a dot, a ring or a double ring) whose color is a hash of a text (Sw.Color.Hash in the browser: the same text
    /// always gets the same color, so a thing is recognized by its color in tables, cards and other views), before an optional text.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataHashColorAttribute : TableDataRawFormatAttribute
    {
        /// <summary>
        /// A hash colored mark.
        /// </summary>
        /// <param name="hashFormat">The text whose hash is the color: {0} = This value, {1} = Next value (must exist).</param>
        /// <param name="textFormat">The text after the mark ("": only the mark): {0} = This value, {1} = Next value (must exist).</param>
        /// <param name="titleFormat">The tool tip: {0} = This value, {1} = Next value (must exist), {2} = The hashed text.</param>
        /// <param name="shapeFormat">The shape: "dot" (default), "ring" or "double"; {0} = This value, {1} = Next value (must exist), ex:
        /// "{1}" with the shape in the next field.</param>
        public TableDataHashColorAttribute(String hashFormat = "{0}", String textFormat = "", String titleFormat = null, String shapeFormat = null)
            : base(TableDataFormats.HashColor, hashFormat ?? "{0}", textFormat ?? "", titleFormat ?? "", shapeFormat ?? "")
        {
        }
    }


}



