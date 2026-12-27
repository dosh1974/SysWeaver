using System;

namespace SysWeaver.AI
{
    /// <summary>
    /// The tokens a chat completion used, see <see cref="IAiService.OnTokenUse"/>
    /// </summary>
    /// <param name="Model">The model that answered</param>
    /// <param name="InputTokens">The input tokens, cached ones included</param>
    /// <param name="CachedTokens">The input tokens that were read from the provider's prompt cache (billed at a fraction of the input price)</param>
    /// <param name="OutputTokens">The output tokens (reasoning included)</param>
    /// <param name="Fees">What was paid besides the tokens in USD (the web searches)</param>
    public readonly record struct AiTokenUse(String Model, long InputTokens, long CachedTokens, long OutputTokens, double Fees = 0);
}
