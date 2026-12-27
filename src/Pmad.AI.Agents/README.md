# Pmad.AI.Agents

Microsoft Agent Framework (`Microsoft.Agents.AI`) companion extensions for `Pmad.AI`.

## Pi-Style Context Compaction (`PiStyleCompactionStrategy`)

A generalized, non-destructive `CompactionStrategy` designed for both autonomous coding agents and interactive multi-topic copilots:

- **Dynamic headroom budgeting:** triggers when projected prompt tokens exceed `ContextWindowTokens - ReserveTokens` using server-measured usage baselines plus `Pmad.AI.Tokens.ModelCalibratedTokenEstimator` deltas (and staged multimodal attachment tokens).
- **Configurable anchor mode (`PreserveInitialUserAnchor`):**
  - `true` (default): protects leading `System` messages **and** the initial `User` task prompt (ideal for single-task autonomous workers such as NightCodeForge).
  - `false`: protects leading `System` messages only, allowing rolling multi-topic interactive chats (such as ComicGen Copilot) to compact from turn 0.
- **Tool atomicity & chain splitting:** splits long consecutive `ToolCall` chains when possible and never cuts between a tool call and its result.
- **Lossless file operation tracking:** optionally extracts `<read-files>` and `<modified-files>` across successive compactions via `FileOperationTracker` (extensible via `FileOperationTrackerFactory`).
- **Iterative rolling summaries & deterministic fallback:** updates prior checkpoints via `<previous-summary>` tags, guards against accidental tool calls or empty responses from the summarizer, and falls back deterministically (customizable via `DeterministicFallbackSummaryBuilder`) when no summarizer client is configured or summarization fails.
- **Provider-agnostic summarizer options:** customize `ChatOptions` (reasoning effort, Ollama `think`/`num_ctx`, etc.) through `ConfigureSummarizerChatOptions`.
- **Multimodal window enforcement:** enforces `MaxImagesInActiveWindow` and prunes attached `IMultimodalAttachmentQueue` entries after compaction.

## Quick Example

```csharp
using Microsoft.Extensions.AI;
using Pmad.AI.Agents.Compaction;

var options = new PiStyleCompactionOptions
{
    ContextWindowTokens = 128_000,
    ReserveTokens = 16_384,
    KeepRecentTokens = 24_000,
    PreserveInitialUserAnchor = false, // rolling interactive chat
    SummaryMessageRole = ChatRole.Assistant,
    ConfigureSummarizerChatOptions = chatOptions =>
    {
        chatOptions.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None };
    }
};

var strategy = new PiStyleCompactionStrategy(options, summarizerClient);
```
