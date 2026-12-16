namespace Pmad.AI.Vision;

/// <summary>
/// Configuration options for <see cref="VisionTool"/>.
/// </summary>
public sealed class VisionToolOptions
{
    public string ToolName { get; set; } = "vision";

    public string ToolDescription { get; set; } =
        "Inspects an image file (PNG, JPEG, WebP, GIF) and attaches it for visual analysis.";

    public string PathParameterName { get; set; } = "path";

    public string PathParameterDescription { get; set; } =
        "Relative path or identifier of the image to inspect.";

    public bool IncludeQuestionParameter { get; set; } = true;

    public string QuestionParameterName { get; set; } = "question";

    public string QuestionParameterDescription { get; set; } =
        "Optional specific question or focus for inspecting the image.";

    public string DefaultDelegatedPrompt { get; set; } =
        "Describe this image in detail, focusing on relevant visual elements, text, layout, and quality.";

    public Func<NormalizedVisionImage, string, string>? LoadedToolResultFormatter { get; set; }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ToolName))
        {
            throw new ArgumentException("ToolName must not be empty.", nameof(ToolName));
        }

        if (string.IsNullOrWhiteSpace(ToolDescription))
        {
            throw new ArgumentException("ToolDescription must not be empty.", nameof(ToolDescription));
        }

        if (string.IsNullOrWhiteSpace(PathParameterName))
        {
            throw new ArgumentException("PathParameterName must not be empty.", nameof(PathParameterName));
        }

        if (IncludeQuestionParameter)
        {
            if (string.IsNullOrWhiteSpace(QuestionParameterName))
            {
                throw new ArgumentException("QuestionParameterName must not be empty when IncludeQuestionParameter is true.", nameof(QuestionParameterName));
            }

            if (string.Equals(PathParameterName.Trim(), QuestionParameterName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("PathParameterName and QuestionParameterName must be distinct.");
            }
        }

        if (string.IsNullOrWhiteSpace(DefaultDelegatedPrompt))
        {
            throw new ArgumentException("DefaultDelegatedPrompt must not be empty.", nameof(DefaultDelegatedPrompt));
        }
    }

    internal VisionToolOptions Clone() => new()
    {
        ToolName = ToolName.Trim(),
        ToolDescription = ToolDescription,
        PathParameterName = PathParameterName.Trim(),
        PathParameterDescription = PathParameterDescription ?? string.Empty,
        IncludeQuestionParameter = IncludeQuestionParameter,
        QuestionParameterName = QuestionParameterName?.Trim() ?? string.Empty,
        QuestionParameterDescription = QuestionParameterDescription ?? string.Empty,
        DefaultDelegatedPrompt = DefaultDelegatedPrompt,
        LoadedToolResultFormatter = LoadedToolResultFormatter
    };
}
