using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;

namespace Pmad.AI.Vision;

/// <summary>
/// Named constants and canonical message/marker formatters for multimodal vision inspection,
/// sliding-window image eviction, token estimation, and transcript summaries.
/// </summary>
public static class VisionDefaults
{
    public const long MaxVisionImageBytes = 10L * 1024 * 1024;
    public const int MaxVisionImageDimensionPx = 1568;
    public const int MaxImagesInActiveWindow = 5;

    public const int MaxSourceImageDimensionPx = 16384;
    public const long MaxSourceImagePixels = 64_000_000L;
    public const int ThumbnailMaxDimensionPx = 128;

    public const int VisionTileSizePx = 512;
    public const int VisionBaseTokens = 85;
    public const int VisionTokensPerTile = 170;
    public const int DefaultFallbackImageTokens = 768;

    public const int DefaultJpegEncodeQuality = 85;
    public const int DefaultThumbnailJpegEncodeQuality = 80;
    public const int Sha256PrefixLength = 12;

    public const string ImageMediaTypePrefix = "image/";
    public const string TopLevelImageMediaType = "image";

    public const string MediaTypePng = "image/png";
    public const string MediaTypeJpeg = "image/jpeg";
    public const string MediaTypeWebp = "image/webp";
    public const string MediaTypeGif = "image/gif";

    public static IReadOnlySet<string> SupportedImageExtensions { get; } =
        FrozenSet.ToFrozenSet([".png", ".jpg", ".jpeg", ".webp", ".gif"], StringComparer.OrdinalIgnoreCase);

    // AdditionalProperties keys attached to DataContent and injected visual ChatMessage instances
    public const string PropSourcePath = "vision.source_path";
    public const string PropSha256 = "vision.sha256";
    public const string PropWidthPx = "vision.width_px";
    public const string PropHeightPx = "vision.height_px";
    public const string PropCallId = "vision.call_id";
    public const string PropIsInjectedVisual = "vision.is_injected_visual";
    public const string PropInjectedCallIds = "vision.injected_call_ids";
    public const string PropNewlyInjectedInMiddleware = "vision.newly_injected_in_middleware";

    public const string DefaultLoadedImageToolResultPrefix = "Loaded image '";
    public const string EvictedImageMarkerPrefix = "[Earlier visual attachment '";

    public static bool IsSupportedImageExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var trimmed = extension.Trim();
        if (!trimmed.StartsWith('.'))
        {
            trimmed = "." + trimmed;
        }

        return SupportedImageExtensions.Contains(trimmed);
    }

    public static (int WidthPx, int HeightPx) CalculateDownscaledDimensions(int widthPx, int heightPx, int maxDimensionPx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        if (maxDimensionPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDimensionPx), "maxDimensionPx must be positive.");
        }

        if (widthPx <= maxDimensionPx && heightPx <= maxDimensionPx)
        {
            return (widthPx, heightPx);
        }

        double scale = Math.Min((double)maxDimensionPx / widthPx, (double)maxDimensionPx / heightPx);
        int targetW = Math.Clamp((int)Math.Round(widthPx * scale), 1, maxDimensionPx);
        int targetH = Math.Clamp((int)Math.Round(heightPx * scale), 1, maxDimensionPx);
        return (targetW, targetH);
    }

    public static string FormatByteSize(long bytes)
    {
        const long OneKilobyte = 1024L;
        const long OneMegabyte = 1024L * 1024;

        if (bytes >= OneMegabyte)
        {
            return bytes % OneMegabyte == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{bytes / OneMegabyte} MB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)OneMegabyte:F1} MB");
        }

        if (bytes >= OneKilobyte)
        {
            return bytes % OneKilobyte == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{bytes / OneKilobyte} KB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)OneKilobyte:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes");
    }

    public static async Task<(byte[] Bytes, string? Extension)> ReadBoundedImageFileAsync(
        string filePath,
        long maxBytes,
        string logicalSourcePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Image file not found: '{logicalSourcePath}'.", filePath);
        }

        byte[] rawBytes;
        await using (var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true))
        {
            if (stream.CanSeek && stream.Length > maxBytes)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Image '{logicalSourcePath}' ({FormatByteSize(stream.Length)}) exceeds maximum allowed vision image size of {FormatByteSize(maxBytes)}.");
            }

            rawBytes = await ReadBoundedImageBytesAsync(stream, maxBytes, logicalSourcePath, cancellationToken).ConfigureAwait(false);
        }

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = Path.GetExtension(logicalSourcePath);
        }

        return (rawBytes, extension);
    }

    public static async Task<byte[]> ReadBoundedImageBytesAsync(
        Stream stream,
        long maxBytes,
        string logicalSourcePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        int capacity = stream.CanSeek && stream.Length > 0 && stream.Length <= Math.Min(maxBytes, Array.MaxLength)
            ? (int)stream.Length
            : 0;
        using var ms = new MemoryStream(capacity);
        var buffer = new byte[81920];
        long totalRead = 0;

        while (true)
        {
            int bytesRead = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
            if (totalRead > maxBytes)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Image '{logicalSourcePath}' ({FormatByteSize(totalRead)}+) exceeds maximum allowed vision image size of {FormatByteSize(maxBytes)}.");
            }

            ms.Write(buffer, 0, bytesRead);
        }

        if (totalRead == 0)
        {
            throw new VisionImageException(logicalSourcePath, $"Image '{logicalSourcePath}' is empty.");
        }

        return ms.ToArray();
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string FormatSha256Prefix(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return "unknown";
        }

        var trimmed = sha256.Trim();
        return trimmed.Length <= Sha256PrefixLength ? trimmed : trimmed[..Sha256PrefixLength];
    }

    public static string FormatEvictedImageMarker(string sourcePath, string? reInvokeHint = null) =>
        !string.IsNullOrWhiteSpace(reInvokeHint)
            ? $"{EvictedImageMarkerPrefix}{sourcePath}' evicted from active image window to preserve context headroom; {reInvokeHint.Trim()}]"
            : $"{EvictedImageMarkerPrefix}{sourcePath}' evicted from active image window to preserve context headroom; re-invoke the inspection tool for \"{sourcePath}\" if needed]";

    public static string FormatVisionDisabledOmittedImageMarker(string sourcePath) =>
        $"[Visual attachment '{sourcePath}' omitted: active model does not support vision]";

    public static string FormatMissingImageMarker(string sourcePath) =>
        $"[Missing visual attachment: '{sourcePath}' — file no longer exists on disk]";

    public static string FormatVisualHeader(string sourcePath, string? callId, int widthPx, int heightPx, string? focusNote = null)
    {
        var header = !string.IsNullOrWhiteSpace(callId)
            ? string.Create(CultureInfo.InvariantCulture, $"[Visual Attachment: {sourcePath} (call_id: {callId}, dimensions: {widthPx}x{heightPx})]")
            : string.Create(CultureInfo.InvariantCulture, $"[Visual Attachment: {sourcePath} ({widthPx}x{heightPx})]");

        return !string.IsNullOrWhiteSpace(focusNote)
            ? $"{header}\nFocus: {focusNote.Trim()}"
            : header;
    }

    public static string FormatLoadedImageToolResult(string sourcePath, int widthPx, int heightPx, string mediaType, int estimatedTokens) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Loaded image '{sourcePath}' ({widthPx}x{heightPx}, {mediaType}, ~{estimatedTokens} vision tokens). Visual content attached in the following user message.");

    public static string FormatTranscriptImageSummary(string mediaType, int? widthPx, int? heightPx, int byteCount, string? sha256)
    {
        var dims = widthPx is > 0 && heightPx is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{widthPx.Value}x{heightPx.Value}")
            : "unknown";
        var effectiveMediaType = string.IsNullOrWhiteSpace(mediaType) ? "image/*" : mediaType;
        var hashPrefix = FormatSha256Prefix(sha256);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"[image: {effectiveMediaType}, {dims}, {byteCount} bytes, sha256:{hashPrefix}]");
    }

    public static string FormatCompactionImagePlaceholder(string sourcePath, int? widthPx, int? heightPx, string mediaType)
    {
        var dims = widthPx is > 0 && heightPx is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{widthPx.Value}x{heightPx.Value}")
            : "unknown";
        var effectiveMediaType = string.IsNullOrWhiteSpace(mediaType) ? "image/*" : mediaType;
        return $"[Visual Attachment: {sourcePath} ({dims}, {effectiveMediaType})]";
    }
}
