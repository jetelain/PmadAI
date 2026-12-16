using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Pmad.AI.Tools;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Vision;

public class VisionToolTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _siblingDir;
    private readonly List<string> _linksToDelete = [];

    public VisionToolTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pmad-vision-tool-{Guid.NewGuid():N}");
        _workspaceDir = Path.Combine(_tempRoot, "workspace");
        _siblingDir = Path.Combine(_tempRoot, "workspace2");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_siblingDir);
    }

    public void Dispose()
    {
        foreach (var linkPath in _linksToDelete)
        {
            if (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath, recursive: false);
            }
            else if (File.Exists(linkPath))
            {
                File.Delete(linkPath);
            }
        }

        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private sealed class DelegateChatClient(
        Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> handler) : IChatClient
    {
        public ChatClientMetadata Metadata => new("delegate");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => handler(messages, options, cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var msg in response.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class InMemoryResolver(IReadOnlyDictionary<string, byte[]> images) : IVisionImageSourceResolver
    {
        public Task<ResolvedVisionImageSource?> ResolveAsync(string requestedPath, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(images.TryGetValue(requestedPath, out var bytes)
                ? ResolvedVisionImageSource.FromBytes(bytes, requestedPath)
                : null);
        }
    }

    private static byte[] CreateValidPngHeaderBytes(int width, int height)
    {
        var data = new byte[32];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), (uint)height);
        return data;
    }

    [Fact]
    public async Task WorkspaceVisionImageSourceResolver_ResolvesValidFile_ReturnsNullForMissing_AndBlocksEscapes()
    {
        var validPath = Path.Combine(_workspaceDir, "panels", "001.png");
        Directory.CreateDirectory(Path.GetDirectoryName(validPath)!);
        await File.WriteAllBytesAsync(validPath, CreateValidPngHeaderBytes(640, 480));

        var siblingImg = Path.Combine(_siblingDir, "secret.png");
        await File.WriteAllBytesAsync(siblingImg, CreateValidPngHeaderBytes(100, 100));

        var resolver = new WorkspaceVisionImageSourceResolver(_workspaceDir);

        var resolved = await resolver.ResolveAsync("panels/001.png");
        Assert.NotNull(resolved);
        Assert.Equal("panels/001.png", resolved!.LogicalSourcePath);
        Assert.Equal(Path.GetFullPath(validPath), resolved.FilePath);
        Assert.Equal(".png", resolved.Extension);

        var missing = await resolver.ResolveAsync("panels/missing.png");
        Assert.Null(missing);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync("../outside.png"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync("../workspace2/secret.png"));
    }

    [Fact]
    public async Task VisionTool_InLoopMode_EndToEndWithFunctionInvocationAndMultimodalInjection()
    {
        var imgPath = Path.Combine(_workspaceDir, "ui.png");
        await File.WriteAllBytesAsync(imgPath, CreateValidPngHeaderBytes(800, 600));

        var queue = new MultimodalAttachmentQueue();
        var resolver = new WorkspaceVisionImageSourceResolver(_workspaceDir);
        var visionTool = new VisionTool(resolver, queue);

        var capturedRequests = new List<List<ChatMessage>>();
        int turn = 0;
        var innerClient = new DelegateChatClient((msgs, _, _) =>
        {
            var list = msgs.ToList();
            capturedRequests.Add(list);
            turn++;

            if (turn == 1)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("call_vis_1", "vision", new Dictionary<string, object?>
                    {
                        ["path"] = "ui.png",
                        ["question"] = "Check button alignment"
                    })
                ])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Alignment looks good.")));
        });

        using var client = new ChatClientBuilder(innerClient)
            .UseFunctionInvocation()
            .UseMultimodalToolInjection(queue)
            .Build();

        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Inspect ui.png")],
            new ChatOptions { Tools = [visionTool] });

        Assert.Equal("Alignment looks good.", response.Text);
        Assert.Equal(2, capturedRequests.Count);

        var secondCallMsgs = capturedRequests[1];
        // [0]: User("Inspect ui.png"), [1]: Assistant(call_vis_1), [2]: Tool(Loaded image...), [3]: User(Visual Attachment + DataContent)
        Assert.Equal(4, secondCallMsgs.Count);
        Assert.Same(capturedRequests[0][0], secondCallMsgs[0]);
        Assert.Equal(ChatRole.Tool, secondCallMsgs[2].Role);
        Assert.Equal(ChatRole.User, secondCallMsgs[3].Role);

        var texts = secondCallMsgs[3].Contents.OfType<TextContent>().Select(t => t.Text).ToList();
        Assert.Contains(texts, t => t.Contains("call_vis_1") && t.Contains("Focus: Check button alignment"));

        var dataContent = Assert.Single(secondCallMsgs[3].Contents.OfType<DataContent>());
        Assert.Equal("ui.png", dataContent.AdditionalProperties?[VisionDefaults.PropSourcePath]);
        Assert.Equal("call_vis_1", dataContent.AdditionalProperties?[VisionDefaults.PropCallId]);
    }

    [Fact]
    public async Task VisionTool_SupportsInMemoryBytesResolver()
    {
        var pngBytes = CreateValidPngHeaderBytes(320, 240);
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>
        {
            ["virtual/render.png"] = pngBytes
        });
        var queue = new MultimodalAttachmentQueue();
        var tool = new VisionTool(resolver, queue);

        var result = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = "virtual/render.png"
        });

        Assert.StartsWith(VisionDefaults.DefaultLoadedImageToolResultPrefix, result?.ToString());
        var resolved = queue.ResolveForToolRun([(null, result?.ToString())]);
        Assert.Single(resolved);
        Assert.Equal("virtual/render.png", resolved[0].SourcePath);
        Assert.Equal(320, resolved[0].WidthPx);
        Assert.Equal(240, resolved[0].HeightPx);
    }

    [Fact]
    public async Task VisionTool_CustomOptions_BuildsValidSchemaAndWorksWithLenientToolDispatcher()
    {
        var pngBytes = CreateValidPngHeaderBytes(512, 512);
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>
        {
            ["001.png"] = pngBytes
        });
        var queue = new MultimodalAttachmentQueue();

        var tool = new VisionTool(resolver, queue, options: new VisionToolOptions
        {
            ToolName = "inspect_image",
            ToolDescription = "Inspects a comic panel image.",
            PathParameterName = "image_path",
            PathParameterDescription = "Panel path",
            IncludeQuestionParameter = false,
            LoadedToolResultFormatter = (img, path) => $"Loaded image '{path}' ({img.WidthPx}x{img.HeightPx}) custom."
        });

        Assert.Equal("inspect_image", tool.Name);
        Assert.Equal("Inspects a comic panel image.", tool.Description);
        var props = tool.JsonSchema.GetProperty("properties");
        Assert.True(props.TryGetProperty("image_path", out _));
        Assert.False(props.TryGetProperty("question", out _));

        var dispatcher = new LenientToolDispatcher(new ToolDispatcherConfiguration
        {
            Tools =
            {
                ["inspect_image"] = new ToolMapping
                {
                    Aliases = ["look"],
                    ParameterAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["file"] = "image_path"
                    }
                }
            }
        });
        dispatcher.RegisterTool(tool);
        dispatcher.Validate(throwOnError: true);

        var lenient = tool.AsLenient(dispatcher);
        var result = await lenient.InvokeAsync(new AIFunctionArguments { ["file"] = "001.png" });
        Assert.Equal("Loaded image '001.png' (512x512) custom.", result?.ToString());
    }

    [Fact]
    public async Task VisionTool_DelegatedFallbackMode_SendsNormalizedImageToFallbackClient()
    {
        var pngBytes = CreateValidPngHeaderBytes(1024, 512);
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>
        {
            ["panels/002.png"] = pngBytes
        });

        List<ChatMessage>? capturedFallbackMessages = null;
        var fallbackClient = new DelegateChatClient((msgs, _, _) =>
        {
            capturedFallbackMessages = msgs.ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Two characters talking.")));
        });

        var tool = new VisionTool(resolver, fallbackClient);
        var result = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = "panels/002.png",
            ["question"] = "Who is in this panel?"
        });

        Assert.Equal("Two characters talking.", result?.ToString());
        Assert.NotNull(capturedFallbackMessages);
        var sent = Assert.Single(capturedFallbackMessages!);
        Assert.Equal(ChatRole.User, sent.Role);
        Assert.Equal("Who is in this panel?", Assert.Single(sent.Contents.OfType<TextContent>()).Text);
        var dc = Assert.Single(sent.Contents.OfType<DataContent>());
        Assert.Equal("image/png", dc.MediaType);
        Assert.Equal(1024, dc.AdditionalProperties?[VisionDefaults.PropWidthPx]);
    }

    [Fact]
    public async Task VisionTool_ReturnsActionableErrorStringsForOperationalFailuresThroughFunctionInvokingChatClient()
    {
        await File.WriteAllBytesAsync(Path.Combine(_workspaceDir, "corrupt.png"), "not a png"u8.ToArray());

        var queue = new MultimodalAttachmentQueue();
        var resolver = new WorkspaceVisionImageSourceResolver(_workspaceDir);
        var visionTool = new VisionTool(resolver, queue);

        var observedToolResults = new List<string>();
        int turn = 0;
        var innerClient = new DelegateChatClient((msgs, _, _) =>
        {
            foreach (var frc in msgs.SelectMany(m => m.Contents ?? []).OfType<FunctionResultContent>())
            {
                var str = frc.Result?.ToString() ?? string.Empty;
                if (!observedToolResults.Contains(str))
                {
                    observedToolResults.Add(str);
                }
            }

            turn++;
            if (turn <= 4)
            {
                var args = turn switch
                {
                    1 => new Dictionary<string, object?> { ["path"] = "missing.png" },
                    2 => new Dictionary<string, object?> { ["path"] = "../escape.png" },
                    3 => new Dictionary<string, object?> { ["path"] = "corrupt.png" },
                    _ => new Dictionary<string, object?>() // missing required path
                };
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent($"err_{turn}", "vision", args)
                ])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Handled all errors.")));
        });

        using var client = new ChatClientBuilder(innerClient)
            .UseFunctionInvocation()
            .UseMultimodalToolInjection(queue)
            .Build();

        var final = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Test errors")],
            new ChatOptions { Tools = [visionTool] });

        Assert.Equal("Handled all errors.", final.Text);
        Assert.Equal(4, observedToolResults.Count);
        Assert.Contains(observedToolResults, r => r.StartsWith("Error: Image 'missing.png' not found.", StringComparison.Ordinal));
        Assert.Contains(observedToolResults, r => r.StartsWith("Error: Access denied:", StringComparison.Ordinal));
        Assert.Contains(observedToolResults, r => r.StartsWith("Error: File 'corrupt.png' is not a valid PNG image.", StringComparison.Ordinal));
        Assert.Contains(observedToolResults, r => r.StartsWith("Error: Parameter 'path' is required.", StringComparison.Ordinal));
        Assert.DoesNotContain(observedToolResults, r => r.Contains("Function failed.", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WorkspaceVisionImageSourceResolver_BlocksSymlinkAndJunctionEscapesAndNullChars()
    {
        var outsideFile = Path.Combine(_siblingDir, "secret.png");
        await File.WriteAllBytesAsync(outsideFile, CreateValidPngHeaderBytes(128, 128));

        var linkDir = Path.Combine(_workspaceDir, "escape-link");
        bool createdLink = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, _siblingDir);
            createdLink = true;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{_siblingDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
            proc?.WaitForExit();
            createdLink = proc?.ExitCode == 0 && Directory.Exists(linkDir);
        }

        if (createdLink)
        {
            _linksToDelete.Add(linkDir);
            var resolver = new WorkspaceVisionImageSourceResolver(_workspaceDir);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resolver.ResolveAsync("escape-link/secret.png"));
        }

        var nullResolver = new WorkspaceVisionImageSourceResolver(_workspaceDir);
        await Assert.ThrowsAsync<VisionImageException>(() => nullResolver.ResolveAsync("bad\0path.png"));

        var tool = new VisionTool(nullResolver, new MultimodalAttachmentQueue());
        var err = await tool.InspectAsync("bad\0path.png");
        Assert.StartsWith("Error:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VisionTool_HandlesEmptyFallbackResponseJsonNullArgsAndPostInitOptionsMutation()
    {
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>
        {
            ["panel.png"] = CreateValidPngHeaderBytes(200, 100)
        });

        var emptyFallback = new DelegateChatClient((_, _, _) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty))));

        var options = new VisionToolOptions
        {
            ToolName = "inspect",
            PathParameterName = "path",
            QuestionParameterName = "question"
        };
        var tool = new VisionTool(resolver, emptyFallback, options: options);

        // Mutating caller-owned options after construction must not affect tool or schema alignment
        options.ToolName = "mutated_name";
        options.PathParameterName = "mutated_path";

        Assert.Equal("inspect", tool.Name);

        using var nullDoc = JsonDocument.Parse("{\"path\":\"panel.png\",\"question\":null}");
        var nullResult = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = nullDoc.RootElement.GetProperty("path"),
            ["question"] = nullDoc.RootElement.GetProperty("question")
        });
        Assert.Equal("(no visual analysis returned)", nullResult?.ToString());

        using var nullPathDoc = JsonDocument.Parse("{\"path\":null}");
        var missingPathResult = await tool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = nullPathDoc.RootElement.GetProperty("path")
        });
        Assert.Equal("Error: Parameter 'path' is required.", missingPathResult?.ToString());
    }

    [Fact]
    public void VisionToolOptions_SupportsNullQuestionParameterNameWhenDisabled_AndValidatesDefaultDelegatedPrompt()
    {
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>());
        var queue = new MultimodalAttachmentQueue();

        var options = new VisionToolOptions
        {
            IncludeQuestionParameter = false,
            QuestionParameterName = null!,
            PathParameterDescription = null!,
            QuestionParameterDescription = null!
        };

        var tool = new VisionTool(resolver, queue, options: options);
        var props = tool.JsonSchema.GetProperty("properties");
        Assert.True(props.TryGetProperty("path", out _));
        Assert.False(props.TryGetProperty("question", out _));

        var invalidPromptOptions = new VisionToolOptions { DefaultDelegatedPrompt = "   " };
        Assert.Throws<ArgumentException>(() => invalidPromptOptions.Validate());
    }

    [Fact]
    public async Task VisionTool_FallbackDistinguishesInternalTimeoutFromCallerCancellation()
    {
        var resolver = new InMemoryResolver(new Dictionary<string, byte[]>
        {
            ["panel.png"] = CreateValidPngHeaderBytes(128, 128)
        });

        var timeoutFallback = new DelegateChatClient((_, _, _) =>
            throw new TaskCanceledException("Simulated HttpClient timeout"));
        var tool = new VisionTool(resolver, timeoutFallback);

        // Caller token is NOT cancelled -> internal timeout should return actionable error string
        var timeoutResult = await tool.InspectAsync("panel.png");
        Assert.StartsWith("Error during vision analysis:", timeoutResult, StringComparison.Ordinal);

        // Caller token IS cancelled -> OperationCanceledException must propagate
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelFallback = new DelegateChatClient((_, _, ct) =>
            Task.FromCanceled<ChatResponse>(ct));
        var cancelTool = new VisionTool(resolver, cancelFallback);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelTool.InspectAsync("panel.png", cancellationToken: cts.Token));
    }

    [Fact]
    public void WorkspaceVisionImageSourceResolver_RejectsNullCharacterInWorkspaceRoot()
    {
        Assert.Throws<ArgumentException>(() => new WorkspaceVisionImageSourceResolver("bad\0root"));
    }
}
