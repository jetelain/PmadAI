using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Normalizing <see cref="DelegatingChatClient"/> that extracts provider-specific raw reasoning metadata
/// (via optional <see cref="ReasoningNormalizationOptions"/> hooks, deduplicated against existing
/// <see cref="TextReasoningContent"/>) and routes inline <c>&lt;think&gt;...&lt;/think&gt;</c> blocks—including
/// tags split across streaming chunk boundaries—into <see cref="TextReasoningContent"/> updates.
/// Once structured reasoning is observed on a response or stream, literal <c>&lt;think&gt;</c> tags
/// in visible text are preserved verbatim.
/// </summary>
public sealed class ReasoningNormalizationChatClient : DelegatingChatClient
{
    private readonly ReasoningNormalizationOptions _options;

    /// <summary>
    /// Initializes a new instance of <see cref="ReasoningNormalizationChatClient"/>.
    /// </summary>
    public ReasoningNormalizationChatClient(IChatClient innerClient, ReasoningNormalizationOptions? options = null)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
        _options = options ?? new ReasoningNormalizationOptions();
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false);
        NormalizeResponse(response);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var state = new StreamNormalizationState();
        string? lastModelId = null;
        string? lastResponseId = null;

        await foreach (var update in base.GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            if (update == null)
            {
                continue;
            }

            if (update.Role is { } role && role != ChatRole.Assistant)
            {
                if (!state.HasStructuredReasoning && state.Parser.Flush() is { } pending && !string.IsNullOrEmpty(pending.Text))
                {
                    yield return BuildFlushedUpdate(pending, state, lastModelId, lastResponseId);
                }

                yield return update;
                continue;
            }

            lastModelId = update.ModelId ?? lastModelId;
            lastResponseId = update.ResponseId ?? lastResponseId;

            var normalized = NormalizeUpdate(update, state);
            if (normalized != null)
            {
                yield return normalized;
            }
        }

        if (!state.HasStructuredReasoning && state.Parser.Flush() is { } flushed && !string.IsNullOrEmpty(flushed.Text))
        {
            yield return BuildFlushedUpdate(flushed, state, lastModelId, lastResponseId);
        }
    }

    private static ChatResponseUpdate BuildFlushedUpdate(
        (string Text, bool IsReasoning) flushed,
        StreamNormalizationState state,
        string? lastModelId,
        string? lastResponseId)
    {
        var update = new ChatResponseUpdate
        {
            Role = state.PendingRole ?? ChatRole.Assistant,
            AuthorName = state.PendingAuthorName,
            ModelId = state.PendingModelId ?? lastModelId,
            ResponseId = state.PendingResponseId ?? lastResponseId,
            MessageId = state.PendingMessageId,
            ConversationId = state.PendingConversationId,
            CreatedAt = state.PendingCreatedAt,
            Contents =
            [
                flushed.IsReasoning
                    ? new TextReasoningContent(flushed.Text)
                    : new TextContent(flushed.Text)
            ]
        };
        state.ClearPendingHeader();
        return update;
    }

    private void NormalizeResponse(ChatResponse? response)
    {
        if (response == null)
        {
            return;
        }

        bool hasExistingReasoning = response.Messages != null && response.Messages.Any(HasNonEmptyAssistantReasoningContent);
        if (_options.RawResponseReasoningExtractor != null)
        {
            if (!hasExistingReasoning && response.RawRepresentation != null)
            {
                var responsePatchReasoning = _options.RawResponseReasoningExtractor(response.RawRepresentation);
                if (!string.IsNullOrEmpty(responsePatchReasoning))
                {
                    var firstAssistant = response.Messages?.FirstOrDefault(m => m?.Role == ChatRole.Assistant);
                    if (firstAssistant != null)
                    {
                        PrependReasoning(firstAssistant, responsePatchReasoning);
                    }
                    else if (response.Messages != null && !response.Messages.IsReadOnly)
                    {
                        response.Messages.Add(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(responsePatchReasoning)]));
                    }
                }
            }

            if (response.Messages != null)
            {
                foreach (var message in response.Messages)
                {
                    if (message?.Role != ChatRole.Assistant
                        || message.RawRepresentation == null
                        || HasNonEmptyReasoningContent(message.Contents))
                    {
                        continue;
                    }

                    var msgReasoning = _options.RawResponseReasoningExtractor(message.RawRepresentation);
                    if (!string.IsNullOrEmpty(msgReasoning))
                    {
                        PrependReasoning(message, msgReasoning);
                    }
                }
            }
        }

        if (response.Messages == null || response.Messages.Any(HasNonEmptyAssistantReasoningContent))
        {
            return;
        }

        foreach (var message in response.Messages)
        {
            if (message == null || message.Role != ChatRole.Assistant || message.Contents == null || message.Contents.Count == 0)
            {
                continue;
            }

            if (!message.Contents.Any(c => c is TextContent tc && !string.IsNullOrEmpty(tc.Text)))
            {
                continue;
            }

            var parser = new ThinkTagStreamParser();
            var normalizedContents = new List<AIContent>(message.Contents.Count);
            bool modified = false;
            foreach (var content in message.Contents)
            {
                if (content is TextContent tc && !string.IsNullOrEmpty(tc.Text))
                {
                    var segments = parser.ProcessChunk(tc.Text);
                    if (segments.Count == 1
                        && !segments[0].IsReasoning
                        && segments[0].Text == tc.Text
                        && !parser.HasPending)
                    {
                        normalizedContents.Add(tc);
                    }
                    else
                    {
                        modified = true;
                        AppendSegments(normalizedContents, segments);
                    }
                }
                else
                {
                    if (FlushInto(normalizedContents, parser))
                    {
                        modified = true;
                    }

                    normalizedContents.Add(content);
                }
            }

            if (FlushInto(normalizedContents, parser))
            {
                modified = true;
            }

            if (!modified)
            {
                continue;
            }

            if (message.Contents.IsReadOnly)
            {
                message.Contents = normalizedContents;
            }
            else
            {
                message.Contents.Clear();
                foreach (var item in normalizedContents)
                {
                    message.Contents.Add(item);
                }
            }
        }
    }

    private sealed class StreamNormalizationState
    {
        public ThinkTagStreamParser Parser { get; } = new();
        public bool HasStructuredReasoning { get; private set; }

        public ChatRole? PendingRole { get; private set; }
        public string? PendingAuthorName { get; private set; }
        public string? PendingModelId { get; private set; }
        public string? PendingResponseId { get; private set; }
        public string? PendingMessageId { get; private set; }
        public string? PendingConversationId { get; private set; }
        public DateTimeOffset? PendingCreatedAt { get; private set; }

        public void CaptureDroppedHeader(ChatResponseUpdate update)
        {
            PendingRole ??= update.Role;
            PendingAuthorName ??= update.AuthorName;
            PendingModelId ??= update.ModelId;
            PendingResponseId ??= update.ResponseId;
            PendingMessageId ??= update.MessageId;
            PendingConversationId ??= update.ConversationId;
            PendingCreatedAt ??= update.CreatedAt;
        }

        public bool NeedsHeaderBackfill(ChatResponseUpdate update) =>
            (PendingRole is not null && update.Role is null)
            || (PendingAuthorName is not null && update.AuthorName is null)
            || (PendingModelId is not null && update.ModelId is null)
            || (PendingResponseId is not null && update.ResponseId is null)
            || (PendingMessageId is not null && update.MessageId is null)
            || (PendingConversationId is not null && update.ConversationId is null)
            || (PendingCreatedAt is not null && update.CreatedAt is null);

        public void ClearPendingHeader()
        {
            PendingRole = null;
            PendingAuthorName = null;
            PendingModelId = null;
            PendingResponseId = null;
            PendingMessageId = null;
            PendingConversationId = null;
            PendingCreatedAt = null;
        }

        public bool MarkStructuredReasoningActive(List<AIContent> destination)
        {
            if (HasStructuredReasoning)
            {
                return false;
            }

            HasStructuredReasoning = true;
            return FlushInto(destination, Parser);
        }
    }

    private ChatResponseUpdate? NormalizeUpdate(ChatResponseUpdate update, StreamNormalizationState state)
    {
        if (update.Role is { } role && role != ChatRole.Assistant)
        {
            return update;
        }

        bool updateHasStructuredReasoning = HasNonEmptyReasoningContent(update.Contents);
        string? patchReasoning = null;
        if (!updateHasStructuredReasoning
            && _options.RawStreamUpdateReasoningExtractor != null
            && update.RawRepresentation != null)
        {
            patchReasoning = _options.RawStreamUpdateReasoningExtractor(update.RawRepresentation);
            if (!string.IsNullOrEmpty(patchReasoning))
            {
                updateHasStructuredReasoning = true;
            }
        }

        bool hadPendingBeforeStructured = updateHasStructuredReasoning
            && !state.HasStructuredReasoning
            && state.Parser.HasPending;

        // Fast path A: structured reasoning already active (or just activated with no pending buffer)
        // and no extracted patch reasoning or empty TextContent to strip.
        if ((state.HasStructuredReasoning || (updateHasStructuredReasoning && !hadPendingBeforeStructured))
            && string.IsNullOrEmpty(patchReasoning)
            && update.Contents is { Count: > 0 } fastContents
            && !HasEmptyTextContent(fastContents))
        {
            if (updateHasStructuredReasoning && !state.HasStructuredReasoning)
            {
                state.MarkStructuredReasoningActive([]);
            }

            return ReturnWithHeaderBackfill(update, update.Contents, state);
        }

        // Fast path B: single non-empty TextContent chunk with no structured reasoning or pending tag.
        List<(string Text, bool IsReasoning)>? precomputedSegments = null;
        TextContent? precomputedSource = null;
        if (!updateHasStructuredReasoning
            && !state.HasStructuredReasoning
            && string.IsNullOrEmpty(patchReasoning)
            && !state.Parser.HasPending
            && update.Contents is [TextContent singleText]
            && !string.IsNullOrEmpty(singleText.Text))
        {
            precomputedSegments = state.Parser.ProcessChunk(singleText.Text);
            precomputedSource = singleText;
            if (precomputedSegments.Count == 1
                && !precomputedSegments[0].IsReasoning
                && string.Equals(precomputedSegments[0].Text, singleText.Text, StringComparison.Ordinal)
                && !state.Parser.HasPending)
            {
                return ReturnWithHeaderBackfill(update, update.Contents, state);
            }
        }

        var normalizedContents = new List<AIContent>();
        bool hadTextInput = false;

        if (updateHasStructuredReasoning)
        {
            state.MarkStructuredReasoningActive(normalizedContents);
        }

        if (!string.IsNullOrEmpty(patchReasoning))
        {
            normalizedContents.Add(new TextReasoningContent(patchReasoning));
        }

        if (update.Contents != null && update.Contents.Count > 0)
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent tc)
                {
                    hadTextInput = true;
                    if (!string.IsNullOrEmpty(tc.Text))
                    {
                        if (state.HasStructuredReasoning)
                        {
                            normalizedContents.Add(tc);
                        }
                        else
                        {
                            var segments = ReferenceEquals(tc, precomputedSource) && precomputedSegments != null
                                ? precomputedSegments
                                : state.Parser.ProcessChunk(tc.Text);
                            if (segments.Count == 1
                                && !segments[0].IsReasoning
                                && string.Equals(segments[0].Text, tc.Text, StringComparison.Ordinal)
                                && !state.Parser.HasPending)
                            {
                                normalizedContents.Add(tc);
                            }
                            else
                            {
                                AppendSegments(normalizedContents, segments);
                            }
                        }
                    }
                }
                else if (content is FunctionCallContent)
                {
                    FlushInto(normalizedContents, state.Parser);
                    normalizedContents.Add(content);
                }
                else
                {
                    normalizedContents.Add(content);
                }
            }
        }
        else if (!string.IsNullOrEmpty(update.Text))
        {
            hadTextInput = true;
            if (state.HasStructuredReasoning)
            {
                normalizedContents.Add(new TextContent(update.Text));
            }
            else
            {
                AppendSegments(normalizedContents, state.Parser.ProcessChunk(update.Text));
            }
        }

        if (update.FinishReason != null)
        {
            FlushInto(normalizedContents, state.Parser);
        }

        if (!ShouldEmitNormalizedUpdate(update, normalizedContents, hadTextInput))
        {
            state.CaptureDroppedHeader(update);
            return null;
        }

        var result = new ChatResponseUpdate
        {
            AuthorName = update.AuthorName ?? state.PendingAuthorName,
            Role = update.Role ?? state.PendingRole,
            RawRepresentation = update.RawRepresentation,
            AdditionalProperties = update.AdditionalProperties,
            ResponseId = update.ResponseId ?? state.PendingResponseId,
            MessageId = update.MessageId ?? state.PendingMessageId,
            ConversationId = update.ConversationId ?? state.PendingConversationId,
            CreatedAt = update.CreatedAt ?? state.PendingCreatedAt,
            FinishReason = update.FinishReason,
            ModelId = update.ModelId ?? state.PendingModelId,
            ContinuationToken = update.ContinuationToken,
            Contents = normalizedContents
        };
        state.ClearPendingHeader();
        return result;
    }

    private static ChatResponseUpdate ReturnWithHeaderBackfill(
        ChatResponseUpdate update,
        IList<AIContent> contents,
        StreamNormalizationState state)
    {
        if (!state.NeedsHeaderBackfill(update))
        {
            state.ClearPendingHeader();
            return update;
        }

        var result = new ChatResponseUpdate
        {
            AuthorName = update.AuthorName ?? state.PendingAuthorName,
            Role = update.Role ?? state.PendingRole,
            RawRepresentation = update.RawRepresentation,
            AdditionalProperties = update.AdditionalProperties,
            ResponseId = update.ResponseId ?? state.PendingResponseId,
            MessageId = update.MessageId ?? state.PendingMessageId,
            ConversationId = update.ConversationId ?? state.PendingConversationId,
            CreatedAt = update.CreatedAt ?? state.PendingCreatedAt,
            FinishReason = update.FinishReason,
            ModelId = update.ModelId ?? state.PendingModelId,
            ContinuationToken = update.ContinuationToken,
            Contents = contents
        };
        state.ClearPendingHeader();
        return result;
    }

    private static void PrependReasoning(ChatMessage message, string reasoning)
    {
        var reasoningContent = new TextReasoningContent(reasoning);
        if (message.Contents == null)
        {
            message.Contents = [reasoningContent];
            return;
        }

        if (message.Contents.IsReadOnly)
        {
            var updated = new List<AIContent>(message.Contents.Count + 1) { reasoningContent };
            foreach (var item in message.Contents)
            {
                updated.Add(item);
            }

            message.Contents = updated;
            return;
        }

        message.Contents.Insert(0, reasoningContent);
    }

    private bool ShouldEmitNormalizedUpdate(ChatResponseUpdate originalUpdate, List<AIContent> normalizedContents, bool hadTextInput)
    {
        if (normalizedContents.Count > 0 ||
            !hadTextInput ||
            originalUpdate.FinishReason != null ||
            originalUpdate.ContinuationToken != null ||
            originalUpdate.AdditionalProperties is { Count: > 0 })
        {
            return true;
        }

        if (originalUpdate.RawRepresentation != null
            && _options.PreserveEmptyStreamUpdatePredicate?.Invoke(originalUpdate.RawRepresentation) == true)
        {
            return true;
        }

        return false;
    }

    private static void AppendSegments(List<AIContent> destination, List<(string Text, bool IsReasoning)> segments)
    {
        foreach (var (text, isReasoning) in segments)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            destination.Add(isReasoning ? new TextReasoningContent(text) : new TextContent(text));
        }
    }

    private static bool FlushInto(List<AIContent> destination, ThinkTagStreamParser parser)
    {
        if (parser.Flush() is { } flushed && !string.IsNullOrEmpty(flushed.Text))
        {
            destination.Add(flushed.IsReasoning
                ? new TextReasoningContent(flushed.Text)
                : new TextContent(flushed.Text));
            return true;
        }

        return false;
    }

    private static bool HasEmptyTextContent(IList<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is TextContent tc && string.IsNullOrEmpty(tc.Text))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonEmptyAssistantReasoningContent(ChatMessage? message) =>
        message?.Role == ChatRole.Assistant && HasNonEmptyReasoningContent(message.Contents);

    private static bool HasNonEmptyReasoningContent(IList<AIContent>? contents)
    {
        if (contents == null || contents.Count == 0)
        {
            return false;
        }

        foreach (var content in contents)
        {
            if (content is TextReasoningContent trc
                && (!string.IsNullOrEmpty(trc.Text) || !string.IsNullOrEmpty(trc.ProtectedData)))
            {
                return true;
            }
        }

        return false;
    }
}
