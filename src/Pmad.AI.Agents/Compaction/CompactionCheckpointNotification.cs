using Microsoft.Extensions.AI;

namespace Pmad.AI.Agents.Compaction;

/// <summary>
/// Telemetry and checkpoint snapshot raised after <see cref="PiStyleCompactionStrategy"/> completes a compaction pass.
/// </summary>
public sealed record CompactionCheckpointNotification(
    ChatMessage SummaryMessage,
    IReadOnlyList<ChatMessage> IncludedMessages,
    string? FirstKeptCallId,
    int KeptRecentMessageCount,
    int KeptRecentGroupCount,
    int SummarizedGroupCount,
    int SummarizedMessageCount,
    int PreCompactionTokens,
    int PostCompactionTokens,
    double DurationMs);
