using System.Text.Json;
using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class OllamaShowParserTests
{
    [Fact]
    public void ParseThinkingCapability_ParsesStringLevelsDefaultAndAllowsBooleanFalse()
    {
        using var doc = JsonDocument.Parse("""
            {
              "thinking": {
                "values": ["low", "medium", "xhigh", false],
                "default": "medium"
              }
            }
            """);

        var cap = OllamaShowParser.ParseThinkingCapability(doc.RootElement);
        Assert.True(cap.SupportsThinking);
        Assert.False(cap.SupportsBooleanOnly);
        Assert.True(cap.AllowsBooleanFalse);
        Assert.Equal("medium", cap.DefaultLevel);
        Assert.Equal(["low", "medium", "xhigh"], cap.StringLevels);
    }

    [Fact]
    public void ParseThinkingCapability_DetectsGptOssWithoutBooleanFalse()
    {
        using var doc = JsonDocument.Parse("""
            {
              "model_info": {
                "thinking": {
                  "values": ["low", "medium", "high"]
                }
              }
            }
            """);

        var cap = OllamaShowParser.ParseThinkingCapability(doc.RootElement);
        Assert.True(cap.SupportsThinking);
        Assert.False(cap.AllowsBooleanFalse);
        Assert.Equal(["low", "medium", "high"], cap.StringLevels);
    }

    [Fact]
    public void ParseThinkingCapability_HandlesBooleanOnlyAndLegacyCapabilities()
    {
        using var boolDoc = JsonDocument.Parse("""
            {
              "details": {
                "thinking": {
                  "values": [true, false]
                }
              }
            }
            """);
        var boolCap = OllamaShowParser.ParseThinkingCapability(boolDoc.RootElement);
        Assert.True(boolCap.SupportsThinking);
        Assert.True(boolCap.SupportsBooleanOnly);
        Assert.True(boolCap.AllowsBooleanFalse);
        Assert.Empty(boolCap.StringLevels);

        using var legacyDoc = JsonDocument.Parse("""
            {
              "capabilities": ["completion", "thinking", "vision"]
            }
            """);
        var legacyCap = OllamaShowParser.ParseThinkingCapability(legacyDoc.RootElement);
        Assert.True(legacyCap.SupportsThinking);
        Assert.True(legacyCap.SupportsBooleanOnly);
        Assert.True(OllamaShowParser.SupportsVision(legacyDoc.RootElement));
    }

    [Fact]
    public void ParseContextWindowDetails_SeparatesModelfileNumCtxFromArchitecturalLimit()
    {
        using var doc = JsonDocument.Parse("""
            {
              "parameters": "temperature 0.7\nnum_ctx 16384\nstop <|im_end|>",
              "model_info": {
                "qwen3.context_length": 131072
              },
              "projector_info": {
                "clip.vision.image_size": 384
              }
            }
            """);

        var details = OllamaShowParser.ParseContextWindowDetails(doc.RootElement);
        Assert.Equal(16384, details.ExplicitNumCtx);
        Assert.Equal(131072, details.ArchitecturalContextLength);
        Assert.Equal(16384, details.EffectiveContextWindow);
        Assert.True(OllamaShowParser.SupportsVision(doc.RootElement));
    }

    [Fact]
    public void ParseContextWindowDetails_IgnoresNonNumericContextLengthAndPrefersGeneralArchitecture()
    {
        using var invalidDoc = JsonDocument.Parse("""
            {
              "model_info": {
                "clip.context_length": null,
                "bad.context_length": "8192",
                "qwen3.context_length": 65536
              }
            }
            """);
        var invalidDetails = OllamaShowParser.ParseContextWindowDetails(invalidDoc.RootElement);
        Assert.Equal(65536, invalidDetails.ArchitecturalContextLength);

        using var archDoc = JsonDocument.Parse("""
            {
              "model_info": {
                "general.architecture": "llama",
                "clip.context_length": 4096,
                "llama.context_length": 131072
              }
            }
            """);
        var archDetails = OllamaShowParser.ParseContextWindowDetails(archDoc.RootElement);
        Assert.Equal(131072, archDetails.ArchitecturalContextLength);
    }

    [Fact]
    public void ParseContextWindowDetails_RejectsPartialNumCtxTokensAndUsesLastValidMatch()
    {
        using var doc = JsonDocument.Parse("""
            {
              "parameters": "num_ctx 4096\nnum_ctx 16384abc\nnum_ctx 32768.5\nnum_ctx 8192\nstop <|im_end|>"
            }
            """);
        var details = OllamaShowParser.ParseContextWindowDetails(doc.RootElement);
        Assert.Equal(8192, details.ExplicitNumCtx);

        using var invalidOnlyDoc = JsonDocument.Parse("""
            {
              "parameters": "num_ctx 16384abc"
            }
            """);
        Assert.Null(OllamaShowParser.ParseContextWindowDetails(invalidOnlyDoc.RootElement).ExplicitNumCtx);
    }

    [Fact]
    public void ParseThinkingCapability_EmptyRootThinkingDoesNotShadowNestedValues()
    {
        using var doc = JsonDocument.Parse("""
            {
              "thinking": {},
              "model_info": {
                "thinking": {
                  "values": ["low", "high"]
                }
              }
            }
            """);

        var cap = OllamaShowParser.ParseThinkingCapability(doc.RootElement);
        Assert.True(cap.SupportsThinking);
        Assert.Equal(["low", "high"], cap.StringLevels);
    }

    [Fact]
    public void ParseContextWindowDetails_HandlesCrLfAndRejectsMultilineNumCtx()
    {
        using var crlfDoc = JsonDocument.Parse("{\"parameters\": \"temperature 0.7\\r\\nnum_ctx 24576\\r\\nstop <|im_end|>\"}");
        Assert.Equal(24576, OllamaShowParser.ParseContextWindowDetails(crlfDoc.RootElement).ExplicitNumCtx);

        using var multilineDoc = JsonDocument.Parse("{\"parameters\": \"num_ctx\\n8192\"}");
        Assert.Null(OllamaShowParser.ParseContextWindowDetails(multilineDoc.RootElement).ExplicitNumCtx);
    }

    [Fact]
    public void ParseThinkingCapability_ReturnsReadOnlyStringLevels()
    {
        using var doc = JsonDocument.Parse("""
            {
              "thinking": {
                "values": ["low", "medium", "high"]
              }
            }
            """);

        var cap = OllamaShowParser.ParseThinkingCapability(doc.RootElement);
        var list = Assert.IsAssignableFrom<IList<string>>(cap.StringLevels);
        Assert.True(list.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => list.Add("xhigh"));
    }
}
