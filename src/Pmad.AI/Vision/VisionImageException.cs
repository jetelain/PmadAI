namespace Pmad.AI.Vision;

/// <summary>
/// Exception thrown when a vision image fails validation, header inspection, size/dimension caps, or decoding.
/// </summary>
public sealed class VisionImageException : Exception
{
    public string SourcePath { get; }

    public VisionImageException(string sourcePath, string message)
        : base(message)
    {
        SourcePath = sourcePath;
    }

    public VisionImageException(string sourcePath, string message, Exception innerException)
        : base(message, innerException)
    {
        SourcePath = sourcePath;
    }
}
