using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class OllamaThinkingEffortMapperTests
{
    [Fact]
    public void MapThinkingEffort_MapsQwenLevelsIncludingXhigh()
    {
        var qwenCap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium",
            AllowsBooleanFalse: true);

        Assert.Equal(false, OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.None, qwenCap));
        Assert.Equal("low", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Low, qwenCap));
        Assert.Equal("medium", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Medium, qwenCap));
        Assert.Equal("medium", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.High, qwenCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.ExtraHigh, qwenCap));
        Assert.Equal("medium", OllamaThinkingEffortMapper.ResolveReasoningEffort("high", qwenCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("xhigh", qwenCap));
    }

    [Fact]
    public void MapThinkingEffort_OmitsFalseWhenAllowsBooleanFalseIsFalse()
    {
        var gptOssCap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: null,
            AllowsBooleanFalse: false);

        Assert.Null(OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.None, gptOssCap));
        Assert.Null(OllamaThinkingEffortMapper.BuildThinkValue("none", gptOssCap));
        Assert.Equal("high", OllamaThinkingEffortMapper.BuildThinkValue("xhigh", gptOssCap));
    }

    [Fact]
    public void MapThinkingEffort_HandlesUnsupportedAndBooleanOnlyModels()
    {
        Assert.Null(OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Medium, ModelThinkingCapability.None));
        Assert.Null(OllamaThinkingEffortMapper.BuildThinkValue("medium", ModelThinkingCapability.None));

        var boolOnly = ModelThinkingCapability.BooleanOnly(allowsBooleanFalse: true);
        Assert.Equal(true, OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Medium, boolOnly));
        Assert.Equal(false, OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.None, boolOnly));
        Assert.Equal(true, OllamaThinkingEffortMapper.BuildThinkValue("high", boolOnly));
        Assert.Equal(false, OllamaThinkingEffortMapper.BuildThinkValue("off", boolOnly));
    }

    [Fact]
    public void ResolveReasoningEffort_FallsBackToClosestSupportedRank()
    {
        var cap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: null);

        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("high", cap));
        Assert.Equal("low", OllamaThinkingEffortMapper.ResolveReasoningEffort("minimal", cap));
        Assert.Equal("low", OllamaThinkingEffortMapper.ResolveReasoningEffort(null, cap));
    }

    [Fact]
    public void FourLevelCapability_DistinguishesHighFromExtraHighAndResolvesAliases()
    {
        var fourLevelCap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["minimal", "low", "medium", "high", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium",
            AllowsBooleanFalse: true);

        Assert.Equal("high", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.High, fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.ExtraHigh, fourLevelCap));
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("high", fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("xhigh", fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("max", fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("extra-high", fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("extra_high", fourLevelCap));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("extrahigh", fourLevelCap));

        var threeLevelCap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium",
            AllowsBooleanFalse: true);
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("max", threeLevelCap));
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("extra-high", threeLevelCap));
    }

    [Fact]
    public void BuildThinkValue_ReturnsBooleanTrueForNullOrWhitespaceStringLevelsOnBooleanOnly()
    {
        var nullLevels = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: null!,
            SupportsBooleanOnly: true,
            DefaultLevel: null,
            AllowsBooleanFalse: true);
        var whitespaceLevels = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["   ", ""],
            SupportsBooleanOnly: true,
            DefaultLevel: null,
            AllowsBooleanFalse: true);

        Assert.Equal(true, OllamaThinkingEffortMapper.BuildThinkValue("medium", nullLevels));
        Assert.Equal(true, OllamaThinkingEffortMapper.BuildThinkValue("medium", whitespaceLevels));
    }

    [Fact]
    public void ResolveReasoningEffort_MapsMaxToMaximumWhenBothXhighAndMaximumSupported()
    {
        var withMaximum = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high", "xhigh", "maximum"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium");
        Assert.Equal("maximum", OllamaThinkingEffortMapper.ResolveReasoningEffort("max", withMaximum));
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("xhigh", withMaximum));

        var withXhighOnly = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium");
        Assert.Equal("xhigh", OllamaThinkingEffortMapper.ResolveReasoningEffort("max", withXhighOnly));
    }
}
