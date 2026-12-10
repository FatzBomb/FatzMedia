using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace FatzMedia.Motion.Avalonia;

/// <summary>
/// Shows a Lottie animation (<c>.json</c> or <c>.lottie</c>). Its background is see-through, so placed above a video
/// surface (or anything else) in the same window it plays on top of it; used alone it is just the animation.
/// </summary>
/// <remarks>
/// <para>Set <see cref="Source"/> (and <see cref="TextSwaps"/> for words that change per play), or call
/// <see cref="LoadAsync"/>. Files are read on a background thread; the animation then runs on Avalonia's render thread,
/// so it keeps time while the UI thread is busy.</para>
/// <para>By default it plays once on load and holds its last picture (<see cref="AutoPlay"/>, <see cref="IsLooping"/>).
/// <see cref="Finished"/> tells when a play has ended.</para>
/// <para>The animation is released when the view leaves the window and read again when it comes back. An animation
/// loaded before the view is in a window starts its play when the view is shown; a view that is in the window but hidden
/// (<c>IsVisible</c> false) plays unseen, so set <see cref="AutoPlay"/> off there and call <see cref="Play"/> when it
/// is shown.</para>
/// </remarks>
public class MotionView : Control
{
    /// <summary>The animation file (<c>.json</c> or <c>.lottie</c>); null shows nothing.</summary>
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<MotionView, string?>(nameof(Source));

    /// <summary>Words to put into the animation's text layers, by layer name or <c>{placeholder}</c> (see <see cref="MotionText"/>).</summary>
    public static readonly StyledProperty<IReadOnlyDictionary<string, string>?> TextSwapsProperty =
        AvaloniaProperty.Register<MotionView, IReadOnlyDictionary<string, string>?>(nameof(TextSwaps));

    /// <summary>Whether the animation starts by itself once loaded. Default true.</summary>
    public static readonly StyledProperty<bool> AutoPlayProperty =
        AvaloniaProperty.Register<MotionView, bool>(nameof(AutoPlay), defaultValue: true);

    /// <summary>Whether the animation starts again at its end. Default false (it holds its last picture).</summary>
    public static readonly StyledProperty<bool> IsLoopingProperty =
        AvaloniaProperty.Register<MotionView, bool>(nameof(IsLooping));

    /// <summary>How the animation fills the view. Default <see cref="Stretch.Uniform"/>.</summary>
    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<MotionView, Stretch>(nameof(Stretch), defaultValue: Stretch.Uniform);

    /// <summary>The playback speed: 1 is normal, 0.5 half speed, 2 double. Not below 0.</summary>
    public static readonly StyledProperty<double> PlaybackRateProperty =
        AvaloniaProperty.Register<MotionView, double>(nameof(PlaybackRate), defaultValue: 1.0, validate: rate => rate >= 0 && double.IsFinite(rate));

    CompositionCustomVisual? _visual;
    TimeSpan _position;
    long _playStarted;
    int _generation;
    int _loadGeneration;
    int _loadInFlight;
    bool _settingSource;
    bool _attached;

    static MotionView()
    {
        AffectsMeasure<MotionView>(StretchProperty);
    }

    /// <summary>Raised on the UI thread when an animation has loaded (before it starts playing).</summary>
    public event EventHandler? AnimationLoaded;

    /// <summary>Raised on the UI thread when an animation could not be loaded; the view then shows nothing.</summary>
    public event EventHandler<MotionFailedEventArgs>? AnimationFailed;

    /// <summary>Raised on the UI thread when a play reaches the end (never while <see cref="IsLooping"/>).</summary>
    public event EventHandler? Finished;

    /// <inheritdoc cref="SourceProperty" />
    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <inheritdoc cref="TextSwapsProperty" />
    public IReadOnlyDictionary<string, string>? TextSwaps
    {
        get => GetValue(TextSwapsProperty);
        set => SetValue(TextSwapsProperty, value);
    }

    /// <inheritdoc cref="AutoPlayProperty" />
    public bool AutoPlay
    {
        get => GetValue(AutoPlayProperty);
        set => SetValue(AutoPlayProperty, value);
    }

    /// <inheritdoc cref="IsLoopingProperty" />
    public bool IsLooping
    {
        get => GetValue(IsLoopingProperty);
        set => SetValue(IsLoopingProperty, value);
    }

    /// <inheritdoc cref="StretchProperty" />
    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <inheritdoc cref="PlaybackRateProperty" />
    public double PlaybackRate
    {
        get => GetValue(PlaybackRateProperty);
        set => SetValue(PlaybackRateProperty, value);
    }

    /// <summary>Gets the loaded animation (its length and design size), or null.</summary>
    public MotionAnimation? Animation { get; private set; }

    /// <summary>Gets the length of one play, or zero when nothing is loaded.</summary>
    public TimeSpan Duration => Animation?.Duration ?? TimeSpan.Zero;

    /// <summary>Gets whether time is running.</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>Gets the current play position (estimated on the UI thread; the render thread keeps the exact time).</summary>
    public TimeSpan Position =>
        IsPlaying ? MotionClock.Position(_position, Stopwatch.GetElapsedTime(_playStarted), PlaybackRate, IsLooping, Duration, out _) : _position;

    /// <summary>
    /// Loads an animation file with this play's words, and starts it when <see cref="AutoPlay"/> is on. Also sets
    /// <see cref="Source"/> and <see cref="TextSwaps"/>. Completes when it is ready (or has failed: see
    /// <see cref="AnimationFailed"/>); a newer load replaces an older one still running.
    /// </summary>
    /// <param name="path">The animation file.</param>
    /// <param name="textSwaps">Words for this play; null for none.</param>
    /// <returns>True when this load is the one now shown.</returns>
    public Task<bool> LoadAsync(string path, IReadOnlyDictionary<string, string>? textSwaps = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Dispatcher.UIThread.VerifyAccess();
        _settingSource = true;
        try
        {
            TextSwaps = textSwaps;
            Source = path;
        }
        finally
        {
            _settingSource = false;
        }

        return ReloadAsync();
    }

    /// <summary>Starts or continues playing; at the end of a finished play it starts again from the beginning.</summary>
    public void Play()
    {
        if (Animation is null || IsPlaying)
            return;
        if (!IsLooping && _position >= Duration)
            _position = TimeSpan.Zero;
        IsPlaying = true;
        _playStarted = Stopwatch.GetTimestamp();
        Send(newGeneration: true);
    }

    /// <summary>Stops time where it is; <see cref="Play"/> continues from there.</summary>
    public void Pause()
    {
        if (!IsPlaying)
            return;
        _position = Position;
        IsPlaying = false;
        Send(newGeneration: true);
    }

    /// <summary>Stops and goes back to the first picture.</summary>
    public void Stop()
    {
        IsPlaying = false;
        _position = TimeSpan.Zero;
        Send(newGeneration: true);
    }

    /// <summary>Plays from the beginning.</summary>
    public void Replay()
    {
        Stop();
        Play();
    }

    /// <summary>Jumps to a time in the animation; playing or paused stays as it was.</summary>
    public void Seek(TimeSpan position)
    {
        _position = position < TimeSpan.Zero ? TimeSpan.Zero : position > Duration ? Duration : position;
        if (IsPlaying)
            _playStarted = Stopwatch.GetTimestamp();
        Send(newGeneration: true);
    }

    /// <summary>Releases the animation and shows nothing (<see cref="Source"/> is cleared).</summary>
    public void Unload()
    {
        _loadGeneration++;
        Show(null);
        SetCurrentValue(SourceProperty, null);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty || change.Property == TextSwapsProperty)
        {
            if (!_settingSource && _attached)
                _ = ReloadAsync();
        }
        else if (change.Property == IsLoopingProperty || change.Property == PlaybackRateProperty)
        {
            // Keep the picture where it is and carry on under the new rule.
            if (IsPlaying)
            {
                _position = change.Property == PlaybackRateProperty
                    ? MotionClock.Position(_position, Stopwatch.GetElapsedTime(_playStarted), (double)change.OldValue!, IsLooping, Duration, out _)
                    : MotionClock.Position(_position, Stopwatch.GetElapsedTime(_playStarted), PlaybackRate, (bool)change.OldValue!, Duration, out _);
                _playStarted = Stopwatch.GetTimestamp();
            }

            Send(newGeneration: true);
        }
        else if (change.Property == StretchProperty)
        {
            // The render thread restarts its clock from each state it receives: send the position reached so far.
            if (IsPlaying)
            {
                _position = Position;
                _playStarted = Stopwatch.GetTimestamp();
            }

            Send(newGeneration: false);
        }
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor is null)
            return;

        _visual = compositor.CreateCustomVisual(new MotionVisualHandler(OnRenderThreadEnded));
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, _visual);
        // An animation loaded before the view was shown starts its play now, when it can be seen.
        if (IsPlaying)
            _playStarted = Stopwatch.GetTimestamp();
        Send(newGeneration: true);

        // Not when a load for this Source is still running (LoadAsync before the view was shown): it shows when done.
        if (Animation is null && Source is not null && (_loadInFlight == 0 || _loadInFlight != _loadGeneration))
            _ = ReloadAsync();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _loadGeneration++;
        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
        Show(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _visual?.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize) =>
        Animation is null ? default : MotionLayout.Measure(Stretch, availableSize, new Size(Animation.Width, Animation.Height));

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize) =>
        Animation is null ? finalSize : MotionLayout.Measure(Stretch, finalSize, new Size(Animation.Width, Animation.Height));

    async Task<bool> ReloadAsync()
    {
        var load = ++_loadGeneration;
        var path = Source;
        var swaps = TextSwaps;
        if (string.IsNullOrWhiteSpace(path))
        {
            Show(null);
            return false;
        }

        MotionAnimation animation;
        _loadInFlight = load;
        try
        {
            animation = await MotionAnimation.LoadAsync(path, swaps);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (load != _loadGeneration)
                return false;
            Show(null);
            AnimationFailed?.Invoke(this, new MotionFailedEventArgs(path, ex));
            return false;
        }
        finally
        {
            if (_loadInFlight == load)
                _loadInFlight = 0;
        }

        // A newer load, an unload or leaving the window came first: this one is not wanted any more.
        if (load != _loadGeneration)
        {
            animation.Dispose();
            return false;
        }

        Show(animation);
        AnimationLoaded?.Invoke(this, EventArgs.Empty);
        if (AutoPlay && ReferenceEquals(Animation, animation))
            Play();
        return true;
    }

    // Replaces the animation (null for none) at its first picture, paused.
    void Show(MotionAnimation? animation)
    {
        var old = Animation;
        Animation = animation;
        IsPlaying = false;
        _position = TimeSpan.Zero;
        Send(newGeneration: true);
        InvalidateMeasure();

        if (old is null || ReferenceEquals(old, animation))
            return;
        // The render thread may still be drawing the old one: it releases it after the new state.
        if (_visual is not null)
            _visual.SendHandlerMessage(new ReleaseAnimationMessage(old));
        else
            old.Dispose();
    }

    void Send(bool newGeneration)
    {
        if (newGeneration)
            _generation++;
        _visual?.SendHandlerMessage(new MotionState(Animation, IsPlaying, _position, PlaybackRate, IsLooping, Stretch, _generation));
    }

    // Render thread: a play reached its end.
    void OnRenderThreadEnded(int generation) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || !IsPlaying)
                return;
            IsPlaying = false;
            _position = Duration;
            Finished?.Invoke(this, EventArgs.Empty);
        });
}
