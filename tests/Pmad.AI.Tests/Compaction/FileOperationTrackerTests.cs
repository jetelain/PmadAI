using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.AI.Compaction;

namespace Pmad.AI.Tests.Compaction;

public sealed class FileOperationTrackerTests
{
    [Fact]
    public void RecordToolCall_CategorizesReadWriteEdit_AndModifiedSupersedesRead()
    {
        var tracker = new FileOperationTracker();
        tracker.RecordToolCall("read_file", new Dictionary<string, object?> { ["path"] = @"src\A.cs" });
        tracker.RecordToolCall("view_file", new Dictionary<string, object?> { ["file_path"] = "src/B.cs" });
        tracker.RecordToolCall("edit_file", new Dictionary<string, object?> { ["targetFile"] = "\"src/A.cs\"" });

        using var doc = JsonDocument.Parse("\"src/C.cs\"");
        tracker.RecordToolCall("write_file", new Dictionary<string, object?> { ["filePath"] = doc.RootElement.Clone() });

        var (readFiles, modifiedFiles) = tracker.ComputeFileLists();
        Assert.Equal(["src/B.cs"], readFiles);
        Assert.Equal(["src/A.cs", "src/C.cs"], modifiedFiles);

        var xml = tracker.FormatFileOperationsXml();
        Assert.Contains("<read-files>\nsrc/B.cs\n</read-files>", xml);
        Assert.Contains("<modified-files>\nsrc/A.cs\nsrc/C.cs\n</modified-files>", xml);
    }

    [Fact]
    public void SeedFromSummaryXml_AndSeedFromPrevious_CarryForwardLosslessly()
    {
        var tracker = new FileOperationTracker();
        tracker.SeedFromSummaryXml(
            "<read-files>\ndocs/a.md\n</read-files>\n\n<modified-files>\nsrc/x.cs\n</modified-files>");
        tracker.SeedFromPrevious(["docs/b.md", "src/x.cs"], ["src/y.cs"]);

        var (readFiles, modifiedFiles) = tracker.ComputeFileLists();
        Assert.Equal(["docs/a.md", "docs/b.md"], readFiles);
        Assert.Equal(["src/x.cs", "src/y.cs"], modifiedFiles);
    }

    [Fact]
    public void CustomToolNames_AreRespected()
    {
        var tracker = new FileOperationTracker(
            readTools: ["inspect_panel"],
            writeTools: ["create_panel"],
            editTools: ["patch_panel"]);

        tracker.RecordMessages(
        [
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("1", "inspect_panel", new Dictionary<string, object?> { ["path"] = "panels/001.md" }),
                new FunctionCallContent("2", "create_panel", new Dictionary<string, object?> { ["path"] = "panels/002.md" }),
                new FunctionCallContent("3", "patch_panel", new Dictionary<string, object?> { ["path"] = "panels/001.md" })
            ])
        ]);

        var (readFiles, modifiedFiles) = tracker.ComputeFileLists();
        Assert.Empty(readFiles);
        Assert.Equal(["panels/001.md", "panels/002.md"], modifiedFiles);
    }

    [Fact]
    public void FormatFileOperationsXml_ReturnsEmptyWhenNothingRecorded()
    {
        var tracker = new FileOperationTracker();
        Assert.Equal(string.Empty, tracker.FormatFileOperationsXml());
    }

    [Fact]
    public void CustomPathKeys_AreRespected()
    {
        var tracker = new FileOperationTracker(
            readTools: ["open_doc"],
            writeTools: null,
            editTools: null,
            pathKeys: ["docRef"]);

        tracker.RecordToolCall("open_doc", new Dictionary<string, object?> { ["docRef"] = @"docs\guide.md" });
        var (readFiles, modifiedFiles) = tracker.ComputeFileLists();
        Assert.Equal(["docs/guide.md"], readFiles);
        Assert.Empty(modifiedFiles);
    }

    [Fact]
    public void SeedFromSummaryXml_UsesLastBlockWhenProseQuotesTagsEarlier()
    {
        var tracker = new FileOperationTracker();
        const string summary = """
            ## Notes
            Earlier we discussed <read-files>
            quoted/fake.md
            </read-files> and <modified-files>
            quoted/fake-mod.cs
            </modified-files>.

            <read-files>
            real/read.md
            </read-files>

            <modified-files>
            real/mod.cs
            </modified-files>
            """;

        tracker.SeedFromSummaryXml(summary);
        var (readFiles, modifiedFiles) = tracker.ComputeFileLists();
        Assert.Equal(["real/read.md"], readFiles);
        Assert.Equal(["real/mod.cs"], modifiedFiles);
    }
}
