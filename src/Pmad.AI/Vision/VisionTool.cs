using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <summary>
/// Native AOT-safe <see cref="AIFunction"/> for inspecting workspace or resolved images,
/// supporting both zero-KV-loss in-loop injection (via <see cref="IMultimodalAttachmentQueue"/>)
/// and delegated fallback vision inspection (via a separate <see cref="IChatClient"/>).
/// </summary>
public sealed class VisionTool : AIFunction
{
    private readonly IVisionImageSourceResolver _sourceResolver;
    private readonly IMultimodalAttachmentQueue? _attachmentQueue;
    private readonly IChatClient? _fallbackVisionClient;
    private readonly IVisionImageNormalizer _normalizer;
    private readonly VisionToolOptions _options;
    private readonly JsonElement _jsonSchema;

    /// <summary>
    /// Initializes a <see cref="VisionTool"/> operating in zero-KV-loss in-loop mode,
    /// staging normalized images into <paramref name="attachmentQueue"/> for injection by <see cref="MultimodalToolInjectionChatClient"/>.
    /// </summary>
    public VisionTool(
        IVisionImageSourceResolver sourceResolver,
        IMultimodalAttachmentQueue attachmentQueue,
        IVisionImageNormalizer? normalizer = null,
        VisionToolOptions? options = null)
    {
        _sourceResolver = sourceResolver ?? throw new ArgumentNullException(nameof(sourceResolver));
        _attachmentQueue = attachmentQueue ?? throw new ArgumentNullException(nameof(attachmentQueue));
        _normalizer = normalizer ?? new PassThroughVisionImageNormalizer();
        var rawOptions = options ?? new VisionToolOptions();
        rawOptions.Validate();
        _options = rawOptions.Clone();
        _jsonSchema = BuildJsonSchema(_options);
    }

    /// <summary>
    /// Initializes a <see cref="VisionTool"/> operating in delegated fallback mode for text-only primary models,
    /// dispatching normalized images to <paramref name="fallbackVisionClient"/>.
    /// </summary>
    public VisionTool(
        IVisionImageSourceResolver sourceResolver,
        IChatClient fallbackVisionClient,
        IVisionImageNormalizer? normalizer = null,
        VisionToolOptions? options = null)
    {
        _sourceResolver = sourceResolver ?? throw new ArgumentNullException(nameof(sourceResolver));
        _fallbackVisionClient = fallbackVisionClient ?? throw new ArgumentNullException(nameof(fallbackVisionClient));
        _normalizer = normalizer ?? new PassThroughVisionImageNormalizer();
        var rawOptions = options ?? new VisionToolOptions();
        rawOptions.Validate();
        _options = rawOptions.Clone();
        _jsonSchema = BuildJsonSchema(_options);
    }

    public override string Name => _options.ToolName;

    public override string Description => _options.ToolDescription;

    public override JsonElement JsonSchema => _jsonSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var requestedPath = ExtractStringArgument(arguments, _options.PathParameterName);
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return $"Error: Parameter '{_options.PathParameterName}' is required.";
        }

        string? question = _options.IncludeQuestionParameter
            ? ExtractStringArgument(arguments, _options.QuestionParameterName)
            : null;

        return await InspectAsync(requestedPath, question, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves, validates/normalizes, and either stages the image in-loop or delegates analysis to the fallback vision client.
    /// Returns actionable <c>"Error: ..."</c> strings for expected operational failures so tool invocation middleware does not mask them.
    /// </summary>
    public async Task<string> InspectAsync(
        string requestedPath,
        string? question = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            return $"Error: Parameter '{_options.PathParameterName}' is required.";
        }

        ResolvedVisionImageSource? source;
        NormalizedVisionImage normalized;
        try
        {
            source = await _sourceResolver.ResolveAsync(requestedPath, cancellationToken).ConfigureAwait(false);
            if (source is null)
            {
                return $"Error: Image '{requestedPath}' not found.";
            }

            if (source.RawBytes is not null)
            {
                normalized = _normalizer.NormalizeBytes(source.RawBytes, source.Extension, source.LogicalSourcePath);
            }
            else if (!string.IsNullOrWhiteSpace(source.FilePath))
            {
                normalized = await _normalizer.LoadAndNormalizeAsync(source.FilePath, source.LogicalSourcePath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new VisionImageException(
                    source.LogicalSourcePath,
                    $"Resolved image source '{source.LogicalSourcePath}' has neither a file path nor raw bytes.");
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException or VisionImageException or IOException)
        {
            return $"Error: {ex.Message}";
        }

        if (_attachmentQueue is not null)
        {
            var callId = FunctionInvokingChatClient.CurrentContext?.CallContent?.CallId;
            _attachmentQueue.Stage(normalized.ToStagedVisualContent(
                source.LogicalSourcePath,
                callId,
                focusNote: question));

            return _options.LoadedToolResultFormatter != null
                ? _options.LoadedToolResultFormatter(normalized, source.LogicalSourcePath)
                : VisionDefaults.FormatLoadedImageToolResult(
                    source.LogicalSourcePath,
                    normalized.WidthPx,
                    normalized.HeightPx,
                    normalized.MediaType,
                    normalized.EstimatedTokens);
        }

        if (_fallbackVisionClient is not null)
        {
            var prompt = string.IsNullOrWhiteSpace(question)
                ? _options.DefaultDelegatedPrompt
                : question.Trim();

            var message = new ChatMessage(ChatRole.User,
            [
                new TextContent(prompt),
                normalized.ToDataContent(source.LogicalSourcePath)
            ]);

            try
            {
                var response = await _fallbackVisionClient
                    .GetResponseAsync([message], cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(response.Text)
                    ? "(no visual analysis returned)"
                    : response.Text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return $"Error during vision analysis: {ex.Message}";
            }
        }

        throw new InvalidOperationException("VisionTool has neither an attachment queue nor a fallback vision client configured.");
    }

    private static string? ExtractStringArgument(AIFunctionArguments? arguments, string parameterName)
    {
        if (arguments is null)
        {
            return null;
        }

        object? raw = null;
        if (!arguments.TryGetValue(parameterName, out raw))
        {
            foreach (var kvp in arguments)
            {
                if (string.Equals(kvp.Key, parameterName, StringComparison.OrdinalIgnoreCase))
                {
                    raw = kvp.Value;
                    break;
                }
            }
        }

        return raw switch
        {
            string s => s,
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
            JsonElement je when je.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => raw?.ToString()
        };
    }

    private static JsonElement BuildJsonSchema(VisionToolOptions options)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");

            writer.WriteStartObject("properties");

            writer.WriteStartObject(options.PathParameterName);
            writer.WriteString("type", "string");
            writer.WriteString("description", options.PathParameterDescription);
            writer.WriteEndObject();

            if (options.IncludeQuestionParameter)
            {
                writer.WriteStartObject(options.QuestionParameterName);
                writer.WriteString("type", "string");
                writer.WriteString("description", options.QuestionParameterDescription);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            writer.WriteStartArray("required");
            writer.WriteStringValue(options.PathParameterName);
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }
}
