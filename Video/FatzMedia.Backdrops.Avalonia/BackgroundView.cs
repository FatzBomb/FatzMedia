using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using FatzMedia.Backgrounds;

namespace FatzMedia.Backdrops.Avalonia;

/// <summary>
/// Shows a screen's <see cref="Background"/>, filling the control: a colour, a picture, a drawn backdrop or layers of them,
/// each with its colour controls. A video background shows nothing here: the app plays it with its FatzMedia.Video
/// player (see <see cref="Background.HasVideo"/>), with the same colour controls (FatzMedia.Backgrounds README).
/// </summary>
/// <remarks>
/// <para>Files are read and pictures decoded on a background thread; drawing runs on Avalonia's render thread, so a moving
/// backdrop keeps moving while the UI thread is busy. Changing the background (a colour control, a backdrop setting)
/// carries the backdrops on from the same moment.</para>
/// <para>A part that cannot be shown (a missing file, a picture it cannot read) is left out; <see cref="Problems"/> says
/// why.</para>
/// </remarks>
public class BackgroundView : Control
{
    /// <summary>The background shown; null shows nothing.</summary>
    public static readonly StyledProperty<Background?> BackgroundProperty =
        AvaloniaProperty.Register<BackgroundView, Background?>(nameof(Background));

    /// <summary>Whether its backdrops hold still where they are. Default false (they move).</summary>
    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<BackgroundView, bool>(nameof(IsPaused));

    CompositionCustomVisual? _visual;
    BackgroundScene? _scene;
    int _generation;

    /// <summary>Raised on the UI thread each time a background has been read and is being drawn (check <see cref="Problems"/>).</summary>
    public event EventHandler? BackgroundLoaded;

    /// <inheritdoc cref="BackgroundProperty" />
    public Background? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    /// <inheritdoc cref="IsPausedProperty" />
    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    /// <summary>
    /// Gets or sets how a file name the background gives is turned into the file to read (the app's theme or game folder
    /// for a name that is not a full path). Null reads names as they are. Set it before <see cref="Background"/>.
    /// </summary>
    public Func<string, string>? ResolvePath { get; set; }

    /// <summary>Gets what could not be shown of the background being drawn, in plain words; empty when all of it shows.</summary>
    public IReadOnlyList<string> Problems => _scene?.Problems ?? [];

    /// <summary>Gets the reading of the background last set; complete once it is being drawn (or the view is not in a window).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BackgroundProperty)
            Loading = LoadAsync();
        else if (change.Property == IsPausedProperty)
            Send();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        if (compositor is null)
            return;
        _visual = compositor.CreateCustomVisual(new BackgroundVisualHandler());
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, _visual);
        Loading = LoadAsync();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _generation++;   // a read still running is not wanted any more
        var visual = _visual;
        _visual = null;
        Show(null, visual);
        ElementComposition.SetElementChildVisual(this, null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _visual?.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
    }

    async Task LoadAsync()
    {
        var generation = ++_generation;
        if (_visual is null)
            return;
        if (Background is not { } background)
        {
            Show(null, _visual);
            return;
        }

        var resolve = ResolvePath ?? (name => name);
        BackgroundScene scene;
        try
        {
            scene = await Task.Run(() => BackgroundScene.Load(background, resolve)).ConfigureAwait(true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Anything the expected file problems did not cover (an app's ResolvePath, a picture Skia cannot take): show
            // nothing and say why, rather than leave the last background up with no word.
            scene = BackgroundScene.Failed($"\"{background.Source}\" cannot be shown: {e.Message}");
        }
        // A newer background came first, or the view left the window: this one is not wanted any more.
        if (generation != _generation || _visual is null)
        {
            scene.Dispose();
            return;
        }

        Show(scene, _visual);
        BackgroundLoaded?.Invoke(this, EventArgs.Empty);
    }

    // Hands the render thread a new scene (or none) and has it release the old one after.
    void Show(BackgroundScene? scene, CompositionCustomVisual? visual)
    {
        Dispatcher.UIThread.VerifyAccess();
        var old = _scene;
        _scene = scene;
        if (visual is null)
        {
            old?.Dispose();
            scene?.Dispose();
            _scene = null;
            return;
        }

        visual.SendHandlerMessage(new BackgroundState(scene, !IsPaused));
        if (old is not null)
            visual.SendHandlerMessage(new ReleaseSceneMessage(old));
    }

    void Send() => _visual?.SendHandlerMessage(new BackgroundState(_scene, !IsPaused));
}
