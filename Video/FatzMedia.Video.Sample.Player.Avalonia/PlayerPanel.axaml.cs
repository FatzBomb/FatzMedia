using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FatzMedia.Motion.Avalonia;
using FatzMedia.Video.Avalonia;
using FatzMedia.Video.Core.Files;
using FatzMedia.Video.Sample.Player.Shared;
using FatzMedia.Video.Sample.Player.Shared.Hosting;
using FatzMedia.Video.Sample.Player.Shared.Presentation;
using FatzMedia.Video.Sample.Player.Shared.ViewModels;

namespace FatzMedia.Video.Sample.Player.Avalonia;

/// <summary>
/// One independent player: a shared <see cref="PlayerViewModel"/> (its own engine, transport,
/// effects, flyouts and log, bound in XAML) over this panel's <c>MediaSurface</c>. The code-behind
/// keeps only view behaviour: the seek slider's drag, the second screen, full screen, file drops
/// and the surface's presentation path. The full-screen chrome rule, the stats line and the
/// second-screen placement are shared with the other players (Player.Shared, Stage 046A slice 3).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Released by DisposeAsync, which the host awaits on close; the view is not IDisposable.")]
public partial class PlayerPanel : UserControl, IPlayerSlot
{
    readonly int _index;
    readonly bool _atStartup;
    readonly FullScreenChromeController _chrome;
    bool _isDragging;
    // Until the Frame button is used the surface fills the space, and the player draws its own bars.
    bool _frameUsed;
    bool _isUpdatingSeek;
    bool _isUpdatingSecondScreen;
    SecondaryPresentationWindow? _secondScreen;
    bool _disposed;

    // Designer/XAML loader constructor.
    public PlayerPanel()
        : this(1, atStartup: false, new RendererOption(RendererKind.Software, true, string.Empty), [], new PlayerStartupOptions(), [])
    {
    }

    /// <param name="index">The player's number, starting at 1: names the panel and decides which player gets the second screen.</param>
    /// <param name="atStartup">
    /// Whether this panel is part of the window's first build: only then does player 1 open the
    /// <c>--second-screen=</c> screen (rebuilt players start empty, as in the WPF and WinForms players).
    /// </param>
    /// <param name="renderer">The renderer picked in the toolbar for this player's engine.</param>
    /// <param name="nativePaths">The folders searched for the native libraries.</param>
    /// <param name="options">The command-line options this player starts with.</param>
    /// <param name="startupWarnings">Lines logged as warnings before the engine starts (the first build's command-line problems).</param>
    internal PlayerPanel(int index, bool atStartup, RendererOption renderer, IReadOnlyList<string> nativePaths, PlayerStartupOptions options, IReadOnlyList<string> startupWarnings)
    {
        _index = index;
        _atStartup = atStartup;
        InitializeComponent();
        // The web view keeps its sign-in in the test players' own profile folder (--web-profile= picks another).
        WebView.UserDataFolder = options.ResolvedWebProfileFolder;
        // A click on the picture makes this the focused player, so F11 shows this one (ENG-044).
        Focusable = true;

        var shell = new AvaloniaPlayerShell(this);
        ViewModel = new PlayerViewModel(
            options,
            new PlayerHost(AvaloniaPlayerDispatcher.Instance, new AvaloniaPlayerEngineFactory(renderer, nativePaths, Label, startupWarnings), shell, shell, App.LogFilePath, new AvaloniaPlayerWebView(WebView)))
        {
            Label = Label,
            // The log is the most used flyout here (several players side by side): open at start.
            ActiveFlyout = PlayerFlyout.Log,
        };
        DataContext = ViewModel;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        // A drag scrubs: pressed begins it, every move seeks, released ends it. A key steps once.
        SeekSlider.AddHandler(PointerPressedEvent, OnSeekPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, OnSeekReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        SeekSlider.PointerCaptureLost += OnSeekCaptureLost;
        SeekSlider.ValueChanged += OnSeekValueChanged;

        Surface.AutoHide = StartupOptions.Current.AutoHideSurfaces;
        Surface.PresentationPathChanged += OnPresentationPathChanged;
        Surface.Tapped += OnSurfaceTapped;
        Surface.DoubleTapped += OnSurfaceDoubleTapped;
        SecondScreenBox.IsCheckedChanged += OnSecondScreenChanged;
        FullScreenButton.Click += OnFullScreenClick;
        MotionOpenButton.Click += OnMotionOpenClick;
        // Tunnel: the text box sees Enter first otherwise.
        MotionSwapsBox.AddHandler(KeyDownEvent, OnMotionSwapsKeyDown, RoutingStrategies.Tunnel);
        MotionLoopButton.IsCheckedChanged += (_, _) => Motion.IsLooping = MotionLoopButton.IsChecked == true;
        MotionReplayButton.Click += (_, _) => Motion.Replay();
        MotionClearButton.Click += (_, _) =>
        {
            Motion.Unload();
            MotionInfo.Text = string.Empty;
        };
        BackdropButton.IsCheckedChanged += (_, _) => ApplyBackdrop();
        Backdrop.BackdropFailed += (_, e) => ViewModel.AddLogEntry(MediaDiagnosticLevel.Warning, "Backdrop", $"Could not show {e.Source}: {e.Error.Message}");
        if (StartupOptions.Backdrop.File is { } pictureFile && FileTypes.IsImage(pictureFile))
            BackdropPicture.Source = new Bitmap(pictureFile);
        else if (StartupOptions.Backdrop.File is { } backdropFile)
            Backdrop.Source = backdropFile;
        else
            Backdrop.Backdrop = DemoBackdrop.Create();
        BackdropButton.IsChecked = StartupOptions.Backdrop.Show;
        FrameButton.IsCheckedChanged += (_, _) => ApplyFrame();
        SurfaceHost.SizeChanged += (_, _) => ApplyFrame();
        FrameButton.IsChecked = StartupOptions.Frame is not DemoFrame.Off;
        if (StartupOptions.Frame is DemoFrame.Cycle)
            DispatcherTimer.Run(CycleFrame, TimeSpan.FromSeconds(1.5));
        Motion.AnimationLoaded += (_, _) => MotionInfo.Text = DescribeMotion(Motion.Animation);
        Motion.AnimationFailed += (_, e) => MotionInfo.Text = $"Could not play {Path.GetFileName(e.Source)}: {e.Error.Message}";
        // The player owns full screen and the second screen: a double-click on the YouTube video (Windows) asks for the
        // player's own full screen (as for a normal video), and the second-screen box moves the one web view.
        WebView.DoubleClickTogglesFullScreen = false;
        WebView.DoubleClicked += (_, _) =>
        {
            if (WebView.IsFullScreen)
                WebView.ExitFullScreen();
            else
                FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
        };
        WebView.FullScreenChanged += (_, _) => SetSecondScreenBox(_secondScreen is not null || WebView.IsFullScreen);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        PointerMoved += OnPanelPointerMoved;
        // Keep the controls while a flyout is open, a drag is on or the pointer is on them.
        _chrome = new FullScreenChromeController(
            AvaloniaPlayerDispatcher.Instance,
            ShowChrome,
            () => ViewModel.ActiveFlyout != PlayerFlyout.None || _isDragging || IsPointerOverChrome());
    }

    /// <summary>Gets this player's view model.</summary>
    public PlayerViewModel ViewModel { get; }

    /// <summary>Raised when the user asks for full screen (double-click, button); the window owns the layout.</summary>
    public event EventHandler? FullScreenToggleRequested;

    /// <inheritdoc />
    public event EventHandler? RendererDeviceLost
    {
        add => ViewModel.RendererDeviceLost += value;
        remove => ViewModel.RendererDeviceLost -= value;
    }

    string Label => $"P{_index}";

    /// <summary>Creates the engine and loads the startup media; then, in the first build, opens player 1's second screen when <c>--second-screen=</c> asked.</summary>
    public async Task InitializeAsync()
    {
        await ViewModel.StartAsync();

        // --second-screen=<n> opens player 1's second screen at startup.
        if (StartupOptions.Current.OpensSecondScreenAtStartup(_index, _atStartup) && ViewModel.Player is not null && !_disposed)
            SecondScreenBox.IsChecked = true;

        if (_atStartup && _index == 1 && ViewModel.Player is { } player && !_disposed)
            StartupOptions.UiStall?.Start(player);
    }

    public async Task DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _chrome.Dispose();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        CloseSecondScreen();
        // The surface lets go of the engine before it is disposed.
        Surface.Player = null;
        // Dispose waits for admitted media operations: the view model does it off the UI thread.
        await ViewModel.DisposeAsync();
        await WebView.DisposeAsync();
    }

    public void UpdateStatus(ProcessSample process)
    {
        // The next item can have another shape.
        ApplyFrame();
        var size = Surface.AttachedPixelSize;
        var surface = PlayerStatsLine.DescribeSurface(size.Width, size.Height, Surface.PresentationPath, Surface.IsPresentationSuspended);
        ViewModel.UpdateStats(process, PlayerStatsLine.WithSecondScreen(surface, DescribeSecondScreen()));
    }

    /// <summary>Enters or leaves full screen: only the picture, with the controls shown while the pointer moves.</summary>
    public void SetFullScreen(bool fullScreen)
    {
        ViewModel.CloseFlyout();
        Frame.Margin = fullScreen ? default : new Thickness(2);
        Frame.Padding = fullScreen ? default : new Thickness(6);
        Frame.BorderThickness = fullScreen ? default : new Thickness(1);
        if (fullScreen)
            _chrome.Enter();
        else
            _chrome.Exit();
    }

    /// <summary>Gets whether a flyout is open (Escape closes it).</summary>
    public bool HasOpenFlyout => ViewModel.ActiveFlyout != PlayerFlyout.None;

    /// <summary>Escape: closes the open flyout first; returns whether it did.</summary>
    public bool CloseFlyout()
    {
        if (ViewModel.ActiveFlyout == PlayerFlyout.None)
            return false;

        ViewModel.CloseFlyout();
        return true;
    }

    void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.SeekPositionSeconds):
            case nameof(PlayerViewModel.DurationSeconds):
                UpdateSeekSlider();
                break;
            case nameof(PlayerViewModel.Player):
                ApplyBackdrop();
                break;
        }
    }

    /// <summary>Shows the moving background and makes the player's own background see-through, or puts both back.</summary>
    void ApplyBackdrop()
    {
        var show = BackdropButton.IsChecked == true;
        var picture = BackdropPicture.Source is not null;
        Backdrop.IsVisible = show && !picture;
        BackdropPicture.IsVisible = show && picture;
        // The surface paints its own (black) background under the picture: it has to go too.
        Surface.Background = show ? null : Brushes.Black;
        ViewModel.Player?.TransparentBackground = show;
    }

    /// <summary>
    /// Frames the picture (two thirds of the space), or lets it grow back. The box keeps the video's own shape at both
    /// ends, so also in between: a frame drawn for the previous size is then only scaled, never squeezed.
    /// </summary>
    void ApplyFrame()
    {
        const double Share = 2.0 / 3;
        const double Edge = 6;
        var host = SurfaceHost.Bounds.Size;
        var framed = FrameButton.IsChecked == true;
        _frameUsed |= framed;
        if (!_frameUsed || host.Width <= 0 || host.Height <= 0)
            return;

        var edge = framed ? Edge : 0;
        var box = framed ? host * Share : host;
        if (ViewModel.Player is PlayerCore player && player.TryGetVideoSize(out var width, out var height))
            box = new Size(width, height) * Math.Min(box.Width / width, box.Height / height);
        PictureFrame.BorderThickness = new Thickness(edge);
        PictureFrame.Margin = new Thickness(
            Math.Max(0, ((host.Width - box.Width) / 2) - edge),
            Math.Max(0, ((host.Height - box.Height) / 2) - edge));
    }

    bool CycleFrame()
    {
        FrameButton.IsChecked = FrameButton.IsChecked != true;
        return !_disposed;
    }

    void UpdateSeekSlider()
    {
        _isUpdatingSeek = true;
        try
        {
            SeekSlider.Maximum = Math.Max(ViewModel.DurationSeconds, 1);
            if (!_isDragging)
                SeekSlider.Value = Math.Clamp(ViewModel.SeekPositionSeconds, 0, SeekSlider.Maximum);
        }
        finally
        {
            _isUpdatingSeek = false;
        }
    }

    void OnSeekPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDragging || !ViewModel.CanSeek)
            return;

        _isDragging = true;
        ViewModel.BeginSeekPreview();
    }

    void OnSeekReleased(object? sender, PointerReleasedEventArgs e) => EndDrag(cancelled: false);

    void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e) => EndDrag(cancelled: true);

    void EndDrag(bool cancelled)
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        if (cancelled)
            ViewModel.CancelSeekPreview();
        else
            ViewModel.EndSeekPreview();
    }

    void OnSeekValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingSeek)
            return;

        // The pointer moved the thumb (a drag seek), or a key stepped it (one seek).
        if (_isDragging)
            ViewModel.SeekPositionSeconds = e.NewValue;
        else
            ViewModel.SeekTo(e.NewValue);
    }

    // A click on the picture closes the open flyout, as in the WPF player.
    void OnSurfaceTapped(object? sender, TappedEventArgs e)
    {
        _ = Focus();
        ViewModel.CloseFlyout();
    }

    void OnSurfaceDoubleTapped(object? sender, TappedEventArgs e)
    {
        FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    void OnFullScreenClick(object? sender, RoutedEventArgs e) => FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);

    async void OnMotionOpenClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open a Lottie animation",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Lottie animation") { Patterns = ["*.json", "*.lottie"] }, FilePickerFileTypes.All],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            await LoadMotionAsync(path);
    }

    async void OnMotionSwapsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Motion.Source is not { } path)
            return;
        e.Handled = true;
        await LoadMotionAsync(path);
    }

    // Failures show in MotionInfo (AnimationFailed); LoadAsync never throws for a bad file.
    Task<bool> LoadMotionAsync(string path)
    {
        MotionInfo.Text = $"Loading {Path.GetFileName(path)}...";
        return Motion.LoadAsync(path, MotionText.ParsePairs(MotionSwapsBox.Text));
    }

    static string DescribeMotion(MotionAnimation? animation)
    {
        if (animation is null)
            return string.Empty;
        var keys = animation.TextKeys.Count == 0 ? "no text keys" : "text keys: " + string.Join(", ", animation.TextKeys);
        return $"{Path.GetFileName(animation.SourcePath)}: {animation.Duration.TotalSeconds:0.##} s, {animation.Width:0}x{animation.Height:0}, {keys}";
    }

    void OnPanelPointerMoved(object? sender, PointerEventArgs e)
    {
        // Window coordinates: the same for every element of this panel.
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            var position = e.GetPosition(topLevel);
            _chrome.PointerMoved(position.X, position.Y);
        }
    }

    bool IsPointerOverChrome() =>
        TopBar.IsPointerOver || MotionRow.IsPointerOver || SeekRow.IsPointerOver || TransportRow.IsPointerOver || FlyoutHost.IsPointerOver;

    void ShowChrome(bool visible)
    {
        TopBar.IsVisible = visible;
        MotionRow.IsVisible = visible;
        SeekRow.IsVisible = visible;
        TransportRow.IsVisible = visible;
        FlyoutHost.IsVisible = visible;
        StatusLine.IsVisible = visible;
        StatsText.IsVisible = visible;
        Cursor = visible ? Cursor.Default : new Cursor(StandardCursorType.None);
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) && ViewModel.CanOpen ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.DataTransfer.TryGetFiles() is not { Length: > 0 } items || items[0].TryGetLocalPath() is not { } path)
            return;

        // LoadMediaAsync reports a failure in the status line and never throws.
        await ViewModel.LoadMediaAsync(path);
    }

    // Raised on the UI thread. The surface also raises an Info diagnostic for every MediaSurface.
    void OnPresentationPathChanged(object? sender, EventArgs e)
    {
        if (Surface.PresentationPath != MediaSurfacePresentationPath.None)
        {
            ViewModel.AddLogEntry(
                MediaDiagnosticLevel.Info,
                "Surface",
                $"{Label} presents via {MediaSurfacePresentationPathText.Describe(Surface.PresentationPath)}{(Surface.PresentationPathReason is { } reason ? $" ({reason})" : string.Empty)}");
        }
    }

    string? DescribeSecondScreen()
    {
        if (_secondScreen?.Surface is not { } surface)
            return null;

        var size = surface.AttachedPixelSize;
        return PlayerStatsLine.DescribeSurface(size.Width, size.Height, surface.PresentationPath, surface.IsPresentationSuspended);
    }

    /// <summary>Opens or closes this player's second screen (Stage 027A slice 5).</summary>
    void OnSecondScreenChanged(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingSecondScreen)
            return;

        if (SecondScreenBox.IsChecked == true)
        {
            if (ViewModel.Player is { IsWebMedia: true })
                OpenWebSecondScreen();
            else
                OpenSecondScreen();
        }
        else if (WebView.IsFullScreen)
        {
            WebView.ExitFullScreen();
        }
        else
        {
            CloseSecondScreen();
        }
    }

    /// <summary>
    /// The second screen for a YouTube item (Stage 060A): the one web view moves to a borderless full-screen window on
    /// the screen the shared rule picks (one video, one soundtrack), and back when the box is cleared.
    /// </summary>
    void OpenWebSecondScreen()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            SetSecondScreenBox(false);
            return;
        }

        (var screen, _, var where) = ChooseSecondScreen(owner);

        // One screen only: full screen on it would hide the player's own controls, so there is nowhere to send it.
        if (screen is null || owner.Screens.All.Count < 2)
        {
            ViewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{Label} has no second screen for the web video {where}");
            SetSecondScreenBox(false);
            return;
        }

        ViewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{Label} web video moves to the second screen {where}");
        WebView.EnterFullScreen(screen.Bounds);
    }

    void OpenSecondScreen()
    {
        if (ViewModel.Player is not { } player || _secondScreen is not null || TopLevel.GetTopLevel(this) is not Window owner)
        {
            SetSecondScreenBox(false);
            return;
        }

        (var screen, var fullScreen, var where) = ChooseSecondScreen(owner);
        var window = new SecondaryPresentationWindow(player, $"second-screen-{_index}") { Title = $"Player {_index} - second screen" };
        window.Surface.AutoHide = StartupOptions.Current.AutoHideSurfaces;
        window.Surface.PresentationPathChanged += OnSecondScreenPathChanged;
        window.Closed += OnSecondScreenClosed;
        _secondScreen = window;
        ViewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{Label} second screen opens {where}");
        window.ShowOnScreen(screen, fullScreen, owner);
    }

    /// <summary>The shared rule (<see cref="PlayerScreenChooser"/>) over Avalonia's screens.</summary>
    static (Screen? Screen, bool FullScreen, string Where) ChooseSecondScreen(Window owner)
    {
        var screens = owner.Screens.All;
        var ownerBounds = owner.Screens.ScreenFromWindow(owner)?.Bounds;
        var choice = PlayerScreenChooser.Choose(
            [.. screens.Select(static screen => new PlayerScreen(screen.DisplayName ?? string.Empty, ToBounds(screen.Bounds), screen.IsPrimary))],
            ownerBounds is { } bounds ? ToBounds(bounds) : null,
            StartupOptions.Current.SecondScreen);
        return (choice.ScreenIndex is { } index ? screens[index] : null, choice.FullScreen, choice.Where);
    }

    static PlayerScreenBounds ToBounds(PixelRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    void CloseSecondScreen()
    {
        var window = _secondScreen;
        if (window is null)
            return;

        _secondScreen = null;
        window.Closed -= OnSecondScreenClosed;
        window.Surface.PresentationPathChanged -= OnSecondScreenPathChanged;
        window.Close();
        SetSecondScreenBox(false);
    }

    // The user closed the window.
    void OnSecondScreenClosed(object? sender, EventArgs e)
    {
        if (_secondScreen is not { } window || !ReferenceEquals(sender, window))
            return;

        window.Surface.PresentationPathChanged -= OnSecondScreenPathChanged;
        window.Closed -= OnSecondScreenClosed;
        _secondScreen = null;
        SetSecondScreenBox(false);
    }

    void SetSecondScreenBox(bool isChecked)
    {
        _isUpdatingSecondScreen = true;
        try
        {
            SecondScreenBox.IsChecked = isChecked;
        }
        finally
        {
            _isUpdatingSecondScreen = false;
        }
    }

    void OnSecondScreenPathChanged(object? sender, EventArgs e)
    {
        if (sender is MediaSurface { PresentationPath: not MediaSurfacePresentationPath.None } surface)
        {
            ViewModel.AddLogEntry(
                MediaDiagnosticLevel.Info,
                "Surface",
                $"{Label} second screen presents via {MediaSurfacePresentationPathText.Describe(surface.PresentationPath)}{(surface.PresentationPathReason is { } reason ? $" ({reason})" : string.Empty)}");
        }
    }
}
