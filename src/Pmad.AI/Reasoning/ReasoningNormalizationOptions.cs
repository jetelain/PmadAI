namespace Pmad.AI.Reasoning;

/// <summary>
/// Configuration options for <see cref="ReasoningNormalizationChatClient"/>,
/// allowing provider SDK adapters (such as <c>Pmad.AI.OpenAI</c>) to plug in
/// raw-representation reasoning extraction without adding SDK dependencies to <c>Pmad.AI</c>.
/// </summary>
public sealed class ReasoningNormalizationOptions
{
    /// <summary>
    /// Optional extractor invoked on a non-streaming response's <c>RawRepresentation</c>
    /// when no structured <see cref="Microsoft.Extensions.AI.TextReasoningContent"/> is already present.
    /// </summary>
    public Func<object?, string?>? RawResponseReasoningExtractor { get; set; }

    /// <summary>
    /// Optional extractor invoked on a streaming update's <c>RawRepresentation</c>
    /// when no structured <see cref="Microsoft.Extensions.AI.TextReasoningContent"/> is already present.
    /// </summary>
    public Func<object?, string?>? RawStreamUpdateReasoningExtractor { get; set; }

    /// <summary>
    /// Optional predicate evaluated on a streaming update's <c>RawRepresentation</c> to preserve
    /// updates that appear empty after empty text stripping (for example, updates carrying only tool-call deltas or usage).
    /// </summary>
    public Func<object?, bool>? PreserveEmptyStreamUpdatePredicate { get; set; }
}
