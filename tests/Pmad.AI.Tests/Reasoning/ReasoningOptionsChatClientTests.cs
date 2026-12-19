using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ReasoningOptionsChatClientTests
{
    [Fact]
    public async Task AppliesDefaultEffortAndSuppressesTemperatureWithoutMutatingCallerOptions()
    {
        var inner = new CapturingChatClient("gpt-5");
        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.ExtraHigh;
                opt.NormalizeEffortForOpenAi = true;
            })
            .Build();

        var callerOptions = new ChatOptions { Temperature = 0.7f };
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], callerOptions);

        Assert.Equal(0.7f, callerOptions.Temperature);
        Assert.Null(callerOptions.Reasoning);

        Assert.NotNull(inner.LastOptions);
        Assert.Null(inner.LastOptions!.Temperature);
        Assert.Equal(ReasoningEffort.High, inner.LastOptions.Reasoning?.Effort);
    }

    [Fact]
    public async Task CallerReasoningEffortNoneOverridesDefaultAndOmitsReasoning()
    {
        var inner = new CapturingChatClient("o3-mini");
        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
            })
            .Build();

        var probeOptions = new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None }
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")], probeOptions);
        Assert.Null(inner.LastOptions?.Reasoning);
    }

    [Fact]
    public async Task GatesOutNonReasoningModelsAndHonorsSupportsReasoningOverride()
    {
        var inner = new CapturingChatClient("gpt-4o-mini");
        using var gatedClient = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt => opt.DefaultEffort = ReasoningEffort.Medium)
            .Build();

        await gatedClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Null(inner.LastOptions?.Reasoning);

        using var forcedClient = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.SupportsReasoning = true;
            })
            .Build();

        await forcedClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(ReasoningEffort.Medium, inner.LastOptions?.Reasoning?.Effort);
    }

    [Fact]
    public async Task ConfigureProviderOptionsReceivesRequestedEffortBeforeNoneGating()
    {
        var inner = new CapturingChatClient("qwen3:8b");
        ReasoningEffort? seenEffort = null;
        string? seenModel = null;

        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.ConfigureProviderOptions = (chatOpts, effort, modelId) =>
                {
                    seenEffort = effort;
                    seenModel = modelId;
                    chatOpts.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                    chatOpts.AdditionalProperties["think"] = effort != ReasoningEffort.None;
                };
            })
            .Build();

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        Assert.Equal(ReasoningEffort.None, seenEffort);
        Assert.Equal("qwen3:8b", seenModel);
        Assert.Null(inner.LastOptions?.Reasoning);
        Assert.Equal(false, inner.LastOptions?.AdditionalProperties?["think"]);
    }

    [Fact]
    public void UsageDetails_GetEffectiveReasoningTokenCount_UsesDirectThenAdditionalCountsFallback()
    {
        Assert.Null(((UsageDetails?)null).GetEffectiveReasoningTokenCount());

        var direct = new UsageDetails { ReasoningTokenCount = 42, AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["reasoning_tokens"] = 99 } };
        Assert.Equal(42, direct.GetEffectiveReasoningTokenCount());

        var fallback = new UsageDetails { AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cached_tokens"] = 10, ["output_reasoning_tokens"] = 128 } };
        Assert.Equal(128, fallback.GetEffectiveReasoningTokenCount());

        var negativeDirect = new UsageDetails { ReasoningTokenCount = -1, AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["reasoning_tokens"] = 64 } };
        Assert.Equal(64, negativeDirect.GetEffectiveReasoningTokenCount());

        var negativeOnly = new UsageDetails { ReasoningTokenCount = -5 };
        Assert.Null(negativeOnly.GetEffectiveReasoningTokenCount());
    }

    [Fact]
    public async Task PreservesReasoningOutputWhenEffortIsNullOnReasoningModel()
    {
        var inner = new CapturingChatClient("o3-mini");
        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.GateReasoningOnCapability = true;
                opt.DefaultEffort = null;
            })
            .Build();

        var callerOptions = new ChatOptions
        {
            Reasoning = new ReasoningOptions { Output = ReasoningOutput.Summary }
        };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], callerOptions);

        Assert.NotNull(inner.LastOptions?.Reasoning);
        Assert.Equal(ReasoningOutput.Summary, inner.LastOptions!.Reasoning!.Output);
        Assert.Null(inner.LastOptions.Reasoning.Effort);
    }

    [Fact]
    public async Task UseReasoningOptions_WorksWithoutConfigureCallback()
    {
        var inner = new CapturingChatClient("gpt-5");
        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions()
            .Build();

        await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Temperature = 0.5f });

        Assert.NotNull(inner.LastOptions);
        Assert.Null(inner.LastOptions!.Temperature);
    }

    [Fact]
    public async Task PopulateChatOptionsReasoningFalse_ClearsReasoningWhileCallingProviderHook()
    {
        var seenCalls = new List<(string? ModelId, ReasoningEffort? Effort)>();
        var deepSeekInner = new CapturingChatClient("deepseek-r1");
        using var ollamaClient = new ChatClientBuilder(deepSeekInner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.High;
                opt.PopulateChatOptionsReasoning = false;
                opt.ConfigureProviderOptions = (chatOpts, effort, modelId) =>
                {
                    seenCalls.Add((modelId, effort));
                    chatOpts.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                    chatOpts.AdditionalProperties["think"] = effort == ReasoningEffort.None ? false : "high";
                };
            })
            .Build();

        await ollamaClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } });

        Assert.Null(deepSeekInner.LastOptions?.Reasoning);
        Assert.Equal("high", deepSeekInner.LastOptions?.AdditionalProperties?["think"]);

        var geminiInner = new CapturingChatClient("gemini-2.0-flash");
        using var geminiClient = new ChatClientBuilder(geminiInner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.GateReasoningOnCapability = false;
                opt.PopulateChatOptionsReasoning = false;
                opt.ConfigureProviderOptions = (chatOpts, effort, modelId) =>
                {
                    seenCalls.Add((modelId, effort));
                };
            })
            .Build();

        await geminiClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });

        Assert.Null(geminiInner.LastOptions?.Reasoning);
        Assert.Equal([("deepseek-r1", ReasoningEffort.High), ("gemini-2.0-flash", ReasoningEffort.None)], seenCalls);
    }

    [Fact]
    public async Task Streaming_AppliesDefaultsGatesCapabilityAndSuppressesTemperatureWithoutMutatingCallerOptions()
    {
        var inner = new CapturingChatClient("gpt-5");
        using var client = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.ExtraHigh;
                opt.NormalizeEffortForOpenAi = true;
            })
            .Build();

        var callerOptions = new ChatOptions { Temperature = 0.6f };
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], callerOptions))
        {
        }

        Assert.Equal(0.6f, callerOptions.Temperature);
        Assert.Null(callerOptions.Reasoning);
        Assert.NotNull(inner.LastOptions);
        Assert.Null(inner.LastOptions!.Temperature);
        Assert.Equal(ReasoningEffort.High, inner.LastOptions.Reasoning?.Effort);

        var nonReasoningInner = new CapturingChatClient("gpt-4o-mini");
        using var gatedClient = new ChatClientBuilder(nonReasoningInner)
            .UseReasoningOptions(opt => opt.DefaultEffort = ReasoningEffort.Medium)
            .Build();

        await foreach (var _ in gatedClient.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } }))
        {
        }

        Assert.Null(nonReasoningInner.LastOptions?.Reasoning);
    }

    [Fact]
    public async Task Claude_SuppressesTemperatureWhenProviderHookManagesReasoning()
    {
        var inner = new CapturingChatClient("anthropic/claude-sonnet-4");

        using var hookClient = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.PopulateChatOptionsReasoning = false;
                opt.ConfigureProviderOptions = (chatOpts, effort, _) =>
                {
                    chatOpts.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                    chatOpts.AdditionalProperties["thinking_effort"] = effort;
                };
            })
            .Build();

        await hookClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Temperature = 0.7f });
        Assert.Null(inner.LastOptions?.Temperature);

        await hookClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Temperature = 0.7f, Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None } });
        Assert.Equal(0.7f, inner.LastOptions?.Temperature);

        using var hookOptOutClient = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.PopulateChatOptionsReasoning = false;
                opt.SupportsReasoning = false;
                opt.ConfigureProviderOptions = (_, _, _) => { };
            })
            .Build();

        await hookOptOutClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Temperature = 0.7f });
        Assert.Equal(0.7f, inner.LastOptions?.Temperature);

        using var defaultGatedClient = new ChatClientBuilder(inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
            })
            .Build();

        await defaultGatedClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { Temperature = 0.7f });
        Assert.Null(inner.LastOptions?.Reasoning);
        Assert.Equal(0.7f, inner.LastOptions?.Temperature);
    }

    [Fact]
    public async Task PopulateChatOptionsReasoningFalse_WithoutProviderHook_PreservesClaudeTemperatureAndSuppressesGpt5()
    {
        var claudeInner = new CapturingChatClient("anthropic/claude-sonnet-4");
        using var ungatedClaudeClient = new ChatClientBuilder(claudeInner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.PopulateChatOptionsReasoning = false;
                opt.GateReasoningOnCapability = false;
            })
            .Build();

        await ungatedClaudeClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Temperature = 0.7f });

        Assert.Null(claudeInner.LastOptions?.Reasoning);
        Assert.Equal(0.7f, claudeInner.LastOptions?.Temperature);

        using var forcedClaudeClient = new ChatClientBuilder(claudeInner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.PopulateChatOptionsReasoning = false;
                opt.SupportsReasoning = true;
            })
            .Build();

        await forcedClaudeClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Temperature = 0.7f });

        Assert.Null(claudeInner.LastOptions?.Reasoning);
        Assert.Equal(0.7f, claudeInner.LastOptions?.Temperature);

        var gpt5Inner = new CapturingChatClient("gpt-5");
        using var gpt5Client = new ChatClientBuilder(gpt5Inner)
            .UseReasoningOptions(opt =>
            {
                opt.DefaultEffort = ReasoningEffort.Medium;
                opt.PopulateChatOptionsReasoning = false;
                opt.GateReasoningOnCapability = false;
            })
            .Build();

        await gpt5Client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Temperature = 0.7f });

        Assert.Null(gpt5Inner.LastOptions?.Reasoning);
        Assert.Null(gpt5Inner.LastOptions?.Temperature);
    }

    private sealed class CapturingChatClient : IChatClient
    {
        private readonly ChatClientMetadata _metadata;
        public ChatOptions? LastOptions { get; private set; }

        public CapturingChatClient(string defaultModelId)
        {
            _metadata = new ChatClientMetadata("stub", defaultModelId: defaultModelId);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? _metadata : null;

        public void Dispose() { }
    }
}
