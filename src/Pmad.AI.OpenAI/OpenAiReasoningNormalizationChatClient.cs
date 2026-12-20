using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Pmad.AI.OpenAI;

/// <summary>
/// Normalizing <see cref="DelegatingChatClient"/> for OpenAI-compatible endpoints that extracts
/// non-standard reasoning metadata (<c>delta.reasoning</c>, <c>delta.reasoning_content</c>,
/// <c>message.reasoning</c>, <c>message.reasoning_content</c>) via <see cref="OpenAiReasoningExtractor"/>
/// into <see cref="TextReasoningContent"/> (deduplicated against existing reasoning content).
/// Inline <c>&lt;think&gt;</c>/<c>&lt;/think&gt;</c> tags are never interpreted; all visible
/// <see cref="TextContent"/> is preserved verbatim.
/// </summary>
public sealed class OpenAiReasoningNormalizationChatClient : DelegatingChatClient
{
    /// <summary>
    /// Initializes a new instance of <see cref="OpenAiReasoningNormalizationChatClient"/>.
    /// </summary>
    public OpenAiReasoningNormalizationChatClient(IChatClient innerClient)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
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

        await foreach (var update in base.GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            if (update == null)
            {
                continue;
            }

            if (update.Role is { } role && role != ChatRole.Assistant)
            {
                if (state.TryTakeFlushableHeaderUpdate() is { } pendingHeaderUpdate)
                {
                    yield return pendingHeaderUpdate;
                }

                state.ResetForNonAssistantBoundary();
                yield return update;
                continue;
            }

            var normalized = NormalizeUpdate(update, state);
            if (normalized != null)
            {
                yield return normalized;
            }
        }

        if (state.TryTakeFlushableHeaderUpdate() is { } trailingHeaderUpdate)
        {
            yield return trailingHeaderUpdate;
        }
    }

    private static void NormalizeResponse(ChatResponse? response)
    {
        if (response == null)
        {
            return;
        }

        bool hasExistingReasoning = response.Messages != null && response.Messages.Any(HasNonEmptyAssistantReasoningContent);
        if (!hasExistingReasoning && response.RawRepresentation != null)
        {
            var responsePatchReasoning = OpenAiReasoningExtractor.TryExtractFromCompletion(response.RawRepresentation);
            if (!string.IsNullOrEmpty(responsePatchReasoning))
            {
                var firstAssistant = response.Messages?.FirstOrDefault(m => m?.Role == ChatRole.Assistant);
                if (firstAssistant != null)
                {
                    PrependReasoning(firstAssistant, responsePatchReasoning);
                }
                else
                {
                    var reasoningMessage = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(responsePatchReasoning)]);
                    if (response.Messages == null)
                    {
                        response.Messages = [reasoningMessage];
                    }
                    else if (response.Messages.IsReadOnly)
                    {
                        var updatedMessages = new List<ChatMessage>(response.Messages.Count + 1);
                        foreach (var existing in response.Messages)
                        {
                            updatedMessages.Add(existing);
                        }

                        updatedMessages.Add(reasoningMessage);
                        response.Messages = updatedMessages;
                    }
                    else
                    {
                        response.Messages.Add(reasoningMessage);
                    }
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

                var msgReasoning = OpenAiReasoningExtractor.TryExtractFromCompletion(message.RawRepresentation);
                if (!string.IsNullOrEmpty(msgReasoning))
                {
                    PrependReasoning(message, msgReasoning);
                }
            }
        }
    }

    private sealed class StreamNormalizationState
    {
        private object? _pendingRawRepresentation;
        private bool _hasEmittedAssistantUpdateInCurrentRun;

        public ChatRole? PendingRole { get; private set; }
        public string? PendingAuthorName { get; private set; }
        public string? PendingModelId { get; private set; }
        public string? PendingResponseId { get; private set; }
        public string? PendingMessageId { get; private set; }
        public string? PendingConversationId { get; private set; }
        public DateTimeOffset? PendingCreatedAt { get; private set; }

        public bool HasPendingHeader =>
            PendingRole is not null
            || PendingAuthorName is not null
            || PendingModelId is not null
            || PendingResponseId is not null
            || PendingMessageId is not null
            || PendingConversationId is not null
            || PendingCreatedAt is not null;

        public void CaptureDroppedHeader(ChatResponseUpdate update)
        {
            PendingRole ??= update.Role;
            PendingAuthorName ??= update.AuthorName;
            PendingModelId ??= update.ModelId;
            PendingResponseId ??= update.ResponseId;
            PendingMessageId ??= update.MessageId;
            PendingConversationId ??= update.ConversationId;
            PendingCreatedAt ??= update.CreatedAt;
            _pendingRawRepresentation ??= update.RawRepresentation;
        }

        public bool NeedsHeaderBackfill(ChatResponseUpdate update) =>
            (PendingRole is not null && update.Role is null)
            || (PendingAuthorName is not null && update.AuthorName is null)
            || (PendingModelId is not null && update.ModelId is null)
            || (PendingResponseId is not null && update.ResponseId is null)
            || (PendingMessageId is not null && update.MessageId is null)
            || (PendingConversationId is not null && update.ConversationId is null)
            || (PendingCreatedAt is not null && update.CreatedAt is null);

        public void MarkAssistantUpdateEmitted()
        {
            ClearPendingHeader();
            _hasEmittedAssistantUpdateInCurrentRun = true;
        }

        public void ResetForNonAssistantBoundary()
        {
            ClearPendingHeader();
            _hasEmittedAssistantUpdateInCurrentRun = false;
        }

        public ChatResponseUpdate? TryTakeFlushableHeaderUpdate()
        {
            if (!HasPendingHeader || _hasEmittedAssistantUpdateInCurrentRun)
            {
                return null;
            }

            var flushed = new ChatResponseUpdate
            {
                AuthorName = PendingAuthorName,
                Role = PendingRole,
                RawRepresentation = _pendingRawRepresentation,
                ResponseId = PendingResponseId,
                MessageId = PendingMessageId,
                ConversationId = PendingConversationId,
                CreatedAt = PendingCreatedAt,
                ModelId = PendingModelId,
                Contents = []
            };
            MarkAssistantUpdateEmitted();
            return flushed;
        }

        public void ClearPendingHeader()
        {
            PendingRole = null;
            PendingAuthorName = null;
            PendingModelId = null;
            PendingResponseId = null;
            PendingMessageId = null;
            PendingConversationId = null;
            PendingCreatedAt = null;
            _pendingRawRepresentation = null;
        }
    }

    private static ChatResponseUpdate? NormalizeUpdate(ChatResponseUpdate update, StreamNormalizationState state)
    {
        bool updateHasStructuredReasoning = HasNonEmptyReasoningContent(update.Contents);
        string? patchReasoning = null;
        if (!updateHasStructuredReasoning && update.RawRepresentation != null)
        {
            patchReasoning = OpenAiReasoningExtractor.TryExtractFromStreamUpdate(update.RawRepresentation);
        }

        // Fast path: no extracted patch reasoning and no droppable empty TextContent to strip.
        if (string.IsNullOrEmpty(patchReasoning)
            && (update.Contents == null || !HasDroppableEmptyTextContent(update.Contents)))
        {
            return ReturnWithHeaderBackfill(update, update.Contents ?? [], state);
        }

        var normalizedContents = new List<AIContent>();
        bool hadTextInput = false;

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
                    if (!IsDroppableEmptyTextContent(tc))
                    {
                        normalizedContents.Add(tc);
                    }
                }
                else
                {
                    normalizedContents.Add(content);
                }
            }
        }

        if (!ShouldEmitNormalizedUpdate(update, normalizedContents, hadTextInput))
        {
            state.CaptureDroppedHeader(update);
            return null;
        }

        return CreateBackfilledUpdate(update, normalizedContents, state);
    }

    private static ChatResponseUpdate ReturnWithHeaderBackfill(
        ChatResponseUpdate update,
        IList<AIContent> contents,
        StreamNormalizationState state)
    {
        if (!state.NeedsHeaderBackfill(update))
        {
            state.MarkAssistantUpdateEmitted();
            return update;
        }

        return CreateBackfilledUpdate(update, contents, state);
    }

    private static ChatResponseUpdate CreateBackfilledUpdate(
        ChatResponseUpdate update,
        IList<AIContent> contents,
        StreamNormalizationState state)
    {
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
        state.MarkAssistantUpdateEmitted();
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

    private static bool ShouldEmitNormalizedUpdate(ChatResponseUpdate originalUpdate, List<AIContent> normalizedContents, bool hadTextInput)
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
            && OpenAiReasoningExtractor.HasNonTextPayload(originalUpdate.RawRepresentation))
        {
            return true;
        }

        return false;
    }

    private static bool HasDroppableEmptyTextContent(IList<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is TextContent tc && IsDroppableEmptyTextContent(tc))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDroppableEmptyTextContent(TextContent tc) =>
        tc.GetType() == typeof(TextContent)
        && string.IsNullOrEmpty(tc.Text)
        && tc.Annotations is not { Count: > 0 }
        && tc.AdditionalProperties is not { Count: > 0 };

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
