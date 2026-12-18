using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SysWeaver.AI
{
    public sealed partial class AnthropicAiService
    {
        /// <inheritdoc />
        protected override String CatalogProvider => AiModelProviders.Anthropic;

        /// <inheritdoc />
        protected override Task<List<AiModelInfo>> FetchModelDocs() => AnthropicModelDocs.Fetch();

        /// <inheritdoc />
        protected override String IconName => ServiceName + ".svg";
    }
}
