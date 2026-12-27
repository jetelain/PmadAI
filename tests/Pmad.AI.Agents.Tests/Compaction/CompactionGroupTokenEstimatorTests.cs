using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Pmad.AI.Agents.Compaction;
using Pmad.AI.Compaction;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Agents.Tests.Compaction;

public sealed class CompactionGroupTokenEstimatorTests
{
    [Fact]
    public void EstimateGroupTokens_NullReturnsZero()
    {
        Assert.Equal(0, CompactionGroupTokenEstimator.EstimateGroupTokens(null, HeuristicTokenEstimator.Default));
    }

    [Fact]
    public void EstimateGroupTokens_RealImageGroupDoesNotFallbackToRawBytesDivFour()
    {
        // Make image byte count divisible by 4 to exercise the ByteCount parity check
        var imageBytes = new byte[40_000];
        var img = new DataContent(imageBytes, VisionDefaults.MediaTypePng)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };

        var index = PiStyleCompactionStrategy.CreateIndex([new ChatMessage(ChatRole.User, [img])]);
        var group = index.Groups[0];
        var tokens = CompactionGroupTokenEstimator.EstimateGroupTokens(group, HeuristicTokenEstimator.Default);

        // Must be tile-based (~255) rather than 40,000 / 4 = 10,000
        Assert.True(tokens < 1000);
    }

    [Fact]
    public void EstimateGroupTokens_SyntheticGroupPreservesExplicitTokenCount()
    {
        var group = CreateSyntheticGroup(
            CompactionGroupKind.User,
            [new ChatMessage(ChatRole.User, "hi")],
            tokenCount: 500);

        var tokens = CompactionGroupTokenEstimator.EstimateGroupTokens(group, HeuristicTokenEstimator.Default);
        Assert.Equal(500, tokens);
    }

    [Fact]
    public void EstimateGroupTokens_MutatedInPlaceMarkersUseFreshEstimate()
    {
        var clampedMsg = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", $"abc\n{ModelCalibratedTokenEstimator.ClampedOutputMarker}3 characters]")]);
        var clampedGroup = CreateSyntheticGroup(CompactionGroupKind.ToolCall, [clampedMsg], tokenCount: 50_000);
        Assert.True(CompactionGroupTokenEstimator.EstimateGroupTokens(clampedGroup, HeuristicTokenEstimator.Default) < 100);

        var truncatedText = ConversationSerializer.TruncateForSummary(new string('x', 5000), 100);
        var truncatedGroup = CreateSyntheticGroup(CompactionGroupKind.AssistantText, [new ChatMessage(ChatRole.Assistant, truncatedText)], tokenCount: 50_000);
        Assert.True(CompactionGroupTokenEstimator.EstimateGroupTokens(truncatedGroup, HeuristicTokenEstimator.Default) < 200);

        var evictedMarker = VisionDefaults.FormatEvictedImageMarker("panels/001.png");
        var evictedGroup = CreateSyntheticGroup(CompactionGroupKind.User, [new ChatMessage(ChatRole.User, evictedMarker)], tokenCount: 50_000);
        Assert.True(CompactionGroupTokenEstimator.EstimateGroupTokens(evictedGroup, HeuristicTokenEstimator.Default) < 100);
    }

    private static CompactionMessageGroup CreateSyntheticGroup(CompactionGroupKind kind, IReadOnlyList<ChatMessage> messages, int tokenCount)
    {
        var ctor = typeof(CompactionMessageGroup).GetConstructors(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)[0];
        return (CompactionMessageGroup)ctor.Invoke([kind, messages, tokenCount * 4, tokenCount, 0]);
    }
}
