using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using SkiaSharp;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>What the render thread needs to draw a <see cref="BackgroundView"/>: sent whole on every change.</summary>
/// <param name="Scene">The prepared background, or null to draw nothing.</param>
/// <param name="Animating">Whether its backdrops' time runs.</param>
sealed record BackgroundState(BackgroundScene? Scene, bool Animating);

/// <summary>Asks the render thread to release a scene the view no longer shows (after the frames still using it).</summary>
sealed record ReleaseSceneMessage(BackgroundScene Scene);

/// <summary>
/// Draws a <see cref="BackgroundView"/> on Avalonia's render thread. Each layer's backdrop time is kept here and runs on
/// when the background is changed (a new colour does not restart it), each at its own backdrop's speed.
/// </summary>
sealed class BackgroundVisualHandler : CompositionCustomVisualHandler
{
    BackgroundState? _state;
    double[] _times = [];
    TimeSpan _lastFrame;
    bool _registered;

    public override void OnMessage(object message)
    {
        switch (message)
        {
            case BackgroundState state:
                Advance();
                _state = state;
                var layers = state.Scene?.Layers.Count ?? 0;
                if (_times.Length != layers)
                    Array.Resize(ref _times, layers);
                Invalidate();
                if (Runs(state))
                    RequestFrame();
                break;
            case ReleaseSceneMessage release:
                release.Scene.Dispose();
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
        if (_state is not { Scene: { Layers.Count: > 0 } scene })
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
            var area = new SKSize((float)size.X, (float)size.Y);
            if (scene.Opacity < 1 || scene.Filter is not null)
            {
                using var group = new SKPaint
                {
                    Color = SKColors.White.WithAlpha((byte)Math.Round(scene.Opacity * 255)),
                    ColorFilter = scene.Filter,
                };
                canvas.SaveLayer(group);
            }

            for (var i = 0; i < scene.Layers.Count; i++)
                scene.Layers[i].Draw(canvas, area, deviceWidth, _times[i], lease.GrContext);
        }
        finally
        {
            canvas.RestoreToCount(saved);
            FrameTimes.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    static bool Runs(BackgroundState state) => state.Animating && state.Scene is { IsMoving: true };

    // Moves each backdrop's time on by the time since the last step, at that backdrop's speed.
    void Advance()
    {
        var now = CompositionNow;
        if (_state is { Scene: { } scene } state && Runs(state) && _lastFrame != default)
        {
            var step = (now - _lastFrame).TotalSeconds;
            for (var i = 0; i < _times.Length && i < scene.Layers.Count; i++)
            {
                if (scene.Layers[i].Renderer is { IsMoving: true } renderer)
                    _times[i] = (_times[i] + (step * renderer.Backdrop.Speed)) % BackdropRenderer.TimeWrapSeconds;
            }
        }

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
