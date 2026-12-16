using System.Buffers.Binary;
using Pmad.AI.Vision;
using Pmad.AI.Vision.ImageSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace Pmad.AI.Vision.ImageSharp.Tests;

public class ImageSharpVisionImageNormalizerTests : IDisposable
{
    private readonly string _tempDir;

    public ImageSharpVisionImageNormalizerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pmad-vision-is-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void WriteSolidPng(string path, int width, int height)
    {
        using var img = new Image<Rgba32>(width, height, new Rgba32(100, 149, 237));
        img.SaveAsPng(path);
    }

    private static byte[] CreateSolidPngBytes(int width, int height)
    {
        using var img = new Image<Rgba32>(width, height, new Rgba32(100, 149, 237));
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static byte[] CreateSolidJpegBytes(int width, int height)
    {
        using var img = new Image<Rgba32>(width, height, new Rgba32(200, 100, 50));
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    [Fact]
    public async Task LoadAndNormalizeAsync_DownscalesOversizedPngAndJpegProportionally()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();
        var bigPngPath = Path.Combine(_tempDir, "oversized.png");
        WriteSolidPng(bigPngPath, 2400, 1200);

        var normalizedPng = await normalizer.LoadAndNormalizeAsync(bigPngPath, "oversized.png");

        Assert.Equal("image/png", normalizedPng.MediaType);
        Assert.Equal(VisionDefaults.MaxVisionImageDimensionPx, normalizedPng.WidthPx);
        Assert.Equal(VisionDefaults.MaxVisionImageDimensionPx / 2, normalizedPng.HeightPx);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(normalizedPng.Bytes), normalizedPng.Sha256);
        Assert.Equal(VisionTokenEstimator.EstimateTokens(normalizedPng.WidthPx, normalizedPng.HeightPx), normalizedPng.EstimatedTokens);

        var bigJpgBytes = CreateSolidJpegBytes(1200, 2400);
        var normalizedJpg = normalizer.NormalizeBytes(bigJpgBytes, ".jpg", "oversized.jpg");

        Assert.Equal("image/jpeg", normalizedJpg.MediaType);
        Assert.Equal(VisionDefaults.MaxVisionImageDimensionPx / 2, normalizedJpg.WidthPx);
        Assert.Equal(VisionDefaults.MaxVisionImageDimensionPx, normalizedJpg.HeightPx);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(normalizedJpg.Bytes), normalizedJpg.Sha256);
    }

    [Fact]
    public void NormalizeBytes_PassesThroughSmallNativePngAndJpegByteIdentical()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();

        var smallPng = CreateSolidPngBytes(320, 240);
        var pngResult = normalizer.NormalizeBytes(smallPng, ".png", "small.png");
        Assert.Same(smallPng, pngResult.Bytes);
        Assert.Equal("image/png", pngResult.MediaType);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(pngResult.Bytes), pngResult.Sha256);

        var smallJpg = CreateSolidJpegBytes(320, 240);
        var jpgResult = normalizer.NormalizeBytes(smallJpg, ".jpg", "small.jpg");
        Assert.Same(smallJpg, jpgResult.Bytes);
        Assert.Equal("image/jpeg", jpgResult.MediaType);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(jpgResult.Bytes), jpgResult.Sha256);
    }

    [Fact]
    public void NormalizeBytes_ConvertsWebpAndGifToPng()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();

        using var img = new Image<Rgba32>(200, 100, new Rgba32(50, 150, 200));

        using var webpStream = new MemoryStream();
        img.Save(webpStream, new WebpEncoder());
        var webpNorm = normalizer.NormalizeBytes(webpStream.ToArray(), ".webp", "pic.webp");
        Assert.Equal("image/png", webpNorm.MediaType);
        Assert.Equal(200, webpNorm.WidthPx);
        Assert.Equal(100, webpNorm.HeightPx);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(webpNorm.Bytes), webpNorm.Sha256);

        using var gifStream = new MemoryStream();
        img.Save(gifStream, new GifEncoder());
        var gifNorm = normalizer.NormalizeBytes(gifStream.ToArray(), ".gif", "pic.gif");
        Assert.Equal("image/png", gifNorm.MediaType);
        Assert.Equal(200, gifNorm.WidthPx);
        Assert.Equal(100, gifNorm.HeightPx);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(gifNorm.Bytes), gifNorm.Sha256);
    }

    [Fact]
    public async Task Normalizer_RejectsDecompressionBombOversizedAndCorruptInputs()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();

        var bombHeaderPng = new byte[32];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(bombHeaderPng, 0);
        "IHDR"u8.CopyTo(bombHeaderPng.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(bombHeaderPng.AsSpan(16), 20_000);
        BinaryPrimitives.WriteUInt32BigEndian(bombHeaderPng.AsSpan(20), 20_000);

        var bombEx = Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(bombHeaderPng, ".png", "bomb.png"));
        Assert.Contains("exceed maximum allowed source dimensions", bombEx.Message);

        var corruptPath = Path.Combine(_tempDir, "corrupt.png");
        await File.WriteAllBytesAsync(corruptPath, "not really a png"u8.ToArray());
        await Assert.ThrowsAsync<VisionImageException>(() =>
            normalizer.LoadAndNormalizeAsync(corruptPath, "corrupt.png"));

        var tooLarge = new byte[VisionDefaults.MaxVisionImageBytes + 1];
        tooLarge[0] = 0x89;
        tooLarge[1] = 0x50;
        tooLarge[2] = 0x4E;
        tooLarge[3] = 0x47;
        Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(tooLarge, ".png", "huge.png"));
    }

    [Fact]
    public async Task LoadAndNormalizeAsync_ExtensionlessHostFileValidatesUsingLogicalSourceExtension()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();
        var extensionlessPath = Path.Combine(_tempDir, "blob-without-ext");
        await File.WriteAllBytesAsync(extensionlessPath, "not actually a png"u8.ToArray());

        await Assert.ThrowsAsync<VisionImageException>(() =>
            normalizer.LoadAndNormalizeAsync(extensionlessPath, "logical-ui.png"));
    }

    [Fact]
    public void TryCreateThumbnailBytes_DownscalesOversizedAndPreservesSmallNativeImage()
    {
        var normalizer = new ImageSharpVisionImageNormalizer();

        var bigBytes = CreateSolidPngBytes(640, 320);
        var thumb = normalizer.TryCreateThumbnailBytes(bigBytes, VisionDefaults.ThumbnailMaxDimensionPx);
        Assert.NotNull(thumb);
        Assert.Equal("image/png", thumb!.Value.MediaType);
        Assert.True(ImageHeaderInspector.TryInspect(thumb.Value.Bytes, out var thumbInfo));
        Assert.Equal(VisionDefaults.ThumbnailMaxDimensionPx, thumbInfo.WidthPx);
        Assert.Equal(64, thumbInfo.HeightPx);

        var smallBytes = CreateSolidPngBytes(64, 64);
        var passThrough = normalizer.TryCreateThumbnailBytes(smallBytes, VisionDefaults.ThumbnailMaxDimensionPx);
        Assert.NotNull(passThrough);
        Assert.Same(smallBytes, passThrough!.Value.Bytes);
    }

    [Fact]
    public void CustomOptions_AreAppliedDuringNormalization()
    {
        var normalizer = new ImageSharpVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxDimensionPx = 400
        });

        var bytes = CreateSolidPngBytes(800, 400);
        var normalized = normalizer.NormalizeBytes(bytes, ".png", "custom.png");

        Assert.Equal(400, normalized.WidthPx);
        Assert.Equal(200, normalized.HeightPx);
    }

    [Fact]
    public void TryCreateThumbnailBytes_RejectsOversizedAndTruncatedCorruptPng()
    {
        var tightNormalizer = new ImageSharpVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxImageBytes = 64
        });
        var smallPng = CreateSolidPngBytes(64, 64);
        Assert.Null(tightNormalizer.TryCreateThumbnailBytes(smallPng));

        var normalizer = new ImageSharpVisionImageNormalizer();
        var truncatedHeaderOnlyPng = new byte[24];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(truncatedHeaderOnlyPng, 0);
        "IHDR"u8.CopyTo(truncatedHeaderOnlyPng.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(truncatedHeaderOnlyPng.AsSpan(16), 64);
        BinaryPrimitives.WriteUInt32BigEndian(truncatedHeaderOnlyPng.AsSpan(20), 64);

        Assert.Null(normalizer.TryCreateThumbnailBytes(truncatedHeaderOnlyPng));
    }

    [Fact]
    public void NormalizeBytes_ThrowsWhenReencodedOutputExceedsMaxImageBytes_AndFormatsSubMbErrors()
    {
        var rng = new Random(42);
        using var img = new Image<Rgba32>(128, 128);
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                img[x, y] = new Rgba32((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
            }
        }

        using var webpStream = new MemoryStream();
        img.Save(webpStream, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = 50 });
        var webpBytes = webpStream.ToArray();

        // Lossy WebP -> lossless PNG conversion expands noisy image beyond MaxImageBytes
        var normalizer = new ImageSharpVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxImageBytes = webpBytes.Length + 10
        });

        var reencodeEx = Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(webpBytes, ".webp", "noisy.webp"));
        Assert.DoesNotContain("of 0 MB", reencodeEx.Message);
        Assert.Contains("exceeds maximum allowed vision image size", reencodeEx.Message);
        Assert.Null(normalizer.TryCreateThumbnailBytes(webpBytes));

        var tinyNormalizer = new ImageSharpVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxImageBytes = 512
        });
        var rawCapEx = Assert.Throws<VisionImageException>(() =>
            tinyNormalizer.NormalizeBytes(new byte[1024], ".png", "submb.png"));
        Assert.DoesNotContain("of 0 MB", rawCapEx.Message);
        Assert.Contains("512 bytes", rawCapEx.Message);
    }

    [Fact]
    public void NormalizeBytes_MultiFrameAnimatedGif_DecodesFirstFrameOnly()
    {
        using var animatedGif = new Image<Rgba32>(64, 64, new Rgba32(255, 0, 0));
        animatedGif.Frames.AddFrame(new Image<Rgba32>(64, 64, new Rgba32(0, 255, 0)).Frames.RootFrame);
        animatedGif.Frames.AddFrame(new Image<Rgba32>(64, 64, new Rgba32(0, 0, 255)).Frames.RootFrame);

        using var ms = new MemoryStream();
        animatedGif.Save(ms, new GifEncoder());

        var normalizer = new ImageSharpVisionImageNormalizer();
        var normalized = normalizer.NormalizeBytes(ms.ToArray(), ".gif", "anim.gif");

        Assert.Equal("image/png", normalized.MediaType);
        Assert.Equal(64, normalized.WidthPx);
        Assert.Equal(64, normalized.HeightPx);
    }
}
