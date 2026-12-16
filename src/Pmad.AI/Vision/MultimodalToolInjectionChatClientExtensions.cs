using Microsoft.Extensions.AI;
using Pmad.AI.Vision;

namespace Pmad.AI;

/// <summary>
/// Extension methods for registering <see cref="MultimodalToolInjectionChatClient"/> in an <see cref="IChatClient"/> pipeline.
/// </summary>
public static class MultimodalToolInjectionChatClientExtensions
{
    /// <summary>
    /// Adds <see cref="MultimodalToolInjectionChatClient"/> middleware to the chat client pipeline,
    /// materializing staged visual payloads from tool calls after contiguous <see cref="ChatRole.Tool"/> runs
    /// while preserving KV-cache prefix stability.
    /// </summary>
    public static ChatClientBuilder UseMultimodalToolInjection(
        this ChatClientBuilder builder,
        IMultimodalAttachmentQueue queue,
        Action<MultimodalToolInjectionOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(queue);

        var options = new MultimodalToolInjectionOptions();
        configure?.Invoke(options);
        options.Validate();

        return builder.Use(innerClient => new MultimodalToolInjectionChatClient(innerClient, queue, options));
    }
}
