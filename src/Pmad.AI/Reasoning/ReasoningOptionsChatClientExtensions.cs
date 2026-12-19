using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI;

/// <summary>
/// Extension methods for registering <see cref="ReasoningOptionsChatClient"/> in an <see cref="IChatClient"/> pipeline.
/// </summary>
public static class ReasoningOptionsChatClientExtensions
{
    /// <summary>
    /// Adds <see cref="ReasoningOptionsChatClient"/> middleware to the chat client pipeline
    /// to apply default reasoning effort, gate <see cref="ChatOptions.Reasoning"/> on capability,
    /// suppress unsupported <c>Temperature</c>, and invoke provider-specific configuration hooks.
    /// </summary>
    public static ChatClientBuilder UseReasoningOptions(
        this ChatClientBuilder builder,
        Action<ReasoningOptionsMiddlewareOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new ReasoningOptionsMiddlewareOptions();
        configure?.Invoke(options);

        return builder.Use(innerClient => new ReasoningOptionsChatClient(innerClient, options));
    }
}
