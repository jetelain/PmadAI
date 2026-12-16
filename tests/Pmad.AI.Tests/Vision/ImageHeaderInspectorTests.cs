using System.Buffers.Binary;
using Pmad.AI.Vision;

namespace Pmad.AI.Tests.Vision;

public class ImageHeaderInspectorTests
{
    private static byte[] CreatePngHeader(int width, int height)
    {
        var data = new byte[24];
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        sig.CopyTo(data, 0);
        "IHDR"u8.CopyTo(data.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), (uint)height);
        return data;
    }

    private static byte[] CreateJpegHeader(int width, int height, byte sofMarker = 0xC0)
    {
        // SOI (FF D8) + APP0 (FF E0 len=4 + 2 padding) + SOFn (FF Cx len=11 + precision + H + W + components)
        var data = new byte[2 + 6 + 13];
        data[0] = 0xFF;
        data[1] = 0xD8;
        data[2] = 0xFF;
        data[3] = 0xE0;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4), 4);
        data[8] = 0xFF;
        data[9] = sofMarker;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(10), 11);
        data[12] = 8; // precision
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(13), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(15), (ushort)width);
        data[17] = 3; // components
        return data;
    }

    private static byte[] CreateGifHeader(int width, int height, bool gif89a = true)
    {
        var data = new byte[10];
        (gif89a ? "GIF89a"u8 : "GIF87a"u8).CopyTo(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)height);
        return data;
    }

    private static byte[] CreateWebpVp8Header(int width, int height)
    {
        var data = new byte[30];
        "RIFF"u8.CopyTo(data.AsSpan(0));
        "WEBP"u8.CopyTo(data.AsSpan(8));
        "VP8 "u8.CopyTo(data.AsSpan(12));
        data[23] = 0x9D;
        data[24] = 0x01;
        data[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(26), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28), (ushort)height);
        return data;
    }

    private static byte[] CreateWebpVp8LHeader(int width, int height)
    {
        var data = new byte[25];
        "RIFF"u8.CopyTo(data.AsSpan(0));
        "WEBP"u8.CopyTo(data.AsSpan(8));
        "VP8L"u8.CopyTo(data.AsSpan(12));
        data[20] = 0x2F;
        uint bits = ((uint)(width - 1) & 0x3FFF) | (((uint)(height - 1) & 0x3FFF) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(21), bits);
        return data;
    }

    private static byte[] CreateWebpVp8XHeader(int width, int height)
    {
        var data = new byte[30];
        "RIFF"u8.CopyTo(data.AsSpan(0));
        "WEBP"u8.CopyTo(data.AsSpan(8));
        "VP8X"u8.CopyTo(data.AsSpan(12));
        int w = width - 1;
        int h = height - 1;
        data[24] = (byte)(w & 0xFF);
        data[25] = (byte)((w >> 8) & 0xFF);
        data[26] = (byte)((w >> 16) & 0xFF);
        data[27] = (byte)(h & 0xFF);
        data[28] = (byte)((h >> 8) & 0xFF);
        data[29] = (byte)((h >> 16) & 0xFF);
        return data;
    }

    [Fact]
    public void Inspect_ParsesPngJpegGifAndWebpHeaders()
    {
        var png = ImageHeaderInspector.Inspect(CreatePngHeader(1920, 1080), ".png", "test.png");
        Assert.Equal("image/png", png.MediaType);
        Assert.Equal(1920, png.WidthPx);
        Assert.Equal(1080, png.HeightPx);

        var jpgSof0 = ImageHeaderInspector.Inspect(CreateJpegHeader(800, 600, 0xC0), ".jpg", "a.jpg");
        Assert.Equal("image/jpeg", jpgSof0.MediaType);
        Assert.Equal(800, jpgSof0.WidthPx);
        Assert.Equal(600, jpgSof0.HeightPx);

        var jpgSof2 = ImageHeaderInspector.Inspect(CreateJpegHeader(1024, 768, 0xC2), "jpeg", "b.jpeg");
        Assert.Equal("image/jpeg", jpgSof2.MediaType);
        Assert.Equal(1024, jpgSof2.WidthPx);
        Assert.Equal(768, jpgSof2.HeightPx);

        var gif87 = ImageHeaderInspector.Inspect(CreateGifHeader(320, 240, gif89a: false), ".gif", "c.gif");
        Assert.Equal("image/gif", gif87.MediaType);
        Assert.Equal(320, gif87.WidthPx);
        Assert.Equal(240, gif87.HeightPx);

        var gif89 = ImageHeaderInspector.Inspect(CreateGifHeader(400, 300, gif89a: true), ".gif", "d.gif");
        Assert.Equal("image/gif", gif89.MediaType);
        Assert.Equal(400, gif89.WidthPx);
        Assert.Equal(300, gif89.HeightPx);

        var webpVp8 = ImageHeaderInspector.Inspect(CreateWebpVp8Header(640, 480), ".webp", "e.webp");
        Assert.Equal("image/webp", webpVp8.MediaType);
        Assert.Equal(640, webpVp8.WidthPx);
        Assert.Equal(480, webpVp8.HeightPx);

        var webpVp8L = ImageHeaderInspector.Inspect(CreateWebpVp8LHeader(512, 256), ".webp", "f.webp");
        Assert.Equal("image/webp", webpVp8L.MediaType);
        Assert.Equal(512, webpVp8L.WidthPx);
        Assert.Equal(256, webpVp8L.HeightPx);

        var webpVp8X = ImageHeaderInspector.Inspect(CreateWebpVp8XHeader(1280, 720), ".webp", "g.webp");
        Assert.Equal("image/webp", webpVp8X.MediaType);
        Assert.Equal(1280, webpVp8X.WidthPx);
        Assert.Equal(720, webpVp8X.HeightPx);
    }

    [Fact]
    public void TryInspect_AutoSniffsAllFormatsAndRejectsGarbage()
    {
        Assert.True(ImageHeaderInspector.TryInspect(CreatePngHeader(100, 200), out var pngInfo));
        Assert.Equal(new ImageHeaderInfo("image/png", 100, 200), pngInfo);

        Assert.True(ImageHeaderInspector.TryInspect(CreateJpegHeader(300, 400), out var jpgInfo));
        Assert.Equal(new ImageHeaderInfo("image/jpeg", 300, 400), jpgInfo);

        Assert.True(ImageHeaderInspector.TryInspect(CreateGifHeader(50, 60), out var gifInfo));
        Assert.Equal(new ImageHeaderInfo("image/gif", 50, 60), gifInfo);

        Assert.True(ImageHeaderInspector.TryInspect(CreateWebpVp8LHeader(70, 80), out var webpInfo));
        Assert.Equal(new ImageHeaderInfo("image/webp", 70, 80), webpInfo);

        Assert.False(ImageHeaderInspector.TryInspect(Array.Empty<byte>(), out _));
        Assert.False(ImageHeaderInspector.TryInspect("not an image"u8, out _));
        Assert.False(ImageHeaderInspector.TryInspect(CreatePngHeader(0, 100), out _));
    }

    [Fact]
    public void Inspect_RejectsMismatchedExtensionsZeroDimensionsAndCorruptHeaders()
    {
        var pngBytes = CreatePngHeader(100, 100);
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(pngBytes, ".jpg", "mismatch.jpg"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(pngBytes, ".bmp", "unsupported.bmp"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(Array.Empty<byte>(), ".png", "empty.png"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(CreatePngHeader(0, 10), ".png", "zero.png"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(CreateJpegHeader(0, 10), ".jpg", "zero.jpg"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(CreateGifHeader(10, 0), ".gif", "zero.gif"));
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect("bad data"u8, ".webp", "corrupt.webp"));

        var vp8Interframe = CreateWebpVp8Header(640, 480);
        vp8Interframe[20] = 0x01; // non-keyframe bit set
        Assert.Throws<VisionImageException>(() => ImageHeaderInspector.Inspect(vp8Interframe, ".webp", "interframe.webp"));
        Assert.False(ImageHeaderInspector.TryInspect(vp8Interframe, out _));
    }
}
