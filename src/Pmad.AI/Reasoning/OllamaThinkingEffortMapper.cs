using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Deterministic mapper translating <see cref="ReasoningEffort"/> and string effort levels
/// to Ollama's native <c>think</c> parameter values based on dynamically discovered <see cref="ModelThinkingCapability"/>.
/// </summary>
public static class OllamaThinkingEffortMapper
{
    private static readonly string[] CanonicalRank = ["minimal", "low", "medium", "high", "xhigh", "maximum"];

    /// <summary>
    /// Maps a <see cref="ReasoningEffort"/> enum value to the model's native <c>think</c> parameter value.
    /// Returns <see langword="null"/> when thinking is unsupported or <c>false</c> is disallowed (to omit the parameter),
    /// a <see cref="bool"/> (<see langword="false"/> or <see langword="true"/>) for boolean toggles,
    /// or a <see cref="string"/> level (e.g. <c>"low"</c>, <c>"medium"</c>, <c>"xhigh"</c>).
    /// </summary>
    public static object? MapThinkingEffort(ReasoningEffort effort, ModelThinkingCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);

        if (!capability.SupportsThinking)
        {
            return null;
        }

        if (effort == ReasoningEffort.None)
        {
            return capability.AllowsBooleanFalse ? false : null;
        }

        var validLevels = GetNormalizedLevels(capability.StringLevels);

        if (validLevels.Count == 0)
        {
            return capability.SupportsBooleanOnly ? true : null;
        }

        var orderedLevels = OrderByCanonicalRank(validLevels);

        return effort switch
        {
            ReasoningEffort.Low => ResolveLow(validLevels, orderedLevels),
            ReasoningEffort.Medium => ResolveMedium(capability.DefaultLevel, validLevels, orderedLevels),
            ReasoningEffort.High => ResolveHigh(validLevels, orderedLevels),
            ReasoningEffort.ExtraHigh => ResolveExtraHigh(validLevels, orderedLevels),
            _ => ResolveDefault(capability.DefaultLevel, validLevels, orderedLevels)
        };
    }

    /// <summary>
    /// Resolves a requested string effort against the model's supported <see cref="ModelThinkingCapability.StringLevels"/>.
    /// Returns <see cref="string.Empty"/> when thinking is unsupported or explicitly disabled
    /// (use <see cref="BuildThinkValue"/> to map disable tokens to boolean <see langword="false"/>),
    /// or <c>"true"</c> for boolean-only models.
    /// </summary>
    public static string ResolveReasoningEffort(string? requestedEffort, ModelThinkingCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);

        if (!capability.SupportsThinking || ReasoningEffortParser.IsDisabled(requestedEffort))
        {
            return string.Empty;
        }

        var validLevels = GetNormalizedLevels(capability.StringLevels);
        if (validLevels.Count == 0)
        {
            return capability.SupportsBooleanOnly ? "true" : string.Empty;
        }

        var orderedLevels = OrderByCanonicalRank(validLevels);

        if (string.IsNullOrWhiteSpace(requestedEffort))
        {
            return ResolveDefault(capability.DefaultLevel, validLevels, orderedLevels);
        }

        var requested = requestedEffort.Trim().ToLowerInvariant() switch
        {
            "extrahigh" or "extra_high" or "extra-high" => "xhigh",
            "max" => "maximum",
            var other => other
        };

        if (requested == "medium")
        {
            return ResolveMedium(capability.DefaultLevel, validLevels, orderedLevels);
        }

        if (requested == "high")
        {
            return ResolveHigh(validLevels, orderedLevels);
        }

        if (requested is "xhigh" or "maximum")
        {
            return validLevels.Contains(requested) ? requested : ResolveExtraHigh(validLevels, orderedLevels);
        }

        if (validLevels.Contains(requested))
        {
            return requested;
        }

        int target = Array.IndexOf(CanonicalRank, requested);
        if (target < 0)
        {
            return ResolveDefault(capability.DefaultLevel, validLevels, orderedLevels);
        }

        return ResolveClosestCanonicalRank(target, orderedLevels, orderedLevels[0]);
    }

    /// <summary>
    /// Maps a requested string effort (including disable tokens such as <c>"none"</c>/<c>"off"</c>/<c>"false"</c>)
    /// to Ollama's native <c>think</c> parameter value (<see cref="bool"/>, <see cref="string"/>, or <see langword="null"/> to omit).
    /// </summary>
    public static object? BuildThinkValue(string? requestedEffort, ModelThinkingCapability capability)
    {
        ArgumentNullException.ThrowIfNull(capability);

        if (!capability.SupportsThinking)
        {
            return null;
        }

        if (ReasoningEffortParser.IsDisabled(requestedEffort))
        {
            return capability.AllowsBooleanFalse ? false : null;
        }

        var validLevels = GetNormalizedLevels(capability.StringLevels);
        if (validLevels.Count == 0)
        {
            return capability.SupportsBooleanOnly ? true : null;
        }

        var resolved = ResolveReasoningEffort(requestedEffort, capability);
        return string.IsNullOrEmpty(resolved) ? null : resolved;
    }

    private static string ResolveLow(List<string> validLevels, List<string> orderedLevels)
    {
        if (validLevels.Contains("low"))
        {
            return "low";
        }

        return orderedLevels[0];
    }

    private static string ResolveMedium(string? defaultLevel, List<string> validLevels, List<string> orderedLevels)
    {
        if (validLevels.Contains("medium"))
        {
            return "medium";
        }

        return ResolveDefault(defaultLevel, validLevels, orderedLevels);
    }

    private static string ResolveDefault(string? defaultLevel, List<string> validLevels, List<string> orderedLevels)
    {
        if (!string.IsNullOrWhiteSpace(defaultLevel))
        {
            var def = defaultLevel.Trim().ToLowerInvariant();
            if (validLevels.Contains(def))
            {
                return def;
            }
        }

        if (validLevels.Contains("medium"))
        {
            return "medium";
        }

        int medianIndex = (orderedLevels.Count - 1) / 2;
        return orderedLevels[medianIndex];
    }

    private static string ResolveHigh(List<string> validLevels, List<string> orderedLevels)
    {
        if (validLevels.Contains("high"))
        {
            return "high";
        }

        return ResolveClosestCanonicalRank(Array.IndexOf(CanonicalRank, "high"), orderedLevels, orderedLevels[^1]);
    }

    private static string ResolveExtraHigh(List<string> validLevels, List<string> orderedLevels)
    {
        for (int i = CanonicalRank.Length - 1; i >= 0; i--)
        {
            var rankLevel = CanonicalRank[i];
            if (validLevels.Contains(rankLevel))
            {
                return rankLevel;
            }
        }

        return orderedLevels[^1];
    }

    private static string ResolveClosestCanonicalRank(int targetRank, List<string> orderedLevels, string fallback)
    {
        return orderedLevels
            .Select(s => (Level: s, Rank: Array.IndexOf(CanonicalRank, s)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => Math.Abs(x.Rank - targetRank))
            .ThenBy(x => x.Rank)
            .Select(x => x.Level)
            .DefaultIfEmpty(fallback)
            .First();
    }

    private static List<string> GetNormalizedLevels(IReadOnlyList<string>? levels)
    {
        if (levels == null || levels.Count == 0)
        {
            return [];
        }

        return levels
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
    }

    private static List<string> OrderByCanonicalRank(List<string> validLevels)
    {
        return validLevels
            .OrderBy(s =>
            {
                var r = Array.IndexOf(CanonicalRank, s);
                return r >= 0 ? r : CanonicalRank.Length;
            })
            .ToList();
    }
}
