using Microsoft.Extensions.AI;
using Pmad.AI.Compaction;
using Pmad.AI.Tokens;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Compaction;

public sealed class ConversationSerializerTests
{
    [Fact]
    public void SerializeConversation_FormatsRolesOmitsReasoningAndReplacesImages()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "System policy"),
            new(ChatRole.User, $"{ConversationSerializer.DefaultCheckpointHeader}\nPrior summary"),
            new(ChatRole.User, "Continue work"),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("secret chain of thought"),
                new TextContent("Checking file"),
                new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["path"] = "story.md" }),
                new DataContent(new byte[] { 1, 2, 3 }, VisionDefaults.MediaTypeJpeg)
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        [VisionDefaults.PropSourcePath] = "panels/001.jpg",
                        [VisionDefaults.PropWidthPx] = 1024,
                        [VisionDefaults.PropHeightPx] = 768
                    }
                }
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "ok")])
        };

        var transcript = ConversationSerializer.SerializeConversation(messages);

        Assert.Contains("[System]: System policy", transcript);
        Assert.Contains("[Summary Checkpoint]:", transcript);
        Assert.Contains("[User]: Continue work", transcript);
        Assert.Contains("[Assistant]: Checking file", transcript);
        Assert.Contains("[Assistant tool calls]: read_file(path=\"story.md\")", transcript);
        Assert.Contains("[Tool result]: ok", transcript);
        Assert.Contains("[Visual Attachment: panels/001.jpg (1024x768, image/jpeg)]", transcript);
        Assert.DoesNotContain("secret chain of thought", transcript);
    }

    [Fact]
    public void SerializeConversation_RecognizesAssistantCheckpointMessagesWithCustomHeader()
    {
        var customHeader = "[CUSTOM CHECKPOINT]";
        var messages = new[]
        {
            new ChatMessage(ChatRole.Assistant, $"{customHeader}\nRolled summary")
        };

        var transcript = ConversationSerializer.SerializeConversation(messages, checkpointHeader: customHeader);
        Assert.Contains("[Summary Checkpoint]:", transcript);
    }

    [Fact]
    public void SerializeConversation_ClampsLargeToolResultsAndElidesMiddleToFitBudget()
    {
        var messages = new List<ChatMessage>();
        messages.Add(new ChatMessage(ChatRole.User, "Initial goal prompt"));
        for (int i = 0; i < 40; i++)
        {
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", new string('x', 3000))]));
        }
        messages.Add(new ChatMessage(ChatRole.Assistant, "Latest response"));

        const int maxTokens = 400;
        var transcript = ConversationSerializer.SerializeConversation(messages, maxToolResultChars: 2000, maxTokens: maxTokens);
        var estimated = ModelCalibratedTokenEstimator.EstimateTextTokens(transcript);

        Assert.Contains("Initial goal prompt", transcript);
        Assert.Contains("older middle conversation turns elided", transcript);
        Assert.Contains("Latest response", transcript);
        Assert.True(estimated <= maxTokens);
    }

    [Fact]
    public void TruncateForSummary_AppendsMarkerWhenExceeded()
    {
        Assert.Equal("abc", ConversationSerializer.TruncateForSummary("abc", 10));
        var truncated = ConversationSerializer.TruncateForSummary("0123456789", 4);
        Assert.StartsWith("0123", truncated);
        Assert.Contains("[... 6 more characters truncated]", truncated);
        Assert.Throws<ArgumentOutOfRangeException>(() => ConversationSerializer.TruncateForSummary("abc", -1));
    }

    [Fact]
    public void SerializeConversation_SkipsNullMessages_FormatsStructuredToolResults_AndToolImages()
    {
        var toolImg = new DataContent(new byte[] { 1, 2, 3, 4 }, VisionDefaults.MediaTypePng)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [VisionDefaults.PropSourcePath] = "panels/002.png",
                [VisionDefaults.PropWidthPx] = 512,
                [VisionDefaults.PropHeightPx] = 512
            }
        };

        var messages = new List<ChatMessage>
        {
            null!,
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["content"] = new string('w', 4000) })
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("c1", new Dictionary<string, object?> { ["status"] = "ok", ["count"] = 3 }),
                toolImg
            ])
        };

        var transcript = ConversationSerializer.SerializeConversation(messages, maxToolResultChars: 200);
        Assert.Contains("\"status\": \"ok\"", transcript);
        Assert.Contains("\"count\": 3", transcript);
        Assert.Contains("[Visual Attachment: panels/002.png (512x512, image/png)]", transcript);
        Assert.Contains("more characters truncated]", transcript);
    }
}
