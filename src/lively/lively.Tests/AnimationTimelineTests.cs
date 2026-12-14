using lively.Helpers;

namespace lively.Tests;

public class AnimationTimelineTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    private static List<int> Play(AnimationTimeline timeline, int steps)
    {
        var shown = new List<int> { timeline.Frame };
        for (var i = 0; i < steps && timeline.Advance(); i++)
        {
            shown.Add(timeline.Frame);
        }
        return shown;
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(10, 100)]
    [InlineData(20, 20)]
    [InlineData(70, 70)]
    [InlineData(1000, 1000)]
    public void FrameDuration_ShortDurationsBecome100Ms(int stored, int expected)
    {
        Assert.Equal(Ms(expected), AnimationTimeline.FrameDuration(Ms(stored)));
    }

    [Fact]
    public void Duration_IsTheCurrentFramesDuration()
    {
        var timeline = new AnimationTimeline([Ms(50), Ms(0), Ms(200)], -1);

        Assert.Equal(Ms(50), timeline.Duration);
        timeline.Advance();
        Assert.Equal(Ms(100), timeline.Duration);
        timeline.Advance();
        Assert.Equal(Ms(200), timeline.Duration);
    }

    [Fact]
    public void Infinite_WrapsAround()
    {
        var timeline = new AnimationTimeline([Ms(50), Ms(50), Ms(50)], -1);

        Assert.Equal([0, 1, 2, 0, 1, 2, 0], Play(timeline, 6));
        Assert.False(timeline.IsFinished);
    }

    [Fact]
    public void NoRepetition_PlaysOnceAndStaysOnTheLastFrame()
    {
        var timeline = new AnimationTimeline([Ms(50), Ms(50), Ms(50)], 0);

        Assert.Equal([0, 1, 2], Play(timeline, 10));
        Assert.True(timeline.IsFinished);
        Assert.Equal(2, timeline.Frame);
        Assert.False(timeline.Advance());
        Assert.Equal(2, timeline.Frame);
    }

    [Fact]
    public void Repetitions_PlayThatManyMoreTimes()
    {
        var timeline = new AnimationTimeline([Ms(50), Ms(50)], 2);

        Assert.Equal([0, 1, 0, 1, 0, 1], Play(timeline, 10));
        Assert.True(timeline.IsFinished);
    }

    [Fact]
    public void SingleFrame_IsFinishedAtOnce()
    {
        var timeline = new AnimationTimeline([Ms(0)], -1);

        Assert.True(timeline.IsFinished);
        Assert.False(timeline.Advance());
        Assert.Equal(0, timeline.Frame);
    }

    [Fact]
    public void NoFrames_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AnimationTimeline([], -1));
    }
}
