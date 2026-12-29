
using System;
using System.Collections.Generic;

namespace SysWeaver.Search
{

    /// <summary>
    /// A simple text search implementation, texts are matched by finding the lower cased words and numbers of the search text as sub strings.
    /// </summary>
    /// <remarks>
    /// Searchers are thread safe, but searching is a linear scan of all content (no index), so it's only suitable for small to medium amounts of data.
    /// This is the default search used by the table data system.
    /// </remarks>
    public sealed partial class SimpleTextSearch : ITextSearch
    {

        /// <inheritdoc/>
        /// <remarks>Texts are lower cased when added and empty texts are ignored.</remarks>
        public ITextSearcher<T> CreateSearcher<T>(IEqualityComparer<T> comparer = null) => new Searcher<T>(comparer);

        /// <inheritdoc/>
        /// <remarks>The search text is split into words and numbers, a text with none of them never matches.</remarks>
        public ITextRanker CreateRanker(String searchText) => new Ranker(searchText);

        /// <summary>
        /// Create a ranker that only matches when every (distinct) word and number of the search text is found, in any of the ranked texts.
        /// The rank of a match is the rank of the <see cref="CreateRanker"/> ranker.
        /// </summary>
        /// <param name="searchText">The text to search for</param>
        /// <returns>A ranker that ranks texts against <paramref name="searchText"/>, zero when a word of the search text isn't found in any of the texts</returns>
        /// <remarks>The result is the same as ranking with <see cref="CreateRanker"/> of the search text and then requiring a non zero rank from a ranker
        /// of each of its words, but the texts are only lower cased and scanned once. Used by the text search of the table data system.</remarks>
        public ITextRanker CreateAllWordsRanker(String searchText) => new AllWordsRanker(searchText);


    }

}
