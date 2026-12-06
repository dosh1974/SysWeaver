using OpenAI;
using System;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Http;
using System.Threading.Tasks;
using SysWeaver.Data;
using SysWeaver.MicroService;
using SysWeaver.Net;
using TiktokenSharp;

namespace SysWeaver.AI
{

    /// <summary>
    /// An AI service using the OpenAI API (or any OpenAI compatible end point)
    /// </summary>
    [WebApiUrl("../" + ServiceName)]
    [RequiredDep<ApiHttpServerModule>]
    [OptionalDep<IUserStorageService>]
    [OptionalDep<IQrCodeService>]
    [OptionalDep<IHaveAiTools>]
    [AiToolPrefix("")]
    public sealed partial class OpenAiService : AiServiceBase
    {

        /// <summary>
        /// Create the service
        /// </summary>
        /// <param name="sm">The service manager, used to find optional dependencies</param>
        /// <param name="p">Service parameters, null to use the defaults</param>
        /// <param name="msg">Optional message host</param>
        public OpenAiService(ServiceManager sm = null, OpenAiParams p = null, IMessageHost msg = null)
            : this(sm, p ?? new OpenAiParams(), msg, 0, null)
        {
        }

        /// <summary>
        /// Create the service with an own http client for its requests (ex: one that sends them through the user's browser,
        /// SysWeaver.BrowserRelay). Not used by the service manager (manifests): create the service in code.
        /// </summary>
        /// <param name="p">Service parameters, null to use the defaults</param>
        /// <param name="httpClient">The http client of the requests (give it an infinite time out: NetworkTimeoutSeconds applies), null for the default</param>
        public OpenAiService(OpenAiParams p, HttpClient httpClient)
            : this(null, p ?? new OpenAiParams(), null, 0, httpClient)
        {
        }

        internal const String ServiceName = "OpenAI";

        OpenAiService(ServiceManager sm, OpenAiParams p, IMessageHost msg, int _, HttpClient httpClient)
            : base(sm, p, msg, ServiceName, "gpt-4.1", "dall-e-3", "gpt-image-2")
        {
            msg = Msg;
            DefaultTier = p.DefaultTier;
            DefaultChatApi = p.DefaultChatApi;

            var apiKey = p.GetApiKey(false);
            ApiKey = new ApiKeyCredential(apiKey ?? "Demo");
            Options = new OpenAIClientOptions
            {
                Endpoint = String.IsNullOrEmpty(p.EndPoint) ? null : new Uri(p.EndPoint),
                OrganizationId = String.IsNullOrEmpty(p.OrganizationId) ? null : p.OrganizationId,
                ProjectId = String.IsNullOrEmpty(p.ProjectId) ? null : p.ProjectId,
                UserAgentApplicationId = String.IsNullOrEmpty(p.UserAgentApplicationId) ? null : p.UserAgentApplicationId,
                NetworkTimeout = TimeSpan.FromSeconds(Math.Max(5, p.NetworkTimeoutSeconds)),
            };
            if (httpClient != null)
                Options.Transport = new HttpClientPipelineTransport(httpClient);
            var tokenCache = EnvInfo.MakeAbsoulte(PathTemplate.Resolve(p.TokenCacheFolder ?? @"$(CommonApplicationData)/SysWeaver_Tiktoken/"));
            PathExt.EnsureFolderExist(tokenCache);
            TikToken.PBEFileDirectory = tokenCache;
            var cache = p.CacheTokensFor;
            if ((cache?.Length ?? 0) > 0)
            {
                msg?.AddMessage("Caching tokens:", MessageLevels.Debug);
                using (msg?.Tab())
                {
                    foreach (var t in cache)
                    {
                        TikToken tikToken = null;
                        Exception exception = null;
                        try
                        {
                            tikToken = GetToken(t);
                            tikToken.Encode("hello world");
                        }
                        catch (Exception ex)
                        {
                            exception = ex;
                        }
                        if (tikToken == null)
                        {
                            msg?.AddMessage(MessageLevels.Warning, $"Failed to get a TikToken for {t.ToQuoted()}", exception);
                        }
                        else
                        {
                            msg?.AddMessage(MessageLevels.Debug, $"Cached TikToken for {t.ToQuoted()}");
                        }
                    }
                }
            }
        }

        readonly ApiKeyCredential ApiKey;
        readonly OpenAIClientOptions Options;

        #region DEBUG

        /// <summary>
        /// Get a table with all available LLM models
        /// </summary>
        /// <param name="req"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebMenuTable(null, "Data/AiModels/Llm" + ServiceName, ServiceName + " LLM models", "All available LLM models from this " + ServiceName + " service")]
        public async Task<TypedTableData<AiLlmModel>> GetLlmModelTable(TableDataRequest req)
            => TableDataTools.GetTyped(req, await GetLlmModels().ConfigureAwait(false), ServiceName + " LLM models");

        /// <summary>
        /// Get a table with all available image models
        /// </summary>
        /// <param name="req"></param>
        /// <returns></returns>
        [WebApi]
        [WebApiAuth(Roles.AdminOps)]
        [WebMenuTable(null, "Data/AiModels/Image" + ServiceName, ServiceName + " image models", "All available image models from this " + ServiceName + " service")]
        public async Task<TypedTableData<AiImageModel>> GetImageModelTable(TableDataRequest req)
            => TableDataTools.GetTyped(req, await GetImageModels().ConfigureAwait(false), ServiceName + " image models");

        #endregion//DEBUG

    }


}