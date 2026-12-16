using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <summary>
/// Delegating chat client that materializes staged images from tool calls deterministically in a synthetic
/// <see cref="ChatRole.User"/> message immediately following each contiguous <see cref="ChatRole.Tool"/> run,
/// preserving KV-cache prefix stability across turns and enforcing a sliding-window active image cap.
/// </summary>
public sealed class MultimodalToolInjectionChatClient : DelegatingChatClient
{
    private readonly IMultimodalAttachmentQueue _queue;
    private readonly MultimodalToolInjectionOptions _options;

    public MultimodalToolInjectionChatClient(IChatClient innerClient, IMultimodalAttachmentQueue queue)
        : this(innerClient, queue, new MultimodalToolInjectionOptions())
    {
    }

    public MultimodalToolInjectionChatClient(
        IChatClient innerClient,
        IMultimodalAttachmentQueue queue,
        MultimodalToolInjectionOptions options)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options.Clone();
    }

    public override object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null)
        {
            if (serviceType == typeof(MultimodalToolInjectionChatClient))
            {
                return this;
            }

            if (serviceType == typeof(IMultimodalAttachmentQueue))
            {
                return _queue;
            }
        }

        return base.GetService(serviceType, serviceKey);
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var prepared = TransformMessages(messages, _queue, _options, markNewlyInjected: true);
        return base.GetResponseAsync(prepared, options, cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = TransformMessages(messages, _queue, _options, markNewlyInjected: true);
        await foreach (var update in base.GetStreamingResponseAsync(prepared, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>
    /// Materializes staged visuals immediately after their enclosing contiguous <see cref="ChatRole.Tool"/> run
    /// (grouping parallel tool results into one combined <see cref="ChatRole.User"/> message),
    /// then enforces the active sliding-window image limit.
    /// </summary>
    public static List<ChatMessage> TransformMessages(
        IEnumerable<ChatMessage> sourceMessages,
        IMultimodalAttachmentQueue queue,
        MultimodalToolInjectionOptions? options = null,
        bool markNewlyInjected = false)
    {
        ArgumentNullException.ThrowIfNull(sourceMessages);
        ArgumentNullException.ThrowIfNull(queue);

        var effectiveOptions = options ?? new MultimodalToolInjectionOptions();
        effectiveOptions.Validate();

        var messages = sourceMessages as IList<ChatMessage> ?? sourceMessages.ToList();
        var output = new List<ChatMessage>(messages.Count);

        int i = 0;
        while (i < messages.Count)
        {
            var current = StripNewlyInjectedPropertyIfPresent(messages[i]);
            if (current.Role != ChatRole.Tool)
            {
                output.Add(current);
                i++;
                continue;
            }

            int runEnd = i;
            var runToolResults = new List<(string? CallId, string? ResultText)>();
            while (runEnd < messages.Count && messages[runEnd].Role == ChatRole.Tool)
            {
                var toolMsg = StripNewlyInjectedPropertyIfPresent(messages[runEnd]);
                output.Add(toolMsg);

                if (toolMsg.Contents != null)
                {
                    foreach (var frc in toolMsg.Contents.OfType<FunctionResultContent>())
                    {
                        runToolResults.Add((frc.CallId, frc.Result?.ToString()));
                    }
                }

                runEnd++;
            }

            IReadOnlyList<StagedVisualContent> stagedVisuals;
            if (runEnd < messages.Count && IsInjectedVisualMessage(messages[runEnd]))
            {
                CollectMessageVisualIdentity(messages[runEnd], out var presentCallIds, out var presentSourcePaths);
                var uncoveredResults = new List<(string? CallId, string? ResultText)>();
                foreach (var (callId, resultText) in runToolResults)
                {
                    if (!string.IsNullOrWhiteSpace(callId))
                    {
                        if (!presentCallIds.Contains(callId))
                        {
                            uncoveredResults.Add((callId, resultText));
                        }
                    }
                    else
                    {
                        bool isCoveredUnkeyed = presentSourcePaths.Count > 0 &&
                            ((!string.IsNullOrWhiteSpace(resultText) &&
                              presentSourcePaths.Any(p => resultText.Contains(p, StringComparison.OrdinalIgnoreCase))) ||
                             string.IsNullOrWhiteSpace(resultText) ||
                             !resultText.Contains('\''));
                        if (!isCoveredUnkeyed)
                        {
                            uncoveredResults.Add((callId, resultText));
                        }
                    }
                }

                if (uncoveredResults.Count == 0)
                {
                    i = runEnd;
                    continue;
                }

                var uncoveredVisuals = queue.ResolveForToolRun(uncoveredResults);
                if (uncoveredVisuals.Count == 0)
                {
                    i = runEnd;
                    continue;
                }

                if (uncoveredResults.Count == runToolResults.Count)
                {
                    stagedVisuals = uncoveredVisuals;
                }
                else
                {
                    var combinedVisuals = queue.ResolveForToolRun(runToolResults).ToList();
                    foreach (var uncoveredVisual in uncoveredVisuals)
                    {
                        if (!combinedVisuals.Any(v => ReferenceEquals(v, uncoveredVisual)))
                        {
                            combinedVisuals.Add(uncoveredVisual);
                        }
                    }

                    stagedVisuals = combinedVisuals;
                }
            }
            else
            {
                stagedVisuals = queue.ResolveForToolRun(runToolResults);
            }

            if (stagedVisuals.Count > 0)
            {
                bool alreadyFollowedByVisualUser = runEnd < messages.Count &&
                    IsMatchingPairedVisualUserMessage(messages[runEnd], stagedVisuals);

                if (!alreadyFollowedByVisualUser)
                {
                    output.Add(BuildInjectedVisualUserMessage(stagedVisuals, effectiveOptions, markNewlyInjected));
                }
            }

            i = runEnd;
        }

        EnforceActiveImageWindow(output, effectiveOptions.MaxImagesInActiveWindow, effectiveOptions.EvictedImageMarkerFormatter);
        return output;
    }

    /// <summary>
    /// Enforces a sliding window of at most <paramref name="maxImages"/> live visual <see cref="DataContent"/> items
    /// across <paramref name="messages"/> (chronologically oldest evicted first with a clean text marker).
    /// Returns the number of evicted images.
    /// </summary>
    public static int EnforceActiveImageWindow(
        IList<ChatMessage> messages,
        int maxImages = VisionDefaults.MaxImagesInActiveWindow,
        Func<string, string>? evictedMarkerFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxImages);
        if (messages.Count == 0)
        {
            return 0;
        }

        var imageLocations = CollectImageLocations(messages);
        int excess = imageLocations.Count - maxImages;
        if (excess <= 0)
        {
            return 0;
        }

        var formatter = evictedMarkerFormatter ?? (path => VisionDefaults.FormatEvictedImageMarker(path));
        return ReplaceImageDataContents(
            messages,
            imageLocations.GetRange(0, excess),
            formatter);
    }

    /// <summary>
    /// Replaces all live visual <see cref="DataContent"/> payloads in <paramref name="messages"/>
    /// with deterministic omitted-image text markers so text-only models never receive binary image content
    /// (without mutating the original <see cref="ChatMessage"/> instances).
    /// Returns the number of omitted images.
    /// </summary>
    public static int StripImagesForTextOnlyModel(
        IList<ChatMessage> messages,
        Func<string, string>? omittedMarkerFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            return 0;
        }

        var imageLocations = CollectImageLocations(messages);
        if (imageLocations.Count == 0)
        {
            return 0;
        }

        var formatter = omittedMarkerFormatter ?? VisionDefaults.FormatVisionDisabledOmittedImageMarker;
        return ReplaceImageDataContents(
            messages,
            imageLocations,
            formatter);
    }

    public static bool IsInjectedVisualMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return HasTrueProperty(message.AdditionalProperties, VisionDefaults.PropIsInjectedVisual);
    }

    public static bool IsNewlyInjectedInMiddleware(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return HasTrueProperty(message.AdditionalProperties, VisionDefaults.PropNewlyInjectedInMiddleware);
    }

    public static int CountNewlyInjectedMessages(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        int count = 0;
        foreach (var msg in messages)
        {
            if (IsNewlyInjectedInMiddleware(msg))
            {
                count++;
            }
        }
        return count;
    }

    public static string ResolveDataContentSourcePath(DataContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.AdditionalProperties != null &&
            content.AdditionalProperties.TryGetValue(VisionDefaults.PropSourcePath, out var rawPath))
        {
            var str = ExtractString(rawPath);
            if (!string.IsNullOrWhiteSpace(str))
            {
                return str;
            }
        }

        return !string.IsNullOrWhiteSpace(content.Name) ? content.Name : "image";
    }

    public static int? ResolveDataContentIntProperty(DataContent content, string key)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.AdditionalProperties == null || !content.AdditionalProperties.TryGetValue(key, out var raw))
        {
            return null;
        }

        return raw switch
        {
            int iv => iv,
            long lv when lv <= int.MaxValue && lv >= int.MinValue => (int)lv,
            JsonElement je when je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var parsed) => parsed,
            _ => null
        };
    }

    public static string? ResolveDataContentStringProperty(DataContent content, string key)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.AdditionalProperties == null || !content.AdditionalProperties.TryGetValue(key, out var raw))
        {
            return null;
        }

        return ExtractString(raw);
    }

    public static string FormatDataContentSummary(DataContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var widthPx = ResolveDataContentIntProperty(content, VisionDefaults.PropWidthPx);
        var heightPx = ResolveDataContentIntProperty(content, VisionDefaults.PropHeightPx);
        var sha256 = ResolveDataContentStringProperty(content, VisionDefaults.PropSha256);
        var mediaType = content.MediaType;

        if ((widthPx is null or <= 0 || heightPx is null or <= 0 || string.IsNullOrWhiteSpace(mediaType)) &&
            !content.Data.IsEmpty &&
            ImageHeaderInspector.TryInspect(content.Data.Span, out var headerInfo))
        {
            if (widthPx is null or <= 0)
            {
                widthPx = headerInfo.WidthPx;
            }

            if (heightPx is null or <= 0)
            {
                heightPx = headerInfo.HeightPx;
            }

            if (string.IsNullOrWhiteSpace(mediaType))
            {
                mediaType = headerInfo.MediaType;
            }
        }

        if (string.IsNullOrWhiteSpace(sha256) && !content.Data.IsEmpty)
        {
            sha256 = VisionDefaults.ComputeSha256Hex(content.Data.Span);
        }

        return VisionDefaults.FormatTranscriptImageSummary(
            mediaType ?? "image/*",
            widthPx,
            heightPx,
            content.Data.Length,
            sha256);
    }

    internal static string FormatUserMessageContentWithImageSummaries(ChatMessage msg)
    {
        if (msg.Contents == null || msg.Contents.Count == 0)
        {
            return msg.Text ?? string.Empty;
        }

        bool hasImage = false;
        foreach (var content in msg.Contents)
        {
            if (content is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
            {
                hasImage = true;
                break;
            }
        }

        if (!hasImage)
        {
            return msg.Text ?? string.Empty;
        }

        var parts = new List<string>();
        var textBuffer = new StringBuilder();
        foreach (var content in msg.Contents)
        {
            if (content is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
            {
                if (textBuffer.Length > 0)
                {
                    parts.Add(textBuffer.ToString());
                    textBuffer.Clear();
                }

                parts.Add(FormatDataContentSummary(dc));
            }
            else if (content is TextContent tc && !string.IsNullOrEmpty(tc.Text))
            {
                textBuffer.Append(tc.Text);
            }
        }

        if (textBuffer.Length > 0)
        {
            parts.Add(textBuffer.ToString());
        }

        return string.Join("\n", parts);
    }

    private static List<(int MessageIndex, int ContentIndex, DataContent Content)> CollectImageLocations(IList<ChatMessage> messages)
    {
        var imageLocations = new List<(int MessageIndex, int ContentIndex, DataContent Content)>();
        for (int mIdx = 0; mIdx < messages.Count; mIdx++)
        {
            var contents = messages[mIdx].Contents;
            if (contents == null) continue;

            for (int cIdx = 0; cIdx < contents.Count; cIdx++)
            {
                if (contents[cIdx] is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
                {
                    imageLocations.Add((mIdx, cIdx, dc));
                }
            }
        }

        return imageLocations;
    }

    private static int ReplaceImageDataContents(
        IList<ChatMessage> messages,
        IReadOnlyList<(int MessageIndex, int ContentIndex, DataContent Content)> targets,
        Func<string, string> formatMarker)
    {
        var mutatedContentsByMessage = new Dictionary<int, List<AIContent>>();
        foreach (var (mIdx, cIdx, dc) in targets)
        {
            if (!mutatedContentsByMessage.TryGetValue(mIdx, out var clonedContents))
            {
                var orig = messages[mIdx];
                clonedContents = orig.Contents.ToList();
                mutatedContentsByMessage[mIdx] = clonedContents;

                var replacementMsg = new ChatMessage(orig.Role, clonedContents)
                {
                    AuthorName = orig.AuthorName,
                    MessageId = orig.MessageId,
                    CreatedAt = orig.CreatedAt
                };
                if (orig.AdditionalProperties != null)
                {
                    replacementMsg.AdditionalProperties = new AdditionalPropertiesDictionary(orig.AdditionalProperties);
                }

                messages[mIdx] = replacementMsg;
            }

            var sourcePath = ResolveDataContentSourcePath(dc);
            clonedContents[cIdx] = new TextContent(formatMarker(sourcePath));
        }

        return targets.Count;
    }

    private static bool HasTrueProperty(AdditionalPropertiesDictionary? props, string key) =>
        props != null &&
        props.TryGetValue(key, out var raw) &&
        (raw is true || (raw is JsonElement je && je.ValueKind == JsonValueKind.True));

    private static string? ExtractString(object? raw) => raw switch
    {
        string s => s,
        JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
        JsonElement je when je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => raw?.ToString()
    };

    private static ChatMessage BuildInjectedVisualUserMessage(
        IReadOnlyList<StagedVisualContent> stagedVisuals,
        MultimodalToolInjectionOptions options,
        bool markNewlyInjected)
    {
        var contents = new List<AIContent>(stagedVisuals.Count * 2);
        var callIds = new List<string>(stagedVisuals.Count);

        foreach (var visual in stagedVisuals)
        {
            var headerText = options.VisualHeaderFormatter != null
                ? options.VisualHeaderFormatter(visual)
                : VisionDefaults.FormatVisualHeader(visual.SourcePath, visual.CallId, visual.WidthPx, visual.HeightPx, visual.FocusNote);

            contents.Add(new TextContent(headerText));
            contents.Add(visual.ToDataContent());
            callIds.Add(!string.IsNullOrWhiteSpace(visual.CallId) ? visual.CallId : visual.SourcePath);
        }

        var props = new AdditionalPropertiesDictionary
        {
            [VisionDefaults.PropIsInjectedVisual] = true,
            [VisionDefaults.PropInjectedCallIds] = callIds.ToArray()
        };

        if (markNewlyInjected)
        {
            props[VisionDefaults.PropNewlyInjectedInMiddleware] = true;
        }

        return new ChatMessage(ChatRole.User, contents)
        {
            AdditionalProperties = props
        };
    }

    private static ChatMessage StripNewlyInjectedPropertyIfPresent(ChatMessage message)
    {
        if (message.AdditionalProperties == null ||
            !message.AdditionalProperties.ContainsKey(VisionDefaults.PropNewlyInjectedInMiddleware))
        {
            return message;
        }

        var props = new AdditionalPropertiesDictionary(message.AdditionalProperties);
        props.Remove(VisionDefaults.PropNewlyInjectedInMiddleware);
        return new ChatMessage(message.Role, message.Contents.ToList())
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            AdditionalProperties = props
        };
    }

    internal static void CollectInjectedCallIds(AdditionalPropertiesDictionary? props, HashSet<string> target)
    {
        if (props == null || !props.TryGetValue(VisionDefaults.PropInjectedCallIds, out var rawIds))
        {
            return;
        }

        if (rawIds is IEnumerable<string> cidList)
        {
            foreach (var cid in cidList)
            {
                if (!string.IsNullOrWhiteSpace(cid))
                {
                    target.Add(cid);
                }
            }
        }
        else if (rawIds is JsonElement jeIds && jeIds.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in jeIds.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                {
                    target.Add(el.GetString()!);
                }
            }
        }
    }

    private static bool CollectMessageVisualIdentity(
        ChatMessage message,
        out HashSet<string> presentCallIds,
        out HashSet<string> presentSourcePaths)
    {
        presentCallIds = new HashSet<string>(StringComparer.Ordinal);
        presentSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        CollectInjectedCallIds(message.AdditionalProperties, presentCallIds);
        CollectInjectedCallIds(message.AdditionalProperties, presentSourcePaths);

        bool hasLiveImage = false;
        if (message.Contents != null)
        {
            foreach (var content in message.Contents)
            {
                if (content is DataContent dc && dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
                {
                    hasLiveImage = true;
                    var sp = ResolveDataContentSourcePath(dc);
                    if (!string.IsNullOrWhiteSpace(sp)) presentSourcePaths.Add(sp);
                    var cid = ResolveDataContentStringProperty(dc, VisionDefaults.PropCallId);
                    if (!string.IsNullOrWhiteSpace(cid)) presentCallIds.Add(cid);
                }
            }
        }

        return hasLiveImage;
    }

    private static bool IsMatchingPairedVisualUserMessage(
        ChatMessage nextMessage,
        IReadOnlyList<StagedVisualContent> stagedVisuals)
    {
        if (nextMessage.Role != ChatRole.User || nextMessage.Contents == null)
        {
            return false;
        }

        bool hasInjectedMarkerProp = HasTrueProperty(nextMessage.AdditionalProperties, VisionDefaults.PropIsInjectedVisual);
        bool hasVisualContent = CollectMessageVisualIdentity(
            nextMessage,
            out var presentCallIds,
            out var presentSourcePaths);

        foreach (var content in nextMessage.Contents)
        {
            if (content is TextContent tc && !string.IsNullOrWhiteSpace(tc.Text) &&
                     (tc.Text.Contains("[Visual Attachment:", StringComparison.Ordinal) ||
                      tc.Text.Contains("[Visual attachment '", StringComparison.Ordinal) ||
                      tc.Text.Contains(VisionDefaults.EvictedImageMarkerPrefix, StringComparison.Ordinal) ||
                      tc.Text.Contains("[Missing visual attachment:", StringComparison.Ordinal)))
            {
                hasVisualContent = true;
                foreach (var v in stagedVisuals)
                {
                    if (!string.IsNullOrWhiteSpace(v.CallId) && tc.Text.Contains(v.CallId, StringComparison.Ordinal))
                    {
                        presentCallIds.Add(v.CallId);
                    }

                    if (tc.Text.Contains(v.SourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        presentSourcePaths.Add(v.SourcePath);
                    }
                }
            }
        }

        if (!hasInjectedMarkerProp && !hasVisualContent)
        {
            return false;
        }

        return stagedVisuals.All(v =>
            !string.IsNullOrWhiteSpace(v.CallId)
                ? presentCallIds.Contains(v.CallId) || (presentCallIds.Count == 0 && presentSourcePaths.Contains(v.SourcePath))
                : presentSourcePaths.Contains(v.SourcePath));
    }
}
