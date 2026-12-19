using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ChatTokenUsage = OpenAI.Chat.ChatTokenUsage;

namespace Pmad.AI.OpenAI.Tests;

public class OpenAiUsageMetadataExtractorTests
{
    [Fact]
    public void ExtractCachedInputTokens_ReadsUsageDetailsAndRawFallbacks()
    {
        var fromDetails = new UsageDetails { CachedInputTokenCount = 512 };
        Assert.Equal(512, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(fromDetails));

        var fromAdditionalCounts = new UsageDetails
        {
            AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_read_input_tokens"] = 256 }
        };
        Assert.Equal(256, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(fromAdditionalCounts));

        using var usageDoc = JsonDocument.Parse("""{"prompt_tokens": 1000, "completion_tokens": 150, "prompt_tokens_details": {"cached_tokens": 600}, "cost": 0.0042}""");
        var props = new AdditionalPropertiesDictionary { ["usage"] = usageDoc.RootElement.Clone() };

        Assert.Equal(600, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, props));
        Assert.Equal((1000L, 150L), OpenAiUsageMetadataExtractor.ExtractTokenCounts(props, null));
        Assert.Equal(0.0042m, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(null, props));
    }

    [Fact]
    public void ExtractProviderReportedCostUsd_ReadsChatTokenUsagePatch()
    {
        const string usageJson = """
            {"prompt_tokens":120,"completion_tokens":40,"total_tokens":160,"cost":0.0125,"prompt_tokens_details":{"cached_tokens":80}}
            """;
        var tokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(usageJson))!;
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            RawRepresentation = tokenUsage
        };

        Assert.Equal(0.0125m, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(response));
        Assert.Equal(80, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(response));
        Assert.Equal((120L, 40L), OpenAiUsageMetadataExtractor.ExtractTokenCounts(null, tokenUsage));
        Assert.Equal(50, OpenAiUsageMetadataExtractor.ClampCachedInputTokens(80, 50));
    }

    [Fact]
    public void ExtractTokenCountsAndCachedTokens_IgnoreNonNumericJsonWithoutThrowing()
    {
        using var usageDoc = JsonDocument.Parse("""
            {"prompt_tokens": null, "completion_tokens": "42", "prompt_tokens_details": {"cached_tokens": null}, "cached_tokens": "10", "cache_read_input_tokens": true}
            """);
        var props = new AdditionalPropertiesDictionary { ["usage"] = usageDoc.RootElement.Clone() };

        Assert.Equal((null, null), OpenAiUsageMetadataExtractor.ExtractTokenCounts(props, null));
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, props));

        using var partialDoc = JsonDocument.Parse("""
            {"prompt_tokens": 200, "completion_tokens": null, "cache_read_input_tokens": 75}
            """);
        var partialProps = new AdditionalPropertiesDictionary { ["usage"] = partialDoc.RootElement.Clone() };

        Assert.Equal((200L, null), OpenAiUsageMetadataExtractor.ExtractTokenCounts(partialProps, null));
        Assert.Equal(75, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, partialProps));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":80}""", 80L)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cache_read_input_tokens":50}""", 50L)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":-5}""", null)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":null}""", null)]
    public void ExtractCachedInputTokens_ReadsTopLevelChatTokenUsagePatchFallback(string usageJson, long? expected)
    {
        var tokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(usageJson))!;
        Assert.Equal(expected, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, tokenUsage));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":"0.0125"}""", "0.0125")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":1e-5}""", "0.00001")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":-0.01}""", null)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":1e30}""", null)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":null}""", null)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":{}}""", null)]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":true}""", null)]
    public void ExtractProviderReportedCostUsd_HandlesFormatsAndInvalidValues(string usageJson, string? expectedDecimal)
    {
        var tokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(usageJson))!;
        var update = new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails()) { RawRepresentation = tokenUsage }] };
        decimal? expected = expectedDecimal is null ? null : decimal.Parse(expectedDecimal, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(update));
    }

    [Fact]
    public void Extractors_HandleCyclicRawRepresentationAndNullMessages()
    {
        var cyclicResponse = new ChatResponse();
        cyclicResponse.RawRepresentation = cyclicResponse;
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(cyclicResponse));
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(cyclicResponse));

        var usage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cost":0.02,"cached_tokens":4}"""))!;
        var messages = new List<ChatMessage>
        {
            null!,
            new(ChatRole.Assistant, [new UsageContent(new UsageDetails()) { RawRepresentation = usage }])
        };
        var responseWithNullMessage = new ChatResponse(messages);

        Assert.Equal(4, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(responseWithNullMessage));
        Assert.Equal(0.02m, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(responseWithNullMessage));
    }

    [Fact]
    public void ExtractCachedInputTokens_DoesNotShadowTopLevelPatchWhenDetailsCachedCountIsZero()
    {
        const string audioZeroWithTopLevelCacheRead = """
            {"prompt_tokens":1000,"completion_tokens":50,"total_tokens":1050,"prompt_tokens_details":{"audio_tokens":0},"cache_read_input_tokens":500}
            """;
        var tokenUsageWithFallback = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(audioZeroWithTopLevelCacheRead))!;
        Assert.Equal(500, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, tokenUsageWithFallback));

        const string explicitZeroWithoutFallback = """
            {"prompt_tokens":1000,"completion_tokens":50,"total_tokens":1050,"prompt_tokens_details":{"cached_tokens":0}}
            """;
        var tokenUsageExplicitZero = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(explicitZeroWithoutFallback))!;
        Assert.Equal(0, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, tokenUsageExplicitZero));
    }

    [Theory]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":"abc"}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":{}}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":true}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cached_tokens":12.5}""")]
    [InlineData("""{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15,"cache_read_input_tokens":"not-a-number"}""")]
    public void ExtractCachedInputTokens_IgnoresMalformedPatchValuesWithoutThrowing(string usageJson)
    {
        var tokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(usageJson))!;
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, tokenUsage));
    }

    [Fact]
    public void ExtractCachedInputTokens_ChatResponseUpdateOverloadReadsUsageContentAndFallbacks()
    {
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractCachedInputTokens((ChatResponseUpdate?)null));

        var usage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"prompt_tokens_details":{"cached_tokens":64}}"""))!;
        var updateWithUsageContent = new ChatResponseUpdate
        {
            Contents = [new UsageContent(new UsageDetails()) { RawRepresentation = usage }]
        };
        Assert.Equal(64, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(updateWithUsageContent));

        using var usageDoc = JsonDocument.Parse("""{"prompt_tokens":100,"completion_tokens":20,"cache_read_input_tokens":32}""");
        var updateWithAdditionalProps = new ChatResponseUpdate
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = usageDoc.RootElement.Clone() }
        };
        Assert.Equal(32, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(updateWithAdditionalProps));

        var updateWithRaw = new ChatResponseUpdate { RawRepresentation = usage };
        Assert.Equal(64, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(updateWithRaw));
    }

    [Fact]
    public void ExtractCachedInputTokens_ZeroUsageDetailsDoesNotShadowPositiveFallbacks()
    {
        // ChatResponse: Usage.CachedInputTokenCount == 0 with positive cache_read_input_tokens in patch
        const string patchWithCacheRead = """
            {"prompt_tokens":1000,"completion_tokens":50,"total_tokens":1050,"prompt_tokens_details":{"audio_tokens":0},"cache_read_input_tokens":500}
            """;
        var tokenUsageWithFallback = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(patchWithCacheRead))!;
        var responseWithFallback = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { CachedInputTokenCount = 0 },
            RawRepresentation = tokenUsageWithFallback
        };
        Assert.Equal(500, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(responseWithFallback));

        // ChatResponse: Usage.CachedInputTokenCount == 0 with no positive fallback still returns 0
        var responseZeroOnly = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
        {
            Usage = new UsageDetails { CachedInputTokenCount = 0 }
        };
        Assert.Equal(0, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(responseZeroOnly));

        // ChatResponseUpdate: UsageContent with CachedInputTokenCount == 0 does not shadow StreamingChatCompletionUpdate patch
        const string streamUsageJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"m","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":50,"total_tokens":1050,"prompt_tokens_details":{"audio_tokens":0},"cache_read_input_tokens":300}}
            """;
        var streamUpdate = ModelReaderWriter.Read<global::OpenAI.Chat.StreamingChatCompletionUpdate>(BinaryData.FromString(streamUsageJson))!;
        var updateWithZeroContent = new ChatResponseUpdate
        {
            Contents = [new UsageContent(new UsageDetails { CachedInputTokenCount = 0 })],
            RawRepresentation = streamUpdate
        };
        Assert.Equal(300, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(updateWithZeroContent));

        // AdditionalProperties["usage"]: prompt_tokens_details.cached_tokens == 0 does not shadow cache_read_input_tokens
        using var rawUsageDoc = JsonDocument.Parse("""
            {"prompt_tokens":1000,"completion_tokens":50,"prompt_tokens_details":{"cached_tokens":0},"cache_read_input_tokens":250}
            """);
        var rawProps = new AdditionalPropertiesDictionary { ["usage"] = rawUsageDoc.RootElement.Clone() };
        Assert.Equal(250, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, rawProps));

        // UsageDetails: CachedInputTokenCount == 0 does not shadow AdditionalCounts["cache_read_input_tokens"]
        var detailsWithAdditional = new UsageDetails
        {
            CachedInputTokenCount = 0,
            AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_read_input_tokens"] = 128 }
        };
        Assert.Equal(128, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(detailsWithAdditional));
    }
}
