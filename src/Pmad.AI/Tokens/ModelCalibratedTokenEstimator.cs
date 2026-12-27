using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Pmad.AI.Vision;

namespace Pmad.AI.Tokens;

/// <summary>
/// Model-calibrated token estimator backed by <see cref="HeuristicTokenEstimator"/>.
/// Extracts text, reasoning traces (<see cref="TextReasoningContent"/>), tool calls (<see cref="FunctionCallContent"/>),
/// tool results (<see cref="FunctionResultContent"/>), and image attachments with per-message chat template framing allowance.
/// </summary>
public static class ModelCalibratedTokenEstimator
{
    /// <summary>Per-message framing overhead for role and boundary tokens in chat templates.</summary>
    public const int PerMessageFramingTokens = 4;

    /// <summary>Marker appended by emergency tool output clamping during compaction.</summary>
    public const string ClampedOutputMarker = "... [Output clamped to ";

    private const int MaxFormatDepth = 4;
    private const int MaxFormatCollectionItems = 32;
    private const int MaxEstimateCollectionItems = 10_000;

    /// <summary>
    /// Resolves the model-calibrated <see cref="HeuristicTokenEstimator"/> for <paramref name="modelId"/>:
    /// <list type="bullet">
    /// <item><description><see cref="HeuristicTokenEstimator.Qwen"/> when <paramref name="modelId"/> contains <c>"qwen"</c> (case-insensitive).</description></item>
    /// <item><description><see cref="HeuristicTokenEstimator.Gemma"/> when <paramref name="modelId"/> contains <c>"gemma"</c> (case-insensitive).</description></item>
    /// <item><description><see cref="HeuristicTokenEstimator.Default"/> for all other models.</description></item>
    /// </list>
    /// </summary>
    public static HeuristicTokenEstimator Resolve(string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            if (modelId.Contains("qwen", StringComparison.OrdinalIgnoreCase))
            {
                return HeuristicTokenEstimator.Qwen;
            }

            if (modelId.Contains("gemma", StringComparison.OrdinalIgnoreCase))
            {
                return HeuristicTokenEstimator.Gemma;
            }
        }

        return HeuristicTokenEstimator.Default;
    }

    /// <summary>
    /// Estimates tokens for a text string using the model-calibrated estimator.
    /// </summary>
    public static int EstimateTextTokens(string? text, string? modelId = null) =>
        EstimateTextTokens(text, Resolve(modelId));

    /// <summary>
    /// Estimates tokens for a text string using the provided <see cref="HeuristicTokenEstimator"/>.
    /// </summary>
    public static int EstimateTextTokens(string? text, HeuristicTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var estimated = estimator.Estimate(text.AsSpan());
        return estimated > 0 ? estimated : 1;
    }

    /// <summary>
    /// Estimates the token count of a <see cref="FunctionCallContent"/> item (function name and argument keys/values).
    /// </summary>
    public static int EstimateFunctionCallTokens(FunctionCallContent? fcc, string? modelId = null) =>
        EstimateFunctionCallTokens(fcc, Resolve(modelId));

    /// <summary>
    /// Estimates the token count of a <see cref="FunctionCallContent"/> item (function name and argument keys/values) using the provided <see cref="HeuristicTokenEstimator"/>.
    /// </summary>
    public static int EstimateFunctionCallTokens(FunctionCallContent? fcc, HeuristicTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        if (fcc == null)
        {
            return 0;
        }

        int totalTokens = 0;
        if (!string.IsNullOrEmpty(fcc.Name))
        {
            totalTokens += EstimateTextTokens(fcc.Name, estimator);
        }

        if (fcc.Arguments != null && fcc.Arguments.Count > 0)
        {
            foreach (var (k, v) in fcc.Arguments)
            {
                totalTokens += EstimateTextTokens(k, estimator);
                if (v != null)
                {
                    totalTokens += EstimateContentPayloadTokens(v, estimator);
                }
            }
        }

        return totalTokens;
    }

    /// <summary>
    /// Estimates the token count of a single <see cref="ChatMessage"/> including framing, text, reasoning, tool calls, tool results, and images.
    /// </summary>
    public static int EstimateMessageTokens(ChatMessage? message, string? modelId = null) =>
        EstimateMessageTokens(message, Resolve(modelId));

    /// <summary>
    /// Estimates the token count of a single <see cref="ChatMessage"/> using the provided <see cref="HeuristicTokenEstimator"/>.
    /// </summary>
    public static int EstimateMessageTokens(ChatMessage? message, HeuristicTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        if (message == null)
        {
            return 0;
        }

        int totalTokens = PerMessageFramingTokens;

        if (message.Contents != null && message.Contents.Count > 0)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                        totalTokens += EstimateTextTokens(tc.Text, estimator);
                        break;
                    case TextReasoningContent trc when !string.IsNullOrEmpty(trc.Text):
                        totalTokens += EstimateTextTokens(trc.Text, estimator);
                        break;
                    case FunctionCallContent fcc:
                        totalTokens += EstimateFunctionCallTokens(fcc, estimator);
                        break;
                    case FunctionResultContent frc:
                        if (!string.IsNullOrEmpty(frc.CallId))
                        {
                            totalTokens += EstimateTextTokens(frc.CallId, estimator);
                        }
                        if (frc.Result != null)
                        {
                            totalTokens += EstimateContentPayloadTokens(frc.Result, estimator);
                        }
                        break;
                    case DataContent dc when dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType):
                        totalTokens += EstimateImageTokens(dc);
                        break;
                }
            }
        }
        else if (!string.IsNullOrEmpty(message.Text))
        {
            totalTokens += EstimateTextTokens(message.Text, estimator);
        }

        return Math.Max(1, totalTokens);
    }

    /// <summary>
    /// Estimates the total token count across a sequence of <see cref="ChatMessage"/> instances.
    /// </summary>
    public static int EstimateMessagesTokens(IEnumerable<ChatMessage>? messages, string? modelId = null) =>
        EstimateMessagesTokens(messages, Resolve(modelId));

    /// <summary>
    /// Estimates the total token count across a sequence of <see cref="ChatMessage"/> instances using the provided <see cref="HeuristicTokenEstimator"/>.
    /// </summary>
    public static int EstimateMessagesTokens(IEnumerable<ChatMessage>? messages, HeuristicTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        if (messages == null)
        {
            return 0;
        }

        int totalTokens = 0;
        bool hasAnyMessage = false;

        foreach (var message in messages)
        {
            if (message == null) continue;
            hasAnyMessage = true;
            totalTokens += EstimateMessageTokens(message, estimator);
        }

        return hasAnyMessage ? Math.Max(1, totalTokens) : 0;
    }

    /// <summary>
    /// Estimates vision tokens for an image <see cref="DataContent"/> using tile-based accounting
    /// (512px tiles -&gt; 85 base + 170 * tiles), falling back to <see cref="VisionDefaults.DefaultFallbackImageTokens"/>.
    /// </summary>
    public static int EstimateImageTokens(DataContent? content) =>
        content == null ? 0 : VisionTokenEstimator.EstimateTokens(content);

    /// <summary>
    /// Estimates tokens for arbitrary tool call argument or result payloads without truncating large collections
    /// to <see cref="MaxFormatCollectionItems"/> and without reflection-based JSON serialization.
    /// </summary>
    private static int EstimateContentPayloadTokens(object? value, HeuristicTokenEstimator estimator, int depth = 0)
    {
        if (value is null or string or JsonElement or JsonNode or bool or IFormattable or byte[] or ReadOnlyMemory<byte> or Memory<byte>
            || depth >= MaxFormatDepth)
        {
            return EstimateTextTokens(FormatContentPayload(value, depth), estimator);
        }

        if (value is IDictionary<string, object?> dict)
        {
            int total = 0;
            int count = 0;
            foreach (var (k, v) in dict)
            {
                if (count >= MaxEstimateCollectionItems)
                {
                    break;
                }
                count++;
                total += EstimateTextTokens(k, estimator);
                total += EstimateContentPayloadTokens(v, estimator, depth + 1);
            }
            return total;
        }

        if (value is IDictionary nonGenericDict)
        {
            int total = 0;
            int count = 0;
            foreach (DictionaryEntry entry in nonGenericDict)
            {
                if (count >= MaxEstimateCollectionItems)
                {
                    break;
                }
                count++;
                total += EstimateTextTokens(entry.Key?.ToString(), estimator);
                total += EstimateContentPayloadTokens(entry.Value, estimator, depth + 1);
            }
            return total;
        }

        if (value is IEnumerable enumerable)
        {
            int total = 0;
            int count = 0;
            foreach (var item in enumerable)
            {
                if (count >= MaxEstimateCollectionItems)
                {
                    break;
                }
                count++;
                total += EstimateContentPayloadTokens(item, estimator, depth + 1);
            }
            return total;
        }

        return EstimateTextTokens(value.ToString(), estimator);
    }

    /// <summary>
    /// Formats arbitrary tool call argument or result payloads into text without reflection-based JSON serialization
    /// so <c>Pmad.AI</c> remains NativeAOT- and trimming-safe.
    /// </summary>
    internal static string FormatContentPayload(object? value) =>
        FormatContentPayload(value, depth: 0);

    private static string FormatContentPayload(object? value, int depth)
    {
        if (value is null)
        {
            return "null";
        }

        if (value is string s)
        {
            return s;
        }

        if (value is JsonElement je)
        {
            return je.ValueKind == JsonValueKind.String ? (je.GetString() ?? string.Empty) : je.GetRawText();
        }

        if (value is JsonNode node)
        {
            return node.ToJsonString();
        }

        if (value is bool b)
        {
            return b ? "true" : "false";
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        if (value is byte[] bytes)
        {
            return $"[bytes:{bytes.Length.ToString(CultureInfo.InvariantCulture)}]";
        }

        if (value is ReadOnlyMemory<byte> memoryBytes)
        {
            return $"[bytes:{memoryBytes.Length.ToString(CultureInfo.InvariantCulture)}]";
        }

        if (value is Memory<byte> mutableMemoryBytes)
        {
            return $"[bytes:{mutableMemoryBytes.Length.ToString(CultureInfo.InvariantCulture)}]";
        }

        if (depth >= MaxFormatDepth)
        {
            return value.ToString() ?? string.Empty;
        }

        if (value is IDictionary<string, object?> dict)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            int count = 0;
            foreach (var (k, v) in dict)
            {
                if (count > 0) sb.Append(", ");
                if (count >= MaxFormatCollectionItems)
                {
                    sb.Append("...");
                    break;
                }
                count++;
                sb.Append('"').Append(k).Append("\": ");
                AppendNestedValue(sb, v, depth + 1);
            }
            sb.Append('}');
            return sb.ToString();
        }

        if (value is IDictionary nonGenericDict)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            int count = 0;
            foreach (DictionaryEntry entry in nonGenericDict)
            {
                if (count > 0) sb.Append(", ");
                if (count >= MaxFormatCollectionItems)
                {
                    sb.Append("...");
                    break;
                }
                count++;
                sb.Append('"').Append(entry.Key).Append("\": ");
                AppendNestedValue(sb, entry.Value, depth + 1);
            }
            sb.Append('}');
            return sb.ToString();
        }

        if (value is IEnumerable enumerable)
        {
            var sb = new StringBuilder();
            sb.Append('[');
            int count = 0;
            foreach (var item in enumerable)
            {
                if (count > 0) sb.Append(", ");
                if (count >= MaxFormatCollectionItems)
                {
                    sb.Append("...");
                    break;
                }
                count++;
                AppendNestedValue(sb, item, depth + 1);
            }
            sb.Append(']');
            return sb.ToString();
        }

        return value.ToString() ?? string.Empty;
    }

    private static void AppendNestedValue(StringBuilder sb, object? value, int depth)
    {
        if (value is string s)
        {
            sb.Append('"').Append(s).Append('"');
        }
        else
        {
            sb.Append(FormatContentPayload(value, depth));
        }
    }
}
