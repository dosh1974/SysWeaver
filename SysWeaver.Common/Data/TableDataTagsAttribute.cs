using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Format values as:
    /// List of tags separated by a comma, ex: "Banana, Apple, Orange".
    /// An optional value can be present using a colon, ex: "Banana:Yellow, Apple:Green, Orange:Orange".
    /// </summary>
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public class TableDataTagsAttribute : TableDataRawFormatAttribute
    {

        /// <summary>
        /// List of tags separated by a comma, ex: "Banana, Apple, Orange". 
        /// An optional value can be present using a colon, ex: "Banana:Yellow, Apple:Green, Orange:Orange".
        /// All '¤' characters will be replaced to ',' after splitting.
        /// </summary>
        /// <param name="textFormat">
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange". 
        /// </param>
        /// <param name="titleFormat">
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange" or text after formatting if no optional.
        /// {3} = The text (after formatting). 
        /// </param>
        /// <param name="copyFormat">
        /// {0} = The value, ex: "Banana:Yellow", "Apple:Green", "Orange:Orange". 
        /// {1} = Value without optional, ex "Banana", "Apple", "Orange". 
        /// {2} = Optional, ex: "Yellow", "Green", "Orange". 
        /// {3} = The text (after formatting). 
        /// {4} = The title (after formatting). 
        /// </param>
        /// <param name="copyOnClick">Copy all tags (raw value) to the clipboard on click (on the cell).
        /// Independent of <paramref name="copyFormat"/>, a single tag is copied on click (on the tag) if <paramref name="copyFormat"/> is non-empty.</param>
        /// <param name="looks">An optional icon and colour per tag (the tag's key, case insensitive), so kinds tell apart at a glance:
        /// comma separated "Key=icon/tone/label", ex: "Stored=user/5/User,ApiKey=key/4/API key". The icon is a name of the web client's icon set
        /// (Sw.Icons, empty: none), the tone a chart colour slot 1 to 7 (empty: the default tag colour), the label (optional) the text shown instead
        /// of the key (filters and copies keep the value); "*" is the look of any other key. The text stays, so the colour never carries the meaning
        /// alone. Can't contain ';', ',', '=' or '/' (except as separators).</param>
        public TableDataTagsAttribute(String textFormat = "{1}", String titleFormat = "{2}", String copyFormat = null, bool copyOnClick = false, String looks = null)
            : base(TableDataFormats.Tags, Options(textFormat, titleFormat, copyFormat, copyOnClick, looks))
        {
        }

        static Object[] Options(String textFormat, String titleFormat, String copyFormat, bool copyOnClick, String looks)
            => String.IsNullOrEmpty(looks)
                ? [textFormat ?? "{1}", titleFormat ?? "{2}", copyFormat ?? "", copyOnClick]
                : [textFormat ?? "{1}", titleFormat ?? "{2}", copyFormat ?? "", copyOnClick, "", looks];
    }


}



