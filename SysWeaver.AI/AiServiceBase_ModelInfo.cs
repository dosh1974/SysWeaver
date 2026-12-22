using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SysWeaver.Net;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// The provider name used in the <see cref="AiModelCatalog"/> (see <see cref="AiModelProviders"/>), null if the service doesn't update the catalog
        /// </summary>
        protected virtual String CatalogProvider => null;

        /// <summary>
        /// Fetch information about the models from the provider's official documentation pages (API specific).
        /// The pages change now and then, so the parsers will have to be fixed every now and then.
        /// </summary>
        /// <returns>The model information (with the provider set), null if not supported</returns>
        protected virtual Task<List<AiModelInfo>> FetchModelDocs() => Task.FromResult<List<AiModelInfo>>(null);

        /// <summary>
        /// True to use models.dev as the lowest priority source of model information (only for the models known by the API or the documentation)
        /// </summary>
        protected virtual bool UseModelsDev => CatalogProvider != null;

        Timer CatalogTimer;

        int CatalogUpdating;

        /// <summary>
        /// Start updating the model catalog in the background (called by the constructor)
        /// </summary>
        /// <param name="p">The parameters</param>
        void StartCatalogUpdates(AiServiceParams p)
        {
            var hours = p.ModelCatalogUpdateHours;
            if (hours <= 0)
                return;
            var interval = TimeSpan.FromHours(hours);
            //  The first update is delayed so that the derived service is fully constructed (and the startup isn't slowed down)
            CatalogTimer = new Timer(_ =>
            {
                _ = UpdateModelCatalogSafe();
            }, null, TimeSpan.FromSeconds(20), interval);
        }

        void StopCatalogUpdates()
        {
            Interlocked.Exchange(ref CatalogTimer, null)?.Dispose();
        }

        async Task UpdateModelCatalogSafe()
        {
            try
            {
                await UpdateModelCatalog().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Msg?.AddMessage(MessageLevels.Debug, $"{Name}: Failed to update the AI model catalog: {ex.Message}");
            }
        }

        /// <summary>
        /// Update the <see cref="AiModelCatalog"/> with what is known about the models of this service:
        /// the provider API (highest priority), the official documentation pages and models.dev (lowest priority, only fills in what is missing).
        /// If any actual data changes, a warning is reported that the embedded list is out of date.
        /// This is done in the background every <see cref="AiServiceParams.ModelCatalogUpdateHours"/> hours.
        /// </summary>
        /// <returns>The number of changed values in the catalog, -1 if the service doesn't update the catalog or an update is already in progress</returns>
        public async Task<int> UpdateModelCatalog()
        {
            var provider = CatalogProvider;
            if (provider == null)
                return -1;
            if (Interlocked.Exchange(ref CatalogUpdating, 1) != 0)
                return -1;
            try
            {
                List<AiModelInfo> api = null;
                var created = new Dictionary<String, DateTime>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var models = await ModelCache.GetOrUpdate(FetchModelsWithInfo).ConfigureAwait(false);
                    api = models.Infos;
                    foreach (var m in models.LlmModels)
                        if (!String.IsNullOrEmpty(m?.Id) && m.Created.HasValue)
                            created[m.Id] = m.Created.Value;
                    foreach (var m in models.ImageModels)
                        if (!String.IsNullOrEmpty(m?.Id) && m.Created.HasValue)
                            created[m.Id] = m.Created.Value;
                }
                catch (Exception ex)
                {
                    Msg?.AddMessage(MessageLevels.Debug, $"{Name}: Failed to get the models from the API: {ex.Message}");
                }
                List<AiModelInfo> docs = null;
                try
                {
                    docs = await FetchModelDocs().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Msg?.AddMessage(MessageLevels.Warning, $"{Name}: Failed to read the model documentation pages (the parser may need to be updated): {ex.Message}");
                }
                var changes = await AiModelCatalog.Update(provider, api, docs, UseModelsDev, Name, Msg, created).ConfigureAwait(false);
                if (changes > 0)
                    ModelCache.Clear();
                return changes;
            }
            finally
            {
                Interlocked.Exchange(ref CatalogUpdating, 0);
            }
        }

        /// <summary>
        /// Add the catalog information (features and costs) to the models
        /// </summary>
        /// <param name="models">The models (modified)</param>
        internal static void AddCatalogInfo(AiLlmModel[] models)
        {
            if (models == null)
                return;
            foreach (var m in models)
            {
                if (m == null)
                    continue;
                m.Released = AiModelCatalog.GetReleased(m.Id, m.Created);
                var i = AiModelCatalog.Get(m.Id);
                if (i == null)
                    continue;
                m.Name ??= i.Name;
                m.Features = i.Features;
                m.ReasoningEfforts = i.ReasoningEfforts;
                m.InputTokenLimit ??= ToInt(i.InputTokenLimit);
                m.OutputTokenLimit ??= ToInt(i.OutputTokenLimit);
                m.CanReason ??= i.Has(AiModelFeatures.Reasoning);
                m.InputCost = i.InputCost;
                m.OutputCost = i.OutputCost;
                m.CachedInputCost = i.CachedInputCost;
                m.ReferenceCost = i.ReferenceCost;
            }
        }

        static int? ToInt(long? v) => v.HasValue ? (int)Math.Min(v.Value, int.MaxValue) : null;

        /// <summary>
        /// The file name of the provider's icon in the shared AI icon folder (ai/icons/), ex: "OpenAI.svg", null if it has none
        /// </summary>
        protected virtual String IconName => null;

        /// <summary>
        /// The url of the provider's icon, relative to a page one folder below the site root (ex: explore/table.html, chat/Chat.html), null if it has none
        /// </summary>
        public String IconUrl
        {
            get
            {
                var n = IconName;
                return String.IsNullOrEmpty(n) ? null : AiTools.IconRoot + n;
            }
        }

        /// <summary>
        /// Get the information about a model from the <see cref="AiModelCatalog"/>
        /// </summary>
        /// <param name="model">The model id, null or empty for the default chat model</param>
        /// <returns>A copy of the information, null if the model isn't known or isn't allowed on this service (<see cref="AiServiceParams.AllowedModels"/>, <see cref="AiServiceParams.BlockedModels"/>)</returns>
        public AiModelInfo GetModelInfo(String model = null)
        {
            model = String.IsNullOrWhiteSpace(model) ? DefaultChatModel : model.Trim();
            return IsModelAllowed(model) ? AiModelCatalog.Get(model) : null;
        }
    }
}
