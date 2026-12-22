using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public abstract partial class AiServiceBase
    {
        /// <summary>
        /// The models available from the API (as returned by FetchModels)
        /// </summary>
        protected sealed class AiModels
        {
            /// <summary>
            /// Create the model lists
            /// </summary>
            /// <param name="llmModels">The large language models, null for none</param>
            /// <param name="imageModels">The image generation models, null for none</param>
            /// <param name="infos">What the API tells about the models (features, limits, costs) for the <see cref="AiModelCatalog"/>, null if nothing</param>
            public AiModels(AiLlmModel[] llmModels, AiImageModel[] imageModels, List<AiModelInfo> infos = null)
            {
                LlmModels = llmModels ?? [];
                ImageModels = imageModels ?? [];
                Infos = infos;
            }

            /// <summary>
            /// What the API tells about the models (features, limits, costs) for the <see cref="AiModelCatalog"/>, null if nothing
            /// </summary>
            public readonly List<AiModelInfo> Infos;

            /// <summary>
            /// The large language models
            /// </summary>
            public readonly AiLlmModel[] LlmModels;

            /// <summary>
            /// The image generation models
            /// </summary>
            public readonly AiImageModel[] ImageModels;
        }

        /// <summary>
        /// Fetch all available models from the API (API specific).
        /// The result is cached, so this is called at most once every 5 minutes.
        /// </summary>
        /// <returns>The available models</returns>
        protected abstract Task<AiModels> FetchModels();

        readonly CachedValue<AiModels> ModelCache = new CachedValue<AiModels>(TimeSpan.FromMinutes(5));

        /// <summary>
        /// Fetch the models and add the features and costs from the <see cref="AiModelCatalog"/> to the large language models
        /// </summary>
        /// <returns>The available models</returns>
        async Task<AiModels> FetchModelsWithInfo()
        {
            var m = await FetchModels().ConfigureAwait(false);
            AddCatalogInfo(m.LlmModels);
            LastLlmModels = m.LlmModels;
            return m;
        }

        /// <summary>
        /// Forget the cached models: the next GetLlmModels / GetImageModels fetches them again (ex: a local server loaded or added models)
        /// </summary>
        public void RefreshModels() => ModelCache.Clear();

        #region Allowed models

        /// <summary>
        /// The language models that may be used (<see cref="AiServiceParams.AllowedModels"/>, <see cref="AiServiceParams.BlockedModels"/>)
        /// </summary>
        protected readonly AiModelFilter ModelFilter;

        /// <summary>
        /// The image models that may be used (<see cref="AiServiceParams.AllowedImageModels"/>, <see cref="AiServiceParams.BlockedImageModels"/>)
        /// </summary>
        protected readonly AiModelFilter ImageModelFilter;

        /// <summary>
        /// Check if a language model may be used on this service
        /// </summary>
        /// <param name="model">The model id</param>
        /// <returns>True if allowed, false if it's blocked</returns>
        public bool IsModelAllowed(String model) => ModelFilter.IsAllowed(model);

        /// <summary>
        /// Check if an image model may be used on this service
        /// </summary>
        /// <param name="model">The model id</param>
        /// <returns>True if allowed, false if it's blocked</returns>
        public bool IsImageModelAllowed(String model) => ImageModelFilter.IsAllowed(model);

        /// <summary>
        /// Get the language model to use, checking that it may be used
        /// </summary>
        /// <param name="model">The requested model, null or blank for the default chat model</param>
        /// <returns>The model id to use</returns>
        /// <exception cref="AiModelBlockedException">The model isn't allowed on this service</exception>
        protected String ValidateModel(String model)
        {
            model = String.IsNullOrWhiteSpace(model) ? DefaultChatModel : model.Trim();
            if (!ModelFilter.IsAllowed(model))
                throw new AiModelBlockedException(Name, model, false);
            return model;
        }

        /// <summary>
        /// Check that an image model may be used
        /// </summary>
        /// <param name="model">The model id</param>
        /// <returns>The model id</returns>
        /// <exception cref="AiModelBlockedException">The model isn't allowed on this service</exception>
        protected String ValidateImageModel(String model)
        {
            if (!ImageModelFilter.IsAllowed(model))
                throw new AiModelBlockedException(Name, model, true);
            return model;
        }

        #endregion//Allowed models

        /// <summary>
        /// Get the large language models (chat / text generation) available from the API that may be used (cached, updated at most every 5 minutes).
        /// The features (ex: image, audio and video understanding) and costs are added from the <see cref="AiModelCatalog"/>.
        /// Blocked models (<see cref="AiServiceParams.AllowedModels"/>, <see cref="AiServiceParams.BlockedModels"/>) aren't included.
        /// </summary>
        /// <returns>The available models</returns>
        public async Task<AiLlmModel[]> GetLlmModels()
        {
            var all = await GetAllLlmModels().ConfigureAwait(false);
            return ModelFilter.AllowsAll ? all : FilterLlm(all);
        }

        /// <summary>
        /// The allowed models of the cached list (made once per fetched list, so callers can compare the arrays to see if anything changed)
        /// </summary>
        AiLlmModel[] FilterLlm(AiLlmModel[] all)
        {
            var c = AllowedLlm;
            if (c?.All == all)
                return c.Allowed;
            c = new AllowedLlmModels(all, all.Where(x => ModelFilter.IsAllowed(x?.Id)).ToArray());
            AllowedLlm = c;
            return c.Allowed;
        }

        /// <summary>
        /// A fetched model list and its allowed models
        /// </summary>
        sealed record AllowedLlmModels(AiLlmModel[] All, AiLlmModel[] Allowed);

        volatile AllowedLlmModels AllowedLlm;

        /// <summary>
        /// Get the image generation models available from the API that may be used (cached, updated at most every 5 minutes).
        /// Blocked models (<see cref="AiServiceParams.AllowedImageModels"/>, <see cref="AiServiceParams.BlockedImageModels"/>) aren't included.
        /// </summary>
        /// <returns>The available models</returns>
        public async Task<AiImageModel[]> GetImageModels()
        {
            var all = await GetAllImageModels().ConfigureAwait(false);
            return ImageModelFilter.AllowsAll ? all : all.Where(x => ImageModelFilter.IsAllowed(x?.Id)).ToArray();
        }

        /// <summary>
        /// Get all large language models available from the API, blocked ones included (for the model pages of <see cref="AiModelsService"/> only)
        /// </summary>
        internal async Task<AiLlmModel[]> GetAllLlmModels()
            => (await ModelCache.GetOrUpdate(FetchModelsWithInfo).ConfigureAwait(false)).LlmModels;

        /// <summary>
        /// Get all image models available from the API, blocked ones included (for the model pages of <see cref="AiModelsService"/> only)
        /// </summary>
        internal async Task<AiImageModel[]> GetAllImageModels()
            => (await ModelCache.GetOrUpdate(FetchModelsWithInfo).ConfigureAwait(false)).ImageModels;

        /// <summary>
        /// Check if an image model can edit images (image to image)
        /// </summary>
        internal bool CanEditImages(String model) => !String.IsNullOrEmpty(model) && (RateImageModel(model, true, false) >= 0);

        /// <summary>
        /// The catalog provider of this service (<see cref="CatalogProvider"/>), for the model pages of <see cref="AiModelsService"/>
        /// </summary>
        internal String ModelCatalogProvider => CatalogProvider;

        /// <summary>
        /// Get the image edit (image to image) models available from the API that may be used (cached, updated at most every 5 minutes).
        /// These are the allowed image models that <see cref="RateImageModel"/> accepts for editing.
        /// </summary>
        /// <returns>The available models</returns>
        public async Task<AiImageEditModel[]> GetImageEditModels()
        {
            var models = await GetImageModels().ConfigureAwait(false);
            var res = new System.Collections.Generic.List<AiImageEditModel>(models.Length);
            foreach (var m in models)
            {
                var id = m?.Id;
                if (!CanEditImages(id))
                    continue;
                res.Add(AiImageEditModel.From(m));
            }
            return res.ToArray();
        }

        /// <summary>
        /// Rate how suitable an image model is, used to select a model when the default image model isn't available (anymore).
        /// </summary>
        /// <param name="model">The model id (as returned by GetImageModels)</param>
        /// <param name="edit">True if the model will be used for image editing (image to image), false for text to image</param>
        /// <param name="transparent">True if a transparent background is requested</param>
        /// <returns>A negative value if the model can't be used, else a higher value for a more suitable model</returns>
        protected virtual int RateImageModel(String model, bool edit, bool transparent) => 0;

        volatile String LastImageModelSubstitution;

        /// <summary>
        /// Get the image model to use.
        /// If a model is specified it's used as is (if it's allowed).
        /// Else the default image model (or image edit model) is used, unless it's not available from the API (anymore) or isn't suitable (see RateImageModel),
        /// then the most suitable available model is used instead (a warning is reported when an unavailable default is replaced).
        /// If the available models can't be fetched, the default is used.
        /// </summary>
        /// <param name="model">The requested model, null or blank to use the default</param>
        /// <param name="edit">True to get a model for image editing (image to image), false for text to image</param>
        /// <param name="transparent">True if a transparent background is requested (a default model that doesn't support it may be replaced by one that does)</param>
        /// <returns>The model id to use</returns>
        /// <exception cref="AiModelBlockedException">The model isn't allowed on this service (<see cref="AiServiceParams.AllowedImageModels"/>, <see cref="AiServiceParams.BlockedImageModels"/>)</exception>
        protected async Task<String> GetImageModel(String model, bool edit, bool transparent = false)
        {
            if (!String.IsNullOrWhiteSpace(model))
                return ValidateImageModel(model.Trim());
            var def = edit ? DefaultImageEditModel : DefaultImageModel;
            AiImageModel[] models;
            try
            {
                models = await GetImageModels().ConfigureAwait(false);
            }
            catch
            {
                //  Some (OpenAI compatible) end points can't list models
                return ValidateImageModel(def);
            }
            if ((models?.Length ?? 0) <= 0)
                return ValidateImageModel(def);
            bool exists = false;
            if (!String.IsNullOrEmpty(def))
            {
                foreach (var m in models)
                {
                    if (String.Equals(m.Id, def, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        def = m.Id;
                        break;
                    }
                }
            }
            if (exists && (RateImageModel(def, edit, transparent) >= 0))
                return def;
            String best = null;
            int bestRate = -1;
            foreach (var m in models)
            {
                var id = m.Id;
                if (String.IsNullOrEmpty(id))
                    continue;
                var r = RateImageModel(id, edit, transparent);
                if (r <= bestRate)
                    continue;
                bestRate = r;
                best = id;
            }
            //  Nothing suitable is available, use the default anyway (the API reports the error)
            if (best == null)
                return ValidateImageModel(def);
            var key = String.Concat(def, "|", best);
            if (!exists && (LastImageModelSubstitution != key))
            {
                LastImageModelSubstitution = key;
                Msg?.AddMessage(MessageLevels.Warning, $"{Name}: The default image {(edit ? "edit " : "")}model {def.ToQuoted()} isn't available, using {best.ToQuoted()} instead");
            }
            return best;
        }

        /// <summary>
        /// Get the size to use for an image, using the default size if a size isn't specified.
        /// If only the width or height is specified, the other one is computed using the aspect ratio of the default size.
        /// </summary>
        /// <param name="width">The requested width, 0 or less to use the default</param>
        /// <param name="height">The requested height, 0 or less to use the default</param>
        /// <returns>The width and height to use (always positive)</returns>
        protected (int Width, int Height) GetImageSize(int width, int height)
            => AiImageTools.GetImageSize(width, height, DefaultImageWidth, DefaultImageHeight);
    }

}
