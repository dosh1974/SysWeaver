using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SysWeaver.AI
{
    /// <summary>
    /// Which models of an AI service may be used.
    /// First the cost limits: a model whose reference cost (<see cref="AiModelInfo.ReferenceCost"/>, from the <see cref="AiModelCatalog"/>) is above the
    /// maximum is refused, and so is a model with an unknown cost unless unknown costs are allowed.
    /// Then an allow list and a block list of model id patterns ('*' matches any text, '?' one character, case is ignored): when the allow list has
    /// any pattern, only the models it matches are allowed and the block list is ignored; otherwise every model is allowed except those the block list matches.
    /// </summary>
    public sealed class AiModelFilter
    {
        /// <summary>
        /// Create a filter
        /// </summary>
        /// <param name="allowed">The patterns of the allowed models, null or empty to allow every model that isn't blocked</param>
        /// <param name="blocked">The patterns of the blocked models (ignored when there are allowed patterns), null or empty for none</param>
        /// <param name="maxReferenceCost">The highest reference cost (USD) of an allowed model, 0 or less for no limit</param>
        /// <param name="allowUnknownCost">True to allow models whose cost isn't known</param>
        /// <remarks>The cost limits only apply to a model id that is given (not to an empty id)</remarks>
        public AiModelFilter(String[] allowed, String[] blocked, double maxReferenceCost = 0, bool allowUnknownCost = true)
        {
            Allowed = Patterns(allowed);
            Blocked = Allowed.Length > 0 ? [] : Patterns(blocked);
            MaxReferenceCost = maxReferenceCost > 0 ? maxReferenceCost : 0;
            AllowUnknownCost = allowUnknownCost;
        }

        /// <summary>
        /// The highest reference cost (USD) of an allowed model, 0 for no limit
        /// </summary>
        public readonly double MaxReferenceCost;

        /// <summary>
        /// True if models whose cost isn't known are allowed
        /// </summary>
        public readonly bool AllowUnknownCost;

        /// <summary>
        /// True if the filter checks the costs of the models
        /// </summary>
        bool ChecksCost => (MaxReferenceCost > 0) || (!AllowUnknownCost);

        /// <summary>
        /// A filter that allows every model
        /// </summary>
        public static readonly AiModelFilter All = new AiModelFilter(null, null);

        readonly Regex[] Allowed;
        readonly Regex[] Blocked;

        /// <summary>
        /// True if the filter allows every model
        /// </summary>
        public bool AllowsAll => (Allowed.Length == 0) && (Blocked.Length == 0) && (!ChecksCost);

        /// <summary>
        /// Check if a model may be used
        /// </summary>
        /// <param name="model">The model id</param>
        /// <returns>True if the model is allowed, false if it's blocked (a null or empty id is never allowed unless the filter allows all)</returns>
        public bool IsAllowed(String model)
        {
            if (AllowsAll)
                return true;
            model = model?.Trim() ?? "";
            if ((model.Length > 0) && ChecksCost)
            {
                //  (the catalog is updated while running: checked each time)
                var cost = AiModelCatalog.Get(model)?.ReferenceCost;
                if (cost == null)
                {
                    if (!AllowUnknownCost)
                        return false;
                }
                else if ((MaxReferenceCost > 0) && (cost.Value > MaxReferenceCost))
                    return false;
            }
            if ((Allowed.Length == 0) && (Blocked.Length == 0))
                return true;
            if (model.Length == 0)
                return false;
            return Allowed.Length > 0 ? Allowed.Any(x => x.IsMatch(model)) : !Blocked.Any(x => x.IsMatch(model));
        }

        static Regex[] Patterns(String[] texts)
            => (texts ?? [])
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Select(x => new Regex("^" + Regex.Escape(x.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .ToArray();
    }

    /// <summary>
    /// Thrown when a model is requested that the AI service doesn't allow (see <see cref="AiServiceParams.AllowedModels"/> and
    /// <see cref="AiServiceParams.BlockedModels"/>, or the image model lists)
    /// </summary>
    public sealed class AiModelBlockedException : Exception
    {
        /// <summary>
        /// Create the exception
        /// </summary>
        /// <param name="service">The name of the AI service</param>
        /// <param name="model">The requested model id</param>
        /// <param name="image">True for an image model</param>
        public AiModelBlockedException(String service, String model, bool image)
            : base(String.Concat("The ", image ? "image model " : "model ", model.ToQuoted(), " isn't available on the AI service ", service.ToQuoted()))
        {
            Service = service;
            Model = model;
        }

        /// <summary>
        /// The name of the AI service
        /// </summary>
        public readonly String Service;

        /// <summary>
        /// The requested model id
        /// </summary>
        public readonly String Model;
    }
}
