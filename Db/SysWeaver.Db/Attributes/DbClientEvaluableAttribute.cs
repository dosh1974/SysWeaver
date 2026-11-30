using System;

namespace SysWeaver.Db
{
    /// <summary>
    /// The allow list of the translator's row free analysis (DbExpressionTranslator.IsRowFree): a Sql.* function with this attribute has a
    /// deterministic C# implementation that gives the same result as its SQL rendering, so a call whose arguments don't depend on a row is
    /// computed in C# (once per execution) and sent as a parameter instead of being rendered. Functions without it (aggregates, sub queries,
    /// predicates such as Like / Regex / Match, UtcNow / Now, Raw, Call, New) are always rendered.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    internal sealed class DbClientEvaluableAttribute : Attribute
    {
    }
}
