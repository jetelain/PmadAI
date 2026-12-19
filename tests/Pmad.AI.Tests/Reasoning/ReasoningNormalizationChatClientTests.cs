using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ReasoningNormalizationChatClientTests
{
    [Fact]
    public async Task Streaming_SplitsCrossChunkThinkTagsIntoTextReasoningContent()
    {
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("<thi")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("nk>Step 1")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("</th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink>Hello!")] });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var reasoning = new List<string>();
        var text = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var c in update.Contents)
            {
                if (c is TextReasoningContent trc) reasoning.Add(trc.Text);
                else if (c is TextContent tc) text.Add(tc.Text);
            }
        }

        Assert.Equal("Step 1", string.Concat(reasoning));
        Assert.Equal("Hello!", string.Concat(text));
    }

    [Fact]
    public async Task Streaming_PreservesLiteralThinkTagOnceStructuredReasoningIsActive()
    {
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Internal thought")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Use <think> literally")] });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var reasoning = new List<string>();
        var text = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var c in update.Contents)
            {
                if (c is TextReasoningContent trc) reasoning.Add(trc.Text);
                else if (c is TextContent tc) text.Add(tc.Text);
            }
        }

        Assert.Equal("Internal thought", string.Concat(reasoning));
        Assert.Equal("Use <think> literally", string.Concat(text));
    }

    [Fact]
    public async Task Streaming_FlushesPendingPartialTagAsLiteralWhenStructuredReasoningBeginsMidStream()
    {
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Code <th")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("Plan")] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ink>")] });

        using var client = new ChatClientBuilder(inner)
            .UseReasoningNormalization()
            .Build();

        var text = new List<string>();
        var reasoning = new List<string>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            foreach (var c in update.Contents)
            {
                if (c is TextReasoningContent trc) reasoning.Add(trc.Text);
                else if (c is TextContent tc) text.Add(tc.Text);
            }
        }

        Assert.Equal("Plan", string.Concat(reasoning));
        Assert.Equal("Code <think>", string.Concat(text));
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
        // Literal <think> is preserved because structured reasoning was extracted
        Assert.Equal("<think>literal</think>Reply", Assert.Single(msg.Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task PreservesTextContentMetadataInStreamingAndNonStreaming()
    {
        var annotation = new AIAnnotation();
        var streamText = new TextContent("Hello")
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

        var respText = new TextContent("Plain answer")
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
    public async Task Streaming_PreservesUpdateWithContinuationTokenWhenTextIsBuffered()
    {
        var token = ResponseContinuationToken.FromBytes(new byte[] { 1, 2, 3 });
        var inner = new StubChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                ContinuationToken = token,
                Contents = [new TextContent("<thi")]
            },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("nk>Step</think>Done")]
            });

        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(2, updates.Count);
        Assert.Same(token, updates[0].ContinuationToken);
        Assert.Equal("Step", Assert.Single(updates[1].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("Done", Assert.Single(updates[1].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_DoesNotRewriteThinkTagsInNonAssistantMessages()
    {
        var userMsg = new ChatMessage(ChatRole.User, [new TextContent("Quote <think>user</think>")]);
        var toolMsg = new ChatMessage(ChatRole.Tool, [new TextContent("File has <think>tag</think>")]);
        var assistantMsg = new ChatMessage(ChatRole.Assistant, [new TextContent("<think>plan</think>ok")]);

        var inner = new StubChatClient(new ChatResponse([userMsg, toolMsg, assistantMsg]));
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Empty(response.Messages[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Quote <think>user</think>", Assert.Single(response.Messages[0].Contents.OfType<TextContent>()).Text);
        Assert.Empty(response.Messages[1].Contents.OfType<TextReasoningContent>());
        Assert.Equal("File has <think>tag</think>", Assert.Single(response.Messages[1].Contents.OfType<TextContent>()).Text);
        Assert.Equal("plan", Assert.Single(response.Messages[2].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("ok", Assert.Single(response.Messages[2].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task ProtectedDataReasoningContent_ActivatesStructuredModeAndPreservesLiteralThinkTags()
    {
        var protectedReasoning = new TextReasoningContent(string.Empty) { ProtectedData = "opaque-sig" };
        var streamInner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [protectedReasoning] },
            new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Keep <think>raw</think>")] });

        using var streamClient = new ChatClientBuilder(streamInner).UseReasoningNormalization().Build();
        var text = new List<string>();
        await foreach (var u in streamClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            text.AddRange(u.Contents.OfType<TextContent>().Select(t => t.Text));
        }

        Assert.Equal("Keep <think>raw</think>", string.Concat(text));

        var respInner = new StubChatClient(new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [new TextReasoningContent(string.Empty) { ProtectedData = "opaque-sig" }, new TextContent("Keep <think>raw</think>")])));
        using var respClient = new ChatClientBuilder(respInner).UseReasoningNormalization().Build();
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
    public async Task Streaming_PreservesTextContentInstanceWhenNoStructuredReasoningAndNoThinkTag()
    {
        var annotation = new AIAnnotation();
        var streamText = new TextContent("Normal chunk")
        {
            Annotations = [annotation],
            AdditionalProperties = new AdditionalPropertiesDictionary { ["k"] = "v" }
        };
        var inner = new StubChatClient(new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [streamText] });
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        var emitted = Assert.Single(updates.Single().Contents.OfType<TextContent>());
        Assert.Same(streamText, emitted);
        Assert.Contains(annotation, emitted.Annotations!);
        Assert.Equal("v", emitted.AdditionalProperties!["k"]);
    }

    [Fact]
    public async Task Streaming_DoesNotRewriteThinkTagsOnNonAssistantUpdates()
    {
        var toolUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Tool,
            Contents = [new TextContent("File contains <think>literal</think>")]
        };
        var assistantUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("<think>plan</think>done")]
        };

        var inner = new StubChatClient(toolUpdate, assistantUpdate);
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Same(toolUpdate, updates[0]);
        Assert.Empty(updates[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("File contains <think>literal</think>", Assert.Single(updates[0].Contents.OfType<TextContent>()).Text);

        Assert.Equal("plan", Assert.Single(updates[1].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("done", Assert.Single(updates[1].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_FlushesBufferedPartialTagBeforeNonAssistantUpdate()
    {
        var toolUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Tool,
            Contents = [new TextContent("tool result")]
        };
        var inner = new StubChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, ModelId = "m1", ResponseId = "r1", Contents = [new TextContent("Hello <thi")] },
            toolUpdate);

        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(3, updates.Count);
        Assert.Equal("Hello ", Assert.Single(updates[0].Contents.OfType<TextContent>()).Text);
        Assert.Equal(ChatRole.Assistant, updates[1].Role);
        Assert.Equal("m1", updates[1].ModelId);
        Assert.Equal("r1", updates[1].ResponseId);
        Assert.Equal("<thi", Assert.Single(updates[1].Contents.OfType<TextContent>()).Text);
        Assert.Same(toolUpdate, updates[2]);
    }

    [Fact]
    public async Task Streaming_NoOpFastPathReturnsOriginalUpdateInstance()
    {
        var plainUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("Plain chunk")]
        };
        var reasoningUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextReasoningContent("thought")]
        };
        var afterStructuredUpdate = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent("Literal <think> kept")]
        };

        var inner = new StubChatClient(plainUpdate, reasoningUpdate, afterStructuredUpdate);
        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(3, updates.Count);
        Assert.Same(plainUpdate, updates[0]);
        Assert.Same(reasoningUpdate, updates[1]);
        Assert.Same(afterStructuredUpdate, updates[2]);
    }

    [Fact]
    public async Task NonStreaming_DoesNotSuppressAssistantThinkParsingWhenNonAssistantMessageHasReasoning()
    {
        var userMsg = new ChatMessage(ChatRole.User, [new TextReasoningContent("user trace"), new TextContent("Prompt")]);
        var assistantMsg = new ChatMessage(ChatRole.Assistant, [new TextContent("<think>plan</think>answer")]);
        var inner = new StubChatClient(new ChatResponse([userMsg, assistantMsg]));

        using var client = new ChatClientBuilder(inner).UseReasoningNormalization().Build();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        Assert.Equal("plan", Assert.Single(response.Messages[1].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("answer", Assert.Single(response.Messages[1].Contents.OfType<TextContent>()).Text);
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
    public async Task NonStreaming_HandlesReadOnlyContentsForNoOpRawPrependAndThinkSplit()
    {
        var noOpMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("Plain")]));
        var prependMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("Reply")]))
        {
            RawRepresentation = "plan"
        };
        var splitMsg = new ChatMessage(ChatRole.Assistant, Array.AsReadOnly<AIContent>([new TextContent("<think>step</think>ok")]));

        Assert.True(noOpMsg.Contents.IsReadOnly);
        Assert.True(prependMsg.Contents.IsReadOnly);
        Assert.True(splitMsg.Contents.IsReadOnly);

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

        var innerSplit = new StubChatClient(new ChatResponse([splitMsg]));
        using var clientSplit = new ChatClientBuilder(innerSplit).UseReasoningNormalization().Build();
        var splitResult = await clientSplit.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal("step", Assert.Single(splitResult.Messages[0].Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("ok", Assert.Single(splitResult.Messages[0].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_PropagatesDroppedInitialHeaderMetadataOntoNextEmittedUpdate()
    {
        var createdAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // Scenario 1: empty TextContent("") chunk 0 followed by fast-path plain text chunk with Role = null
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

        // Scenario 2: buffered partial "<thi" chunk 0 followed by "nk>plan</think>Hi" with Role = null
        var bufferedInner = new StubChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                AuthorName = "bot2",
                ModelId = "m2",
                ResponseId = "r2",
                MessageId = "msg2",
                ConversationId = "conv2",
                CreatedAt = createdAt,
                Contents = [new TextContent("<thi")]
            },
            new ChatResponseUpdate { Contents = [new TextContent("nk>plan</think>Hi")] });

        using var bufferedClient = new ChatClientBuilder(bufferedInner).UseReasoningNormalization().Build();
        var bufferedUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in bufferedClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            bufferedUpdates.Add(u);
        }

        var emitted = Assert.Single(bufferedUpdates);
        Assert.Equal(ChatRole.Assistant, emitted.Role);
        Assert.Equal("bot2", emitted.AuthorName);
        Assert.Equal("m2", emitted.ModelId);
        Assert.Equal("r2", emitted.ResponseId);
        Assert.Equal("msg2", emitted.MessageId);
        Assert.Equal("conv2", emitted.ConversationId);
        Assert.Equal(createdAt, emitted.CreatedAt);
        Assert.Equal("plan", Assert.Single(emitted.Contents.OfType<TextReasoningContent>()).Text);
        Assert.Equal("Hi", Assert.Single(emitted.Contents.OfType<TextContent>()).Text);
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
