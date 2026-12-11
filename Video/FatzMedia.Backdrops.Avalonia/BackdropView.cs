using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// Shows a drawn backdrop, filling the control: set <see cref="Source"/> to a <c>.backdrop</c> file, or
/// <see cref="Backdrop"/> to one in memory (an editor's live preview). It is opaque wherever the backdrop is, so put it
/// where a looping background video would go.
/// </summary>
/// <remarks>
/// <para>Files are read on a background thread; the backdrop then runs on Avalonia's render thread, so it keeps moving
/// while the UI thread is busy. Changing <see cref="Backdrop"/> (a colour, the speed) carries on from the same moment
/// rather than starting again.</para>
/// <para>A backdrop that cannot be drawn as made (its shader does not compile, or its settings do not fit it) shows as
/// its first colour; <see cref="Problems"/> says why.</para>
/// </remarks>
public class BackdropView : Control
{
    /// <summary>The <see cref="System.Diagnostics.Metrics.Meter"/> every view reports its frame times to.</summary>
    public const string MeterName = "FatzMedia.Backdrops";

    /// <summary>The histogram (milliseconds of processor time per frame drawn) on <see cref="MeterName"/>.</summary>
    public const string FrameTimeInstrument = "backdrop.ms";

    /// <summary>The backdrop file (<c>.backdrop</c>); null leaves <see cref="Backdrop"/> as it is.</summary>
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<BackdropView, string?>(nameof(Source));

    /// <summary>The backdrop shown; null shows nothing. Set by loading <see cref="Source"/>, or directly.</summary>
    public static readonly StyledProperty<Backdrop?> BackdropProperty =
        AvaloniaProperty.Register<BackdropView, Backdrop?>(nameof(Backdrop));

    /// <summary>Whether the backdrop holds still where it is. Default false (it moves).</summary>
    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<BackdropView, bool>(nameof(IsPaused));

    CompositionCustomVisual? _visual;
    int _loadGeneration;
    Task<bool>? _pending;

    /// <summary>Raised on the UI thread when <see cref="Source"/> has loaded.</summary>
    public event EventHandler? BackdropLoaded;

    /// <summary>Raised on the UI thread when <see cref="Source"/> could not be loaded; the view then shows nothing.</summary>
    public event EventHandler<BackdropFailedEventArgs>? BackdropFailed;

    /// <inheritdoc cref="SourceProperty" />
    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <inheritdoc cref="BackdropProperty" />
    public Backdrop? Backdrop
    {
        get => GetValue(BackdropProperty);
        set => SetValue(BackdropProperty, value);
    }

    /// <inheritdoc cref="IsPausedProperty" />
    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    /// <summary>Gets the prepared backdrop being drawn, or null (nothing shown, or the view is not in a window).</summary>
    public BackdropRenderer? Renderer { get; private set; }

    /// <summary>Gets why the backdrop shown cannot be drawn as made; empty when it can (or nothing is shown).</summary>
    public IReadOnlyList<string> Problems => Renderer?.Problems ?? [];

    /// <summary>
    /// Loads a backdrop file and shows it. Also sets <see cref="Source"/>. Completes when it is shown (or has failed: see
    /// <see cref="BackdropFailed"/>); a newer load replaces an older one still running.
    /// </summary>
    /// <param name="path">The backdrop file.</param>
    /// <returns>True when this load is the one now shown.</returns>
    public Task<bool> LoadAsync(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Dispatcher.UIThread.VerifyAccess();
        if (Source == path)
            return ReloadAsync();
        Source = path;   // starts the load (OnPropertyChanged)
        return _pending ?? Task.FromResult(false);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
        {
            _pending = ReloadAsync();
        }
        else if (change.Property == BackdropProperty)
        {
            Prepare();
        }
        else if (change.Property == IsPausedProperty)
        {
            Send();
        }
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor is null)
            return;

        _visual = compositor.CreateCustomVisual(new BackdropVisualHandler());
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, _visual);
        Prepare();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        var visual = _visual;
        _visual = null;
        var renderer = Renderer;
        Renderer = null;
        // Stop the render thread using the renderer first, then release it (a draw in between would rebuild its picture).
        visual?.SendHandlerMessage(new BackdropState(null, false));
        if (visual is not null && renderer is not null)
            visual.SendHandlerMessage(new ReleaseRendererMessage(renderer));
        else
            renderer?.Dispose();
        ElementComposition.SetElementChildVisual(this, null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _visual?.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
    }

    async Task<bool> ReloadAsync()
    {
        var load = ++_loadGeneration;
        var path = Source;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        Backdrop backdrop;
        try
        {
            backdrop = await BackdropFile.LoadAsync(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (load != _loadGeneration)
                return false;
            SetCurrentValue(BackdropProperty, null);
            BackdropFailed?.Invoke(this, new BackdropFailedEventArgs(path, ex));
            return false;
        }

        // A newer load came first: this one is not wanted any more.
        if (load != _loadGeneration)
            return false;
        SetCurrentValue(BackdropProperty, backdrop);
        BackdropLoaded?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // Makes the renderer for the backdrop now set (only while in a window) and hands it to the render thread.
    void Prepare()
    {
        if (_visual is null)
            return;
        var old = Renderer;
        Renderer = Backdrop is { } backdrop ? new BackdropRenderer(backdrop) : null;
        Send();
        // The render thread may still be drawing the old one: it releases it after the new state.
        if (old is not null)
            _visual.SendHandlerMessage(new ReleaseRendererMessage(old));
    }

    void Send() => _visual?.SendHandlerMessage(new BackdropState(Renderer, !IsPaused));
}
