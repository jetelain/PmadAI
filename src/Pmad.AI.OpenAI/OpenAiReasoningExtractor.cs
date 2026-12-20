using System.ClientModel.Primitives;
using System.Text.Json;
using OpenAI.Chat;

namespace Pmad.AI.OpenAI;

/// <summary>
/// Extracts non-standard OpenAI-compatible reasoning fields (<c>delta.reasoning</c>,
/// <c>delta.reasoning_content</c>, <c>message.reasoning</c>, <c>message.reasoning_content</c>)
/// from <see cref="ChatCompletion"/> and <see cref="StreamingChatCompletionUpdate"/> <c>JsonPatch</c> payloads.
/// </summary>
public static class OpenAiReasoningExtractor
{
    private static ReadOnlySpan<byte> JsonPathDeltaReasoning => "$.choices[0].delta.reasoning"u8;
    private static ReadOnlySpan<byte> JsonPathDeltaReasoningContent => "$.choices[0].delta.reasoning_content"u8;
    private static ReadOnlySpan<byte> JsonPathMessageReasoning => "$.choices[0].message.reasoning"u8;
    private static ReadOnlySpan<byte> JsonPathMessageReasoningContent => "$.choices[0].message.reasoning_content"u8;

    /// <summary>
    /// Extracts reasoning text from a <see cref="StreamingChatCompletionUpdate"/>'s <c>Patch</c>,
    /// returning <see langword="null"/> when absent or non-string.
    /// </summary>
    public static string? TryExtractFromStreamUpdate(object? rawRepresentation)
    {
        if (rawRepresentation is not StreamingChatCompletionUpdate streamUpdate)
        {
            return null;
        }

#pragma warning disable SCME0001
        ref var patch = ref streamUpdate.Patch;
        return TryReadStringFromPatch(ref patch, JsonPathDeltaReasoning)
            ?? TryReadStringFromPatch(ref patch, JsonPathDeltaReasoningContent);
#pragma warning restore SCME0001
    }

    /// <summary>
    /// Extracts reasoning text from a <see cref="ChatCompletion"/>'s <c>Patch</c>,
    /// returning <see langword="null"/> when absent or non-string.
    /// </summary>
    public static string? TryExtractFromCompletion(object? rawRepresentation)
    {
        if (rawRepresentation is not ChatCompletion completion)
        {
            return null;
        }

#pragma warning disable SCME0001
        ref var patch = ref completion.Patch;
        return TryReadStringFromPatch(ref patch, JsonPathMessageReasoning)
            ?? TryReadStringFromPatch(ref patch, JsonPathMessageReasoningContent);
#pragma warning restore SCME0001
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="rawRepresentation"/> is a
    /// <see cref="StreamingChatCompletionUpdate"/> carrying non-text payloads (tool-call deltas,
    /// usage, finish reason, refusal, or output audio) that should not be dropped when an update
    /// contains only empty text content.
    /// </summary>
    public static bool HasNonTextPayload(object? rawRepresentation)
    {
        if (rawRepresentation is not StreamingChatCompletionUpdate scUpdate)
        {
            return false;
        }

#pragma warning disable OPENAI001
        return scUpdate.ToolCallUpdates is { Count: > 0 }
            || scUpdate.Usage != null
            || scUpdate.FinishReason != null
            || !string.IsNullOrEmpty(scUpdate.RefusalUpdate)
            || scUpdate.OutputAudioUpdate != null;
#pragma warning restore OPENAI001
    }

#pragma warning disable SCME0001
    private static string? TryReadStringFromPatch(ref JsonPatch patch, ReadOnlySpan<byte> jsonPath)
    {
        if (patch.TryGetJson(jsonPath, out var jsonBytes) && !jsonBytes.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBytes);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                {
                    var str = doc.RootElement.GetString();
                    return string.IsNullOrEmpty(str) ? null : str;
                }

                return null;
            }
            catch (JsonException)
            {
                // Ignore malformed non-string reasoning metadata in provider patch.
                return null;
            }
        }

        try
        {
            if (patch.TryGetValue(jsonPath, out string? value) && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or JsonException)
        {
            // Ignore non-string reasoning metadata in provider patch.
        }

        return null;
    }
#pragma warning restore SCME0001
}
