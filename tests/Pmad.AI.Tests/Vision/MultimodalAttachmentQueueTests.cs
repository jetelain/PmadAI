using Microsoft.Extensions.AI;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Vision;

public class MultimodalAttachmentQueueTests
{
    private static StagedVisualContent MakeVisual(string? callId, string sourcePath, byte seed = 1) =>
        new(
            CallId: callId,
            SourcePath: sourcePath,
            MediaType: "image/png",
            WidthPx: 800,
            HeightPx: 600,
            Sha256: $"{seed:D2}{new string('a', 62)}",
            EstimatedTokens: VisionTokenEstimator.EstimateTokens(800, 600),
            Data: new byte[] { 0x89, 0x50, 0x4E, 0x47, seed });

    [Fact]
    public void ResolveForToolRun_MatchesByCallIdAndReplaysDeterministically()
    {
        var queue = new MultimodalAttachmentQueue();
        var visual = MakeVisual("call_1", "panels/001.png");
        queue.Stage(visual);

        var first = queue.ResolveForToolRun([("call_1", "anything")]);
        var second = queue.ResolveForToolRun([("call_1", "anything")]);

        Assert.Single(first);
        Assert.Same(visual, first[0]);
        Assert.Single(second);
        Assert.Same(visual, second[0]);
    }

    [Fact]
    public void ResolveForToolRun_UnkeyedMatching_DoesNotStealUnrelatedAndReplays()
    {
        var queue = new MultimodalAttachmentQueue();
        var newImg = MakeVisual(null, "/workspace/new.png");
        queue.Stage(newImg);

        var unrelated = queue.ResolveForToolRun([(null, VisionDefaults.FormatLoadedImageToolResult("/workspace/old.png", 100, 100, "image/png", 255))]);
        Assert.Empty(unrelated);

        var turn1 = queue.ResolveForToolRun([(null, VisionDefaults.FormatLoadedImageToolResult("/workspace/new.png", 100, 100, "image/png", 255))]);
        Assert.Single(turn1);
        Assert.Equal("/workspace/new.png", turn1[0].SourcePath);

        var turn2 = queue.ResolveForToolRun([(null, VisionDefaults.FormatLoadedImageToolResult("/workspace/new.png", 100, 100, "image/png", 255))]);
        Assert.Single(turn2);
        Assert.Equal("/workspace/new.png", turn2[0].SourcePath);
    }

    [Fact]
    public void ResolveForToolRun_SupportsCustomLoadedImagePrefix()
    {
        var queue = new MultimodalAttachmentQueue("Reviewed image '");
        var img = MakeVisual(null, "characters/Kael.png");
        queue.Stage(img);

        var resolved = queue.ResolveForToolRun([(null, "Reviewed image 'characters/Kael.png' (800x600).")]);
        Assert.Single(resolved);
        Assert.Equal("characters/Kael.png", resolved[0].SourcePath);
    }

    [Fact]
    public void EstimateUnmaterializedVisualTokens_CountsOnlyPendingToolResults()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = MakeVisual("call_1", "a.png", 1);
        var v2 = MakeVisual("call_2", "b.png", 2);
        queue.Stage(v1);
        queue.Stage(v2);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "Loaded")]),
            new(ChatRole.User, [v1.ToDataContent()]),
            new(ChatRole.Tool, [new FunctionResultContent("call_2", "Loaded")])
        };

        int pendingTokens = queue.EstimateUnmaterializedVisualTokens(messages);
        Assert.Equal(v2.EstimatedTokens, pendingTokens);
    }

    [Fact]
    public void PruneToIncludedMessagesAndClear_RemovesDroppedCallIds()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = MakeVisual("call_1", "a.png", 1);
        var v2 = MakeVisual("call_2", "b.png", 2);
        queue.Stage(v1);
        queue.Stage(v2);

        var retained = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("call_2", "ok")])
        };

        MultimodalAttachmentQueue.PruneToIncludedMessages(queue, retained);

        Assert.Empty(queue.ResolveForToolRun([("call_1", "ok")]));
        Assert.Single(queue.ResolveForToolRun([("call_2", "ok")]));

        queue.Clear();
        Assert.Empty(queue.ResolveForToolRun([("call_2", "ok")]));
    }

    [Fact]
    public void ResolveForToolRun_UnkeyedMatching_HandlesApostropheInSourcePath()
    {
        var queue = new MultimodalAttachmentQueue();
        var img = MakeVisual(null, "characters/O'Brien.png");
        queue.Stage(img);

        var formatted = VisionDefaults.FormatLoadedImageToolResult("characters/O'Brien.png", 800, 600, "image/png", img.EstimatedTokens);
        var resolved = queue.ResolveForToolRun([(null, formatted)]);
        Assert.Single(resolved);
        Assert.Equal("characters/O'Brien.png", resolved[0].SourcePath);

        // Second pass replays from _bySourcePath
        var replayed = queue.ResolveForToolRun([(null, formatted)]);
        Assert.Single(replayed);
        Assert.Equal("characters/O'Brien.png", replayed[0].SourcePath);
    }

    [Fact]
    public void EstimateUnmaterializedVisualTokens_DoesNotRecountEvictedOrOmittedInjectedMessages()
    {
        var queue = new MultimodalAttachmentQueue();
        var visuals = new List<StagedVisualContent>();
        var history = new List<ChatMessage>();

        for (int i = 1; i <= 3; i++)
        {
            var callId = $"call_{i}";
            var visual = MakeVisual(callId, $"panels/{i}.png", (byte)i);
            visuals.Add(visual);
            queue.Stage(visual);
            history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, "vision")]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, "Loaded")]));
        }

        var transformed = MultimodalToolInjectionChatClient.TransformMessages(
            history,
            queue,
            new MultimodalToolInjectionOptions { MaxImagesInActiveWindow = 1 });

        Assert.Equal(0, queue.EstimateUnmaterializedVisualTokens(transformed));

        MultimodalToolInjectionChatClient.StripImagesForTextOnlyModel(transformed);
        Assert.Equal(0, queue.EstimateUnmaterializedVisualTokens(transformed));
    }

    [Fact]
    public void EstimateUnmaterializedVisualTokens_CountsUnmaterializedBySourcePathVisuals()
    {
        var queue = new MultimodalAttachmentQueue();
        var img = MakeVisual(null, "scenes/courtyard.png");
        queue.Stage(img);

        var loadedResult = VisionDefaults.FormatLoadedImageToolResult("scenes/courtyard.png", 800, 600, "image/png", img.EstimatedTokens);
        var resolved = queue.ResolveForToolRun([(null, loadedResult)]);
        Assert.Single(resolved);

        var unmaterializedHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, loadedResult)])
        };
        Assert.Equal(img.EstimatedTokens, queue.EstimateUnmaterializedVisualTokens(unmaterializedHistory));

        var materializedHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, loadedResult)]),
            new(ChatRole.User, [img.ToDataContent()])
        };
        Assert.Equal(0, queue.EstimateUnmaterializedVisualTokens(materializedHistory));
    }

    [Fact]
    public void EstimateUnmaterializedVisualTokens_HandlesStartMessageIndexAndMaterializedUnkeyedItems()
    {
        var queue = new MultimodalAttachmentQueue();
        var unkeyed = MakeVisual(null, "scenes/balcony.png");
        queue.Stage(unkeyed);

        var loadedResult = VisionDefaults.FormatLoadedImageToolResult("scenes/balcony.png", 800, 600, "image/png", unkeyed.EstimatedTokens);

        // With startMessageIndex > 0, tool result referencing unkeyed item still in _unkeyedQueue should be counted
        var historyWithPrefix = new List<ChatMessage>
        {
            new(ChatRole.User, "Earlier user turn"),
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, loadedResult)])
        };
        Assert.Equal(unkeyed.EstimatedTokens, queue.EstimateUnmaterializedVisualTokens(historyWithPrefix, startMessageIndex: 1));

        // With startMessageIndex == 0, an already-materialized DataContent matching SourcePath should not be counted
        var materializedUnkeyedHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, loadedResult)]),
            new(ChatRole.User, [unkeyed.ToDataContent()])
        };
        Assert.Equal(0, queue.EstimateUnmaterializedVisualTokens(materializedUnkeyedHistory, startMessageIndex: 0));
    }

    [Fact]
    public void PruneToIncludedMessages_RetainsReferencedUnkeyedVisualsAndRemovesUnreferencedOnes()
    {
        var queue = new MultimodalAttachmentQueue();
        var retainedResolved = MakeVisual(null, "panels/retained-resolved.png", 1);
        var droppedResolved = MakeVisual(null, "panels/dropped-resolved.png", 2);
        var retainedPending = MakeVisual(null, "panels/retained-pending.png", 3);
        var droppedPending = MakeVisual(null, "panels/dropped-pending.png", 4);

        queue.Stage(retainedResolved);
        queue.Stage(droppedResolved);

        var retainedResolvedText = VisionDefaults.FormatLoadedImageToolResult(retainedResolved.SourcePath, 800, 600, "image/png", retainedResolved.EstimatedTokens);
        var droppedResolvedText = VisionDefaults.FormatLoadedImageToolResult(droppedResolved.SourcePath, 800, 600, "image/png", droppedResolved.EstimatedTokens);
        var retainedPendingText = VisionDefaults.FormatLoadedImageToolResult(retainedPending.SourcePath, 800, 600, "image/png", retainedPending.EstimatedTokens);
        var droppedPendingText = VisionDefaults.FormatLoadedImageToolResult(droppedPending.SourcePath, 800, 600, "image/png", droppedPending.EstimatedTokens);

        // Move the first two into _bySourcePath
        Assert.Single(queue.ResolveForToolRun([(null, retainedResolvedText)]));
        Assert.Single(queue.ResolveForToolRun([(null, droppedResolvedText)]));

        // Leave the other two pending in _unkeyedQueue
        queue.Stage(retainedPending);
        queue.Stage(droppedPending);

        var includedMessages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, retainedResolvedText)]),
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, retainedPendingText)])
        };

        MultimodalAttachmentQueue.PruneToIncludedMessages(queue, includedMessages);

        Assert.Single(queue.ResolveForToolRun([(null, retainedResolvedText)]));
        Assert.Empty(queue.ResolveForToolRun([(null, droppedResolvedText)]));
        Assert.Single(queue.ResolveForToolRun([(null, retainedPendingText)]));
        Assert.Empty(queue.ResolveForToolRun([(null, droppedPendingText)]));
    }
}
