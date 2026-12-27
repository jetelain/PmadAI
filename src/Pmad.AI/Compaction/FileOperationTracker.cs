using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Pmad.AI.Compaction;

/// <summary>
/// Tracks file read and modification operations across historical tool calls,
/// preserving lossless file operation tracking across repeated compactions.
/// </summary>
public sealed partial class FileOperationTracker
{
    private static readonly string[] DefaultReadToolNames = ["read", "read_file", "view_file", "cat"];
    private static readonly string[] DefaultWriteToolNames = ["write", "write_file", "write_to_file"];
    private static readonly string[] DefaultEditToolNames = ["edit", "edit_file", "replace_file_content", "multi_replace_file_content", "patch_file"];
    private static readonly string[] CandidatePathKeys = ["path", "filePath", "file_path", "target_file", "targetFile", "absolute_path", "absolutePath", "file", "filename", "fileName"];

    private readonly HashSet<string> _readTools;
    private readonly HashSet<string> _writeTools;
    private readonly HashSet<string> _editTools;
    private readonly string[] _pathKeys;
    private readonly HashSet<string> _read = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _edited = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new tracker using the default built-in read, write, and edit tool name sets.
    /// </summary>
    public FileOperationTracker()
        : this(readTools: null, writeTools: null, editTools: null, pathKeys: null)
    {
    }

    /// <summary>
    /// Initializes a new tracker with optional custom tool name sets and path argument keys.
    /// Any <c>null</c> argument falls back to the built-in defaults.
    /// </summary>
    public FileOperationTracker(
        IEnumerable<string>? readTools,
        IEnumerable<string>? writeTools,
        IEnumerable<string>? editTools,
        IEnumerable<string>? pathKeys = null)
    {
        _readTools = new HashSet<string>(readTools ?? DefaultReadToolNames, StringComparer.OrdinalIgnoreCase);
        _writeTools = new HashSet<string>(writeTools ?? DefaultWriteToolNames, StringComparer.OrdinalIgnoreCase);
        _editTools = new HashSet<string>(editTools ?? DefaultEditToolNames, StringComparer.OrdinalIgnoreCase);
        _pathKeys = pathKeys is not null
            ? pathKeys.Where(k => !string.IsNullOrWhiteSpace(k)).ToArray()
            : CandidatePathKeys;
    }

    /// <summary>
    /// Inspects a tool call and records any file paths being read, written, or edited.
    /// </summary>
    public void RecordToolCall(string toolName, IDictionary<string, object?>? arguments)
    {
        if (string.IsNullOrWhiteSpace(toolName) || arguments == null) return;

        var path = ExtractFilePath(arguments);
        if (string.IsNullOrWhiteSpace(path)) return;

        var normalizedTool = toolName.Trim();

        if (_readTools.Contains(normalizedTool))
        {
            _read.Add(path);
        }
        else if (_writeTools.Contains(normalizedTool))
        {
            _written.Add(path);
        }
        else if (_editTools.Contains(normalizedTool))
        {
            _edited.Add(path);
        }
    }

    /// <summary>
    /// Inspects an <see cref="AIContent"/> item from a <see cref="ChatMessage"/> to extract file operations.
    /// </summary>
    public void RecordContent(AIContent content)
    {
        if (content is FunctionCallContent fcc)
        {
            RecordToolCall(fcc.Name, fcc.Arguments);
        }
    }

    /// <summary>
    /// Inspects a collection of <see cref="ChatMessage"/> instances to extract all file operations.
    /// </summary>
    public void RecordMessages(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        foreach (var msg in messages)
        {
            if (msg?.Contents == null) continue;
            foreach (var content in msg.Contents)
            {
                RecordContent(content);
            }
        }
    }

    /// <summary>
    /// Computes the final lists of read-only files and modified files.
    /// Files that were both read and modified are categorized under modified.
    /// </summary>
    public (IReadOnlyList<string> ReadFiles, IReadOnlyList<string> ModifiedFiles) ComputeFileLists()
    {
        var modified = new HashSet<string>(_written, StringComparer.OrdinalIgnoreCase);
        foreach (var editedFile in _edited)
        {
            modified.Add(editedFile);
        }

        var readOnly = _read
            .Where(f => !modified.Contains(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var modifiedFiles = modified
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (readOnly, modifiedFiles);
    }

    /// <summary>
    /// Seeds the tracker with historical file operations extracted from a previous summary XML block.
    /// Guarantees lossless preservation of file tracking across repeated compactions.
    /// </summary>
    public void SeedFromSummaryXml(string? summaryText)
    {
        if (string.IsNullOrWhiteSpace(summaryText)) return;

        var readMatches = ReadFilesXmlRegex().Matches(summaryText);
        if (readMatches.Count > 0)
        {
            var lastRead = readMatches[^1];
            var lines = lastRead.Groups[1].Value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line)) _read.Add(NormalizePath(line));
            }
        }

        var modMatches = ModifiedFilesXmlRegex().Matches(summaryText);
        if (modMatches.Count > 0)
        {
            var lastMod = modMatches[^1];
            var lines = lastMod.Groups[1].Value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line)) _edited.Add(NormalizePath(line));
            }
        }
    }

    /// <summary>
    /// Directly seeds historical read and modified files from previous compaction details.
    /// </summary>
    public void SeedFromPrevious(IEnumerable<string>? readFiles, IEnumerable<string>? modifiedFiles)
    {
        if (readFiles != null)
        {
            foreach (var f in readFiles)
            {
                if (!string.IsNullOrWhiteSpace(f)) _read.Add(NormalizePath(f));
            }
        }

        if (modifiedFiles != null)
        {
            foreach (var f in modifiedFiles)
            {
                if (!string.IsNullOrWhiteSpace(f)) _edited.Add(NormalizePath(f));
            }
        }
    }

    /// <summary>
    /// Formats computed file lists into structured XML sections for inclusion in summaries.
    /// </summary>
    public string FormatFileOperationsXml()
    {
        var (readFiles, modifiedFiles) = ComputeFileLists();
        var sections = new List<string>();

        if (readFiles.Count > 0)
        {
            sections.Add($"<read-files>\n{string.Join("\n", readFiles)}\n</read-files>");
        }

        if (modifiedFiles.Count > 0)
        {
            sections.Add($"<modified-files>\n{string.Join("\n", modifiedFiles)}\n</modified-files>");
        }

        if (sections.Count == 0) return string.Empty;
        return $"\n\n{string.Join("\n\n", sections)}";
    }

    private string? ExtractFilePath(IDictionary<string, object?> arguments)
    {
        foreach (var key in _pathKeys)
        {
            foreach (var kvp in arguments)
            {
                if (!string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase) || kvp.Value == null) continue;

                if (kvp.Value is string str && !string.IsNullOrWhiteSpace(str))
                {
                    return NormalizePath(str);
                }
                if (kvp.Value is JsonElement je && je.ValueKind == JsonValueKind.String)
                {
                    var s = je.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        return NormalizePath(s);
                    }
                }
            }
        }
        return null;
    }

    private static string NormalizePath(string rawPath) =>
        rawPath.Trim().Trim('\"', '\'').Replace('\\', '/');

    [GeneratedRegex(@"<read-files>\s*([\s\S]*?)\s*</read-files>", RegexOptions.IgnoreCase)]
    private static partial Regex ReadFilesXmlRegex();

    [GeneratedRegex(@"<modified-files>\s*([\s\S]*?)\s*</modified-files>", RegexOptions.IgnoreCase)]
    private static partial Regex ModifiedFilesXmlRegex();
}
