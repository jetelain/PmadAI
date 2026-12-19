using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ReasoningModelClassifierTests
{
    [Theory]
    [InlineData("o1", true)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("gpt-5", true)]
    [InlineData("gpt-5.1-codex", true)]
    [InlineData("my-chat-gateway/gpt-5", true)]
    [InlineData("gpt-5-chatbot", true)]
    [InlineData("deepseek-r1", true)]
    [InlineData("deepseek-reasoner", true)]
    [InlineData("qwq:32b", true)]
    [InlineData("qwen3-thinking", true)]
    [InlineData("my-reasoning-model", true)]
    [InlineData("gpt-5-chat-latest", false)]
    [InlineData("gpt-5.1-chat-latest", false)]
    [InlineData("openai/gpt-5.2-chat", false)]
    [InlineData("o1-mini", false)]
    [InlineData("o1-preview", false)]
    [InlineData("gpt-4o-mini", false)]
    [InlineData("llama3.1", false)]
    public void IsReasoningModelName_MatchesFamiliesAndExclusions(string modelId, bool expected)
    {
        Assert.Equal(expected, ReasoningModelClassifier.IsReasoningModelName(modelId));
    }

    [Theory]
    [InlineData("o1", true)]
    [InlineData("o1-mini", true)]
    [InlineData("o1-preview", true)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("gpt-5", true)]
    [InlineData("gpt-5.1-codex", true)]
    [InlineData("my-chat-gateway/gpt-5", true)]
    [InlineData("gpt-5-chatbot", true)]
    [InlineData("gpt-5-chat-latest", false)]
    [InlineData("gpt-5.1-chat-latest", false)]
    [InlineData("openai/gpt-5.2-chat", false)]
    [InlineData("gpt-4o", false)]
    [InlineData("deepseek-r1", false)]
    public void IsTemperatureRestrictedModelName_MatchesExpectedFamilies(string modelId, bool expected)
    {
        Assert.Equal(expected, ReasoningModelClassifier.IsTemperatureRestrictedModelName(modelId));
    }

    [Theory]
    [InlineData("claude-3-7-sonnet", ReasoningEffort.Medium, null, true)]
    [InlineData("anthropic/claude-sonnet-4", ReasoningEffort.High, true, true)]
    [InlineData("anthropic/claude-sonnet-4", ReasoningEffort.None, null, false)]
    [InlineData("anthropic/claude-sonnet-4", null, null, false)]
    [InlineData("anthropic/claude-sonnet-4", ReasoningEffort.Medium, false, false)]
    [InlineData("o1-mini", ReasoningEffort.None, null, true)]
    [InlineData("gpt-5-chat-latest", ReasoningEffort.High, null, false)]
    public void ShouldSuppressTemperature_RespectsActiveReasoningAndOverrides(
        string modelId,
        ReasoningEffort? effort,
        bool? supportsReasoningOverride,
        bool expected)
    {
        Assert.Equal(expected, ReasoningModelClassifier.ShouldSuppressTemperature(modelId, effort, supportsReasoningOverride));
    }

    [Theory]
    [InlineData("gemini-2.5-flash", true)]
    [InlineData("gemini-2.5-pro", true)]
    [InlineData("models/gemini-3-pro-preview", true)]
    [InlineData("gemini-2.0-flash-thinking-exp", true)]
    [InlineData("gemini-2.5-flash-image", false)]
    [InlineData("google/gemini-2.5-flash-image", false)]
    [InlineData("google/gemini-2.5-pro", true)]
    [InlineData("my-image-gateway/gemini-2.5-flash", true)]
    [InlineData("publishers/google/models/gemini-3-pro-preview", true)]
    [InlineData("gemini-2.50", false)]
    [InlineData("gemini-30", false)]
    [InlineData("gemini-2.0-flash", false)]
    [InlineData("gpt-4o", false)]
    public void IsGeminiThinkingModelName_MatchesThinkingModelsExcludingImageModels(string modelId, bool expected)
    {
        Assert.Equal(expected, ReasoningModelClassifier.IsGeminiThinkingModelName(modelId));
    }
}
