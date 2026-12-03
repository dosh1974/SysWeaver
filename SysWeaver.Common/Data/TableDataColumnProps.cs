using System;

namespace SysWeaver.Data
{
    /// <summary>
    /// Column properties (flags)
    /// </summary>
    [Flags]
    public enum TableDataColumnProps
    {
        /// <summary>
        /// Set if the column may be sorted
        /// </summary>
        CanSort = 1,
        
        /// <summary>
        /// Set if the column is sorted in descending order by default
        /// </summary>
        SortedDesc = 2,
        /// <summary>
        /// Set if the column should be hidden
        /// </summary>
        Hide = 4,

        /// <summary>
        /// Basic filtering is possible (equal, not equal)
        /// </summary>
        Filter = 8,

        /// <summary>
        /// Advanced text filtering (contains, starts with, ends with)
        /// </summary>
        TextFilter = 16,


        /// <summary>
        /// Order filtering is possible (greater than, less than, greater or equal, less or equal)
        /// </summary>
        OrderFilter = 32,

        /// <summary>
        /// The column can be used to create a chart
        /// </summary>
        CanChart = 64,

        /// <summary>
        /// The column can be used as a key (typically for a chart / graph)
        /// </summary>
        IsKey = 128,

        /// <summary>
        /// The column is the first part of the primary key (typically for a chart / graph).
        /// The primary key index is encoded as a 3-bit number (1-7) in the bits covered by <see cref="TableDataColumnProps.AnyPrimaryKey"/>, so test using (props &amp; AnyPrimaryKey) == IsPrimaryKeyN, not HasFlag.
        /// </summary>
        IsPrimaryKey1 = 256,

        /// <summary>
        /// The column is the second part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey2 = 512,

        /// <summary>
        /// The column is the third part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey3 = 256 | 512,

        /// <summary>
        /// The column is the fourth part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey4 = 1024,

        /// <summary>
        /// The column is the fifth part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey5 = 1024 | 256,


        /// <summary>
        /// The column is the sixth part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey6 = 1024 | 512,

        /// <summary>
        /// The column is the seventh part of the primary key (typically for a chart / graph)
        /// </summary>
        IsPrimaryKey7 = 1024 | 512 | 256,

        /// <summary>
        /// If true the column is computed (and can't be searched etc)
        /// </summary>
        IsComputed = 2048,

        /// <summary>
        /// Is a read only value
        /// </summary>
        IsReadOnly = 4096,

        /// <summary>
        /// Allow automatic word wrapping (hint)
        /// </summary>
        WordWrap = 8192,

        /// <summary>
        /// Don't show the column title in the header (hint), typically for narrow icon only columns (ex: a "📊" chart link).
        /// The title (and description) is still used for tool tips, accessibility, phone card labels and exports; sorting and filtering are not affected.
        /// Set using <see cref="TableDataNoTitleAttribute"/>.
        /// </summary>
        NoTitle = 16384,

        /// <summary>
        /// A restriction of the filter flags (a server that can only accept the filters that seek an index, ex: SysWeaver.Db DbTableData on a
        /// big table): of the operations <see cref="Filter"/>, <see cref="TextFilter"/> and <see cref="OrderFilter"/> allow, only Equals,
        /// AnyOf, StartsWith, LessThan, LessEqual, GreaterThan, GreaterEqual, InRange and OutsideRange are accepted (never NotEqual, NoneOf,
        /// Contains or EndsWith), and Invert only on the order operations (LessThan .. GreaterEqual, InRange, OutsideRange: their inverse is
        /// still a range). Without the flag (the default, in memory TableData) every operation of the filter flags is accepted, inverted or not.
        /// Clients that don't know the flag offer more than the server accepts (the server refuses those requests), as before the flag.
        /// </summary>
        SeekFiltersOnly = 32768,

        /// <summary>
        /// A true value of the column (true, 1, "1", "true") marks its row (ex: the caller's own account in a list of accounts): renderers make
        /// the row and its card stand out (the explore table: an accent tint and edge, an accent outline around a card). Hidden or not, the
        /// column only marks. Set using <see cref="TableDataMarkRowAttribute"/>.
        /// </summary>
        MarkRow = 65536,

        /// <summary>
        /// A number column where zero or less means "no value" (ex: a count that is not known, an id that is not set): renderers show such a
        /// value as a dimmed "-" instead of the number (sorting, filtering and exports still use the value).
        /// Set using <see cref="TableDataInvalidZeroAttribute"/>.
        /// </summary>
        InvalidZero = 131072,


        //  Computed
        /// <summary>
        /// Mask of all filter flags
        /// </summary>
        AnyFilters = Filter | TextFilter | OrderFilter,
        /// <summary>
        /// Mask of the primary key index bits
        /// </summary>
        AnyPrimaryKey = IsPrimaryKey7,
        /// <summary>
        /// Mask of all key flags (primary key index bits and <see cref="TableDataColumnProps.IsKey"/>)
        /// </summary>
        AnyKey = AnyPrimaryKey | IsKey,
    }




}
