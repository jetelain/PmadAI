using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Tokens;

public sealed class ModelCalibratedTokenEstimatorTests
{
    [Theory]
    [InlineData("qwen3.8:27b", true, false)]
    [InlineData("Qwen2.5-Coder-7B", true, false)]
    [InlineData("gemma-4-12b-it", false, true)]
    [InlineData("llama-3.3-70b", false, false)]
    [InlineData(null, false, false)]
    [InlineData("", false, false)]
    public void Resolve_SelectsExpectedPreset(string? modelId, bool isQwen, bool isGemma)
    {
        var resolved = ModelCalibratedTokenEstimator.Resolve(modelId);
        if (isQwen)
        {
            Assert.Same(HeuristicTokenEstimator.Qwen, resolved);
        }
        else if (isGemma)
        {
            Assert.Same(HeuristicTokenEstimator.Gemma, resolved);
        }
        else
        {
            Assert.Same(HeuristicTokenEstimator.Default, resolved);
        }
    }

    [Fact]
    public void EstimateTextTokens_HandlesEmptyAndNonEmpty()
    {
        Assert.Equal(0, ModelCalibratedTokenEstimator.EstimateTextTokens(null));
        Assert.Equal(0, ModelCalibratedTokenEstimator.EstimateTextTokens(string.Empty));
        Assert.True(ModelCalibratedTokenEstimator.EstimateTextTokens("Hello world from Pmad.AI") > 0);
    }

    [Fact]
    public void EstimateFunctionCallTokens_CoversStringsJsonElementsJsonNodesCollectionsAndPrimitives()
    {
        var doc = JsonDocument.Parse("{\"nested\": 42}");
        var fcc = new FunctionCallContent(
            "call_1",
            "write_file",
            new Dictionary<string, object?>
            {
                ["path"] = "src/Foo.cs",
                ["overwrite"] = true,
                ["count"] = 123,
                ["json"] = doc.RootElement,
                ["node"] = new JsonObject { ["k"] = "v" },
                ["tags"] = new[] { "a", "b", "c" },
                ["meta"] = new Dictionary<string, object?> { ["author"] = "dev" },
                ["empty"] = null
            });

        var tokens = ModelCalibratedTokenEstimator.EstimateFunctionCallTokens(fcc, "qwen3");
        Assert.True(tokens > 10);
    }

    [Fact]
    public void EstimateMessageTokens_IncludesTextReasoningToolAndImage()
    {
        var image = new DataContent(new byte[] { 1, 2, 3, 4 }, VisionDefaults.MediaTypePng)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };

        var msg = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("Looking at the image"),
            new TextReasoningContent("Thinking carefully about layout and framing"),
            new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "a.md" }),
            new FunctionResultContent("c1", "contents of a.md"),
            image
        ]);

        var tokens = ModelCalibratedTokenEstimator.EstimateMessageTokens(msg);
        var imageTokens = ModelCalibratedTokenEstimator.EstimateImageTokens(image);
        Assert.True(imageTokens > 0);
        Assert.True(tokens > imageTokens + ModelCalibratedTokenEstimator.PerMessageFramingTokens);
    }

    [Fact]
    public void EstimateMessagesTokens_HandlesNullEmptyAndMultiple()
    {
        Assert.Equal(0, ModelCalibratedTokenEstimator.EstimateMessagesTokens(null));
        Assert.Equal(0, ModelCalibratedTokenEstimator.EstimateMessagesTokens([]));

        var messages = new[]
        {
            new ChatMessage(ChatRole.User, "Hello"),
            new ChatMessage(ChatRole.Assistant, "Hi there")
        };

        var total = ModelCalibratedTokenEstimator.EstimateMessagesTokens(messages);
        Assert.Equal(
            ModelCalibratedTokenEstimator.EstimateMessageTokens(messages[0]) +
            ModelCalibratedTokenEstimator.EstimateMessageTokens(messages[1]),
            total);
    }

    [Fact]
    public void EstimateTextTokens_NullEstimatorThrows_AndWhitespaceReturnsOne()
    {
        Assert.Throws<ArgumentNullException>(() => ModelCalibratedTokenEstimator.EstimateTextTokens("hi", (Pmad.AI.Tokens.HeuristicTokenEstimator)null!));
        Assert.Equal(1, ModelCalibratedTokenEstimator.EstimateTextTokens("   "));
    }

    [Fact]
    public void EstimateTextTokens_SymbolHeavyCodeDifferentiatesPresets()
    {
        const string code = "if (a[0] == b?.c && d != e) { return (x + y) * (z - w); } // café résumé";
        int def = ModelCalibratedTokenEstimator.EstimateTextTokens(code, HeuristicTokenEstimator.Default);
        int qwen = ModelCalibratedTokenEstimator.EstimateTextTokens(code, HeuristicTokenEstimator.Qwen);
        int gemma = ModelCalibratedTokenEstimator.EstimateTextTokens(code, HeuristicTokenEstimator.Gemma);

        Assert.True(def > 0 && qwen > 0 && gemma > 0);
        Assert.NotEqual(qwen, gemma);
    }

    [Fact]
    public void FormatContentPayload_BoundsByteArraysAndLargeCollections()
    {
        var bytesFormatted = ModelCalibratedTokenEstimator.FormatContentPayload(new byte[500]);
        Assert.Equal("[bytes:500]", bytesFormatted);

        var memFormatted = ModelCalibratedTokenEstimator.FormatContentPayload(new ReadOnlyMemory<byte>(new byte[12]));
        Assert.Equal("[bytes:12]", memFormatted);

        var largeList = Enumerable.Range(0, 100).ToList();
        var listFormatted = ModelCalibratedTokenEstimator.FormatContentPayload(largeList);
        Assert.EndsWith("...]", listFormatted);
        Assert.True(listFormatted.Length < 250);
    }

    [Fact]
    public void EstimateFunctionCallTokens_AndEstimateMessageTokens_DoNotTruncateLargeCollectionsAt32Items()
    {
        var smallList = Enumerable.Range(0, 32).Select(i => $"item_{i:D3}").ToList();
        var largeList = Enumerable.Range(0, 200).Select(i => $"item_{i:D3}").ToList();
        var smallDict = Enumerable.Range(0, 32).ToDictionary(i => $"key_{i:D3}", i => (object?)$"value_{i:D3}");
        var largeDict = Enumerable.Range(0, 100).ToDictionary(i => $"key_{i:D3}", i => (object?)$"value_{i:D3}");

        var smallCall = new FunctionCallContent("c1", "batch", new Dictionary<string, object?> { ["list"] = smallList, ["dict"] = smallDict });
        var largeCall = new FunctionCallContent("c1", "batch", new Dictionary<string, object?> { ["list"] = largeList, ["dict"] = largeDict });

        var smallCallTokens = ModelCalibratedTokenEstimator.EstimateFunctionCallTokens(smallCall, "qwen3");
        var largeCallTokens = ModelCalibratedTokenEstimator.EstimateFunctionCallTokens(largeCall, "qwen3");
        Assert.True(largeCallTokens > smallCallTokens * 2, $"Expected large call ({largeCallTokens}) > 2x small call ({smallCallTokens})");

        var smallResultMsg = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", smallList)]);
        var largeResultMsg = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", largeList)]);
        var smallResultTokens = ModelCalibratedTokenEstimator.EstimateMessageTokens(smallResultMsg, "qwen3");
        var largeResultTokens = ModelCalibratedTokenEstimator.EstimateMessageTokens(largeResultMsg, "qwen3");
        Assert.True(largeResultTokens > smallResultTokens * 3, $"Expected large result ({largeResultTokens}) > 3x small result ({smallResultTokens})");
    }
}
