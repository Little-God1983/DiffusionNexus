using System.Diagnostics;
using DiffusionNexus.Service.Services.Imaging;
using FluentAssertions;
using SkiaSharp;
using Xunit;

namespace DiffusionNexus.Tests.Service.Services;

public class SkiaPixelsTests
{
    /// <summary>
    /// A 1-px black/white checkerboard averages to mid-grey. A single 4×4-tap cubic pass over a
    /// 30× reduction samples a handful of source pixels per output pixel and lands anywhere from
    /// near-black to near-white (measured: 21–234); an area-aware downscale stays near 128.
    /// </summary>
    [Fact]
    public void ResizeTo_LargeReductionOfFineDetail_AveragesInsteadOfAliasing()
    {
        using var checker = CreateCheckerboard(1000, 1000);

        using var small = SkiaPixels.ResizeTo(checker, 32, 32);

        AssertAllChannelsNear(small, 128, tolerance: 10);
    }

    [Fact]
    public void FitWithin_LargeReductionOfFineDetail_AveragesInsteadOfAliasing()
    {
        using var checker = CreateCheckerboard(1200, 900);

        var fitted = SkiaPixels.FitWithin(checker, 40);

        try
        {
            fitted.Width.Should().Be(40);
            fitted.Height.Should().Be(30);
            AssertAllChannelsNear(fitted, 128, tolerance: 10);
        }
        finally
        {
            if (!ReferenceEquals(fitted, checker)) fitted.Dispose();
        }
    }

    [Fact]
    public void ResizeTo_Upscale_StillProducesTheRequestedSize()
    {
        using var checker = CreateCheckerboard(10, 8);

        using var big = SkiaPixels.ResizeTo(checker, 25, 17);

        big.Width.Should().Be(25);
        big.Height.Should().Be(17);
    }

    [Fact]
    public void ReadDimensions_ReadsTheHeaderWithoutDecodingPixels()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dn-dims-{Guid.NewGuid():N}.png");
        try
        {
            using (var bmp = CreateCheckerboard(37, 21)) SkiaPixels.SavePng(bmp, path);

            SkiaPixels.ReadDimensions(path).Should().Be((37, 21));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Skia's own path overloads open the file with an inheritable handle. A process started while
    /// the file was open kept it locked until that process ended, so deleting or overwriting the
    /// image failed long after it had been read.
    /// </summary>
    [Fact]
    public void OpenCodec_ProcessStartedWhileOpen_DoesNotKeepTheFileLocked()
    {
        var path = WritePng(16, 8);
        Process? child = null;
        try
        {
            using (var codec = SkiaPixels.OpenCodec(path))
            {
                codec.Should().NotBeNull();
                child = Process.Start(new ProcessStartInfo("ping", "-n 30 127.0.0.1")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                });
            }

            var delete = () => File.Delete(path);

            delete.Should().NotThrow();
            child!.HasExited.Should().BeFalse("the check only means something while the process runs");
        }
        finally
        {
            child?.Kill();
            child?.WaitForExit();
            child?.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public void Decode_ReadsAFileThatIsStillOpenForWriting()
    {
        var path = WritePng(16, 8);
        try
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            using var bitmap = SkiaPixels.Decode(path);

            bitmap.Should().NotBeNull();
            (bitmap!.Width, bitmap.Height).Should().Be((16, 8));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Decode_UnreadableFile_ReturnsNull()
    {
        var path = WritePng(16, 8);
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                SkiaPixels.Decode(path).Should().BeNull("the file is locked");

            File.WriteAllBytes(path, [1, 2, 3, 4]);
            SkiaPixels.Decode(path).Should().BeNull("the file is not an image");
        }
        finally
        {
            File.Delete(path); // also proves that a rejected file is closed again
        }

        SkiaPixels.Decode(path).Should().BeNull("the file does not exist");
    }

    private static string WritePng(int width, int height)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dn-codec-{Guid.NewGuid():N}.png");
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CornflowerBlue);
        SkiaPixels.SavePng(bitmap, path);
        return path;
    }

    [Fact]
    public void ResizeTo_OpaqueNextToTransparent_KeepsTheEdgeColourInsteadOfDarkeningIt()
    {
        // Opaque red beside fully transparent black. Filtering straight (unpremultiplied) colour
        // averages the black RGB of the invisible pixel in: (128, 0, 0, 128), a dark fringe once
        // composited. Filtering premultiplied colour gives half-transparent pure red.
        var rgba = new byte[] { 255, 0, 0, 255, 0, 0, 0, 0 };
        using var source = SkiaPixels.FromRgbaBytes(rgba, 2, 1);

        using var result = SkiaPixels.ResizeTo(source, 1, 1);

        result.AlphaType.Should().Be(SKAlphaType.Unpremul);
        var pixel = result.GetPixelSpan().ToArray();
        pixel[0].Should().BeInRange(250, 255, "red must stay red at the edge");
        pixel[3].Should().BeInRange(120, 136);
    }

    [Fact]
    public void ToGray8_PaddedRows_ReadsEachRowFromItsStride()
    {
        // 2x2 RGBA with 4 bytes of zero padding per row (stride 12): row 0 black, row 1 white.
        // A reader that ignores the stride takes the padding as the first pixel of row 1.
        const int width = 2, height = 2, stride = 12;
        var buffer = new byte[stride * height];
        for (int x = 0; x < width; x++)
        {
            buffer[x * 4 + 3] = 255;
            buffer[stride + x * 4] = buffer[stride + x * 4 + 1] = buffer[stride + x * 4 + 2] = 255;
            buffer[stride + x * 4 + 3] = 255;
        }
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(buffer, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            using var padded = new SKBitmap();
            padded.InstallPixels(info, handle.AddrOfPinnedObject(), stride).Should().BeTrue();

            SkiaPixels.ToGray8(padded).Should().Equal(new byte[] { 0, 0, 255, 255 });
        }
        finally
        {
            handle.Free();
        }
    }

    private static SKBitmap CreateCheckerboard(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                byte v = ((x + y) & 1) == 0 ? (byte)0 : (byte)255;
                rgba[i] = rgba[i + 1] = rgba[i + 2] = v;
                rgba[i + 3] = 255;
            }
        }
        return SkiaPixels.FromRgbaBytes(rgba, width, height);
    }

    private static void AssertAllChannelsNear(SKBitmap bitmap, int expected, int tolerance)
    {
        var span = bitmap.GetPixelSpan();
        int min = 255, max = 0;
        for (int i = 0; i < span.Length; i += 4)
        {
            min = Math.Min(min, span[i]);
            max = Math.Max(max, span[i]);
        }
        min.Should().BeGreaterThanOrEqualTo(expected - tolerance, "a downscale should average fine detail, not alias it");
        max.Should().BeLessThanOrEqualTo(expected + tolerance, "a downscale should average fine detail, not alias it");
    }
}
