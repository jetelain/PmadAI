using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI;

/// <summary>
/// Extension methods for registering <see cref="ReasoningNormalizationChatClient"/> in an <see cref="IChatClient"/> pipeline.
/// </summary>
public static class ReasoningNormalizationChatClientExtensions
{
    /// <summary>
    /// Adds <see cref="ReasoningNormalizationChatClient"/> middleware to the chat client pipeline
    /// to normalize provider-specific raw reasoning metadata into <see cref="TextReasoningContent"/> updates
    /// without interpreting inline <c>&lt;think&gt;</c>/<c>&lt;/think&gt;</c> tags.
    /// </summary>
    public static ChatClientBuilder UseReasoningNormalization(
        this ChatClientBuilder builder,
        Action<ReasoningNormalizationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new ReasoningNormalizationOptions();
        configure?.Invoke(options);

        return builder.Use(innerClient => new ReasoningNormalizationChatClient(innerClient, options));
    }
}
