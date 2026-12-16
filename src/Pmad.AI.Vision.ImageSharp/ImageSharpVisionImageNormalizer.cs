using System.Globalization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;

namespace Pmad.AI.Vision.ImageSharp;

/// <summary>
/// Validates, downscales (max <see cref="VisionImageNormalizationOptions.MaxDimensionPx"/> per side, aspect-preserving),
/// and normalizes image binaries using <see cref="SixLabors.ImageSharp"/> and <see cref="ImageHeaderInspector"/>.
/// </summary>
public sealed class ImageSharpVisionImageNormalizer : IVisionImageNormalizer
{
    private static readonly DecoderOptions SingleFrameDecoderOptions = new() { MaxFrames = 1 };
    private readonly VisionImageNormalizationOptions _options;

    public ImageSharpVisionImageNormalizer()
        : this(new VisionImageNormalizationOptions())
    {
    }

    public ImageSharpVisionImageNormalizer(VisionImageNormalizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = new VisionImageNormalizationOptions
        {
            MaxImageBytes = options.MaxImageBytes,
            MaxDimensionPx = options.MaxDimensionPx,
            MaxSourceDimensionPx = options.MaxSourceDimensionPx,
            MaxSourcePixels = options.MaxSourcePixels,
            JpegEncodeQuality = options.JpegEncodeQuality,
            ThumbnailJpegEncodeQuality = options.ThumbnailJpegEncodeQuality
        };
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
                    $"Image '{logicalSourcePath}' ({FormatByteSize(stream.Length)}) exceeds maximum allowed vision image size of {FormatByteSize(_options.MaxImageBytes)}.");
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
                $"Image '{logicalSourcePath}' ({FormatByteSize(rawBytes.Length)}) exceeds maximum allowed vision image size of {FormatByteSize(_options.MaxImageBytes)}.");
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

        try
        {
            using var image = Image.Load(SingleFrameDecoderOptions, rawBytes);
            if (image.Width <= 0 || image.Height <= 0)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Image '{logicalSourcePath}' could not be decoded cleanly.");
            }

            if (_options.ExceedsMaxSourceBounds(image.Width, image.Height))
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Image '{logicalSourcePath}' decoded dimensions ({image.Width}x{image.Height}) exceed maximum allowed source dimensions ({_options.MaxSourceDimensionPx}px / {_options.MaxSourcePixels:N0} pixels)."));
            }

            bool needsResize = image.Width > _options.MaxDimensionPx
                || image.Height > _options.MaxDimensionPx;
            bool isNativeVisionFormat = IsNativeVisionFormat(headerInfo.MediaType);

            if (!needsResize && isNativeVisionFormat)
            {
                return new NormalizedVisionImage(
                    Bytes: rawBytes,
                    MediaType: headerInfo.MediaType,
                    WidthPx: image.Width,
                    HeightPx: image.Height,
                    Sha256: VisionDefaults.ComputeSha256Hex(rawBytes),
                    EstimatedTokens: VisionTokenEstimator.EstimateTokens(image.Width, image.Height));
            }

            var (outputBytes, outputMediaType, outWidth, outHeight) = ResizeAndEncode(
                image,
                headerInfo.MediaType,
                _options.MaxDimensionPx,
                _options.JpegEncodeQuality);

            if (outputBytes.Length == 0)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Image '{logicalSourcePath}' could not be normalized or encoded cleanly.");
            }

            if (outputBytes.Length > _options.MaxImageBytes)
            {
                throw new VisionImageException(
                    logicalSourcePath,
                    $"Normalized image '{logicalSourcePath}' ({FormatByteSize(outputBytes.Length)}) exceeds maximum allowed vision image size of {FormatByteSize(_options.MaxImageBytes)}.");
            }

            return new NormalizedVisionImage(
                Bytes: outputBytes,
                MediaType: outputMediaType,
                WidthPx: outWidth,
                HeightPx: outHeight,
                Sha256: VisionDefaults.ComputeSha256Hex(outputBytes),
                EstimatedTokens: VisionTokenEstimator.EstimateTokens(outWidth, outHeight));
        }
        catch (VisionImageException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ImageFormatException or ImageProcessingException or InvalidDataException or EndOfStreamException or NotSupportedException)
        {
            throw new VisionImageException(
                logicalSourcePath,
                $"Image '{logicalSourcePath}' could not be decoded cleanly ({ex.Message}).",
                ex);
        }
    }

    /// <summary>
    /// Creates a compact UI thumbnail (max <paramref name="maxDimensionPx"/> per side) when the raw bytes
    /// represent a valid non-bomb image, returning <see langword="null"/> if decoding or validation fails.
    /// </summary>
    public (byte[] Bytes, string MediaType)? TryCreateThumbnailBytes(
        byte[] rawBytes,
        int maxDimensionPx = VisionDefaults.ThumbnailMaxDimensionPx)
    {
        if (rawBytes == null ||
            rawBytes.Length == 0 ||
            rawBytes.Length > _options.MaxImageBytes ||
            maxDimensionPx <= 0)
        {
            return null;
        }

        if (!ImageHeaderInspector.TryInspect(rawBytes, out var headerInfo) ||
            _options.ExceedsMaxSourceBounds(headerInfo.WidthPx, headerInfo.HeightPx))
        {
            return null;
        }

        bool isNativeVisionFormat = IsNativeVisionFormat(headerInfo.MediaType);

        try
        {
            using var image = Image.Load(SingleFrameDecoderOptions, rawBytes);
            if (image.Width <= 0 || image.Height <= 0 ||
                _options.ExceedsMaxSourceBounds(image.Width, image.Height))
            {
                return null;
            }

            if (image.Width <= maxDimensionPx &&
                image.Height <= maxDimensionPx &&
                isNativeVisionFormat)
            {
                return (rawBytes, headerInfo.MediaType);
            }

            var (outputBytes, outputMediaType, _, _) = ResizeAndEncode(
                image,
                headerInfo.MediaType,
                maxDimensionPx,
                _options.ThumbnailJpegEncodeQuality);

            return outputBytes.Length > 0 && outputBytes.Length <= _options.MaxImageBytes ? (outputBytes, outputMediaType) : null;
        }
        catch (Exception ex) when (ex is ImageFormatException or ImageProcessingException or InvalidDataException or EndOfStreamException or NotSupportedException)
        {
            return null;
        }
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

    private static string FormatByteSize(long bytes)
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

    private static (byte[] Bytes, string MediaType, int WidthPx, int HeightPx) ResizeAndEncode(
        Image image,
        string sourceMediaType,
        int maxDimensionPx,
        int jpegQuality)
    {
        if (image.Width > maxDimensionPx || image.Height > maxDimensionPx)
        {
            var (targetW, targetH) = VisionDefaults.CalculateDownscaledDimensions(image.Width, image.Height, maxDimensionPx);
            image.Mutate(ctx => ctx.Resize(new ResizeOptions
            {
                Size = new Size(targetW, targetH),
                Mode = ResizeMode.Max
            }));
        }

        using var outputStream = new MemoryStream();
        string outputMediaType;
        if (string.Equals(sourceMediaType, VisionDefaults.MediaTypeJpeg, StringComparison.OrdinalIgnoreCase))
        {
            image.SaveAsJpeg(outputStream, new JpegEncoder { Quality = jpegQuality });
            outputMediaType = VisionDefaults.MediaTypeJpeg;
        }
        else
        {
            image.SaveAsPng(outputStream, new PngEncoder());
            outputMediaType = VisionDefaults.MediaTypePng;
        }

        return (outputStream.ToArray(), outputMediaType, image.Width, image.Height);
    }

    private static bool IsNativeVisionFormat(string mediaType) =>
        string.Equals(mediaType, VisionDefaults.MediaTypePng, StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, VisionDefaults.MediaTypeJpeg, StringComparison.OrdinalIgnoreCase);
}
