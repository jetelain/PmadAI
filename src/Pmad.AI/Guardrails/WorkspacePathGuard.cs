namespace Pmad.AI.Guardrails;

/// <summary>
/// Workspace path confinement and canonical symbolic-link/junction resolution helpers
/// for safely validating file read and write targets within a workspace root directory.
/// </summary>
public static class WorkspacePathGuard
{
    /// <summary>
    /// Default maximum depth for recursive symbolic link and NTFS junction resolution.
    /// </summary>
    public const int DefaultMaxSymlinkDepth = 16;

    /// <summary>
    /// Default platform-appropriate <see cref="StringComparison"/> for file system paths.
    /// </summary>
    public static StringComparison DefaultPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Determines whether <paramref name="candidatePath"/> is lexically inside <paramref name="rootPath"/>
    /// (or equal to it), preventing sibling-prefix escapes (for example, <c>workspace2</c> vs <c>workspace</c>).
    /// </summary>
    public static bool IsPathWithinRoot(
        string candidatePath,
        string rootPath,
        StringComparison? comparison = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ThrowIfContainsNullChar(candidatePath, nameof(candidatePath));
        ThrowIfContainsNullChar(rootPath, nameof(rootPath));

        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var rootWithSeparator = Path.EndsInDirectorySeparator(normalizedRoot)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        var effectiveComparison = comparison ?? DefaultPathComparison;
        return normalizedCandidate.StartsWith(rootWithSeparator, effectiveComparison) ||
               string.Equals(normalizedCandidate, normalizedRoot, effectiveComparison);
    }

    /// <summary>
    /// Resolves symbolic links and NTFS junctions segment-by-segment from the path root,
    /// supporting both existing targets and non-existent leaf/subpath write targets.
    /// </summary>
    public static string ResolveCanonicalPath(string fullPath, int maxDepth = DefaultMaxSymlinkDepth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ThrowIfContainsNullChar(fullPath, nameof(fullPath));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDepth);

        int remainingDepth = maxDepth;
        return ResolveCanonicalPathCore(fullPath, ref remainingDepth);
    }

    /// <summary>
    /// Resolves <paramref name="requestedPath"/> relative to <paramref name="workspaceRoot"/> and verifies
    /// both lexical and canonical (post-symlink/junction) confinement within <paramref name="workspaceRoot"/>.
    /// Suitable for both read targets and non-existent write targets.
    /// </summary>
    public static string ResolveConfinedPath(
        string workspaceRoot,
        string requestedPath,
        int maxSymlinkDepth = DefaultMaxSymlinkDepth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestedPath);
        ThrowIfContainsNullChar(workspaceRoot, nameof(workspaceRoot));
        ThrowIfContainsNullChar(requestedPath, nameof(requestedPath));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSymlinkDepth);

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var combined = Path.GetFullPath(Path.Combine(normalizedRoot, requestedPath));

        if (!IsPathWithinRoot(combined, normalizedRoot))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: path '{requestedPath}' escapes workspace root.");
        }

        var canonicalRoot = ResolveCanonicalPath(normalizedRoot, maxSymlinkDepth);
        var canonicalTarget = ResolveCanonicalPath(combined, maxSymlinkDepth);

        if (!IsPathWithinRoot(canonicalTarget, canonicalRoot))
        {
            throw new UnauthorizedAccessException(
                $"Access denied: path '{requestedPath}' escapes workspace root.");
        }

        return canonicalTarget;
    }

    private static string ResolveCanonicalPathCore(string fullPath, ref int remainingDepth)
    {
        var normalized = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            return normalized;
        }

        var remainder = normalized[root.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);

            FileSystemInfo? target = null;
            if (Directory.Exists(current))
            {
                target = Directory.ResolveLinkTarget(current, returnFinalTarget: false);
            }
            else if (File.Exists(current))
            {
                target = File.ResolveLinkTarget(current, returnFinalTarget: false);
            }
            else
            {
                var linkInfo = new FileInfo(current);
                if (linkInfo.LinkTarget is not null)
                {
                    var linkParentDir = Path.GetDirectoryName(current) ?? root;
                    var linkTargetPath = Path.IsPathFullyQualified(linkInfo.LinkTarget)
                        ? linkInfo.LinkTarget
                        : Path.GetFullPath(linkInfo.LinkTarget, linkParentDir);
                    target = new FileInfo(linkTargetPath);
                }
            }

            if (target != null)
            {
                if (remainingDepth <= 0)
                {
                    throw new UnauthorizedAccessException(
                        "Access denied: symbolic link resolution exceeded maximum depth.");
                }

                remainingDepth--;

                var targetFullName = target.FullName;
                if (OperatingSystem.IsWindows() && targetFullName.StartsWith(@"\\?\", StringComparison.Ordinal))
                {
                    if (targetFullName.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    {
                        targetFullName = @"\\" + targetFullName[8..];
                    }
                    else if (targetFullName.Length >= 6 && targetFullName[5] == ':')
                    {
                        targetFullName = targetFullName[4..];
                    }
                }

                var parentDir = Path.GetDirectoryName(current) ?? root;
                var resolvedTarget = Path.IsPathFullyQualified(targetFullName)
                    ? Path.GetFullPath(targetFullName)
                    : Path.GetFullPath(targetFullName, parentDir);

                current = ResolveCanonicalPathCore(resolvedTarget, ref remainingDepth);
            }
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private static void ThrowIfContainsNullChar(string path, string paramName)
    {
        if (path.Contains('\0'))
        {
            throw new ArgumentException($"Invalid path '{path}': path contains a null character.", paramName);
        }
    }
}
