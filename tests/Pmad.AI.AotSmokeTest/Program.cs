using System.Buffers.Binary;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Pmad.AI;
using Pmad.AI.Compaction;
using Pmad.AI.Guardrails;
using Pmad.AI.Healing;
using Pmad.AI.OpenAI;
using Pmad.AI.Reasoning;
using Pmad.AI.Tokens;
using Pmad.AI.Tools;
using Pmad.AI.Transcripts;
using Pmad.AI.Vision;
using Pmad.AI.Vision.ImageSharp;
using OpenAiChatCompletion = OpenAI.Chat.ChatCompletion;
using OpenAiChatTokenUsage = OpenAI.Chat.ChatTokenUsage;
using OpenAiStreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;

namespace Pmad.AI.AotSmokeTest;

public record SmokeArgs(string Query, int Count);

[JsonSerializable(typeof(SmokeArgs))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
internal partial class SmokeJsonContext : JsonSerializerContext
{
}

public static class Program
{
    public static async Task<int> Main()
    {
        Console.WriteLine("[AOT Smoke Test] Starting Native AOT smoke test...");

        // 1. ToolCallHealingTransform
        var healed = ToolCallHealingTransform.HealResponseText("{\"choices\":[{\"message\":{\"content\":\"<tool_call>{\\\"name\\\":\\\"search\\\",\\\"arguments\\\":{\\\"query\\\":\\\"hello\\\",}}</tool_call>\"}}]}");
        if (!healed.Contains("\"tool_calls\""))
        {
            throw new InvalidOperationException("ToolCallHealingTransform failed: " + healed);
        }
        Console.WriteLine("✓ ToolCallHealingTransform verified");

        // 2. ReadOnlyCommandValidator
        var bashValidator = new ReadOnlyCommandValidator(new ReadOnlyCommandValidatorOptions
        {
            Dialect = ShellDialect.Bash
        });
        var safeRes = bashValidator.ValidateCommand("git status");
        if (!safeRes.IsAllowed)
        {
            throw new InvalidOperationException("ReadOnlyCommandValidator falsely blocked safe command: " + safeRes.Reason);
        }
        var badRes = bashValidator.ValidateCommand("rm -rf /");
        if (badRes.IsAllowed)
        {
            throw new InvalidOperationException("ReadOnlyCommandValidator failed to block dangerous command");
        }
        Console.WriteLine("✓ ReadOnlyCommandValidator verified");

        // 3. ToolLoopCircuitBreaker
        var breaker = new ToolLoopCircuitBreaker(new ToolLoopCircuitBreakerOptions
        {
            PingPongThreshold = 2
        });
        var res1 = breaker.EvaluateToolInvocation("search", "{\"q\": \"test\"}");
        var res2 = breaker.EvaluateToolInvocation("search", "{\"q\": \"test\"}");
        if (!res2.IsLoopDetected)
        {
            throw new InvalidOperationException("ToolLoopCircuitBreaker missed loop on 2nd identical call");
        }
        Console.WriteLine("✓ ToolLoopCircuitBreaker verified");

        // 4. AIFunctionFactory with source-generated serializer and LenientToolDispatcher
        var serializerOptions = new JsonSerializerOptions
        {
            TypeInfoResolver = SmokeJsonContext.Default
        };

        var searchFunc = AIFunctionFactory.Create(
            (string query, int count) => $"Results for {query} ({count})",
            "search",
            "Search database",
            serializerOptions: serializerOptions);

        var dispatcher = new LenientToolDispatcher(new ToolDispatcherConfiguration
        {
            Tools = new Dictionary<string, ToolMapping>
            {
                ["search"] = new ToolMapping
                {
                    Aliases = ["find"],
                    ParameterAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["q"] = "query",
                        ["limit"] = "count"
                    }
                }
            }
        });
        dispatcher.RegisterTools([searchFunc]);
        dispatcher.Validate(throwOnError: true);

        var dispatchedCall = dispatcher.NormalizeCall("find", new Dictionary<string, object?>
        {
            ["q"] = "dotnet",
            ["limit"] = 5
        });

        if (dispatchedCall.CanonicalToolName != "search" || (int)dispatchedCall.Arguments["count"]! != 5)
        {
            throw new InvalidOperationException("LenientToolDispatcher normalization failed");
        }

        var execResult = await dispatcher.ExecuteAsync("find", dispatchedCall.Arguments);
        if (execResult?.ToString() != "Results for dotnet (5)")
        {
            throw new InvalidOperationException($"LenientToolDispatcher execution unexpected: {execResult}");
        }
        Console.WriteLine("✓ LenientToolDispatcher and AIFunction AOT dispatch verified");

        // 4b. LenientAIFunction direct invocation in AOT
        var lenientSearch = searchFunc.AsLenient(dispatcher);
        var directResult = await lenientSearch.InvokeAsync(new AIFunctionArguments { ["q"] = "csharp", ["limit"] = 3 });
        if (directResult?.ToString() != "Results for csharp (3)")
        {
            throw new InvalidOperationException($"LenientAIFunction direct invocation unexpected: {directResult}");
        }
        Console.WriteLine("✓ LenientAIFunction verified");

        // 4c. Schema-driven enum snapping in AOT
        var snapped = dispatcher.SnapEnumValue("production", ["Development", "Staging", "Production"]);
        if (snapped != "Production")
        {
            throw new InvalidOperationException($"SnapEnumValue failed: expected Production, got {snapped}");
        }
        Console.WriteLine("✓ Schema-driven enum snapping verified");

        // 4d. ToolMapping with ComputedParameters in AOT
        var customConfig = new ToolDispatcherConfiguration
        {
            Tools =
            {
                ["read_file"] = new ToolMapping(
                    aliases: ["view_file"],
                    parameterAliases: new Dictionary<string, IEnumerable<string>> { ["path"] = ["filePath"] },
                    computedParameters: new Dictionary<string, ParameterComputer>
                    {
                        ["limit"] = raw =>
                        {
                            if (raw.TryGetValue("end_line", out var end) && int.TryParse(end?.ToString(), out var e) &&
                                raw.TryGetValue("offset", out var off) && int.TryParse(off?.ToString(), out var o))
                            {
                                return e - o + 1;
                            }
                            return null;
                        }
                    })
            }
        };
        var customDispatcher = new LenientToolDispatcher(customConfig);
        var readNormalized = customDispatcher.NormalizeCall("view_file", new Dictionary<string, object?>
        {
            ["filePath"] = "test.txt",
            ["offset"] = 5,
            ["end_line"] = 15
        });
        if (readNormalized.CanonicalToolName != "read_file" ||
            readNormalized.Arguments["path"]?.ToString() != "test.txt" ||
            (int)readNormalized.Arguments["limit"]! != 11)
        {
            throw new InvalidOperationException($"Computed parameters in AOT unexpected: {readNormalized.CanonicalToolName} limit={readNormalized.Arguments["limit"]}");
        }
        Console.WriteLine("✓ Custom ToolMapping and computed parameters verified");

        // 4e. Auto-promotion of flattened parameters in AOT
        var searchNormalized = dispatcher.NormalizeCall("search", new Dictionary<string, object?>
        {
            ["q"] = "csharp",
            ["limit"] = 10
        });
        if (searchNormalized.CanonicalToolName != "search")
        {
            throw new InvalidOperationException("Auto-promotion / normalization in AOT failed");
        }
        Console.WriteLine("✓ Auto-promotion of flattened parameters verified");

        // 5. Compaction (ThinkingTrace & ToolResult)
        var compactor = new ToolResultCompactor(new ToolResultCompactionOptions
        {
            FallbackPrefixLength = 10,
            FallbackSuffixLength = 10,
            FallbackCharacterLimit = 50,
            KeepVerbatimCount = 1
        });

        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello"),
            new(ChatRole.Assistant, [new FunctionCallContent("1", "read", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("1", new string('X', 200))]),
            new(ChatRole.User, "Next turn")
        };

        var compacted = compactor.Compact(messages, "session-1");
        if (compacted.Count != 4)
        {
            throw new InvalidOperationException("Compactor changed message count");
        }
        Console.WriteLine("✓ ToolResultCompactor verified");

        var thinkCompactor = new ThinkingTraceCompactor(new ThinkingTraceCompactionOptions
        {
            FallbackPrefixLength = 10,
            FallbackSuffixLength = 10,
            FallbackCharacterLimit = 50,
            KeepVerbatimCount = 1
        });
        var thinkMessages = new List<ChatMessage>
        {
            new(ChatRole.User, "Hello"),
            new(ChatRole.Assistant, [new TextReasoningContent(new string('T', 200)), new TextContent("Result")]),
            new(ChatRole.User, "Follow-up"),
            new(ChatRole.Assistant, [new TextReasoningContent("Recent"), new TextContent("Recent result")])
        };
        var compactedThink = thinkCompactor.Compact(thinkMessages, "session-think");
        if (compactedThink.Count != 4)
        {
            throw new InvalidOperationException("ThinkingTraceCompactor changed message count");
        }
        Console.WriteLine("✓ ThinkingTraceCompactor verified");

        // 6. VerbatimTranscriptChatClient with mock inner client
        var mockInner = new MockEchoChatClient();
        var tempDir = Path.Combine(Path.GetTempPath(), "aot_smoke_transcript_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var transcriptClient = new VerbatimTranscriptChatClient(mockInner, new VerbatimTranscriptOptions
            {
                OutputDirectory = tempDir,
                SessionTitle = "AOT Smoke Test",
                AutoSaveOnDispose = true,
                FlushAfterEachTurn = true
            });

            var resp = await transcriptClient.GetResponseAsync([new ChatMessage(ChatRole.User, "Echo this")]);
            if (resp.Messages.Count == 0)
            {
                throw new InvalidOperationException("VerbatimTranscriptChatClient returned empty response");
            }
            Console.WriteLine("✓ VerbatimTranscriptChatClient verified");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }

        // 6b. OpenAiJsonlTranscriptChatClient with mock inner client
        var jsonlFile = Path.Combine(Path.GetTempPath(), $"aot_smoke_jsonl_{Guid.NewGuid():N}.jsonl");
        try
        {
            await using (var jsonlClient = new OpenAiJsonlTranscriptChatClient(mockInner, jsonlFile))
            {
                var resp = await jsonlClient.GetResponseAsync([new ChatMessage(ChatRole.User, "Echo this")]);
                if (resp.Messages.Count == 0)
                {
                    throw new InvalidOperationException("OpenAiJsonlTranscriptChatClient returned empty response");
                }
            }

            if (!File.Exists(jsonlFile))
            {
                throw new InvalidOperationException("OpenAiJsonlTranscriptChatClient did not create transcript file on dispose");
            }
            var jsonl = await File.ReadAllTextAsync(jsonlFile);
            if (!jsonl.Contains("\"messages\""))
            {
                throw new InvalidOperationException("OpenAiJsonlTranscriptChatClient did not produce messages array");
            }
            Console.WriteLine("✓ OpenAiJsonlTranscriptChatClient verified");
        }
        finally
        {
            if (File.Exists(jsonlFile))
            {
                File.Delete(jsonlFile);
            }
        }

        // 7. OllamaSpeculativeSummarizer and OllamaApiClient AOT check
        await using var summarizer = new OllamaSpeculativeSummarizer(new OllamaSpeculativeSummarizerOptions
        {
            Model = "qwen3.5:2b"
        });
        summarizer.EnqueueSummarization("session-aot", "key-1", "Test raw text");
        _ = summarizer.TryGetSummary("session-aot", "key-1", out _);
        summarizer.EvictSession("session-aot");
        Console.WriteLine("✓ OllamaSpeculativeSummarizer verified");

        // 8. Multimodal Vision pipeline (Pmad.AI.Vision) AOT check
        var pngHeader = new byte[24];
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngSig.CopyTo(pngHeader, 0);
        "IHDR"u8.CopyTo(pngHeader.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(pngHeader.AsSpan(16), 800);
        BinaryPrimitives.WriteUInt32BigEndian(pngHeader.AsSpan(20), 600);

        if (!ImageHeaderInspector.TryInspect(pngHeader, out var headerInfo) || headerInfo.WidthPx != 800)
        {
            throw new InvalidOperationException("ImageHeaderInspector failed in AOT");
        }
        var passThroughNormalizer = new PassThroughVisionImageNormalizer();
        var normalizedImg = passThroughNormalizer.NormalizeBytes(pngHeader, ".png", "smoke.png");
        if (VisionTokenEstimator.EstimateTokens(normalizedImg.WidthPx, normalizedImg.HeightPx) <= 0)
        {
            throw new InvalidOperationException("VisionTokenEstimator failed in AOT");
        }
        var visionQueue = new MultimodalAttachmentQueue();
        visionQueue.Stage(normalizedImg.ToStagedVisualContent("smoke.png", "call_vis_1"));
        using var visionClient = new ChatClientBuilder(mockInner)
            .UseMultimodalToolInjection(visionQueue)
            .Build();
        var visionResp = await visionClient.GetResponseAsync([
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call_vis_1", "vision")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_vis_1", VisionDefaults.FormatLoadedImageToolResult("smoke.png", 800, 600, "image/png", normalizedImg.EstimatedTokens))])
        ]);
        if (visionResp.Messages.Count == 0)
        {
            throw new InvalidOperationException("MultimodalToolInjectionChatClient returned empty response in AOT");
        }

        // 8b. VisionTool with WorkspaceVisionImageSourceResolver + LenientToolDispatcher in AOT
        var visionTempDir = Path.Combine(Path.GetTempPath(), $"aot_smoke_vision_{Guid.NewGuid():N}");
        Directory.CreateDirectory(visionTempDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(visionTempDir, "panel.png"), pngHeader);
            var workspaceResolver = new WorkspaceVisionImageSourceResolver(visionTempDir);
            var aotVisionTool = new VisionTool(workspaceResolver, visionQueue);

            var visionDispatcher = new LenientToolDispatcher(new ToolDispatcherConfiguration
            {
                Tools =
                {
                    ["vision"] = new ToolMapping
                    {
                        Aliases = ["inspect_image"],
                        ParameterAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["file"] = "path"
                        }
                    }
                }
            });
            visionDispatcher.RegisterTool(aotVisionTool);
            visionDispatcher.Validate(throwOnError: true);

            var lenientVisionTool = aotVisionTool.AsLenient(visionDispatcher);
            var toolOutput = await lenientVisionTool.InvokeAsync(new AIFunctionArguments
            {
                ["file"] = "panel.png",
                ["question"] = "Verify panel"
            });
            if (toolOutput?.ToString()?.StartsWith(VisionDefaults.DefaultLoadedImageToolResultPrefix, StringComparison.Ordinal) != true)
            {
                throw new InvalidOperationException($"VisionTool returned unexpected result in AOT: {toolOutput}");
            }
        }
        finally
        {
            if (Directory.Exists(visionTempDir))
            {
                Directory.Delete(visionTempDir, true);
            }
        }
        Console.WriteLine("✓ Pmad.AI.Vision pipeline and VisionTool verified");

        // 8c. ImageSharpVisionImageNormalizer AOT check
        byte[] validTinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");
        var imageSharpNormalizer = new ImageSharpVisionImageNormalizer();
        var imageSharpNormalized = imageSharpNormalizer.NormalizeBytes(validTinyPng, ".png", "tiny.png");
        if (imageSharpNormalized.WidthPx != 1 ||
            imageSharpNormalized.HeightPx != 1 ||
            !string.Equals(imageSharpNormalized.MediaType, VisionDefaults.MediaTypePng, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ImageSharpVisionImageNormalizer.NormalizeBytes returned unexpected metadata in AOT");
        }
        var thumb = imageSharpNormalizer.TryCreateThumbnailBytes(validTinyPng);
        if (thumb is null ||
            !string.Equals(thumb.Value.MediaType, VisionDefaults.MediaTypePng, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ImageSharpVisionImageNormalizer.TryCreateThumbnailBytes failed in AOT");
        }
        Console.WriteLine("✓ Pmad.AI.Vision.ImageSharp normalizer verified");

        // 9. Pmad.AI.Reasoning & Pmad.AI.OpenAI AOT check
        using var showDoc = JsonDocument.Parse("""
            {"parameters":"num_ctx 16384","thinking":{"values":["low","medium","xhigh",false],"default":"medium"}}
            """);
        var thinkingCap = OllamaShowParser.ParseThinkingCapability(showDoc.RootElement);
        var mappedHigh = OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.High, thinkingCap);
        var mappedExtraHigh = OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.ExtraHigh, thinkingCap);
        if (!Equals(mappedHigh, "medium") || !Equals(mappedExtraHigh, "xhigh"))
        {
            throw new InvalidOperationException($"OllamaThinkingEffortMapper returned unexpected values in AOT: high={mappedHigh}, xhigh={mappedExtraHigh}");
        }
        var parsedEffort = ReasoningEffortParser.ParseOrDefault("high");
        if (!ReasoningModelClassifier.IsReasoningModelName("gpt-5") ||
            !ReasoningModelClassifier.IsGeminiThinkingModelName("google/gemini-2.5-pro"))
        {
            throw new InvalidOperationException("ReasoningModelClassifier failed in AOT");
        }
        using var literalThinkClient = new ChatClientBuilder(new LiteralThinkChatClient())
            .UseOpenAiReasoningNormalization()
            .Build();
        var literalThinkResp = await literalThinkClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        var literalThinkMsg = literalThinkResp.Messages[0];
        if (literalThinkMsg.Contents.OfType<TextReasoningContent>().Any() ||
            literalThinkMsg.Text != "<think>step</think>ok")
        {
            throw new InvalidOperationException("OpenAiReasoningNormalizationChatClient altered literal <think> tags in AOT");
        }
        var literalThinkStreamContents = new List<AIContent>();
        await foreach (var streamUpdate in literalThinkClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            literalThinkStreamContents.AddRange(streamUpdate.Contents);
        }
        if (literalThinkStreamContents.OfType<TextReasoningContent>().Any() ||
            string.Concat(literalThinkStreamContents.OfType<TextContent>().Select(t => t.Text)) != "<think>step</think>ok")
        {
            throw new InvalidOperationException("OpenAiReasoningNormalizationChatClient altered streamed literal <think> tags in AOT");
        }
        var reasoningUsage = new UsageDetails
        {
            AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["reasoning_tokens"] = 42 }
        };
        if (reasoningUsage.GetEffectiveReasoningTokenCount() != 42)
        {
            throw new InvalidOperationException("GetEffectiveReasoningTokenCount failed in AOT");
        }
        using var reasoningClient = new ChatClientBuilder(mockInner)
            .UseReasoningOptions(opt =>
            {
                opt.ModelId = "gpt-5";
                opt.DefaultEffort = parsedEffort;
            })
            .Build();
        _ = await reasoningClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        const string openAiCompletionJson = """
            {"id":"cmpl-aot","object":"chat.completion","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"message":{"role":"assistant","reasoning":"AOT plan","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"cost":0.005,"prompt_tokens_details":{"cached_tokens":60}}}
            """;
#pragma warning disable OPENAI001
        var openAiCompletion = ModelReaderWriter.Read<OpenAiChatCompletion>(
            BinaryData.FromString(openAiCompletionJson),
            ModelReaderWriterOptions.Json,
            global::OpenAI.OpenAIContext.Default)!;
        const string openAiStreamJson = """
            {"id":"c-aot","object":"chat.completion.chunk","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"delta":{"reasoning":"AOT stream"},"finish_reason":null}]}
            """;
        var openAiStream = ModelReaderWriter.Read<OpenAiStreamingChatCompletionUpdate>(
            BinaryData.FromString(openAiStreamJson),
            ModelReaderWriterOptions.Json,
            global::OpenAI.OpenAIContext.Default)!;
        const string openAiUsageJson = """
            {"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"cost":0.005,"prompt_tokens_details":{"cached_tokens":60}}
            """;
        var openAiUsage = ModelReaderWriter.Read<OpenAiChatTokenUsage>(
            BinaryData.FromString(openAiUsageJson),
            ModelReaderWriterOptions.Json,
            global::OpenAI.OpenAIContext.Default)!;
#pragma warning restore OPENAI001
        if (OpenAiReasoningExtractor.TryExtractFromCompletion(openAiCompletion) != "AOT plan" ||
            OpenAiReasoningExtractor.TryExtractFromStreamUpdate(openAiStream) != "AOT stream" ||
            OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(openAiUsage) != 0.005m ||
            OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, openAiUsage) != 60)
        {
            throw new InvalidOperationException("Pmad.AI.OpenAI extractors failed in AOT");
        }
        using var openAiPipeline = new ChatClientBuilder(mockInner)
            .UseOpenAiReasoningOptions(opt => opt.ModelId = "gpt-5")
            .UseOpenAiReasoningNormalization()
            .Build();
        _ = await openAiPipeline.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Console.WriteLine("✓ Pmad.AI.Reasoning and Pmad.AI.OpenAI verified");

        // Compaction & ModelCalibratedTokenEstimator (AOT-safe core primitives)
        using var smokeJsonDoc = JsonDocument.Parse("{\"nested\":42}");
        var smokeMessages = new List<ChatMessage>
        {
            new(ChatRole.User, "Smoke test goal"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("sc1", "read_file", new Dictionary<string, object?>
                {
                    ["path"] = "docs/spec.md",
                    ["meta"] = new Dictionary<string, object?> { ["k"] = "v" },
                    ["arr"] = new[] { "a", "b" },
                    ["raw"] = smokeJsonDoc.RootElement,
                    ["bytes"] = new byte[] { 1, 2, 3 }
                })
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("sc1", new Dictionary<string, object?> { ["ok"] = true, ["text"] = new string('z', 2000) })
            ])
        };
        var estTokens = ModelCalibratedTokenEstimator.EstimateMessagesTokens(smokeMessages, "qwen3");
        if (estTokens <= 0)
        {
            throw new InvalidOperationException("ModelCalibratedTokenEstimator returned non-positive estimate");
        }
        var tracker = new FileOperationTracker();
        tracker.RecordMessages(smokeMessages);
        var opsXml = tracker.FormatFileOperationsXml();
        if (!opsXml.Contains("docs/spec.md"))
        {
            throw new InvalidOperationException("FileOperationTracker failed to track docs/spec.md: " + opsXml);
        }
        var serializedTranscript = ConversationSerializer.SerializeConversation(smokeMessages, maxToolResultChars: 500, maxTokens: 200, modelId: "gemma-4");
        if (!serializedTranscript.Contains("Smoke test goal"))
        {
            throw new InvalidOperationException("ConversationSerializer failed: " + serializedTranscript);
        }
        Console.WriteLine("✓ ModelCalibratedTokenEstimator, FileOperationTracker, and ConversationSerializer verified");

        Console.WriteLine("[AOT Smoke Test] ALL AOT CHECKS PASSED SUCCESSFULLY!");
        return 0;
    }

    private sealed class LiteralThinkChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("mock", new Uri("http://localhost"), "mock");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse([new ChatMessage(ChatRole.Assistant, "<think>step</think>ok")]));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<think>step</think>ok")] };
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class MockEchoChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("mock", new Uri("http://localhost"), "mock");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var assistantMsg = new ChatMessage(ChatRole.Assistant, "Echoed response");
            return Task.FromResult(new ChatResponse([assistantMsg])
            {
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5, TotalTokenCount = 15 }
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Echoed response")] };
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
