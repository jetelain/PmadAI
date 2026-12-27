using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Compaction;

/// <summary>
/// Serializes chat messages into structured plain text transcripts for summarization,
/// preventing the model from treating history as an ongoing conversation to continue.
/// Clamps individual tool results and arguments to bounded character limits and omits raw thinking traces.
/// </summary>
public static class ConversationSerializer
{
    /// <summary>Default leading marker identifying a compacted checkpoint summary message.</summary>
    public const string DefaultCheckpointHeader = "[CONTEXT COMPACTION CHECKPOINT]";

    /// <summary>Default maximum character length retained per tool result or tool argument value.</summary>
    public const int DefaultToolResultMaxChars = 2000;

    /// <summary>Default maximum token budget allocated to the serialized conversation transcript.</summary>
    public const int DefaultMaxConversationTokens = 92_000;

    /// <summary>Trailing marker suffix emitted by <see cref="TruncateForSummary"/> when text is shortened.</summary>
    public const string TruncationMarkerSuffix = " more characters truncated]";

    private const int MediumToolResultMaxChars = 1000;
    private const int SmallToolResultMaxChars = 500;
    private const int MinimumToolResultMaxChars = 250;
    private const int UserMessageCapMultiplier = 4;
    private const int MinUserMessageMaxChars = 4000;
    private const int AssistantAndSystemCapMultiplier = 2;
    private const int MinAssistantAndSystemMaxChars = 2000;
    private const int ElisionMarkerFramingTokens = 8;
    private const int PartFramingTokens = ModelCalibratedTokenEstimator.PerMessageFramingTokens;
    private const int MinAvailableElisionTokens = 64;
    private const int MinSectionBudgetTokens = 32;
    private const int HeadBudgetDivisor = 4;
    private const int CharsPerTokenEstimate = 2;
    private const int MinTruncatedPartChars = 200;
    private const int MinFinalShrinkChars = 100;
    private const double FinalShrinkFactor = 0.8;
    private const string ElisionMarker = "[... older middle conversation turns elided to stay within summarizer context ceiling ...]";

    private static readonly int[] ProgressiveToolCharCaps =
    [
        DefaultToolResultMaxChars,
        MediumToolResultMaxChars,
        SmallToolResultMaxChars,
        MinimumToolResultMaxChars
    ];

    /// <summary>
    /// Serializes a collection of <see cref="ChatMessage"/> instances into a formatted transcript bounded within the target token budget.
    /// </summary>
    public static string SerializeConversation(
        IEnumerable<ChatMessage> messages,
        int maxToolResultChars = DefaultToolResultMaxChars,
        int maxTokens = DefaultMaxConversationTokens,
        string? modelId = null,
        string checkpointHeader = DefaultCheckpointHeader)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var estimator = ModelCalibratedTokenEstimator.Resolve(modelId);
        var effectiveHeader = string.IsNullOrWhiteSpace(checkpointHeader) ? DefaultCheckpointHeader : checkpointHeader;

        int effectiveInitialCap = maxToolResultChars > 0 ? maxToolResultChars : DefaultToolResultMaxChars;
        var candidateCaps = ProgressiveToolCharCaps
            .Where(c => c < effectiveInitialCap)
            .Prepend(effectiveInitialCap)
            .Distinct()
            .ToArray();

        string transcript = string.Empty;
        List<string> lastParts = [];
        foreach (var cap in candidateCaps)
        {
            lastParts = SerializeParts(messageList, cap, effectiveHeader);
            transcript = string.Join("\n\n", lastParts);
            if (maxTokens <= 0 || ModelCalibratedTokenEstimator.EstimateTextTokens(transcript, estimator) <= maxTokens)
            {
                return transcript;
            }
        }

        // Still over maxTokens at minimum tool char cap: elide oldest middle parts while preserving
        // initial user goal/checkpoint entries and newest conversational turns.
        return ElideMiddlePartsToFitTokenBudget(lastParts, maxTokens, estimator);
    }

    private static List<string> SerializeParts(
        IReadOnlyList<ChatMessage> messages,
        int maxToolResultChars,
        string checkpointHeader)
    {
        var parts = new List<string>();
        int maxUserChars = Math.Max(maxToolResultChars * UserMessageCapMultiplier, MinUserMessageMaxChars);
        int maxAssistantOrSystemChars = Math.Max(maxToolResultChars * AssistantAndSystemCapMultiplier, MinAssistantAndSystemMaxChars);

        foreach (var msg in messages)
        {
            if (msg is null)
            {
                continue;
            }

            if (msg.Role == ChatRole.User)
            {
                var text = ExtractTextContent(msg);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (text.StartsWith(checkpointHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add($"[Summary Checkpoint]: {TruncateForSummary(text, maxUserChars)}");
                    }
                    else
                    {
                        parts.Add($"[User]: {TruncateForSummary(text, maxUserChars)}");
                    }
                }
            }
            else if (msg.Role == ChatRole.Assistant)
            {
                var text = ExtractTextContent(msg);
                var toolCalls = new List<string>();

                foreach (var content in msg.Contents)
                {
                    if (content is FunctionCallContent fcc)
                    {
                        var argsStr = FormatArguments(fcc.Arguments, maxToolResultChars);
                        toolCalls.Add($"{fcc.Name}({argsStr})");
                    }
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (text.StartsWith(checkpointHeader, StringComparison.OrdinalIgnoreCase))
                    {
                        parts.Add($"[Summary Checkpoint]: {TruncateForSummary(text, maxUserChars)}");
                    }
                    else
                    {
                        parts.Add($"[Assistant]: {TruncateForSummary(text, maxAssistantOrSystemChars)}");
                    }
                }

                if (toolCalls.Count > 0)
                {
                    parts.Add($"[Assistant tool calls]: {string.Join("; ", toolCalls)}");
                }
            }
            else if (msg.Role == ChatRole.Tool)
            {
                var resultText = ExtractToolResultText(msg);
                if (!string.IsNullOrWhiteSpace(resultText))
                {
                    parts.Add($"[Tool result]: {TruncateForSummary(resultText, maxToolResultChars)}");
                }
            }
            else if (msg.Role == ChatRole.System)
            {
                var text = ExtractTextContent(msg);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add($"[System]: {TruncateForSummary(text, maxAssistantOrSystemChars)}");
                }
            }
        }

        return parts;
    }

    /// <summary>
    /// Elides middle transcript paragraphs so the serialized transcript fits within <paramref name="maxTokens"/>,
    /// preserving leading anchor/goal paragraphs and the most recent tail paragraphs.
    /// </summary>
    public static string ElideMiddlePartsToFitTokenBudget(
        IReadOnlyList<string> parts,
        int maxTokens,
        HeuristicTokenEstimator estimator)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(estimator);

        if (parts.Count == 0 || maxTokens <= 0)
        {
            return string.Join("\n\n", parts);
        }

        var full = string.Join("\n\n", parts);
        if (ModelCalibratedTokenEstimator.EstimateTextTokens(full, estimator) <= maxTokens)
        {
            return full;
        }

        int markerTokens = ModelCalibratedTokenEstimator.EstimateTextTokens(ElisionMarker, estimator) + ElisionMarkerFramingTokens;
        int availableTokens = Math.Max(MinAvailableElisionTokens, maxTokens - markerTokens);

        int headBudget = Math.Max(MinSectionBudgetTokens, availableTokens / HeadBudgetDivisor);
        var headParts = new List<string>();
        int usedTokens = 0;
        int headEnd = 0;

        for (int i = 0; i < parts.Count; i++)
        {
            int partTokens = ModelCalibratedTokenEstimator.EstimateTextTokens(parts[i], estimator) + PartFramingTokens;
            if (i == 0 && partTokens > headBudget)
            {
                int maxHeadChars = Math.Max(MinTruncatedPartChars, headBudget * CharsPerTokenEstimate);
                var truncatedFirst = TruncateForSummary(parts[i], maxHeadChars);
                headParts.Add(truncatedFirst);
                usedTokens += ModelCalibratedTokenEstimator.EstimateTextTokens(truncatedFirst, estimator) + PartFramingTokens;
                headEnd = 1;
                break;
            }

            if (usedTokens + partTokens > headBudget)
            {
                break;
            }

            headParts.Add(parts[i]);
            usedTokens += partTokens;
            headEnd = i + 1;
        }

        var tailParts = new List<string>();
        for (int i = parts.Count - 1; i >= headEnd; i--)
        {
            int partTokens = ModelCalibratedTokenEstimator.EstimateTextTokens(parts[i], estimator) + PartFramingTokens;
            if (usedTokens + partTokens > availableTokens)
            {
                if (tailParts.Count == 0)
                {
                    int remainingBudget = Math.Max(MinSectionBudgetTokens, availableTokens - usedTokens);
                    int maxTailChars = Math.Max(MinTruncatedPartChars, remainingBudget * CharsPerTokenEstimate);
                    var truncatedLast = TruncateForSummary(parts[i], maxTailChars);
                    if (usedTokens + ModelCalibratedTokenEstimator.EstimateTextTokens(truncatedLast, estimator) <= availableTokens)
                    {
                        tailParts.Add(truncatedLast);
                    }
                }
                break;
            }

            tailParts.Add(parts[i]);
            usedTokens += partTokens;
        }

        tailParts.Reverse();

        var combined = new List<string>(headParts.Count + 1 + tailParts.Count);
        combined.AddRange(headParts);
        combined.Add(ElisionMarker);
        combined.AddRange(tailParts);

        var result = string.Join("\n\n", combined);
        var originalResult = result;
        int currentMaxChars = originalResult.Length;
        while (ModelCalibratedTokenEstimator.EstimateTextTokens(result, estimator) > maxTokens && currentMaxChars > MinFinalShrinkChars)
        {
            currentMaxChars = Math.Max(MinFinalShrinkChars, (int)(currentMaxChars * FinalShrinkFactor));
            result = originalResult[..Math.Min(currentMaxChars, originalResult.Length)];
            if (currentMaxChars <= MinFinalShrinkChars)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Truncates text to a maximum length, appending a human-readable truncation marker.
    /// </summary>
    public static string TruncateForSummary(string text, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxChars);
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }

        int truncatedChars = text.Length - maxChars;
        return $"{text[..maxChars]}\n\n[... {truncatedChars}{TruncationMarkerSuffix}";
    }

    private static string ExtractTextContent(ChatMessage msg)
    {
        var sb = new StringBuilder();
        foreach (var content in msg.Contents)
        {
            // Omit TextReasoningContent per Pi compaction specification
            if (content is TextContent tc && content is not TextReasoningContent)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(tc.Text);
            }
            else if (content is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
            {
                if (sb.Length > 0) sb.Append('\n');
                var sourcePath = MultimodalToolInjectionChatClient.ResolveDataContentSourcePath(dc);
                var width = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionDefaults.PropWidthPx);
                var height = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionDefaults.PropHeightPx);
                sb.Append(VisionDefaults.FormatCompactionImagePlaceholder(sourcePath, width, height, dc.MediaType));
            }
        }

        return sb.ToString().Trim();
    }

    private static string ExtractToolResultText(ChatMessage msg)
    {
        var sb = new StringBuilder();
        foreach (var content in msg.Contents)
        {
            if (content is FunctionResultContent frc)
            {
                var str = frc.Result is null ? null : ModelCalibratedTokenEstimator.FormatContentPayload(frc.Result);
                if (!string.IsNullOrEmpty(str))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(str);
                }
            }
            else if (content is TextContent tc && content is not TextReasoningContent)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(tc.Text);
            }
            else if (content is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
            {
                if (sb.Length > 0) sb.Append('\n');
                var sourcePath = MultimodalToolInjectionChatClient.ResolveDataContentSourcePath(dc);
                var width = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionDefaults.PropWidthPx);
                var height = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionDefaults.PropHeightPx);
                sb.Append(VisionDefaults.FormatCompactionImagePlaceholder(sourcePath, width, height, dc.MediaType));
            }
        }

        return sb.ToString().Trim();
    }

    private static string FormatArguments(IDictionary<string, object?>? arguments, int maxValueChars)
    {
        if (arguments == null || arguments.Count == 0) return string.Empty;
        var parts = new List<string>();
        foreach (var kvp in arguments)
        {
            // Tool arguments (e.g. full file contents for write tools) can be arbitrarily large: clamp them like tool results.
            string serialized;
            if (kvp.Value is string s)
            {
                serialized = $"\"{TruncateForSummary(s, maxValueChars)}\"";
            }
            else if (kvp.Value is JsonElement je && je.ValueKind == JsonValueKind.String)
            {
                serialized = $"\"{TruncateForSummary(je.GetString() ?? string.Empty, maxValueChars)}\"";
            }
            else
            {
                serialized = TruncateForSummary(ModelCalibratedTokenEstimator.FormatContentPayload(kvp.Value), maxValueChars);
            }

            parts.Add($"{kvp.Key}={serialized}");
        }
        return string.Join(", ", parts);
    }
}
