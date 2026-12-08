using System;


namespace SysWeaver.MicroService
{
    /// <summary>
    /// Represents a single menu item
    /// </summary>
    public sealed class WebMenuItem
    {
#if DEBUG
        public override string ToString() => String.Concat("[\"", Id, "\"] \"", Name, "\" = ", Type, " \"", Data, '"', String.IsNullOrEmpty(IconClass) ? "" : String.Join(IconClass, " (Icon: ", ')'), String.IsNullOrEmpty(Title) ? "" : String.Join(Title, " (Title: ", ')'), (Children?.Length ?? 0) > 0 ? String.Join(Children.Length.ToString(), " (", " children)") : "");
#endif//DEBUG
        /// <summary>
        /// Id of the item
        /// </summary>
        public String Id;
        /// <summary>
        /// Name of the item
        /// </summary>
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the title text of a menu item, keep it short")]
        [AutoTranslateContext("The tool tip description for the title text is: \"{0}\"", nameof(Title))]
        [AutoTranslateContext("The text contains the placeholder {0} that is replaced with a name (ex: a product or company name), keep {0} exactly as is", nameof(NameArgPlaceholder))]
        public String Name;
        /// <summary>
        /// The type of the item
        /// </summary>
        public WebMenuItemTypes Type;
        /// <summary>
        /// Title (tool tip)
        /// </summary>
        [AutoTranslate(false)]
        [AutoTranslateContext("This is the tool tip description of a menu item.")]
        [AutoTranslateContext("The title of the menu item is \"{0}\"", nameof(Name))]
        [AutoTranslateContext("The text contains the placeholder {0} that is replaced with a name (ex: a product or company name), keep {0} exactly as is", nameof(NameArgPlaceholder))]
        public String Title;
        /// <summary>
        /// Optional: a name (ex: a product or company name) that the client puts in place of the placeholder "{0}" in <see cref="Name"/> and <see cref="Title"/>
        /// after they are translated (never translated, and never part of the translation, so a text is translated once for every name).
        /// </summary>
        public String NameArg;

        /// <summary>
        /// The placeholder "{0}" if <see cref="NameArg"/> is set, else null (a translation context of <see cref="Name"/> and <see cref="Title"/>: only added when there is an argument, and never the argument itself)
        /// </summary>
        String NameArgPlaceholder() => NameArg == null ? null : "{0}";
        /// <summary>
        /// Class name for an icon
        /// </summary>
        public String IconClass;
        /// <summary>
        /// Data (type dependent, typically an url).
        /// </summary>
        public String Data;
        /// <summary>
        /// Optional child items
        /// </summary>
        public WebMenuItem[] Children;
        /// <summary>
        /// State flags (disabled, checked), typically set by the dynamic function of the menu attribute
        /// </summary>
        public WebMenuItemFlags Flags;
    }


}
