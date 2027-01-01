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
            ExtendedPromptCache = p.ExtendedPromptCache;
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

        /// <inheritdoc />
        protected override AiLimit GetLimit(Exception ex)
        {
            if (ex is ClientResultException { Status: > 0 } c)
            {
                var r = c.GetRawResponse();
                TimeSpan? after = r != null && r.Headers.TryGetValue("retry-after", out var v) && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var s) && s > 0 && s < 1e6 ? TimeSpan.FromSeconds(s) : null;
                return AiLimit.FromStatus(c.Status, c.Message, after);
            }
            //  (the client collects the errors of its own tries)
            return base.GetLimit(ex);
        }

        /// <summary>
        /// Throw the error that a streamed answer ended with, when sending the request again can help
        /// </summary>
        /// <param name="error">The error, null for none</param>
        internal static void ThrowIfLimit(String error)
        {
            if (error == null)
                return;
            bool Has(String code) => error.Contains(code, StringComparison.OrdinalIgnoreCase);
            var status = Has("insufficient_quota") || Has("rate_limit") || Has("RateLimit") ? 429 : Has("overloaded") ? 503 : Has("server_error") || Has("ServerError") ? 500 : 0;
            if (AiLimit.FromStatus(status, error) is { } limit)
                throw new AiLimitException(limit);
        }

        readonly ApiKeyCredential ApiKey;
        readonly OpenAIClientOptions Options;

    }

}