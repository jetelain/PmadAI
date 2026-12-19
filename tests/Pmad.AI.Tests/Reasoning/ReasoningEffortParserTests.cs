using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ReasoningEffortParserTests
{
    [Theory]
    [InlineData("none", ReasoningEffort.None)]
    [InlineData("OFF", ReasoningEffort.None)]
    [InlineData("false", ReasoningEffort.None)]
    [InlineData("minimal", ReasoningEffort.Low)]
    [InlineData("low", ReasoningEffort.Low)]
    [InlineData("MEDIUM", ReasoningEffort.Medium)]
    [InlineData("high", ReasoningEffort.High)]
    [InlineData("xhigh", ReasoningEffort.ExtraHigh)]
    [InlineData("extrahigh", ReasoningEffort.ExtraHigh)]
    [InlineData("extra_high", ReasoningEffort.ExtraHigh)]
    [InlineData("extra-high", ReasoningEffort.ExtraHigh)]
    [InlineData("maximum", ReasoningEffort.ExtraHigh)]
    [InlineData("max", ReasoningEffort.ExtraHigh)]
    public void TryParse_MapsAliasesCaseInsensitively(string raw, ReasoningEffort expected)
    {
        Assert.True(ReasoningEffortParser.TryParse(raw, out var effort));
        Assert.Equal(expected, effort);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ultra")]
    public void TryParse_ReturnsFalseForInvalidOrBlank(string? raw)
    {
        Assert.False(ReasoningEffortParser.TryParse(raw, out _));
    }

    [Fact]
    public void ParseOrDefault_FallsBackToDefault()
    {
        Assert.Equal(ReasoningEffort.Medium, ReasoningEffortParser.ParseOrDefault(null));
        Assert.Equal(ReasoningEffort.Low, ReasoningEffortParser.ParseOrDefault("unknown", ReasoningEffort.Low));
        Assert.Equal(ReasoningEffort.High, ReasoningEffortParser.ParseOrDefault("high", ReasoningEffort.Low));
    }

    [Theory]
    [InlineData(ReasoningEffort.None, "none")]
    [InlineData(ReasoningEffort.Low, "low")]
    [InlineData(ReasoningEffort.Medium, "medium")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "xhigh")]
    public void ToCanonicalString_ReturnsExpectedTokens(ReasoningEffort effort, string expected)
    {
        Assert.Equal(expected, ReasoningEffortParser.ToCanonicalString(effort));
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData(" OFF ", true)]
    [InlineData("False", true)]
    [InlineData("medium", false)]
    [InlineData(null, false)]
    public void IsDisabled_IdentifiesDisableTokens(string? value, bool expected)
    {
        Assert.Equal(expected, ReasoningEffortParser.IsDisabled(value));
    }

    [Fact]
    public void ResolveEffectiveLabel_InspectsReasoningThenAdditionalProperties()
    {
        Assert.Equal("unknown", ReasoningEffortParser.ResolveEffectiveLabel(null));
        Assert.Equal("high", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High }
        }));
        Assert.Equal("default", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = true }
        }));
        Assert.Equal("none", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = false }
        }));
        Assert.Equal("xhigh", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = "xhigh" }
        }));
        Assert.Equal("low", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["reasoning_effort"] = "low" }
        }));
    }

    [Fact]
    public void ResolveEffectiveLabel_HandlesNullAndJsonElementValuesAndTrimsWhitespace()
    {
        Assert.Equal("low", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = null,
                ["reasoning_effort"] = "  low  "
            }
        }));
        Assert.Equal("unknown", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = null }
        }));

        using var trueDoc = JsonDocument.Parse("true");
        using var falseDoc = JsonDocument.Parse("false");
        using var strDoc = JsonDocument.Parse("\" high \"");
        using var nullDoc = JsonDocument.Parse("null");
        using var blankDoc = JsonDocument.Parse("\"   \"");
        using var mediumDoc = JsonDocument.Parse("\" medium \"");

        Assert.Equal("default", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = trueDoc.RootElement.Clone() }
        }));
        Assert.Equal("none", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = falseDoc.RootElement.Clone() }
        }));
        Assert.Equal("high", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = strDoc.RootElement.Clone() }
        }));
        Assert.Equal("default", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = blankDoc.RootElement.Clone() }
        }));
        Assert.Equal("medium", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = nullDoc.RootElement.Clone(),
                ["reasoning_effort"] = mediumDoc.RootElement.Clone()
            }
        }));
        Assert.Equal("unknown", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = nullDoc.RootElement.Clone(),
                ["reasoning_effort"] = nullDoc.RootElement.Clone()
            }
        }));
        Assert.Equal("unknown", ReasoningEffortParser.ResolveEffectiveLabel(new ChatOptions
        {
            Reasoning = new ReasoningOptions { Effort = (ReasoningEffort)99 }
        }));
    }
}
