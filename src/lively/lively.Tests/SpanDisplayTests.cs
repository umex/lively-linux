using lively.Models;

namespace lively.Tests;

public class SpanDisplayTests
{
    /// <summary>Two 1440p displays side by side and a 1080p one to their right, centred vertically.</summary>
    internal static DisplayMonitor[] ThreeDisplays() =>
    [
        new() { Id = "DP-1", Make = "Dell", Model = "U2719D", X = 0, Y = 0, Width = 2560, Height = 1440, RefreshMilliHz = 59951, IsPrimary = true },
        new() { Id = "DP-3", X = 2560, Y = 0, Width = 2560, Height = 1440, RefreshMilliHz = 143912 },
        new() { Id = "DP-2", X = 5120, Y = 360, Width = 1920, Height = 1080, RefreshMilliHz = 60000 },
    ];

    [Fact]
    public void From_IsTheBoundingBox()
    {
        var displays = ThreeDisplays();

        var span = SpanDisplay.From(displays);

        Assert.Equal(DisplayMonitor.SpanId, span.Id);
        Assert.Equal("span", span.Id);
        Assert.Equal("All displays", span.Description);
        Assert.Equal((0, 0, 7040, 1440), (span.X, span.Y, span.Width, span.Height));
        Assert.Equal(1, span.Scale);
        Assert.Equal(143912, span.RefreshMilliHz);
        Assert.False(span.IsPrimary);
        Assert.Equal(string.Empty, span.Make);
        Assert.Equal(string.Empty, span.Model);
        Assert.Equal(["DP-1", "DP-3", "DP-2"], span.Displays.Select(d => d.Id));
        Assert.Equal("All displays (span, 7040x1440)", span.DisplayName);
    }

    [Fact]
    public void From_CopiesTheList()
    {
        var displays = ThreeDisplays().ToList();

        var span = SpanDisplay.From(displays);
        displays.RemoveAt(0);

        Assert.Equal(3, span.Displays.Count);
    }

    [Fact]
    public void From_NegativeOrigin()
    {
        var span = SpanDisplay.From(
        [
            new DisplayMonitor { Id = "HDMI-A-1", X = -1920, Y = -200, Width = 1920, Height = 1080 },
            new DisplayMonitor { Id = "DP-1", X = 0, Y = 0, Width = 2560, Height = 1440 },
        ]);

        Assert.Equal((-1920, -200, 4480, 1640), (span.X, span.Y, span.Width, span.Height));
    }

    [Fact]
    public void From_MixedScale_UsesLogicalSizes()
    {
        var span = SpanDisplay.From(
        [
            new DisplayMonitor { Id = "eDP-1", X = 0, Y = 0, Width = 3840, Height = 2160, Scale = 2 },
            new DisplayMonitor { Id = "DP-1", X = 1920, Y = 0, Width = 2560, Height = 1440 },
        ]);

        // The 4K display at scale 2 covers 1920x1080 logical pixels.
        Assert.Equal((0, 0, 4480, 1440), (span.X, span.Y, span.Width, span.Height));
        Assert.Equal(2, span.Scale);
    }

    [Fact]
    public void From_Empty_Throws()
    {
        Assert.Throws<ArgumentException>(() => SpanDisplay.From([]));
    }

    [Fact]
    public void IsIdenticalTo_ComparesTheSpannedDisplays()
    {
        var span = SpanDisplay.From(ThreeDisplays());

        Assert.True(span.IsIdenticalTo(SpanDisplay.From(ThreeDisplays())));

        var swapped = ThreeDisplays();
        (swapped[0], swapped[1]) = (swapped[1], swapped[0]);
        Assert.False(span.IsIdenticalTo(SpanDisplay.From(swapped)));

        var moved = ThreeDisplays();
        moved[2].Y = 0;
        Assert.False(span.IsIdenticalTo(SpanDisplay.From(moved)));

        var oneLess = ThreeDisplays()[..2];
        Assert.False(span.IsIdenticalTo(SpanDisplay.From(oneLess)));
    }

    [Fact]
    public void IsIdenticalTo_SameGeometryDifferentDisplay()
    {
        // Same bounding box and refresh rate (the largest), but DP-2 changed its refresh rate.
        var changed = ThreeDisplays();
        changed[2].RefreshMilliHz = 59940;
        var span = SpanDisplay.From(ThreeDisplays());
        var other = SpanDisplay.From(changed);

        Assert.True((span.X, span.Y, span.Width, span.Height, span.RefreshMilliHz) == (other.X, other.Y, other.Width, other.Height, other.RefreshMilliHz));
        Assert.False(span.IsIdenticalTo(other));
    }

    [Fact]
    public void IsIdenticalTo_PlainDisplayWithSpanId_IsNotASpan()
    {
        var span = SpanDisplay.From(ThreeDisplays());
        var plain = new DisplayMonitor
        {
            Id = span.Id, Description = span.Description, Make = span.Make, Model = span.Model, X = span.X, Y = span.Y,
            Width = span.Width, Height = span.Height, RefreshMilliHz = span.RefreshMilliHz, Scale = span.Scale,
        };

        Assert.False(span.IsIdenticalTo(plain));
        Assert.False(plain.IsIdenticalTo(span));
        Assert.Equal<DisplayMonitor>(plain, span);
        Assert.Equal(plain.GetHashCode(), span.GetHashCode());
    }
}
