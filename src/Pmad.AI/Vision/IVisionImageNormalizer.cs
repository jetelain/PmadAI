using System.Globalization;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <summary>
/// Normalized image binary ready for multimodal vision LLM dispatch.
/// </summary>
public sealed record NormalizedVisionImage(
    byte[] Bytes,
    string MediaType,
    int WidthPx,
    int HeightPx,
    string Sha256,
    int EstimatedTokens)
{
    public DataContent ToDataContent(string logicalSourcePath, string? callId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);

        var props = new AdditionalPropertiesDictionary
        {
            [VisionDefaults.PropSourcePath] = logicalSourcePath,
            [VisionDefaults.PropSha256] = Sha256,
            [VisionDefaults.PropWidthPx] = WidthPx,
            [VisionDefaults.PropHeightPx] = HeightPx
        };

        if (!string.IsNullOrWhiteSpace(callId))
        {
            props[VisionDefaults.PropCallId] = callId;
        }

        return new DataContent(Bytes, MediaType)
        {
            Name = Path.GetFileName(logicalSourcePath),
            AdditionalProperties = props
        };
    }

    public StagedVisualContent ToStagedVisualContent(string logicalSourcePath, string? callId = null, string? focusNote = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);

        return new StagedVisualContent(
            CallId: callId,
            SourcePath: logicalSourcePath,
            MediaType: MediaType,
            WidthPx: WidthPx,
            HeightPx: HeightPx,
            Sha256: Sha256,
            EstimatedTokens: EstimatedTokens,
            Data: Bytes,
            FocusNote: focusNote);
    }
}

/// <summary>
/// Configuration options for <see cref="IVisionImageNormalizer"/> implementations.
/// </summary>
public sealed class VisionImageNormalizationOptions
{
    public long MaxImageBytes { get; set; } = VisionDefaults.MaxVisionImageBytes;
    public int MaxDimensionPx { get; set; } = VisionDefaults.MaxVisionImageDimensionPx;
    public int MaxSourceDimensionPx { get; set; } = VisionDefaults.MaxSourceImageDimensionPx;
    public long MaxSourcePixels { get; set; } = VisionDefaults.MaxSourceImagePixels;
    public int JpegEncodeQuality { get; set; } = VisionDefaults.DefaultJpegEncodeQuality;
    public int ThumbnailJpegEncodeQuality { get; set; } = VisionDefaults.DefaultThumbnailJpegEncodeQuality;

    public void Validate()
    {
        if (MaxImageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxImageBytes), "MaxImageBytes must be positive.");
        }

        if (MaxDimensionPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDimensionPx), "MaxDimensionPx must be positive.");
        }

        if (MaxSourceDimensionPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSourceDimensionPx), "MaxSourceDimensionPx must be positive.");
        }

        if (MaxSourcePixels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSourcePixels), "MaxSourcePixels must be positive.");
        }

        if (JpegEncodeQuality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(JpegEncodeQuality), "JpegEncodeQuality must be between 1 and 100.");
        }

        if (ThumbnailJpegEncodeQuality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(ThumbnailJpegEncodeQuality), "ThumbnailJpegEncodeQuality must be between 1 and 100.");
        }
    }

    public bool ExceedsMaxSourceBounds(int widthPx, int heightPx) =>
        widthPx > MaxSourceDimensionPx
        || heightPx > MaxSourceDimensionPx
        || (long)widthPx * heightPx > MaxSourcePixels;

    internal VisionImageNormalizationOptions Clone() => new()
    {
        MaxImageBytes = MaxImageBytes,
        MaxDimensionPx = MaxDimensionPx,
        MaxSourceDimensionPx = MaxSourceDimensionPx,
        MaxSourcePixels = MaxSourcePixels,
        JpegEncodeQuality = JpegEncodeQuality,
        ThumbnailJpegEncodeQuality = ThumbnailJpegEncodeQuality
    };
}

/// <summary>
/// Validates and normalizes image binaries for multimodal vision LLM dispatch.
/// </summary>
public interface IVisionImageNormalizer
{
    Task<NormalizedVisionImage> LoadAndNormalizeAsync(
        string filePath,
        string logicalSourcePath,
        CancellationToken cancellationToken = default);

    NormalizedVisionImage NormalizeBytes(
        byte[] rawBytes,
        string? extension,
        string logicalSourcePath);
}

/// <summary>
/// Zero-dependency <see cref="IVisionImageNormalizer"/> that validates magic bytes, size caps,
/// and decompression-bomb dimension bounds via <see cref="ImageHeaderInspector"/> without re-encoding.
/// </summary>
public sealed class PassThroughVisionImageNormalizer : IVisionImageNormalizer
{
    private readonly VisionImageNormalizationOptions _options;

    public PassThroughVisionImageNormalizer()
        : this(new VisionImageNormalizationOptions())
    {
    }

    public PassThroughVisionImageNormalizer(VisionImageNormalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options.Clone();
    }

    public async Task<NormalizedVisionImage> LoadAndNormalizeAsync(
        string filePath,
        string logicalSourcePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);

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
            if (stream.CanSeek && stream.Length > _options.MaxImageBytes)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Image '{logicalSourcePath}' ({VisionDefaults.FormatByteSize(stream.Length)}) exceeds maximum allowed vision image size of {VisionDefaults.FormatByteSize(_options.MaxImageBytes)}.");
            }

            rawBytes = await ReadBoundedBytesAsync(stream, _options.MaxImageBytes, logicalSourcePath, cancellationToken).ConfigureAwait(false);
        }

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = Path.GetExtension(logicalSourcePath);
        }

        return NormalizeBytes(rawBytes, extension, logicalSourcePath);
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        Stream stream,
        long maxBytes,
        string logicalSourcePath,
        CancellationToken cancellationToken)
    {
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
                    $"Image '{logicalSourcePath}' ({VisionDefaults.FormatByteSize(totalRead)}+) exceeds maximum allowed vision image size of {VisionDefaults.FormatByteSize(maxBytes)}.");
            }

            ms.Write(buffer, 0, bytesRead);
        }

        if (totalRead == 0)
        {
            throw new VisionImageException(logicalSourcePath, $"Image '{logicalSourcePath}' is empty.");
        }

        return ms.ToArray();
    }

    public NormalizedVisionImage NormalizeBytes(
        byte[] rawBytes,
        string? extension,
        string logicalSourcePath)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);

        if (rawBytes.Length == 0)
        {
            throw new VisionImageException(logicalSourcePath, $"Image '{logicalSourcePath}' is empty.");
        }

        if (rawBytes.Length > _options.MaxImageBytes)
        {
            throw new VisionImageException(
                logicalSourcePath,
                $"Image '{logicalSourcePath}' ({VisionDefaults.FormatByteSize(rawBytes.Length)}) exceeds maximum allowed vision image size of {VisionDefaults.FormatByteSize(_options.MaxImageBytes)}.");
        }

        ImageHeaderInfo headerInfo;
        var trimmedExt = extension?.Trim() ?? string.Empty;
        if (VisionDefaults.IsSupportedImageExtension(trimmedExt))
        {
            headerInfo = ImageHeaderInspector.Inspect(rawBytes, trimmedExt, logicalSourcePath);
        }
        else if (!ImageHeaderInspector.TryInspect(rawBytes, out headerInfo))
        {
            throw new VisionImageException(
                logicalSourcePath,
                $"File '{logicalSourcePath}' does not contain a valid PNG, JPEG, WebP, or GIF image header.");
        }

        if (_options.ExceedsMaxSourceBounds(headerInfo.WidthPx, headerInfo.HeightPx))
        {
            throw new VisionImageException(
                logicalSourcePath,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Image '{logicalSourcePath}' dimensions ({headerInfo.WidthPx}x{headerInfo.HeightPx}) exceed maximum allowed source dimensions ({_options.MaxSourceDimensionPx}px / {_options.MaxSourcePixels:N0} pixels)."));
        }

        var sha256 = VisionDefaults.ComputeSha256Hex(rawBytes);
        var estimatedTokens = VisionTokenEstimator.EstimateTokens(headerInfo.WidthPx, headerInfo.HeightPx);

        return new NormalizedVisionImage(
            Bytes: rawBytes,
            MediaType: headerInfo.MediaType,
            WidthPx: headerInfo.WidthPx,
            HeightPx: headerInfo.HeightPx,
            Sha256: sha256,
            EstimatedTokens: estimatedTokens);
    }
}
