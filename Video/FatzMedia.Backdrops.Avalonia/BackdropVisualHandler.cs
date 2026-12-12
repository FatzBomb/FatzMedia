using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using SkiaSharp;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>What the render thread needs to draw a <see cref="BackdropView"/>: sent whole on every change.</summary>
/// <param name="Renderer">The prepared backdrop, or null to draw nothing.</param>
/// <param name="Animating">Whether its time runs.</param>
sealed record BackdropState(BackdropRenderer? Renderer, bool Animating);

/// <summary>Asks the render thread to release a renderer the view no longer shows (after the frames still using it).</summary>
sealed record ReleaseRendererMessage(BackdropRenderer Renderer);

/// <summary>
/// Draws a <see cref="BackdropView"/> on Avalonia's render thread, so it stays smooth while the UI thread is busy. The
/// backdrop's time is kept here and runs on across changes (a new colour or speed does not restart the picture); the
/// speed scales each frame's step, so changing it never jumps.
/// </summary>
sealed class BackdropVisualHandler : CompositionCustomVisualHandler
{
    BackdropState? _state;
    double _time;
    TimeSpan _lastFrame;
    bool _registered;

    public override void OnMessage(object message)
    {
        switch (message)
        {
            case BackdropState state:
                Advance();
                _state = state;
                Invalidate();
                if (Runs(state))
                    RequestFrame();
                break;
            case ReleaseRendererMessage release:
                release.Renderer.Dispose();
                break;
        }
    }

    public override void OnAnimationFrameUpdate()
    {
        _registered = false;
        if (_state is not { } state || !Runs(state))
            return;
        Invalidate();
        RequestFrame();
    }

    public override void OnRender(ImmediateDrawingContext context)
    {
        if (_state is not { Renderer: { } renderer })
            return;
        if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
            return;
        var size = EffectiveSize;
        if (size.X <= 0 || size.Y <= 0)
            return;

        Advance();
        var started = Stopwatch.GetTimestamp();
        using var lease = leaseFeature.Lease();
        var canvas = lease.SkCanvas;
        var saved = canvas.Save();
        try
        {
            canvas.ClipRect(new SKRect(0, 0, (float)size.X, (float)size.Y));
            // Skia drawing through the lease does not get the opacity of the parents (a screen fading out): apply it.
            if (lease.CurrentOpacity < 1)
            {
                using var fade = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(Math.Clamp(lease.CurrentOpacity, 0, 1) * 255)) };
                canvas.SaveLayer(fade);
            }

            var matrix = canvas.TotalMatrix;
            var deviceWidth = size.X * Math.Sqrt(((double)matrix.ScaleX * matrix.ScaleX) + ((double)matrix.SkewY * matrix.SkewY));
            renderer.Render(canvas, new SKSize((float)size.X, (float)size.Y), deviceWidth, _time, lease.GrContext);
        }
        finally
        {
            canvas.RestoreToCount(saved);
            FrameTimes.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    static bool Runs(BackdropState state) => state.Animating && state.Renderer is { IsMoving: true };

    // Moves the backdrop's time on by the time since the last step, at the speed of the backdrop then shown.
    void Advance()
    {
        var now = CompositionNow;
        if (_state is { } state && Runs(state) && _lastFrame != default)
            _time = (_time + ((now - _lastFrame).TotalSeconds * state.Renderer!.Backdrop.Speed)) % BackdropRenderer.TimeWrapSeconds;
        _lastFrame = now;
    }

    void RequestFrame()
    {
        if (_registered)
            return;
        _registered = true;
        RegisterForNextAnimationFrameUpdate();
    }
}

/// <summary>Each frame's processor time, for an app's performance log (<see cref="BackdropView.MeterName"/>); free while nobody listens.</summary>
static class FrameTimes
{
    static readonly System.Diagnostics.Metrics.Histogram<double> Milliseconds =
        new System.Diagnostics.Metrics.Meter(BackdropView.MeterName).CreateHistogram<double>(BackdropView.FrameTimeInstrument, "ms", "Processor time of one drawn background frame");

    /// <summary>Records one frame.</summary>
    /// <param name="milliseconds">Its processor time.</param>
    public static void Record(double milliseconds) => Milliseconds.Record(milliseconds);
}
