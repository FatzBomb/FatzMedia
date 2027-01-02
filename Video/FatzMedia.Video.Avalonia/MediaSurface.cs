using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using FatzMedia.Video.Core.Configuration;

namespace FatzMedia.Video.Avalonia;

/// <summary>
/// Avalonia media surface. It attaches one surface to the bound <see cref="IPlayerSession"/>,
/// keeps its pixel size in sync with layout bounds and render scaling, and shows the final frames
/// Core's selected renderer produces. It owns no media, timing, composition, or renderer logic.
/// </summary>
/// <remarks>
/// <para>
/// At attach it chooses the shared GPU image path (presented on Avalonia's render thread, so a busy UI
/// thread does not freeze it) when Avalonia's compositor offers GPU interop with a handle kind it can import, and the
/// session's renderer accepts the surface; otherwise (and whenever that path later reports a
/// failure) it uses the managed frame sink. The choice and its reason are raised as an Info
/// diagnostic and exposed through <see cref="PresentationPath"/>.
/// </para>
/// <para>
/// <see cref="PresentationPath"/> is Core's <see cref="MediaSurfacePresentationPath"/> since
/// Stage 046A (it moved from this namespace to <c>FatzMedia.Video</c>, shared by every
/// adapter). <see cref="AutoHide"/> hides the frames while no frame of the current media is shown,
/// with Core's <see cref="MediaSurfaceContentTracker"/>, like the WPF and WinForms surfaces.
/// </para>
/// <para>
/// Several surfaces can show one session (Stage 027A slice 5): the operator view as the
/// <see cref="MediaPresentationSurfaceRole.Primary"/> surface, and a singer or projector screen in
/// another window as a <see cref="MediaPresentationSurfaceRole.Projector"/> surface. Core renders
/// every frame once per surface at that surface's size; each surface picks its own path.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "FollowSession(null) detaches the tracker when the surface leaves the tree; the control is not IDisposable.")]
public class MediaSurface : Control
{
    /// <summary>The diagnostic category of the surface's path decisions.</summary>
    public const string DiagnosticCategory = "Avalonia.MediaSurface";

    /// <summary>The surface id a non-primary surface uses when <see cref="SurfaceId"/> is not set.</summary>
    public const string DefaultSecondarySurfaceId = "secondary";

    public static readonly StyledProperty<IPlayerSession?> PlayerProperty =
        AvaloniaProperty.Register<MediaSurface, IPlayerSession?>(nameof(Player));

    public static readonly StyledProperty<VideoDisplayMode> VideoDisplayModeProperty =
        AvaloniaProperty.Register<MediaSurface, VideoDisplayMode>(nameof(VideoDisplayMode), VideoDisplayMode.Zoom);

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<MediaSurface, IBrush?>(nameof(Background), Brushes.Black);

    public static readonly StyledProperty<MediaPresentationSurfaceRole> RoleProperty =
        AvaloniaProperty.Register<MediaSurface, MediaPresentationSurfaceRole>(nameof(Role), MediaPresentationSurfaceRole.Primary);

    public static readonly StyledProperty<string?> SurfaceIdProperty =
        AvaloniaProperty.Register<MediaSurface, string?>(nameof(SurfaceId));

    public static readonly StyledProperty<bool> AutoHideProperty =
        AvaloniaProperty.Register<MediaSurface, bool>(nameof(AutoHide), true);

    public static readonly StyledProperty<object?> OverlayContentProperty =
        AvaloniaProperty.Register<MediaSurface, object?>(nameof(OverlayContent));

    public static readonly StyledProperty<bool> OverlayHitTestVisibleProperty =
        AvaloniaProperty.Register<MediaSurface, bool>(nameof(OverlayHitTestVisible));

    public static readonly DirectProperty<MediaSurface, bool> IsContentVisibleProperty =
        AvaloniaProperty.RegisterDirect<MediaSurface, bool>(nameof(IsContentVisible), static surface => surface.IsContentVisible);

    readonly MediaSurfaceBookkeeping _bookkeeping = new(DiagnosticCategory);
    AvaloniaSharedImageSurface? _gpuSurface;
    IPlayerSession? _attachedSession;
    (int Width, int Height) _attachedPixelSize;
    bool _isAttachedToTree;
    TopLevel? _topLevel;
    Compositor? _compositor;
    GpuInteropCapabilities? _gpuInterop;
    bool _gpuInteropResolved;
    int _gpuInteropQuery;
    IPlayerSession? _gpuRejectedSession;
    string? _gpuRejectedReason;
    // ENG-039: the compositor's graphics context was lost (a GPU reset). The frame sink is used
    // and the interop is asked for again until it works, instead of ruling the path out.
    string? _gpuContextLostReason;
    DispatcherTimer? _gpuRetryTimer;
    int _gpuRetryAttempts;
    bool _gpuLeavingContextLoss;
    string _attachedSurfaceId = MediaPresentationSurfaceDescriptor.PrimarySurfaceId;
    readonly MediaSurfaceContentTracker _contentTracker = new();
    readonly FrameHost _frameHost = new();
    int _contentStateQueued;
    bool _contentShown;
    int _firstFrameReadyLoad;

    static MediaSurface()
    {
        AffectsRender<MediaSurface>(BackgroundProperty);
        ClipToBoundsProperty.OverrideDefaultValue<MediaSurface>(true);
    }

    public MediaSurface()
    {
        _contentTracker.Changed += OnContentTrackerChanged;
        // The frames (the shared GPU image's composition visual hangs on the frame host) come first and the overlay
        // after, so the overlay is always drawn above the video on either presentation path.
        VisualChildren.Add(_frameHost);
        VisualChildren.Add(OverlayPresenter);
        LogicalChildren.Add(OverlayPresenter);
    }

    /// <summary>Raised on the UI thread when <see cref="PresentationPath"/> or its reason changes.</summary>
    public event EventHandler? PresentationPathChanged;

    /// <summary>Raised on the UI thread when <see cref="IsContentVisible"/> changes.</summary>
    public event EventHandler? ContentVisibilityChanged;

    /// <summary>
    /// Raised on the UI thread once per load of media with visual content (and once when
    /// <see cref="Player"/> is set to a session that already has such media open), when a frame of
    /// that load is on this surface and the surface shows its content (Stage 051A). On the frame-sink
    /// path the render thread has taken the frame (it draws it on its own tick, so a change made in the
    /// handler can show a frame after the picture does); on the shared GPU image path the image is
    /// submitted to the compositor on its own (best effort, normally the same frame). Not raised for audio-only media
    /// or in Audio mode. Subscribe before loading; hide a waiting surface with <c>Opacity = 0</c>, not
    /// <c>IsVisible = false</c> (an invisible control is not laid out, so the frame would be rendered
    /// at the wrong size).
    /// </summary>
    public event EventHandler? FirstFrameReady;

    /// <summary>Gets or sets the session this surface presents.</summary>
    public IPlayerSession? Player
    {
        get => GetValue(PlayerProperty);
        set => SetValue(PlayerProperty, value);
    }

    /// <summary>
    /// Gets or sets how primary video maps into the surface (forwarded to the session by a primary
    /// surface only, so a second screen does not change it).
    /// </summary>
    public VideoDisplayMode VideoDisplayMode
    {
        get => GetValue(VideoDisplayModeProperty);
        set => SetValue(VideoDisplayModeProperty, value);
    }

    /// <summary>
    /// Gets or sets the brush drawn under the frames (default black): what shows while there is no frame, and through
    /// the see-through parts of one. Set it to <see langword="null"/>, with
    /// <see cref="IPlayerSession.TransparentBackground"/> on, to show a control stacked below the surface.
    /// </summary>
    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    /// <summary>
    /// Gets or sets a control shown above the video (default <see langword="null"/>), for example full-screen
    /// transport controls. It fills the surface and is drawn above the frames on both presentation paths, like
    /// <see cref="BackgroundSurface.OverlayContent"/>; the surface never disposes it.
    /// </summary>
    public object? OverlayContent
    {
        get => GetValue(OverlayContentProperty);
        set => SetValue(OverlayContentProperty, value);
    }

    /// <summary>Gets or sets whether <see cref="OverlayContent"/> takes pointer input (default <see langword="false"/>).</summary>
    public bool OverlayHitTestVisible
    {
        get => GetValue(OverlayHitTestVisibleProperty);
        set => SetValue(OverlayHitTestVisibleProperty, value);
    }

    /// <summary>The visual that carries the shared GPU image's composition visual (tests look there).</summary>
    internal Visual GpuImageHost => _frameHost;

    internal ContentPresenter OverlayPresenter { get; } = new() { IsHitTestVisible = false, IsVisible = false };

    /// <summary>
    /// The environment variable that forces the frame sink (any non-empty value except 0): a diagnostic
    /// switch for comparisons and bug reports, read when a surface is created. Not an option for apps:
    /// the surface already falls back to the frame sink by itself when the shared GPU image path is
    /// unavailable.
    /// </summary>
    internal const string ForceFrameSinkVariable = "FATZMEDIA_AVALONIA_FRAMESINK";

    /// <summary>
    /// Gets or sets whether the surface may use the shared GPU image path (default true; false, or the
    /// <see cref="ForceFrameSinkVariable"/> environment variable, always uses the frame sink). A change
    /// re-attaches the surface. Internal: tests and diagnostics only.
    /// </summary>
    internal bool PreferGpuSharedSurface
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            // A turn back to the GPU path asks for a new attempt.
            _gpuRejectedSession = null;
            _gpuRejectedReason = null;
            _gpuContextLostReason = null;
            StopGpuRetry();
            Detach();
            QueryGpuInterop();
            AttachOrResize();
        }
    } = !ForcedFrameSink();

    static bool ForcedFrameSink() => Environment.GetEnvironmentVariable(ForceFrameSinkVariable) is { Length: > 0 } value && value != "0";


    /// <summary>
    /// Gets or sets the surface's role (default <see cref="MediaPresentationSurfaceRole.Primary"/>).
    /// Use <see cref="MediaPresentationSurfaceRole.Projector"/> for a second screen of a session
    /// that already has a primary surface. A change re-attaches the surface.
    /// </summary>
    public MediaPresentationSurfaceRole Role
    {
        get => GetValue(RoleProperty);
        set => SetValue(RoleProperty, value);
    }

    /// <summary>
    /// Gets or sets the surface id sent to the session. Unset, a primary surface uses
    /// <see cref="MediaPresentationSurfaceDescriptor.PrimarySurfaceId"/> and any other role uses
    /// <see cref="DefaultSecondarySurfaceId"/>. Surfaces of one session need distinct ids. A change
    /// re-attaches the surface.
    /// </summary>
    public string? SurfaceId
    {
        get => GetValue(SurfaceIdProperty);
        set => SetValue(SurfaceIdProperty, value);
    }

    /// <summary>Gets the id this surface attaches with (<see cref="SurfaceId"/> or the role's default).</summary>
    public string EffectiveSurfaceId => MediaSurfaceBookkeeping.ResolveSurfaceId(SurfaceId, Role, DefaultSecondarySurfaceId);

    /// <summary>
    /// Gets or sets whether the surface hides its frames (shows only <see cref="Background"/>)
    /// while no frame of the current media is shown: before the first frame of a load, after
    /// stop, close, an error, or a natural end without looping (default <see langword="true"/>,
    /// as in the WPF and WinForms surfaces). <see langword="false"/> shows whatever the renderer
    /// last presented.
    /// </summary>
    public bool AutoHide
    {
        get => GetValue(AutoHideProperty);
        set => SetValue(AutoHideProperty, value);
    }

    /// <summary>Gets whether auto-hide shows the content now (always false while <see cref="AutoHide"/> is off).</summary>
    public bool IsContentVisible { get; private set; }

    /// <summary>Gets whether this surface is attached to a session, in any role.</summary>
    public bool IsSurfaceAttached => _attachedSession is not null;

    /// <summary>Gets whether this surface is attached to a session as its primary surface.</summary>
    public bool IsPrimarySurfaceAttached => _attachedSession is not null && Role == MediaPresentationSurfaceRole.Primary;

    /// <summary>
    /// Gets whether the surface shows only its <see cref="Background"/> because no renderer
    /// presents to it: the session is in <see cref="MediaPlayerMode.Audio"/> mode (Stage 043A),
    /// which keeps surfaces attached but has no presentation (the session's
    /// <see cref="IPlayerSession.HasPresentation"/>, Stage 046A). The last video frame is not
    /// left on screen; frames show again once the session leaves Audio mode.
    /// </summary>
    public bool IsPresentationSuspended { get; private set; }

    /// <summary>Gets the pixel size last sent to the session.</summary>
    public PixelSize AttachedPixelSize => new(_attachedPixelSize.Width, _attachedPixelSize.Height);

    /// <summary>Gets how frames reach the screen now.</summary>
    public MediaSurfacePresentationPath PresentationPath => _bookkeeping.Path;

    /// <summary>Gets why the current path was chosen (for example why the GPU path was not used).</summary>
    public string? PresentationPathReason => _bookkeeping.Reason;

    internal AvaloniaFrameSink? FrameSink { get; private set; }

    /// <summary>Test seam: how the compositor's GPU interop is obtained.</summary>
    internal Func<Compositor, ValueTask<GpuInteropCapabilities?>> GpuInteropProvider { get; set; } = GpuInteropCapabilities.QueryAsync;

    /// <summary>How often the interop is asked for again after a lost graphics context (ENG-039).</summary>
    internal static readonly TimeSpan GpuContextLossRetryInterval = TimeSpan.FromSeconds(1);

    /// <summary>How many times it is asked before the frame sink is kept for the session.</summary>
    internal const int GpuContextLossRetryAttempts = 30;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        _frameHost.Measure(availableSize);
        OverlayPresenter.Measure(availableSize);
        // The surface takes the size its parent gives it; the overlay never asks for more.
        return default;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var area = new Rect(finalSize);
        _frameHost.Arrange(area);
        OverlayPresenter.Arrange(area);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (Background is { } background)
            context.FillRectangle(background, bounds);

        // Frames are not drawn here: both presentation paths show them in a child composition visual
        // (the frame sink's is drawn on the render thread, so a busy UI thread does not freeze the video).
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttachedToTree = true;
        FrameSink ??= new AvaloniaFrameSink(OnSinkFrameUpdated);

        // Moving to a monitor with another scale keeps Bounds (DIPs) unchanged, so size changes
        // alone would miss the new pixel size.
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.ScalingChanged += OnTopLevelScalingChanged;

        _compositor = ElementComposition.GetElementVisual(this)?.Compositor;
        FollowSession(Player);
        QueryGpuInterop();
        AttachOrResize();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttachedToTree = false;
        _topLevel?.ScalingChanged -= OnTopLevelScalingChanged;
        _topLevel = null;

        Detach();
        FollowSession(null);
        FrameSink?.Dispose();
        FrameSink = null;
        _compositor = null;
        _gpuInterop = null;
        _gpuInteropResolved = false;
        _gpuInteropQuery++;
        // A new attachment asks the (possibly new) compositor afresh.
        _gpuContextLostReason = null;
        StopGpuRetry();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _gpuSurface?.SetSize(Bounds.Size);
        FrameSink?.SetSize(Bounds.Size);
        AttachOrResize();
    }

    void OnTopLevelScalingChanged(object? sender, EventArgs e) => AttachOrResize();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlayerProperty)
        {
            // The rejection memo is per session; drop it so it does not keep an old session alive.
            if (!ReferenceEquals(change.NewValue, _gpuRejectedSession))
            {
                _gpuRejectedSession = null;
                _gpuRejectedReason = null;
            }

            Detach();
            _bookkeeping.ResetAttachRefusal();
            if (_isAttachedToTree)
                FollowSession(change.NewValue as IPlayerSession);
            if (change.NewValue is IPlayerSession session && Role == MediaPresentationSurfaceRole.Primary)
                session.VideoDisplayMode = VideoDisplayMode;
            AttachOrResize();
        }
        else if (change.Property == RoleProperty || change.Property == SurfaceIdProperty)
        {
            Detach();
            if (change.Property == RoleProperty
                && change.NewValue is MediaPresentationSurfaceRole.Primary
                && Player is { } primarySession)
            {
                primarySession.VideoDisplayMode = VideoDisplayMode;
            }

            AttachOrResize();
        }
        else if (change.Property == VideoDisplayModeProperty
            && Role == MediaPresentationSurfaceRole.Primary
            && Player is { } session
            && change.NewValue is VideoDisplayMode mode)
        {
            session.VideoDisplayMode = mode;
        }
        else if (change.Property == OverlayContentProperty)
        {
            OverlayPresenter.Content = change.NewValue;
            OverlayPresenter.IsVisible = change.NewValue is not null;
        }
        else if (change.Property == OverlayHitTestVisibleProperty)
        {
            OverlayPresenter.IsHitTestVisible = change.NewValue is true;
        }
        else if (change.Property == AutoHideProperty)
        {
            _contentTracker.AutoHide = change.NewValue is true;
            UpdateContentState();
        }
    }

    /// <summary>Pixel size for the current bounds and render scaling (at least 1x1).</summary>
    internal static (int Width, int Height) ToPixelSize(Size size, double scaling)
    {
        if (!double.IsFinite(scaling) || scaling <= 0)
            scaling = 1;

        return (
            Math.Max(1, (int)Math.Round(size.Width * scaling, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(size.Height * scaling, MidpointRounding.AwayFromZero)));
    }

    /// <summary>
    /// Asks the compositor for its GPU interop once per tree attachment. The answer is usually
    /// immediate; when it is not, the attach waits for it so the path is chosen once.
    /// </summary>
    void QueryGpuInterop()
    {
        if (!_isAttachedToTree || _gpuInteropResolved || !PreferGpuSharedSurface)
            return;

        if (_compositor is null)
        {
            _gpuInteropResolved = true;
            return;
        }

        ValueTask<GpuInteropCapabilities?> query;
        try
        {
            query = GpuInteropProvider(_compositor);
        }
        catch (Exception)
        {
            _gpuInteropResolved = true;
            return;
        }

        if (query.IsCompleted)
        {
            _gpuInterop = query.IsCompletedSuccessfully ? query.Result : null;
            _gpuInteropResolved = true;
            return;
        }

        _ = AwaitGpuInteropAsync(query.AsTask(), ++_gpuInteropQuery);
    }

    async Task AwaitGpuInteropAsync(Task<GpuInteropCapabilities?> query, int queryNumber)
    {
        GpuInteropCapabilities? interop = null;
        try
        {
            // Resumes on the UI thread.
            interop = await query;
        }
        catch (Exception)
        {
            // No interop: the frame sink is used.
        }

        if (queryNumber != _gpuInteropQuery || !_isAttachedToTree)
            return;

        _gpuInterop = interop;
        _gpuInteropResolved = true;
        if (!TryLeaveGpuContextLoss())
            AttachOrResize();
    }

    void AttachOrResize()
    {
        var session = Player;
        if (!_isAttachedToTree || session is null || FrameSink is null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var pixelSize = ToPixelSize(Bounds.Size, scaling);
        if (ReferenceEquals(session, _attachedSession))
        {
            if (pixelSize != _attachedPixelSize
                && session.ResizePresentationSurface(_attachedSurfaceId, pixelSize.Width, pixelSize.Height))
            {
                _attachedPixelSize = pixelSize;
            }

            return;
        }

        Detach();
        switch (ChooseGpuPath(session, out var request, out var fallbackReason))
        {
            case GpuPathChoice.Pending:
                // AwaitGpuInteropAsync attaches when the compositor answers.
                return;
            case GpuPathChoice.Use when TryAttachGpu(session, request!, pixelSize, scaling, out fallbackReason):
                return;
        }

        if (_compositor is null)
        {
            // Frames are drawn by a composition visual: without a compositor there is nothing to show them on.
            _bookkeeping.ReportAttachRefused(session, EffectiveSurfaceId);
            return;
        }

        // The visual comes first, so a frame the renderer sends right after the attach is not lost.
        FrameSink.AttachVisual(_frameHost, _compositor, Bounds.Size, _contentShown);
        var attached = session.AttachPresentationSurface(CreateDescriptor(FrameSink.CreateSurfaceDescriptor(), pixelSize, scaling));
        if (attached)
        {
            _attachedSession = session;
            _attachedSurfaceId = EffectiveSurfaceId;
            _attachedPixelSize = pixelSize;
            _bookkeeping.ResetAttachRefusal();
            SetPath(MediaSurfacePresentationPath.FrameSink, fallbackReason);
        }
        else
        {
            // Layout retries the attach on every resize: Core reports a refusal once per session.
            FrameSink.DetachVisual();
            _bookkeeping.ReportAttachRefused(session, EffectiveSurfaceId);
        }
    }

    enum GpuPathChoice
    {
        Use,
        Pending,
        FrameSink,
    }

    GpuPathChoice ChooseGpuPath(IPlayerSession session, out MediaSharedGpuImageRequest? request, out string reason)
    {
        request = null;
        if (!PreferGpuSharedSurface)
        {
            reason = "the frame sink is forced (FATZMEDIA_AVALONIA_FRAMESINK or a test switch)";
            return GpuPathChoice.FrameSink;
        }

        if (_gpuContextLostReason is { } contextLost)
        {
            reason = contextLost;
            return GpuPathChoice.FrameSink;
        }

        if (ReferenceEquals(session, _gpuRejectedSession))
        {
            reason = _gpuRejectedReason ?? "the shared GPU image path failed for this session";
            return GpuPathChoice.FrameSink;
        }

        if (_compositor is null)
        {
            reason = "the control has no compositor";
            return GpuPathChoice.FrameSink;
        }

        if (!_gpuInteropResolved)
        {
            reason = string.Empty;
            return GpuPathChoice.Pending;
        }

        if (_gpuInterop is null)
        {
            reason = "Avalonia's rendering backend offers no GPU interop (ICompositionGpuInterop)";
            return GpuPathChoice.FrameSink;
        }

        if (_gpuInterop.IsLost)
        {
            reason = "the compositor's GPU interop was lost";
            return GpuPathChoice.FrameSink;
        }

        if (_gpuInterop.Importer is null)
        {
            reason = "Avalonia's rendering backend offers no render-thread image import (IExternalObjectsRenderInterfaceContextFeature)";
            return GpuPathChoice.FrameSink;
        }

        request = _gpuInterop.CreateRequest();
        if (!request.IsValid)
        {
            reason = "the compositor imports no supported shared image handle kind (it offers: "
                + $"{string.Join(", ", _gpuInterop.ImageHandleTypes)})";
            request = null;
            return GpuPathChoice.FrameSink;
        }

        reason = string.Empty;
        return GpuPathChoice.Use;
    }

    bool TryAttachGpu(
        IPlayerSession session,
        MediaSharedGpuImageRequest request,
        (int Width, int Height) pixelSize,
        double scaling,
        out string fallbackReason)
    {
        var gpuSurface = new AvaloniaSharedImageSurface(_frameHost, session, _compositor!, _gpuInterop!, request, OnGpuSurfaceUnavailable);
        gpuSurface.SetSize(Bounds.Size);
        gpuSurface.SetVisible(_contentShown);
        bool attached;
        try
        {
            attached = session.AttachPresentationSurface(CreateDescriptor(gpuSurface.CreateSurfaceDescriptor(), pixelSize, scaling));
        }
        catch
        {
            gpuSurface.Dispose();
            throw;
        }

        // A renderer that cannot serve the surface says why during the attach.
        var unavailable = gpuSurface.UnavailableReason;
        if (attached && unavailable is null)
        {
            _gpuSurface = gpuSurface;
            _attachedSession = session;
            _attachedSurfaceId = EffectiveSurfaceId;
            _attachedPixelSize = pixelSize;
            SetPath(MediaSurfacePresentationPath.SharedGpuImage, $"the compositor imports {request}");
            fallbackReason = string.Empty;
            return true;
        }

        if (attached)
            _ = session.DetachPresentationSurface(EffectiveSurfaceId);

        gpuSurface.Dispose();
        fallbackReason = unavailable ?? "the session did not accept the shared GPU image surface";
        if (_gpuLeavingContextLoss)
        {
            // The renderer is still recovering from the same GPU reset: ask again later (ENG-039).
            _gpuContextLostReason = fallbackReason;
            StartGpuRetry();
        }
        else if (unavailable is not null)
        {
            // Only a renderer that declined with a reason rules the path out for this session; a
            // refusal without one (renderer not initialized yet, session busy) is retried next attach.
            _gpuRejectedSession = session;
            _gpuRejectedReason = fallbackReason;
        }

        return false;
    }

    /// <summary>
    /// The renderer or the compositor gave up on the shared images: re-attach with the frame sink.
    /// A lost graphics context (<paramref name="contextLost"/>, a GPU reset) rules the path out only
    /// until the compositor offers a working interop again (ENG-039); anything else, for the session.
    /// </summary>
    void OnGpuSurfaceUnavailable(AvaloniaSharedImageSurface gpuSurface, string reason, bool contextLost)
    {
        if (!ReferenceEquals(gpuSurface, _gpuSurface) || _attachedSession is not { } session)
            return;

        if (contextLost)
        {
            _gpuContextLostReason = reason;
            _gpuRetryAttempts = 0;
            StartGpuRetry();
        }
        else
        {
            _gpuRejectedSession = session;
            _gpuRejectedReason = reason;
        }

        Detach();
        AttachOrResize();
    }

    /// <summary>
    /// After a lost graphics context: asks the compositor for its interop again (Avalonia makes a
    /// new one once its device recovers) and returns to the shared images when it works. After
    /// <see cref="GpuContextLossRetryAttempts"/> tries the frame sink is kept for the session.
    /// </summary>
    internal void RetryGpuAfterContextLoss()
    {
        if (_gpuContextLostReason is not { } reason || !_isAttachedToTree)
        {
            StopGpuRetry();
            return;
        }

        if (++_gpuRetryAttempts > GpuContextLossRetryAttempts)
        {
            StopGpuRetry();
            _gpuContextLostReason = null;
            _gpuRejectedSession = _attachedSession;
            _gpuRejectedReason = reason;
            return;
        }

        _gpuInterop = null;
        _gpuInteropResolved = false;
        QueryGpuInterop();
        _ = TryLeaveGpuContextLoss();
    }

    /// <summary>Back to the shared images once the compositor's interop works again; true when it re-attached.</summary>
    bool TryLeaveGpuContextLoss()
    {
        if (_gpuContextLostReason is null || !_gpuInteropResolved || _gpuInterop is not { IsLost: false } interop || !interop.CreateRequest().IsValid)
            return false;

        _gpuContextLostReason = null;
        StopGpuRetry();
        _gpuLeavingContextLoss = true;
        try
        {
            Detach();
            AttachOrResize();
        }
        finally
        {
            _gpuLeavingContextLoss = false;
        }

        return true;
    }

    void StartGpuRetry()
    {
        if (_gpuRetryTimer is null)
        {
            _gpuRetryTimer = new DispatcherTimer { Interval = GpuContextLossRetryInterval };
            _gpuRetryTimer.Tick += (_, _) => RetryGpuAfterContextLoss();
        }

        _gpuRetryTimer.Start();
    }

    void StopGpuRetry() => _gpuRetryTimer?.Stop();

    MediaPresentationSurfaceDescriptor CreateDescriptor(
        MediaNativeSurfaceDescriptor nativeSurface,
        (int Width, int Height) pixelSize,
        double scaling) => new(
            EffectiveSurfaceId,
            Role,
            nativeSurface,
            pixelSize.Width,
            pixelSize.Height,
            scaling,
            scaling);

    void SetPath(MediaSurfacePresentationPath path, string? reason)
    {
        if (_bookkeeping.SetPath(path, reason, _attachedSession, EffectiveSurfaceId))
            PresentationPathChanged?.Invoke(this, EventArgs.Empty);
    }

    string DescribeSurface() => _bookkeeping.Describe(EffectiveSurfaceId);

    /// <summary>
    /// Follows the session while the control is in the visual tree (Stage 046A): Core's tracker
    /// decides auto-hide and reports Audio mode (Stage 043A), which keeps surfaces attached but
    /// presents nothing, so the last video frame would stay on screen.
    /// </summary>
    void FollowSession(IPlayerSession? session)
    {
        _contentTracker.Session = session;
        UpdateContentState();
    }

    // Raised on the thread that changed the state (a session event or render thread): marshal,
    // coalesce, then read the tracker's current state, so a quick Audio -> Full switch never
    // leaves the surface cleared.
    void OnContentTrackerChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _contentStateQueued, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _contentStateQueued, 0);
            UpdateContentState();
        });
    }

    void UpdateContentState()
    {
        var session = _contentTracker.Session;
        var suspended = session is not null && !_contentTracker.HasPresentation;
        if (suspended != IsPresentationSuspended)
        {
            IsPresentationSuspended = suspended;
            if (suspended)
            {
                // The renderer that drew the last frame is gone: show the background, not that frame.
                FrameSink?.Clear();
                DiagnosticRouter.Raise(
                    session,
                    MediaDiagnosticLevel.Info,
                    DiagnosticCategory,
                    MediaSurfacePresentationPathText.DescribeAudioModeCleared(DescribeSurface()));
            }
        }

        var wasShown = _contentShown;
        _contentShown = _contentTracker.ShowsContent;
        if (wasShown && !_contentShown)
        {
            // Hidden content is dropped, so a later load shows its own first frame, not this one.
            FrameSink?.Clear();
        }

        _gpuSurface?.SetVisible(_contentShown);
        FrameSink?.SetVisible(_contentShown);
        InvalidateVisual();

        var isContentVisible = _contentTracker.IsContentVisible;
        if (isContentVisible != IsContentVisible)
        {
            var wasVisible = IsContentVisible;
            IsContentVisible = isContentVisible;
            RaisePropertyChanged(IsContentVisibleProperty, wasVisible, isContentVisible);
            ContentVisibilityChanged?.Invoke(this, EventArgs.Empty);
        }

        RaiseFirstFrameReadyIfDue();
    }

    // The frame sink drew the first frame after a clear (the render thread took it; this runs on the UI thread).
    void OnSinkFrameUpdated() => RaiseFirstFrameReadyIfDue();

    // UI thread: after the content state changed or the sink published a frame (Stage 051A).
    void RaiseFirstFrameReadyIfDue()
    {
        var load = _contentTracker.FirstFrameLoad;
        // Also reached from the sink's Clear (Audio mode, hidden content) before _contentShown is
        // updated: a cleared or suspended surface must not publish a frame back or signal.
        if (load == 0 || load == _firstFrameReadyLoad || _attachedSession is null || !_contentShown
            || IsPresentationSuspended || !_contentTracker.ShowsContent)
            return;

        if (_gpuSurface is null)
        {
            // The render thread shows a frame on its own tick: wait until the sink reports one
            // (OnSinkFrameUpdated raises this again).
            if (FrameSink is not { HasFrame: true })
                return;
        }

        _firstFrameReadyLoad = load;
        FirstFrameReady?.Invoke(this, EventArgs.Empty);
    }

    void Detach()
    {
        var session = _attachedSession;
        _attachedSession = null;
        _attachedPixelSize = default;
        if (session is not null)
            _ = session.DetachPresentationSurface(_attachedSurfaceId);

        _gpuSurface?.Dispose();
        _gpuSurface = null;
        FrameSink?.DetachVisual();
        SetPath(MediaSurfacePresentationPath.None, null);
    }

    /// <summary>The visual the shared GPU image's composition visual hangs on: a child that never draws or takes input.</summary>
    sealed class FrameHost : Control
    {
        public FrameHost() => IsHitTestVisible = false;
    }
}
