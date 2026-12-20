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
