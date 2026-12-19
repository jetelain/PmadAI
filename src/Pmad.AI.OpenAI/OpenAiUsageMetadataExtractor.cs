using System.ClientModel.Primitives;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace Pmad.AI.OpenAI;

/// <summary>
/// Centralizes reflection-free extraction of cached prompt token counts, input/output token counts,
/// and provider-reported USD call costs from <see cref="UsageDetails"/>, OpenAI SDK
/// <see cref="ChatTokenUsage.Patch"/>, and raw JSON metadata.
/// </summary>
public static class OpenAiUsageMetadataExtractor
{
    public const string UsagePropertyKey = "usage";
    public const string PromptTokensPropertyKey = "prompt_tokens";
    public const string CompletionTokensPropertyKey = "completion_tokens";
    public const string PromptTokensDetailsPropertyKey = "prompt_tokens_details";
    public const string CachedTokensPropertyKey = "cached_tokens";
    public const string CacheReadInputTokensPropertyKey = "cache_read_input_tokens";
    public const string CostPropertyKey = "cost";
    private const double MaxSafeDecimalDouble = 7.9e28;
    private static ReadOnlySpan<byte> JsonPathCost => "$.cost"u8;
    private static ReadOnlySpan<byte> JsonPathCachedTokens => "$.cached_tokens"u8;
    private static ReadOnlySpan<byte> JsonPathCacheReadInputTokens => "$.cache_read_input_tokens"u8;
    private const int MaxUnwrapDepth = 8;

    /// <summary>
    /// Extracts cached input token counts from <see cref="UsageDetails"/>, OpenAI <see cref="ChatTokenUsage"/>,
    /// or raw JSON <c>usage</c> additional properties.
    /// </summary>
    public static long? ExtractCachedInputTokens(
        UsageDetails? details,
        AdditionalPropertiesDictionary? additionalProperties = null,
        object? rawRepresentation = null)
    {
        bool seenZero = false;

        if (details != null)
        {
            if (details.CachedInputTokenCount is > 0)
            {
                return details.CachedInputTokenCount.Value;
            }

            if (details.CachedInputTokenCount == 0)
            {
                seenZero = true;
            }

            if (details.AdditionalCounts is { Count: > 0 })
            {
                long? cacheReadInputTokens = null;
                foreach (var (key, value) in details.AdditionalCounts)
                {
                    if (value < 0)
                    {
                        continue;
                    }

                    if (string.Equals(key, CachedTokensPropertyKey, StringComparison.OrdinalIgnoreCase))
                    {
                        if (value > 0)
                        {
                            return value;
                        }

                        seenZero = true;
                        continue;
                    }

                    if (string.Equals(key, CacheReadInputTokensPropertyKey, StringComparison.OrdinalIgnoreCase))
                    {
                        if (value > 0 || !cacheReadInputTokens.HasValue)
                        {
                            cacheReadInputTokens = value;
                        }
                    }
                }

                if (cacheReadInputTokens is > 0)
                {
                    return cacheReadInputTokens.Value;
                }

                if (cacheReadInputTokens == 0)
                {
                    seenZero = true;
                }
            }
        }

        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage != null)
        {
            if (tokenUsage.InputTokenDetails is { CachedTokenCount: > 0 } inputDetails)
            {
                return inputDetails.CachedTokenCount;
            }

            var patchCachedTokens = ExtractCachedTokensFromChatTokenUsagePatch(tokenUsage);
            if (patchCachedTokens is > 0)
            {
                return patchCachedTokens.Value;
            }

            if (tokenUsage.InputTokenDetails is { CachedTokenCount: 0 } || patchCachedTokens == 0)
            {
                seenZero = true;
            }
        }

        var fromRawUsage = ExtractCachedInputTokensFromRawUsage(additionalProperties);
        if (fromRawUsage is > 0)
        {
            return fromRawUsage.Value;
        }

        if (fromRawUsage == 0)
        {
            seenZero = true;
        }

        return seenZero ? 0 : null;
    }

    /// <summary>
    /// Extracts cached input token counts from a <see cref="ChatResponse"/> or its embedded <see cref="UsageContent"/>.
    /// </summary>
    public static long? ExtractCachedInputTokens(ChatResponse? response)
    {
        if (response == null)
        {
            return null;
        }

        bool seenZero = false;
        var fromResponse = ExtractCachedInputTokens(
            response.Usage,
            response.AdditionalProperties,
            response.RawRepresentation);
        if (fromResponse is > 0)
        {
            return fromResponse.Value;
        }

        if (fromResponse == 0)
        {
            seenZero = true;
        }

        if (response.Messages != null)
        {
            foreach (var message in response.Messages)
            {
                if (message?.Contents == null)
                {
                    continue;
                }

                foreach (var content in message.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        var fromUsageContent = ExtractCachedInputTokens(
                            uc.Details,
                            uc.AdditionalProperties,
                            uc.RawRepresentation);
                        if (fromUsageContent is > 0)
                        {
                            return fromUsageContent.Value;
                        }

                        if (fromUsageContent == 0)
                        {
                            seenZero = true;
                        }
                    }
                }
            }
        }

        return seenZero ? 0 : null;
    }

    /// <summary>
    /// Extracts cached input token counts from a <see cref="ChatResponseUpdate"/> or its embedded <see cref="UsageContent"/>.
    /// </summary>
    public static long? ExtractCachedInputTokens(ChatResponseUpdate? update)
    {
        if (update == null)
        {
            return null;
        }

        bool seenZero = false;
        if (update.Contents != null)
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent uc)
                {
                    var fromUsageContent = ExtractCachedInputTokens(
                        uc.Details,
                        uc.AdditionalProperties,
                        uc.RawRepresentation);
                    if (fromUsageContent is > 0)
                    {
                        return fromUsageContent.Value;
                    }

                    if (fromUsageContent == 0)
                    {
                        seenZero = true;
                    }
                }
            }
        }

        var fromUpdate = ExtractCachedInputTokens(null, update.AdditionalProperties, update.RawRepresentation);
        if (fromUpdate is > 0)
        {
            return fromUpdate.Value;
        }

        return (seenZero || fromUpdate == 0) ? 0 : null;
    }

    /// <summary>
    /// Clamps <paramref name="cachedInputTokens"/> to <c>[0, promptTokens]</c>, returning <see langword="null"/>
    /// when negative or absent.
    /// </summary>
    public static long? ClampCachedInputTokens(long? cachedInputTokens, long? promptTokens)
    {
        if (cachedInputTokens is not >= 0)
        {
            return null;
        }

        if (promptTokens is >= 0)
        {
            return Math.Min(cachedInputTokens.Value, promptTokens.Value);
        }

        return cachedInputTokens.Value;
    }

    /// <summary>
    /// Extracts raw input and output token counts from an OpenAI <see cref="ChatTokenUsage"/>
    /// or <c>AdditionalProperties["usage"]</c> JSON fallback.
    /// </summary>
    public static (long? InputTokens, long? OutputTokens) ExtractTokenCounts(
        AdditionalPropertiesDictionary? additionalProperties,
        object? rawRepresentation)
    {
        long? inputTokens = null;
        long? outputTokens = null;

        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage != null)
        {
            if (tokenUsage.InputTokenCount >= 0)
            {
                inputTokens = tokenUsage.InputTokenCount;
            }

            if (tokenUsage.OutputTokenCount >= 0)
            {
                outputTokens = tokenUsage.OutputTokenCount;
            }
        }

        if ((!inputTokens.HasValue || !outputTokens.HasValue)
            && additionalProperties != null
            && additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            && rawUsage is JsonElement je
            && je.ValueKind == JsonValueKind.Object)
        {
            if (!inputTokens.HasValue
                && je.TryGetProperty(PromptTokensPropertyKey, out var pt)
                && TryGetNonNegativeInt64(pt, out var ptVal))
            {
                inputTokens = ptVal;
            }

            if (!outputTokens.HasValue
                && je.TryGetProperty(CompletionTokensPropertyKey, out var ct)
                && TryGetNonNegativeInt64(ct, out var ctVal))
            {
                outputTokens = ctVal;
            }
        }

        return (inputTokens, outputTokens);
    }

    /// <summary>
    /// Extracts a provider-reported USD call cost from a <see cref="ChatResponse"/> or its embedded <see cref="UsageContent"/>.
    /// </summary>
    public static decimal? ExtractProviderReportedCostUsd(ChatResponse? response)
    {
        if (response == null)
        {
            return null;
        }

        var fromResponse = ExtractProviderReportedCostUsd(response.RawRepresentation, response.AdditionalProperties);
        if (fromResponse.HasValue)
        {
            return fromResponse.Value;
        }

        if (response.Messages != null)
        {
            foreach (var message in response.Messages)
            {
                if (message?.Contents == null)
                {
                    continue;
                }

                foreach (var content in message.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        var fromUsageContent = ExtractProviderReportedCostUsd(uc.RawRepresentation, uc.AdditionalProperties);
                        if (fromUsageContent.HasValue)
                        {
                            return fromUsageContent.Value;
                        }
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts a provider-reported USD call cost from a <see cref="ChatResponseUpdate"/> or its embedded <see cref="UsageContent"/>.
    /// </summary>
    public static decimal? ExtractProviderReportedCostUsd(ChatResponseUpdate? update)
    {
        if (update == null)
        {
            return null;
        }

        if (update.Contents != null)
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent uc)
                {
                    var fromUsageContent = ExtractProviderReportedCostUsd(uc.RawRepresentation, uc.AdditionalProperties);
                    if (fromUsageContent.HasValue)
                    {
                        return fromUsageContent.Value;
                    }
                }
            }
        }

        return ExtractProviderReportedCostUsd(update.RawRepresentation, update.AdditionalProperties);
    }

    /// <summary>
    /// Extracts a provider-reported USD call cost from a raw OpenAI <see cref="ChatTokenUsage.Patch"/>
    /// or <c>AdditionalProperties["usage"]</c> JSON fallback.
    /// </summary>
    public static decimal? ExtractProviderReportedCostUsd(
        object? rawRepresentation,
        AdditionalPropertiesDictionary? additionalProperties = null)
    {
        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage != null)
        {
            var patchCost = ExtractCostFromChatTokenUsagePatch(tokenUsage);
            if (patchCost.HasValue)
            {
                return patchCost.Value;
            }
        }

        return ExtractCostFromAdditionalProperties(additionalProperties);
    }

    private static ChatTokenUsage? UnwrapChatTokenUsage(object? rawRepresentation, int depth = 0)
    {
        if (depth >= MaxUnwrapDepth)
        {
            return null;
        }

        return rawRepresentation switch
        {
            ChatTokenUsage usage => usage,
            ChatCompletion completion => completion.Usage,
            StreamingChatCompletionUpdate streamUpdate => streamUpdate.Usage,
            UsageContent usageContent => UnwrapChatTokenUsage(usageContent.RawRepresentation, depth + 1),
            ChatResponse chatResponse => UnwrapChatTokenUsage(chatResponse.RawRepresentation, depth + 1),
            ChatResponseUpdate chatUpdate => UnwrapChatTokenUsage(chatUpdate.RawRepresentation, depth + 1),
            _ => null
        };
    }

    private static long? ExtractCachedTokensFromChatTokenUsagePatch(ChatTokenUsage tokenUsage)
    {
#pragma warning disable SCME0001
        ref var patch = ref tokenUsage.Patch;
        var cachedTokens = TryReadNonNegativeInt64FromPatch(ref patch, JsonPathCachedTokens);
        if (cachedTokens is > 0)
        {
            return cachedTokens.Value;
        }

        var cacheRead = TryReadNonNegativeInt64FromPatch(ref patch, JsonPathCacheReadInputTokens);
        if (cacheRead is > 0)
        {
            return cacheRead.Value;
        }

        return cachedTokens ?? cacheRead;
#pragma warning restore SCME0001
    }

#pragma warning disable SCME0001
    private static long? TryReadNonNegativeInt64FromPatch(ref JsonPatch patch, ReadOnlySpan<byte> jsonPath)
    {
        if (patch.TryGetJson(jsonPath, out var jsonBytes) && !jsonBytes.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBytes);
                return TryGetNonNegativeInt64(doc.RootElement, out var parsed) ? parsed : null;
            }
            catch (JsonException)
            {
                // Ignore malformed non-numeric cached token metadata in provider patch.
                return null;
            }
        }

        try
        {
            if (patch.TryGetValue(jsonPath, out long value))
            {
                return value >= 0 ? value : null;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or JsonException)
        {
            // Ignore non-integer patch metadata.
        }

        return null;
    }
#pragma warning restore SCME0001

    private static bool TryGetNonNegativeInt64(JsonElement element, out long value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value) && value >= 0)
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static decimal? ExtractCostFromChatTokenUsagePatch(ChatTokenUsage tokenUsage)
    {
#pragma warning disable SCME0001
        ref var patch = ref tokenUsage.Patch;
        if (patch.TryGetValue(JsonPathCost, out decimal decCost))
        {
            return decCost >= 0m ? decCost : null;
        }

        if (patch.TryGetValue(JsonPathCost, out double dblCost))
        {
            return double.IsFinite(dblCost) && dblCost >= 0d && dblCost <= MaxSafeDecimalDouble
                ? (decimal)dblCost
                : null;
        }

        if (patch.TryGetValue(JsonPathCost, out string? strCost))
        {
            return TryParseNonNegativeDecimal(strCost, out var parsedCost) ? parsedCost : null;
        }

        if (patch.TryGetJson(JsonPathCost, out var jsonBytes) && !jsonBytes.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBytes);
                return TryExtractNonNegativeDecimal(doc.RootElement, out var jsonCost) ? jsonCost : null;
            }
            catch (JsonException)
            {
                // Ignore malformed non-numeric provider cost metadata.
                return null;
            }
        }
#pragma warning restore SCME0001

        return null;
    }

    private static long? ExtractCachedInputTokensFromRawUsage(AdditionalPropertiesDictionary? additionalProperties)
    {
        if (additionalProperties == null
            || !additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            || rawUsage is not JsonElement je
            || je.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool seenZero = false;

        if (je.TryGetProperty(PromptTokensDetailsPropertyKey, out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty(CachedTokensPropertyKey, out var nestedCached)
            && TryGetNonNegativeInt64(nestedCached, out var nestedVal))
        {
            if (nestedVal > 0)
            {
                return nestedVal;
            }

            seenZero = true;
        }

        if (je.TryGetProperty(CachedTokensPropertyKey, out var directCached)
            && TryGetNonNegativeInt64(directCached, out var directVal))
        {
            if (directVal > 0)
            {
                return directVal;
            }

            seenZero = true;
        }

        if (je.TryGetProperty(CacheReadInputTokensPropertyKey, out var cacheRead)
            && TryGetNonNegativeInt64(cacheRead, out var cacheReadVal))
        {
            if (cacheReadVal > 0)
            {
                return cacheReadVal;
            }

            seenZero = true;
        }

        return seenZero ? 0 : null;
    }

    private static decimal? ExtractCostFromAdditionalProperties(AdditionalPropertiesDictionary? additionalProperties)
    {
        if (additionalProperties == null
            || !additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            || rawUsage is not JsonElement je
            || je.ValueKind != JsonValueKind.Object
            || !je.TryGetProperty(CostPropertyKey, out var costProp))
        {
            return null;
        }

        return TryExtractNonNegativeDecimal(costProp, out var cost) ? cost : null;
    }

    private static bool TryExtractNonNegativeDecimal(JsonElement element, out decimal value)
    {
        value = 0m;
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetDecimal(out var decVal))
            {
                if (decVal >= 0m)
                {
                    value = decVal;
                    return true;
                }

                return false;
            }

            if (element.TryGetDouble(out var dblVal) && double.IsFinite(dblVal) && dblVal >= 0d && dblVal <= MaxSafeDecimalDouble)
            {
                value = (decimal)dblVal;
                return true;
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return TryParseNonNegativeDecimal(element.GetString(), out value);
        }

        return false;
    }

    private static bool TryParseNonNegativeDecimal(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var decVal))
        {
            if (decVal >= 0m)
            {
                value = decVal;
                return true;
            }

            return false;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal)
            && double.IsFinite(dblVal)
            && dblVal >= 0d
            && dblVal <= MaxSafeDecimalDouble)
        {
            value = (decimal)dblVal;
            return true;
        }

        return false;
    }
}
