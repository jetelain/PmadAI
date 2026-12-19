namespace Pmad.AI.Reasoning;

/// <summary>
/// Reasoning/thinking capability metadata discovered from Ollama or compatible endpoints via <c>POST /api/show</c>.
/// </summary>
/// <param name="SupportsThinking">True if the model supports any thinking/reasoning mode.</param>
/// <param name="StringLevels">Supported string reasoning levels (e.g. <c>["low", "medium", "xhigh"]</c>).</param>
/// <param name="SupportsBooleanOnly">True if the model accepts only boolean think toggles (<c>[false, true]</c> or legacy thinking capability).</param>
/// <param name="DefaultLevel">Default thinking level reported by the model, or null if none/boolean.</param>
/// <param name="AllowsBooleanFalse">True if the model's <c>thinking.values</c> permits boolean <c>false</c> to disable thinking (absent on models like <c>gpt-oss</c>).</param>
public sealed record ModelThinkingCapability(
    bool SupportsThinking,
    IReadOnlyList<string> StringLevels,
    bool SupportsBooleanOnly,
    string? DefaultLevel,
    bool AllowsBooleanFalse = true)
{
    /// <summary>
    /// Capability descriptor indicating that thinking/reasoning is not supported.
    /// </summary>
    public static ModelThinkingCapability None { get; } = new(false, Array.Empty<string>(), false, null, false);

    /// <summary>
    /// Creates a capability descriptor for models supporting boolean on/off thinking toggles only.
    /// </summary>
    public static ModelThinkingCapability BooleanOnly(bool allowsBooleanFalse = true) =>
        new(true, Array.Empty<string>(), true, null, allowsBooleanFalse);
}
