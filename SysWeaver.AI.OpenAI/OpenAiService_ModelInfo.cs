using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public sealed partial class OpenAiService
    {
        /// <summary>
        /// True if the service talks to OpenAI's own server (not an OpenAI compatible server such as LM Studio or Ollama)
        /// </summary>
        bool IsOpenAiServer
        {
            get
            {
                var ep = Options.Endpoint;
                return (ep == null) || ep.Host.EndsWith("openai.com", StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <inheritdoc />
        protected override String CatalogProvider => IsOpenAiServer ? AiModelProviders.OpenAi : null;

        /// <inheritdoc />
        protected override Task<List<AiModelInfo>> FetchModelDocs() => OpenAiModelDocs.Fetch();

        /// <inheritdoc />
        protected override String IconName => ServiceName + ".svg";
    }
}
