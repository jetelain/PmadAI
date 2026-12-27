using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML.Tokenizers;
using Pmad.AI.Compaction;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Agents.Compaction;

/// <summary>
/// Generalized Pi-style context compaction strategy for Microsoft Agent Framework.
/// Guarantees:
/// <list type="number">
/// <item><description>Configurable anchor protection: system + initial user prompt (<see cref="PiStyleCompactionOptions.PreserveInitialUserAnchor"/> = <c>true</c>), or leading system messages only for rolling interactive chats (<c>false</c>).</description></item>
/// <item><description>Dynamic headroom budgeting driven by server-measured tokens plus <see cref="ModelCalibratedTokenEstimator"/> deltas.</description></item>
/// <item><description>Tool call/result atomicity and splitting of long consecutive tool call chains.</description></item>
/// <item><description>Tool result clamping and plain-text serialization with reasoning trace omission.</description></item>
/// <item><description>Optional lossless <c>&lt;read-files&gt;</c> / <c>&lt;modified-files&gt;</c> tracking across repeated compactions.</description></item>
/// <item><description>Iterative <c>&lt;previous-summary&gt;</c> updates with deterministic fallback, non-mutating bail-outs/rollbacks, and multimodal window enforcement.</description></item>
/// </list>
/// </summary>
public sealed class PiStyleCompactionStrategy : CompactionStrategy
{
    /// <summary>Maximum characters kept per user message in the built-in deterministic fallback summary.</summary>
    public const int MaxDeterministicGoalChars = 500;

    private const string ClampedOutputSuffix = " characters]";

    private static readonly Lazy<Func<IList<ChatMessage>, Tokenizer?, CompactionMessageIndex>> CreateIndexDelegate =
        new(CreateIndexFactory);

    private static Func<IList<ChatMessage>, Tokenizer?, CompactionMessageIndex> CreateIndexFactory()
    {
        var method = typeof(CompactionMessageIndex).GetMethod(
            "Create",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            [typeof(IList<ChatMessage>), typeof(Tokenizer)])
            ?? throw new InvalidOperationException("Failed to locate CompactionMessageIndex.Create(IList<ChatMessage>, Tokenizer?) factory method.");

        return method.CreateDelegate<Func<IList<ChatMessage>, Tokenizer?, CompactionMessageIndex>>();
    }

    /// <summary>
    /// Creates a <see cref="CompactionMessageIndex"/> from a list of <see cref="ChatMessage"/> instances using MAF's grouping engine.
    /// </summary>
    public static CompactionMessageIndex CreateIndex(IList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return CreateIndexDelegate.Value(messages, null);
    }

    private readonly record struct ContentMutation(
        FunctionResultContent? FunctionResult,
        TextContent? TextContent,
        object? OriginalResult,
        string? OriginalText);

    private sealed class MeasuredTokenState
    {
        public readonly object Lock = new();
        public int InputTokens;
        public int OutputTokens;
        public int MessageCount;
        public int ResponseMessageCount;
        public bool ColdResumeArmed;
        public IMultimodalAttachmentQueue? MultimodalQueue;
        public int LastCompactedTurnCount = -1;
        public int LastCompactedIncludedTurnCount = -1;
        public int LastCompactedTokenCount;
        public int LastCompactedIncludedTokenCount;
    }

    private readonly PiStyleCompactionOptions _options;
    private readonly IChatClient? _summarizerClient;
    private readonly ILogger? _logger;
    private readonly MeasuredTokenState _measurementState;
    private long _totalSummarizerInputTokens;
    private long _totalSummarizerOutputTokens;
    private long _totalSummarizerInferenceDurationTicks;

    /// <summary>Gets a snapshot of the compaction options configured for this strategy.</summary>
    public PiStyleCompactionOptions Options => _options.Clone();

    /// <summary>Gets the total assistant turn count at the most recent successful compaction, or <c>-1</c> if none occurred.</summary>
    public int LastCompactedTurnCount
    {
        get { lock (_measurementState.Lock) { return _measurementState.LastCompactedTurnCount; } }
    }

    /// <summary>Gets the total estimated token count (included + excluded) immediately after the most recent compaction.</summary>
    public int LastCompactedTokenCount
    {
        get { lock (_measurementState.Lock) { return _measurementState.LastCompactedTokenCount; } }
    }

    /// <summary>Gets cumulative input tokens consumed by summarizer LLM calls.</summary>
    public long TotalSummarizerInputTokens => Interlocked.Read(ref _totalSummarizerInputTokens);

    /// <summary>Gets cumulative output tokens produced by summarizer LLM calls.</summary>
    public long TotalSummarizerOutputTokens => Interlocked.Read(ref _totalSummarizerOutputTokens);

    /// <summary>Gets cumulative wall-clock duration in milliseconds spent in summarizer LLM calls.</summary>
    public long TotalSummarizerInferenceDurationMs =>
        (long)Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _totalSummarizerInferenceDurationTicks)).TotalMilliseconds;

    /// <summary>Optional callback invoked right before summarization begins, receiving projected tokens and message count.</summary>
    public Func<int, int, CancellationToken, Task>? OnCompacting { get; set; }

    /// <summary>Optional callback invoked after a compaction pass completes successfully.</summary>
    public Func<CompactionCheckpointNotification, CancellationToken, Task>? OnCompacted { get; set; }

    /// <summary>Gets whether the one-shot cold-cache resumption compaction gate is currently armed.</summary>
    public bool IsColdResumeCompactionArmed
    {
        get { lock (_measurementState.Lock) { return _measurementState.ColdResumeArmed; } }
    }

    /// <summary>Gets the last recorded server-measured input token count.</summary>
    public int LastMeasuredInputTokens
    {
        get { lock (_measurementState.Lock) { return _measurementState.InputTokens; } }
    }

    /// <summary>Gets the last recorded server-measured output token count.</summary>
    public int LastMeasuredOutputTokens
    {
        get { lock (_measurementState.Lock) { return _measurementState.OutputTokens; } }
    }

    /// <summary>Gets the included message count sent during the last recorded server-measured call.</summary>
    public int LastMeasuredMessageCount
    {
        get { lock (_measurementState.Lock) { return _measurementState.MessageCount; } }
    }

    /// <summary>Gets the assistant response message count recorded with the last server-measured call.</summary>
    public int LastMeasuredResponseMessageCount
    {
        get { lock (_measurementState.Lock) { return _measurementState.ResponseMessageCount; } }
    }

    /// <summary>
    /// Initializes a new instance of <see cref="PiStyleCompactionStrategy"/>.
    /// Options are snapshotted defensively upon construction so later mutations cannot race with active turns.
    /// </summary>
    /// <param name="options">Compaction budget, anchor, and customization options.</param>
    /// <param name="summarizerClient">Optional chat client used for LLM summarization; when <c>null</c>, deterministic fallback summaries are used.</param>
    /// <param name="logger">Optional explicit logger. When <c>null</c>, the logger supplied by MAF to <see cref="CompactCoreAsync"/> is used.</param>
    public PiStyleCompactionStrategy(
        PiStyleCompactionOptions options,
        IChatClient? summarizerClient = null,
        ILogger? logger = null)
        : this(RequireOptions(options).Clone(), summarizerClient, logger, new MeasuredTokenState())
    {
    }

    private PiStyleCompactionStrategy(
        PiStyleCompactionOptions options,
        IChatClient? summarizerClient,
        ILogger? logger,
        MeasuredTokenState measurementState)
        : base(CreateTrigger(options, measurementState))
    {
        _options = options;
        _summarizerClient = summarizerClient;
        _logger = logger;
        _measurementState = measurementState;
    }

    private static CompactionTrigger CreateTrigger(
        PiStyleCompactionOptions options,
        MeasuredTokenState measurementState) =>
        index => ShouldCompact(index, options, measurementState);

    private static PiStyleCompactionOptions RequireOptions(PiStyleCompactionOptions? options) =>
        options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>
    /// Arms a one-shot cold-cache resumption compaction gate. When armed, the strategy will compact
    /// before the next LLM call if the restored history meets or exceeds the cold-resume threshold,
    /// even when total tokens are still below the warm-cache <see cref="PiStyleCompactionOptions.TriggerThresholdTokens"/>.
    /// </summary>
    public void ArmColdResumeCompaction()
    {
        lock (_measurementState.Lock)
        {
            _measurementState.ColdResumeArmed = true;
        }
    }

    /// <summary>Disarms the cold-cache resumption compaction gate.</summary>
    public void DisarmColdResumeCompaction() => DisarmColdResumeCompaction(_measurementState);

    private static void DisarmColdResumeCompaction(MeasuredTokenState measurementState)
    {
        lock (measurementState.Lock)
        {
            measurementState.ColdResumeArmed = false;
        }
    }

    private static int GetWindowCeilingTokens(PiStyleCompactionOptions options)
    {
        int triggerCeiling = Math.Max(1, options.TriggerThresholdTokens);
        return options.ContextWindowTokens > 0
            ? Math.Min(options.ContextWindowTokens, triggerCeiling)
            : triggerCeiling;
    }

    /// <summary>Returns the effective cold-resume token threshold capped to the configured context window trigger ceiling.</summary>
    public static int GetColdResumeThresholdTokens(PiStyleCompactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        int coldThreshold = options.ColdResumeThresholdTokens > 0
            ? options.ColdResumeThresholdTokens
            : PiStyleCompactionOptions.DefaultColdResumeThresholdTokens;
        return Math.Min(GetWindowCeilingTokens(options), coldThreshold);
    }

    /// <summary>Returns the effective post-compaction active context token ceiling capped to the window trigger ceiling.</summary>
    public static int GetEffectiveCompactedCeilingTokens(PiStyleCompactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        int maxCompacted = options.MaxCompactedContextTokens > 0
            ? options.MaxCompactedContextTokens
            : PiStyleCompactionOptions.DefaultMaxCompactedContextTokens;
        return Math.Min(GetWindowCeilingTokens(options), maxCompacted);
    }

    /// <summary>Resolves the effective summarizer LLM input token ceiling after accounting for the configured context window and reserve headroom.</summary>
    public static int ResolveEffectiveMaxSummarizerInputTokens(PiStyleCompactionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        int configured = options.MaxSummarizerInputTokens > 0
            ? options.MaxSummarizerInputTokens
            : PiStyleCompactionOptions.DefaultMaxSummarizerInputTokens;

        if (options.ContextWindowTokens > 0)
        {
            int reserveFloor = Math.Min(1024, options.ContextWindowTokens);
            int windowHeadroomLimit = Math.Min(
                options.ContextWindowTokens,
                Math.Max(reserveFloor, options.ContextWindowTokens - Math.Max(0, options.ReserveTokens)));
            return Math.Min(configured, windowHeadroomLimit);
        }

        return configured;
    }

    /// <summary>
    /// Evaluates whether the conversation index requires compaction based on the projected prompt token count
    /// or an armed cold-cache resumption gate.
    /// </summary>
    public bool ShouldCompact(CompactionMessageIndex index) =>
        ShouldCompact(index, _options, _measurementState);

    private static bool ShouldCompact(
        CompactionMessageIndex index,
        PiStyleCompactionOptions options,
        MeasuredTokenState measurementState)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (!options.Enabled) return false;

        int projected = CalculateProjectedPromptTokens(index, options, measurementState);
        bool coldResumeArmed;
        lock (measurementState.Lock)
        {
            coldResumeArmed = measurementState.ColdResumeArmed;
        }

        if (coldResumeArmed)
        {
            if (projected >= GetColdResumeThresholdTokens(options))
            {
                return true;
            }

            DisarmColdResumeCompaction(measurementState);
        }

        return projected > options.TriggerThresholdTokens;
    }

    /// <summary>
    /// Records the server-measured token usage from the latest completed LLM call so the next turn's compaction check
    /// projects from the authoritative server baseline plus the <c>Pmad.AI</c> delta of newly appended messages.
    /// </summary>
    public void RecordMeasuredCallTokens(
        int inputTokens,
        int outputTokens,
        int sentIncludedMessageCount,
        int responseMessageCount = 1)
    {
        lock (_measurementState.Lock)
        {
            _measurementState.InputTokens = Math.Max(0, inputTokens);
            _measurementState.OutputTokens = Math.Max(0, outputTokens);
            _measurementState.MessageCount = Math.Max(0, sentIncludedMessageCount);
            _measurementState.ResponseMessageCount = Math.Max(1, responseMessageCount);
        }
    }

    /// <summary>Resets the server-measured token baseline (e.g. immediately after compaction rewrites included history).</summary>
    public void ResetMeasuredBaseline()
    {
        lock (_measurementState.Lock)
        {
            _measurementState.InputTokens = 0;
            _measurementState.OutputTokens = 0;
            _measurementState.MessageCount = 0;
            _measurementState.ResponseMessageCount = 0;
        }
    }

    /// <summary>
    /// Resets per-session runtime state (measured token baseline, cold-resume gate, and debounce counters).
    /// Useful when reusing one strategy instance across distinct conversation threads.
    /// </summary>
    public void ResetSessionState()
    {
        lock (_measurementState.Lock)
        {
            _measurementState.InputTokens = 0;
            _measurementState.OutputTokens = 0;
            _measurementState.MessageCount = 0;
            _measurementState.ResponseMessageCount = 0;
            _measurementState.ColdResumeArmed = false;
            _measurementState.LastCompactedTurnCount = -1;
            _measurementState.LastCompactedIncludedTurnCount = -1;
            _measurementState.LastCompactedTokenCount = 0;
            _measurementState.LastCompactedIncludedTokenCount = 0;
        }
    }

    /// <summary>
    /// Associates a session-scoped <see cref="IMultimodalAttachmentQueue"/> so unmaterialized visual tokens
    /// staged during the active tool loop are included in compaction threshold projections and optionally pruned post-compaction.
    /// </summary>
    public void AttachMultimodalAttachmentQueue(IMultimodalAttachmentQueue? queue)
    {
        lock (_measurementState.Lock)
        {
            _measurementState.MultimodalQueue = queue;
        }
    }

    /// <summary>Resolves the model-calibrated <see cref="HeuristicTokenEstimator"/> for this strategy's configured estimator model.</summary>
    public HeuristicTokenEstimator ResolveTokenEstimator() =>
        ModelCalibratedTokenEstimator.Resolve(_options.ResolveEffectiveTokenEstimatorModelId());

    /// <summary>
    /// Calculates the projected prompt token count for the next LLM request by combining the previous turn's
    /// server-measured prompt/output tokens with the model-calibrated delta for newly appended messages.
    /// </summary>
    public int CalculateProjectedPromptTokens(CompactionMessageIndex index) =>
        CalculateProjectedPromptTokens(index, _options, _measurementState);

    private static int CalculateProjectedPromptTokens(
        CompactionMessageIndex index,
        PiStyleCompactionOptions options,
        MeasuredTokenState measurementState)
    {
        ArgumentNullException.ThrowIfNull(index);
        var estimator = ModelCalibratedTokenEstimator.Resolve(options.ResolveEffectiveTokenEstimatorModelId());

        var includedMessages = new List<ChatMessage>();
        int fullEstimatedTokens = 0;

        foreach (var group in index.Groups)
        {
            if (group.IsExcluded) continue;
            fullEstimatedTokens += CompactionGroupTokenEstimator.EstimateGroupTokens(group, estimator);
            foreach (var msg in group.Messages)
            {
                includedMessages.Add(msg);
            }
        }

        int measuredInput;
        int measuredOutput;
        int measuredMsgCount;
        int measuredRespMsgCount;
        IMultimodalAttachmentQueue? multimodalQueue;
        lock (measurementState.Lock)
        {
            measuredInput = measurementState.InputTokens;
            measuredOutput = measurementState.OutputTokens;
            measuredMsgCount = measurementState.MessageCount;
            measuredRespMsgCount = measurementState.ResponseMessageCount;
            multimodalQueue = measurementState.MultimodalQueue;
        }

        int unmaterializedAll = multimodalQueue?.EstimateUnmaterializedVisualTokens(includedMessages, startMessageIndex: 0) ?? 0;
        int totalEstimatedWithStaged = fullEstimatedTokens + unmaterializedAll;

        if (measuredInput > 0 && includedMessages.Count >= measuredMsgCount)
        {
            int projected = measuredInput;
            int responseCount = Math.Min(measuredRespMsgCount, Math.Max(0, includedMessages.Count - measuredMsgCount));

            if (measuredOutput > 0)
            {
                projected += measuredOutput;
            }
            else if (responseCount > 0)
            {
                for (int i = measuredMsgCount; i < measuredMsgCount + responseCount; i++)
                {
                    projected += ModelCalibratedTokenEstimator.EstimateMessageTokens(includedMessages[i], estimator);
                }
            }

            int accountedMessageCount = measuredMsgCount + responseCount;
            for (int i = accountedMessageCount; i < includedMessages.Count; i++)
            {
                projected += ModelCalibratedTokenEstimator.EstimateMessageTokens(includedMessages[i], estimator);
            }

            projected += multimodalQueue?.EstimateUnmaterializedVisualTokens(includedMessages, accountedMessageCount) ?? 0;

            return Math.Max(projected, totalEstimatedWithStaged);
        }

        return totalEstimatedWithStaged;
    }

    /// <summary>
    /// Calculates the dynamic budget of recent tokens to preserve verbatim.
    /// Invariant: <c>AnchorTokens + EffectiveKeepRecent + CheckpointSummary &lt;= Math.Min(TriggerThresholdTokens, MaxCompactedContextTokens) - SafetyMargin</c>.
    /// </summary>
    public int CalculateEffectiveKeepRecentTokens(int anchorTokens)
    {
        int targetCeiling = GetEffectiveCompactedCeilingTokens(_options);
        int effectiveSafetyMargin = _options.SafetyMarginTokens;
        if (targetCeiling <= _options.SafetyMarginTokens)
        {
            effectiveSafetyMargin = Math.Max(0, targetCeiling / 4);
        }

        int dynamicBudget = Math.Max(0, targetCeiling - anchorTokens - effectiveSafetyMargin);
        return Math.Min(_options.KeepRecentTokens, dynamicBudget);
    }

    /// <summary>
    /// Executes an on-demand emergency compaction pass over an active <see cref="CompactionMessageIndex"/>,
    /// bypassing trigger thresholds and debounce cooldowns while preserving anchor, tool atomicity,
    /// tool clamping, and ceiling invariants.
    /// </summary>
    public Task<bool> CompactEmergencyAsync(CompactionMessageIndex index, CancellationToken cancellationToken = default) =>
        CompactEmergencyAsync(index, _logger ?? NullLogger.Instance, cancellationToken);

    /// <summary>Executes an on-demand emergency compaction pass with an explicit logger.</summary>
    public async Task<bool> CompactEmergencyAsync(
        CompactionMessageIndex index,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (!_options.EnableEmergencyCompaction) return false;

        var effectiveLogger = logger ?? _logger ?? NullLogger.Instance;
        try
        {
            return await ExecuteCompactionPassAsync(
                index,
                isEmergencyPass: true,
                isColdResumeCompaction: false,
                effectiveLogger,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            effectiveLogger.LogError(ex, "Emergency context compaction pass encountered an unhandled exception.");
            return false;
        }
    }

    /// <summary>
    /// Executes an on-demand emergency compaction pass directly over a mutable <see cref="IList{ChatMessage}"/> history.
    /// </summary>
    public async Task<bool> CompactEmergencyAsync(
        IList<ChatMessage> chatHistory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatHistory);
        if (!_options.EnableEmergencyCompaction) return false;

        var effectiveLogger = _logger ?? NullLogger.Instance;
        try
        {
            var index = CreateIndex(chatHistory);
            bool success = await CompactEmergencyAsync(index, effectiveLogger, cancellationToken);
            if (success)
            {
                var included = index.GetIncludedMessages().ToList();
                if (!chatHistory.SequenceEqual(included))
                {
                    chatHistory.Clear();
                    foreach (var msg in included)
                    {
                        chatHistory.Add(msg);
                    }
                }
            }
            return success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            effectiveLogger.LogError(ex, "Emergency context compaction failed during index creation or execution.");
            return false;
        }
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> CompactCoreAsync(
        CompactionMessageIndex index,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var effectiveLogger = _logger ?? logger ?? NullLogger.Instance;
        if (!_options.Enabled) return false;

        int projectedPromptTokens = CalculateProjectedPromptTokens(index);
        bool isColdResumeCompaction = false;
        if (IsColdResumeCompactionArmed)
        {
            if (projectedPromptTokens >= GetColdResumeThresholdTokens(_options))
            {
                isColdResumeCompaction = true;
            }
            DisarmColdResumeCompaction();
        }

        if (!isColdResumeCompaction && projectedPromptTokens <= _options.TriggerThresholdTokens)
        {
            return false;
        }

        return await ExecuteCompactionPassAsync(
            index,
            isEmergencyPass: false,
            isColdResumeCompaction: isColdResumeCompaction,
            effectiveLogger,
            cancellationToken);
    }

    private async ValueTask<bool> ExecuteCompactionPassAsync(
        CompactionMessageIndex index,
        bool isEmergencyPass,
        bool isColdResumeCompaction,
        ILogger effectiveLogger,
        CancellationToken cancellationToken)
    {
        int projectedPromptTokens = CalculateProjectedPromptTokens(index);
        if (!isEmergencyPass && !isColdResumeCompaction && projectedPromptTokens <= _options.TriggerThresholdTokens)
        {
            return false;
        }

        var groups = index.Groups;
        for (int i = groups.Count - 1; i >= 0; i--)
        {
            if (!groups[i].IsExcluded
                && groups[i].Kind == CompactionGroupKind.ToolCall
                && groups[i].Messages.Count >= 4)
            {
                SplitConsecutiveToolCallChain(index, i);
            }
        }
        groups = index.Groups;

        if (groups.Count <= 2)
        {
            return false;
        }

        var estimator = ResolveTokenEstimator();
        var checkpointHeader = _options.ResolveEffectiveCheckpointHeader();
        var effectivePreamble = _options.ResolveEffectiveCheckpointPreamble();

        int totalAssistantTurns = groups
            .Where(g => !IsSummaryGroup(g, checkpointHeader))
            .Sum(g => g.Messages.Count(m => m.Role == ChatRole.Assistant));
        int includedAssistantTurns = groups
            .Where(g => !g.IsExcluded && !IsSummaryGroup(g, checkpointHeader))
            .Sum(g => g.Messages.Count(m => m.Role == ChatRole.Assistant));
        int includedEstimatedTokens = groups
            .Where(g => !g.IsExcluded)
            .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator));

        int lastCompactedTurnCount;
        int lastCompactedIncludedTurnCount;
        int lastCompactedIncludedTokenCount;
        int measuredInputTokens;
        lock (_measurementState.Lock)
        {
            lastCompactedTurnCount = _measurementState.LastCompactedTurnCount;
            lastCompactedIncludedTurnCount = _measurementState.LastCompactedIncludedTurnCount;
            lastCompactedIncludedTokenCount = _measurementState.LastCompactedIncludedTokenCount;
            measuredInputTokens = _measurementState.InputTokens;
        }

        bool historyReset = lastCompactedIncludedTurnCount >= 0
            && includedAssistantTurns < lastCompactedIncludedTurnCount;
        int turnsSinceLastCompaction = (lastCompactedIncludedTurnCount >= 0 && !historyReset)
            ? includedAssistantTurns - lastCompactedIncludedTurnCount
            : includedAssistantTurns;
        int tokensAddedSinceLastCompaction = (lastCompactedIncludedTurnCount >= 0 && !historyReset)
            ? Math.Max(0, includedEstimatedTokens - lastCompactedIncludedTokenCount)
            : includedEstimatedTokens;

        int emergencyThresholdTokens = Math.Min(
            _options.ContextWindowTokens,
            (int)(_options.ContextWindowTokens * _options.EmergencyThresholdRatio));

        bool hasMeasuredServerBaseline = measuredInputTokens > 0;
        bool isEmergency = isEmergencyPass
            || isColdResumeCompaction
            || projectedPromptTokens >= emergencyThresholdTokens
            || (hasMeasuredServerBaseline
                && projectedPromptTokens > _options.TriggerThresholdTokens
                && tokensAddedSinceLastCompaction >= _options.DebounceTokenDelta);

        if (!isEmergency && lastCompactedTurnCount >= 0 && !historyReset)
        {
            if (turnsSinceLastCompaction < _options.DebounceTurnCooldown)
            {
                effectiveLogger.LogDebug(
                    "Compaction skipped by turn cooldown. Turns since last: {Turns}, Cooldown: {Cooldown}",
                    turnsSinceLastCompaction, _options.DebounceTurnCooldown);
                return false;
            }

            if (tokensAddedSinceLastCompaction < _options.DebounceTokenDelta)
            {
                effectiveLogger.LogDebug(
                    "Compaction skipped by token delta debounce. Tokens added: {TokensAdded}, Min delta: {MinDelta}",
                    tokensAddedSinceLastCompaction, _options.DebounceTokenDelta);
                return false;
            }
        }

        var sw = Stopwatch.StartNew();

        // 1. Locate Anchor Boundary
        int anchorEndIndex = -1;
        if (_options.PreserveInitialUserAnchor)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g.Kind is CompactionGroupKind.System or CompactionGroupKind.User && !IsSummaryGroup(g, checkpointHeader))
                {
                    anchorEndIndex = i;
                    if (g.Kind == CompactionGroupKind.User)
                    {
                        break;
                    }
                }
            }

            if (anchorEndIndex < 0)
            {
                return false;
            }
        }
        else
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (g.Kind == CompactionGroupKind.System && !IsSummaryGroup(g, checkpointHeader))
                {
                    anchorEndIndex = i;
                }
                else
                {
                    break;
                }
            }
        }

        if (anchorEndIndex >= groups.Count - 2)
        {
            return false;
        }

        // Locate any existing active summary group (even if positioned before anchorEndIndex in a rebuilt index)
        CompactionMessageGroup? existingSummaryGroup = null;
        string? previousSummary = null;
        for (int i = 0; i < groups.Count; i++)
        {
            if (IsSummaryGroup(groups[i], checkpointHeader) && !groups[i].IsExcluded)
            {
                existingSummaryGroup = groups[i];
                var rawText = existingSummaryGroup.Messages.FirstOrDefault()?.Text ?? string.Empty;
                previousSummary = StripCheckpointPreamble(rawText, effectivePreamble, checkpointHeader);
                break;
            }
        }

        // Locate first active non-summary group strictly after the anchor
        int firstActiveNonSummaryIndex = FindNextActiveNonSummaryGroup(groups, anchorEndIndex + 1, checkpointHeader);
        if (firstActiveNonSummaryIndex < 0)
        {
            return false;
        }

        // Record all in-place clamps/truncations and mutated groups so bail-outs and rollbacks stay non-destructive
        // and post-mutation token counts never fall back to stale pre-mutation group.TokenCount.
        var contentMutations = new List<ContentMutation>();
        var mutatedGroups = new HashSet<CompactionMessageGroup>(ReferenceEqualityComparer.Instance);
        List<CompactionMessageGroup> groupsToSummarize;
        List<ChatMessage> messagesToSummarize;
        string fileOpsXml;
        string fullSummary;

        try
        {
            ClampOversizedToolResults(
                groups,
                _options.EmergencyToolResultMaxChars,
                _options.ToolResultMaxChars,
                effectiveLogger,
                contentMutations,
                mutatedGroups);

            int tokensAnchor = 0;
            for (int i = 0; i <= anchorEndIndex; i++)
            {
                if (groups[i].IsExcluded || ReferenceEquals(groups[i], existingSummaryGroup)) continue;
                tokensAnchor += CompactionGroupTokenEstimator.EstimateGroupTokens(groups[i], estimator, mutatedGroups.Contains(groups[i]));
            }

            int effectiveKeepRecent = CalculateEffectiveKeepRecentTokens(tokensAnchor);

            // 2. Identify Cut Point for Recent Window (walking backwards from newest group, skipping excluded and summary groups)
            int accumulatedRecentTokens = 0;
            int cutIndex = -1;
            int lastActiveNonSummaryIndex = -1;

            for (int i = groups.Count - 1; i > anchorEndIndex; i--)
            {
                var g = groups[i];
                if (g.IsExcluded || IsSummaryGroup(g, checkpointHeader)) continue;

                if (lastActiveNonSummaryIndex < 0)
                {
                    lastActiveNonSummaryIndex = i;
                }

                accumulatedRecentTokens += CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g));

                if (accumulatedRecentTokens >= effectiveKeepRecent)
                {
                    cutIndex = i;
                    break;
                }
            }

            if (cutIndex < 0)
            {
                cutIndex = lastActiveNonSummaryIndex;
            }

            if (cutIndex <= firstActiveNonSummaryIndex)
            {
                cutIndex = FindNextActiveNonSummaryGroup(groups, firstActiveNonSummaryIndex + 1, checkpointHeader);
            }

            if (cutIndex < 0)
            {
                RevertMutations(contentMutations);
                return false;
            }

            cutIndex = AdjustCutPointForToolAtomicity(groups, cutIndex, anchorEndIndex, firstActiveNonSummaryIndex, checkpointHeader);

            if (cutIndex <= firstActiveNonSummaryIndex || cutIndex >= groups.Count)
            {
                RevertMutations(contentMutations);
                return false;
            }

            // 3. Select Groups to Summarize (strictly between Anchor and Cut Point)
            groupsToSummarize = new List<CompactionMessageGroup>();
            for (int i = anchorEndIndex + 1; i < cutIndex; i++)
            {
                var g = groups[i];
                if (!g.IsExcluded && !IsSummaryGroup(g, checkpointHeader))
                {
                    groupsToSummarize.Add(g);
                }
            }

            if (groupsToSummarize.Count == 0)
            {
                RevertMutations(contentMutations);
                return false;
            }

            // 4. Optional lossless file operation extraction
            fileOpsXml = string.Empty;
            if (_options.TrackFileOperations)
            {
                var fileTracker = _options.FileOperationTrackerFactory?.Invoke() ?? new FileOperationTracker();
                if (!string.IsNullOrWhiteSpace(previousSummary))
                {
                    fileTracker.SeedFromSummaryXml(previousSummary);
                }

                foreach (var g in groupsToSummarize)
                {
                    fileTracker.RecordMessages(g.Messages);
                }

                fileOpsXml = fileTracker.FormatFileOperationsXml();
            }

            // 5. Pre-serialize messages within summarizer token budget
            messagesToSummarize = groupsToSummarize.SelectMany(g => g.Messages).ToList();
            int maxSummarizerTokens = ResolveEffectiveMaxSummarizerInputTokens(_options);
            int overheadTokens = EstimateSummarizerOverheadTokens(previousSummary, estimator);
            int maxTranscriptTokens = Math.Max(1024, maxSummarizerTokens - overheadTokens);
            var serializedTranscript = ConversationSerializer.SerializeConversation(
                messagesToSummarize,
                _options.ToolResultMaxChars,
                maxTranscriptTokens,
                _options.ResolveEffectiveTokenEstimatorModelId(),
                checkpointHeader);

            effectiveLogger.LogInformation(
                "Starting Pi-style context compaction (Emergency: {IsEmergency}, ColdResume: {IsColdResume}, PreCompactionTokens: {PreTokens}, TriggerThreshold: {Threshold}, SummarizingGroups: {GroupCount}, SummarizingMessages: {MessageCount}).",
                isEmergencyPass,
                isColdResumeCompaction,
                projectedPromptTokens,
                _options.TriggerThresholdTokens,
                groupsToSummarize.Count,
                messagesToSummarize.Count);

            var onCompacting = OnCompacting;
            if (onCompacting != null)
            {
                await onCompacting(projectedPromptTokens, messagesToSummarize.Count, cancellationToken);
            }

            // 6. Generate Summary (via LLM or deterministic fallback)
            string summaryBody;
            if (_summarizerClient != null)
            {
                try
                {
                    summaryBody = await GenerateLlmSummaryAsync(serializedTranscript, previousSummary, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(ex, "LLM summarization failed during context compaction. Falling back to deterministic structured summary.");
                    summaryBody = BuildDeterministicFallback(messagesToSummarize, previousSummary, checkpointHeader);
                }
            }
            else
            {
                summaryBody = BuildDeterministicFallback(messagesToSummarize, previousSummary, checkpointHeader);
            }

            fullSummary = $"{summaryBody}{fileOpsXml}".Trim();
        }
        catch
        {
            RevertMutations(contentMutations);
            throw;
        }

        // 7-9. Exclude summarized groups, insert checkpoint summary, enforce post-compaction ceiling & active image window
        bool groupsExcluded = false;
        bool summaryInserted = false;
        var evictedImages = new List<(int GroupIndex, int MessageIndex, int ContentIndex, DataContent Original)>();
        ChatMessage summaryMessage;
        int postCompactionTokens;

        void RollbackCommit()
        {
            for (int i = evictedImages.Count - 1; i >= 0; i--)
            {
                var (gIdx, mIdx, cIdx, original) = evictedImages[i];
                groups[gIdx].Messages[mIdx].Contents[cIdx] = original;
            }
            evictedImages.Clear();

            if (summaryInserted)
            {
                index.Groups.RemoveAt(anchorEndIndex + 1);
                summaryInserted = false;
            }

            if (groupsExcluded)
            {
                foreach (var g in groupsToSummarize)
                {
                    g.IsExcluded = false;
                    g.ExcludeReason = null;
                }
                if (existingSummaryGroup != null)
                {
                    existingSummaryGroup.IsExcluded = false;
                    existingSummaryGroup.ExcludeReason = null;
                }
                groupsExcluded = false;
            }

            RevertMutations(contentMutations);
        }

        try
        {
            // 7. Exclude summarized groups from active context
            foreach (var g in groupsToSummarize)
            {
                g.IsExcluded = true;
                g.ExcludeReason = _options.ExcludeReason;
            }

            if (existingSummaryGroup != null)
            {
                existingSummaryGroup.IsExcluded = true;
                existingSummaryGroup.ExcludeReason = _options.ExcludeReason;
            }
            groupsExcluded = true;

            // 8. Insert Structured Summary Group immediately after Anchor
            summaryMessage = new ChatMessage(
                _options.SummaryMessageRole,
                $"{effectivePreamble}{fullSummary}")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [CompactionMessageGroup.SummaryPropertyKey] = true
                }
            };

            index.InsertGroup(anchorEndIndex + 1, CompactionGroupKind.Summary, [summaryMessage], null);
            summaryInserted = true;

            // 9. Enforce Post-Compaction token ceiling and active image window
            EnforcePostCompactionTokenCeiling(groups, anchorEndIndex + 1, estimator, effectiveLogger, contentMutations, mutatedGroups);
            EnforceActiveImageWindowOnGroups(
                groups,
                _options.MaxImagesInActiveWindow,
                _options.EvictedImageMarkerFormatter,
                effectiveLogger,
                mutatedGroups,
                evictedImages);

            postCompactionTokens = groups
                .Where(g => !g.IsExcluded)
                .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g)));
        }
        catch
        {
            RollbackCommit();
            throw;
        }

        if (isEmergencyPass && (postCompactionTokens >= includedEstimatedTokens || postCompactionTokens >= projectedPromptTokens))
        {
            RollbackCommit();

            effectiveLogger.LogWarning(
                "Emergency context compaction did not reduce context size: pre {PreTokens} (estimated {PreEstimatedTokens}), post {PostTokens}",
                projectedPromptTokens, includedEstimatedTokens, postCompactionTokens);
            return false;
        }

        sw.Stop();
        int newIncludedAssistantTurns = groups
            .Where(g => !g.IsExcluded && !IsSummaryGroup(g, checkpointHeader))
            .Sum(g => g.Messages.Count(m => m.Role == ChatRole.Assistant));
        int newTotalTokens = groups
            .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g)));

        IMultimodalAttachmentQueue? attachedQueue;
        lock (_measurementState.Lock)
        {
            _measurementState.LastCompactedTurnCount = totalAssistantTurns;
            _measurementState.LastCompactedIncludedTurnCount = newIncludedAssistantTurns;
            _measurementState.LastCompactedIncludedTokenCount = postCompactionTokens;
            _measurementState.LastCompactedTokenCount = newTotalTokens;
            _measurementState.InputTokens = 0;
            _measurementState.OutputTokens = 0;
            _measurementState.MessageCount = 0;
            _measurementState.ResponseMessageCount = 0;
            _measurementState.ColdResumeArmed = false;
            attachedQueue = _measurementState.MultimodalQueue;
        }

        effectiveLogger.LogInformation(
            "Pi-style context compaction succeeded in {DurationMs:F0}ms. Pre-compaction: {PreTokens} tokens -> Post-compaction: {PostTokens} tokens. Summarized {GroupCount} groups ({MessageCount} messages).",
            sw.Elapsed.TotalMilliseconds,
            projectedPromptTokens,
            postCompactionTokens,
            groupsToSummarize.Count,
            messagesToSummarize.Count);

        var keptGroups = groups
            .Skip(anchorEndIndex + 2)
            .Where(g => !g.IsExcluded && !IsSummaryGroup(g, checkpointHeader))
            .ToList();
        var keptMessages = keptGroups.SelectMany(g => g.Messages).ToList();
        var firstKeptCallId = keptMessages
            .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Select(fc => fc.CallId)
            .FirstOrDefault(cid => !string.IsNullOrWhiteSpace(cid));
        var includedMessagesSnapshot = index.GetIncludedMessages().ToList();

        if (attachedQueue != null && _options.PruneAttachedMultimodalQueue)
        {
            MultimodalAttachmentQueue.PruneToIncludedMessages(attachedQueue, includedMessagesSnapshot);
        }

        var onCompacted = OnCompacted;
        if (onCompacted != null)
        {
            await onCompacted(
                new CompactionCheckpointNotification(
                    SummaryMessage: summaryMessage,
                    IncludedMessages: includedMessagesSnapshot,
                    FirstKeptCallId: firstKeptCallId,
                    KeptRecentMessageCount: keptMessages.Count,
                    KeptRecentGroupCount: keptGroups.Count,
                    SummarizedGroupCount: groupsToSummarize.Count,
                    SummarizedMessageCount: messagesToSummarize.Count,
                    PreCompactionTokens: projectedPromptTokens,
                    PostCompactionTokens: postCompactionTokens,
                    DurationMs: sw.Elapsed.TotalMilliseconds),
                cancellationToken);
        }

        return true;
    }

    private static int FindNextActiveNonSummaryGroup(
        IList<CompactionMessageGroup> groups,
        int startIndex,
        string checkpointHeader)
    {
        for (int i = Math.Max(0, startIndex); i < groups.Count; i++)
        {
            if (!groups[i].IsExcluded && !IsSummaryGroup(groups[i], checkpointHeader))
            {
                return i;
            }
        }
        return -1;
    }

    private static void RevertMutations(List<ContentMutation> mutations)
    {
        for (int i = mutations.Count - 1; i >= 0; i--)
        {
            var m = mutations[i];
            if (m.FunctionResult != null)
            {
                m.FunctionResult.Result = m.OriginalResult;
            }
            if (m.TextContent != null)
            {
                m.TextContent.Text = m.OriginalText!;
            }
        }
        mutations.Clear();
    }

    private string BuildDeterministicFallback(
        IReadOnlyList<ChatMessage> messagesToSummarize,
        string? previousSummary,
        string checkpointHeader) =>
        _options.DeterministicFallbackSummaryBuilder?.Invoke(messagesToSummarize, previousSummary)
        ?? GenerateDeterministicSummary(messagesToSummarize, previousSummary, checkpointHeader);

    private static void ClampOversizedToolResults(
        IList<CompactionMessageGroup> groups,
        int emergencyMaxChars,
        int clampedTargetChars,
        ILogger logger,
        List<ContentMutation> mutations,
        HashSet<CompactionMessageGroup> mutatedGroups)
    {
        if (emergencyMaxChars <= 0)
        {
            return;
        }

        int effectiveTarget = clampedTargetChars > 0
            ? clampedTargetChars
            : PiStyleCompactionOptions.DefaultToolResultMaxChars;

        foreach (var group in groups)
        {
            if (group.IsExcluded) continue;

            foreach (var msg in group.Messages)
            {
                foreach (var content in msg.Contents)
                {
                    if (content is FunctionResultContent frc && frc.Result != null)
                    {
                        var resStr = frc.Result.ToString();
                        if (resStr != null && TryClampToolText(resStr, emergencyMaxChars, effectiveTarget, out var clamped, out var targetLen))
                        {
                            logger.LogInformation("Clamping emergency tool result in call {CallId} from {Length} to {Target} characters",
                                frc.CallId, resStr.Length, targetLen);
                            mutations.Add(new ContentMutation(frc, null, frc.Result, null));
                            mutatedGroups.Add(group);
                            frc.Result = clamped;
                        }
                    }
                    else if (content is TextContent tc && tc.Text != null && msg.Role == ChatRole.Tool)
                    {
                        if (TryClampToolText(tc.Text, emergencyMaxChars, effectiveTarget, out var clamped, out var targetLen))
                        {
                            logger.LogInformation("Clamping emergency tool text content from {Length} to {Target} characters",
                                tc.Text.Length, targetLen);
                            mutations.Add(new ContentMutation(null, tc, null, tc.Text));
                            mutatedGroups.Add(group);
                            tc.Text = clamped;
                        }
                    }
                }
            }
        }
    }

    private static bool TryClampToolText(
        string text,
        int emergencyMaxChars,
        int effectiveTarget,
        out string clamped,
        out int targetLen)
    {
        clamped = string.Empty;
        targetLen = 0;
        if (text.Length <= emergencyMaxChars)
        {
            return false;
        }

        int payloadLen = text.Length;
        if (TryFindTrailingClampMarker(text, out int existingPayloadLen))
        {
            payloadLen = existingPayloadLen;
            if (payloadLen <= effectiveTarget)
            {
                return false;
            }
        }

        targetLen = Math.Min(effectiveTarget, payloadLen);
        clamped = text[..targetLen] + $"\n{ModelCalibratedTokenEstimator.ClampedOutputMarker}{targetLen.ToString("N0", CultureInfo.InvariantCulture)}{ClampedOutputSuffix}";
        return true;
    }

    private static bool TryFindTrailingClampMarker(string text, out int payloadEndIndex)
    {
        payloadEndIndex = text.Length;
        if (!text.EndsWith(ClampedOutputSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        int markerIdx = text.LastIndexOf(ModelCalibratedTokenEstimator.ClampedOutputMarker, StringComparison.Ordinal);
        if (markerIdx < 0)
        {
            return false;
        }

        int countStart = markerIdx + ModelCalibratedTokenEstimator.ClampedOutputMarker.Length;
        int countEnd = text.Length - ClampedOutputSuffix.Length;
        if (countEnd <= countStart)
        {
            return false;
        }

        bool sawDigit = false;
        for (int i = countStart; i < countEnd; i++)
        {
            char c = text[i];
            if (c is >= '0' and <= '9')
            {
                sawDigit = true;
            }
            else if (c != ',')
            {
                return false;
            }
        }

        if (!sawDigit)
        {
            return false;
        }

        payloadEndIndex = markerIdx > 0 && text[markerIdx - 1] == '\n' ? markerIdx - 1 : markerIdx;
        return true;
    }

    private static int AdjustCutPointForToolAtomicity(
        IList<CompactionMessageGroup> groups,
        int cutIndex,
        int anchorEndIndex,
        int firstActiveNonSummaryIndex,
        string checkpointHeader)
    {
        while (cutIndex < groups.Count && ContainsToolResult(groups[cutIndex]))
        {
            int callIndex = -1;
            for (int j = cutIndex - 1; j > anchorEndIndex; j--)
            {
                var candidate = groups[j];
                if (candidate.IsExcluded || IsSummaryGroup(candidate, checkpointHeader)) continue;
                if (candidate.Messages.Any(m => m.Role == ChatRole.Assistant && m.Contents.Any(c => c is FunctionCallContent)))
                {
                    callIndex = j;
                    break;
                }
            }

            if (callIndex > firstActiveNonSummaryIndex)
            {
                cutIndex = callIndex;
                break;
            }
            else
            {
                int nextValidCut = -1;
                for (int j = cutIndex + 1; j < groups.Count; j++)
                {
                    var candidate = groups[j];
                    if (candidate.IsExcluded || IsSummaryGroup(candidate, checkpointHeader)) continue;
                    if (!ContainsToolResult(candidate))
                    {
                        nextValidCut = j;
                        break;
                    }
                }

                if (nextValidCut > firstActiveNonSummaryIndex && nextValidCut < groups.Count)
                {
                    cutIndex = nextValidCut;
                    break;
                }
                else
                {
                    return -1;
                }
            }
        }

        if (cutIndex >= groups.Count || ContainsToolResult(groups[cutIndex]))
        {
            return -1;
        }

        return cutIndex;
    }

    private static void SplitConsecutiveToolCallChain(CompactionMessageIndex index, int groupIndex)
    {
        var originalGroup = index.Groups[groupIndex];
        var messages = originalGroup.Messages.ToList();

        var stepBatches = new List<List<ChatMessage>>();
        var currentBatch = new List<ChatMessage>();
        bool seenToolResultInBatch = false;

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.Assistant && seenToolResultInBatch && currentBatch.Count > 0)
            {
                stepBatches.Add(currentBatch);
                currentBatch = [];
                seenToolResultInBatch = false;
            }

            currentBatch.Add(msg);
            if (msg.Role == ChatRole.Tool || msg.Contents.Any(c => c is FunctionResultContent))
            {
                seenToolResultInBatch = true;
            }
        }

        if (currentBatch.Count > 0)
        {
            stepBatches.Add(currentBatch);
        }

        if (stepBatches.Count <= 1)
        {
            return;
        }

        index.Groups.RemoveAt(groupIndex);
        for (int i = 0; i < stepBatches.Count; i++)
        {
            index.InsertGroup(groupIndex + i, CompactionGroupKind.ToolCall, stepBatches[i], null);
        }
    }

    private void EnforcePostCompactionTokenCeiling(
        IList<CompactionMessageGroup> groups,
        int summaryGroupIndex,
        HeuristicTokenEstimator estimator,
        ILogger logger,
        List<ContentMutation> mutations,
        HashSet<CompactionMessageGroup> mutatedGroups)
    {
        int ceiling = GetEffectiveCompactedCeilingTokens(_options);
        int currentTokens = groups
            .Where(g => !g.IsExcluded)
            .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g)));

        if (currentTokens < ceiling)
        {
            return;
        }

        int[] progressiveCaps = [2000, 1000, 500, 250];
        foreach (var cap in progressiveCaps)
        {
            ClampOversizedToolResults(groups, cap, cap, logger, mutations, mutatedGroups);
            currentTokens = groups
                .Where(g => !g.IsExcluded)
                .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g)));
            if (currentTokens < ceiling)
            {
                return;
            }
        }

        for (int i = summaryGroupIndex + 1; i < groups.Count && currentTokens >= ceiling; i++)
        {
            var group = groups[i];
            if (group.IsExcluded) continue;

            foreach (var msg in group.Messages)
            {
                for (int cIdx = 0; cIdx < msg.Contents.Count; cIdx++)
                {
                    if (msg.Contents[cIdx] is TextContent tc && !string.IsNullOrEmpty(tc.Text) && tc.Text.Length > 1000)
                    {
                        mutations.Add(new ContentMutation(null, tc, null, tc.Text));
                        mutatedGroups.Add(group);
                        tc.Text = ConversationSerializer.TruncateForSummary(tc.Text, 1000);
                    }
                }
            }

            currentTokens = groups
                .Where(g => !g.IsExcluded)
                .Sum(g => CompactionGroupTokenEstimator.EstimateGroupTokens(g, estimator, mutatedGroups.Contains(g)));
        }
    }

    private int EstimateSummarizerOverheadTokens(string? previousSummary, HeuristicTokenEstimator estimator)
    {
        int systemTokens = ModelCalibratedTokenEstimator.EstimateTextTokens(_options.SummarizationSystemPrompt, estimator) + 16;
        int templateTokens = ModelCalibratedTokenEstimator.EstimateTextTokens(
            string.IsNullOrWhiteSpace(previousSummary) ? _options.SummarizationPromptTemplate : _options.UpdateSummarizationPromptTemplate,
            estimator) + 32;
        int prevSummaryTokens = string.IsNullOrWhiteSpace(previousSummary)
            ? 0
            : ModelCalibratedTokenEstimator.EstimateTextTokens(previousSummary, estimator) + 32;
        return systemTokens + templateTokens + prevSummaryTokens;
    }

    private async Task<string> GenerateLlmSummaryAsync(
        string serializedTranscript,
        string? previousSummary,
        CancellationToken cancellationToken)
    {
        var estimator = ResolveTokenEstimator();
        int maxSummarizerTokens = ResolveEffectiveMaxSummarizerInputTokens(_options);

        string effectivePreviousSummary = previousSummary ?? string.Empty;
        int overheadTokens = EstimateSummarizerOverheadTokens(effectivePreviousSummary, estimator);
        if (overheadTokens > maxSummarizerTokens / 2 && !string.IsNullOrWhiteSpace(effectivePreviousSummary))
        {
            int maxPrevSummaryChars = Math.Max(1000, (maxSummarizerTokens / 4) * 2);
            effectivePreviousSummary = ConversationSerializer.TruncateForSummary(effectivePreviousSummary, maxPrevSummaryChars);
            overheadTokens = EstimateSummarizerOverheadTokens(effectivePreviousSummary, estimator);
        }

        int maxTranscriptTokens = Math.Max(512, maxSummarizerTokens - overheadTokens);
        string effectiveTranscript = serializedTranscript;
        if (ModelCalibratedTokenEstimator.EstimateTextTokens(effectiveTranscript, estimator) > maxTranscriptTokens)
        {
            var paragraphs = effectiveTranscript.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
            effectiveTranscript = ConversationSerializer.ElideMiddlePartsToFitTokenBudget(paragraphs, maxTranscriptTokens, estimator);
        }

        string promptText = $"<conversation>\n{effectiveTranscript}\n</conversation>\n\n";
        if (!string.IsNullOrWhiteSpace(effectivePreviousSummary))
        {
            promptText += $"<previous-summary>\n{effectivePreviousSummary}\n</previous-summary>\n\n{_options.UpdateSummarizationPromptTemplate}";
        }
        else
        {
            promptText += _options.SummarizationPromptTemplate;
        }

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, _options.SummarizationSystemPrompt),
            new(ChatRole.User, promptText)
        };

        var chatOptions = new ChatOptions
        {
            ModelId = _options.SummarizerModelId
        };
        _options.ConfigureSummarizerChatOptions?.Invoke(chatOptions);

        ChatResponse response;
        long inferenceStartTicks = Stopwatch.GetTimestamp();
        try
        {
            response = await _summarizerClient!.GetResponseAsync(messages, chatOptions, cancellationToken);
        }
        finally
        {
            long elapsedTicks = Stopwatch.GetTimestamp() - inferenceStartTicks;
            if (elapsedTicks > 0)
            {
                Interlocked.Add(ref _totalSummarizerInferenceDurationTicks, elapsedTicks);
            }
        }

        if (response.Usage != null)
        {
            if (response.Usage.InputTokenCount.HasValue && response.Usage.InputTokenCount.Value > 0)
            {
                Interlocked.Add(ref _totalSummarizerInputTokens, response.Usage.InputTokenCount.Value);
            }
            if (response.Usage.OutputTokenCount.HasValue && response.Usage.OutputTokenCount.Value > 0)
            {
                Interlocked.Add(ref _totalSummarizerOutputTokens, response.Usage.OutputTokenCount.Value);
            }
        }

        if (response.Messages.SelectMany(m => m.Contents).Any(c => c is FunctionCallContent))
        {
            throw new InvalidOperationException("Summarizer attempted to call a tool.");
        }

        var text = response.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("Summarizer returned an empty response.");
        }

        return text;
    }

    private static string GenerateDeterministicSummary(
        IReadOnlyList<ChatMessage> messages,
        string? previousSummary,
        string checkpointHeader)
    {
        var userGoals = messages
            .Where(m => m.Role == ChatRole.User
                     && !string.IsNullOrWhiteSpace(m.Text)
                     && !m.Text.StartsWith(checkpointHeader, StringComparison.OrdinalIgnoreCase))
            .Select(m => ConversationSerializer.TruncateForSummary(m.Text!, MaxDeterministicGoalChars))
            .Take(3)
            .ToList();

        var assistantActions = messages
            .Where(m => m.Role == ChatRole.Assistant)
            .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Select(fc => fc.Name)
            .Distinct()
            .ToList();

        string goalSummary;
        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            var prevGoal = ExtractSection(previousSummary, "## Goal", "## Constraints");
            if (!string.IsNullOrWhiteSpace(prevGoal))
            {
                goalSummary = userGoals.Count > 0 ? $"{prevGoal}\n- Additional goals: {string.Join("; ", userGoals)}" : prevGoal;
            }
            else
            {
                goalSummary = userGoals.Count > 0 ? string.Join("; ", userGoals) : "Continue task implementation and verification.";
            }
        }
        else
        {
            goalSummary = userGoals.Count > 0 ? string.Join("; ", userGoals) : "Continue task implementation and verification.";
        }

        var actionsSummary = assistantActions.Count > 0
            ? string.Join(", ", assistantActions)
            : "Explored workspace and executed planned steps.";

        var doneSection = assistantActions.Count > 0
            ? $"- Executed actions: {actionsSummary}"
            : "- Prior completed actions preserved in checkpoint.";

        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            var prevDone = ExtractSection(previousSummary, "### Done", "### In Progress");
            if (!string.IsNullOrWhiteSpace(prevDone))
            {
                doneSection = $"{prevDone}\n{doneSection}".Trim();
            }
        }

        return $@"## Goal
{goalSummary}

## Constraints & Preferences
- (none)

## Progress
### Done
{doneSection}

### In Progress
- Resuming active execution from checkpoint.

### Blocked
- (none)

## Key Decisions
- **Compacted Context**: History prior to this turn was compacted to preserve context headroom.

## Next Steps
1. Continue executing remaining tool calls and verification.";
    }

    private static string? ExtractSection(string text, string startHeader, string endHeader)
    {
        var startIdx = text.IndexOf(startHeader, StringComparison.OrdinalIgnoreCase);
        if (startIdx < 0) return null;
        startIdx += startHeader.Length;

        var endIdx = text.IndexOf(endHeader, startIdx, StringComparison.OrdinalIgnoreCase);
        var section = endIdx >= 0 ? text[startIdx..endIdx] : text[startIdx..];
        return section.Trim();
    }

    private static string StripCheckpointPreamble(string text, string effectivePreamble, string checkpointHeader)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        // Exact configured preamble prefix match first (preserves custom templates and multi-paragraph preambles verbatim).
        if (!string.IsNullOrEmpty(effectivePreamble))
        {
            if (text.StartsWith(effectivePreamble, StringComparison.OrdinalIgnoreCase))
            {
                return text[effectivePreamble.Length..].Trim();
            }

            var trimmedPreamble = effectivePreamble.TrimEnd();
            if (trimmedPreamble.Length > 0 && text.TrimStart().StartsWith(trimmedPreamble, StringComparison.OrdinalIgnoreCase))
            {
                var trimmedText = text.TrimStart();
                return trimmedText[trimmedPreamble.Length..].Trim();
            }
        }

        // Legacy fallback for checkpoints created with the default preamble format.
        var idx = text.IndexOf(checkpointHeader, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var headerIdx = text.IndexOf("## Goal", idx, StringComparison.OrdinalIgnoreCase);
            if (headerIdx >= 0)
            {
                return text[headerIdx..].Trim();
            }
            var nlIdx = text.IndexOf("\n\n", idx, StringComparison.Ordinal);
            if (nlIdx >= 0)
            {
                return text[(nlIdx + 2)..].Trim();
            }
        }
        return text.Trim();
    }

    /// <summary>
    /// Returns <c>true</c> if the message is a compaction checkpoint summary message,
    /// matching either <see cref="CompactionMessageGroup.SummaryPropertyKey"/> (including JSON-deserialized <see cref="JsonElement"/>)
    /// or <see cref="ConversationSerializer.DefaultCheckpointHeader"/>.
    /// </summary>
    public static bool IsCompactionCheckpointMessage(ChatMessage? message) =>
        IsCompactionCheckpointMessage(message, ConversationSerializer.DefaultCheckpointHeader);

    /// <summary>
    /// Returns <c>true</c> if the message is a compaction checkpoint summary message,
    /// matching either <see cref="CompactionMessageGroup.SummaryPropertyKey"/> (including JSON-deserialized <see cref="JsonElement"/>)
    /// or the configured checkpoint header prefix.
    /// </summary>
    public static bool IsCompactionCheckpointMessage(
        ChatMessage? message,
        string checkpointHeader)
    {
        if (message == null) return false;

        if (message.AdditionalProperties is { } props
            && props.TryGetValue(CompactionMessageGroup.SummaryPropertyKey, out var value)
            && (value is true || value is JsonElement { ValueKind: JsonValueKind.True }))
        {
            return true;
        }

        var effectiveHeader = string.IsNullOrWhiteSpace(checkpointHeader)
            ? ConversationSerializer.DefaultCheckpointHeader
            : checkpointHeader;

        if (!string.IsNullOrWhiteSpace(message.Text)
            && message.Text.TrimStart().StartsWith(effectiveHeader, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (message.Contents != null)
        {
            foreach (var content in message.Contents)
            {
                if (content is TextContent tc
                    && !string.IsNullOrWhiteSpace(tc.Text)
                    && tc.Text.TrimStart().StartsWith(effectiveHeader, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> if the group is a compaction checkpoint summary group, either by <see cref="CompactionGroupKind.Summary"/>
    /// or by containing a checkpoint message matching <see cref="ConversationSerializer.DefaultCheckpointHeader"/>.
    /// </summary>
    public static bool IsSummaryGroup(CompactionMessageGroup group) =>
        IsSummaryGroup(group, ConversationSerializer.DefaultCheckpointHeader);

    /// <summary>
    /// Returns <c>true</c> if the group is a compaction checkpoint summary group, either by <see cref="CompactionGroupKind.Summary"/>
    /// or by containing a checkpoint message after rebuilding an index from flat <see cref="ChatMessage"/> instances.
    /// </summary>
    public static bool IsSummaryGroup(
        CompactionMessageGroup group,
        string checkpointHeader)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Kind == CompactionGroupKind.Summary)
        {
            return true;
        }

        foreach (var message in group.Messages)
        {
            if (IsCompactionCheckpointMessage(message, checkpointHeader))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnforceActiveImageWindowOnGroups(
        IList<CompactionMessageGroup> groups,
        int maxImages,
        Func<string, string>? evictedImageMarkerFormatter,
        ILogger logger,
        HashSet<CompactionMessageGroup> mutatedGroups,
        List<(int GroupIndex, int MessageIndex, int ContentIndex, DataContent Original)> evicted)
    {
        if (maxImages <= 0)
        {
            return;
        }

        var activeImageLocations = new List<(int GroupIndex, int MessageIndex, int ContentIndex, DataContent Content)>();
        for (int gIdx = 0; gIdx < groups.Count; gIdx++)
        {
            var group = groups[gIdx];
            if (group.IsExcluded) continue;

            for (int mIdx = 0; mIdx < group.Messages.Count; mIdx++)
            {
                var contents = group.Messages[mIdx].Contents;
                if (contents == null) continue;

                for (int cIdx = 0; cIdx < contents.Count; cIdx++)
                {
                    if (contents[cIdx] is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
                    {
                        activeImageLocations.Add((gIdx, mIdx, cIdx, dc));
                    }
                }
            }
        }

        int excess = activeImageLocations.Count - maxImages;
        if (excess <= 0)
        {
            return;
        }

        for (int k = 0; k < excess; k++)
        {
            var (gIdx, mIdx, cIdx, dc) = activeImageLocations[k];
            var sourcePath = MultimodalToolInjectionChatClient.ResolveDataContentSourcePath(dc);
            var marker = evictedImageMarkerFormatter?.Invoke(sourcePath)
                ?? VisionDefaults.FormatEvictedImageMarker(sourcePath);
            groups[gIdx].Messages[mIdx].Contents[cIdx] = new TextContent(marker)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [CompactionGroupTokenEstimator.MutatedInPlacePropertyKey] = true
                }
            };
            mutatedGroups.Add(groups[gIdx]);
            evicted.Add((gIdx, mIdx, cIdx, dc));
        }

        logger.LogInformation(
            "Evicted {EvictedCount} oldest image attachment(s) during context compaction to maintain the active window limit of {MaxImages}.",
            excess,
            maxImages);
    }

    /// <summary>
    /// True only for orphan tool results: a group holding results but not the originating call
    /// (call+result groups are atomic and safe to cut at).
    /// </summary>
    private static bool ContainsToolResult(CompactionMessageGroup group) =>
        group.Messages.Any(m => m.Role == ChatRole.Tool || m.Contents.Any(c => c is FunctionResultContent))
        && !group.Messages.Any(m => m.Contents.Any(c => c is FunctionCallContent));
}
