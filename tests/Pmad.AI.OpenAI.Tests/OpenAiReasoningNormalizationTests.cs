using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using ChatCompletion = OpenAI.Chat.ChatCompletion;
using StreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;

namespace Pmad.AI.OpenAI.Tests;

public class OpenAiReasoningNormalizationTests
{
    [Fact]
    public async Task Streaming_ExtractsNonStandardDeltaReasoning_WithoutDuplicatingExistingReasoningContent()
    {
        const string reasoningOnlyJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"role":"assistant","reasoning":"Step 1: analyze"},"finish_reason":null}]}
            """;
        const string alreadyPopulatedReasoningContentJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"reasoning_content":"Step 2: deduce"},"finish_reason":null}]}
            """;
        const string unmappedReasoningContentJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"reasoning_content":"Step 3: verify"},"finish_reason":null}]}
            """;
        const string answerJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"content":"Final answer."},"finish_reason":"stop"}]}
            """;

        var raw1 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(reasoningOnlyJson))!;
        var raw2 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(alreadyPopulatedReasoningContentJson))!;
        var raw3 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(unmappedReasoningContentJson))!;
        var raw4 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(answerJson))!;

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw1 },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = raw2,
                Contents = [new TextReasoningContent("Step 2: deduce")]
            },
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw3 },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = raw4,
                FinishReason = ChatFinishReason.Stop,
                Contents = [new TextContent("Final answer.")]
            });

        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(4, updates.Count);

        var r1 = Assert.Single(updates[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 1: analyze", r1.Text);

        // Already populated -> must NOT duplicate
        var r2 = Assert.Single(updates[1].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 2: deduce", r2.Text);

        var r3 = Assert.Single(updates[2].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 3: verify", r3.Text);

        Assert.Equal("Final answer.", Assert.Single(updates[3].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_PreservesCrossChunkBacktickedNestedAndStrayThinkTags_WithoutBuffering()
    {
        var splitInner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<thi")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("nk>Step 1")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("</th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink>Hello!")] });

        using var splitClient = new ChatClientBuilder(splitInner).UseOpenAiReasoningNormalization().Build();
        var splitUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in splitClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            splitUpdates.Add(u);
        }

        Assert.Equal(4, splitUpdates.Count);
        Assert.Empty(splitUpdates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Equal("<think>Step 1</think>Hello!", string.Concat(splitUpdates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));

        var u1 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Use `<think>...</think>` syntax. ")] };
        var u2 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<think>outer <think>inner</think> end</think> ")] };
        var u3 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Stray </think> tag.")] };

        using var literalClient = new ChatClientBuilder(new StubStreamChatClient(u1, u2, u3)).UseOpenAiReasoningNormalization().Build();
        var literalUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in literalClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            literalUpdates.Add(u);
        }

        Assert.Equal(3, literalUpdates.Count);
        Assert.Same(u1, literalUpdates[0]);
        Assert.Same(u2, literalUpdates[1]);
        Assert.Same(u3, literalUpdates[2]);
        Assert.Empty(literalUpdates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
    }

    [Fact]
    public async Task Streaming_EmitsPartialTagPrefixesImmediatelyBeforeFunctionCallFinishAndToolUpdates()
    {
        var toolCall = new FunctionCallContent("call_1", "ping");
        var beforeToolCall = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Check x <")] };
        var toolCallUpdate = new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.ToolCalls, Contents = [toolCall] };

        using var tcClient = new ChatClientBuilder(new StubStreamChatClient(beforeToolCall, toolCallUpdate))
            .UseOpenAiReasoningNormalization()
            .Build();

        var tcUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in tcClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            tcUpdates.Add(u);
        }

        Assert.Equal(2, tcUpdates.Count);
        Assert.Same(beforeToolCall, tcUpdates[0]);
        Assert.Same(toolCallUpdate, tcUpdates[1]);

        var beforeToolMsg = new ChatResponseUpdate { Role = ChatRole.Assistant, ModelId = "m1", ResponseId = "r1", Contents = [new TextContent("Hello <thi")] };
        var toolUpdate = new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new TextContent("File contains <think>literal</think>")] };

        using var roleClient = new ChatClientBuilder(new StubStreamChatClient(beforeToolMsg, toolUpdate))
            .UseOpenAiReasoningNormalization()
            .Build();

        var roleUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in roleClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            roleUpdates.Add(u);
        }

        Assert.Equal(2, roleUpdates.Count);
        Assert.Same(beforeToolMsg, roleUpdates[0]);
        Assert.Same(toolUpdate, roleUpdates[1]);

        var finishUpdate = new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.Stop, Contents = [new TextContent("Answer <thi")] };
        using var finishClient = new ChatClientBuilder(new StubStreamChatClient(finishUpdate))
            .UseOpenAiReasoningNormalization()
            .Build();

        var finishUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in finishClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            finishUpdates.Add(u);
        }

        var singleFinish = Assert.Single(finishUpdates);
        Assert.Same(finishUpdate, singleFinish);
        Assert.Equal("Answer <thi", Assert.Single(singleFinish.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_PreservesLiteralThinkTagsBeforeDuringAndAfterStructuredReasoning_AndRespectsProtectedData()
    {
        const string ignoredDeltaJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":"should-not-duplicate"},"finish_reason":null}]}
            """;
        var ignoredRaw = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(ignoredDeltaJson))!;
        var protectedReasoning = new TextReasoningContent(string.Empty) { ProtectedData = "opaque-sig" };

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Code <th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = ignoredRaw, Contents = [protectedReasoning] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink> and <think>literal</think>")] });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(3, updates.Count);
        Assert.Equal("Code <think> and <think>literal</think>", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
        var trc = Assert.Single(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Equal("opaque-sig", trc.ProtectedData);
    }

    [Fact]
    public async Task Streaming_PreservesEmptyTextUpdatesWithContinuationTokenOrNonTextPayload_AndBackfillsDroppedHeader()
    {
        var token = ResponseContinuationToken.FromBytes(new byte[] { 1, 2, 3 });
        const string refusalJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"refusal":"Sorry"},"finish_reason":null}]}
            """;
        var refusalRaw = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(refusalJson))!;
        var createdAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var subsequentPlain = new ChatResponseUpdate { Contents = [new TextContent(" world")] };

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                AuthorName = "bot",
                ModelId = "m1",
                ResponseId = "r1",
                MessageId = "msg1",
                ConversationId = "conv1",
                CreatedAt = createdAt,
                Contents = [new TextContent(string.Empty)]
            },
            new ChatResponseUpdate { Contents = [new TextContent("Hello")] },
            subsequentPlain,
            new ChatResponseUpdate { Role = ChatRole.Assistant, ContinuationToken = token, Contents = [new TextContent(string.Empty)] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = refusalRaw, Contents = [new TextContent(string.Empty)] });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(4, updates.Count);
        Assert.Equal(ChatRole.Assistant, updates[0].Role);
        Assert.Equal("bot", updates[0].AuthorName);
        Assert.Equal("m1", updates[0].ModelId);
        Assert.Equal("r1", updates[0].ResponseId);
        Assert.Equal("msg1", updates[0].MessageId);
        Assert.Equal("conv1", updates[0].ConversationId);
        Assert.Equal(createdAt, updates[0].CreatedAt);
        Assert.Equal("Hello", Assert.Single(updates[0].Contents.OfType<TextContent>()).Text);
        Assert.Same(subsequentPlain, updates[1]);
        Assert.Same(token, updates[2].ContinuationToken);
        Assert.Empty(updates[2].Contents);
        Assert.Same(refusalRaw, updates[3].RawRepresentation);
        Assert.Empty(updates[3].Contents);
    }

    [Fact]
    public async Task PreservesTextContentMetadataAndMetadataOnlyUpdate_InStreamingAndNonStreaming()
    {
        var annotation = new AIAnnotation();
        var streamText = new TextContent("Hello <think>raw</think>")
        {
            Annotations = [annotation],
            AdditionalProperties = new AdditionalPropertiesDictionary { ["k"] = "v" }
        };
        var metadataOnly = new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = new object() };
        var streamInner = new StubStreamChatClient(metadataOnly, new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [streamText] });

        using var streamClient = new ChatClientBuilder(streamInner).UseOpenAiReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in streamClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(2, updates.Count);
        Assert.Same(metadataOnly, updates[0]);
        var emittedStreamText = Assert.Single(updates[1].Contents.OfType<TextContent>());
        Assert.Same(streamText, emittedStreamText);
        Assert.Contains(annotation, emittedStreamText.Annotations!);
        Assert.Equal("v", emittedStreamText.AdditionalProperties!["k"]);

        var respText = new TextContent("Plain <think>answer</think>")
        {
            Annotations = [annotation],
            AdditionalProperties = new AdditionalPropertiesDictionary { ["meta"] = 123 }
        };
        using var respClient = new ChatClientBuilder(new StubStreamChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, [respText]))))
            .UseOpenAiReasoningNormalization()
            .Build();
        var response = await respClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var emittedRespText = Assert.Single(response.Messages[0].Contents.OfType<TextContent>());
        Assert.Same(respText, emittedRespText);
        Assert.Equal(123, emittedRespText.AdditionalProperties!["meta"]);
    }

    [Fact]
    public async Task NonStreaming_ExtractsPerMessageReasoning_IgnoresNonAssistant_HandlesReadOnlyAndProtectedData()
    {
        const string userJson = """{"id":"u","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"ignored-user","content":"u"},"finish_reason":"stop"}]}""";
        const string plan1Json = """{"id":"a1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"plan-1","content":"First"},"finish_reason":"stop"}]}""";
        const string plan2Json = """{"id":"a2","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning_content":"plan-2","content":"Second"},"finish_reason":"stop"}]}""";
        const string protectedJson = """{"id":"a3","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"dup","content":"Third"},"finish_reason":"stop"}]}""";

        var userMsg = new ChatMessage(ChatRole.User, [new TextContent("Quote <think>user</think>")])
        {
            RawRepresentation = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(userJson))!
        };
        var assistant1 = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("First <think>raw</think>")]))
        {
            RawRepresentation = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(plan1Json))!
        };
        var assistant2 = new ChatMessage(ChatRole.Assistant, [new TextContent("Second")])
        {
            RawRepresentation = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(plan2Json))!
        };
        var assistantProtected = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(string.Empty) { ProtectedData = "sig" }, new TextContent("Third")])
        {
            RawRepresentation = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(protectedJson))!
        };

        Assert.True(assistant1.Contents.IsReadOnly);

        using var client = new ChatClientBuilder(new StubStreamChatClient(new ChatResponse([userMsg, assistant1, assistant2, assistantProtected])))
            .UseOpenAiReasoningNormalization()
            .Build();
        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Empty(result.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Quote <think>user</think>", Assert.Single(result.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal("plan-1", Assert.Single(result.Messages[1].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("First <think>raw</think>", Assert.Single(result.Messages[1].Contents.OfType<TextContent>()).Text);
        Assert.Equal("plan-2", Assert.Single(result.Messages[2].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("sig", Assert.Single(result.Messages[3].Contents.OfType<TextReasoningContent>()).ProtectedData);

        const string orphanJson = """{"id":"o","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"orphan","content":"x"},"finish_reason":"stop"}]}""";
        var onlyNonAssistant = new ChatResponse([new ChatMessage(ChatRole.Tool, [new TextContent("Tool <think>output</think>")])])
        {
            RawRepresentation = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(orphanJson))!
        };
        using var orphanClient = new ChatClientBuilder(new StubStreamChatClient(onlyNonAssistant))
            .UseOpenAiReasoningNormalization()
            .Build();
        var orphanResult = await orphanClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal(2, orphanResult.Messages.Count);
        Assert.Empty(orphanResult.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Tool <think>output</think>", Assert.Single(orphanResult.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal(ChatRole.Assistant, orphanResult.Messages[1].Role);
        Assert.Equal("orphan", Assert.Single(orphanResult.Messages[1].Contents.OfType<TextReasoningContent>()).Text);
    }

    [Fact]
    public async Task Streaming_PreservesLiteralThinkTagsVerbatim_WhenNoRawReasoningFieldPresent()
    {
        const string chunk1Json = """
            {"id":"c2","object":"chat.completion.chunk","created":1700000000,"model":"qwen3","choices":[{"index":0,"delta":{"role":"assistant","content":"Spec says `<thi"},"finish_reason":null}]}
            """;
        const string chunk2Json = """
            {"id":"c2","object":"chat.completion.chunk","created":1700000000,"model":"qwen3","choices":[{"index":0,"delta":{"content":"nk>...</think>` and <think>literal</think>"},"finish_reason":"stop"}]}
            """;

        var raw1 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(chunk1Json))!;
        var raw2 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(chunk2Json))!;

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw1, Contents = [new TextContent("Spec says `<thi")] },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = raw2,
                FinishReason = ChatFinishReason.Stop,
                Contents = [new TextContent("nk>...</think>` and <think>literal</think>")]
            });

        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(2, updates.Count);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Equal(
            "Spec says `<think>...</think>` and <think>literal</think>",
            string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task NonStreaming_PreservesLiteralThinkTagsVerbatim_WhenNoRawReasoningFieldPresent()
    {
        const string completionJson = """
            {"id":"cmpl-lit","object":"chat.completion","created":1700000000,"model":"qwen3","choices":[{"index":0,"message":{"role":"assistant","content":"<think>Inline trace</think>Visible reply"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionJson))!;
        var inner = new StubStreamChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("<think>Inline trace</think>Visible reply")]))
            {
                RawRepresentation = raw
            });

        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningNormalization()
            .Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        var msg = Assert.Single(response.Messages);
        Assert.Empty(msg.Contents.OfType<TextReasoningContent>());
        Assert.Equal("<think>Inline trace</think>Visible reply", Assert.Single(msg.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_ExtractsMessageReasoning_AndPreservesLiteralThinkTags()
    {
        const string completionWithReasoning = """
            {"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"message":{"role":"assistant","reasoning":"Internal plan","content":"<think>Inline trace</think>Visible reply"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionWithReasoning))!;
        var inner = new StubStreamChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("<think>Inline trace</think>Visible reply")]))
            {
                RawRepresentation = raw
            });

        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningNormalization()
            .Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        var msg = Assert.Single(response.Messages);
        var trc = Assert.Single(msg.Contents.OfType<TextReasoningContent>());
        Assert.Equal("Internal plan", trc.Text);
        Assert.Equal("<think>Inline trace</think>Visible reply", Assert.Single(msg.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task UseOpenAiReasoningOptions_GatesAndNormalizesExtraHighToHigh()
    {
        var inner = new StubStreamChatClient();
        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningOptions(opt =>
            {
                opt.ModelId = "gpt-5";
                opt.DefaultEffort = ReasoningEffort.ExtraHigh;
            })
            .Build();

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Temperature = 0.5f });

        Assert.NotNull(inner.LastOptions);
        Assert.Equal(ReasoningEffort.High, inner.LastOptions!.Reasoning?.Effort);
        Assert.Null(inner.LastOptions.Temperature);
    }

    [Fact]
    public void Extractor_FallsBackFromNonStringReasoningToReasoningContent()
    {
        const string streamJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":{"nested":true},"reasoning_content":"fallback stream"},"finish_reason":null}]}
            """;
        const string completionJson = """
            {"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":null,"reasoning_content":"fallback msg","content":"ok"},"finish_reason":"stop"}]}
            """;

        var streamUpdate = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(streamJson))!;
        var completion = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionJson))!;

        Assert.Equal("fallback stream", OpenAiReasoningExtractor.TryExtractFromStreamUpdate(streamUpdate));
        Assert.Equal("fallback msg", OpenAiReasoningExtractor.TryExtractFromCompletion(completion));
    }

    [Theory]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[]}""", null)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":123},"finish_reason":null}]}""", null)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":true},"finish_reason":null}]}""", null)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":[]},"finish_reason":null}]}""", null)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"reasoning":123,"reasoning_content":"fallback"},"finish_reason":null}]}""", "fallback")]
    public void Extractor_StreamUpdate_HandlesEmptyChoicesAndPrimitiveNonStringReasoning(string json, string? expected)
    {
        var streamUpdate = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(json))!;
        Assert.Equal(expected, OpenAiReasoningExtractor.TryExtractFromStreamUpdate(streamUpdate));
    }

    [Theory]
    [InlineData("""{"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[]}""", null)]
    [InlineData("""{"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":123,"content":"ok"},"finish_reason":"stop"}]}""", null)]
    [InlineData("""{"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":true,"content":"ok"},"finish_reason":"stop"}]}""", null)]
    [InlineData("""{"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":[],"content":"ok"},"finish_reason":"stop"}]}""", null)]
    [InlineData("""{"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":[],"reasoning_content":"fallback","content":"ok"},"finish_reason":"stop"}]}""", "fallback")]
    public void Extractor_Completion_HandlesEmptyChoicesAndPrimitiveNonStringReasoning(string json, string? expected)
    {
        var completion = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(json))!;
        Assert.Equal(expected, OpenAiReasoningExtractor.TryExtractFromCompletion(completion));
    }

    [Theory]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"refusal":"Sorry"},"finish_reason":null}]}""", true)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"tc1","type":"function","function":{"name":"ping","arguments":"{}"}}]},"finish_reason":null}]}""", true)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""", true)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", true)]
    [InlineData("""{"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[{"index":0,"delta":{"content":""},"finish_reason":null}]}""", false)]
    public void HasNonTextPayload_PreservesRefusalToolCallUsageAndFinishUpdates(string json, bool expected)
    {
        var raw = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(json))!;
        Assert.Equal(expected, OpenAiReasoningExtractor.HasNonTextPayload(raw));
    }

    [Fact]
    public async Task UseOpenAiReasoningOptions_WorksWithoutConfigureCallback()
    {
        var inner = new StubStreamChatClient();
        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningOptions()
            .Build();

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions
            {
                ModelId = "gpt-5",
                Temperature = 0.7f,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh }
            });

        Assert.NotNull(inner.LastOptions);
        Assert.Equal(ReasoningEffort.High, inner.LastOptions!.Reasoning?.Effort);
        Assert.Null(inner.LastOptions.Temperature);
    }

    [Fact]
    public async Task Streaming_DoesNotLeakDroppedHeaderAcrossNonAssistantUpdate()
    {
        var createdAt = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        // Case A: assistant update already emitted, then dropped empty assistant update with old headers,
        // then Tool update, then next assistant update with null headers.
        var emittedFirst = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Turn 1")] };
        var droppedAfterEmit = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            AuthorName = "bot-1",
            ModelId = "m-1",
            ResponseId = "r-1",
            MessageId = "msg-1",
            ConversationId = "conv-1",
            CreatedAt = createdAt,
            Contents = [new TextContent(string.Empty)]
        };
        var toolUpdateA = new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new TextContent("tool output")] };
        var afterToolA = new ChatResponseUpdate { Contents = [new TextContent("Turn 2")] };

        using var clientA = new ChatClientBuilder(new StubStreamChatClient(emittedFirst, droppedAfterEmit, toolUpdateA, afterToolA))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updatesA = new List<ChatResponseUpdate>();
        await foreach (var u in clientA.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updatesA.Add(u);
        }

        Assert.Equal(3, updatesA.Count);
        Assert.Same(emittedFirst, updatesA[0]);
        Assert.Same(toolUpdateA, updatesA[1]);
        Assert.Same(afterToolA, updatesA[2]);
        Assert.Null(updatesA[2].AuthorName);
        Assert.Null(updatesA[2].ModelId);
        Assert.Null(updatesA[2].ResponseId);
        Assert.Null(updatesA[2].MessageId);
        Assert.Null(updatesA[2].ConversationId);
        Assert.Null(updatesA[2].CreatedAt);

        // Case B: dropped empty assistant header chunk with NO prior assistant update in that run,
        // then Tool update, then next assistant update with null headers.
        var droppedRaw = new object();
        var droppedHeaderOnly = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            AuthorName = "bot-1",
            ModelId = "m-1",
            ResponseId = "r-1",
            MessageId = "msg-1",
            ConversationId = "conv-1",
            CreatedAt = createdAt,
            RawRepresentation = droppedRaw,
            Contents = [new TextContent(string.Empty)]
        };
        var toolUpdateB = new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new TextContent("tool output")] };
        var afterToolB = new ChatResponseUpdate { Contents = [new TextContent("Turn 2")] };

        using var clientB = new ChatClientBuilder(new StubStreamChatClient(droppedHeaderOnly, toolUpdateB, afterToolB))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updatesB = new List<ChatResponseUpdate>();
        await foreach (var u in clientB.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updatesB.Add(u);
        }

        Assert.Equal(3, updatesB.Count);
        Assert.Equal(ChatRole.Assistant, updatesB[0].Role);
        Assert.Equal("bot-1", updatesB[0].AuthorName);
        Assert.Equal("m-1", updatesB[0].ModelId);
        Assert.Equal("r-1", updatesB[0].ResponseId);
        Assert.Equal("msg-1", updatesB[0].MessageId);
        Assert.Equal("conv-1", updatesB[0].ConversationId);
        Assert.Equal(createdAt, updatesB[0].CreatedAt);
        Assert.Same(droppedRaw, updatesB[0].RawRepresentation);
        Assert.Empty(updatesB[0].Contents);
        Assert.Same(toolUpdateB, updatesB[1]);
        Assert.Same(afterToolB, updatesB[2]);
        Assert.Null(updatesB[2].AuthorName);
        Assert.Null(updatesB[2].ModelId);
        Assert.Null(updatesB[2].ResponseId);
        Assert.Null(updatesB[2].MessageId);
        Assert.Null(updatesB[2].ConversationId);
        Assert.Null(updatesB[2].CreatedAt);
    }

    [Fact]
    public async Task Streaming_FlushesDroppedHeaderAtEndOfStream_OnlyWhenNoAssistantUpdateWasEmitted()
    {
        var createdAt = new DateTimeOffset(2026, 12, 20, 12, 30, 0, TimeSpan.Zero);
        var raw = new object();

        // Case A: only an empty-text assistant update carrying headers.
        var headerOnly = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            AuthorName = "bot",
            ModelId = "m1",
            ResponseId = "r1",
            MessageId = "msg1",
            ConversationId = "conv1",
            CreatedAt = createdAt,
            RawRepresentation = raw,
            Contents = [new TextContent(string.Empty)]
        };

        using var clientA = new ChatClientBuilder(new StubStreamChatClient(headerOnly))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updatesA = new List<ChatResponseUpdate>();
        await foreach (var u in clientA.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updatesA.Add(u);
        }

        var flushed = Assert.Single(updatesA);
        Assert.Equal(ChatRole.Assistant, flushed.Role);
        Assert.Equal("bot", flushed.AuthorName);
        Assert.Equal("m1", flushed.ModelId);
        Assert.Equal("r1", flushed.ResponseId);
        Assert.Equal("msg1", flushed.MessageId);
        Assert.Equal("conv1", flushed.ConversationId);
        Assert.Equal(createdAt, flushed.CreatedAt);
        Assert.Same(raw, flushed.RawRepresentation);
        Assert.Empty(flushed.Contents);

        // Case B: emitted "Hello" followed by trailing empty-text assistant update with same headers.
        var hello = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            AuthorName = "bot",
            ModelId = "m1",
            ResponseId = "r1",
            MessageId = "msg1",
            ConversationId = "conv1",
            CreatedAt = createdAt,
            Contents = [new TextContent("Hello")]
        };
        var trailingEmpty = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            AuthorName = "bot",
            ModelId = "m1",
            ResponseId = "r1",
            MessageId = "msg1",
            ConversationId = "conv1",
            CreatedAt = createdAt,
            Contents = [new TextContent(string.Empty)]
        };

        using var clientB = new ChatClientBuilder(new StubStreamChatClient(hello, trailingEmpty))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updatesB = new List<ChatResponseUpdate>();
        await foreach (var u in clientB.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updatesB.Add(u);
        }

        var singleB = Assert.Single(updatesB);
        Assert.Same(hello, singleB);

        // Case C: bare empty-text assistant update with no header properties.
        var bareEmpty = new ChatResponseUpdate { Contents = [new TextContent(string.Empty)] };
        using var clientC = new ChatClientBuilder(new StubStreamChatClient(bareEmpty))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updatesC = new List<ChatResponseUpdate>();
        await foreach (var u in clientC.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updatesC.Add(u);
        }

        Assert.Empty(updatesC);
    }

    [Fact]
    public async Task Streaming_PreservesEmptyTextContent_WhenItCarriesAnnotationsOrAdditionalProperties()
    {
        var annotation = new AIAnnotation();
        var annotatedEmpty = new TextContent(string.Empty) { Annotations = [annotation] };
        var propertiesEmpty = new TextContent(string.Empty)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["k"] = "v" }
        };

        var u1 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [annotatedEmpty] };
        var u2 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [propertiesEmpty] };

        using var client = new ChatClientBuilder(new StubStreamChatClient(u1, u2))
            .UseOpenAiReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(2, updates.Count);
        Assert.Same(u1, updates[0]);
        Assert.Same(annotatedEmpty, Assert.Single(updates[0].Contents.OfType<TextContent>()));
        Assert.Contains(annotation, updates[0].Contents[0].Annotations!);
        Assert.Same(u2, updates[1]);
        Assert.Same(propertiesEmpty, Assert.Single(updates[1].Contents.OfType<TextContent>()));
        Assert.Equal("v", updates[1].Contents[0].AdditionalProperties!["k"]);
    }

    [Fact]
    public async Task Streaming_ExtractsDeltaReasoning_WhenCombinedWithEmptyOrNonEmptyTextContent()
    {
        const string chunk1Json = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3","choices":[{"index":0,"delta":{"role":"assistant","content":"","reasoning":"Step 1"},"finish_reason":null}]}
            """;
        const string chunk2Json = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3","choices":[{"index":0,"delta":{"reasoning":"Step 2","content":"Answer"},"finish_reason":"stop"}]}
            """;

        var raw1 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(chunk1Json))!;
        var raw2 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(chunk2Json))!;

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw1, Contents = [new TextContent(string.Empty)] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw2, FinishReason = ChatFinishReason.Stop, Contents = [new TextContent("Answer")] });

        using var client = new ChatClientBuilder(inner)
            .UseOpenAiReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(2, updates.Count);

        var c1 = Assert.Single(updates[0].Contents);
        Assert.Equal("Step 1", Assert.IsType<TextReasoningContent>(c1).Text);

        Assert.Equal(2, updates[1].Contents.Count);
        Assert.Equal("Step 2", Assert.IsType<TextReasoningContent>(updates[1].Contents[0]).Text);
        Assert.Equal("Answer", Assert.IsType<TextContent>(updates[1].Contents[1]).Text);
    }

    [Fact]
    public async Task NonStreaming_AppendsReasoningMessage_WhenMessagesListIsReadOnlyAndHasNoAssistant()
    {
        const string completionJson = """
            {"id":"cmpl-ro","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"recovered plan","content":"ok"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionJson))!;

        var toolOnlyReadOnly = new ChatResponse(Array.AsReadOnly([new ChatMessage(ChatRole.Tool, [new TextContent("tool out")])]))
        {
            RawRepresentation = raw
        };
        Assert.True(toolOnlyReadOnly.Messages.IsReadOnly);

        using var client1 = new ChatClientBuilder(new StubStreamChatClient(toolOnlyReadOnly))
            .UseOpenAiReasoningNormalization()
            .Build();
        var result1 = await client1.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal(2, result1.Messages.Count);
        Assert.Equal(ChatRole.Tool, result1.Messages[0].Role);
        Assert.Equal("tool out", Assert.Single(result1.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal(ChatRole.Assistant, result1.Messages[1].Role);
        Assert.Equal("recovered plan", Assert.Single(result1.Messages[1].Contents.OfType<TextReasoningContent>()).Text);

        var emptyReadOnly = new ChatResponse(Array.Empty<ChatMessage>())
        {
            RawRepresentation = raw
        };
        Assert.True(emptyReadOnly.Messages.IsReadOnly);

        using var client2 = new ChatClientBuilder(new StubStreamChatClient(emptyReadOnly))
            .UseOpenAiReasoningNormalization()
            .Build();
        var result2 = await client2.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var appended = Assert.Single(result2.Messages);
        Assert.Equal(ChatRole.Assistant, appended.Role);
        Assert.Equal("recovered plan", Assert.Single(appended.Contents.OfType<TextReasoningContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_DoesNotDuplicateResponseReasoning_WhenAssistantAlreadyHasTextReasoningContent()
    {
        const string completionJson = """
            {"id":"cmpl-dup","object":"chat.completion","created":1700000000,"model":"m","choices":[{"index":0,"message":{"role":"assistant","reasoning":"plan","content":"ok"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionJson))!;
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("plan"), new TextContent("ok")]))
        {
            RawRepresentation = raw
        };

        using var client = new ChatClientBuilder(new StubStreamChatClient(response))
            .UseOpenAiReasoningNormalization()
            .Build();
        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var msg = Assert.Single(result.Messages);
        var trc = Assert.Single(msg.Contents.OfType<TextReasoningContent>());
        Assert.Equal("plan", trc.Text);
        Assert.Equal("ok", Assert.Single(msg.Contents.OfType<TextContent>()).Text);
    }

    private sealed class StubStreamChatClient : IChatClient
    {
        private readonly ChatResponse? _response;
        private readonly ChatResponseUpdate[] _updates;

        public ChatOptions? LastOptions { get; private set; }

        public StubStreamChatClient(ChatResponse response)
        {
            _response = response;
            _updates = [];
        }

        public StubStreamChatClient(params ChatResponseUpdate[] updates)
        {
            _updates = updates;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return Task.FromResult(_response ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            foreach (var u in _updates)
            {
                await Task.Yield();
                yield return u;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
