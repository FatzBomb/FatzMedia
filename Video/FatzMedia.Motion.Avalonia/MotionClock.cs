namespace FatzMedia.Motion.Avalonia;

/// <summary>Where a playing animation is: the one rule both the UI thread and the render thread use.</summary>
static class MotionClock
{
    /// <summary>The play position after <paramref name="elapsed"/> of playing from <paramref name="start"/>.</summary>
    /// <param name="start">The position playing started from.</param>
    /// <param name="elapsed">The wall-clock time since then.</param>
    /// <param name="rate">The playback rate (1 = normal speed).</param>
    /// <param name="loop">Whether the animation wraps around at its end.</param>
    /// <param name="duration">The animation's length.</param>
    /// <param name="ended">True when a non-looping play has reached its end (the position is then the end).</param>
    public static TimeSpan Position(TimeSpan start, TimeSpan elapsed, double rate, bool loop, TimeSpan duration, out bool ended)
    {
        ended = false;
        if (duration <= TimeSpan.Zero)
            return TimeSpan.Zero;

        // In ticks as a double: a large rate times a long play must not overflow TimeSpan (an exception on the render thread).
        var advanced = elapsed > TimeSpan.Zero && rate > 0 && double.IsFinite(rate) ? Math.Round(elapsed.Ticks * rate) : 0;
        var raw = start.Ticks + advanced;
        if (raw < 0)
            return TimeSpan.Zero;
        if (loop)
            return TimeSpan.FromTicks((long)(raw % duration.Ticks));
        if (raw < duration.Ticks)
            return TimeSpan.FromTicks((long)raw);

        ended = true;
        return duration;
    }
}
