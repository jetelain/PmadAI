using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Helpers for extracting reasoning token counts from <see cref="UsageDetails"/> across providers.
/// </summary>
public static class UsageDetailsReasoningExtensions
{
    /// <summary>
    /// Returns <see cref="UsageDetails.ReasoningTokenCount"/> when present, otherwise scans
    /// <see cref="UsageDetails.AdditionalCounts"/> for keys containing <c>"reason"</c> (case-insensitive)
    /// and returns the highest non-negative value, or <see langword="null"/> if none is reported.
    /// </summary>
    public static long? GetEffectiveReasoningTokenCount(this UsageDetails? usage)
    {
        if (usage == null)
        {
            return null;
        }

        if (usage.ReasoningTokenCount is >= 0)
        {
            return usage.ReasoningTokenCount.Value;
        }

        if (usage.AdditionalCounts is { Count: > 0 })
        {
            long? maxReasoning = null;
            foreach (var (key, value) in usage.AdditionalCounts)
            {
                if (value >= 0
                    && key.Contains("reason", StringComparison.OrdinalIgnoreCase)
                    && (!maxReasoning.HasValue || value > maxReasoning.Value))
                {
                    maxReasoning = value;
                }
            }

            return maxReasoning;
        }

        return null;
    }
}
