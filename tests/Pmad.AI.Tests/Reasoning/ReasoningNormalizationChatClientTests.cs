using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ReasoningNormalizationChatClientTests
{
    [Fact]
    public async Task Streaming_PreservesSingleAndCrossChunkThinkTagsVerbatim_WithoutBuffering()
    {
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<thi")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("nk>Step 1")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("</th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink>Hello!")] });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(4, updates.Count);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Equal("<think>Step 1</think>Hello!", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task Streaming_PreservesSingleChunkThinkTagsBacktickedNestedAndStrayCloseTag()
    {
        var u1 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Use `<think>...</think>` syntax. ")] };
        var u2 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<think>outer <think>inner</think> end</think> ")] };
        var u3 = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Stray </think> tag.")] };
        var inner = new StubChatClient(u1, u2, u3);

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(3, updates.Count);
        Assert.Same(u1, updates[0]);
        Assert.Same(u2, updates[1]);
        Assert.Same(u3, updates[2]);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.Equal(
            "Use `<think>...</think>` syntax. <think>outer <think>inner</think> end</think> Stray </think> tag.",
            string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task Streaming_PreservesLiteralThinkTagsBeforeDuringAndAfterStructuredReasoning()
    {
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Code <th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Plan")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink> and <think>literal</think>")] });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var updates = new List<ChatResponseUpdate>();
        var text = new List<string>();
        var reasoning = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
            foreach (var c in update.Contents)
            {
                if (c is TextReasoningContent trc) reasoning.Add(trc.Text);
                else if (c is TextContent tc) text.Add(tc.Text);
            }
        }

        Assert.Equal(3, updates.Count);
        Assert.Equal("Plan", string.Concat(reasoning));
        Assert.Equal("Code <think> and <think>literal</think>", string.Concat(text));
    }

    [Fact]
    public async Task Streaming_EmitsPartialTagPrefixesImmediatelyBeforeFunctionCallFinishAndToolUpdates()
    {
        var toolCall = new FunctionCallContent("call_1", "ping");
        var beforeToolCall = new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Check x <")] };
        var toolCallUpdate = new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = ChatFinishReason.ToolCalls, Contents = [toolCall] };

        using var tcClient = new ChatClientBuilder(new StubChatClient(beforeToolCall, toolCallUpdate))
            .UseReasoningNormalization()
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

        using var roleClient = new ChatClientBuilder(new StubChatClient(beforeToolMsg, toolUpdate))
            .UseReasoningNormalization()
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
        using var finishClient = new ChatClientBuilder(new StubChatClient(finishUpdate))
            .UseReasoningNormalization()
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
    public async Task Streaming_PreservesUpdateWithContinuationTokenAndPredicateWhenEmptyTextStripped()
    {
        var token = ResponseContinuationToken.FromBytes(new byte[] { 1, 2, 3 });
        var preservedRaw = new object();
        var inner = new StubChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                ContinuationToken = token,
                Contents = [new TextContent(string.Empty)]
            },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = preservedRaw,
                Contents = [new TextContent(string.Empty)]
            },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("<think>keep</think>Done")]
            });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization(opt =>
            {
                opt.PreserveEmptyStreamUpdatePredicate = raw => ReferenceEquals(raw, preservedRaw);
            })
            .Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(3, updates.Count);
        Assert.Same(token, updates[0].ContinuationToken);
        Assert.Empty(updates[0].Contents);
        Assert.Same(preservedRaw, updates[1].RawRepresentation);
        Assert.Empty(updates[1].Contents);
        Assert.Empty(updates[2].Contents.OfType<TextReasoningContent>());
        Assert.Equal("<think>keep</think>Done", Assert.Single(updates[2].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_PreservesLiteralThinkTagsInAllMessages_IncludingReadOnlyContents()
    {
        var userMsg = new ChatMessage(ChatRole.User, [new TextContent("Quote <think>user</think>")]);
        var toolMsg = new ChatMessage(ChatRole.Tool, [new TextContent("File has <think>tag</think>")]);
        var assistantMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("<think>plan</think>ok")]));

        Assert.True(assistantMsg.Contents.IsReadOnly);

        var inner = new StubChatClient(new ChatResponse([userMsg, toolMsg, assistantMsg]));
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Empty(response.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Quote <think>user</think>", Assert.Single(response.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Empty(response.Messages[1].Contents.OfType<TextReasoningContent>());
        Assert.Equal("File has <think>tag</think>", Assert.Single(response.Messages[1].Contents.OfType<TextContent>()).Text);
        Assert.Empty(response.Messages[2].Contents.OfType<TextReasoningContent>());
        Assert.Equal("<think>plan</think>ok", Assert.Single(response.Messages[2].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_ExtractsRawReasoningHookWithoutDuplicatingExistingReasoning()
    {
        var rawResp = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("<think>literal</think>Reply")]))
        {
            RawRepresentation = "raw-plan"
        };
        var inner = new StubChatClient(rawResp);

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization(opt =>
            {
                opt.RawResponseReasoningExtractor = raw => raw as string;
            })
            .Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        var msg = Assert.Single(response.Messages);
        var trc = Assert.Single(msg.Contents.OfType<TextReasoningContent>());
        Assert.Equal("raw-plan", trc.Text);
        Assert.Equal("<think>literal</think>Reply", Assert.Single(msg.Contents.OfType<TextContent>()).Text);

        var dupResp = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("existing"), new TextContent("Reply")]))
        {
            RawRepresentation = "raw-plan"
        };
        using var dupClient = new ChatClientBuilder(new StubChatClient(dupResp))
            .UseReasoningNormalization(opt => opt.RawResponseReasoningExtractor = raw => raw as string)
            .Build();

        var dupResult = await dupClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal("existing", Assert.Single(dupResult.Messages.Single().Contents.OfType<TextReasoningContent>()).Text);
    }

    [Fact]
    public async Task PreservesTextContentMetadataInStreamingAndNonStreaming()
    {
        var annotation = new AIAnnotation();
        var streamText = new TextContent("Hello <think>raw</think>")
        {
            Annotations = [annotation],
            AdditionalProperties = new AdditionalPropertiesDictionary { ["k"] = "v" }
        };
        var streamInner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("thought")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [streamText] });

        using var streamClient = new ChatClientBuilder(streamInner).UseReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in streamClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        var emittedStreamText = Assert.Single(updates[1].Contents.OfType<TextContent>());
        Assert.Same(streamText, emittedStreamText);
        Assert.Contains(annotation, emittedStreamText.Annotations!);
        Assert.Equal("v", emittedStreamText.AdditionalProperties!["k"]);

        var respText = new TextContent("Plain <think>answer</think>")
        {
            Annotations = [annotation],
            AdditionalProperties = new AdditionalPropertiesDictionary { ["meta"] = 123 }
        };
        var respInner = new StubChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, [respText])));
        using var respClient = new ChatClientBuilder(respInner).UseReasoningNormalization().Build();
        var response = await respClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var emittedRespText = Assert.Single(response.Messages[0].Contents.OfType<TextContent>());
        Assert.Same(respText, emittedRespText);
        Assert.Equal(123, emittedRespText.AdditionalProperties!["meta"]);
    }

    [Fact]
    public async Task ProtectedDataReasoningContent_PreventsDuplicateRawReasoningAndPreservesLiteralThinkTags()
    {
        var protectedReasoning = new TextReasoningContent(string.Empty) { ProtectedData = "opaque-sig" };
        var streamInner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = "ignored-raw", Contents = [protectedReasoning] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Keep <think>raw</think>")] });

        using var streamClient = new ChatClientBuilder(streamInner)
            .UseReasoningNormalization(opt => opt.RawStreamUpdateReasoningExtractor = raw => raw as string)
            .Build();

        var streamUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in streamClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            streamUpdates.Add(u);
        }

        Assert.Single(streamUpdates[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("opaque-sig", streamUpdates[0].Contents.OfType<TextReasoningContent>().Single().ProtectedData);
        Assert.Equal("Keep <think>raw</think>", Assert.Single(streamUpdates[1].Contents.OfType<TextContent>()).Text);

        var respInner = new StubChatClient(new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextReasoningContent(string.Empty) { ProtectedData = "opaque-sig" }, new TextContent("Keep <think>raw</think>")]))
        {
            RawRepresentation = "ignored-raw"
        });
        using var respClient = new ChatClientBuilder(respInner)
            .UseReasoningNormalization(opt => opt.RawResponseReasoningExtractor = raw => raw as string)
            .Build();
        var response = await respClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("Keep <think>raw</think>", Assert.Single(response.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Single(response.Messages[0].Contents.OfType<TextReasoningContent>());
    }

    [Fact]
    public async Task NonStreaming_RawResponseExtractorFallsBackPastNonMatchingRawRepresentations()
    {
        var msg0 = new ChatMessage(ChatRole.Assistant, [new TextContent("First")]) { RawRepresentation = "ignore-msg0" };
        var msg1 = new ChatMessage(ChatRole.Assistant, [new TextContent("Second")]) { RawRepresentation = "match:plan" };
        var response = new ChatResponse([msg0, msg1]) { RawRepresentation = "ignore-resp" };

        var inner = new StubChatClient(response);
        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization(opt =>
            {
                opt.RawResponseReasoningExtractor = raw =>
                    raw is string s && s.StartsWith("match:", StringComparison.Ordinal) ? s["match:".Length..] : null;
            })
            .Build();

        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Empty(result.Messages[0].Contents.OfType<TextReasoningContent>());
        var trc = Assert.Single(result.Messages[1].Contents.OfType<TextReasoningContent>());
        Assert.Equal("plan", trc.Text);
    }

    [Fact]
    public async Task NonStreaming_ExtractsRawReasoningForAllAssistantMessages_AndIgnoresNonAssistant()
    {
        var userMsg = new ChatMessage(ChatRole.User, [new TextContent("Prompt")]) { RawRepresentation = "match:user-ignored" };
        var assistant1 = new ChatMessage(ChatRole.Assistant, [new TextContent("First")]) { RawRepresentation = "match:plan-1" };
        var assistant2 = new ChatMessage(ChatRole.Assistant, [new TextContent("Second")]) { RawRepresentation = "match:plan-2" };
        var response = new ChatResponse([userMsg, assistant1, assistant2]);

        var inner = new StubChatClient(response);
        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization(opt =>
            {
                opt.RawResponseReasoningExtractor = raw =>
                    raw is string s && s.StartsWith("match:", StringComparison.Ordinal) ? s["match:".Length..] : null;
            })
            .Build();

        var result = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Empty(result.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("plan-1", Assert.Single(result.Messages[1].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("plan-2", Assert.Single(result.Messages[2].Contents.OfType<TextReasoningContent>()).Text);

        var onlyNonAssistant = new ChatResponse([new ChatMessage(ChatRole.Tool, [new TextContent("Tool output")])])
        {
            RawRepresentation = "match:orphan"
        };
        var nonAssistantInner = new StubChatClient(onlyNonAssistant);
        using var nonAssistantClient = new ChatClientBuilder(nonAssistantInner)
            .UseReasoningNormalization(opt =>
            {
                opt.RawResponseReasoningExtractor = raw =>
                    raw is string s && s.StartsWith("match:", StringComparison.Ordinal) ? s["match:".Length..] : null;
            })
            .Build();

        var nonAssistantResult = await nonAssistantClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Empty(nonAssistantResult.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal(2, nonAssistantResult.Messages.Count);
        Assert.Equal(ChatRole.Assistant, nonAssistantResult.Messages[1].Role);
        Assert.Equal("orphan", Assert.Single(nonAssistantResult.Messages[1].Contents.OfType<TextReasoningContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_HandlesReadOnlyContentsForNoOpAndRawPrepend()
    {
        var noOpMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("Plain")]));
        var prependMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("Reply")]))
        {
            RawRepresentation = "plan"
        };

        Assert.True(noOpMsg.Contents.IsReadOnly);
        Assert.True(prependMsg.Contents.IsReadOnly);

        var innerNoOp = new StubChatClient(new ChatResponse([noOpMsg]));
        using var clientNoOp = new ChatClientBuilder(innerNoOp).UseReasoningNormalization().Build();
        var noOpResult = await clientNoOp.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal("Plain", Assert.Single(noOpResult.Messages[0].Contents.OfType<TextContent>()).Text);

        var innerPrepend = new StubChatClient(new ChatResponse([prependMsg]));
        using var clientPrepend = new ChatClientBuilder(innerPrepend)
            .UseReasoningNormalization(opt => opt.RawResponseReasoningExtractor = raw => raw as string)
            .Build();
        var prependResult = await clientPrepend.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal("plan", Assert.Single(prependResult.Messages[0].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("Reply", Assert.Single(prependResult.Messages[0].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_NoOpFastPathReturnsOriginalUpdateInstance_IncludingThinkTags()
    {
        var plainUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("Plain <think>chunk</think>")]
        };
        var reasoningUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextReasoningContent("thought")]
        };
        var metadataOnlyUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            RawRepresentation = new object()
        };

        var inner = new StubChatClient(plainUpdate, reasoningUpdate, metadataOnlyUpdate);
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(3, updates.Count);
        Assert.Same(plainUpdate, updates[0]);
        Assert.Same(reasoningUpdate, updates[1]);
        Assert.Same(metadataOnlyUpdate, updates[2]);
    }

    [Fact]
    public async Task Streaming_PropagatesDroppedInitialHeaderMetadataOntoNextEmittedUpdate()
    {
        var createdAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        var subsequentPlain = new ChatResponseUpdate { Contents = [new TextContent(" world")] };
        var emptyHeaderInner = new StubChatClient(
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
            subsequentPlain);

        using var emptyHeaderClient = new ChatClientBuilder(emptyHeaderInner).UseReasoningNormalization().Build();
        var emptyHeaderUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in emptyHeaderClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            emptyHeaderUpdates.Add(u);
        }

        Assert.Equal(2, emptyHeaderUpdates.Count);
        Assert.Equal(ChatRole.Assistant, emptyHeaderUpdates[0].Role);
        Assert.Equal("bot", emptyHeaderUpdates[0].AuthorName);
        Assert.Equal("m1", emptyHeaderUpdates[0].ModelId);
        Assert.Equal("r1", emptyHeaderUpdates[0].ResponseId);
        Assert.Equal("msg1", emptyHeaderUpdates[0].MessageId);
        Assert.Equal("conv1", emptyHeaderUpdates[0].ConversationId);
        Assert.Equal(createdAt, emptyHeaderUpdates[0].CreatedAt);
        Assert.Equal("Hello", Assert.Single(emptyHeaderUpdates[0].Contents.OfType<TextContent>()).Text);
        // Subsequent chunk must stay zero-copy
        Assert.Same(subsequentPlain, emptyHeaderUpdates[1]);
    }

    private sealed class StubChatClient : IChatClient
    {
        private readonly ChatResponse? _response;
        private readonly ChatResponseUpdate[] _updates;

        public StubChatClient(ChatResponse response)
        {
            _response = response;
            _updates = [];
        }

        public StubChatClient(params ChatResponseUpdate[] updates)
        {
            _updates = updates;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_response ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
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
