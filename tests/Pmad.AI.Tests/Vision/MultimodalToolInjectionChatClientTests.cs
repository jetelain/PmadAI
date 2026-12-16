using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.AI.Transcripts;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Vision;

public class MultimodalToolInjectionChatClientTests
{
    private sealed class DelegateChatClient(
        Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> handler) : IChatClient
    {
        public ChatClientMetadata Metadata => new("delegate");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => handler(messages, options, cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var msg in response.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static StagedVisualContent MakeVisual(string callId, string sourcePath, byte seed = 1, string? focusNote = null) =>
        new(
            CallId: callId,
            SourcePath: sourcePath,
            MediaType: "image/png",
            WidthPx: 800,
            HeightPx: 600,
            Sha256: $"{seed:D2}{new string('a', 62)}",
            EstimatedTokens: VisionTokenEstimator.EstimateTokens(800, 600),
            Data: new byte[] { 0x89, 0x50, 0x4E, 0x47, seed },
            FocusNote: focusNote);

    [Fact]
    public async Task TransformMessages_GroupsParallelToolRun_AndPreservesKvCachePrefix()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = MakeVisual("call_1", "a.png", 1);
        var v2 = MakeVisual("call_2", "b.png", 2, focusNote: "Compare character face");
        var v3 = MakeVisual("call_3", "c.png", 3);
        queue.Stage(v1);
        queue.Stage(v2);

        var capturedCalls = new List<List<ChatMessage>>();
        var inner = new DelegateChatClient((msgs, _, _) =>
        {
            capturedCalls.Add(msgs.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Observed.")));
        });

        using var client = new ChatClientBuilder(inner)
            .UseMultimodalToolInjection(queue)
            .Build();

        Assert.NotNull(client.GetService<MultimodalToolInjectionChatClient>());
        Assert.Same(queue, client.GetService<IMultimodalAttachmentQueue>());

        var turn1History = new List<ChatMessage>
        {
            new(ChatRole.User, "Inspect both images"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("call_1", "vision", new Dictionary<string, object?> { ["image_path"] = v1.SourcePath }),
                new FunctionCallContent("call_2", "vision", new Dictionary<string, object?> { ["image_path"] = v2.SourcePath })
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", VisionDefaults.FormatLoadedImageToolResult(v1.SourcePath, 800, 600, "image/png", v1.EstimatedTokens))]),
            new(ChatRole.Tool, [new FunctionResultContent("call_2", VisionDefaults.FormatLoadedImageToolResult(v2.SourcePath, 800, 600, "image/png", v2.EstimatedTokens))])
        };

        await client.GetResponseAsync(turn1History);

        var call1Msgs = capturedCalls[0];
        Assert.Equal(5, call1Msgs.Count);
        Assert.Equal(ChatRole.User, call1Msgs[4].Role);
        Assert.Equal(2, call1Msgs[4].Contents.OfType<DataContent>().Count());
        Assert.True(MultimodalToolInjectionChatClient.IsInjectedVisualMessage(call1Msgs[4]));
        Assert.True(MultimodalToolInjectionChatClient.IsNewlyInjectedInMiddleware(call1Msgs[4]));
        Assert.Equal(1, MultimodalToolInjectionChatClient.CountNewlyInjectedMessages(call1Msgs));
        Assert.Contains("Focus: Compare character face", call1Msgs[4].Contents.OfType<TextContent>().ElementAt(1).Text);

        // Turn 2: Simulate persisted visual turn followed by a new tool call; prefix [0..3] must remain identical instances
        queue.Stage(v3);
        var turn2History = new List<ChatMessage>(call1Msgs)
        {
            new(ChatRole.Assistant, [new FunctionCallContent("call_3", "vision", new Dictionary<string, object?> { ["image_path"] = v3.SourcePath })]),
            new(ChatRole.Tool, [new FunctionResultContent("call_3", VisionDefaults.FormatLoadedImageToolResult(v3.SourcePath, 800, 600, "image/png", v3.EstimatedTokens))])
        };

        await client.GetResponseAsync(turn2History);

        var call2Msgs = capturedCalls[1];
        Assert.Equal(8, call2Msgs.Count);
        Assert.False(MultimodalToolInjectionChatClient.IsNewlyInjectedInMiddleware(call2Msgs[4]));
        Assert.True(MultimodalToolInjectionChatClient.IsNewlyInjectedInMiddleware(call2Msgs[7]));
        Assert.Equal(1, MultimodalToolInjectionChatClient.CountNewlyInjectedMessages(call2Msgs));
        for (int i = 0; i < 4; i++)
        {
            Assert.Same(call1Msgs[i], call2Msgs[i]);
        }
        Assert.Equal(2, call2Msgs[4].Contents.OfType<DataContent>().Count());
        Assert.Single(call2Msgs[7].Contents.OfType<DataContent>());
    }

    [Fact]
    public async Task GetStreamingResponseAsync_InjectsVisualUserMessage()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = MakeVisual("call_stream", "panel.png", 5);
        queue.Stage(v1);

        List<ChatMessage>? captured = null;
        var inner = new DelegateChatClient((msgs, _, _) =>
        {
            captured = msgs.ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Streamed.")));
        });

        using var middleware = new MultimodalToolInjectionChatClient(inner, queue);
        var history = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new FunctionCallContent("call_stream", "vision")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_stream", "Loaded")])
        };

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in middleware.GetStreamingResponseAsync(history))
        {
            updates.Add(update);
        }

        Assert.Single(updates);
        Assert.NotNull(captured);
        Assert.Equal(3, captured!.Count);
        Assert.Equal(ChatRole.User, captured[2].Role);
        Assert.Single(captured[2].Contents.OfType<DataContent>());
    }

    [Fact]
    public void EnforceActiveImageWindow_EvictsOldestWithDefaultAndCustomMarkers()
    {
        var queue = new MultimodalAttachmentQueue();
        var history = new List<ChatMessage>();

        for (int i = 1; i <= 7; i++)
        {
            var callId = $"call_{i}";
            var path = $"panels/{i:D3}.png";
            var visual = MakeVisual(callId, path, (byte)i);
            queue.Stage(visual);

            history.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, "vision")]));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, "Loaded")]));
        }

        var defaultTransformed = MultimodalToolInjectionChatClient.TransformMessages(history, queue);
        var liveImages = defaultTransformed
            .SelectMany(m => m.Contents ?? [])
            .OfType<DataContent>()
            .ToList();

        Assert.Equal(VisionDefaults.MaxImagesInActiveWindow, liveImages.Count);
        Assert.Equal("panels/003.png", liveImages[0].AdditionalProperties?[VisionDefaults.PropSourcePath]);
        Assert.Equal("panels/007.png", liveImages[^1].AdditionalProperties?[VisionDefaults.PropSourcePath]);

        var allTexts = defaultTransformed.SelectMany(m => m.Contents ?? []).OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains(allTexts, t => t.Contains(VisionDefaults.FormatEvictedImageMarker("panels/001.png")));
        Assert.Contains(allTexts, t => t.Contains(VisionDefaults.FormatEvictedImageMarker("panels/002.png")));

        var customTransformed = MultimodalToolInjectionChatClient.TransformMessages(
            history,
            queue,
            new MultimodalToolInjectionOptions
            {
                MaxImagesInActiveWindow = 2,
                EvictedImageMarkerFormatter = path => $"[Custom evicted: {path}]"
            });

        var customTexts = customTransformed.SelectMany(m => m.Contents ?? []).OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains("[Custom evicted: panels/005.png]", customTexts);
    }

    [Fact]
    public void StripImagesForTextOnlyModel_ReplacesImagesWithoutMutatingOriginals()
    {
        var visual = MakeVisual("call_strip", "chart.png", 7);
        var originalMsg = new ChatMessage(ChatRole.User, [new TextContent("Analyze chart"), visual.ToDataContent()]);
        var list = new List<ChatMessage> { originalMsg };

        int omittedCount = MultimodalToolInjectionChatClient.StripImagesForTextOnlyModel(list);

        Assert.Equal(1, omittedCount);
        Assert.Single(originalMsg.Contents.OfType<DataContent>());
        Assert.Empty(list[0].Contents.OfType<DataContent>());
        var texts = list[0].Contents.OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains(VisionDefaults.FormatVisionDisabledOmittedImageMarker("chart.png"), texts);
    }

    [Fact]
    public async Task TranscriptClients_FormatDataContentSummariesForUserMessages()
    {
        var visual = MakeVisual("call_tr", "ui/panel.png", 9);
        var inner = new DelegateChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Looks good."))));

        var verbatim = new VerbatimTranscriptChatClient(inner, new VerbatimTranscriptOptions
        {
            SessionTitle = "Vision Transcript"
        });
        await using var jsonl = new OpenAiJsonlTranscriptChatClient(inner);

        var userMsg = new ChatMessage(ChatRole.User, [new TextContent("Check this panel"), visual.ToDataContent()]);
        await verbatim.GetResponseAsync([userMsg]);
        await jsonl.GetResponseAsync([userMsg]);

        var md = verbatim.ToMarkdown();
        Assert.Contains("Check this panel", md);
        Assert.Contains("[image: image/png, 800x600, 5 bytes, sha256:09aaaaaaaaaa]", md);

        var jsonlText = await jsonl.ToJsonlAsync();
        using var doc = JsonDocument.Parse(jsonlText);
        var userContent = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
        Assert.NotNull(userContent);
        Assert.Contains("Check this panel", userContent);
        Assert.Contains("[image: image/png, 800x600, 5 bytes, sha256:09aaaaaaaaaa]", userContent);
    }

    [Fact]
    public void TransformMessages_DoesNotReinjectUnkeyedVisualsAfterCustomEvictionOrTextOnlyOmission()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = new StagedVisualContent(
            CallId: null,
            SourcePath: "panels/001.png",
            MediaType: "image/png",
            WidthPx: 800,
            HeightPx: 600,
            Sha256: new string('a', 64),
            EstimatedTokens: VisionTokenEstimator.EstimateTokens(800, 600),
            Data: new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 });
        var v2 = v1 with { SourcePath = "panels/002.png", Data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 2 } };
        queue.Stage(v1);
        queue.Stage(v2);

        var history = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, VisionDefaults.FormatLoadedImageToolResult("panels/001.png", 800, 600, "image/png", v1.EstimatedTokens))]),
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, VisionDefaults.FormatLoadedImageToolResult("panels/002.png", 800, 600, "image/png", v2.EstimatedTokens))])
        };

        var options = new MultimodalToolInjectionOptions
        {
            MaxImagesInActiveWindow = 1,
            EvictedImageMarkerFormatter = path => $"[Custom evicted: {path}]"
        };

        var firstPass = MultimodalToolInjectionChatClient.TransformMessages(history, queue, options);
        Assert.Equal(3, firstPass.Count);

        var secondPass = MultimodalToolInjectionChatClient.TransformMessages(firstPass, queue, options);
        Assert.Equal(3, secondPass.Count);

        // Also verify when images were stripped for text-only model
        var singleQueue = new MultimodalAttachmentQueue();
        singleQueue.Stage(v1);
        var singleHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, VisionDefaults.FormatLoadedImageToolResult("panels/001.png", 800, 600, "image/png", v1.EstimatedTokens))])
        };
        var withImage = MultimodalToolInjectionChatClient.TransformMessages(singleHistory, singleQueue);
        MultimodalToolInjectionChatClient.StripImagesForTextOnlyModel(withImage);
        var afterStrip = MultimodalToolInjectionChatClient.TransformMessages(withImage, singleQueue);
        Assert.Equal(2, afterStrip.Count);
        Assert.Empty(afterStrip[1].Contents.OfType<DataContent>());
    }

    [Fact]
    public async Task FormatUserMessageContentWithImageSummaries_PreservesInterleavedOrderInTranscripts()
    {
        var v1 = MakeVisual("c1", "first.png", 1);
        var v2 = MakeVisual("c2", "second.png", 2);
        var userMsg = new ChatMessage(ChatRole.User,
        [
            new TextContent("Compare first:"),
            v1.ToDataContent(),
            new TextContent("With second:"),
            v2.ToDataContent()
        ]);

        var formatted = MultimodalToolInjectionChatClient.FormatUserMessageContentWithImageSummaries(userMsg);
        var expected = string.Join("\n",
            "Compare first:",
            MultimodalToolInjectionChatClient.FormatDataContentSummary(v1.ToDataContent()),
            "With second:",
            MultimodalToolInjectionChatClient.FormatDataContentSummary(v2.ToDataContent()));
        Assert.Equal(expected, formatted);

        var inner = new DelegateChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."))));
        var verbatim = new VerbatimTranscriptChatClient(inner);
        await verbatim.GetResponseAsync([userMsg]);
        Assert.Contains(expected, verbatim.ToMarkdown());
    }

    [Fact]
    public void FormatDataContentSummary_FallsBackToHeaderWhenDimensionsNonPositive()
    {
        var pngHeader = new byte[24];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(pngHeader, 0);
        "IHDR"u8.CopyTo(pngHeader.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(pngHeader.AsSpan(16), 640);
        BinaryPrimitives.WriteUInt32BigEndian(pngHeader.AsSpan(20), 480);

        var dc = new DataContent(pngHeader, "image/png")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropWidthPx] = 0,
                [VisionDefaults.PropHeightPx] = -10
            }
        };

        var summary = MultimodalToolInjectionChatClient.FormatDataContentSummary(dc);
        Assert.Contains("640x480", summary);
    }

    [Fact]
    public void EnforceActiveImageWindow_ThrowsOnNonPositiveMaxImages_AndPreservesMetadata()
    {
        var visual = MakeVisual("call_meta", "meta.png", 3);
        var createdAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var msg = new ChatMessage(ChatRole.User, [visual.ToDataContent()])
        {
            MessageId = "msg-42",
            CreatedAt = createdAt,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropNewlyInjectedInMiddleware] = true
            }
        };
        var list = new List<ChatMessage> { msg };

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MultimodalToolInjectionChatClient.EnforceActiveImageWindow(list, 0));

        // StripImagesForTextOnlyModel clones via ReplaceImageDataContents and should preserve MessageId/CreatedAt
        MultimodalToolInjectionChatClient.StripImagesForTextOnlyModel(list);
        Assert.Equal("msg-42", list[0].MessageId);
        Assert.Equal(createdAt, list[0].CreatedAt);

        // TransformMessages clones via StripNewlyInjectedPropertyIfPresent and should preserve MessageId/CreatedAt
        var queue = new MultimodalAttachmentQueue();
        var transformed = MultimodalToolInjectionChatClient.TransformMessages([msg], queue);
        Assert.Equal("msg-42", transformed[0].MessageId);
        Assert.Equal(createdAt, transformed[0].CreatedAt);
    }

    [Fact]
    public void StripImagesForTextOnlyModel_SupportsCustomOmittedMarkerFormatter()
    {
        var visual = MakeVisual("call_custom_omit", "diagram.png", 4);
        var list = new List<ChatMessage>
        {
            new(ChatRole.User, [visual.ToDataContent()])
        };

        int omitted = MultimodalToolInjectionChatClient.StripImagesForTextOnlyModel(
            list,
            path => $"[Omitted custom: {path}]");

        Assert.Equal(1, omitted);
        Assert.Empty(list[0].Contents.OfType<DataContent>());
        var text = Assert.Single(list[0].Contents.OfType<TextContent>()).Text;
        Assert.Equal("[Omitted custom: diagram.png]", text);
    }

    [Fact]
    public void TransformMessages_DoesNotSkipCallIdMismatchWhenSourcePathMatches_AndAllowsLegacyPathOnlyMatch()
    {
        var queue = new MultimodalAttachmentQueue();
        var v1 = MakeVisual("call_1", "same.png", 1);
        var v2 = MakeVisual("call_2", "same.png", 2);
        queue.Stage(v1);
        queue.Stage(v2);

        // Case 1: tool run for call_2 followed by a visual user message belonging to call_1 (same SourcePath)
        var priorVisualUser = new ChatMessage(ChatRole.User,
        [
            new TextContent(VisionDefaults.FormatVisualHeader("same.png", "call_1", 800, 600)),
            v1.ToDataContent()
        ])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropIsInjectedVisual] = true,
                [VisionDefaults.PropInjectedCallIds] = new[] { "call_1" }
            }
        };

        var mismatchHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("call_2", "Loaded")]),
            priorVisualUser
        };

        var mismatchTransformed = MultimodalToolInjectionChatClient.TransformMessages(mismatchHistory, queue);
        Assert.Equal(3, mismatchTransformed.Count);
        Assert.Equal(ChatRole.User, mismatchTransformed[1].Role);
        var injectedDc = Assert.Single(mismatchTransformed[1].Contents.OfType<DataContent>());
        Assert.Equal("call_2", injectedDc.AdditionalProperties?[VisionDefaults.PropCallId]);

        // Case 2: parallel tool run (call_1 + call_2 on same.png) followed by a user message with only call_1
        var parallelHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "Loaded")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_2", "Loaded")]),
            priorVisualUser
        };

        var parallelTransformed = MultimodalToolInjectionChatClient.TransformMessages(parallelHistory, queue);
        Assert.Equal(4, parallelTransformed.Count);
        Assert.Equal(2, parallelTransformed[2].Contents.OfType<DataContent>().Count());

        // Case 3: legacy visual user message with DataContent(SourcePath = "same.png") and no CallId/PropInjectedCallIds
        var legacyDc = new DataContent(v2.Data, v2.MediaType)
        {
            Name = "same.png",
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropSourcePath] = "same.png"
            }
        };
        var legacyVisualUser = new ChatMessage(ChatRole.User, [legacyDc]);
        var legacyHistory = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("call_2", "Loaded")]),
            legacyVisualUser
        };

        var legacyTransformed = MultimodalToolInjectionChatClient.TransformMessages(legacyHistory, queue);
        Assert.Equal(2, legacyTransformed.Count);
        Assert.Same(legacyVisualUser, legacyTransformed[1]);
    }

    [Fact]
    public void GetService_ReturnsNullWhenServiceKeyIsNonNull()
    {
        var queue = new MultimodalAttachmentQueue();
        var inner = new DelegateChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));
        using var client = new MultimodalToolInjectionChatClient(inner, queue);

        Assert.Same(client, client.GetService(typeof(MultimodalToolInjectionChatClient)));
        Assert.Same(queue, client.GetService(typeof(IMultimodalAttachmentQueue)));
        Assert.Null(client.GetService(typeof(MultimodalToolInjectionChatClient), "custom-key"));
        Assert.Null(client.GetService(typeof(IMultimodalAttachmentQueue), "custom-key"));
    }

    [Fact]
    public void TransformMessages_DoesNotLetPairedUnkeyedTurnStealNewlyStagedUnkeyedVisuals()
    {
        // Case A: re-inspecting the same path ("panels/001.png") with updated bytes v2
        var queueA = new MultimodalAttachmentQueue();
        var v1 = new StagedVisualContent(
            CallId: null,
            SourcePath: "panels/001.png",
            MediaType: "image/png",
            WidthPx: 800,
            HeightPx: 600,
            Sha256: new string('1', 64),
            EstimatedTokens: VisionTokenEstimator.EstimateTokens(800, 600),
            Data: new byte[] { 0x89, 0x50, 0x4E, 0x47, 1 });
        queueA.Stage(v1);

        var turn1ResultA = VisionDefaults.FormatLoadedImageToolResult("panels/001.png", 800, 600, "image/png", v1.EstimatedTokens);
        var turn1HistoryA = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, turn1ResultA)])
        };
        var afterTurn1A = MultimodalToolInjectionChatClient.TransformMessages(turn1HistoryA, queueA);
        Assert.Equal(2, afterTurn1A.Count);

        var v2 = v1 with { Sha256 = new string('2', 64), Data = new byte[] { 0x89, 0x50, 0x4E, 0x47, 2 } };
        queueA.Stage(v2);

        var turn2HistoryA = new List<ChatMessage>(afterTurn1A)
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, turn1ResultA)])
        };
        var afterTurn2A = MultimodalToolInjectionChatClient.TransformMessages(turn2HistoryA, queueA);

        Assert.Equal(4, afterTurn2A.Count);
        var turn1DcA = Assert.Single(afterTurn2A[1].Contents.OfType<DataContent>());
        Assert.Equal(v1.Sha256, turn1DcA.AdditionalProperties?[VisionDefaults.PropSha256]);
        var turn2DcA = Assert.Single(afterTurn2A[3].Contents.OfType<DataContent>());
        Assert.Equal(v2.Sha256, turn2DcA.AdditionalProperties?[VisionDefaults.PropSha256]);

        // Case B: custom prefix ("Image ready") with no quoted path
        var queueB = new MultimodalAttachmentQueue("Image ready");
        var customV1 = v1 with { SourcePath = "panels/custom1.png" };
        queueB.Stage(customV1);

        var turn1HistoryB = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, "Image ready")])
        };
        var afterTurn1B = MultimodalToolInjectionChatClient.TransformMessages(turn1HistoryB, queueB);
        Assert.Equal(2, afterTurn1B.Count);

        var customV2 = v2 with { SourcePath = "panels/custom2.png" };
        queueB.Stage(customV2);

        var turn2HistoryB = new List<ChatMessage>(afterTurn1B)
        {
            new(ChatRole.Tool, [new FunctionResultContent(string.Empty, "Image ready")])
        };
        var afterTurn2B = MultimodalToolInjectionChatClient.TransformMessages(turn2HistoryB, queueB);

        Assert.Equal(4, afterTurn2B.Count);
        var turn1DcB = Assert.Single(afterTurn2B[1].Contents.OfType<DataContent>());
        Assert.Equal("panels/custom1.png", turn1DcB.AdditionalProperties?[VisionDefaults.PropSourcePath]);
        var turn2DcB = Assert.Single(afterTurn2B[3].Contents.OfType<DataContent>());
        Assert.Equal("panels/custom2.png", turn2DcB.AdditionalProperties?[VisionDefaults.PropSourcePath]);
    }
}
