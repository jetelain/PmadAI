namespace Pmad.AI.Vision;

/// <summary>
/// Configuration options for <see cref="MultimodalToolInjectionChatClient"/>.
/// </summary>
public sealed class MultimodalToolInjectionOptions
{
    /// <summary>
    /// Maximum number of live visual <see cref="Microsoft.Extensions.AI.DataContent"/> payloads retained in the active window.
    /// Oldest images beyond this cap are replaced with deterministic eviction markers.
    /// </summary>
    public int MaxImagesInActiveWindow { get; set; } = VisionDefaults.MaxImagesInActiveWindow;

    /// <summary>
    /// Optional custom formatter for the text header injected before each <see cref="Microsoft.Extensions.AI.DataContent"/>.
    /// </summary>
    public Func<StagedVisualContent, string>? VisualHeaderFormatter { get; set; }

    /// <summary>
    /// Optional custom formatter for evicted image placeholder markers (receives the image source path).
    /// </summary>
    public Func<string, string>? EvictedImageMarkerFormatter { get; set; }

    public void Validate()
    {
        if (MaxImagesInActiveWindow <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxImagesInActiveWindow), "MaxImagesInActiveWindow must be positive.");
        }
    }

    internal MultimodalToolInjectionOptions Clone() => new()
    {
        MaxImagesInActiveWindow = MaxImagesInActiveWindow,
        VisualHeaderFormatter = VisualHeaderFormatter,
        EvictedImageMarkerFormatter = EvictedImageMarkerFormatter
    };
}
