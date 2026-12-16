# Pmad.AI.Vision.ImageSharp

`Pmad.AI.Vision.ImageSharp` provides an `IVisionImageNormalizer` implementation powered by [SixLabors.ImageSharp](https://github.com/SixLabors/ImageSharp) for `Pmad.AI.Vision`.

## Features

- Pre-decode magic-byte validation and decompression-bomb dimension checks via `ImageHeaderInspector` (rejecting oversized dimensions before allocating pixel buffers).
- Zero-copy pass-through for PNG and JPEG images already within `MaxDimensionPx`.
- Aspect-preserving downscaling (`ResizeMode.Max`) and automatic normalization of WebP and GIF inputs into PNG or JPEG.
- Compact UI thumbnail generation via `TryCreateThumbnailBytes`.

## Installation

```bash
dotnet add package Pmad.AI.Vision.ImageSharp
```

## Usage

```csharp
using Microsoft.Extensions.AI;
using Pmad.AI;
using Pmad.AI.Vision;
using Pmad.AI.Vision.ImageSharp;

var normalizer = new ImageSharpVisionImageNormalizer(new VisionImageNormalizationOptions
{
    MaxDimensionPx = 1568,
    MaxImageBytes = 10L * 1024 * 1024,
    JpegEncodeQuality = 85
});

var queue = new MultimodalAttachmentQueue();

var client = new ChatClientBuilder(innerChatClient)
    .UseMultimodalToolInjection(queue, options =>
    {
        options.MaxImagesInActiveWindow = 5;
    })
    .Build();

// Inside a tool execution:
var normalized = await normalizer.LoadAndNormalizeAsync(hostPath, "screenshots/ui.png");
queue.Stage(normalized.ToStagedVisualContent("screenshots/ui.png", callId));
```

## License Note

This wrapper package is licensed under the [MIT License](https://github.com/jetelain/PmadAI/blob/main/LICENSE). It depends on `SixLabors.ImageSharp`, which is licensed under the **Six Labors Split License** (Apache 2.0 for eligible open-source / non-commercial use, or commercial license depending on your organization).
