using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Token-boundary model family classifier for detecting reasoning-capable models,
/// Gemini thinking models, and temperature-restricted model families without raw substring false positives.
/// </summary>
public static class ReasoningModelClassifier
{
    private static readonly string[] SubstringMarkers = ["reasoning", "thinking", "qwq"];
    private static readonly string[] TokenMarkers = ["r1", "o1", "o3", "o4", "gpt-5", "reasoner"];
    private static readonly string[] TemperatureRestrictedTokenMarkers = ["o1", "o3", "o4", "gpt-5"];
    private static readonly string[] NonReasoningO1Tokens = ["o1-mini", "o1-preview"];
    private const string Gpt5Token = "gpt-5";
    private const string ChatSuffix = "-chat";
    private const string AnthropicClaudeToken = "claude";

    /// <summary>
    /// Determines whether <paramref name="modelId"/> indicates a reasoning model family
    /// (such as OpenAI o1/o3/o4/gpt-5 excluding <c>gpt-5-chat*</c> and <c>o1-mini</c>/<c>o1-preview</c>,
    /// DeepSeek R1/Reasoner, QwQ, or models tagged with <c>reasoning</c>/<c>thinking</c>).
    /// </summary>
    public static bool IsReasoningModelName(string? modelId)
    {
        var modelName = ExtractModelName(modelId);
        if (string.IsNullOrEmpty(modelName) || IsGpt5ChatModelName(modelName) || IsLegacyNonReasoningO1ModelName(modelName))
        {
            return false;
        }

        foreach (var marker in SubstringMarkers)
        {
            if (modelName.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var token in TokenMarkers)
        {
            if (IsTokenMatch(modelName, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="modelId"/> belongs to an OpenAI-style reasoning family
    /// (<c>o1</c>, <c>o3</c>, <c>o4</c>, <c>gpt-5</c>, including <c>o1-mini</c>/<c>o1-preview</c> and excluding
    /// <c>gpt-5-chat*</c>) that rejects explicit <c>temperature</c> sampling parameters.
    /// </summary>
    public static bool IsTemperatureRestrictedModelName(string? modelId)
    {
        var modelName = ExtractModelName(modelId);
        if (string.IsNullOrEmpty(modelName) || IsGpt5ChatModelName(modelName))
        {
            return false;
        }

        foreach (var token in TemperatureRestrictedTokenMarkers)
        {
            if (IsTokenMatch(modelName, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> for Anthropic Claude model identifiers
    /// (e.g., <c>anthropic/claude-sonnet-4</c>, <c>claude-3-7-sonnet</c>) that disallow
    /// <c>temperature</c> when extended thinking / reasoning is active.
    /// </summary>
    public static bool IsAnthropicClaudeModelName(string? modelId)
    {
        var modelName = ExtractModelName(modelId);
        return !string.IsNullOrEmpty(modelName) && IsTokenMatch(modelName, AnthropicClaudeToken);
    }

    /// <summary>
    /// Returns <see langword="true"/> for Gemini thinking-capable chat models
    /// (<c>gemini-2.5*</c>, <c>gemini-3*</c>, or <c>gemini*thinking*</c>), excluding image generation models.
    /// </summary>
    public static bool IsGeminiThinkingModelName(string? modelId)
    {
        var modelName = ExtractModelName(modelId);
        if (string.IsNullOrEmpty(modelName))
        {
            return false;
        }

        if (modelName.Contains("-image", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return HasVersionPrefix(modelName, "gemini-2.5")
            || HasVersionPrefix(modelName, "gemini-3")
            || (modelName.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                && modelName.Contains("thinking", StringComparison.OrdinalIgnoreCase));
    }

    private static string ExtractModelName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return string.Empty;
        }

        var trimmed = modelId.Trim();
        var slashIndex = trimmed.LastIndexOf('/');
        return slashIndex >= 0 ? trimmed[(slashIndex + 1)..] : trimmed;
    }

    private static bool HasVersionPrefix(string modelName, string prefix) =>
        modelName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (modelName.Length == prefix.Length || !char.IsDigit(modelName[prefix.Length]));

    /// <summary>
    /// Determines whether explicit <c>temperature</c> should be suppressed for <paramref name="modelId"/>
    /// given the active <paramref name="activeEffort"/> and optional <paramref name="supportsReasoningOverride"/>.
    /// </summary>
    public static bool ShouldSuppressTemperature(
        string? modelId,
        ReasoningEffort? activeEffort,
        bool? supportsReasoningOverride = null)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        if (IsTemperatureRestrictedModelName(modelId))
        {
            return true;
        }

        return activeEffort is { } effort
            && effort != ReasoningEffort.None
            && IsAnthropicClaudeModelName(modelId)
            && supportsReasoningOverride != false;
    }

    private static bool IsGpt5ChatModelName(string modelId)
    {
        int index = 0;
        while ((index = modelId.IndexOf(Gpt5Token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = index == 0 || !char.IsLetterOrDigit(modelId[index - 1]);
            int pos = index + Gpt5Token.Length;
            if (startOk)
            {
                if (pos < modelId.Length && modelId[pos] == '.' && pos + 1 < modelId.Length && char.IsAsciiDigit(modelId[pos + 1]))
                {
                    pos++;
                    while (pos < modelId.Length && char.IsAsciiDigit(modelId[pos]))
                    {
                        pos++;
                    }
                }

                if (modelId.AsSpan(pos).StartsWith(ChatSuffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    int afterChat = pos + ChatSuffix.Length;
                    if (afterChat >= modelId.Length || !char.IsLetterOrDigit(modelId[afterChat]))
                    {
                        return true;
                    }
                }
            }

            index++;
        }

        return false;
    }

    private static bool IsLegacyNonReasoningO1ModelName(string modelId)
    {
        foreach (var token in NonReasoningO1Tokens)
        {
            if (IsTokenMatch(modelId, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches <paramref name="token"/> case-insensitively inside <paramref name="text"/>
    /// only when bounded by non-alphanumeric characters (or string start/end).
    /// </summary>
    public static bool IsTokenMatch(string? text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token))
        {
            return false;
        }

        int index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            int afterIndex = index + token.Length;
            bool endOk = afterIndex >= text.Length || !char.IsLetterOrDigit(text[afterIndex]);

            if (startOk && endOk)
            {
                return true;
            }

            index++;
        }

        return false;
    }
}
