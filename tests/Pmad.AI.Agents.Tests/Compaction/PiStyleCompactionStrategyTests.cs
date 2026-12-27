using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Pmad.AI.Agents.Compaction;
using Pmad.AI.Compaction;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Agents.Tests.Compaction;

public sealed class PiStyleCompactionStrategyTests
{
    private sealed class FakeSummarizerClient : IChatClient
    {
        private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> _handler;
        public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

        public FakeSummarizerClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> handler)
        {
            _handler = handler;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Calls.Add((list, options));
            return Task.FromResult(_handler(list, options));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static List<ChatMessage> BuildLongConversation(int turns, int fillerLength = 300)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a helpful assistant."),
            new(ChatRole.User, "INITIAL TASK ANCHOR: refactor module Alpha.")
        };

        for (int i = 0; i < turns; i++)
        {
            var body = new string((char)('a' + (i % 26)), fillerLength);
            messages.Add(new ChatMessage(ChatRole.Assistant, $"Turn {i} assistant: {body}"));
            messages.Add(new ChatMessage(ChatRole.User, $"Turn {i} user follow-up: {body}"));
        }

        return messages;
    }

    [Fact]
    public void ShouldCompact_UsesMeasuredBaselinePlusDelta_AndUnmaterializedVisionTokens()
    {
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 1000,
            ReserveTokens = 200, // threshold = 800
            KeepRecentTokens = 200
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null, NullLogger.Instance);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "hi"),
            new(ChatRole.Assistant, "hello")
        };
        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.False(strategy.ShouldCompact(index));

        // Server reports 750 input + 60 output = 810 projected (> 800)
        strategy.RecordMeasuredCallTokens(inputTokens: 750, outputTokens: 60, sentIncludedMessageCount: 2, responseMessageCount: 1);
        Assert.True(strategy.ShouldCompact(index));

        // Below threshold on baseline, but staged vision image pushes over 800
        strategy.RecordMeasuredCallTokens(inputTokens: 500, outputTokens: 10, sentIncludedMessageCount: 2, responseMessageCount: 1);
        Assert.False(strategy.ShouldCompact(index));

        var queue = new MultimodalAttachmentQueue();
        queue.Stage(new StagedVisualContent("call_img", "panels/001.png", VisionDefaults.MediaTypePng, 1024, 1024, "sha", 765, new byte[] { 1, 2, 3 }));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_img", "Loaded image")]));
        var indexWithImg = PiStyleCompactionStrategy.CreateIndex(messages);
        strategy.AttachMultimodalAttachmentQueue(queue);
        Assert.True(strategy.ShouldCompact(indexWithImg));
    }

    [Fact]
    public async Task CompactAsync_PreserveInitialUserAnchorTrue_KeepsSystemAndFirstUserAndStampsMetadata()
    {
        ChatOptions? capturedOptions = null;
        var summarizer = new FakeSummarizerClient((msgs, opts) =>
        {
            capturedOptions = opts;
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nRefactor Alpha\n\n## Progress\n### Done\n- [x] Step 1")])
            {
                Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 40 }
            };
        });

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 600,
            ReserveTokens = 100, // trigger = 500
            KeepRecentTokens = 150,
            SafetyMarginTokens = 100,
            PreserveInitialUserAnchor = true,
            SummaryMessageRole = ChatRole.Assistant,
            ConfigureSummarizerChatOptions = o => o.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None }
        };

        CompactionCheckpointNotification? notification = null;
        int compactingCalls = 0;
        var strategy = new PiStyleCompactionStrategy(options, summarizer)
        {
            OnCompacting = (_, _, _) => { compactingCalls++; return Task.CompletedTask; },
            OnCompacted = (n, _) => { notification = n; return Task.CompletedTask; }
        };

        var messages = BuildLongConversation(turns: 6, fillerLength: 250);
        var index = PiStyleCompactionStrategy.CreateIndex(messages);

        var compacted = await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None);

        Assert.True(compacted);
        Assert.Equal(1, compactingCalls);
        Assert.NotNull(notification);
        Assert.NotNull(capturedOptions);
        Assert.Equal(ReasoningEffort.None, capturedOptions!.Reasoning?.Effort);
        Assert.Equal(120, strategy.TotalSummarizerInputTokens);
        Assert.Equal(40, strategy.TotalSummarizerOutputTokens);

        var included = index.GetIncludedMessages().ToList();
        Assert.Equal(ChatRole.System, included[0].Role);
        Assert.Equal("INITIAL TASK ANCHOR: refactor module Alpha.", included[1].Text);
        Assert.Equal(ChatRole.Assistant, included[2].Role);
        Assert.True(PiStyleCompactionStrategy.IsCompactionCheckpointMessage(included[2]));
        Assert.True(included[2].AdditionalProperties?[CompactionMessageGroup.SummaryPropertyKey] is true);
    }

    [Fact]
    public async Task CompactAsync_PreserveInitialUserAnchorFalse_CompactsFromFirstUserTurn()
    {
        var summarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nRolling summary")]));

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 600,
            ReserveTokens = 100,
            KeepRecentTokens = 150,
            SafetyMarginTokens = 100,
            PreserveInitialUserAnchor = false
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);

        // No system prompt: summary must be inserted at index 0 and original user message evicted
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "OLD TOPIC ONE: " + new string('a', 800)),
            new(ChatRole.Assistant, "OLD ANSWER ONE: " + new string('b', 800)),
            new(ChatRole.User, "OLD TOPIC TWO: " + new string('c', 800)),
            new(ChatRole.Assistant, "OLD ANSWER TWO: " + new string('d', 800)),
            new(ChatRole.User, "NEW TOPIC: final question"),
            new(ChatRole.Assistant, "NEW ANSWER: latest reply")
        };

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        var compacted = await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None);

        Assert.True(compacted);
        var included = index.GetIncludedMessages().ToList();
        Assert.True(PiStyleCompactionStrategy.IsCompactionCheckpointMessage(included[0]));
        Assert.DoesNotContain(included, m => m.Text?.StartsWith("OLD TOPIC ONE:", StringComparison.Ordinal) == true);
        Assert.Contains(included, m => m.Text == "NEW ANSWER: latest reply");
    }

    [Fact]
    public async Task CompactAsync_IterativeCompaction_CarriesForwardPreviousSummaryAndFileOps()
    {
        var seenPrompts = new List<string>();
        int call = 0;
        var summarizer = new FakeSummarizerClient((msgs, _) =>
        {
            seenPrompts.Add(msgs.Last().Text ?? string.Empty);
            call++;
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, $"## Goal\nGoal v{call}\n\n## Progress\n### Done\n- [x] Done {call}")]);
        });

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 700,
            ReserveTokens = 100, // trigger = 600
            KeepRecentTokens = 120,
            SafetyMarginTokens = 80,
            DebounceTurnCooldown = 1,
            DebounceTokenDelta = 50,
            TrackFileOperations = true
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "Task"),
            new(ChatRole.Assistant, [new FunctionCallContent("r1", "read_file", new Dictionary<string, object?> { ["path"] = "docs/spec.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("r1", new string('s', 1200))]),
            new(ChatRole.Assistant, [new FunctionCallContent("w1", "edit_file", new Dictionary<string, object?> { ["path"] = "src/core.cs" })]),
            new(ChatRole.Tool, [new FunctionResultContent("w1", new string('e', 1200))]),
            new(ChatRole.User, "Next step " + new string('n', 800)),
            new(ChatRole.Assistant, "Working " + new string('w', 800))
        };

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

        var firstIncluded = index.GetIncludedMessages().ToList();
        Assert.Contains(firstIncluded, m => m.Text?.Contains("<read-files>\ndocs/spec.md\n</read-files>") == true);
        Assert.Contains(firstIncluded, m => m.Text?.Contains("<modified-files>\nsrc/core.cs\n</modified-files>") == true);

        // Append more turns and compact again
        firstIncluded.Add(new ChatMessage(ChatRole.User, "Second wave " + new string('x', 800)));
        firstIncluded.Add(new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("e2", "write_file", new Dictionary<string, object?> { ["path"] = "src/new.cs" })
        ]));
        firstIncluded.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("e2", new string('y', 800))]));
        firstIncluded.Add(new ChatMessage(ChatRole.User, "Verify " + new string('v', 400)));
        firstIncluded.Add(new ChatMessage(ChatRole.Assistant, "Done verifying"));

        var index2 = PiStyleCompactionStrategy.CreateIndex(firstIncluded);
        Assert.True(await strategy.CompactAsync(index2, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(2, seenPrompts.Count);
        Assert.Contains("<previous-summary>", seenPrompts[1]);

        var secondSummary = index2.GetIncludedMessages().First(m => PiStyleCompactionStrategy.IsCompactionCheckpointMessage(m)).Text!;
        Assert.Contains("docs/spec.md", secondSummary);
        Assert.Contains("src/core.cs", secondSummary);
        Assert.Contains("src/new.cs", secondSummary);
    }

    [Fact]
    public async Task CompactAsync_FallsBackDeterministically_OnSummarizerErrorOrToolCall()
    {
        var toolCallSummarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("bad", "delete_file")])]));

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 500,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50
        };
        var strategy = new PiStyleCompactionStrategy(options, toolCallSummarizer);
        var index = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 4, fillerLength: 250));

        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));
        var summary = index.GetIncludedMessages().First(m => PiStyleCompactionStrategy.IsCompactionCheckpointMessage(m)).Text!;
        Assert.Contains("## Goal", summary);
        Assert.Contains("## Key Decisions", summary);

        // Custom deterministic fallback builder
        var throwingSummarizer = new FakeSummarizerClient((_, _) => throw new InvalidOperationException("boom"));
        options.DeterministicFallbackSummaryBuilder = (msgs, prev) => $"## Goal\nCUSTOM FALLBACK ({msgs.Count} msgs)";
        var customStrategy = new PiStyleCompactionStrategy(options, throwingSummarizer);
        var index2 = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 4, fillerLength: 250));

        Assert.True(await customStrategy.CompactAsync(index2, NullLogger.Instance, CancellationToken.None));
        var customSummary = index2.GetIncludedMessages().First(m => PiStyleCompactionStrategy.IsCompactionCheckpointMessage(m)).Text!;
        Assert.Contains("CUSTOM FALLBACK", customSummary);
    }

    [Fact]
    public async Task CompactAsync_RespectsDebounceCooldown_AndColdResumeGate()
    {
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 800,
            ReserveTokens = 150, // trigger = 650
            KeepRecentTokens = 120,
            SafetyMarginTokens = 80,
            DebounceTurnCooldown = 5,
            DebounceTokenDelta = 5000,
            ColdResumeThresholdTokens = 300
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null);

        // Cold resume below threshold disarms without compacting
        var small = new List<ChatMessage>
        {
            new(ChatRole.System, "s"),
            new(ChatRole.User, "u"),
            new(ChatRole.Assistant, "a")
        };
        var smallIndex = PiStyleCompactionStrategy.CreateIndex(small);
        strategy.ArmColdResumeCompaction();
        Assert.False(strategy.ShouldCompact(smallIndex));
        Assert.False(strategy.IsColdResumeCompactionArmed);

        // First compaction succeeds
        var messages = BuildLongConversation(turns: 5, fillerLength: 300);
        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

        // Second compaction with small delta and low turns is skipped by debounce (not emergency)
        var included = index.GetIncludedMessages().ToList();
        included.Add(new ChatMessage(ChatRole.User, "short " + new string('z', 200)));
        included.Add(new ChatMessage(ChatRole.Assistant, "ok"));
        var index2 = PiStyleCompactionStrategy.CreateIndex(included);
        Assert.False(await strategy.CompactAsync(index2, NullLogger.Instance, CancellationToken.None));

        // Arming cold resume bypasses debounce when above ColdResumeThresholdTokens
        strategy.ArmColdResumeCompaction();
        Assert.True(strategy.ShouldCompact(index2));
        Assert.True(await strategy.CompactAsync(index2, NullLogger.Instance, CancellationToken.None));
        Assert.False(strategy.IsColdResumeCompactionArmed);
    }

    [Fact]
    public async Task CompactEmergencyAsync_CompactsListInPlace_AndEvictsOldestImages()
    {
        var queue = new MultimodalAttachmentQueue();
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task")
        };

        for (int i = 0; i < 4; i++)
        {
            var callId = $"img_{i}";
            var img = new DataContent(new byte[] { 1, 2, 3, 4 }, VisionDefaults.MediaTypePng)
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [VisionDefaults.PropSourcePath] = $"panels/00{i}.png",
                    [VisionDefaults.PropCallId] = callId,
                    [VisionDefaults.PropWidthPx] = 512,
                    [VisionDefaults.PropHeightPx] = 512
                }
            };
            queue.Stage(new StagedVisualContent(callId, $"panels/00{i}.png", VisionDefaults.MediaTypePng, 512, 512, $"sha{i}", 255, new byte[] { 1, 2, 3, 4 }));
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, "vision")]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, "Loaded"), img]));
        }
        messages.Add(new ChatMessage(ChatRole.User, "final question " + new string('q', 600)));
        messages.Add(new ChatMessage(ChatRole.Assistant, "final answer " + new string('a', 600)));

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 2000,
            ReserveTokens = 200,
            KeepRecentTokens = 500,
            SafetyMarginTokens = 100,
            MaxImagesInActiveWindow = 1
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null);
        strategy.AttachMultimodalAttachmentQueue(queue);

        var success = await strategy.CompactEmergencyAsync(messages);
        Assert.True(success);
        Assert.Contains(messages, m => PiStyleCompactionStrategy.IsCompactionCheckpointMessage(m));

        var remainingImages = messages
            .SelectMany(m => m.Contents.OfType<DataContent>())
            .Count(dc => dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType));
        Assert.True(remainingImages <= 1);
    }

    [Fact]
    public async Task CompactAsync_NeverOrphansToolResultWhenCutting()
    {
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 800,
            ReserveTokens = 150,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 100
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "1.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('1', 1200))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["path"] = "2.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('2', 1200))]),
            new(ChatRole.Assistant, [new FunctionCallContent("c3", "read_file", new Dictionary<string, object?> { ["path"] = "3.md" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c3", new string('3', 1200))]),
            new(ChatRole.User, "wrap up"),
            new(ChatRole.Assistant, "all done")
        };

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

        var included = index.GetIncludedMessages().ToList();
        var liveCalls = included
            .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Select(c => c.CallId)
            .ToHashSet(StringComparer.Ordinal);
        var liveResults = included
            .SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.CallId)
            .ToList();

        Assert.All(liveResults, callId => Assert.Contains(callId, liveCalls));
    }

    [Fact]
    public async Task CompactEmergencyAsync_ReturnsFalseAndRollsBackWhenContextDoesNotShrink()
    {
        var summarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, new string('S', 5000))]));

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 1000,
            ReserveTokens = 100,
            KeepRecentTokens = 200,
            SafetyMarginTokens = 100
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizer);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "short task"),
            new(ChatRole.Assistant, "short reply 1"),
            new(ChatRole.User, "short follow-up"),
            new(ChatRole.Assistant, "short reply 2")
        };
        var originalCount = messages.Count;

        var success = await strategy.CompactEmergencyAsync(messages);
        Assert.False(success);
        Assert.Equal(originalCount, messages.Count);
        Assert.DoesNotContain(messages, m => PiStyleCompactionStrategy.IsCompactionCheckpointMessage(m));
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task CompactAsync_IterativeWithPreserveInitialUserAnchorFalse_LiveAndRebuiltIndexes()
    {
        var summarizer = new FakeSummarizerClient((msgs, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nRolling state\n\n## Progress\n### Done\n- [x] Kept")]));

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 700,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 60,
            DebounceTurnCooldown = 1,
            DebounceTokenDelta = 50,
            PreserveInitialUserAnchor = false
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);

        // Live index without leading system message: summary sits at index 0
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "topic 1 " + new string('a', 900)),
            new(ChatRole.Assistant, "reply 1 " + new string('b', 900)),
            new(ChatRole.User, "topic 2 " + new string('c', 900)),
            new(ChatRole.Assistant, "reply 2 " + new string('d', 900)),
            new(ChatRole.User, "topic 3"),
            new(ChatRole.Assistant, "reply 3")
        };
        var liveIndex = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.True(await strategy.CompactAsync(liveIndex, NullLogger.Instance, CancellationToken.None));

        // Append more turns onto rebuilt index (summary at index 0, no system message)
        var rebuilt = liveIndex.GetIncludedMessages().ToList();
        rebuilt.Add(new ChatMessage(ChatRole.User, "topic 4 " + new string('e', 900)));
        rebuilt.Add(new ChatMessage(ChatRole.Assistant, "reply 4 " + new string('f', 900)));
        rebuilt.Add(new ChatMessage(ChatRole.User, "topic 5 " + new string('g', 900)));
        rebuilt.Add(new ChatMessage(ChatRole.Assistant, "reply 5"));

        var rebuiltIndex = PiStyleCompactionStrategy.CreateIndex(rebuilt);
        Assert.True(await strategy.CompactAsync(rebuiltIndex, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(2, summarizer.Calls.Count);
        Assert.Contains("<previous-summary>", summarizer.Calls[1].Messages.Last().Text!);

        // Also test live index where excluded groups remain between summary and active turns
        liveIndex.InsertGroup(liveIndex.Groups.Count, CompactionGroupKind.User, [new ChatMessage(ChatRole.User, "topic 6 " + new string('h', 900))], null);
        liveIndex.InsertGroup(liveIndex.Groups.Count, CompactionGroupKind.AssistantText, [new ChatMessage(ChatRole.Assistant, "reply 6 " + new string('i', 900))], null);
        liveIndex.InsertGroup(liveIndex.Groups.Count, CompactionGroupKind.User, [new ChatMessage(ChatRole.User, "topic 7")], null);
        liveIndex.InsertGroup(liveIndex.Groups.Count, CompactionGroupKind.AssistantText, [new ChatMessage(ChatRole.Assistant, "reply 7")], null);
        Assert.True(await strategy.CompactAsync(liveIndex, NullLogger.Instance, CancellationToken.None));
    }

    [Fact]
    public async Task CompactAsync_CustomTemplateAndPreamble_PreservesAllSectionsAcrossIterations()
    {
        var seenPrev = new List<string>();
        var summarizer = new FakeSummarizerClient((msgs, _) =>
        {
            var body = msgs.Last().Text ?? string.Empty;
            seenPrev.Add(body);
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Story State\nAct 2\n\n## Goal\nFinish scene 4")]);
        });

        const string customHeader = "[COMICGEN CHECKPOINT]";
        const string customPreamble = "[COMICGEN CHECKPOINT]\nLine two of preamble\n\nSummary follows:\n";
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 700,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 60,
            DebounceTurnCooldown = 1,
            DebounceTokenDelta = 50,
            CheckpointHeader = customHeader,
            CheckpointPreamble = customPreamble,
            SummarizationPromptTemplate = "Emit ## Story State then ## Goal",
            UpdateSummarizationPromptTemplate = "Roll forward ## Story State then ## Goal",
            TrackFileOperations = false
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);
        var idx1 = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 5, fillerLength: 400));
        Assert.True(await strategy.CompactAsync(idx1, NullLogger.Instance, CancellationToken.None));

        var msgs2 = idx1.GetIncludedMessages().ToList();
        msgs2.Add(new ChatMessage(ChatRole.User, "more " + new string('m', 1200)));
        msgs2.Add(new ChatMessage(ChatRole.Assistant, "ok " + new string('o', 1200)));
        msgs2.Add(new ChatMessage(ChatRole.User, "last"));
        msgs2.Add(new ChatMessage(ChatRole.Assistant, "done"));

        var idx2 = PiStyleCompactionStrategy.CreateIndex(msgs2);
        Assert.True(await strategy.CompactAsync(idx2, NullLogger.Instance, CancellationToken.None));

        // The second summarizer call must contain "## Story State" (must NOT be sliced off before "## Goal")
        // and must NOT duplicate the custom preamble inside <previous-summary>.
        Assert.Contains("## Story State\nAct 2", seenPrev[1]);
        Assert.DoesNotContain("Line two of preamble", seenPrev[1]);
    }

    [Fact]
    public async Task CompactAsync_CustomEvictionMarkerAndEmergencyRollback_DoNotInflateOrMutate()
    {
        // Custom eviction marker without VisionDefaults.EvictedImageMarkerPrefix
        var imgBytes = new byte[80_000]; // % 4 == 0
        var img = new DataContent(imgBytes, VisionDefaults.MediaTypePng)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropSourcePath] = "panels/big.png",
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };

        CompactionCheckpointNotification? notif = null;
        var strategy = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 1200,
            ReserveTokens = 200, // trigger = 1000
            KeepRecentTokens = 700,
            SafetyMarginTokens = 50,
            MaxImagesInActiveWindow = 1,
            EvictedImageMarkerFormatter = p => $"<dropped:{p}>"
        })
        {
            OnCompacted = (n, _) => { notif = n; return Task.CompletedTask; }
        };

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.User, "old " + new string('o', 2600)),
            new(ChatRole.Assistant, [img]),
            new(ChatRole.Assistant, [new DataContent(imgBytes, VisionDefaults.MediaTypePng) { AdditionalProperties = new AdditionalPropertiesDictionary { [VisionDefaults.PropSourcePath] = "panels/new.png", [VisionDefaults.PropWidthPx] = 512, [VisionDefaults.PropHeightPx] = 512 } }]),
            new(ChatRole.User, "final")
        };

        var idx = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.True(await strategy.CompactAsync(idx, NullLogger.Instance, CancellationToken.None));
        Assert.NotNull(notif);
        // Verify custom eviction marker was actually emitted and did NOT inflate to 80_000 / 4 = 20_000 tokens
        Assert.Contains(notif!.IncludedMessages, m => m.Text?.Contains("<dropped:panels/big.png>") == true);
        Assert.True(notif.PostCompactionTokens < 1000);
        // Subsequent projections on the same live CompactionMessageIndex must stay accurate (no fallback to raw bytes / 4)
        Assert.True(strategy.CalculateProjectedPromptTokens(idx) < 1000);

        // Emergency rollback must revert clamped tool results AND not invoke OnCompacted
        var hugeToolText = new string('T', 10_000);
        var rollbackToolMsg = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("r1", hugeToolText)]);
        var rollbackMessages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "short task"),
            new(ChatRole.Assistant, [new FunctionCallContent("r1", "read_file", new Dictionary<string, object?> { ["path"] = "x.md" })]),
            rollbackToolMsg,
            new(ChatRole.Assistant, "done")
        };

        bool compactedFired = false;
        var bloatedSummarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, new string('S', 14_000))]));
        var rollbackStrategy = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 2000,
            ReserveTokens = 100,
            KeepRecentTokens = 200,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200
        }, bloatedSummarizer)
        {
            OnCompacted = (_, _) => { compactedFired = true; return Task.CompletedTask; }
        };

        Assert.False(await rollbackStrategy.CompactEmergencyAsync(rollbackMessages));
        Assert.False(compactedFired);
        Assert.Equal(hugeToolText, rollbackToolMsg.Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task CompactAsync_NoOpLeavesOversizedToolResultUntouched_AndTrailingToolResultBailsOut()
    {
        var hugeToolText = new string('R', 10_000);
        var toolMsg = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", hugeToolText)]);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.md" })]),
            toolMsg
        };

        var strategy = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 1000,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200
        });

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        // Trailing tool result with no following turn -> cannot compact safely; must not mutate toolMsg
        Assert.False(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));
        Assert.Equal(hugeToolText, toolMsg.Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task CompactAsync_SharedQueueNotPruned_JsonElementRecognized_LoggerForwarded_AndResetWorks()
    {
        var queue = new MultimodalAttachmentQueue();
        queue.Stage(new StagedVisualContent("other_thread_img", "other.png", VisionDefaults.MediaTypePng, 512, 512, "sha_other", 255, new byte[] { 1, 2, 3 }));

        var mafLogger = new CapturingLogger();
        var options = PiStyleCompactionOptions.CreateForContextWindow(8_192, modelId: "qwen3");
        Assert.True(options.TriggerThresholdTokens > 1);
        options.ContextWindowTokens = 600;
        options.ReserveTokens = 100;
        options.KeepRecentTokens = 100;
        options.SafetyMarginTokens = 50;
        options.PruneAttachedMultimodalQueue = false;
        options.TokenEstimatorModelId = "qwen3";
        options.SummarizerModelId = "fast-summarizer";
        options.SummaryMessageRole = ChatRole.Assistant;

        ChatOptions? seenOpts = null;
        var summarizer = new FakeSummarizerClient((_, opts) =>
        {
            seenOpts = opts;
            return new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nDone")]);
        });

        var strategy = new PiStyleCompactionStrategy(options, summarizer, logger: null);
        strategy.AttachMultimodalAttachmentQueue(queue);

        var idx = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 5, fillerLength: 400));
        Assert.True(await strategy.CompactAsync(idx, mafLogger, CancellationToken.None));
        Assert.Equal("fast-summarizer", seenOpts?.ModelId);
        Assert.NotEmpty(mafLogger.Messages);

        // Staged image for another thread must survive when PruneAttachedMultimodalQueue = false
        var remaining = queue.EstimateUnmaterializedVisualTokens(
            [new ChatMessage(ChatRole.Tool, [new FunctionResultContent("other_thread_img", "Loaded")])]);
        Assert.True(remaining > 0);

        // ResetSessionState clears debounce and measured baseline
        Assert.True(strategy.LastCompactedTurnCount >= 0);
        strategy.ResetSessionState();
        Assert.Equal(-1, strategy.LastCompactedTurnCount);
        Assert.Equal(0, strategy.LastMeasuredInputTokens);

        // JsonElement(True) summary property round-trip detection
        var jsonTrue = System.Text.Json.JsonDocument.Parse("true").RootElement.Clone();
        var deserializedSummary = new ChatMessage(ChatRole.Assistant, "plain summary text")
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [CompactionMessageGroup.SummaryPropertyKey] = jsonTrue
            }
        };
        Assert.True(PiStyleCompactionStrategy.IsCompactionCheckpointMessage(deserializedSummary));

        // ResolveEffectiveMaxSummarizerInputTokens clamps 96k down to small window headroom
        var smallOpts = PiStyleCompactionOptions.CreateForContextWindow(16_384);
        Assert.True(PiStyleCompactionStrategy.ResolveEffectiveMaxSummarizerInputTokens(smallOpts) <= 16_384);
    }

    [Fact]
    public async Task CompactEmergencyAsync_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancellingSummarizer = new FakeSummarizerClient((_, _) => throw new OperationCanceledException(cts.Token));
        var strategy = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 600,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50
        }, cancellingSummarizer);

        var messages = BuildLongConversation(turns: 5, fillerLength: 400);
        await Assert.ThrowsAsync<OperationCanceledException>(() => strategy.CompactEmergencyAsync(messages, cts.Token));
    }

    [Fact]
    public async Task CompactAsync_EnforcePostCompactionTokenCeiling_ProgressivelyClampsAlreadyClampedToolResultWithoutStackingMarkers()
    {
        var summarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nShort summary")]));

        var toolResult = new FunctionResultContent("c_recent", new string('Z', 5_000));
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.User, "old turn " + new string('o', 1_500)),
            new(ChatRole.Assistant, "old reply " + new string('a', 1_500)),
            new(ChatRole.Assistant, [new FunctionCallContent("c_recent", "read_file", new Dictionary<string, object?> { ["path"] = "big.log" })]),
            new(ChatRole.Tool, [toolResult]),
            new(ChatRole.User, "wrap up")
        };

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 900,
            ReserveTokens = 100, // trigger = 800
            KeepRecentTokens = 250,
            SafetyMarginTokens = 50,
            MaxCompactedContextTokens = 450,
            EmergencyToolResultMaxChars = 3_000,
            ToolResultMaxChars = 2_000
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);
        var index = PiStyleCompactionStrategy.CreateIndex(messages);

        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

        var finalText = toolResult.Result?.ToString() ?? string.Empty;
        Assert.Contains(ModelCalibratedTokenEstimator.ClampedOutputMarker, finalText);
        // Must have progressively clamped below the initial 2,000-char Tier-2 target
        Assert.True(finalText.Length < 1_500, $"Expected progressive clamp below 1,500 chars, got {finalText.Length}");
        // Must not stack multiple clamp markers
        var markerCount = finalText.Split(ModelCalibratedTokenEstimator.ClampedOutputMarker, StringSplitOptions.None).Length - 1;
        Assert.Equal(1, markerCount);
    }

    [Fact]
    public async Task CompactAsync_OnCompactingOrFallbackBuilderException_RevertsClampedToolResults()
    {
        static List<ChatMessage> CreateHistoryWithLargeToolResult(out FunctionResultContent frc, string hugeText)
        {
            frc = new FunctionResultContent("c1", hugeText);
            return
            [
                new ChatMessage(ChatRole.System, "sys"),
                new ChatMessage(ChatRole.User, "task"),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.md" })]),
                new ChatMessage(ChatRole.Tool, [frc]),
                new ChatMessage(ChatRole.User, "recent"),
                new ChatMessage(ChatRole.Assistant, "done")
            ];
        }

        var hugeText = new string('H', 10_000);

        // 1. OnCompacting throws non-cancellation exception
        var history1 = CreateHistoryWithLargeToolResult(out var frc1, hugeText);
        var strategy1 = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 800,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200
        })
        {
            OnCompacting = (_, _, _) => throw new InvalidOperationException("hook failed")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            strategy1.CompactAsync(PiStyleCompactionStrategy.CreateIndex(history1), NullLogger.Instance, CancellationToken.None).AsTask());
        Assert.Equal(hugeText, frc1.Result);

        // 2. OnCompacting cancels
        using var cts = new CancellationTokenSource();
        var history2 = CreateHistoryWithLargeToolResult(out var frc2, hugeText);
        var strategy2 = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 800,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200
        })
        {
            OnCompacting = (_, _, ct) => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            strategy2.CompactAsync(PiStyleCompactionStrategy.CreateIndex(history2), NullLogger.Instance, cts.Token).AsTask());
        Assert.Equal(hugeText, frc2.Result);

        // 3. DeterministicFallbackSummaryBuilder throws
        var history3 = CreateHistoryWithLargeToolResult(out var frc3, hugeText);
        var strategy3 = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 800,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200,
            DeterministicFallbackSummaryBuilder = (_, _) => throw new InvalidOperationException("fallback failed")
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            strategy3.CompactAsync(PiStyleCompactionStrategy.CreateIndex(history3), NullLogger.Instance, CancellationToken.None).AsTask());
        Assert.Equal(hugeText, frc3.Result);
    }

    [Fact]
    public async Task CompactEmergencyAsync_PrefersExplicitLoggerOverConstructorLogger()
    {
        var ctorLogger = new CapturingLogger();
        var explicitLogger = new CapturingLogger();
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 600,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null, ctorLogger);
        var index = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 5, fillerLength: 400));

        Assert.True(await strategy.CompactEmergencyAsync(index, explicitLogger, CancellationToken.None));
        Assert.NotEmpty(explicitLogger.Messages);
        Assert.Empty(ctorLogger.Messages);
    }

    [Fact]
    public void Compatibility_MethodGroupsDefaultPreambleAndOptionsAdditionalProperties()
    {
        var options = new PiStyleCompactionOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["resolution_source"] = "AgentProfile" }
        };
        Assert.Equal("PiStyleCompaction", PiStyleCompactionOptions.DefaultExcludeReason);
        Assert.Equal(PiStyleCompactionOptions.DefaultExcludeReason, options.ExcludeReason);
        Assert.Equal(PiStyleCompactionPrompts.DefaultCheckpointPreamble, options.ResolveEffectiveCheckpointPreamble());
        Assert.StartsWith(ConversationSerializer.DefaultCheckpointHeader, PiStyleCompactionPrompts.DefaultCheckpointPreamble, StringComparison.Ordinal);

        var strategy = new PiStyleCompactionStrategy(options);
        options.AdditionalProperties["resolution_source"] = "Mutated";
        Assert.Equal("AgentProfile", strategy.Options.AdditionalProperties?["resolution_source"]);

        var snapshot = strategy.Options;
        snapshot.AdditionalProperties!["resolution_source"] = "MutatedSnapshot";
        Assert.Equal("AgentProfile", strategy.Options.AdditionalProperties?["resolution_source"]);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "hello"),
            new(ChatRole.User, $"{PiStyleCompactionPrompts.DefaultCheckpointPreamble}## Goal\nTest")
        };
        Assert.Contains(messages, PiStyleCompactionStrategy.IsCompactionCheckpointMessage);
        Assert.Same(messages[1], messages.LastOrDefault(PiStyleCompactionStrategy.IsCompactionCheckpointMessage));

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        Assert.Contains(index.Groups, PiStyleCompactionStrategy.IsSummaryGroup);
    }

    [Fact]
    public async Task CompactAsync_ConstructorLoggerPreferredOverNullLoggerFromMaf()
    {
        var ctorLogger = new CapturingLogger();
        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 600,
            ReserveTokens = 100,
            KeepRecentTokens = 100,
            SafetyMarginTokens = 50
        };
        var strategy = new PiStyleCompactionStrategy(options, summarizerClient: null, ctorLogger);
        var index = PiStyleCompactionStrategy.CreateIndex(BuildLongConversation(turns: 5, fillerLength: 400));

        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));
        Assert.Contains(ctorLogger.Messages, m => m.Contains("Pi-style context compaction succeeded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompactAsync_ToolOutputContainingClampedMarkerLiteralInBody_IsStillClamped()
    {
        var summarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nShort summary")]));

        var fileContentWithMarkerLiteral = "const string m = \"... [Output clamped to \";\n" + new string('X', 10_000);
        var toolResult = new FunctionResultContent("c_marker", fileContentWithMarkerLiteral);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.User, "old turn " + new string('o', 1_500)),
            new(ChatRole.Assistant, "old reply " + new string('a', 1_500)),
            new(ChatRole.Assistant, [new FunctionCallContent("c_marker", "read_file", new Dictionary<string, object?> { ["path"] = "Estimator.cs" })]),
            new(ChatRole.Tool, [toolResult]),
            new(ChatRole.User, "wrap up")
        };

        var options = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 900,
            ReserveTokens = 100,
            KeepRecentTokens = 250,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200
        };

        var strategy = new PiStyleCompactionStrategy(options, summarizer);
        var index = PiStyleCompactionStrategy.CreateIndex(messages);

        Assert.True(await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

        var clampedText = toolResult.Result?.ToString() ?? string.Empty;
        Assert.True(clampedText.Length < 500, $"Expected clamped length < 500, got {clampedText.Length}");
        Assert.EndsWith($"{ModelCalibratedTokenEstimator.ClampedOutputMarker}200 characters]", clampedText, StringComparison.Ordinal);

        // Verify progressive ceiling clamping shrinks further without stacking trailing clamp markers
        var toolResult2 = new FunctionResultContent("c_marker_2", fileContentWithMarkerLiteral);
        var messages2 = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.User, "old turn " + new string('o', 1_500)),
            new(ChatRole.Assistant, "old reply " + new string('a', 1_500)),
            new(ChatRole.Assistant, [new FunctionCallContent("c_marker_2", "read_file", new Dictionary<string, object?> { ["path"] = "Estimator.cs" })]),
            new(ChatRole.Tool, [toolResult2]),
            new(ChatRole.User, "wrap up")
        };

        var progressiveOptions = new PiStyleCompactionOptions
        {
            ContextWindowTokens = 900,
            ReserveTokens = 100,
            KeepRecentTokens = 250,
            SafetyMarginTokens = 50,
            MaxCompactedContextTokens = 450,
            EmergencyToolResultMaxChars = 3_000,
            ToolResultMaxChars = 2_000
        };

        var progressiveStrategy = new PiStyleCompactionStrategy(progressiveOptions, summarizer);
        var progressiveIndex = PiStyleCompactionStrategy.CreateIndex(messages2);

        Assert.True(await progressiveStrategy.CompactAsync(progressiveIndex, NullLogger.Instance, CancellationToken.None));

        var progressiveClamped = toolResult2.Result?.ToString() ?? string.Empty;
        Assert.True(progressiveClamped.Length < 1_500, $"Expected progressive clamp below 1,500 chars, got {progressiveClamped.Length}");
        // Only the original literal in the file body plus one trailing clamp marker (never stacked)
        var markerCount = progressiveClamped.Split(ModelCalibratedTokenEstimator.ClampedOutputMarker, StringSplitOptions.None).Length - 1;
        Assert.Equal(2, markerCount);
    }

    [Fact]
    public async Task CompactAsync_EvictedImageMarkerFormatterException_RollsBackAllMutationsExclusionsAndSummary()
    {
        static DataContent CreateImage(string path) => new(new byte[] { 1, 2, 3, 4 }, VisionDefaults.MediaTypePng)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropSourcePath] = path,
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };

        var img1 = CreateImage("panels/001.png");
        var img2 = CreateImage("panels/002.png");
        var img3 = CreateImage("panels/003.png");
        var hugeToolText = new string('T', 10_000);
        var toolResult = new FunctionResultContent("r1", hugeToolText);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "sys"),
            new(ChatRole.User, "task"),
            new(ChatRole.User, "old " + new string('o', 1_500)),
            new(ChatRole.Assistant, [new FunctionCallContent("r1", "read_file", new Dictionary<string, object?> { ["path"] = "x.md" })]),
            new(ChatRole.Tool, [toolResult]),
            new(ChatRole.Assistant, [img1]),
            new(ChatRole.Assistant, [img2]),
            new(ChatRole.Assistant, [img3]),
            new(ChatRole.User, "final")
        };

        int formatterCalls = 0;
        var summarizer = new FakeSummarizerClient((_, _) =>
            new ChatResponse([new ChatMessage(ChatRole.Assistant, "## Goal\nShort")]));
        var strategy = new PiStyleCompactionStrategy(new PiStyleCompactionOptions
        {
            ContextWindowTokens = 1_500,
            ReserveTokens = 200,
            KeepRecentTokens = 1_100,
            SafetyMarginTokens = 50,
            EmergencyToolResultMaxChars = 500,
            ToolResultMaxChars = 200,
            MaxImagesInActiveWindow = 1,
            EvictedImageMarkerFormatter = path =>
            {
                formatterCalls++;
                if (formatterCalls == 2)
                {
                    throw new InvalidOperationException("formatter boom");
                }
                return $"<evicted:{path}>";
            }
        }, summarizer);

        var index = PiStyleCompactionStrategy.CreateIndex(messages);
        var originalGroupCount = index.Groups.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None).AsTask());

        Assert.Equal(2, formatterCalls);
        Assert.Equal(originalGroupCount, index.Groups.Count);
        Assert.DoesNotContain(index.Groups, g => g.Kind == CompactionGroupKind.Summary);
        Assert.All(index.Groups, g =>
        {
            Assert.False(g.IsExcluded);
            Assert.Null(g.ExcludeReason);
        });
        Assert.Equal(hugeToolText, toolResult.Result);

        var remainingImages = index.Groups
            .SelectMany(g => g.Messages)
            .SelectMany(m => m.Contents.OfType<DataContent>())
            .ToList();
        Assert.Equal(3, remainingImages.Count);
        Assert.Same(img1, remainingImages[0]);
        Assert.Same(img2, remainingImages[1]);
        Assert.Same(img3, remainingImages[2]);
    }
}
