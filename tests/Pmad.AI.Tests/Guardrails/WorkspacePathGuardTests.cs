using System.Diagnostics;
using Pmad.AI.Guardrails;

namespace Pmad.AI.Tests.Guardrails;

public class WorkspacePathGuardTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _siblingDir;
    private readonly List<string> _linksToDelete = [];

    public WorkspacePathGuardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pmad-path-guard-{Guid.NewGuid():N}");
        _workspaceDir = Path.Combine(_tempRoot, "workspace");
        _siblingDir = Path.Combine(_tempRoot, "workspace2");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_siblingDir);
    }

    public void Dispose()
    {
        foreach (var linkPath in _linksToDelete)
        {
            if (Directory.Exists(linkPath) || (Directory.ResolveLinkTarget(linkPath, false) is not null))
            {
                try { Directory.Delete(linkPath, recursive: false); } catch { }
            }
            else if (File.Exists(linkPath) || (File.ResolveLinkTarget(linkPath, false) is not null))
            {
                try { File.Delete(linkPath); } catch { }
            }
        }

        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            _linksToDelete.Add(linkPath);
            return true;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            proc?.WaitForExit();
            if (proc?.ExitCode == 0 && Directory.Exists(linkPath))
            {
                _linksToDelete.Add(linkPath);
                return true;
            }
            return false;
        }
    }

    [Fact]
    public void IsPathWithinRoot_ValidatesContainmentBlocksSiblingPrefixAndRespectsComparison()
    {
        var nested = Path.Combine(_workspaceDir, "src", "file.cs");
        var normalizedViaDots = Path.Combine(_workspaceDir, "src", "..", "README.md");
        var siblingFile = Path.Combine(_siblingDir, "secret.txt");
        var parentEscape = Path.Combine(_workspaceDir, "..", "outside.txt");

        Assert.True(WorkspacePathGuard.IsPathWithinRoot(nested, _workspaceDir));
        Assert.True(WorkspacePathGuard.IsPathWithinRoot(normalizedViaDots, _workspaceDir));
        Assert.True(WorkspacePathGuard.IsPathWithinRoot(_workspaceDir, _workspaceDir + Path.DirectorySeparatorChar));

        Assert.False(WorkspacePathGuard.IsPathWithinRoot(siblingFile, _workspaceDir));
        Assert.False(WorkspacePathGuard.IsPathWithinRoot(parentEscape, _workspaceDir));

        var upperNested = Path.Combine(_workspaceDir.ToUpperInvariant(), "file.cs");
        if (OperatingSystem.IsWindows())
        {
            Assert.True(WorkspacePathGuard.IsPathWithinRoot(upperNested, _workspaceDir));
        }

        if (!string.Equals(_workspaceDir, _workspaceDir.ToUpperInvariant(), StringComparison.Ordinal))
        {
            Assert.False(WorkspacePathGuard.IsPathWithinRoot(upperNested, _workspaceDir, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void IsPathWithinRoot_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.IsPathWithinRoot(" ", _workspaceDir));
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.IsPathWithinRoot(_workspaceDir, " "));
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.IsPathWithinRoot("bad\0path", _workspaceDir));
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.IsPathWithinRoot(_workspaceDir, "bad\0root"));
    }

    [Fact]
    public void ResolveCanonicalPath_ResolvesNonExistentWritePathsAndLinks()
    {
        var nonExistentWrite = Path.Combine(_workspaceDir, "new-dir", "sub", "output.txt");
        var canonicalWrite = WorkspacePathGuard.ResolveCanonicalPath(nonExistentWrite);
        Assert.Equal(Path.GetFullPath(nonExistentWrite), canonicalWrite);

        var internalTarget = Path.Combine(_workspaceDir, "real-dir");
        Directory.CreateDirectory(internalTarget);
        var existingInside = Path.Combine(internalTarget, "existing.txt");
        File.WriteAllText(existingInside, "ok");

        var linkDir = Path.Combine(_workspaceDir, "linked-dir");
        if (TryCreateDirectoryLink(linkDir, internalTarget))
        {
            var resolvedExisting = WorkspacePathGuard.ResolveCanonicalPath(Path.Combine(linkDir, "existing.txt"));
            Assert.Equal(Path.GetFullPath(existingInside), resolvedExisting);

            var resolvedNewWrite = WorkspacePathGuard.ResolveCanonicalPath(Path.Combine(linkDir, "nested", "new.txt"));
            Assert.Equal(Path.GetFullPath(Path.Combine(internalTarget, "nested", "new.txt")), resolvedNewWrite);
        }
    }

    [Fact]
    public void ResolveCanonicalPath_ResolvesDanglingFileSymlink_AndValidatesArguments()
    {
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.ResolveCanonicalPath(""));
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.ResolveCanonicalPath("bad\0path"));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkspacePathGuard.ResolveCanonicalPath(_workspaceDir, 0));

        var danglingLink = Path.Combine(_workspaceDir, "dangling.txt");
        var outsideTarget = Path.Combine(_siblingDir, "future-secret.txt");
        try
        {
            File.CreateSymbolicLink(danglingLink, outsideTarget);
            _linksToDelete.Add(danglingLink);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // File symlink creation requires Developer Mode or elevation on Windows
            return;
        }

        var canonical = WorkspacePathGuard.ResolveCanonicalPath(danglingLink);
        Assert.Equal(Path.GetFullPath(outsideTarget), canonical);
        Assert.Throws<UnauthorizedAccessException>(() =>
            WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "dangling.txt"));
    }

    [Fact]
    public void ResolveConfinedPath_SupportsReadAndWriteTargets_AndBlocksAllEscapes()
    {
        var existingFile = Path.Combine(_workspaceDir, "docs", "notes.md");
        Directory.CreateDirectory(Path.GetDirectoryName(existingFile)!);
        File.WriteAllText(existingFile, "hello");

        var resolvedRead = WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "docs/notes.md");
        Assert.Equal(Path.GetFullPath(existingFile), resolvedRead);

        var resolvedWrite = WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "docs/new-folder/draft.md");
        Assert.Equal(Path.GetFullPath(Path.Combine(_workspaceDir, "docs", "new-folder", "draft.md")), resolvedWrite);

        var internalTarget = Path.Combine(_workspaceDir, "assets");
        Directory.CreateDirectory(internalTarget);
        var internalLink = Path.Combine(_workspaceDir, "assets-alias");
        if (TryCreateDirectoryLink(internalLink, internalTarget))
        {
            var resolvedViaInternalLink = WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "assets-alias/new-img.png");
            Assert.Equal(Path.GetFullPath(Path.Combine(internalTarget, "new-img.png")), resolvedViaInternalLink);
        }

        Assert.Throws<UnauthorizedAccessException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "../outside.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "../workspace2/secret.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, Path.Combine(_siblingDir, "secret.txt")));
        Assert.Throws<ArgumentException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "bad\0write.txt"));

        var escapeLink = Path.Combine(_workspaceDir, "escape-link");
        if (TryCreateDirectoryLink(escapeLink, _siblingDir))
        {
            File.WriteAllText(Path.Combine(_siblingDir, "secret.txt"), "secret");
            Assert.Throws<UnauthorizedAccessException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "escape-link/secret.txt"));
            Assert.Throws<UnauthorizedAccessException>(() => WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "escape-link/new-dir/evil.txt"));
        }
    }

    [Fact]
    public void ResolveCanonicalPath_AndResolveConfinedPath_EnforceExactMaxSymlinkDepthAcrossHops()
    {
        var realDir = Path.Combine(_workspaceDir, "real");
        var subDir = Path.Combine(realDir, "sub");
        Directory.CreateDirectory(subDir);
        var targetFile = Path.Combine(subDir, "file.txt");
        File.WriteAllText(targetFile, "ok");

        var link1 = Path.Combine(_workspaceDir, "link1");
        if (!TryCreateDirectoryLink(link1, realDir))
        {
            return;
        }

        // 1-hop link must succeed with maxDepth = 1
        var resolved1 = WorkspacePathGuard.ResolveCanonicalPath(Path.Combine(link1, "sub", "file.txt"), maxDepth: 1);
        Assert.Equal(Path.GetFullPath(targetFile), resolved1);
        Assert.Equal(
            Path.GetFullPath(targetFile),
            WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "link1/sub/file.txt", maxSymlinkDepth: 1));

        var link2 = Path.Combine(_workspaceDir, "link2");
        if (!TryCreateDirectoryLink(link2, link1))
        {
            return;
        }

        // 2-hop chain must succeed with maxDepth = 2 and fail with maxDepth = 1
        var resolved2 = WorkspacePathGuard.ResolveCanonicalPath(Path.Combine(link2, "sub", "file.txt"), maxDepth: 2);
        Assert.Equal(Path.GetFullPath(targetFile), resolved2);
        Assert.Throws<UnauthorizedAccessException>(() =>
            WorkspacePathGuard.ResolveCanonicalPath(Path.Combine(link2, "sub", "file.txt"), maxDepth: 1));
        Assert.Throws<UnauthorizedAccessException>(() =>
            WorkspacePathGuard.ResolveConfinedPath(_workspaceDir, "link2/sub/file.txt", maxSymlinkDepth: 1));
    }
}
