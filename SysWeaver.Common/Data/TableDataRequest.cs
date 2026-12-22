using System;
using SysWeaver.AI;

namespace SysWeaver.Data
{


    /// <summary>
    /// Used when requesting data as a data table
    /// </summary>
    public class TableDataSortAndFilterRequest
    {
        /// <summary>
        /// Column filtering, all filters must match for a row to be included.
        /// Filters with a null value or an unknown column name are ignored.
        /// </summary>
        [EditRange(0, 10)]
        [EditAllowNull]
        [AiOptional]
        [AiDescription("Column filters, a row must match all of them")]
        public TableDataFilter[] Filters;


        /// <summary>
        /// Column names, first entry is the primary order, prefix with a '-' for descending order, ex:
        /// ["Name"]
        /// ["-Size"]
        /// ["Ext", "Name"]
        /// </summary>
        [EditAllowNull]
        [AiDescription("Column names to order by, a '-' prefix = descending, ex: [\"-Size\"]")]
        public String[] Order;
    }


    /// <summary>
    /// Used when requesting data as a data table
    /// </summary>
    public class TableDataOrderRequest : TableDataSortAndFilterRequest
    {
#if DEBUG
        /// <summary>
        /// Debug builds only: the maximum number of rows and the first row, as "count @ row".
        /// </summary>
        /// <returns>A short text for debugging.</returns>
        public override string ToString() => String.Concat( MaxRowCount, " @ ", Row);
#endif//DEBUG

        /// <summary>
        /// The first row to return (zero based index).
        /// Example (page with 20 items, stepping max 3 pages forward at a time):
        ///     Request:
        ///         Row = 20
        ///         MaxRowCount = 20
        ///         LookAhead = 20 * 3 + 1
        ///     Response:
        ///         RowCount = 35 => There are 35 rows total, 15 rows will be returned for page 2 and no more pages exist.
        ///         RowCount = 50 => There are 50 rows total, 20 rows will be returned for page 2 and a page 3 exists.
        ///         RowCount = 90 => There are 90 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 100 => There are 100 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 101 => There are at least 101 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5, 6 exists and maybe more pages.
        /// </summary>
        [EditMin(0)]
        [AiOptional]
        [AiDescription("The first row to return (zero based)")]
        public long Row;

        /// <summary>
        /// The maximum number of rows to return.
        /// 0 = All rows.
        /// Example (page with 20 items, stepping max 3 pages forward at a time):
        ///     Request:
        ///         Row = 20
        ///         MaxRowCount = 20
        ///         LookAhead = 20 * 3 + 1
        ///     Response:
        ///         RowCount = 35 => There are 35 rows total, 15 rows will be returned for page 2 and no more pages exist.
        ///         RowCount = 50 => There are 50 rows total, 20 rows will be returned for page 2 and a page 3 exists.
        ///         RowCount = 90 => There are 90 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 100 => There are 100 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 101 => There are at least 101 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5, 6 exists and maybe more pages.
        /// </summary>
        [EditMin(0)]
        [AiOptional]
        [AiDescription("The most rows to return, 100 if left out")]
        public long MaxRowCount;
            
        /// <summary>
        /// Check availability of more rows (for paging).
        /// Example (page with 20 items, stepping max 3 pages forward at a time):
        ///     Request:
        ///         Row = 20
        ///         MaxRowCount = 20
        ///         LookAhead = 20 * 3 + 1
        ///     Response:
        ///         RowCount = 35 => There are 35 rows total, 15 rows will be returned for page 2 and no more pages exist.
        ///         RowCount = 50 => There are 50 rows total, 20 rows will be returned for page 2 and a page 3 exists.
        ///         RowCount = 90 => There are 90 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 100 => There are 100 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5 exists.
        ///         RowCount = 101 => There are at least 101 rows total, 20 rows will be returned for page 2 and a page 3, 4, 5, 6 exists and maybe more pages.
        /// </summary>
        [EditMin(0)]
        [AiIgnore]
        public long LookAheadCount;

    }



    /// <summary>
    /// Used when requesting data as a data table
    /// </summary>
    public class TableDataRequest : TableDataOrderRequest
    {
        /// <summary>
        /// Create a request, <see cref="TableDataOrderRequest.MaxRowCount"/> defaults to 100.
        /// </summary>
        public TableDataRequest()
        {
            MaxRowCount = 100;
        }

        /// <summary>
        /// Change counter, if this matches the internal counter, no column information will be returned (optimization).
        /// Use -1 to never get any column information.
        /// </summary>
        [AiIgnore]
        public long Cc;

        /// <summary>
        /// Extra per table type params
        /// </summary>
        [EditAllowNull]
        [AiIgnore]
        public String Param;

        /// <summary>
        /// The db index to use for full text search (defaults to "FullText" if none is supplied)
        /// </summary>
        [AiIgnore]
        public String SearchIndex;

        /// <summary>
        /// The full text search (null or empty to do a regular table data request).
        /// Only available on Database mirrored tables that have a full text search index.
        /// </summary>
        [AiIgnore]
        public String SearchText;

        /// <summary>
        /// If true, use natural language search instead of boolean search
        /// </summary>
        [AiIgnore]
        public bool SearchNatural = true;
    }


    /// <summary>
    /// The state of a table data view (used by the web client), see TableDataTools.StateFromRequest.
    /// </summary>
    public class TableDataState
    {

        /// <summary>
        /// The request parameters
        /// </summary>
        public TableDataRequest RequestParams;

        /// <summary>
        /// The number of filter rows
        /// </summary>
        public int FilterRows;

        /// <summary>
        /// 0 = None, 1 = Simple, 2 = Advanced
        /// </summary>
        public int Expanded = 1;

        /// <summary>
        /// True to automatically compute the number of rows to display
        /// </summary>
        public bool? AutoRowCount = true;

        /// <summary>
        /// The filters, one array per filter row (with one filter per column)
        /// </summary>
        public TableDataFilter[][] Filters;

    }


    /// <summary>
    /// A table data request with a currency (for tables that format amounts in a requested currency).
    /// Currently not used by any SysWeaver project.
    /// </summary>
    public class CurrencyTableDataRequest : TableDataRequest
    {
        /// <summary>
        /// The currency to use
        /// </summary>
        public String Currency;
    }

}
