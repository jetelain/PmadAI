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

    [Fact]
    public void MapThinkingEffort_MediumPrefersMediumOverDefaultLevel_WhileNullUsesDefaultLevel()
    {
        var capWithMedium = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "high",
            AllowsBooleanFalse: true);

        Assert.Equal("medium", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Medium, capWithMedium));
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort(null, capWithMedium));
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("   ", capWithMedium));

        var capWithoutMedium = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "high",
            AllowsBooleanFalse: true);

        Assert.Equal("high", OllamaThinkingEffortMapper.MapThinkingEffort(ReasoningEffort.Medium, capWithoutMedium));
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("medium", capWithoutMedium));
        Assert.Equal("high", OllamaThinkingEffortMapper.BuildThinkValue("medium", capWithoutMedium));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("OFF")]
    [InlineData("false")]
    public void ResolveReasoningEffort_ReturnsEmptyForDisableTokens(string token)
    {
        var stringCap = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "medium");
        var boolOnlyCap = ModelThinkingCapability.BooleanOnly(allowsBooleanFalse: true);

        Assert.Equal(string.Empty, OllamaThinkingEffortMapper.ResolveReasoningEffort(token, stringCap));
        Assert.Equal(string.Empty, OllamaThinkingEffortMapper.ResolveReasoningEffort(token, boolOnlyCap));
    }

    [Fact]
    public void ResolveReasoningEffort_UnrecognizedStringFallsBackToDefaultOrMediumOrMedian()
    {
        var withDefault = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: "high");
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("ultra", withDefault));

        var withMediumNoDefault = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "medium", "high"],
            SupportsBooleanOnly: false,
            DefaultLevel: null);
        Assert.Equal("medium", OllamaThinkingEffortMapper.ResolveReasoningEffort("ultra", withMediumNoDefault));

        var withoutMediumOrDefault = new ModelThinkingCapability(
            SupportsThinking: true,
            StringLevels: ["low", "high", "xhigh"],
            SupportsBooleanOnly: false,
            DefaultLevel: null);
        Assert.Equal("high", OllamaThinkingEffortMapper.ResolveReasoningEffort("ultra", withoutMediumOrDefault));
    }

    [Fact]
    public void ModelThinkingCapability_UsesValueEqualityForStringLevels()
    {
        var a = new ModelThinkingCapability(true, ["low", "medium", "high"], false, "medium", true);
        var b = new ModelThinkingCapability(true, new List<string> { "low", "medium", "high" }, false, "medium", true);
        var c = new ModelThinkingCapability(true, ["low", "high"], false, "medium", true);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.False(a == c);
    }
}
