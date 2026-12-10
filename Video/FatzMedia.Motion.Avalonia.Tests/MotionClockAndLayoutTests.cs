using Avalonia;
using Avalonia.Media;

namespace FatzMedia.Motion.Avalonia.Tests;

public sealed class MotionClockAndLayoutTests
{
    static readonly TimeSpan Two = TimeSpan.FromSeconds(2);

    [Fact]
    public void Playing_AdvancesByRate()
    {
        Assert.Equal(TimeSpan.FromSeconds(1.5), MotionClock.Position(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), 1, loop: false, Two, out var ended));
        Assert.False(ended);
        Assert.Equal(TimeSpan.FromSeconds(1), MotionClock.Position(TimeSpan.Zero, TimeSpan.FromSeconds(2), 0.5, loop: false, Two, out _));
        Assert.Equal(TimeSpan.FromSeconds(0.5), MotionClock.Position(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(9), 0, loop: false, Two, out _));
    }

    [Fact]
    public void AtTheEnd_APlayStopsThere()
    {
        Assert.Equal(Two, MotionClock.Position(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), 1, loop: false, Two, out var ended));
        Assert.True(ended);
    }

    [Fact]
    public void Looping_WrapsAround()
    {
        Assert.Equal(TimeSpan.FromSeconds(0.5), MotionClock.Position(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), 1, loop: true, Two, out var ended));
        Assert.False(ended);
    }

    [Fact]
    public void NoLength_StaysAtZero()
    {
        Assert.Equal(TimeSpan.Zero, MotionClock.Position(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 1, loop: false, TimeSpan.Zero, out var ended));
        Assert.False(ended);
    }

    [Fact]
    public void TheLastPicture_IsJustBeforeTheEnd()
    {
        Assert.Equal(TimeSpan.Zero, MotionAnimation.ClampTime(TimeSpan.FromSeconds(-1), Two));
        Assert.Equal(TimeSpan.FromSeconds(1), MotionAnimation.ClampTime(TimeSpan.FromSeconds(1), Two));
        Assert.Equal(Two - TimeSpan.FromMilliseconds(1), MotionAnimation.ClampTime(Two, Two));
        Assert.Equal(Two - TimeSpan.FromMilliseconds(1), MotionAnimation.ClampTime(TimeSpan.FromSeconds(9), Two));
    }

    [Fact]
    public void Uniform_FitsAndCentres()
    {
        var target = MotionLayout.Target(Stretch.Uniform, new Size(400, 400), new Size(200, 100));

        Assert.Equal(new Rect(0, 100, 400, 200), target);
    }

    [Fact]
    public void UniformToFill_CoversAndOverflows()
    {
        var target = MotionLayout.Target(Stretch.UniformToFill, new Size(400, 400), new Size(200, 100));

        Assert.Equal(new Rect(-200, 0, 800, 400), target);
    }

    [Fact]
    public void Fill_Stretches()
    {
        Assert.Equal(new Rect(0, 0, 300, 50), MotionLayout.Target(Stretch.Fill, new Size(300, 50), new Size(200, 100)));
        Assert.Equal(new Rect(50, -25, 200, 100), MotionLayout.Target(Stretch.None, new Size(300, 50), new Size(200, 100)));
    }

    [Fact]
    public void Measure_FitsTheSpace()
    {
        Assert.Equal(new Size(200, 100), MotionLayout.Measure(Stretch.Uniform, new Size(double.PositiveInfinity, double.PositiveInfinity), new Size(200, 100)));
        Assert.Equal(new Size(100, 50), MotionLayout.Measure(Stretch.Uniform, new Size(100, 100), new Size(200, 100)));
        Assert.Equal(default, MotionLayout.Measure(Stretch.Uniform, new Size(100, 100), default));
    }
}
