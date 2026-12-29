using System;
using System.Collections.Generic;
using System.Threading.Tasks;



namespace SysWeaver.MicroService
{
    /// <summary>
    /// A named group of text template variables, where the values of some variables depend on the language of the reader.
    /// <see cref="ITemplateVariableGroup.GetTemplateVariableValue(string)"/> is used when there is no language (a file that isn't translated), or if this fails.
    /// </summary>
    public interface ILanguageTemplateVariableGroup : ITemplateVariableGroup
    {

        /// <summary>
        /// Get the values of some variables in a language (called for every request of a file that uses them, so it should be cached)
        /// </summary>
        /// <param name="language">The language, ex: "fr"</param>
        /// <param name="keys">The variable keys (without the group name)</param>
        /// <returns>Key (as in <paramref name="keys"/>) and value pairs, a key that is missing uses <see cref="ITemplateVariableGroup.GetTemplateVariableValue(string)"/></returns>
        ValueTask<IReadOnlyDictionary<String, String>> GetTemplateVariableValues(String language, IReadOnlyList<String> keys);

    }



}
