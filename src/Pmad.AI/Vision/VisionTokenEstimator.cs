using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <summary>
/// Deterministic tile-based vision token estimator for image payloads.
/// </summary>
public static class VisionTokenEstimator
{
    public static int EstimateTokens(
        int widthPx,
        int heightPx,
        int tileSizePx = VisionDefaults.VisionTileSizePx,
        int baseTokens = VisionDefaults.VisionBaseTokens,
        int tokensPerTile = VisionDefaults.VisionTokensPerTile,
        int fallbackTokens = VisionDefaults.DefaultFallbackImageTokens)
    {
        if (tileSizePx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tileSizePx), "tileSizePx must be positive.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(baseTokens);
        ArgumentOutOfRangeException.ThrowIfNegative(tokensPerTile);
        ArgumentOutOfRangeException.ThrowIfNegative(fallbackTokens);

        if (widthPx <= 0 || heightPx <= 0)
        {
            return fallbackTokens;
        }

        Int128 tilesX = ((Int128)widthPx + tileSizePx - 1) / tileSizePx;
        Int128 tilesY = ((Int128)heightPx + tileSizePx - 1) / tileSizePx;
        Int128 total = (Int128)baseTokens + ((Int128)tokensPerTile * tilesX * tilesY);
        return total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    public static int EstimateTokens(DataContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var widthPx = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(content, VisionDefaults.PropWidthPx);
        var heightPx = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(content, VisionDefaults.PropHeightPx);

        if (widthPx is > 0 && heightPx is > 0)
        {
            return EstimateTokens(widthPx.Value, heightPx.Value);
        }

        if (!content.Data.IsEmpty && ImageHeaderInspector.TryInspect(content.Data.Span, out var headerInfo))
        {
            return EstimateTokens(headerInfo.WidthPx, headerInfo.HeightPx);
        }

        return VisionDefaults.DefaultFallbackImageTokens;
    }
}
