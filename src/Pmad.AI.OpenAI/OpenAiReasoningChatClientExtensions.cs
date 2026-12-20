using Microsoft.Extensions.AI;
using Pmad.AI.OpenAI;
using Pmad.AI.Reasoning;

namespace Pmad.AI;

/// <summary>
/// Extension methods for wiring OpenAI-specific reasoning normalization and option gating
/// into a <see cref="ChatClientBuilder"/> pipeline.
/// </summary>
public static class OpenAiReasoningChatClientExtensions
{
    /// <summary>
    /// Adds <see cref="ReasoningNormalizationChatClient"/> configured with
    /// <see cref="OpenAiReasoningExtractor"/> to extract non-standard <c>delta.reasoning</c>,
    /// <c>message.reasoning</c>, and <c>reasoning_content</c> payloads without interpreting
    /// inline <c>&lt;think&gt;</c>/<c>&lt;/think&gt;</c> tags.
    /// </summary>
    public static ChatClientBuilder UseOpenAiReasoningNormalization(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.UseReasoningNormalization(options =>
        {
            options.RawResponseReasoningExtractor = OpenAiReasoningExtractor.TryExtractFromCompletion;
            options.RawStreamUpdateReasoningExtractor = OpenAiReasoningExtractor.TryExtractFromStreamUpdate;
            options.PreserveEmptyStreamUpdatePredicate = OpenAiReasoningExtractor.HasNonTextPayload;
        });
    }

    /// <summary>
    /// Adds <see cref="ReasoningOptionsChatClient"/> configured with OpenAI-compatible defaults
    /// (<see cref="ReasoningOptionsMiddlewareOptions.GateReasoningOnCapability"/> = <see langword="true"/>,
    /// <see cref="ReasoningOptionsMiddlewareOptions.NormalizeEffortForOpenAi"/> = <see langword="true"/>,
    /// <see cref="ReasoningOptionsMiddlewareOptions.SuppressUnsupportedTemperature"/> = <see langword="true"/>).
    /// </summary>
    public static ChatClientBuilder UseOpenAiReasoningOptions(
        this ChatClientBuilder builder,
        Action<ReasoningOptionsMiddlewareOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.UseReasoningOptions(options =>
        {
            options.GateReasoningOnCapability = true;
            options.NormalizeEffortForOpenAi = true;
            options.SuppressUnsupportedTemperature = true;
            configure?.Invoke(options);
        });
    }
}
