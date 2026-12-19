using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// <see cref="DelegatingChatClient"/> middleware that applies default <see cref="ReasoningOptions"/>,
/// gates <see cref="ChatOptions.Reasoning"/> on model capability, suppresses unsupported <c>Temperature</c>,
/// and delegates provider-specific reasoning parameters without mutating the caller's <see cref="ChatOptions"/>.
/// </summary>
public sealed class ReasoningOptionsChatClient : DelegatingChatClient
{
    private readonly ReasoningOptionsMiddlewareOptions _options;

    /// <summary>
    /// Initializes a new instance of <see cref="ReasoningOptionsChatClient"/>.
    /// </summary>
    public ReasoningOptionsChatClient(IChatClient innerClient, ReasoningOptionsMiddlewareOptions? options = null)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
        _options = options ?? new ReasoningOptionsMiddlewareOptions();
    }

    /// <inheritdoc />
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = PrepareOptions(options);
        return base.GetResponseAsync(chatMessages, effectiveOptions, cancellationToken);
    }

    /// <inheritdoc />
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveOptions = PrepareOptions(options);
        return base.GetStreamingResponseAsync(chatMessages, effectiveOptions, cancellationToken);
    }

    private ChatOptions? PrepareOptions(ChatOptions? options)
    {
        var effectiveModelId = ResolveEffectiveModelId(options);
        var requestedEffort = options?.Reasoning?.Effort ?? _options.DefaultEffort;
        var supportsReasoning = _options.SupportsReasoning
            ?? ReasoningModelClassifier.IsReasoningModelName(effectiveModelId);

        bool shouldClearReasoning = !_options.PopulateChatOptionsReasoning
            || (_options.GateReasoningOnCapability && (!supportsReasoning || requestedEffort == ReasoningEffort.None));

        var effectiveEffort = shouldClearReasoning ? null : requestedEffort;
        if (effectiveEffort.HasValue && _options.NormalizeEffortForOpenAi && effectiveEffort.Value == ReasoningEffort.ExtraHigh)
        {
            effectiveEffort = ReasoningEffort.High;
        }

        bool isProviderHookManaged = !_options.PopulateChatOptionsReasoning && _options.ConfigureProviderOptions is not null;
        var activeEffortForTemp = ((!isProviderHookManaged && _options.GateReasoningOnCapability && !supportsReasoning)
            || requestedEffort == ReasoningEffort.None)
            ? null
            : requestedEffort;

        bool needsTemperatureSuppression = _options.SuppressUnsupportedTemperature
            && options?.Temperature is not null
            && ReasoningModelClassifier.ShouldSuppressTemperature(
                effectiveModelId,
                activeEffortForTemp,
                _options.SupportsReasoning);

        bool needsReasoningUpdate = shouldClearReasoning
            ? options?.Reasoning is not null
            : (effectiveEffort.HasValue && options?.Reasoning?.Effort != effectiveEffort.Value);

        bool needsProviderHook = _options.ConfigureProviderOptions is not null;

        if (!needsTemperatureSuppression && !needsReasoningUpdate && !needsProviderHook)
        {
            return options;
        }

        var cloned = options?.Clone() ?? new ChatOptions();

        if (shouldClearReasoning)
        {
            cloned.Reasoning = null;
        }
        else if (effectiveEffort.HasValue)
        {
            cloned.Reasoning = new ReasoningOptions
            {
                Effort = effectiveEffort.Value,
                Output = cloned.Reasoning?.Output
            };
        }

        if (needsTemperatureSuppression)
        {
            cloned.Temperature = null;
        }

        _options.ConfigureProviderOptions?.Invoke(cloned, requestedEffort, effectiveModelId);
        return cloned;
    }

    private string? ResolveEffectiveModelId(ChatOptions? options)
    {
        if (!string.IsNullOrWhiteSpace(options?.ModelId))
        {
            return options.ModelId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_options.ModelId))
        {
            return _options.ModelId.Trim();
        }

        var defaultModelId = InnerClient.GetService<ChatClientMetadata>()?.DefaultModelId;
        return string.IsNullOrWhiteSpace(defaultModelId) ? null : defaultModelId.Trim();
    }
}
