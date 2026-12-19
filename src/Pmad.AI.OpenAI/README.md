# Pmad.AI.OpenAI

`Pmad.AI.OpenAI` is a lightweight companion package to `Pmad.AI` for applications using the official `OpenAI` .NET SDK (`OpenAI` 2.12+ / `Microsoft.Extensions.AI.OpenAI`).

## Features

- **`UseOpenAiReasoningNormalization()`**: Wires `ReasoningNormalizationChatClient` with `OpenAI.Chat` `JsonPatch` extraction for `delta.reasoning`, `message.reasoning`, and `reasoning_content` (deduplicated against existing `TextReasoningContent`), plus cross-chunk `<think>...</think>` parsing when structured reasoning is not active.
- **`UseOpenAiReasoningOptions(...)`**: Configures `ReasoningOptionsChatClient` with OpenAI-compatible defaults (`GateReasoningOnCapability = true`, `NormalizeEffortForOpenAi = true`, `SuppressUnsupportedTemperature = true`). Because `GateReasoningOnCapability` auto-detects via `ReasoningModelClassifier.IsReasoningModelName`, OpenAI-compatible gateways (e.g., OpenRouter) targeting Gemini or Claude models should set `options.SupportsReasoning = true` (or `options.GateReasoningOnCapability = false`) to forward `ChatOptions.Reasoning`.
- **`OpenAiUsageMetadataExtractor`**: Reflection-free extraction of cached prompt token counts, input/output token counts, and provider-reported USD call costs (`$.cost`) from `UsageDetails`, `OpenAI.Chat.ChatTokenUsage.Patch`, and raw JSON `usage` properties.

## Installation

```bash
dotnet add package Pmad.AI.OpenAI
```

## Usage

```csharp
using Microsoft.Extensions.AI;
using Pmad.AI;

var client = new ChatClientBuilder(openAiChatClient)
    .UseOpenAiReasoningOptions(options =>
    {
        options.ModelId = "gpt-5";
        options.DefaultEffort = ReasoningEffort.Medium;
    })
    .UseOpenAiReasoningNormalization()
    .Build();
```
