using Microsoft.Extensions.AI;

namespace Pmad.AI.Vision;

/// <inheritdoc />
public sealed class MultimodalAttachmentQueue : IMultimodalAttachmentQueue
{
    private readonly object _lock = new();
    private readonly string _loadedImageToolResultPrefix;
    private readonly Dictionary<string, StagedVisualContent> _byCallId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StagedVisualContent> _bySourcePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StagedVisualContent> _unkeyedQueue = new();

    public MultimodalAttachmentQueue()
        : this(VisionDefaults.DefaultLoadedImageToolResultPrefix)
    {
    }

    public MultimodalAttachmentQueue(string loadedImageToolResultPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loadedImageToolResultPrefix);
        _loadedImageToolResultPrefix = loadedImageToolResultPrefix;
    }

    public void Stage(StagedVisualContent visual)
    {
        ArgumentNullException.ThrowIfNull(visual);
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(visual.CallId))
            {
                _byCallId[visual.CallId] = visual;
            }
            else
            {
                _unkeyedQueue.Add(visual);
            }
        }
    }

    public IReadOnlyList<StagedVisualContent> ResolveForToolRun(
        IReadOnlyList<(string? CallId, string? ResultText)> toolResults)
    {
        if (toolResults == null || toolResults.Count == 0)
        {
            return Array.Empty<StagedVisualContent>();
        }

        lock (_lock)
        {
            var resolved = new List<StagedVisualContent>();
            foreach (var (callId, resultText) in toolResults)
            {
                if (!string.IsNullOrWhiteSpace(callId) && _byCallId.TryGetValue(callId, out var keyed))
                {
                    resolved.Add(keyed);
                    continue;
                }

                if (!IsLoadedImageToolResult(resultText, out var parsedSourcePath))
                {
                    continue;
                }

                StagedVisualContent? matched = null;
                if (_unkeyedQueue.Count > 0)
                {
                    int matchIndex = !string.IsNullOrWhiteSpace(parsedSourcePath)
                        ? _unkeyedQueue.FindIndex(v => string.Equals(v.SourcePath, parsedSourcePath, StringComparison.OrdinalIgnoreCase))
                        : 0;

                    if (matchIndex >= 0)
                    {
                        matched = _unkeyedQueue[matchIndex];
                        _unkeyedQueue.RemoveAt(matchIndex);

                        if (!string.IsNullOrWhiteSpace(callId))
                        {
                            matched = matched with { CallId = callId };
                            _byCallId[callId] = matched;
                        }
                        else if (!string.IsNullOrWhiteSpace(matched.SourcePath))
                        {
                            _bySourcePath[matched.SourcePath] = matched;
                        }
                    }
                }

                if (matched == null &&
                    !string.IsNullOrWhiteSpace(parsedSourcePath) &&
                    _bySourcePath.TryGetValue(parsedSourcePath, out var replayed))
                {
                    matched = replayed;
                    if (!string.IsNullOrWhiteSpace(callId))
                    {
                        matched = matched with { CallId = callId };
                        _byCallId[callId] = matched;
                    }
                }

                if (matched != null)
                {
                    resolved.Add(matched);
                }
            }

            return resolved;
        }
    }

    public int EstimateUnmaterializedVisualTokens(
        IReadOnlyList<ChatMessage> includedMessages,
        int startMessageIndex = 0)
    {
        if (includedMessages == null || includedMessages.Count == 0)
        {
            return 0;
        }

        lock (_lock)
        {
            if (_byCallId.Count == 0 && _bySourcePath.Count == 0 && _unkeyedQueue.Count == 0)
            {
                return 0;
            }

            var materializedCallIds = new HashSet<string>(StringComparer.Ordinal);
            var materializedSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var msg in includedMessages)
            {
                MultimodalToolInjectionChatClient.CollectInjectedCallIds(msg.AdditionalProperties, materializedCallIds);
                MultimodalToolInjectionChatClient.CollectInjectedCallIds(msg.AdditionalProperties, materializedSourcePaths);

                if (msg.Contents == null) continue;
                foreach (var content in msg.Contents)
                {
                    if (content is DataContent dc &&
                        dc.HasTopLevelMediaType(VisionDefaults.TopLevelImageMediaType))
                    {
                        var cid = MultimodalToolInjectionChatClient.ResolveDataContentStringProperty(dc, VisionDefaults.PropCallId);
                        if (!string.IsNullOrWhiteSpace(cid))
                        {
                            materializedCallIds.Add(cid);
                        }

                        var sourcePath = MultimodalToolInjectionChatClient.ResolveDataContentSourcePath(dc);
                        if (!string.IsNullOrWhiteSpace(sourcePath))
                        {
                            materializedSourcePaths.Add(sourcePath);
                        }
                    }
                }
            }

            int total = 0;
            int clampedStart = Math.Clamp(startMessageIndex, 0, includedMessages.Count);
            var countedCallIds = new HashSet<string>(StringComparer.Ordinal);
            var countedSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var consumedUnkeyedIndices = new HashSet<int>();

            for (int i = clampedStart; i < includedMessages.Count; i++)
            {
                var msg = includedMessages[i];
                if (msg.Role != ChatRole.Tool || msg.Contents == null) continue;

                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                {
                    if (!string.IsNullOrWhiteSpace(frc.CallId) &&
                        _byCallId.TryGetValue(frc.CallId, out var visual))
                    {
                        if (!materializedCallIds.Contains(frc.CallId) &&
                            countedCallIds.Add(frc.CallId))
                        {
                            total += visual.EstimatedTokens;
                        }

                        continue;
                    }

                    if (IsLoadedImageToolResult(frc.Result?.ToString(), out var parsedPath))
                    {
                        if (!string.IsNullOrWhiteSpace(parsedPath))
                        {
                            if (!materializedSourcePaths.Contains(parsedPath))
                            {
                                int unkeyedIdx = -1;
                                for (int q = 0; q < _unkeyedQueue.Count; q++)
                                {
                                    if (!consumedUnkeyedIndices.Contains(q) &&
                                        string.Equals(_unkeyedQueue[q].SourcePath, parsedPath, StringComparison.OrdinalIgnoreCase))
                                    {
                                        unkeyedIdx = q;
                                        break;
                                    }
                                }

                                if (unkeyedIdx >= 0)
                                {
                                    consumedUnkeyedIndices.Add(unkeyedIdx);
                                    total += _unkeyedQueue[unkeyedIdx].EstimatedTokens;
                                }
                                else if (_bySourcePath.TryGetValue(parsedPath, out var byPathVisual) &&
                                         countedSourcePaths.Add(parsedPath))
                                {
                                    total += byPathVisual.EstimatedTokens;
                                }
                            }
                        }
                        else
                        {
                            for (int q = 0; q < _unkeyedQueue.Count; q++)
                            {
                                if (!consumedUnkeyedIndices.Contains(q) &&
                                    !materializedSourcePaths.Contains(_unkeyedQueue[q].SourcePath))
                                {
                                    consumedUnkeyedIndices.Add(q);
                                    total += _unkeyedQueue[q].EstimatedTokens;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            if (clampedStart == 0 && _unkeyedQueue.Count > 0)
            {
                for (int idx = 0; idx < _unkeyedQueue.Count; idx++)
                {
                    if (!consumedUnkeyedIndices.Contains(idx) &&
                        !materializedSourcePaths.Contains(_unkeyedQueue[idx].SourcePath))
                    {
                        total += _unkeyedQueue[idx].EstimatedTokens;
                    }
                }
            }

            return total;
        }
    }

    public void PruneToRetainedCallIds(IReadOnlySet<string> retainedCallIds)
    {
        ArgumentNullException.ThrowIfNull(retainedCallIds);
        lock (_lock)
        {
            foreach (var key in _byCallId.Keys.Where(k => !retainedCallIds.Contains(k)).ToList())
            {
                _byCallId.Remove(key);
            }
            _bySourcePath.Clear();
            _unkeyedQueue.Clear();
        }
    }

    private void PruneToRetained(IReadOnlySet<string> retainedCallIds, IReadOnlySet<string> retainedSourcePaths)
    {
        lock (_lock)
        {
            foreach (var key in _byCallId.Keys.Where(k => !retainedCallIds.Contains(k)).ToList())
            {
                _byCallId.Remove(key);
            }

            foreach (var key in _bySourcePath.Keys.Where(k => !retainedSourcePaths.Contains(k)).ToList())
            {
                _bySourcePath.Remove(key);
            }

            _unkeyedQueue.RemoveAll(v => !retainedSourcePaths.Contains(v.SourcePath));
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _byCallId.Clear();
            _bySourcePath.Clear();
            _unkeyedQueue.Clear();
        }
    }

    public static void PruneToIncludedMessages(
        IMultimodalAttachmentQueue queue,
        IEnumerable<ChatMessage> includedMessages)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(includedMessages);

        var messagesList = includedMessages as IList<ChatMessage> ?? includedMessages.ToList();
        var retainedCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in messagesList)
        {
            if (msg.Contents == null) continue;
            foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
            {
                if (!string.IsNullOrWhiteSpace(frc.CallId))
                {
                    retainedCallIds.Add(frc.CallId);
                }
            }
        }

        if (queue is MultimodalAttachmentQueue concreteQueue)
        {
            var retainedSourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var msg in messagesList)
            {
                if (msg.Contents == null) continue;
                foreach (var frc in msg.Contents.OfType<FunctionResultContent>())
                {
                    if (string.IsNullOrWhiteSpace(frc.CallId) &&
                        concreteQueue.IsLoadedImageToolResult(frc.Result?.ToString(), out var parsedPath) &&
                        !string.IsNullOrWhiteSpace(parsedPath))
                    {
                        retainedSourcePaths.Add(parsedPath);
                    }
                }
            }

            concreteQueue.PruneToRetained(retainedCallIds, retainedSourcePaths);
            return;
        }

        queue.PruneToRetainedCallIds(retainedCallIds);
    }

    private bool IsLoadedImageToolResult(string? resultText, out string? sourcePath)
    {
        sourcePath = null;
        if (string.IsNullOrWhiteSpace(resultText) ||
            !resultText.StartsWith(_loadedImageToolResultPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        int start = _loadedImageToolResultPrefix.Length;
        int end = resultText.IndexOf("' (", start, StringComparison.Ordinal);
        if (end < 0)
        {
            end = resultText.IndexOf("' ", start, StringComparison.Ordinal);
        }

        if (end < 0 && resultText.Length > start && resultText[^1] == '\'')
        {
            end = resultText.Length - 1;
        }

        if (end < 0)
        {
            end = resultText.IndexOf('\'', start);
        }

        if (end > start)
        {
            sourcePath = resultText[start..end];
        }

        return true;
    }
}
