using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Configuration options for <see cref="ReasoningOptionsChatClient"/>.
/// </summary>
public sealed class ReasoningOptionsMiddlewareOptions
{
    /// <summary>
    /// Optional fallback model identifier used when <see cref="ChatOptions.ModelId"/> is not set.
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>
    /// Default reasoning effort applied when the caller does not specify <see cref="ChatOptions.Reasoning"/>.
    /// </summary>
    public ReasoningEffort? DefaultEffort { get; set; }

    /// <summary>
    /// Optional explicit override for whether the target model supports reasoning:
    /// <see langword="null"/> auto-detects via <see cref="ReasoningModelClassifier.IsReasoningModelName"/>,
    /// <see langword="true"/> forces reasoning on, and <see langword="false"/> opts out.
    /// </summary>
    public bool? SupportsReasoning { get; set; }

    /// <summary>
    /// When <see langword="true"/> (default), populates <see cref="ChatOptions.Reasoning"/> on the cloned
    /// options when not cleared by capability gating. Set to <see langword="false"/> when using
    /// <see cref="ConfigureProviderOptions"/> for provider SDKs that also inspect <see cref="ChatOptions.Reasoning"/>
    /// (such as <c>OllamaSharp</c> or <c>GeminiDotnet</c>) so they do not double-apply or conflict with
    /// provider-specific options; in that case <see cref="ChatOptions.Reasoning"/> is cleared before
    /// invoking <see cref="ConfigureProviderOptions"/>.
    /// </summary>
    public bool PopulateChatOptionsReasoning { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/> (default), omits/clears <see cref="ChatOptions.Reasoning"/> when the
    /// target model does not support reasoning or when the effective effort is <see cref="ReasoningEffort.None"/>.
    /// </summary>
    public bool GateReasoningOnCapability { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, normalizes <see cref="ReasoningEffort.ExtraHigh"/> to
    /// <see cref="ReasoningEffort.High"/> for OpenAI-compatible endpoints that reject <c>xhigh</c>.
    /// </summary>
    public bool NormalizeEffortForOpenAi { get; set; }

    /// <summary>
    /// When <see langword="true"/> (default), clears <see cref="ChatOptions.Temperature"/> when
    /// <see cref="ReasoningModelClassifier.ShouldSuppressTemperature"/> returns <see langword="true"/>.
    /// </summary>
    public bool SuppressUnsupportedTemperature { get; set; } = true;

    /// <summary>
    /// Optional provider-specific callback invoked with the cloned <see cref="ChatOptions"/>,
    /// the resolved requested <see cref="ReasoningEffort"/> (before capability gating clears <c>None</c>),
    /// and the effective model identifier.
    /// </summary>
    public Action<ChatOptions, ReasoningEffort?, string?>? ConfigureProviderOptions { get; set; }
}
