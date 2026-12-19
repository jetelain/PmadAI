using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Parses, normalizes, and formats canonical reasoning effort strings and
/// <see cref="ReasoningEffort"/> values across LLM providers.
/// </summary>
public static class ReasoningEffortParser
{
    /// <summary>
    /// Attempts to parse a reasoning effort string (case-insensitive) into a <see cref="ReasoningEffort"/>.
    /// Supports <c>none</c>/<c>off</c>/<c>false</c>, <c>minimal</c>/<c>low</c>, <c>medium</c>, <c>high</c>,
    /// and <c>xhigh</c>/<c>extrahigh</c>/<c>extra_high</c>/<c>extra-high</c>/<c>maximum</c>/<c>max</c>.
    /// </summary>
    public static bool TryParse(string? value, out ReasoningEffort effort)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            effort = default;
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "none":
            case "off":
            case "false":
                effort = ReasoningEffort.None;
                return true;

            case "minimal":
            case "low":
                effort = ReasoningEffort.Low;
                return true;

            case "medium":
                effort = ReasoningEffort.Medium;
                return true;

            case "high":
                effort = ReasoningEffort.High;
                return true;

            case "xhigh":
            case "extrahigh":
            case "extra_high":
            case "extra-high":
            case "maximum":
            case "max":
                effort = ReasoningEffort.ExtraHigh;
                return true;

            default:
                effort = default;
                return false;
        }
    }

    /// <summary>
    /// Parses <paramref name="value"/> into a <see cref="ReasoningEffort"/>, falling back to
    /// <paramref name="defaultEffort"/> when <paramref name="value"/> is null, empty, or unrecognized.
    /// </summary>
    public static ReasoningEffort ParseOrDefault(string? value, ReasoningEffort defaultEffort = ReasoningEffort.Medium) =>
        TryParse(value, out var effort) ? effort : defaultEffort;

    /// <summary>
    /// Converts a <see cref="ReasoningEffort"/> value to its lowercase canonical string token
    /// (<c>"none"</c>, <c>"low"</c>, <c>"medium"</c>, <c>"high"</c>, or <c>"xhigh"</c>).
    /// </summary>
    public static string ToCanonicalString(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => "medium"
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="value"/> explicitly disables thinking/reasoning
    /// (<c>"none"</c>, <c>"off"</c>, or <c>"false"</c>, case-insensitive).
    /// </summary>
    public static bool IsDisabled(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim();
        return string.Equals(normalized, "none", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves a human-readable reasoning effort label from <see cref="ChatOptions"/>,
    /// inspecting <see cref="ChatOptions.Reasoning"/> first and falling back to Ollama <c>think</c>
    /// or OpenAI <c>reasoning_effort</c> additional properties.
    /// </summary>
    public static string ResolveEffectiveLabel(ChatOptions? options)
    {
        if (options?.Reasoning?.Effort is { } reasoningEffort)
        {
            return reasoningEffort switch
            {
                ReasoningEffort.None => "none",
                ReasoningEffort.Low => "low",
                ReasoningEffort.Medium => "medium",
                ReasoningEffort.High => "high",
                ReasoningEffort.ExtraHigh => "xhigh",
                _ => "unknown"
            };
        }

        if (options?.AdditionalProperties == null)
        {
            return "unknown";
        }

        if (options.AdditionalProperties.TryGetValue("think", out var thinkVal) && thinkVal != null)
        {
            if (thinkVal is bool enabled)
            {
                return enabled ? "default" : "none";
            }

            if (thinkVal is JsonElement je)
            {
                switch (je.ValueKind)
                {
                    case JsonValueKind.Null:
                    case JsonValueKind.Undefined:
                        break;
                    case JsonValueKind.True:
                        return "default";
                    case JsonValueKind.False:
                        return "none";
                    case JsonValueKind.String:
                        var str = je.GetString()?.Trim();
                        return string.IsNullOrWhiteSpace(str) ? "default" : str;
                    default:
                        var jsonText = je.ToString().Trim();
                        return string.IsNullOrWhiteSpace(jsonText) ? "default" : jsonText;
                }
            }
            else
            {
                var text = thinkVal.ToString()?.Trim();
                return string.IsNullOrWhiteSpace(text) ? "default" : text;
            }
        }

        if (options.AdditionalProperties.TryGetValue("reasoning_effort", out var openAiRe)
            && openAiRe != null)
        {
            string? text;
            if (openAiRe is JsonElement je)
            {
                text = je.ValueKind switch
                {
                    JsonValueKind.String => je.GetString()?.Trim(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => je.ToString().Trim()
                };
            }
            else
            {
                text = openAiRe.ToString()?.Trim();
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return "unknown";
    }
}
