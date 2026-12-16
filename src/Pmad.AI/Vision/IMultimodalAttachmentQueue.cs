using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <summary>
/// Staged normalized visual payload captured during a tool call
/// and injected into the active conversation immediately after the enclosing <see cref="ChatRole.Tool"/> run.
/// </summary>
public sealed record StagedVisualContent(
    string? CallId,
    string SourcePath,
    string MediaType,
    int WidthPx,
    int HeightPx,
    string Sha256,
    int EstimatedTokens,
    ReadOnlyMemory<byte> Data,
    string? FocusNote = null)
{
    public DataContent ToDataContent()
    {
        var props = new AdditionalPropertiesDictionary
        {
            [VisionDefaults.PropSourcePath] = SourcePath,
            [VisionDefaults.PropSha256] = Sha256,
            [VisionDefaults.PropWidthPx] = WidthPx,
            [VisionDefaults.PropHeightPx] = HeightPx
        };

        if (!string.IsNullOrWhiteSpace(CallId))
        {
            props[VisionDefaults.PropCallId] = CallId;
        }

        return new DataContent(Data, MediaType)
        {
            Name = Path.GetFileName(SourcePath),
            AdditionalProperties = props
        };
    }
}

/// <summary>
/// Session-scoped queue retaining normalized visual binaries produced by tool calls,
/// enabling deterministic replay across inner tool-loop iterations (preserving KV-cache prefix stability)
/// and clean pruning after context compaction.
/// </summary>
public interface IMultimodalAttachmentQueue
{
    void Stage(StagedVisualContent visual);

    IReadOnlyList<StagedVisualContent> ResolveForToolRun(
        IReadOnlyList<(string? CallId, string? ResultText)> toolResults);

    int EstimateUnmaterializedVisualTokens(
        IReadOnlyList<ChatMessage> includedMessages,
        int startMessageIndex = 0);

    /// <summary>
    /// Retains keyed entries matching <paramref name="retainedCallIds"/> and clears unkeyed entries.
    /// </summary>
    void PruneToRetainedCallIds(IReadOnlySet<string> retainedCallIds);

    void Clear();
}
