using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using SkiaSharp;

namespace FatzMedia.Motion.Avalonia;

/// <summary>What the render thread needs to draw a <see cref="MotionView"/>: sent whole on every change.</summary>
/// <param name="Animation">The animation, or null to draw nothing.</param>
/// <param name="Playing">Whether time runs.</param>
/// <param name="Position">The position when this state was sent (playing continues from here).</param>
/// <param name="Rate">The playback rate.</param>
/// <param name="Loop">Whether the animation wraps around at its end.</param>
/// <param name="Stretch">How the animation fills the control.</param>
/// <param name="Generation">Changes with every play, seek, stop and load, so a late "ended" from an older play is ignored.</param>
sealed record MotionState(MotionAnimation? Animation, bool Playing, TimeSpan Position, double Rate, bool Loop, Stretch Stretch, int Generation);

/// <summary>Asks the render thread to release an animation the view no longer shows (after the frames still using it).</summary>
sealed record ReleaseAnimationMessage(MotionAnimation Animation);

/// <summary>
/// Draws a <see cref="MotionView"/> on Avalonia's render thread: the animation keeps its own time there, so it stays
/// smooth while the UI thread is busy. Draws only the animation, so whatever is behind it (video, a picture) shows
/// through.
/// </summary>
sealed class MotionVisualHandler(Action<int> ended) : CompositionCustomVisualHandler
{
    MotionState? _state;
    TimeSpan _stateTime;
    bool _registered;

    public override void OnMessage(object message)
    {
        switch (message)
        {
            case MotionState state:
                _state = state;
                _stateTime = CompositionNow;
                Invalidate();
                if (state.Playing)
                    RequestFrame();
                break;
            case ReleaseAnimationMessage release:
                release.Animation.Dispose();
                break;
        }
    }

    public override void OnAnimationFrameUpdate()
    {
        _registered = false;
        if (_state is not { Playing: true, Animation: { } animation } state)
            return;

        Invalidate();
        MotionClock.Position(state.Position, CompositionNow - _stateTime, state.Rate, state.Loop, animation.Duration, out var hasEnded);
        if (hasEnded)
        {
            // Hold the last picture; the view hears about it on the UI thread.
            _state = state with { Playing = false, Position = animation.Duration };
            ended(state.Generation);
            return;
        }

        RequestFrame();
    }

    public override void OnRender(ImmediateDrawingContext context)
    {
        if (_state is not { Animation: { } animation } state)
            return;
        if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
            return;

        var size = EffectiveSize;
        if (size.X <= 0 || size.Y <= 0 || animation.Width <= 0 || animation.Height <= 0)
            return;

        var time = state.Playing
            ? MotionClock.Position(state.Position, CompositionNow - _stateTime, state.Rate, state.Loop, animation.Duration, out _)
            : state.Position;
        var target = MotionLayout.Target(state.Stretch, new Size(size.X, size.Y), new Size(animation.Width, animation.Height));

        using var lease = leaseFeature.Lease();
        var canvas = lease.SkCanvas;
        var saved = canvas.Save();
        try
        {
            canvas.ClipRect(new SKRect(0, 0, (float)size.X, (float)size.Y));
            // Skia drawing through the lease does not get the opacity of the parents (a screen fading out): apply it.
            if (lease.CurrentOpacity < 1)
            {
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(lease.CurrentOpacity, 0, 1) * 255)) };
                canvas.SaveLayer(paint);
            }

            animation.Render(canvas, new SKRect((float)target.X, (float)target.Y, (float)target.Right, (float)target.Bottom), time);
        }
        finally
        {
            canvas.RestoreToCount(saved);
        }
    }

    void RequestFrame()
    {
        if (_registered)
            return;
        _registered = true;
        RegisterForNextAnimationFrameUpdate();
    }
}
