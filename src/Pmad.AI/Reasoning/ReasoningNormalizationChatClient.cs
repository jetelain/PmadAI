using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Reasoning;

/// <summary>
/// Normalizing <see cref="DelegatingChatClient"/> that extracts provider-specific raw reasoning metadata
/// (via optional <see cref="ReasoningNormalizationOptions"/> hooks, deduplicated against existing
/// <see cref="TextReasoningContent"/>) without interpreting inline <c>&lt;think&gt;</c>/<c>&lt;/think&gt;</c> tags.
/// All visible <see cref="TextContent"/>—including literal <c>&lt;think&gt;</c>/<c>&lt;/think&gt;</c> tags—is preserved verbatim.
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

        await foreach (var update in base.GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            if (update == null)
            {
                continue;
            }

            if (update.Role is { } role && role != ChatRole.Assistant)
            {
                yield return update;
                continue;
            }

            var normalized = NormalizeUpdate(update, state);
            if (normalized != null)
            {
                yield return normalized;
            }
        }
    }

    private void NormalizeResponse(ChatResponse? response)
    {
        if (response == null || _options.RawResponseReasoningExtractor == null)
        {
            return;
        }

        bool hasExistingReasoning = response.Messages != null && response.Messages.Any(HasNonEmptyAssistantReasoningContent);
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

    private sealed class StreamNormalizationState
    {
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
        }

        // Fast path: no extracted patch reasoning and no empty TextContent to strip.
        if (string.IsNullOrEmpty(patchReasoning)
            && (update.Contents == null || !HasEmptyTextContent(update.Contents)))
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
                    if (!string.IsNullOrEmpty(tc.Text))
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
        else if (!string.IsNullOrEmpty(update.Text))
        {
            hadTextInput = true;
            normalizedContents.Add(new TextContent(update.Text));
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
