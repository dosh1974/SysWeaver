using System;
using System.Text;
using SysWeaver.Data;
using SysWeaver.Db;

namespace SysWeaver.MicroService
{
    /// <summary>
    /// A database row with the input (and translated text) of a cached translation
    /// </summary>
    [DbTable("Inputs")]
    [DbPartitionByKey(nameof(Hash))]   // MIGRATION: was [PartitionByKey(nameof(Hash))], now created with new tables only (one partition per MySqlDbParams.Partitions folder, none with fewer than 2)
    public sealed class DbInput
    {
        /// <summary>
        /// The maximum number of chars stored of the text to translate
        /// </summary>
        public const int MaxTextLen = 768;
        /// <summary>
        /// The maximum number of chars stored of the translation context
        /// </summary>
        public const int MaxContextLen = 768;
        /// <summary>
        /// The maximum number of chars stored of the translated text
        /// </summary>
        public const int MaxTranslatedLen = 768;
        
        /// <summary>
        /// The expiration used for manual translations (an expiration at or after this is considered manual)
        /// </summary>
        public static readonly long Max = new DateTime(9999, 01, 01).Ticks;


        /// <summary>
        /// Time stamp when translation was performed (not valid if done manually)
        /// </summary>
        [DbIndex]
        public long Time { get; set; }

        /// <summary>
        /// True if this translation was done manually
        /// </summary>
        [DbIgnore]
        public bool IsManual => Expiration >= Max;

        /// <summary>
        /// The language of the input text
        /// </summary>
        [DbIndex]
        [DbLength(8)]
        [DbText(DbTextOptions.Ascii)]
        [DbAllowFilter]   // NotEqual / NoneOf on a language (the cache is small; Legacy() has no plan check, so seek only would refuse them)
        [DbNotNull]
        [TableDataIsoLanguage]
        public String From { get; set; }

        /// <summary>
        /// The text to translate.
        /// Text is truncated to at most 768 chars.
        /// </summary>
        [DbIndex]
        [DbLength(MaxTextLen)]
        [DbNotNull]
        [TableDataText(60)]
        [DbAllowFilter]   // the translation page searches inside texts (Contains), like the old page
        public String Text { get; set; }

        /// <summary>
        /// The language to translate to
        /// </summary>
        [DbIndex]
        [DbLength(8)]
        [DbText(DbTextOptions.Ascii)]
        [DbAllowFilter]   // NotEqual / NoneOf on a language (the cache is small; Legacy() has no plan check, so seek only would refuse them)
        [DbNotNull]
        [TableDataIsoLanguage]
        public String To { get; set; }

        /// <summary>
        /// The translated text.
        /// Text is truncated to at most 768 chars.
        /// </summary>
        [DbIndex]
        [DbLength(MaxTranslatedLen)]
        [DbNotNull]
        [TableDataText(60)]
        [DbAllowFilter]   // the translation page searches inside texts (Contains), like the old page
        public String Translated { get; set; }

        /// <summary>
        /// The hash key used
        /// </summary>
        [DbLength(128)]
        [DbText(DbTextOptions.Ascii)]
        [DbKey]
        //  Remove is final (G47, declared, never guessed from the words), Edit is not
        [TableDataActionsFull(new[] { TableDataActionFlags.None, TableDataActionFlags.Final },
            "Edit", "Click to edit the translated text", "&../translator/Edit.html?id={0}", "../icons/edit.svg", "", "", "",
            "Remove", "Click to remove the translated text (will need a new translation)", "../Api/translator/DeleteTranslation?'{0}'", "../icons/close.svg", "", "", ""

            )]
        public String Hash { get; set; }

        /// <summary>
        /// The context used for the translation.
        /// Text is truncated to at most 768 chars.
        /// </summary>
        [DbIndex]
        [DbLength(MaxContextLen)]
        [TableDataText(120)]
        public String Context{ get; set; }


        /// <summary>
        /// Time stamp (UTC ticks) when the translation expires, <see cref="Max"/> for a manual translation (never expires)
        /// </summary>
        [DbIndex]
        [DbDefaultValue(638984160000000000L)]
        public long Expiration { get; set; }


        /// <summary>
        /// The content type specified (a <c>TranslationContentTypes</c> value)
        /// </summary>
        [DbIndex]
        [DbDefaultValue((Byte)0)]
        [DbType(DbTypeKind.Int8)]   // MIGRATION: the legacy column type of the old DbSimpleStack (no DDL needed on existing tables, new tables get the same type)
        public Byte ContentType { get; set; }

        /// <summary>
        /// The name of the service that requested the translation
        /// </summary>
        [DbLength(Auth.AuhorizationLimits.MaxUserNameLength)]
        [DbIndex]
        public String Service { get; set; }

        /// <summary>
        /// The name of the user that requested the translation (or manually changed it)
        /// </summary>
        [DbLength(Auth.AuhorizationLimits.MaxUserNameLength)]
        [DbIndex]
        public String User { get; set; }

    }




}
