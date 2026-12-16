using Pmad.AI.Guardrails;

namespace Pmad.AI.Vision;

/// <summary>
/// Represents a resolved image source returned by <see cref="IVisionImageSourceResolver"/>,
/// backed either by a file path on disk or in-memory raw bytes.
/// </summary>
public sealed record ResolvedVisionImageSource(
    string LogicalSourcePath,
    string? FilePath,
    byte[]? RawBytes,
    string? Extension)
{
    public static ResolvedVisionImageSource FromFile(string filePath, string? logicalSourcePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var effectiveLogicalPath = string.IsNullOrWhiteSpace(logicalSourcePath)
            ? filePath
            : logicalSourcePath;

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = Path.GetExtension(effectiveLogicalPath);
        }

        return new ResolvedVisionImageSource(
            LogicalSourcePath: effectiveLogicalPath,
            FilePath: filePath,
            RawBytes: null,
            Extension: extension);
    }

    public static ResolvedVisionImageSource FromBytes(
        byte[] rawBytes,
        string logicalSourcePath,
        string? extension = null)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalSourcePath);

        var effectiveExtension = !string.IsNullOrWhiteSpace(extension)
            ? extension
            : Path.GetExtension(logicalSourcePath);

        return new ResolvedVisionImageSource(
            LogicalSourcePath: logicalSourcePath,
            FilePath: null,
            RawBytes: rawBytes,
            Extension: effectiveExtension);
    }
}

/// <summary>
/// Resolves a tool-requested image path or identifier to a validated local file or byte buffer.
/// </summary>
public interface IVisionImageSourceResolver
{
    /// <summary>
    /// Resolves <paramref name="requestedPath"/> to a <see cref="ResolvedVisionImageSource"/>,
    /// returning <see langword="null"/> if the target image does not exist.
    /// Implementations should throw <see cref="UnauthorizedAccessException"/> or <see cref="VisionImageException"/>
    /// when access or validation is denied.
    /// </summary>
    Task<ResolvedVisionImageSource?> ResolveAsync(
        string requestedPath,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IVisionImageSourceResolver"/> confined strictly to a workspace root directory,
/// blocking path traversal and sibling-prefix escapes.
/// </summary>
public sealed class WorkspaceVisionImageSourceResolver : IVisionImageSourceResolver
{
    private readonly string _workspaceRoot;

    public WorkspaceVisionImageSourceResolver(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (workspaceRoot.Contains('\0'))
        {
            throw new ArgumentException($"Invalid path '{workspaceRoot}': path contains a null character.", nameof(workspaceRoot));
        }

        _workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
    }

    public Task<ResolvedVisionImageSource?> ResolveAsync(
        string requestedPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedPath);
        cancellationToken.ThrowIfCancellationRequested();

        string canonicalTarget;
        try
        {
            canonicalTarget = WorkspacePathGuard.ResolveConfinedPath(_workspaceRoot, requestedPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new VisionImageException(
                requestedPath,
                $"Invalid image path '{requestedPath}': {ex.Message}",
                ex);
        }

        if (!File.Exists(canonicalTarget))
        {
            return Task.FromResult<ResolvedVisionImageSource?>(null);
        }

        return Task.FromResult<ResolvedVisionImageSource?>(
            ResolvedVisionImageSource.FromFile(canonicalTarget, requestedPath));
    }
}
