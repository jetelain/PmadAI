using Microsoft.Extensions.AI;
using Pmad.AI.Compaction;
using Pmad.AI.Vision;

namespace Pmad.AI.Agents.Compaction;

/// <summary>
/// Configuration options governing Pi-style context compaction in <see cref="PiStyleCompactionStrategy"/>.
/// Budget allocations ensure the model always has adequate generation and reasoning headroom
/// while keeping compaction behavior customizable for both autonomous workers and interactive copilots.
/// </summary>
public sealed class PiStyleCompactionOptions
{
    /// <summary>Conservative baseline context window size in tokens (32k).</summary>
    public const int DefaultContextWindowTokens = 32_768;

    /// <summary>Default token headroom reserved for model reasoning and generation.</summary>
    public const int DefaultReserveTokens = 8_192;

    /// <summary>Default recent context budget preserved verbatim without summarization (32k tokens).</summary>
    public const int DefaultKeepRecentTokens = 32_768;

    /// <summary>Maximum characters retained per tool result during summarization serialization.</summary>
    public const int DefaultToolResultMaxChars = ConversationSerializer.DefaultToolResultMaxChars;

    /// <summary>Context windows at or below this size use proportional reserve/keep-recent budgets in <see cref="CreateForContextWindow"/>.</summary>
    public const int SmallContextWindowTokens = 32_768;

    /// <summary>Standard 128k context window ceiling below which proportional recent-token budgets apply in <see cref="CreateForContextWindow"/>.</summary>
    public const int StandardLargeContextWindowTokens = 131_072;

    /// <summary>Minimum reserve/keep-recent budget used for small context windows in <see cref="CreateForContextWindow"/>.</summary>
    public const int MinSmallWindowBudgetTokens = 2_048;

    /// <summary>Default combined safety margin accounting for summary budget and headroom margin.</summary>
    public const int DefaultSafetyMarginTokens = 4_000;

    /// <summary>Default minimum turns that must elapse between successive compaction checkpoints.</summary>
    public const int DefaultDebounceTurnCooldown = 3;

    /// <summary>Default minimum newly accumulated tokens required before re-triggering compaction.</summary>
    public const int DefaultDebounceTokenDelta = 2_500;

    /// <summary>Context window utilization ratio triggering emergency compaction regardless of cooldown.</summary>
    public const double EmergencyCompactionThresholdRatio = 0.95;

    /// <summary>Maximum character length for individual tool results before emergency clamping triggers.</summary>
    public const int DefaultEmergencyToolResultMaxChars = 8_000;

    /// <summary>Default hard ceiling on post-compaction active context size (96k tokens).</summary>
    public const int DefaultMaxCompactedContextTokens = 98_304;

    /// <summary>Default cold-cache resumption compaction threshold (128k tokens).</summary>
    public const int DefaultColdResumeThresholdTokens = 131_072;

    /// <summary>Default exclusion reason recorded on compacted <see cref="Microsoft.Agents.AI.Compaction.CompactionMessageGroup"/> entries.</summary>
    public const string DefaultExcludeReason = "PiStyleCompaction";

    /// <summary>Token budget reserved for the summarizer system prompt, previous summary, and XML template overhead.</summary>
    public const int SummarizerPromptOverheadReserveTokens = 4_000;

    /// <summary>Default hard ceiling on total summarizer LLM prompt tokens (96,000 tokens; leaves <see cref="SummarizerPromptOverheadReserveTokens"/> above <see cref="ConversationSerializer.DefaultMaxConversationTokens"/>).</summary>
    public const int DefaultMaxSummarizerInputTokens = ConversationSerializer.DefaultMaxConversationTokens + SummarizerPromptOverheadReserveTokens;

    /// <summary>Whether automatic context compaction is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Total context window size in tokens.</summary>
    public int ContextWindowTokens { get; set; } = DefaultContextWindowTokens;

    /// <summary>
    /// Token headroom reserved for model generation and reasoning.
    /// Compaction triggers when: <c>projectedTokens &gt; ContextWindowTokens - ReserveTokens</c>.
    /// </summary>
    public int ReserveTokens { get; set; } = DefaultReserveTokens;

    /// <summary>Budget of recent tokens to keep untouched in full conversational fidelity.</summary>
    public int KeepRecentTokens { get; set; } = DefaultKeepRecentTokens;

    /// <summary>Combined safety margin accounting for checkpoint summary budget and generation headroom.</summary>
    public int SafetyMarginTokens { get; set; } = DefaultSafetyMarginTokens;

    /// <summary>Minimum assistant turns that must elapse before allowing another compaction pass.</summary>
    public int DebounceTurnCooldown { get; set; } = DefaultDebounceTurnCooldown;

    /// <summary>Minimum newly accumulated tokens required since last compaction before re-compaction is permitted.</summary>
    public int DebounceTokenDelta { get; set; } = DefaultDebounceTokenDelta;

    /// <summary>Emergency threshold ratio of <see cref="ContextWindowTokens"/> that bypasses debounce cooldown.</summary>
    public double EmergencyThresholdRatio { get; set; } = EmergencyCompactionThresholdRatio;

    /// <summary>
    /// Maximum characters allowed per tool result before emergency clamping prior to summarization.
    /// Values &lt;= 0 disable pre-compaction emergency tool result clamping.
    /// </summary>
    public int EmergencyToolResultMaxChars { get; set; } = DefaultEmergencyToolResultMaxChars;

    /// <summary>Maximum character length per tool result serialized for summarization.</summary>
    public int ToolResultMaxChars { get; set; } = DefaultToolResultMaxChars;

    /// <summary>Hard ceiling on post-compaction active context size (defaults to 98,304 / 96k tokens).</summary>
    public int MaxCompactedContextTokens { get; set; } = DefaultMaxCompactedContextTokens;

    /// <summary>
    /// Threshold on restored session tokens at or above which armed cold-cache resumption triggers compaction
    /// before the next LLM call (defaults to 131,072 / 128k tokens).
    /// </summary>
    public int ColdResumeThresholdTokens { get; set; } = DefaultColdResumeThresholdTokens;

    /// <summary>Whether on-demand emergency compaction passes via <see cref="PiStyleCompactionStrategy.CompactEmergencyAsync"/> are allowed.</summary>
    public bool EnableEmergencyCompaction { get; set; } = true;

    /// <summary>Hard ceiling on total summarizer LLM prompt tokens (system + conversation + previous summary + template).</summary>
    public int MaxSummarizerInputTokens { get; set; } = DefaultMaxSummarizerInputTokens;

    /// <summary>Optional model ID passed in summarizer <see cref="ChatOptions.ModelId"/>.</summary>
    public string? SummarizerModelId { get; set; }

    /// <summary>
    /// Optional model ID used exclusively to calibrate <see cref="Pmad.AI.Tokens.ModelCalibratedTokenEstimator.Resolve"/>.
    /// When <c>null</c>, falls back to <see cref="SummarizerModelId"/>.
    /// </summary>
    public string? TokenEstimatorModelId { get; set; }

    /// <summary>
    /// When <c>true</c> (default), leading <see cref="ChatRole.System"/> messages and the initial non-summary
    /// <see cref="ChatRole.User"/> prompt are anchored and never evicted.
    /// Set to <c>false</c> for interactive multi-topic chats where only leading system messages stay anchored.
    /// </summary>
    public bool PreserveInitialUserAnchor { get; set; } = true;

    /// <summary>Role assigned to the inserted checkpoint summary message (defaults to <see cref="ChatRole.User"/>).</summary>
    public ChatRole SummaryMessageRole { get; set; } = ChatRole.User;

    /// <summary>Leading marker identifying a compacted checkpoint summary message.</summary>
    public string CheckpointHeader { get; set; } = ConversationSerializer.DefaultCheckpointHeader;

    /// <summary>
    /// Optional preamble prepended to every generated summary body. When <c>null</c>, defaults to
    /// <c>$"{CheckpointHeader}\nThe conversation history prior to this point was compacted into the following summary:\n\n"</c>.
    /// </summary>
    public string? CheckpointPreamble { get; set; }

    /// <summary>Exclusion reason recorded on compacted <see cref="Microsoft.Agents.AI.Compaction.CompactionMessageGroup"/> entries.</summary>
    public string ExcludeReason { get; set; } = DefaultExcludeReason;

    /// <summary>System prompt sent to the summarizer LLM.</summary>
    public string SummarizationSystemPrompt { get; set; } = PiStyleCompactionPrompts.DefaultSystemPrompt;

    /// <summary>Prompt template sent to the summarizer LLM for an initial compaction checkpoint.</summary>
    public string SummarizationPromptTemplate { get; set; } = PiStyleCompactionPrompts.DefaultSummarizationPrompt;

    /// <summary>Prompt template sent to the summarizer LLM when rolling forward a <c>&lt;previous-summary&gt;</c>.</summary>
    public string UpdateSummarizationPromptTemplate { get; set; } = PiStyleCompactionPrompts.DefaultUpdateSummarizationPrompt;

    /// <summary>
    /// Maximum number of image attachments kept active after compaction.
    /// Values &lt;= 0 disable image eviction during compaction.
    /// </summary>
    public int MaxImagesInActiveWindow { get; set; } = VisionDefaults.MaxImagesInActiveWindow;

    /// <summary>
    /// Whether to prune the attached <see cref="IMultimodalAttachmentQueue"/> against the compacted included messages.
    /// Set to <c>false</c> when a single attachment queue is shared across multiple concurrent conversation threads
    /// (for example when the host performs union-pruning across all active thread sessions).
    /// </summary>
    public bool PruneAttachedMultimodalQueue { get; set; } = true;

    /// <summary>
    /// Optional formatter used when evicting older image attachments during compaction.
    /// When <c>null</c>, defaults to <see cref="VisionDefaults.FormatEvictedImageMarker"/>.
    /// </summary>
    public Func<string, string>? EvictedImageMarkerFormatter { get; set; }

    /// <summary>Whether to extract and carry forward <c>&lt;read-files&gt;</c> and <c>&lt;modified-files&gt;</c> blocks across compactions.</summary>
    public bool TrackFileOperations { get; set; } = true;

    /// <summary>Optional factory allowing hosts to supply a <see cref="FileOperationTracker"/> with custom tool names.</summary>
    public Func<FileOperationTracker>? FileOperationTrackerFactory { get; set; }

    /// <summary>
    /// Optional provider-agnostic callback invoked to configure summarizer <see cref="ChatOptions"/>
    /// (for example setting reasoning effort or provider-specific additional properties).
    /// </summary>
    public Action<ChatOptions>? ConfigureSummarizerChatOptions { get; set; }

    /// <summary>
    /// Optional custom builder producing the summary body when no summarizer client is configured or summarization fails.
    /// Receives the messages being summarized and the previous summary (if any).
    /// </summary>
    public Func<IReadOnlyList<ChatMessage>, string?, string>? DeterministicFallbackSummaryBuilder { get; set; }

    /// <summary>
    /// Optional host-defined metadata bag (for example context window resolution source or custom recovery thresholds)
    /// carried across option snapshots via <see cref="PiStyleCompactionStrategy.Options"/>.
    /// </summary>
    public AdditionalPropertiesDictionary? AdditionalProperties { get; set; }

    /// <summary>Calculates the trigger threshold above which automatic compaction must execute.</summary>
    public int TriggerThresholdTokens => Math.Max(1, ContextWindowTokens - ReserveTokens);

    /// <summary>
    /// Creates a <see cref="PiStyleCompactionOptions"/> instance with proportional reserve, keep-recent,
    /// and safety-margin budgets scaled safely to <paramref name="contextWindowTokens"/>.
    /// </summary>
    public static PiStyleCompactionOptions CreateForContextWindow(int contextWindowTokens, string? modelId = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contextWindowTokens);

        int reserveTokens;
        int keepRecentTokens;

        if (contextWindowTokens <= SmallContextWindowTokens)
        {
            int quarter = Math.Max(1, contextWindowTokens / 4);
            int third = Math.Max(1, contextWindowTokens / 3);
            int reserveMin = Math.Min(MinSmallWindowBudgetTokens, quarter);
            int keepMin = Math.Min(MinSmallWindowBudgetTokens, third);

            reserveTokens = Math.Clamp(quarter, reserveMin, DefaultReserveTokens);
            keepRecentTokens = Math.Clamp((int)((long)contextWindowTokens * 3 / 8), keepMin, DefaultKeepRecentTokens);
        }
        else if (contextWindowTokens <= StandardLargeContextWindowTokens)
        {
            reserveTokens = DefaultReserveTokens;
            keepRecentTokens = Math.Clamp(contextWindowTokens / 4, MinSmallWindowBudgetTokens, DefaultKeepRecentTokens);
        }
        else
        {
            reserveTokens = DefaultReserveTokens;
            keepRecentTokens = DefaultKeepRecentTokens;
        }

        int safetyMargin = Math.Min(DefaultSafetyMarginTokens, Math.Max(0, (contextWindowTokens - reserveTokens) / 4));

        return new PiStyleCompactionOptions
        {
            ContextWindowTokens = contextWindowTokens,
            ReserveTokens = reserveTokens,
            KeepRecentTokens = keepRecentTokens,
            SafetyMarginTokens = safetyMargin,
            TokenEstimatorModelId = modelId
        };
    }

    internal PiStyleCompactionOptions Clone() => new()
    {
        Enabled = Enabled,
        ContextWindowTokens = ContextWindowTokens,
        ReserveTokens = ReserveTokens,
        KeepRecentTokens = KeepRecentTokens,
        SafetyMarginTokens = SafetyMarginTokens,
        DebounceTurnCooldown = DebounceTurnCooldown,
        DebounceTokenDelta = DebounceTokenDelta,
        EmergencyThresholdRatio = EmergencyThresholdRatio,
        EmergencyToolResultMaxChars = EmergencyToolResultMaxChars,
        ToolResultMaxChars = ToolResultMaxChars,
        MaxCompactedContextTokens = MaxCompactedContextTokens,
        ColdResumeThresholdTokens = ColdResumeThresholdTokens,
        EnableEmergencyCompaction = EnableEmergencyCompaction,
        MaxSummarizerInputTokens = MaxSummarizerInputTokens,
        SummarizerModelId = SummarizerModelId,
        TokenEstimatorModelId = TokenEstimatorModelId,
        PreserveInitialUserAnchor = PreserveInitialUserAnchor,
        SummaryMessageRole = SummaryMessageRole,
        CheckpointHeader = CheckpointHeader,
        CheckpointPreamble = CheckpointPreamble,
        ExcludeReason = ExcludeReason,
        SummarizationSystemPrompt = SummarizationSystemPrompt,
        SummarizationPromptTemplate = SummarizationPromptTemplate,
        UpdateSummarizationPromptTemplate = UpdateSummarizationPromptTemplate,
        MaxImagesInActiveWindow = MaxImagesInActiveWindow,
        PruneAttachedMultimodalQueue = PruneAttachedMultimodalQueue,
        EvictedImageMarkerFormatter = EvictedImageMarkerFormatter,
        TrackFileOperations = TrackFileOperations,
        FileOperationTrackerFactory = FileOperationTrackerFactory,
        ConfigureSummarizerChatOptions = ConfigureSummarizerChatOptions,
        DeterministicFallbackSummaryBuilder = DeterministicFallbackSummaryBuilder,
        AdditionalProperties = AdditionalProperties != null ? new AdditionalPropertiesDictionary(AdditionalProperties) : null
    };

    /// <summary>Returns the effective checkpoint header, falling back to <see cref="ConversationSerializer.DefaultCheckpointHeader"/> when blank.</summary>
    public string ResolveEffectiveCheckpointHeader() =>
        string.IsNullOrWhiteSpace(CheckpointHeader) ? ConversationSerializer.DefaultCheckpointHeader : CheckpointHeader;

    /// <summary>Returns the effective checkpoint preamble, falling back to <see cref="PiStyleCompactionPrompts.DefaultCheckpointPreamble"/> when <see cref="CheckpointPreamble"/> is <c>null</c>.</summary>
    public string ResolveEffectiveCheckpointPreamble() =>
        CheckpointPreamble ?? $"{ResolveEffectiveCheckpointHeader()}\nThe conversation history prior to this point was compacted into the following summary:\n\n";

    internal string? ResolveEffectiveTokenEstimatorModelId() =>
        !string.IsNullOrWhiteSpace(TokenEstimatorModelId) ? TokenEstimatorModelId : SummarizerModelId;
}
