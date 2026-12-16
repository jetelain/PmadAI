using System.Buffers.Binary;
using Microsoft.Extensions.AI;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Vision;

public class VisionTokenEstimatorAndPassThroughTests : IDisposable
{
    private readonly string _tempDir;

    public VisionTokenEstimatorAndPassThroughTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pmad-vision-pt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static byte[] CreateValidPngHeaderBytes(int width, int height)
    {
        var data = new byte[32];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), (uint)height);
        return data;
    }

    [Fact]
    public void EstimateTokens_CalculatesTileCountAndFallsBackOnInvalidDimensions()
    {
        // 512x512 = 1x1 tile => 85 + 170 = 255
        Assert.Equal(255, VisionTokenEstimator.EstimateTokens(512, 512));

        // 1024x513 = 2x2 tiles => 85 + 170 * 4 = 765
        Assert.Equal(765, VisionTokenEstimator.EstimateTokens(1024, 513));

        // Invalid dimensions fall back
        Assert.Equal(VisionDefaults.DefaultFallbackImageTokens, VisionTokenEstimator.EstimateTokens(0, 500));
        Assert.Equal(VisionDefaults.DefaultFallbackImageTokens, VisionTokenEstimator.EstimateTokens(-1, 500));
    }

    [Fact]
    public void EstimateTokens_DataContent_UsesPropertiesFirstThenHeaderThenFallback()
    {
        var fromProps = new DataContent(new byte[] { 1, 2, 3 }, "image/png")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };
        Assert.Equal(255, VisionTokenEstimator.EstimateTokens(fromProps));

        var fromHeader = new DataContent(CreateValidPngHeaderBytes(1024, 513), "image/png");
        Assert.Equal(765, VisionTokenEstimator.EstimateTokens(fromHeader));

        var fallback = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        Assert.Equal(VisionDefaults.DefaultFallbackImageTokens, VisionTokenEstimator.EstimateTokens(fallback));
    }

    [Fact]
    public async Task PassThroughNormalizer_ValidatesAndPassesThroughValidImages()
    {
        var normalizer = new PassThroughVisionImageNormalizer();
        var pngBytes = CreateValidPngHeaderBytes(800, 600);
        var path = Path.Combine(_tempDir, "sample.png");
        await File.WriteAllBytesAsync(path, pngBytes);

        var normalized = await normalizer.LoadAndNormalizeAsync(path, "ui/sample.png");

        Assert.Equal(pngBytes, normalized.Bytes);
        Assert.Same(pngBytes, normalizer.NormalizeBytes(pngBytes, ".png", "ui/sample.png").Bytes);
        Assert.Equal("image/png", normalized.MediaType);
        Assert.Equal(800, normalized.WidthPx);
        Assert.Equal(600, normalized.HeightPx);
        Assert.Equal(VisionDefaults.ComputeSha256Hex(pngBytes), normalized.Sha256);
        Assert.Equal(VisionTokenEstimator.EstimateTokens(800, 600), normalized.EstimatedTokens);

        var dataContent = normalized.ToDataContent("ui/sample.png", "call_1");
        Assert.Equal("sample.png", dataContent.Name);
        Assert.Equal("ui/sample.png", dataContent.AdditionalProperties?[VisionDefaults.PropSourcePath]);
        Assert.Equal("call_1", dataContent.AdditionalProperties?[VisionDefaults.PropCallId]);
    }

    [Fact]
    public async Task PassThroughNormalizer_RejectsMissingOversizedEmptyAndBombImages()
    {
        var normalizer = new PassThroughVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxImageBytes = 1024,
            MaxSourceDimensionPx = 4096,
            MaxSourcePixels = 4_000_000
        });

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            normalizer.LoadAndNormalizeAsync(Path.Combine(_tempDir, "missing.png"), "missing.png"));

        Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(Array.Empty<byte>(), ".png", "empty.png"));

        var tooLarge = new byte[1025];
        Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(tooLarge, ".png", "large.png"));

        var bombPng = CreateValidPngHeaderBytes(5000, 5000);
        var ex = Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(bombPng, ".png", "bomb.png"));
        Assert.Contains("exceed maximum allowed source dimensions", ex.Message);
    }

    [Fact]
    public void EstimateTokens_LargeDimensionsDoNotOverflowToNegative()
    {
        int tokens = VisionTokenEstimator.EstimateTokens(int.MaxValue, int.MaxValue);
        Assert.Equal(int.MaxValue, tokens);

        int unitTileTokens = VisionTokenEstimator.EstimateTokens(int.MaxValue, int.MaxValue, tileSizePx: 1);
        Assert.Equal(int.MaxValue, unitTileTokens);
    }

    [Fact]
    public void EstimateTokens_ThrowsOnNegativeParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionTokenEstimator.EstimateTokens(100, 100, tileSizePx: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionTokenEstimator.EstimateTokens(100, 100, baseTokens: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionTokenEstimator.EstimateTokens(100, 100, tokensPerTile: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionTokenEstimator.EstimateTokens(100, 100, fallbackTokens: -1));
    }

    [Fact]
    public void CalculateDownscaledDimensions_ThrowsOnNonPositiveDimensions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionDefaults.CalculateDownscaledDimensions(0, 100, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionDefaults.CalculateDownscaledDimensions(0, 2000, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionDefaults.CalculateDownscaledDimensions(2000, -5, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => VisionDefaults.CalculateDownscaledDimensions(100, 100, 0));
    }

    [Fact]
    public async Task PassThroughNormalizer_FormatsSubMegabyteLimitsWithoutZeroMb()
    {
        var normalizer = new PassThroughVisionImageNormalizer(new VisionImageNormalizationOptions
        {
            MaxImageBytes = 1024
        });

        var tooLargeBytes = new byte[1536];
        var bytesEx = Assert.Throws<VisionImageException>(() =>
            normalizer.NormalizeBytes(tooLargeBytes, ".png", "small-cap.png"));
        Assert.DoesNotContain("of 0 MB", bytesEx.Message);
        Assert.Contains("1 KB", bytesEx.Message);

        var filePath = Path.Combine(_tempDir, "too-large.png");
        await File.WriteAllBytesAsync(filePath, tooLargeBytes);
        var fileEx = await Assert.ThrowsAsync<VisionImageException>(() =>
            normalizer.LoadAndNormalizeAsync(filePath, "too-large.png"));
        Assert.DoesNotContain("of 0 MB", fileEx.Message);
        Assert.Contains("1 KB", fileEx.Message);
    }
}
