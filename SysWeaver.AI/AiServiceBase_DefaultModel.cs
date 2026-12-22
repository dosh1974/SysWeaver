using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    //  Selecting the default chat model when none is configured (AiServiceParams.DefaultChatModel)

    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// The configured default chat model, null to select it
        /// </summary>
        readonly String ConfiguredChatModel;

        /// <summary>
        /// The default chat model when none is configured and none can be selected
        /// </summary>
        readonly String FallbackChatModel;

        readonly double DefaultModelMinCost;
        readonly double DefaultModelMaxCost;
        readonly int DefaultModelMaxMonths;

        /// <summary>
        /// The language models that the API listed the last time, null if they haven't been fetched
        /// </summary>
        volatile AiLlmModel[] LastLlmModels;

        /// <summary>
        /// A selected default model and what it was selected from
        /// </summary>
        sealed record SelectedModel(String Id, Object Catalog, AiLlmModel[] Models, DateOnly Day);

        volatile SelectedModel SelectedChatModel;

        int FetchingModels;

        /// <summary>
        /// Select the default chat model: from the models that the API lists, from the catalog until they are known.
        /// Selected again when the catalog or the listed models change, and every day.
        /// </summary>
        String SelectDefaultChatModel()
        {
            var provider = CatalogProvider;
            //  (the costs and release days of the models of other servers aren't known)
            if (provider == null)
                return FallbackChatModel;
            var listed = LastLlmModels;
            if (listed == null)
                FetchModelsInBackground();
            var catalog = AiModelCatalog.Snapshot;
            var day = DateOnly.FromDateTime(DateTime.UtcNow);
            var last = SelectedChatModel;
            if ((last != null) && (last.Catalog == catalog) && (last.Models == listed) && (last.Day == day))
                return last.Id;
            var models = listed ?? AiModelCatalog.GetAll(provider).Select(x => new AiLlmModel { Id = x.Id }).ToArray();
            //  (copies: the listed models are cached, the catalog can have changed since they were fetched)
            models = models.Where(x => !String.IsNullOrEmpty(x?.Id) && IsModelAllowed(x.Id)).Select(x => new AiLlmModel { Id = x.Id, Created = x.Created }).ToArray();
            AddCatalogInfo(models);
            var best = SelectDefaultModel(models.Where(IsDefaultModelCandidate), day, DefaultModelMinCost, DefaultModelMaxCost, DefaultModelMaxMonths);
            var id = best?.Id ?? FallbackChatModel;
            SelectedChatModel = new SelectedModel(id, catalog, listed, day);
            if (last?.Id != id)
                Msg?.AddMessage(best == null
                    ? $"{Name}: No default chat model can be selected, using {id.ToQuoted()}"
                    : $"{Name}: Selected the default chat model {id.ToQuoted()} (released {best.Released?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}, reference cost ${best.ReferenceCost?.ToString("0.###", CultureInfo.InvariantCulture)})");
            return id;
        }

        /// <summary>
        /// True if a model can be the selected default: a chat model that only answers text and isn't deprecated
        /// </summary>
        static bool IsDefaultModelCandidate(AiLlmModel m)
            => IsChatModel(m)
            && !AiModelFeatures.IsDeprecated(m.Features)
            && !AiModelFeatures.Has(m.Features, AiModelFeatures.ImageOut)
            && !AiModelFeatures.Has(m.Features, AiModelFeatures.AudioOut)
            && !AiModelFeatures.Has(m.Features, AiModelFeatures.VideoOut);

        /// <summary>
        /// Select the latest model in a cost range that isn't too old. If there is none, the cost range is widened by $1 in both directions
        /// and the age by a month until there is one.
        /// </summary>
        /// <param name="models">The models, those without a cost or a release day are ignored</param>
        /// <param name="today">The current day</param>
        /// <param name="minCost">The lowest reference cost in USD</param>
        /// <param name="maxCost">The highest reference cost in USD</param>
        /// <param name="maxMonths">The highest age in months</param>
        /// <returns>The model, the most expensive one of those released on the same day, null if there are no models</returns>
        public static AiLlmModel SelectDefaultModel(IEnumerable<AiLlmModel> models, DateOnly today, double minCost, double maxCost, int maxMonths)
        {
            //  The number of times that the limits must be widened to include a model
            int Steps(AiLlmModel m)
            {
                var cost = m.ReferenceCost.Value;
                //  (rounded: 1 - 0.7 isn't exactly 0.3)
                var costSteps = (int)Math.Min(1000000, Math.Ceiling(Math.Round(Math.Max(minCost - cost, cost - maxCost), 6)));
                var ageSteps = 0;
                while ((ageSteps < 1200) && (m.Released.Value < today.AddMonths(-(maxMonths + ageSteps))))
                    ++ageSteps;
                return Math.Max(0, Math.Max(costSteps, ageSteps));
            }
            return models
                .Where(x => x.ReferenceCost.HasValue && x.Released.HasValue)
                .OrderBy(Steps)
                .ThenByDescending(x => x.Released.Value)
                .ThenByDescending(x => x.ReferenceCost.Value)
                //  (the model before its snapshots)
                .ThenBy(x => x.Id.Length)
                .ThenBy(x => x.Id, StringComparer.Ordinal)
                .FirstOrDefault();
        }

        /// <summary>
        /// Fetch the models that the API lists, one try at a time
        /// </summary>
        void FetchModelsInBackground()
        {
            if (Interlocked.Exchange(ref FetchingModels, 1) != 0)
                return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetAllLlmModels().ConfigureAwait(false);
                }
                catch
                {
                    //  (ex: no connection: the default is selected from the catalog, wait before the next try)
                    await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref FetchingModels, 0);
                }
            });
        }
    }
}
