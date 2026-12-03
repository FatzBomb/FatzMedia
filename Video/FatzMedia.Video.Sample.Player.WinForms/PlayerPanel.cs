using System.Collections.Specialized;
using FatzMedia.Video.Sample.Player.Shared;
using FatzMedia.Video.Sample.Player.Shared.Hosting;
using FatzMedia.Video.Sample.Player.Shared.Presentation;
using FatzMedia.Video.Sample.Player.Shared.ViewModels;
using FatzMedia.Video.WebView2;
using FatzMedia.Video.WinForms;

namespace FatzMedia.Video.Sample.Player.WinForms;

/// <summary>
/// One independent WinForms player (Stage 046A slice 3: <see cref="MainForm"/> shows 1-4 of them,
/// <c>--players=</c>): an HWND <see cref="MediaSurface"/> (or its frame sink) over the shared
/// <see cref="PlayerViewModel"/>, wired with <see cref="ViewModelBinder"/>. The WPF player's flyouts
/// are tabs here (Sync, Video, Audio, A/V, Next, Log). Plain code, no designer; the code keeps only
/// view behaviour: the seek bar's drag, the full-screen layout (the form owns the window state), the
/// second screen and file drops. The chrome rule, the stats line and the screen choice are shared
/// with the WPF and Avalonia players (Player.Shared).
/// </summary>
sealed class PlayerPanel : UserControl, IPlayerSlot
{
    const int SeekScale = 10;

    readonly PlayerViewModel _viewModel;
    readonly ViewModelBinder _binder;
    readonly List<ViewModelBinder> _bandBinders = [];
    readonly MediaSurface _surface = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    // The web view (YouTube links) shares the media area with the surface; the view model shows one at a time.
    readonly WebMediaControl _web = new() { Dock = DockStyle.Fill, Margin = Padding.Empty, Visible = false };
    readonly Panel _mediaArea = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    readonly TableLayoutPanel _layout = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
    readonly Control _topBar;
    readonly Control _bottom;
    readonly SeekBar _seekBar = new() { Dock = DockStyle.Fill, Maximum = SeekScale, SmallChange = 5 * SeekScale, LargeChange = 10 * SeekScale, Height = 28 };
    readonly CheckBox _secondScreenBox = new() { Text = "Second screen", AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
    readonly ListView _log = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Font = new Font(FontFamily.GenericMonospace, 8.5f) };
    readonly Label _stats = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 18, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Font = new Font(FontFamily.GenericMonospace, 8f) };
    readonly FullScreenChromeController _chrome;
    readonly PlayerStartupOptions _options;
    readonly bool _atStartup;
    readonly int _index;
    SecondaryPresentationWindow? _secondScreen;
    bool _isDragging;
    bool _isUpdatingSeek;
    bool _isUpdatingSecondScreen;
    bool _cursorHidden;
    bool _disposed;

    /// <param name="index">The player's number (1-based).</param>
    /// <param name="options">The command line (shared by every player of the form).</param>
    /// <param name="atStartup">
    /// Whether the panels are the form's first ones: then player 1 gets the startup media and its
    /// <c>--second-screen=</c>; panels recreated from the toolbar start empty.
    /// </param>
    /// <param name="dispatcher">The form's UI thread.</param>
    /// <param name="owner">The window that owns this player's dialogs.</param>
    public PlayerPanel(int index, PlayerStartupOptions options, bool atStartup, WinFormsPlayerDispatcher dispatcher, IWin32Window owner)
    {
        _index = index;
        _options = options;
        _atStartup = atStartup;
        // The form lays the panels out (one, side by side, or 2x2); a small gap between them.
        Padding = new Padding(2);
        // Drops onto the panel and onto the video (the surface's window or frame sink) load a file.
        AllowDrop = true;
        _surface.AllowDrop = true;

        var shell = new WinFormsPlayerShell(owner);
        _viewModel = new PlayerViewModel(
            options.ForBuild(index, atStartup),
            new PlayerHost(dispatcher, new WinFormsPlayerEngineFactory(options), shell, shell, Program.LogFilePath, new WinFormsPlayerWebView(_web, _surface)))
        {
            Label = $"P{index}",
        };
        _binder = new ViewModelBinder(_viewModel);
        _web.UserDataFolder = options.ResolvedWebProfileFolder;
        _mediaArea.Controls.Add(_web);
        _mediaArea.Controls.Add(_surface);
        _surface.AutoHide = options.AutoHideSurfaces;
        // --surface=framesink forces the frame-sink path for comparison.
        _surface.PreferNativeWindow = !options.PreferFrameSinkSurface;

        _topBar = BuildTopBar();
        _bottom = BuildBottom();
        _chrome = new FullScreenChromeController(
            dispatcher,
            ShowChrome,
            // The pointer is on the bars (the Full screen button itself) or a drag is on.
            () => _isDragging || IsPointerOver(_bottom) || IsPointerOver(_topBar),
            static () => (Cursor.Position.X, Cursor.Position.Y));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _layout.Controls.Add(_topBar, 0, 0);
        _layout.Controls.Add(_mediaArea, 0, 1);
        _layout.Controls.Add(_bottom, 0, 2);
        Controls.Add(_layout);

        _binder.OnChanged(() => _surface.Player = _viewModel.Player, nameof(PlayerViewModel.Player));
        _binder.OnChanged(() => _surface.VideoDisplayMode = _viewModel.VideoDisplayMode, nameof(PlayerViewModel.VideoDisplayMode));
        _binder.OnChanged(UpdateSeekBar, nameof(PlayerViewModel.SeekPositionSeconds), nameof(PlayerViewModel.DurationSeconds));

        _seekBar.PressStarting += OnSeekPressStarting;
        _seekBar.PressEnded += (_, _) => EndSeekDrag();
        _seekBar.ValueChanged += OnSeekValueChanged;
        _binder.Text(_stats, () => _viewModel.StatsText, nameof(PlayerViewModel.StatsText));
        _surface.DoubleClick += (_, _) => FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
        // Only real moves show the bars (the controller ignores a move to where the pointer was).
        _surface.MouseMove += (_, _) => _chrome.PointerMoved(Cursor.Position.X, Cursor.Position.Y);
        _secondScreenBox.CheckedChanged += OnSecondScreenChanged;
        // The player owns full screen and the second screen: a double-click on the YouTube video asks for the player's
        // own full screen (as for a normal video), and the second-screen box moves the one web view.
        _web.DoubleClickTogglesFullScreen = false;
        _web.AutoFullScreen = false;
        _web.DoubleClicked += (_, _) =>
        {
            if (_web.IsFullScreen)
                _web.ExitFullScreen();
            else
                FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
        };
        _web.FullScreenChanged += (_, _) => SetSecondScreenBox(_secondScreen is not null || _web.IsFullScreen);
        foreach (var target in new Control[] { this, _surface })
        {
            target.DragEnter += OnDragEnter;
            target.DragOver += OnDragEnter;
            target.DragDrop += OnDragDrop;
        }
    }

    /// <summary>Raised when the user asks for full screen (double-click, button); the form owns the window state.</summary>
    public event EventHandler? FullScreenToggleRequested;

    /// <inheritdoc />
    public event EventHandler? RendererDeviceLost
    {
        add => _viewModel.RendererDeviceLost += value;
        remove => _viewModel.RendererDeviceLost -= value;
    }

    /// <summary>Creates the engine and loads the startup media; then, at startup, opens player 1's second screen when <c>--second-screen=</c> asked.</summary>
    public async Task InitializeAsync()
    {
        await _viewModel.StartAsync();
        if (_options.OpensSecondScreenAtStartup(_index, _atStartup) && _viewModel.Player is not null && !_disposed)
            _secondScreenBox.Checked = true;
    }

    /// <summary>Refreshes the stats line with the form's process reading.</summary>
    public void UpdateStatus(ProcessSample process)
    {
        var surface = PlayerStatsLine.DescribeSurface(_surface.ClientSize.Width, _surface.ClientSize.Height, _surface.PresentationPath, _surface.IsPresentationSuspended);
        var second = _secondScreen?.Surface is { } other
            ? PlayerStatsLine.DescribeSurface(other.ClientSize.Width, other.ClientSize.Height, other.PresentationPath, other.IsPresentationSuspended)
            : null;
        _viewModel.UpdateStats(process, PlayerStatsLine.WithSecondScreen(surface, second));
    }

    /// <summary>This player has no flyouts.</summary>
    bool IPlayerSlot.HasOpenFlyout => false;

    bool IPlayerSlot.IsKeyboardFocusWithin => ContainsFocus;

    bool IPlayerSlot.CloseFlyout() => false;

    /// <summary>Lets go of the surfaces, disposes the engine off the UI thread, then disposes this control.</summary>
    public async Task DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _chrome.Exit();
        _chrome.Dispose();
        CloseSecondScreen();
        _binder.Dispose();
        foreach (var binder in _bandBinders)
            binder.Dispose();
        _surface.Player = null;
        try
        {
            // Dispose waits for admitted media operations: the view model does it off the UI thread.
            await _viewModel.DisposeAsync();
        }
        finally
        {
            // A rebuild and the closing form are both done with the control by now, even when the
            // engine's teardown failed (the controller reports that).
            Dispose();
        }
    }

    /// <summary>Enters or leaves the full-screen layout: the bars and the cursor auto-hide.</summary>
    public void SetFullScreen(bool fullScreen)
    {
        if (fullScreen)
            _chrome.Enter();
        else
            _chrome.Exit();
    }

    TableLayoutPanel BuildTopBar()
    {
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 1, Padding = new Padding(4) };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var open = new Button { Text = "Open...", AutoSize = true };
        var loaded = new Label { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        var url = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "http(s)://... (MP3/OGG stream, MP4, MKV, HLS)", Margin = new Padding(3, 5, 3, 3) };
        var openUrl = new Button { Text = "URL...", AutoSize = true };
        _binder.Command(open, _viewModel.OpenFileCommand);
        _binder.Text(loaded, () => _viewModel.LoadedMediaText, nameof(PlayerViewModel.LoadedMediaText));
        _binder.Edit(url, () => _viewModel.NetworkUrl, value => _viewModel.NetworkUrl = value, nameof(PlayerViewModel.NetworkUrl));
        _binder.Command(openUrl, _viewModel.OpenUrlCommand);
        url.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _viewModel.OpenUrlCommand.CanExecute(null))
            {
                _viewModel.OpenUrlCommand.Execute(null);
                e.SuppressKeyPress = true;
            }
        };
        bar.Controls.AddRange([open, loaded, url, openUrl]);
        return bar;
    }

    TableLayoutPanel BuildBottom()
    {
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 5 };
        bottom.Controls.Add(BuildSeekRow(), 0, 0);
        bottom.Controls.Add(BuildTransportRow(), 0, 1);
        bottom.Controls.Add(BuildTabs(), 0, 2);
        var status = new Label { Dock = DockStyle.Fill, AutoSize = false, Height = 20, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        _binder.Text(status, () => _viewModel.StatusText, nameof(PlayerViewModel.StatusText));
        bottom.Controls.Add(status, 0, 3);
        bottom.Controls.Add(_stats, 0, 4);
        return bottom;
    }

    TableLayoutPanel BuildSeekRow()
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1 };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        var elapsed = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight };
        var remaining = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        _binder.Text(elapsed, () => _viewModel.ElapsedText, nameof(PlayerViewModel.ElapsedText));
        _binder.Text(remaining, () => _viewModel.RemainingText, nameof(PlayerViewModel.RemainingText));
        _binder.OnChanged(() => _seekBar.Enabled = _viewModel.CanSeek, nameof(PlayerViewModel.CanSeek));
        row.Controls.Add(elapsed, 0, 0);
        row.Controls.Add(_seekBar, 1, 0);
        row.Controls.Add(remaining, 2, 0);
        return row;
    }

    FlowLayoutPanel BuildTransportRow()
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        var play = new Button { Text = "Play", AutoSize = true };
        var pause = new Button { Text = "Pause", AutoSize = true };
        var stop = new Button { Text = "Stop", AutoSize = true };
        var loop = new CheckBox { Text = "Loop", Appearance = Appearance.Button, AutoSize = true };
        var backgroundPause = new CheckBox { Text = "BG pause", Appearance = Appearance.Button, AutoSize = true };
        var mode = new ComboBox { Width = 110, Margin = new Padding(3, 5, 3, 3) };
        var volume = new TrackBar { Width = 140, TickStyle = TickStyle.None, AutoSize = false, Height = 28 };
        var volumeText = new Label { AutoSize = true, Margin = new Padding(0, 8, 8, 0) };
        var fullScreen = new Button { Text = "Full screen", AutoSize = true };
        _binder.Command(play, _viewModel.PlayCommand);
        _binder.Command(pause, _viewModel.PauseCommand);
        _binder.Command(stop, _viewModel.StopCommand);
        _binder.Check(loop, () => _viewModel.LoopPlayback, value => _viewModel.LoopPlayback = value, nameof(PlayerViewModel.LoopPlayback));
        _binder.Check(backgroundPause, () => _viewModel.BackgroundPaused, value => _viewModel.BackgroundPaused = value, nameof(PlayerViewModel.BackgroundPaused));
        _binder.Choice(mode, _viewModel.PlayerModes, () => _viewModel.PlayerMode, value => _viewModel.PlayerMode = value, nameof(PlayerViewModel.PlayerMode));
        _binder.OnChanged(() => mode.Enabled = _viewModel.CanSwitchMode, nameof(PlayerViewModel.CanSwitchMode));
        _binder.OnChanged(() => _secondScreenBox.Enabled = _viewModel.CanOpen, nameof(PlayerViewModel.CanOpen));
        _binder.Track(volume, () => _viewModel.Volume, value => _viewModel.Volume = value, nameof(PlayerViewModel.Volume), 0, 1, 100);
        _binder.Text(volumeText, () => $"{_viewModel.Volume:P0}", nameof(PlayerViewModel.Volume));
        fullScreen.Click += (_, _) => FullScreenToggleRequested?.Invoke(this, EventArgs.Empty);
        row.Controls.AddRange(
        [
            play, pause, stop, loop, backgroundPause,
            Caption("Mode"), mode,
            _secondScreenBox,
            Caption("Volume"), volume, volumeText,
            fullScreen,
        ]);
        return row;
    }

    TabControl BuildTabs()
    {
        var tabs = new TabControl { Dock = DockStyle.Top, Height = 230 };
        tabs.TabPages.Add(Tab("Sync", BuildSyncTab()));
        tabs.TabPages.Add(Tab("Video", BuildVideoTab()));
        tabs.TabPages.Add(Tab("Audio", BuildAudioTab()));
        tabs.TabPages.Add(Tab("A/V", BuildAVTab()));
        tabs.TabPages.Add(Tab("Next", BuildNextTab()));
        tabs.TabPages.Add(Tab("Log", BuildLogTab()));
        // The log is where a test starts; the other tabs are the WPF player's flyouts.
        tabs.SelectedIndex = tabs.TabPages.Count - 1;
        return tabs;
    }

    FlowLayoutPanel BuildSyncTab()
    {
        var panel = Flow();
        foreach ((var label, var key, var text, var property) in new (string, string, Func<string>, string)[]
        {
            ("A/V", "audio", () => _viewModel.AudioVideoSyncText, nameof(PlayerViewModel.AudioVideoSyncText)),
            ("CDG", "cdg", () => _viewModel.CdgSyncText, nameof(PlayerViewModel.CdgSyncText)),
            ("SUB", "subtitle", () => _viewModel.SubtitleSyncText, nameof(PlayerViewModel.SubtitleSyncText)),
        })
        {
            var minus = SmallButton("−");
            var value = new Label { AutoSize = false, Width = 50, Height = 26, TextAlign = ContentAlignment.MiddleCenter };
            var plus = SmallButton("+");
            _binder.Command(minus, _viewModel.AdjustSyncCommand, $"{key}:-");
            _binder.Text(value, text, property);
            _binder.Command(plus, _viewModel.AdjustSyncCommand, $"{key}:+");
            panel.Controls.AddRange([Caption(label), minus, value, plus]);
        }

        var reset = SmallButton("Reset");
        _binder.Command(reset, _viewModel.ResetSyncCommand);
        var subtitles = new ComboBox { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(3, 5, 3, 3), DisplayMember = nameof(SubtitleChoice.Label) };
        var updatingSubtitles = false;
        void RefreshSubtitles()
        {
            updatingSubtitles = true;
            try
            {
                subtitles.Items.Clear();
                foreach (var choice in _viewModel.SubtitleChoices)
                    _ = subtitles.Items.Add(choice);
                subtitles.SelectedItem = _viewModel.SelectedSubtitle;
                subtitles.Enabled = _viewModel.HasSubtitleChoices;
            }
            finally
            {
                updatingSubtitles = false;
            }
        }

        _binder.Collection(_viewModel.SubtitleChoices, (_, _) => RefreshSubtitles());
        _binder.OnChanged(RefreshSubtitles, nameof(PlayerViewModel.SelectedSubtitle), nameof(PlayerViewModel.HasSubtitleChoices));
        subtitles.SelectionChangeCommitted += (_, _) =>
        {
            if (!updatingSubtitles && subtitles.SelectedItem is SubtitleChoice choice)
                _viewModel.SelectedSubtitle = choice;
        };
        panel.Controls.AddRange([reset, Caption("SUBTITLES"), subtitles]);
        return panel;
    }

    FlowLayoutPanel BuildVideoTab()
    {
        var panel = Flow();
        AddSlider(panel, "HUE", () => _viewModel.HueDegrees, value => _viewModel.HueDegrees = value, nameof(PlayerViewModel.HueDegrees), -180, 180, 1, "+0;-0;0", "°");
        AddSlider(panel, "SATURATION", () => _viewModel.Saturation, value => _viewModel.Saturation = value, nameof(PlayerViewModel.Saturation), 0, 2, 100, "0.00", "×");
        AddSlider(panel, "BRIGHTNESS", () => _viewModel.Brightness, value => _viewModel.Brightness = value, nameof(PlayerViewModel.Brightness), -0.25, 0.25, 1000, "+0.00;-0.00;0.00", string.Empty);
        AddSlider(panel, "CONTRAST", () => _viewModel.Contrast, value => _viewModel.Contrast = value, nameof(PlayerViewModel.Contrast), 0.5, 1.5, 100, "0.00", "×");
        AddSlider(panel, "RED", () => _viewModel.RedGain, value => _viewModel.RedGain = value, nameof(PlayerViewModel.RedGain), 0, 2, 100, "0.00", "×");
        AddSlider(panel, "GREEN", () => _viewModel.GreenGain, value => _viewModel.GreenGain = value, nameof(PlayerViewModel.GreenGain), 0, 2, 100, "0.00", "×");
        AddSlider(panel, "BLUE", () => _viewModel.BlueGain, value => _viewModel.BlueGain = value, nameof(PlayerViewModel.BlueGain), 0, 2, 100, "0.00", "×");
        var overlays = new CheckBox { Text = "Include overlays", AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
        var reset = SmallButton("Reset visual");
        var state = new Label { AutoSize = true, Margin = new Padding(3, 9, 3, 3) };
        _binder.Check(overlays, () => _viewModel.IncludeOverlays, value => _viewModel.IncludeOverlays = value, nameof(PlayerViewModel.IncludeOverlays));
        _binder.Command(reset, _viewModel.ResetBaseVisualTransformCommand);
        _binder.Text(state, () => _viewModel.BaseVisualTransformState, nameof(PlayerViewModel.BaseVisualTransformState));
        panel.Controls.AddRange([overlays, reset, state]);
        AddCdgLook(panel);
        return panel;
    }

    /// <summary>The scaled CD+G look (ENG-064), applied live by FatzAudio: scale and style, then the 0-10 effect steps.</summary>
    void AddCdgLook(Control panel)
    {
        var enhance = new ComboBox { Width = 140, Margin = new Padding(3, 5, 3, 3) };
        _binder.Choice(enhance, _viewModel.CdgEnhances, () => _viewModel.CdgEnhanceChoice, value => _viewModel.CdgEnhanceChoice = value, nameof(PlayerViewModel.CdgEnhanceChoice));
        var resetLook = SmallButton("Reset look");
        _binder.Command(resetLook, _viewModel.ResetCdgLookCommand);
        panel.Controls.AddRange([Caption("ENHANCE"), enhance, resetLook]);
        AddSlider(panel, "OUTLINE", () => _viewModel.CdgOutlineSize, value => _viewModel.CdgOutlineSize = (int)Math.Round(value), nameof(PlayerViewModel.CdgOutlineSize), 0, CdgScalingOptions.MaximumEffect, 1, "0", string.Empty);
        AddSlider(panel, "SHADOW SIZE", () => _viewModel.CdgShadowSize, value => _viewModel.CdgShadowSize = (int)Math.Round(value), nameof(PlayerViewModel.CdgShadowSize), 0, CdgScalingOptions.MaximumEffect, 1, "0", string.Empty);
        AddSlider(panel, "SHADOW DIST", () => _viewModel.CdgShadowDistance, value => _viewModel.CdgShadowDistance = (int)Math.Round(value), nameof(PlayerViewModel.CdgShadowDistance), 0, CdgScalingOptions.MaximumEffect, 1, "0", string.Empty);
        AddSlider(panel, "BEVEL", () => _viewModel.CdgBevelStrength, value => _viewModel.CdgBevelStrength = (int)Math.Round(value), nameof(PlayerViewModel.CdgBevelStrength), 0, CdgScalingOptions.MaximumEffect, 1, "0", string.Empty);
        AddSlider(panel, "BEVEL SIZE", () => _viewModel.CdgBevelSize, value => _viewModel.CdgBevelSize = (int)Math.Round(value), nameof(PlayerViewModel.CdgBevelSize), 0, CdgScalingOptions.MaximumEffect, 1, "0", string.Empty);
    }

    FlowLayoutPanel BuildAudioTab()
    {
        var panel = Flow();
        AddSlider(panel, "PITCH", () => _viewModel.Pitch, value => _viewModel.Pitch = (int)Math.Round(value), nameof(PlayerViewModel.Pitch), -12, 12, 1, "+0;-0;0", " st");
        AddSlider(panel, "TEMPO", () => _viewModel.Tempo, value => _viewModel.Tempo = (int)Math.Round(value), nameof(PlayerViewModel.Tempo), 50, 200, 1, "0", "%");
        var checks = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        AddCheck(checks, "Normalize", () => _viewModel.Normalize, value => _viewModel.Normalize = value, nameof(PlayerViewModel.Normalize));
        AddCheck(checks, "Reset pitch on load", () => _viewModel.ResetPitchOnMediaLoad, value => _viewModel.ResetPitchOnMediaLoad = value, nameof(PlayerViewModel.ResetPitchOnMediaLoad));
        AddCheck(checks, "Reset tempo on load", () => _viewModel.ResetTempoOnMediaLoad, value => _viewModel.ResetTempoOnMediaLoad = value, nameof(PlayerViewModel.ResetTempoOnMediaLoad));
        AddCheck(checks, "Silent drag", () => _viewModel.SilentDrag, value => _viewModel.SilentDrag = value, nameof(PlayerViewModel.SilentDrag));
        panel.Controls.Add(checks);

        AddKaraokeAudio(panel);

        var eq = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        var enabled = new CheckBox { Text = "EQ", AutoSize = true };
        var flat = SmallButton("Flat");
        _binder.Check(enabled, () => _viewModel.EqualizerEnabled, value => _viewModel.EqualizerEnabled = value, nameof(PlayerViewModel.EqualizerEnabled));
        _binder.Command(flat, _viewModel.FlattenEqualizerCommand);
        eq.Controls.AddRange([enabled, flat]);
        panel.Controls.Add(eq);

        var bands = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        foreach (var band in _viewModel.EqualizerBands)
        {
            var binder = new ViewModelBinder(band);
            _bandBinders.Add(binder);
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Margin = new Padding(0) };
            var gain = new Label { AutoSize = false, Width = 40, TextAlign = ContentAlignment.MiddleCenter };
            // A vertical track bar has its minimum at the top: it holds the negated gain.
            var slider = new TrackBar { Orientation = Orientation.Vertical, Height = 110, Width = 40, TickStyle = TickStyle.None, AutoSize = false };
            var label = new Label { AutoSize = false, Width = 40, TextAlign = ContentAlignment.MiddleCenter, Text = band.Label };
            binder.Text(gain, () => $"{band.GainDb:+0;-0;0}", nameof(EqualizerBandViewModel.GainDb));
            binder.Track(slider, () => -band.GainDb, value => band.GainDb = -value, nameof(EqualizerBandViewModel.GainDb), -EqualizerBandViewModel.MaximumGainDb, -EqualizerBandViewModel.MinimumGainDb);
            _binder.OnChanged(() => slider.Enabled = _viewModel.EqualizerEnabled, nameof(PlayerViewModel.EqualizerEnabled));
            column.Controls.AddRange([gain, slider, label]);
            bands.Controls.Add(column);
        }

        panel.Controls.Add(bands);
        return panel;
    }

    /// <summary>Balance, MPX channel select and vocal removal (FatzMedia.Audio's karaoke audio).</summary>
    void AddKaraokeAudio(Control panel)
    {
        AddSlider(panel, "BALANCE", () => _viewModel.Balance, value => _viewModel.Balance = value, nameof(PlayerViewModel.Balance), -1, 1, 100, "+0.00;-0.00;0.00", string.Empty);
        var centre = SmallButton("Centre");
        _binder.Command(centre, _viewModel.CenterBalanceCommand);
        var mpx = new ComboBox { Width = 120, Margin = new Padding(3, 5, 3, 3) };
        _binder.Choice(mpx, _viewModel.MpxChoices, () => _viewModel.Mpx, value => _viewModel.Mpx = value, nameof(PlayerViewModel.Mpx));
        panel.Controls.AddRange([centre, Caption("MPX"), mpx]);
        AddSlider(panel, "VOCAL REMOVAL", () => _viewModel.VocalRemoval, value => _viewModel.VocalRemoval = value, nameof(PlayerViewModel.VocalRemoval), 0, 1, 100, "0%", string.Empty);
        var bass = new NumericUpDown { Width = 64, Minimum = 0, Maximum = (decimal)AudioKaraokeSettings.MaximumVocalBassHz, Increment = 10, Margin = new Padding(3, 5, 3, 3) };
        _binder.OnChanged(() =>
        {
            if (bass.Value != (decimal)_viewModel.VocalBassHz)
                bass.Value = (decimal)_viewModel.VocalBassHz;
        }, nameof(PlayerViewModel.VocalBassHz));
        bass.ValueChanged += (_, _) => _viewModel.VocalBassHz = (double)bass.Value;
        panel.Controls.AddRange([Caption("KEEP BASS BELOW"), bass, Caption("Hz")]);
    }

    FlowLayoutPanel BuildAVTab()
    {
        var panel = Flow();
        var checks = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
        AddCheck(checks, "Auto play", () => _viewModel.AutoPlay, value => _viewModel.AutoPlay = value, nameof(PlayerViewModel.AutoPlay));
        AddCheck(checks, "Display-locked", () => _viewModel.DisplayLockedTiming, value => _viewModel.DisplayLockedTiming = value, nameof(PlayerViewModel.DisplayLockedTiming));
        panel.Controls.Add(checks);
        var display = new ComboBox { Width = 120, Margin = new Padding(3, 5, 3, 3) };
        _binder.Choice(display, _viewModel.VideoDisplayModes, () => _viewModel.VideoDisplayMode, value => _viewModel.VideoDisplayMode = value, nameof(PlayerViewModel.VideoDisplayMode));
        panel.Controls.AddRange([Caption("DISPLAY"), display]);
        AddSlider(panel, "CD+G BG", () => _viewModel.CdgBackgroundOpacity, value => _viewModel.CdgBackgroundOpacity = (int)Math.Round(value), nameof(PlayerViewModel.CdgBackgroundOpacity), 0, 100, 1, "0", "%");
        return panel;
    }

    FlowLayoutPanel BuildNextTab()
    {
        var panel = Flow();
        var choose = SmallButton("Choose...");
        var prepared = new Label { AutoSize = false, Width = 360, Height = 26, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        var playNext = SmallButton("Play next now");
        var clear = SmallButton("Clear");
        _binder.Command(choose, _viewModel.ChooseNextCommand);
        _binder.Text(prepared, () => _viewModel.PreparedNextText, nameof(PlayerViewModel.PreparedNextText));
        _binder.Command(playNext, _viewModel.PlayNextNowCommand);
        _binder.Command(clear, _viewModel.ClearNextCommand);
        panel.Controls.AddRange([Caption("NEXT"), choose, prepared, playNext, clear]);
        panel.SetFlowBreak(clear, true);

        var autoNext = new CheckBox { Text = "Auto-next", AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
        _binder.Check(autoNext, () => _viewModel.AutoNext, value => _viewModel.AutoNext = value, nameof(PlayerViewModel.AutoNext));
        panel.Controls.Add(autoNext);
        AddSlider(panel, "FADE", () => _viewModel.FadeSeconds, value => _viewModel.FadeSeconds = value, nameof(PlayerViewModel.FadeSeconds), 0, 10, 10, "0.#", "s");
        var fadeOut = SmallButton("Fade out");
        var fadeIn = SmallButton("Fade in");
        var cancel = SmallButton("Cancel");
        _binder.Command(fadeOut, _viewModel.FadeOutCommand);
        _binder.Command(fadeIn, _viewModel.FadeInCommand);
        _binder.Command(cancel, _viewModel.CancelFadeCommand);
        panel.Controls.AddRange([fadeOut, fadeIn, cancel]);
        panel.SetFlowBreak(cancel, true);

        var stream = new Label { AutoSize = false, Width = 520, Height = 26, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        _binder.Text(stream, () => _viewModel.StreamInfoText, nameof(PlayerViewModel.StreamInfoText));
        panel.Controls.AddRange([Caption("STREAM"), stream]);
        panel.SetFlowBreak(stream, true);

        // A YouTube link plays in the web view over the video area (Stage 060A).
        var link = new TextBox { Width = 320, Margin = new Padding(3, 5, 3, 3), PlaceholderText = "YouTube video address (youtube.com or youtu.be)" };
        var openLink = SmallButton("Open");
        var signIn = SmallButton("Sign in");
        var signOut = SmallButton("Sign out");
        var webInfo = new Label { AutoSize = false, Width = 300, Height = 26, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        _binder.Edit(link, () => _viewModel.WebLink, value => _viewModel.WebLink = value, nameof(PlayerViewModel.WebLink));
        _binder.Command(openLink, _viewModel.OpenWebLinkCommand);
        _binder.Command(signIn, _viewModel.WebSignInCommand);
        _binder.Command(signOut, _viewModel.WebSignOutCommand);
        _binder.Text(webInfo, () => _viewModel.WebInfoText, nameof(PlayerViewModel.WebInfoText));
        link.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _viewModel.OpenWebLinkCommand.CanExecute(null))
            {
                _viewModel.OpenWebLinkCommand.Execute(null);
                e.SuppressKeyPress = true;
            }
        };
        panel.Controls.AddRange([Caption("YOUTUBE"), link, openLink, signIn, signOut, webInfo]);
        return panel;
    }

    TableLayoutPanel BuildLogTab()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var count = new Label { AutoSize = true, Margin = new Padding(3, 9, 8, 3) };
        var copy = SmallButton("Copy all");
        var clear = SmallButton("Clear");
        var openFile = SmallButton("Open log file");
        _binder.Command(copy, _viewModel.CopyLogCommand);
        _binder.Command(clear, _viewModel.ClearLogCommand);
        _binder.Command(openFile, _viewModel.OpenLogFileCommand);
        bar.Controls.AddRange([count, copy, clear, openFile]);

        _log.Columns.Add("Time", 90);
        _log.Columns.Add("Level", 64);
        _log.Columns.Add("Category", 150);
        _log.Columns.Add("Message", 900);
        void RefreshCount() => count.Text = $"{_viewModel.DiagnosticLog.Count} entries, newest first";
        foreach (var entry in _viewModel.DiagnosticLog)
            _ = _log.Items.Add(ToItem(entry));
        _binder.Collection(_viewModel.DiagnosticLog, (_, e) =>
        {
            OnLogChanged(e);
            RefreshCount();
        });
        RefreshCount();

        root.Controls.Add(bar, 0, 0);
        root.Controls.Add(_log, 0, 1);
        return root;
    }

    // The view model inserts new entries at the top, trims the bottom and clears.
    void OnLogChanged(NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { } added:
                for (var i = 0; i < added.Count; i++)
                    _ = _log.Items.Insert(e.NewStartingIndex + i, ToItem((DiagnosticLogEntry)added[i]!));
                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { } removed:
                for (var i = 0; i < removed.Count; i++)
                    _log.Items.RemoveAt(e.OldStartingIndex);
                break;
            default:
                _log.Items.Clear();
                foreach (var entry in _viewModel.DiagnosticLog)
                    _ = _log.Items.Add(ToItem(entry));
                break;
        }
    }

    static ListViewItem ToItem(DiagnosticLogEntry entry)
    {
        var item = new ListViewItem([entry.TimeText, entry.Level.ToString(), entry.Category, entry.Message]) { UseItemStyleForSubItems = false };
        // SetColorMode(Dark) does not apply everywhere (high contrast, older Windows): keep the light colours there.
        var dark = Application.IsDarkModeEnabled;
        item.SubItems[1].ForeColor = entry.Level switch
        {
            MediaDiagnosticLevel.Error => dark ? Color.FromArgb(255, 110, 110) : Color.Firebrick,
            MediaDiagnosticLevel.Warning => dark ? Color.Orange : Color.DarkOrange,
            _ => SystemColors.GrayText
        };
        item.SubItems[2].ForeColor = dark ? Color.LightSkyBlue : Color.SteelBlue;
        return item;
    }

    void AddSlider(Control panel, string caption, Func<double> get, Action<double> set, string property, double minimum, double maximum, double scale, string format, string unit)
    {
        var bar = new TrackBar { Width = 150, TickStyle = TickStyle.None, AutoSize = false, Height = 28 };
        var value = new Label { AutoSize = false, Width = 56, Height = 26, TextAlign = ContentAlignment.MiddleLeft };
        _binder.Track(bar, get, set, property, minimum, maximum, scale);
        _binder.Text(value, () => get().ToString(format, System.Globalization.CultureInfo.CurrentCulture) + unit, property);
        panel.Controls.AddRange([Caption(caption), bar, value]);
    }

    void AddCheck(Control panel, string text, Func<bool> get, Action<bool> set, string property)
    {
        var box = new CheckBox { Text = text, AutoSize = true };
        _binder.Check(box, get, set, property);
        panel.Controls.Add(box);
    }

    static TabPage Tab(string text, Control content)
    {
        var page = new TabPage(text) { Padding = new Padding(4) };
        content.Dock = DockStyle.Fill;
        page.Controls.Add(content);
        return page;
    }

    static FlowLayoutPanel Flow() => new() { AutoScroll = true, WrapContents = true };

    static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(8, 9, 2, 3), ForeColor = SystemColors.GrayText };

    static Button SmallButton(string text) => new() { Text = text, AutoSize = true };

    void UpdateSeekBar()
    {
        _isUpdatingSeek = true;
        try
        {
            _seekBar.Maximum = Math.Max(SeekScale, (int)Math.Ceiling(_viewModel.DurationSeconds * SeekScale));
            if (!_isDragging)
                _seekBar.Value = Math.Clamp((int)Math.Round(_viewModel.SeekPositionSeconds * SeekScale), 0, _seekBar.Maximum);
        }
        finally
        {
            _isUpdatingSeek = false;
        }
    }

    // A press starts a scrub (before the value jumps to the pointer, so that step is a drag seek too)
    // and jumps to the pointer; dragging the thumb seeks as it moves.
    void OnSeekPressStarting(object? sender, EventArgs e)
    {
        if (_isDragging || !_viewModel.CanSeek)
            return;

        _isDragging = true;
        _viewModel.BeginSeekPreview();
    }

    void EndSeekDrag()
    {
        if (!_isDragging)
            return;

        _isDragging = false;
        _viewModel.EndSeekPreview();
    }

    void OnSeekValueChanged(object? sender, EventArgs e)
    {
        if (_isUpdatingSeek)
            return;

        var seconds = _seekBar.Value / (double)SeekScale;
        if (_isDragging)
            _viewModel.SeekPositionSeconds = seconds;
        else
            _viewModel.SeekTo(seconds);
    }

    static bool IsPointerOver(Control control) =>
        control.Visible && control.ClientRectangle.Contains(control.PointToClient(Cursor.Position));

    // Called by the shared chrome controller, only on a change.
    void ShowChrome(bool visible)
    {
        _topBar.Visible = visible;
        _bottom.Visible = visible;
        // Cursor.Show and Hide count: call each only on a change.
        if (visible == _cursorHidden)
        {
            _cursorHidden = !visible;
            if (visible)
                Cursor.Show();
            else
                Cursor.Hide();
        }
    }

    /// <summary>Opens or closes the second screen: the same player on another monitor (projector role).</summary>
    void OnSecondScreenChanged(object? sender, EventArgs e)
    {
        if (_isUpdatingSecondScreen)
            return;

        if (_secondScreenBox.Checked)
        {
            if (_viewModel.Player is { IsWebMedia: true })
                OpenWebSecondScreen();
            else
                OpenSecondScreen();
        }
        else if (_web.IsFullScreen)
        {
            _web.ExitFullScreen();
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
        var screens = Screen.AllScreens;
        var choice = PlayerScreenChooser.Choose(
            [.. screens.Select(static screen => new PlayerScreen(screen.DeviceName, ToBounds(screen.Bounds), screen.Primary))],
            FindForm() is { } form ? ToBounds(form.Bounds) : null,
            _options.SecondScreen);

        // One screen only: full screen on it would hide the player's own controls, so there is nowhere to send it.
        if (choice.ScreenIndex is null || screens.Length < 2)
        {
            _viewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{_viewModel.Label} has no second screen for the web video {choice.Where}");
            SetSecondScreenBox(false);
            return;
        }

        _viewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{_viewModel.Label} web video moves to the second screen {choice.Where}");
        _web.EnterFullScreen(screens[choice.ScreenIndex.Value].Bounds);
    }

    void OpenSecondScreen()
    {
        if (_viewModel.Player is not { } player || _secondScreen is not null)
        {
            SetSecondScreenBox(false);
            return;
        }

        // The shared rule (PlayerScreenChooser) over Screen.AllScreens.
        var screens = Screen.AllScreens;
        var choice = PlayerScreenChooser.Choose(
            [.. screens.Select(static screen => new PlayerScreen(screen.DeviceName, ToBounds(screen.Bounds), screen.Primary))],
            FindForm() is { } form ? ToBounds(form.Bounds) : null,
            _options.SecondScreen);
        var window = new SecondaryPresentationWindow(player, $"second-screen-{_index}") { Text = $"Player {_index} - second screen", ShowInTaskbar = false };
        window.Surface.AutoHide = _options.AutoHideSurfaces;
        window.Surface.PreferNativeWindow = !_options.PreferFrameSinkSurface;
        window.FormClosed += OnSecondScreenClosed;
        _secondScreen = window;
        _viewModel.AddLogEntry(MediaDiagnosticLevel.Info, "Surface", $"{_viewModel.Label} second screen opens {choice.Where}");
        window.ShowOnScreen(choice.ScreenIndex is { } index ? screens[index] : null, choice.FullScreen, FindForm());
    }

    static PlayerScreenBounds ToBounds(Rectangle rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    void CloseSecondScreen()
    {
        var window = _secondScreen;
        if (window is null)
            return;

        _secondScreen = null;
        window.FormClosed -= OnSecondScreenClosed;
        window.Close();
        SetSecondScreenBox(false);
    }

    // The user closed the window.
    void OnSecondScreenClosed(object? sender, FormClosedEventArgs e)
    {
        if (!ReferenceEquals(sender, _secondScreen))
            return;

        _secondScreen!.FormClosed -= OnSecondScreenClosed;
        _secondScreen = null;
        SetSecondScreenBox(false);
    }

    void SetSecondScreenBox(bool isChecked)
    {
        _isUpdatingSecondScreen = true;
        try
        {
            _secondScreenBox.Checked = isChecked;
        }
        finally
        {
            _isUpdatingSecondScreen = false;
        }
    }

    void OnDragEnter(object? sender, DragEventArgs e) =>
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true && _viewModel.CanOpen ? DragDropEffects.Copy : DragDropEffects.None;

    async void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            await _viewModel.LoadMediaAsync(files[0]);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _chrome.Dispose();
            // Cursor.Show and Hide count: give back a hide.
            if (_cursorHidden)
            {
                _cursorHidden = false;
                Cursor.Show();
            }
        }

        base.Dispose(disposing);
    }
}
