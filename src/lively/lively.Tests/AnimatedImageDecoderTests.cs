using lively.Core.Library;
using lively.Helpers;
using SkiaSharp;
using static lively.Tests.TestGif;

namespace lively.Tests;

public sealed class AnimatedImageDecoderTests : IDisposable
{
    private static readonly SKColor RedPixel = new(255, 0, 0), GreenPixel = new(0, 255, 0), BluePixel = new(0, 0, 255),
        WhitePixel = new(255, 255, 255), Clear = SKColor.Empty;

    private readonly TempDirectory tmp = new();

    public void Dispose() => tmp.Dispose();

    private string Write(byte[] bytes, string name = "preview.gif")
    {
        var path = tmp.Combine(name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>A copy of a frame's pixels; records when it is disposed.</summary>
    private sealed class PixelFrame(SKBitmap bitmap) : IDisposable
    {
        public SKBitmap Bitmap { get; } = bitmap.Copy();
        public bool Disposed { get; private set; }

        public SKColor this[int x, int y] => Bitmap.GetPixel(x, y);

        public void Dispose()
        {
            Disposed = true;
            Bitmap.Dispose();
        }
    }

    private static AnimatedImage<PixelFrame> Decode(string path, SKSizeI target = default, CancellationToken ct = default) =>
        AnimatedImageDecoder.Decode(path, target, b => new PixelFrame(b), ct);

    [Fact]
    public void Decode_ReadsFrameDurationsAndLoopCount()
    {
        var path = Write(Create(2, 2, [Fill(0, 0, 2, 2, Red, 5), Fill(0, 0, 2, 2, Green, 0), Fill(0, 0, 2, 2, Blue, 20)], loopCount: 3));

        using var animation = Decode(path);

        Assert.Equal(3, animation.Frames.Count);
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.Zero, TimeSpan.FromMilliseconds(200)], animation.Durations);
        Assert.Equal(3, animation.RepetitionCount);
        Assert.Equal(new SKSizeI(2, 2), animation.FrameSize);
        Assert.Equal(RedPixel, animation.Frames[0][1, 1]);
        Assert.Equal(GreenPixel, animation.Frames[1][1, 1]);
        Assert.Equal(BluePixel, animation.Frames[2][1, 1]);
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(null, 0)]
    public void Decode_LoopsForEverOrPlaysOnce(int? loopCount, int expected)
    {
        var path = Write(Create(1, 1, [Fill(0, 0, 1, 1, Red), Fill(0, 0, 1, 1, Green)], loopCount));

        using var animation = Decode(path);

        Assert.Equal(expected, animation.RepetitionCount);
    }

    [Fact]
    public void Decode_DrawsPartialFramesOverTheOnesBefore()
    {
        var path = Write(Create(2, 1, [Fill(0, 0, 2, 1, Red), Fill(1, 0, 1, 1, Blue)]));

        using var animation = Decode(path);

        Assert.Equal(RedPixel, animation.Frames[1][0, 0]);
        Assert.Equal(BluePixel, animation.Frames[1][1, 0]);
        // The first frame was copied before the second was drawn over it.
        Assert.Equal(RedPixel, animation.Frames[0][1, 0]);
    }

    [Fact]
    public void Decode_RestorePrevious_TakesTheFrameAwayAgain()
    {
        var path = Write(Create(3, 1,
        [
            Fill(0, 0, 3, 1, Red),
            Fill(0, 0, 1, 1, Green, disposal: Disposal.RestorePrevious),
            Fill(1, 0, 1, 1, White, disposal: Disposal.RestorePrevious),
            Fill(2, 0, 1, 1, Blue),
        ]));

        using var animation = Decode(path);

        Assert.Equal([GreenPixel, RedPixel, RedPixel], Row(animation.Frames[1]));
        // The green pixel is gone again: frame 2 is drawn over frame 0.
        Assert.Equal([RedPixel, WhitePixel, RedPixel], Row(animation.Frames[2]));
        Assert.Equal([RedPixel, RedPixel, BluePixel], Row(animation.Frames[3]));
    }

    [Fact]
    public void Decode_RestoreBackground_ClearsTheFrameRectangle()
    {
        var path = Write(Create(3, 1,
        [
            Fill(0, 0, 3, 1, Red),
            Fill(1, 0, 1, 1, Green, disposal: Disposal.RestoreBackground),
            Fill(2, 0, 1, 1, Blue),
        ]));

        using var animation = Decode(path);

        Assert.Equal([RedPixel, GreenPixel, RedPixel], Row(animation.Frames[1]));
        Assert.Equal([RedPixel, Clear, BluePixel], Row(animation.Frames[2]));
    }

    [Fact]
    public void Decode_TransparentPixels_ShowTheFrameBelow()
    {
        var path = Write(Create(2, 1,
        [
            Fill(0, 0, 2, 1, Red),
            new Frame(0, 0, 2, 1, [White, Green], Transparent: White),
        ]));

        using var animation = Decode(path);

        Assert.Equal([RedPixel, GreenPixel], Row(animation.Frames[1]));
    }

    [Fact]
    public void Decode_ScalesToCoverTheTarget()
    {
        var path = Write(Create(8, 4, [Fill(0, 0, 8, 4, Red), Fill(0, 0, 8, 4, Blue)]));

        using var animation = Decode(path, new SKSizeI(4, 1));

        Assert.Equal(new SKSizeI(4, 2), animation.FrameSize);
        Assert.All(animation.Frames, f => Assert.Equal(new SKSizeI(4, 2), new SKSizeI(f.Bitmap.Width, f.Bitmap.Height)));
        Assert.Equal(BluePixel, animation.Frames[1][3, 1]);
    }

    [Fact]
    public void Decode_SingleFrame_IsOneFrame()
    {
        var path = Write(Create(1, 1, [Fill(0, 0, 1, 1, White)], loopCount: null));

        using var animation = Decode(path);

        Assert.Single(animation.Frames);
        Assert.Equal(WhitePixel, animation.Frames[0][0, 0]);
    }

    [Fact]
    public void Decode_TruncatedFile_PlaysTheWholeFrames()
    {
        var bytes = Create(2, 2, [Fill(0, 0, 2, 2, Red), Fill(0, 0, 2, 2, Green), Fill(0, 0, 2, 2, Blue)]);
        // Cut into the last frame's image data.
        var path = Write(bytes[..^6]);

        using var animation = Decode(path);

        Assert.InRange(animation.Frames.Count, 2, 3);
        Assert.Equal(GreenPixel, animation.Frames[1][0, 0]);
    }

    [Fact]
    public void Decode_NotAPicture_Throws()
    {
        var path = Write("this is not a picture"u8.ToArray());

        Assert.Throws<AnimatedImageException>(() => Decode(path));
    }

    [Fact]
    public void Decode_MissingFile_Throws()
    {
        Assert.Throws<AnimatedImageException>(() => Decode(tmp.Combine("missing.gif")));
    }

    [Fact]
    public void Decode_HeaderOnly_Throws()
    {
        var path = Write(Create(2, 2, [])[..^1]);

        Assert.Throws<AnimatedImageException>(() => Decode(path));
    }

    [Fact]
    public void Decode_OtherFormat_Throws()
    {
        using var bitmap = new SKBitmap(2, 2);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var path = Write(png.ToArray(), "still.png");

        var e = Assert.Throws<AnimatedImageException>(() => Decode(path));

        Assert.Contains("Png", e.Message);
    }

    [Fact]
    public void Decode_HugePicture_IsRefusedBeforeDecoding()
    {
        var path = Write(Create(5000, 5000, [Fill(0, 0, 1, 1, Red)]));

        var e = Assert.Throws<AnimatedImageException>(() => Decode(path));

        Assert.Contains("5000x5000", e.Message);
    }

    [Fact]
    public void Decode_LargestPicture_IsPlayed()
    {
        var path = Write(Create(2048, 2048, [Fill(0, 0, 1, 1, Red), Fill(0, 0, 1, 1, Blue)]));

        using var animation = Decode(path, new SKSizeI(272, 153));

        Assert.Equal(2, animation.Frames.Count);
        Assert.Equal(new SKSizeI(272, 272), animation.FrameSize);
    }

    [Theory]
    [InlineData(2049, 2048)]
    [InlineData(4096, 4096)]
    public void Decode_PictureOverTheLimit_IsRefused(int width, int height)
    {
        var path = Write(Create(width, height, [Fill(0, 0, 1, 1, Red)]));

        var e = Assert.Throws<AnimatedImageException>(() => Decode(path));

        Assert.Contains($"{width}x{height}", e.Message);
    }

    [Fact]
    public void Decode_ManyFrames_KeepsTheFirstMaxFrames()
    {
        var colours = new[] { Red, Green, Blue, White };
        var path = Write(Create(1, 1, Enumerable.Range(0, AnimatedImageDecoder.MaxFrames + 5).Select(i => Fill(0, 0, 1, 1, colours[i % 4]))));

        using var animation = Decode(path);

        Assert.Equal(AnimatedImageDecoder.MaxFrames, animation.Frames.Count);
        Assert.Equal(AnimatedImageDecoder.MaxFrames, animation.Durations.Count);
        Assert.Equal(WhitePixel, animation.Frames[^1][0, 0]);
    }

    [Fact]
    public void Decode_Cancelled_DisposesTheFramesMadeSoFar()
    {
        var path = Write(Create(1, 1, [Fill(0, 0, 1, 1, Red), Fill(0, 0, 1, 1, Green), Fill(0, 0, 1, 1, Blue)]));
        using var cts = new CancellationTokenSource();
        var made = new List<PixelFrame>();

        Assert.ThrowsAny<OperationCanceledException>(() => AnimatedImageDecoder.Decode(path, default, b =>
        {
            var frame = new PixelFrame(b);
            made.Add(frame);
            cts.Cancel();
            return frame;
        }, cts.Token));

        Assert.Single(made);
        Assert.True(made[0].Disposed);
    }

    [Fact]
    public void Dispose_DisposesEveryFrame()
    {
        var path = Write(Create(1, 1, [Fill(0, 0, 1, 1, Red), Fill(0, 0, 1, 1, Green)]));
        var animation = Decode(path);

        animation.Dispose();

        Assert.All(animation.Frames, f => Assert.True(f.Disposed));
    }

    [Theory]
    [InlineData(1920, 1080, 272, 153, 1, 272, 153)]
    [InlineData(272, 484, 272, 153, 1, 272, 484)]
    [InlineData(100, 50, 272, 153, 1, 100, 50)]
    [InlineData(1920, 1080, 544, 306, 1, 544, 306)]
    [InlineData(800, 600, 0, 0, 1, 800, 600)]
    public void FrameSize_CoversTheTargetWithoutGrowing(int sw, int sh, int tw, int th, int frames, int ew, int eh)
    {
        Assert.Equal(new SKSizeI(ew, eh), AnimatedImageDecoder.FrameSize(new SKSizeI(sw, sh), new SKSizeI(tw, th), frames));
    }

    [Fact]
    public void FrameSize_ShrinksToTheMemoryBudget()
    {
        // 100 frames of 200x100 take 8 000 000 bytes; a quarter of that halves each side.
        var size = AnimatedImageDecoder.FrameSize(new SKSizeI(200, 100), new SKSizeI(200, 100), 100, memoryBudget: 2_000_000);

        Assert.Equal(new SKSizeI(100, 50), size);
    }

    [FfmpegFact]
    public async Task Decode_ThePreviewTheVideoImporterMakes()
    {
        var video = tmp.Combine("clip.mp4");
        var result = await new ProcessRunner().RunAsync("ffmpeg",
            ["-nostdin", "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=duration=6:size=640x360:rate=30", "-pix_fmt", "yuv420p", video],
            CancellationToken.None);
        Assert.True(result.ExitCode == 0, "ffmpeg failed: " + result.StandardError);
        var preview = tmp.Combine(VideoImporter.PreviewFileName);
        result = await new ProcessRunner().RunAsync("ffmpeg", VideoImporter.PreviewArguments(video, preview, 0.6), CancellationToken.None);
        Assert.True(result.ExitCode == 0, "ffmpeg failed: " + result.StandardError);

        using var animation = Decode(preview, new SKSizeI(272, 153));

        Assert.Equal(new SKSizeI(272, 153), animation.FrameSize);
        Assert.Equal(VideoImporter.PreviewSeconds * VideoImporter.PreviewFrameRate, animation.Frames.Count);
        Assert.Equal(-1, animation.RepetitionCount);
        // 1/15 s in hundredths of a second: 6 or 7.
        Assert.All(animation.Durations, d => Assert.InRange(d.TotalMilliseconds, 60, 70));
    }

    private static SKColor[] Row(PixelFrame frame) => Enumerable.Range(0, frame.Bitmap.Width).Select(x => frame[x, 0]).ToArray();
}
