using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using FatzMedia.Video.Controllers;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Audio;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Subtitle;
using FatzMedia.Video.Core.Threading;
using FatzMedia.Video.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace FatzMedia.Video;

/// <summary>
/// Core-owned media-control session. Framework adapters supply surfaces; this object owns playback,
/// layer composition, native target fan-out, and presentation coordination.
/// </summary>
public partial class PlayerCore : IPlayerSession
{
    static readonly TimeSpan SyncAdjustmentStep = TimeSpan.FromMilliseconds(100);
    const double SeekSettleToleranceSeconds = 0.25;
    // How long Dispose waits for diagnostics already queued to reach the host.
    static readonly TimeSpan DiagnosticDrainTimeout = TimeSpan.FromSeconds(1);
    const double SeekImmediateCompletionToleranceSeconds = 0.001;
    // A scrub settles on the frame its last preview showed, at most VideoPipeline's preview frame
    // distance (2 s) from the target, plus the normal settle tolerance.
    const double ScrubSettleToleranceSeconds = 2.0 + SeekSettleToleranceSeconds;
    readonly IPlatformFactory _platformFactory;
    IServiceProvider _serviceProvider;
    IMediaEngine _mediaEngine;
    IMediaPresentationCoordinator _presentationCoordinator;
    PlayerOperationQueue _controlOperations;
    // MediaDiagnostic delivery, in order but not behind the control queue; lives as long as the
    // player (Reset and mode switches keep it). Closed by Dispose.
    readonly SerialEventDispatcher _diagnosticEvents = new("MediaDiagnostic", DiagnosticDrainTimeout);
    PlaybackPositionNotifier _positionNotifier;
    // The host's surfaces. Guarded by _surfaceGate: host calls arrive on the UI thread while a
    // rebuild (Reset, SetModeAsync) holds and reattaches them on the control queue.
    readonly Dictionary<string, MediaPresentationSurfaceDescriptor> _presentationSurfaces = new(StringComparer.OrdinalIgnoreCase);
    readonly Lock _surfaceGate = new();
    bool _surfacesHeld;
    // Held only while a call checks the lifecycle and takes its place in the control queue, never
    // for the operation itself (ENG-024).
    readonly Lock _operationAdmissionGate = new();
    // Serializes Reset and Dispose with each other; held for their whole run.
    readonly Lock _lifecycleGate = new();
    // Cancelled by Reset and Dispose so loads in progress or queued stop early; Reset replaces it.
    volatile CancellationTokenSource _loadLifetime = new();
    readonly Lock _seekCompletionGate = new();
    readonly Lock _queuedSeekGate = new();
    QueuedSeek? _queuedSeek;
    IAudioDeviceMonitor? _audioDeviceMonitor;
    IVideoEngine? _seekVideoEngine;
    ICdgEngine? _seekCdgEngine;
    PendingSeek? _pendingSeek;
    int _hasPendingSeek;
    int _presentationRefreshQueued;
    int _resetting;
    // A rebuild freed the graph and failed to build the next one: nothing in the fields is live.
    bool _sessionGraphFreed;
    volatile bool _disposed;

    public PlayerCore(
        IPlatformFactory platformFactory,
        MediaPlayerConfiguration configuration,
        IEnumerable<string> nativeLibraryPaths)
    {
        _platformFactory = platformFactory ?? throw new ArgumentNullException(nameof(platformFactory));
        var resolvedNativeLibraryPaths = ResolveNativeLibraryPaths(nativeLibraryPaths);

        // Diagnostics from this player's engine (its threads and tasks inherit the owner) reach
        // only this player's MediaDiagnostic event, not every player's in the process.
        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        try
        {
            using (CaptureStartupDiagnostics())
                CreateSessionGraph(configuration, resolvedNativeLibraryPaths);
        }
        catch
        {
            // Nothing else owns the half-built graph: release the native resources and the worker,
            // and the static diagnostic subscription that would keep this instance alive.
            DisposeCore();
            try { _controlOperations?.Dispose(); } catch { }
            _diagnosticEvents.Dispose();
            throw;
        }

        // Reads Effects on every call: Reset replaces it.
        ScrubAudioMuter = new ScrubAudioMuter((muted, ramp) => Effects.SetScrubMuted(muted, ramp));
        StartAudioDeviceMonitor();
    }

    internal MediaControls Controls { get; private set; }

    MediaFile File { get; set; }

    public MediaEffects Effects { get; private set; }

    public CdgVisuals CdgVisuals { get; private set; }

    AcceptedMediaTypes _acceptedTypes;

    public string OpenFileDialogFilter => _acceptedTypes.OpenFileDialogFilter;

    public string LastNativeLoadMessage => _platformFactory.LastNativeLoadMessage;

    /// <summary>
    /// Gets why the audio engine did not start (for example the FatzAudio library is missing), or an empty string
    /// when it started or the mode uses no audio. Without an engine, video plays without sound and audio media does
    /// not open. Its warning is raised while the player is built, before a host can subscribe, so hosts read it here.
    /// </summary>
    public string AudioEngineProblem => _serviceProvider.GetService<AudioEngineStartup>()?.Problem ?? string.Empty;

    /// <summary>
    /// Gets which native libraries loaded at startup, with the exact file names and folders, so a
    /// host can report a missing or wrong-version file (see <see cref="NativeDependencyReport.Describe"/>).
    /// </summary>
    public NativeDependencyReport NativeDependencies => _platformFactory.NativeDependencies;

    public VideoDecodeCapabilities VideoDecodeCapabilities => _platformFactory.GetVideoDecodeCapabilities();

    public bool PlayOnLoad
    {
        get => File.PlayOnLoad;
        set => File.PlayOnLoad = value;
    }

    public bool LoopMedia
    {
        get => Controls.LoopMedia;
        set => Controls.LoopMedia = value;
    }

    public MediaScrubAudio ScrubAudio
    {
        get => ScrubAudioMuter.Mode;
        set => ScrubAudioMuter.Mode = value;
    }

    internal ScrubAudioMuter ScrubAudioMuter { get; }

    public VideoFrameTiming VideoFrameTiming
    {
        get;
        set
        {
            field = value;
            ApplyVideoFrameTiming();
        }
    } = VideoFrameTiming.SourceCadence;

    public VideoDisplayMode VideoDisplayMode
    {
        get => _presentationCoordinator.VideoDisplayMode;
        set
        {
            if (_presentationCoordinator.VideoDisplayMode == value)
                return;

            _presentationCoordinator.VideoDisplayMode = value;
            RequestPresentationRefresh();
        }
    }

    public bool Normalize
    {
        get => Effects.Normalize;
        set => Effects.Normalize = value;
    }

    public AudioEqualizerSettings Equalizer
    {
        get => Effects.Equalizer;
        set => Effects.Equalizer = value;
    }

    /// <inheritdoc />
    public AudioKaraokeSettings Karaoke
    {
        get => Effects.Karaoke;
        set => Effects.Karaoke = value;
    }

    /// <summary>
    /// Gets or sets the scaled CD+G picture (<see cref="CdgScalingOptions"/>; it starts as
    /// <see cref="MediaPlayerConfiguration.CdgScaling"/>). A change shows on the next frame, the song playing or paused:
    /// on or off switches between the scaled and the classic picture, the rest changes its look. A mode switch keeps it,
    /// <see cref="Reset"/> takes its configuration's. The FatzAudio engine draws it; with another engine CD+G stays
    /// classic.
    /// </summary>
    public CdgScalingOptions CdgScaling
    {
        get => _configuration.CdgScaling;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _configuration = _configuration with { CdgScaling = value };
            try
            {
                if (_serviceProvider.GetService(typeof(ICdgEngine)) is Core.Cdg.ICdgScalingTarget target)
                    target.Scaling = value;
            }
            catch (ObjectDisposedException)
            {
                // A failed Reset left no graph; the next one is built with the new value.
            }
        }
    }

    public bool IsOpen => _webActive || _mediaEngine.IsOpen;

    public MediaPlayerState State => _webActive ? WebPlayerState : _mediaEngine.State;

    public MediaContent Content => _mediaEngine.Content;

    public bool HasVideo => Content.HasFlag(MediaContent.Video);

    /// <summary>
    /// Reads the size of the open video's picture in pixels, to give a surface the same shape: a framed video then has
    /// no bars between the picture and its frame. Cheap, and never waits for a load. Read it after the load
    /// (<see cref="MediaLoaded"/>).
    /// </summary>
    /// <param name="width">The picture's width, or 0 on false.</param>
    /// <param name="height">The picture's height, or 0 on false.</param>
    /// <returns>False when no video is open: nothing loaded, a song, a still picture, a web video, or Audio mode.</returns>
    public bool TryGetVideoSize(out int width, out int height)
    {
        if (!_disposed && !_webActive && HasVideo && _mediaEngine.Video is { Width: > 0, Height: > 0 } video)
        {
            (width, height) = (video.Width, video.Height);
            return true;
        }

        (width, height) = (0, 0);
        return false;
    }

    public bool HasAudio => Content.HasFlag(MediaContent.Audio);

    public bool HasCdg => Content.HasFlag(MediaContent.Cdg);

    public bool HasSubtitle => Content.HasFlag(MediaContent.Subtitle);

    public bool HasVisualContent =>
        (Content & (MediaContent.Video | MediaContent.Cdg | MediaContent.Image | MediaContent.Subtitle)) != 0
        || _mediaEngine.Background != null;

    public IReadOnlyList<SubtitleTrack> SubtitleTracks => _mediaEngine.SubtitleTracks;

    public string? SelectedSubtitleTrackId => _mediaEngine.SelectedSubtitleTrackId;

    public bool ShowMidiLyrics
    {
        get => _mediaEngine.ShowMidiLyrics;
        set
        {
            if (_mediaEngine.ShowMidiLyrics == value)
                return;

            _mediaEngine.ShowMidiLyrics = value;
            RequestPresentationRefresh();
        }
    }

    public TimeSpan AudioSyncOffset
    {
        get => TimeSpan.FromSeconds(_mediaEngine.AudioVideoOffsetSeconds);
        set => ApplySyncOffset(_mediaEngine.SetAudioVideoOffset(value.TotalSeconds));
    }

    public TimeSpan CdgSyncOffset
    {
        get => TimeSpan.FromSeconds(_mediaEngine.CdgOffsetSeconds);
        set => ApplySyncOffset(_mediaEngine.SetCdgOffset(value.TotalSeconds));
    }

    public TimeSpan SubtitleSyncOffset
    {
        get => TimeSpan.FromSeconds(_mediaEngine.SubtitleOffsetSeconds);
        set => ApplySyncOffset(_mediaEngine.SetSubtitleOffset(value.TotalSeconds));
    }

    public TimeSpan Position
    {
        get => _webActive && _webPlayer is { } webPlayer ? webPlayer.Position : TimeSpan.FromSeconds(_mediaEngine.Position);
        set => Seek(value);
    }

    public TimeSpan Duration => _webActive && _webPlayer is { } webPlayer ? webPlayer.Duration : TimeSpan.FromSeconds(_mediaEngine.Duration);

    public bool Load(string path) => Load(path, ignoreSidecar: false);

    public bool Load(string path, bool ignoreSidecar = false) =>
        LoadOnQueue(() => SourceFromText(path), static () => null, ignoreSidecar);

    public bool Load(MediaInputSource source, bool ignoreSidecar = false) =>
        LoadOnQueue(() => source, static () => null, ignoreSidecar);

    public bool Load(string path, string? backgroundPath, bool ignoreSidecar = false) =>
        LoadOnQueue(() => SourceFromText(path), () => FileBackground(backgroundPath), ignoreSidecar);

    public bool Load(string path, IReadOnlyList<string> backgroundPaths, bool ignoreSidecar = false) =>
        LoadOnQueue(() => SourceFromText(path), () => MediaFile.SelectExplicitBackground(backgroundPaths), ignoreSidecar);

    public bool Load(MediaInputSource source, MediaInputSource? backgroundSource, bool ignoreSidecar = false) =>
        LoadOnQueue(() => source, () => backgroundSource, ignoreSidecar);

    public Task<bool> LoadAsync(string path) => LoadAsync(path, ignoreSidecar: false);

    public Task<bool> LoadAsync(string path, bool ignoreSidecar = false) =>
        EnqueueLoad(() => SourceFromText(path), static () => null, ignoreSidecar, CancellationToken.None);

    public Task<bool> LoadAsync(MediaInputSource source, bool ignoreSidecar = false) =>
        EnqueueLoad(() => source, static () => null, ignoreSidecar, CancellationToken.None);

    public Task<bool> LoadAsync(string path, string? backgroundPath, bool ignoreSidecar = false) =>
        EnqueueLoad(() => SourceFromText(path), () => FileBackground(backgroundPath), ignoreSidecar, CancellationToken.None);

    public Task<bool> LoadAsync(string path, IReadOnlyList<string> backgroundPaths, bool ignoreSidecar = false) =>
        EnqueueLoad(() => SourceFromText(path), () => MediaFile.SelectExplicitBackground(backgroundPaths), ignoreSidecar, CancellationToken.None);

    public Task<bool> LoadAsync(MediaInputSource source, MediaInputSource? backgroundSource, bool ignoreSidecar = false) =>
        EnqueueLoad(() => source, () => backgroundSource, ignoreSidecar, CancellationToken.None);

    /// <summary>
    /// Loads <paramref name="path"/> on the control queue; <paramref name="cancellationToken"/> cancels
    /// the load (ENG-024). See <see cref="LoadAsync(MediaInputSource, MediaInputSource?, bool, CancellationToken)"/>.
    /// </summary>
    public Task<bool> LoadAsync(string path, CancellationToken cancellationToken) =>
        LoadAsync(path, ignoreSidecar: false, cancellationToken);

    /// <inheritdoc cref="LoadAsync(string, CancellationToken)"/>
    public Task<bool> LoadAsync(string path, bool ignoreSidecar, CancellationToken cancellationToken) =>
        EnqueueLoad(() => SourceFromText(path), static () => null, ignoreSidecar, cancellationToken);

    /// <inheritdoc cref="LoadAsync(string, CancellationToken)"/>
    public Task<bool> LoadAsync(string path, string? backgroundPath, bool ignoreSidecar, CancellationToken cancellationToken) =>
        EnqueueLoad(() => SourceFromText(path), () => FileBackground(backgroundPath), ignoreSidecar, cancellationToken);

    /// <inheritdoc cref="LoadAsync(MediaInputSource, MediaInputSource?, bool, CancellationToken)"/>
    public Task<bool> LoadAsync(MediaInputSource source, CancellationToken cancellationToken) =>
        EnqueueLoad(() => source, static () => null, ignoreSidecar: false, cancellationToken);

    /// <summary>
    /// Loads media on the control queue with a cancellation token (ENG-024). Cancelled while it
    /// waits in the queue, it is skipped when its turn comes and nothing changes. Cancelled during
    /// the open, the open stops where it can (network retry delays end at once; a connect attempt
    /// in progress finishes first, at most <see cref="NetworkRetryPolicy.ConnectTimeout"/>), the
    /// previous media is already closed, and the player ends closed. Either way the task is
    /// cancelled. Cancelled after the media loaded, the load stands (the task returns
    /// <see langword="true"/>) and only the <see cref="PlayOnLoad"/> start is skipped.
    /// <see cref="Reset"/> and <see cref="Dispose()"/> cancel loads in progress or queued; such a load
    /// returns <see langword="false"/>, as from the overloads without a token.
    /// </summary>
    public Task<bool> LoadAsync(MediaInputSource source, MediaInputSource? backgroundSource, bool ignoreSidecar, CancellationToken cancellationToken) =>
        EnqueueLoad(() => source, () => backgroundSource, ignoreSidecar, cancellationToken);

    static MediaInputSource? FileBackground(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : MediaInputSource.FromFile(path);

    /// <summary>
    /// A synchronous load: on the caller's thread in its queue turn, cancelled only by Reset or
    /// Dispose. The <see cref="PlayOnLoad"/> start is queued from inside the turn, so it runs right
    /// after it and before any control issued after this call returns.
    /// </summary>
    bool LoadOnQueue(Func<MediaInputSource> source, Func<MediaInputSource?> backgroundSource, bool ignoreSidecar) =>
        ExecuteControlOperation(() =>
        {
            var lifetime = _loadLifetime.Token;
            var file = File;
            try
            {
                var input = ResolveSource(source);
                if (input is null)
                    return false;

                // Stage 060A: a web item plays in the attached web view; the call never waits for it.
                if (input.IsWebMedia)
                {
                    if (!LoadWebStart(input, out var loading, out var webGeneration))
                        return false;
                    WatchWebLoad(loading!, webGeneration);
                    return true;
                }

                if (_webActive)
                    DeactivateWeb(pause: true);

                if (!file.Load(input, backgroundSource(), ignoreSidecar, lifetime, out var loadGeneration))
                    return false;

                if (file.PlayOnLoad)
                    _ = _controlOperations.Enqueue(async () =>
                    {
                        await file.StartPlayOnLoadAsync(loadGeneration, lifetime).ConfigureAwait(false);
                        return true;
                    });

                return true;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return false;
            }
        });

    Task<bool> EnqueueLoad(
        Func<MediaInputSource> source,
        Func<MediaInputSource?> backgroundSource,
        bool ignoreSidecar,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);

        return EnqueueControlOperation(async () =>
        {
            // Read when the load runs: a Reset replaces the lifetime (and File) after cancelling it.
            var lifetime = _loadLifetime.Token;
            using var linked = cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken)
                : null;
            try
            {
                var input = ResolveSource(source);
                if (input is null)
                    return false;

                // Stage 060A: a web item plays in the attached web view; this completes when it is ready.
                if (input.IsWebMedia)
                    return await LoadWebAsync(input, linked?.Token ?? lifetime).ConfigureAwait(false);

                if (_webActive)
                    DeactivateWeb(pause: true);

                return await File.LoadAsync(input, backgroundSource(), ignoreSidecar, linked?.Token ?? lifetime).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && lifetime.IsCancellationRequested)
            {
                // Cancelled by Reset or Dispose, not by the caller.
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        });
    }

    public bool Play() => ExecuteControlOperation(() => _webActive ? WebPlay() : Controls.Play());

    public Task<bool> PlayAsync() => EnqueueControlOperation(() => _webActive ? WebPlay() : Controls.Play());

    public bool Pause() => ExecuteControlOperation(() => _webActive ? WebPause() : Controls.Pause());

    public Task<bool> PauseAsync() => EnqueueControlOperation(() => _webActive ? WebPause() : Controls.Pause());

    public bool Stop() => ExecuteControlOperation(() => _webActive ? WebStop() : Controls.Stop());

    public Task<bool> StopAsync() => EnqueueControlOperation(() => _webActive ? WebStop() : Controls.Stop());

    public bool BeginScrub() => ExecuteControlOperation(() => Controls.BeginScrub());

    public bool EndScrub() => ExecuteControlOperation(() =>
    {
        var ended = Controls.EndScrub();
        ScrubAudioMuter.OnScrubEnded();
        return ended;
    });

    public bool Seek(TimeSpan position) => Seek(position.TotalSeconds);

    public bool Seek(double seconds)
    {
        try
        {
            return ExecuteControlOperation(() => _webActive ? WebSeek(seconds) : SeekOperation(seconds, refreshPresentation: true));
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PlayerCore] Seek failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Seeks on the Core control queue, in order with every other control operation, so the
    /// caller's thread does none of the seek work (Stage 022A slice 4: seek-bar drags kept the
    /// host's UI thread busy for every mouse move). The newest request wins: a request made while
    /// another is still queued (not yet running) replaces its target, and both callers get the
    /// result of that one seek, so a host can call this for every mouse move.
    /// </summary>
    public Task<bool> SeekAsync(double seconds)
    {
        // Stage 060A: a web item seeks in its web view, in order with the other control operations.
        if (_webActive)
            return EnqueueControlOperation(() => _webActive ? WebSeek(seconds) : SeekOperation(seconds, refreshPresentation: true));

        QueuedSeek queued;
        lock (_queuedSeekGate)
        {
            if (_queuedSeek is { } waiting)
            {
                waiting.Seconds = seconds;
                return waiting.Completion.Task;
            }

            queued = new QueuedSeek(seconds);
            _queuedSeek = queued;
        }

        // Queued outside _queuedSeekGate: the admission gate is never taken under it.
        Task<bool> enqueued;
        try
        {
            enqueued = EnqueueControlOperation(() => RunQueuedSeek(queued));
        }
        catch (Exception ex)
        {
            FailQueuedSeek(queued, ex);
            throw;
        }

        // RunQueuedSeek never throws, so a faulted task means the queue refused the operation
        // (disposed): fail it, or later requests would join a seek that never runs.
        _ = enqueued.ContinueWith(
            task => FailQueuedSeek(queued, task.Exception!.InnerException ?? task.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return queued.Completion.Task;
    }

    void FailQueuedSeek(QueuedSeek queued, Exception exception)
    {
        lock (_queuedSeekGate)
        {
            if (ReferenceEquals(_queuedSeek, queued))
                _queuedSeek = null;
        }

        _ = queued.Completion.TrySetException(exception);
    }

    bool RunQueuedSeek(QueuedSeek queued)
    {
        double seconds;
        lock (_queuedSeekGate)
        {
            seconds = queued.Seconds;
            if (ReferenceEquals(_queuedSeek, queued))
                _queuedSeek = null;
        }

        try
        {
            // A drag seek of video or CD+G leaves the frame to the seek pump, which presents the scrub
            // preview itself; re-rendering here held the video lock through a vsync present and stalled
            // that preview (owner capture cdg-2: 4.3 s of seek-pump waits per minute of dragging). Audio
            // with lyrics or subtitles has no seek pump: it redraws here, or a paused drag shows nothing.
            var result = SeekOperation(seconds, refreshPresentation: !Controls.IsScrubbing || !HasSeekPump());
            _ = queued.Completion.TrySetResult(result);
            return result;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            _ = queued.Completion.TrySetException(ex);
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PlayerCore] Seek failed: {ex.Message}");
            _ = queued.Completion.TrySetResult(false);
            return false;
        }
    }

    // Video and CD+G seeks settle on the seek pump, which also presents their scrub previews.
    bool HasSeekPump() => _mediaEngine.Video?.IsOpen == true || _mediaEngine.Cdg != null;

    sealed class QueuedSeek(double seconds)
    {
        public double Seconds { get; set; } = seconds;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    bool SeekOperation(double seconds, bool refreshPresentation)
    {
        var requested = CleanPosition(seconds);
        var target = _mediaEngine.Duration > 0
            ? Math.Clamp(requested, 0, _mediaEngine.Duration)
            : requested;
        if (Controls.IsRepeatOfScrubTarget(seconds))
        {
            // The release seek of a drag at the last drag position: already there or
            // playing on from it, so nothing moves.
            RaiseSeekCompleted(requested, _mediaEngine.Position);
            return true;
        }

        var waitsForSettle = HasSeekPump();
        if (waitsForSettle)
        {
            lock (_seekCompletionGate)
            {
                _pendingSeek = new PendingSeek(requested, target, Controls.IsScrubbing);
                Volatile.Write(ref _hasPendingSeek, 1);
            }
        }

        // Silent scrubbing mutes before the seek moves the audio, so nothing of the new position
        // is heard while the drag keeps moving. A slow seek (a network stream) holds the unmute
        // until it returns, so the drag requests queued behind it are not heard either.
        var trackedScrubSeek = Controls.IsScrubbing && ScrubAudioMuter.OnScrubSeek();
        bool success;
        try
        {
            success = Controls.Seek(seconds);
        }
        finally
        {
            if (trackedScrubSeek)
                ScrubAudioMuter.OnScrubSeekFinished();
        }

        if (!success)
        {
            ClearPendingSeek();
            return false;
        }

        if (refreshPresentation)
            _presentationCoordinator.RefreshCurrentPosition();
        if (!waitsForSettle)
        {
            RaiseSeekCompleted(requested, _mediaEngine.Position);
            return true;
        }

        TryCompletePendingSeek(_mediaEngine.Position, SeekImmediateCompletionToleranceSeconds, isSettlement: false);
        return true;
    }

    public bool SelectSubtitleTrack(string? trackId)
    {
        var selected = _mediaEngine.SelectSubtitleTrack(trackId);
        if (selected)
            RequestPresentationRefresh();

        return selected;
    }

    public TimeSpan AdjustAudioSyncOffset(int steps) => TimeSpan.FromSeconds(ApplySyncOffset(_mediaEngine.AdjustAudioVideoOffset(steps * SyncAdjustmentStep.TotalSeconds)));

    public TimeSpan AdjustCdgSyncOffset(int steps) => TimeSpan.FromSeconds(ApplySyncOffset(_mediaEngine.AdjustCdgOffset(steps * SyncAdjustmentStep.TotalSeconds)));

    public TimeSpan AdjustSubtitleSyncOffset(int steps) => TimeSpan.FromSeconds(ApplySyncOffset(_mediaEngine.AdjustSubtitleOffset(steps * SyncAdjustmentStep.TotalSeconds)));

    public void ResetSyncOffsets()
    {
        _mediaEngine.ResetSyncOffsets();
        RequestPresentationRefresh();
    }

    public void Close()
    {
        CancelPendingNetworkOpen();
        _ = ExecuteControlOperation(() =>
        {
            DeactivateWeb(pause: true);
            File.Close();
            return true;
        });
    }

    /// <summary>
    /// Runs a synchronous API call in its queue turn on the caller's thread. Only taking the turn is
    /// under the admission gate; the wait for it and the operation are not (ENG-024), so a long
    /// synchronous call never blocks asynchronous callers, which only queue.
    /// </summary>
    T ExecuteControlOperation<T>(Func<T> operation)
    {
        PlayerOperationQueue.ExclusiveTurn turn;
        lock (_operationAdmissionGate)
        {
            ThrowIfResetting();
            turn = _controlOperations.BeginExclusiveTurn();
        }

        // A synchronous call runs on the caller's thread, which belongs to no player: what the
        // operation raises, and the workers it starts, belong to this one (ENG-025).
        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        return turn.Run(operation);
    }

    // The admission gate is held only to check the lifecycle and write to the queue, never for
    // the operation: an async call never waits for a long one.
    Task<T> EnqueueControlOperation<T>(Func<T> operation)
    {
        ThrowIfResetting();
        lock (_operationAdmissionGate)
        {
            ThrowIfResetting();
            return _controlOperations.Enqueue(operation);
        }
    }

    Task<T> EnqueueControlOperation<T>(Func<Task<T>> operation)
    {
        ThrowIfResetting();
        lock (_operationAdmissionGate)
        {
            ThrowIfResetting();
            return _controlOperations.Enqueue(operation);
        }
    }

    void DispatchControlOperation(Action operation) =>
        _ = _controlOperations.Enqueue(operation);

    void ThrowIfResetting()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _resetting) != 0)
            throw new InvalidOperationException("Media control operations are unavailable while the player is resetting.");
    }

    double ApplySyncOffset(double seconds)
    {
        RequestPresentationRefresh();
        return seconds;
    }

    /// <summary>
    /// Redraws the current position after a host setter changed what is shown (ENG-039): on the
    /// control queue, in order with seeks, and coalesced, so a burst of changes redraws once and
    /// the host's thread never waits for a present (a present stuck in the renderer froze the UI).
    /// </summary>
    void RequestPresentationRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _presentationRefreshQueued, 1) != 0)
            return;

        var queued = _controlOperations.Enqueue(() =>
        {
            Volatile.Write(ref _presentationRefreshQueued, 0);
            if (!_disposed && !_sessionGraphFreed)
                _presentationCoordinator.RefreshCurrentPosition();
        });

        // Refused (the queue is being replaced or disposed): let the next change ask again.
        if (queued.IsFaulted)
            Volatile.Write(ref _presentationRefreshQueued, 0);
    }

    public bool AttachPresentationSurface(MediaPresentationSurfaceDescriptor surface)
    {
        if (_disposed || surface is null || !surface.IsValid)
            return false;

        // Surface calls arrive on the host's UI thread and can create the device or start the
        // render loop: attribute what they raise (and start) to this player.
        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        lock (_surfaceGate)
        {
            if (_surfacesHeld)
            {
                // The graph is being rebuilt: kept, and attached to the new graph when it is ready.
                _presentationSurfaces[surface.Id] = surface;
                return true;
            }

            var attached = _presentationCoordinator.AttachPresentationSurface(surface);
            if (attached)
                _presentationSurfaces[surface.Id] = surface;

            return attached;
        }
    }

    public bool ResizePresentationSurface(string surfaceId, int pixelWidth, int pixelHeight)
    {
        if (_disposed || string.IsNullOrWhiteSpace(surfaceId) || pixelWidth <= 0 || pixelHeight <= 0)
            return false;

        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        lock (_surfaceGate)
        {
            if (!_presentationSurfaces.TryGetValue(surfaceId, out var surface))
                return false;

            if (surface.PixelWidth == pixelWidth && surface.PixelHeight == pixelHeight)
                return true;

            surface = surface.WithSize(pixelWidth, pixelHeight);
            if (_surfacesHeld)
            {
                // A held surface keeps its newest size for the reattach.
                _presentationSurfaces[surface.Id] = surface;
                return true;
            }

            var resized = _presentationCoordinator.ResizePresentationSurface(surface.Id, pixelWidth, pixelHeight);
            if (resized)
                _presentationSurfaces[surface.Id] = surface;

            return resized;
        }
    }

    public bool SetPresentationSurfaceLiveResize(string surfaceId, bool isResizing)
    {
        if (_disposed || string.IsNullOrWhiteSpace(surfaceId))
            return false;

        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        lock (_surfaceGate)
        {
            return _presentationSurfaces.ContainsKey(surfaceId)
                && (_surfacesHeld || _presentationCoordinator.SetPresentationSurfaceLiveResize(surfaceId, isResizing));
        }
    }

    public bool DetachPresentationSurface(string surfaceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(surfaceId))
            return false;

        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        lock (_surfaceGate)
        {
            if (_surfacesHeld)
                return _presentationSurfaces.Remove(surfaceId);

            var detached = _presentationCoordinator.DetachPresentationSurface(surfaceId);
            if (detached)
                _ = _presentationSurfaces.Remove(surfaceId);

            return detached;
        }
    }

    /// <summary>
    /// Before the graph is freed: the surfaces stay registered with the player but no longer reach
    /// a coordinator, so host calls during the rebuild only update them.
    /// </summary>
    void HoldPresentationSurfaces()
    {
        lock (_surfaceGate)
            _surfacesHeld = true;
    }

    /// <summary>
    /// Attaches the held surfaces, at their latest size, to the new graph's coordinator. A surface
    /// the new coordinator refuses is dropped, as a refused attach is.
    /// </summary>
    void ReattachHeldPresentationSurfaces()
    {
        lock (_surfaceGate)
        {
            // A Dispose that gave up waiting for this rebuild has released the surfaces already.
            if (_disposed)
                return;

            KeyValuePair<string, MediaPresentationSurfaceDescriptor>[] held = [.. _presentationSurfaces];
            _presentationSurfaces.Clear();
            _surfacesHeld = false;
            foreach (var kvp in held)
            {
                try
                {
                    if (_presentationCoordinator.AttachPresentationSurface(kvp.Value))
                        _presentationSurfaces[kvp.Key] = kvp.Value;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[PlayerCore] Reattaching surface {kvp.Key} failed: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Detaches every surface from the coordinator and forgets it, as the host's own detach calls
    /// would (they are not serialized with control operations either).
    /// </summary>
    void DetachPresentationSurfacesForDispose()
    {
        lock (_surfaceGate)
        {
            if (!_surfacesHeld)
            {
                foreach (var surfaceId in _presentationSurfaces.Keys.ToArray())
                {
                    try { _ = _presentationCoordinator.DetachPresentationSurface(surfaceId); }
                    catch (Exception ex) { Debug.WriteLine($"[PlayerCore] Detaching surface {surfaceId} failed: {ex.Message}"); }
                }
            }

            _presentationSurfaces.Clear();
            _surfacesHeld = true;
        }
    }

    static string[] ResolveNativeLibraryPaths(IEnumerable<string> nativeLibraryPaths)
    {
        var resolvedPaths = nativeLibraryPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var path in resolvedPaths)
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException($"Native library path does not exist: {path}");

        return resolvedPaths;
    }

    /// <summary>
    /// How long <see cref="Reset"/> waits for the operation in progress (after cancelling loads)
    /// before it gives up and returns <see langword="false"/>.
    /// </summary>
    internal TimeSpan ResetWaitTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long <see cref="Dispose()"/> waits for the operation in progress (after cancelling loads)
    /// before it returns and leaves the teardown to the control queue.
    /// </summary>
    internal TimeSpan DisposeWaitTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Frees the session graph and builds a new one from <paramref name="configuration"/>; the
    /// surfaces are kept and reattached, nothing is loaded, and the runtime settings (volume, pitch,
    /// tempo, normalization, equalizer, loop, base visual transform, display options) start from their
    /// defaults again. Each of those that had changed raises its change event once, on the control
    /// queue after Reset returns (ENG-024).
    /// </summary>
    /// <remarks>
    /// Threading (ENG-024): blocks the caller. Loads in progress or queued are cancelled (they return
    /// <see langword="false"/>); Reset then waits for the operations queued before it, at most 5 s.
    /// If they have not finished by then (a network connect attempt in progress), Reset gives up,
    /// raises a Warning diagnostic and returns <see langword="false"/>: nothing was rebuilt and the
    /// player is usable. Calls made while it runs throw <see cref="InvalidOperationException"/>.
    /// It throws <see cref="InvalidOperationException"/> from inside a control operation or an event
    /// handler raised in one (it would wait for itself); schedule it after the handler returns.
    /// When the new graph cannot be built it throws, and the player stays rebuildable: control calls
    /// throw <see cref="ObjectDisposedException"/> until a later Reset succeeds.
    /// </remarks>
    public bool Reset(MediaPlayerConfiguration configuration, IEnumerable<string> nativeLibraryPaths)
    {
        var resolvedNativeLibraryPaths = ResolveNativeLibraryPaths(nativeLibraryPaths);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_controlOperations.IsExecutingOperation)
            throw new InvalidOperationException("Reset cannot run from inside a media control operation or event handler.");

        // Stage 060A: a web item ends with the session it was loaded into; the attached web player stays attached.
        DeactivateWeb(pause: true);

        ResetChanges? changes;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PlayerOperationQueue oldOperations;
            PlayerOperationQueue.ExclusiveTurn turn;
            lock (_operationAdmissionGate)
            {
                oldOperations = _controlOperations;
                if (oldOperations.IsExecutingOperation)
                    throw new InvalidOperationException("Reset cannot run from inside a media control operation or event handler.");

                turn = oldOperations.BeginExclusiveTurn();
                Volatile.Write(ref _resetting, 1);
            }

            var turnTaken = false;
            try
            {
                _loadLifetime.Cancel();
                if (!turn.TryWait(ResetWaitTimeout))
                {
                    // Nothing was torn down. Loads queued from now on are not cancelled.
                    _loadLifetime = new CancellationTokenSource();
                    using var owner = DiagnosticRouter.EnterOwner(this);
                    DiagnosticRouter.Raise(
                        MediaDiagnosticLevel.Warning,
                        "PlayerCore",
                        $"Reset gave up after {ResetWaitTimeout.TotalSeconds:0.#} s waiting for the operation in progress; the player was not reset.");
                    return false;
                }

                turnTaken = true;
                using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
                changes = turn.Run(() => ResetCore(configuration, resolvedNativeLibraryPaths));
            }
            finally
            {
                if (turnTaken)
                    oldOperations.Dispose();
                Volatile.Write(ref _resetting, 0);
            }
        }

        RaiseResetChanges(changes);
        return true;
    }

    ResetChanges? ResetCore(MediaPlayerConfiguration configuration, IReadOnlyList<string> resolvedNativeLibraryPaths)
    {
        // Discard the prepared-next item (its analysis ran on the old engine).
        try { ClearPreparedNextForLifecycle(); } catch { }
        // After a failed Reset there is no live graph to compare with.
        var before = _sessionGraphFreed ? null : TryCaptureResetChanges();
        // Loads queued behind Reset run on the new graph and must not inherit the cancellation.
        var previousLifetime = _loadLifetime;
        _loadLifetime = new CancellationTokenSource();
        try
        {
            RebuildSessionGraph(configuration, resolvedNativeLibraryPaths, keepOperationQueue: false, restoreSettings: null);
        }
        finally
        {
            // The operation that used it has returned (this runs in its turn) and the old graph is
            // torn down, so nothing waits on it any more (ENG-034). Reset's give-up path cannot
            // dispose it: the running open may still wait on it.
            previousLifetime.Dispose();
        }

        return before;
    }

    /// <summary>
    /// Closes the media, frees the session graph and builds a new one from
    /// <paramref name="configuration"/> (Reset, and SetModeAsync with another mode). The host's
    /// surfaces are held meanwhile and reattached to the new graph.
    /// </summary>
    /// <param name="configuration">The configuration the new graph is built from.</param>
    /// <param name="resolvedNativeLibraryPaths">The folders searched for the native libraries.</param>
    /// <param name="keepOperationQueue">
    /// Keeps the control queue: a mode switch runs on it, and the calls queued behind the switch
    /// must run after it. Reset replaces it.
    /// </param>
    /// <param name="restoreSettings">
    /// Applied to the new graph before its events are forwarded to the host.
    /// </param>
    void RebuildSessionGraph(
        MediaPlayerConfiguration configuration,
        IReadOnlyList<string> resolvedNativeLibraryPaths,
        bool keepOperationQueue,
        Action? restoreSettings)
    {
        // ENG-025: the new graph's threads and tasks (and the control queue a Reset creates)
        // inherit this player as their diagnostic owner.
        using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
        TearDownSessionGraph();

        var oldOperations = _controlOperations;
        (object Services, IMediaEngine Engine, IMediaPresentationCoordinator Coordinator, MediaControls Controls) freed =
            (_serviceProvider, _mediaEngine, _presentationCoordinator, Controls);
        try
        {
            using (CaptureStartupDiagnostics())
                CreateSessionGraph(configuration, resolvedNativeLibraryPaths, keepOperationQueue ? oldOperations : null, restoreSettings);
        }
        catch
        {
            // The old graph is gone. Keep the player rebuildable: the surfaces stay held (a retried
            // Reset reattaches them) and Reset gets a fresh operation queue (the old one is disposed
            // when Reset returns). Until then control calls fail with ObjectDisposedException.
            if (!keepOperationQueue && ReferenceEquals(_controlOperations, oldOperations))
                _controlOperations = new PlayerOperationQueue("FatzMedia.Video");

            // Free what the failed build created; the rest was freed above, so neither a retried
            // rebuild nor Dispose frees it again (ENG-024).
            if (!ReferenceEquals(Controls, freed.Controls))
                try { Controls.Dispose(); } catch { }
            if (!ReferenceEquals(_presentationCoordinator, freed.Coordinator))
                try { _presentationCoordinator.Dispose(); } catch { }
            if (!ReferenceEquals(_mediaEngine, freed.Engine))
                try { _mediaEngine.Dispose(); } catch { }
            if (!ReferenceEquals(_serviceProvider, freed.Services))
                try { (_serviceProvider as IDisposable)?.Dispose(); } catch { }
            throw;
        }

        _sessionGraphFreed = false;

        ApplyVideoFrameTiming();
        ReattachHeldPresentationSurfaces();
        StartAudioDeviceMonitor();
    }

    /// <summary>Holds the surfaces, then stops and closes the media, unsubscribes, and disposes the session graph.</summary>
    void TearDownSessionGraph()
    {
        HoldPresentationSurfaces();
        if (_sessionGraphFreed)
            return;

        try { _fadeRunner.Cancel(); } catch { }
        try { ScrubAudioMuter.OnScrubEnded(); } catch { }
        FreeSessionGraph(stopPlayback: false);
    }

    /// <summary>
    /// The one teardown of the session graph, shared by Reset, mode switches and Dispose: closes
    /// the media, unsubscribes every player handler (including the device-recovery reopen) and
    /// disposes the graph, once.
    /// </summary>
    /// <param name="stopPlayback">Stops the transport before closing (Dispose).</param>
    void FreeSessionGraph(bool stopPlayback)
    {
        if (_sessionGraphFreed)
            return;

        _sessionGraphFreed = true;
        DetachOutputLevelSource();
        if (stopPlayback)
            try { _ = Controls.Stop(); } catch { }
        try { File.Close(); } catch { }

        try { Controls.MediaEnded -= OnControlsMediaEnded; } catch { }
        try { Controls.MediaStarted -= OnControlsMediaStarted; } catch { }
        try { Controls.MediaStopped -= OnControlsMediaStopped; } catch { }
        try { UnsubscribeNewSessionEvents(); } catch { }
        try { UnsubscribeNetworkEvents(); } catch { }
        try { UnsubscribeSeekCompletionSources(); } catch { }
        try { _positionNotifier.PositionChanged -= OnPositionNotifierChanged; } catch { }
        try { _positionNotifier.Dispose(); } catch { }
        ClearPendingSeek();
        try { _presentationCoordinator.FramePresented -= OnPresentationFramePresented; } catch { }
        try { _presentationCoordinator.DeviceRecovered -= OnPresentationDeviceRecovered; } catch { }
        try { _presentationCoordinator.DeviceRecoveryFailed -= OnPresentationDeviceRecoveryFailed; } catch { }
        try { DiagnosticRouter.DiagnosticOccurred -= OnDiagnosticOccurred; } catch { }
        try
        {
            if (_mediaEngine is IMediaErrorSource errorSource)
                errorSource.ErrorOccurred -= OnEngineErrorOccurred;
        }
        catch { }

        StopAudioDeviceMonitor();

        try { Controls.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[PlayerCore] Controls dispose failed: {ex.Message}"); }
        try { _presentationCoordinator.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[PlayerCore] Presentation coordinator dispose failed: {ex.Message}"); }
        try { _mediaEngine.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[PlayerCore] Media engine dispose failed: {ex.Message}"); }
        try { (_serviceProvider as IDisposable)?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[PlayerCore] Service provider dispose failed: {ex.Message}"); }
    }

    void StartAudioDeviceMonitor()
    {
        try
        {
            _audioDeviceMonitor = ResolveAudioDeviceMonitor();
            if (_audioDeviceMonitor != null)
            {
                _audioDeviceMonitor.DeviceChanged += OnAudioDeviceMonitorChanged;
                _audioDeviceMonitor.Start();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PlayerCore] Audio device monitor failed to start: {ex.Message}");
        }
    }

    void StopAudioDeviceMonitor()
    {
        if (_audioDeviceMonitor == null)
            return;

        try { _audioDeviceMonitor.DeviceChanged -= OnAudioDeviceMonitorChanged; } catch { }
        try { _audioDeviceMonitor.Stop(); } catch { }
        try { _audioDeviceMonitor.Dispose(); } catch { }
        _audioDeviceMonitor = null;
    }

    /// <summary>Creates the engine, presentation and control objects and subscribes to them.</summary>
    [MemberNotNull(nameof(_serviceProvider), nameof(_mediaEngine), nameof(_acceptedTypes), nameof(Effects), nameof(CdgVisuals),
        nameof(_presentationCoordinator), nameof(Controls), nameof(File), nameof(_controlOperations), nameof(_positionNotifier))]
    void CreateSessionGraph(
        MediaPlayerConfiguration configuration,
        IReadOnlyList<string> resolvedNativeLibraryPaths,
        PlayerOperationQueue? operations = null,
        Action? restoreSettings = null)
    {
        _configuration = configuration;
        _nativeLibraryPaths = resolvedNativeLibraryPaths;
        _serviceProvider = _platformFactory.CreateServiceProvider(configuration, resolvedNativeLibraryPaths);

        _mediaEngine = _serviceProvider.GetRequiredService<IMediaEngine>();
        var archiveService = _serviceProvider.GetRequiredService<IArchiveService>();

        _acceptedTypes = AcceptedMediaTypes.FromCurrentRuntime();
        Effects = new MediaEffects(_mediaEngine);
        CdgVisuals = new CdgVisuals(_mediaEngine);
        _presentationCoordinator = CreatePresentationCoordinator(configuration);
        Controls = new MediaControls(_mediaEngine, _presentationCoordinator, DispatchControlOperation);
        File = new MediaFile(
            _mediaEngine,
            _presentationCoordinator,
            Controls,
            Effects,
            CdgVisuals,
            archiveService,
            configuration.ResetPitchOnMediaLoad,
            configuration.ResetTempoOnMediaLoad);
        _controlOperations = operations ?? new PlayerOperationQueue("FatzMedia.Video");
        _positionNotifier = CreatePositionNotifier();

        // The carried settings, then the mode and the host's options, before the events below are
        // forwarded: building a graph raises no host events.
        restoreSettings?.Invoke();
        ApplyModeToSessionGraph();

        // Subscribe internal events
        Controls.MediaEnded += OnControlsMediaEnded;
        Controls.MediaStarted += OnControlsMediaStarted;
        Controls.MediaStopped += OnControlsMediaStopped;
        SubscribeNewSessionEvents();
        SubscribeNetworkEvents();
        AttachOutputLevelSource();
        _presentationCoordinator.FramePresented += OnPresentationFramePresented;
        _presentationCoordinator.DeviceRecovered += OnPresentationDeviceRecovered;
        _presentationCoordinator.DeviceRecoveryFailed += OnPresentationDeviceRecoveryFailed;
        if (_mediaEngine is IMediaErrorSource reinitErrorSource)
            reinitErrorSource.ErrorOccurred += OnEngineErrorOccurred;
        DiagnosticRouter.DiagnosticOccurred += OnDiagnosticOccurred;
    }

    // The video pipeline lives as long as the engine, so the setting holds across media; Reset
    // creates a new engine and applies it again.
    void ApplyVideoFrameTiming()
    {
        if (_mediaEngine is IVideoFrameTimingControl control)
            control.FrameTiming = VideoFrameTiming;
    }

    /// <summary>
    /// Stops playback and frees the player.
    /// </summary>
    /// <remarks>
    /// Threading (ENG-024): loads in progress or queued are cancelled (they return
    /// <see langword="false"/>), then Dispose waits for the operations queued before it, at most
    /// 2 s, and tears down on the caller's thread. If they have not finished by then (a network
    /// connect attempt in progress), Dispose detaches the surfaces and returns: the player rejects
    /// every call from then on, and the teardown runs on the control queue as soon as that operation
    /// ends, so the engine may be freed shortly after Dispose returned. It throws
    /// <see cref="InvalidOperationException"/> from inside a control operation or an event handler
    /// raised in one (it would wait for itself); a UI-thread callback or task started there runs
    /// outside it once the handler returned, and may dispose. Calling it again does nothing.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
            return;

        if (_controlOperations.IsExecutingOperation)
            throw new InvalidOperationException("Dispose cannot run from inside a media control operation or event handler.");

        // A network open or read blocked inside FFmpeg is aborted first, so teardown does not wait
        // for its timeout (039A).
        CancelPendingNetworkOpen();

        lock (_lifecycleGate)
        {
            if (_disposed)
                return;

            PlayerOperationQueue operations;
            PlayerOperationQueue.ExclusiveTurn turn;
            lock (_operationAdmissionGate)
            {
                operations = _controlOperations;
                if (operations.IsExecutingOperation)
                    throw new InvalidOperationException("Dispose cannot run from inside a media control operation or event handler.");

                turn = operations.BeginExclusiveTurn();
                Volatile.Write(ref _resetting, 1);
            }

            try { _loadLifetime.Cancel(); } catch { }
            if (!turn.TryWait(DisposeWaitTimeout))
            {
                DisposeLater(operations);
                GC.SuppressFinalize(this);
                return;
            }

            var teardownRan = false;
            using var diagnosticOwner = DiagnosticRouter.EnterOwner(this);
            try
            {
                _ = turn.Run(() =>
                {
                    teardownRan = true;
                    DisposeCore();
                    return true;
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlayerCore] Dispose failed: {ex.Message}");
                if (!teardownRan)
                    DisposeCore();
            }
            finally
            {
                operations.Dispose();
                _disposed = true;
                // The teardown's own diagnostics are delivered (bounded); nothing after this.
                _diagnosticEvents.Dispose();
                GC.SuppressFinalize(this);
            }
        }
    }

    /// <summary>
    /// Dispose gave up waiting (ENG-024): reject calls now, free the host's surfaces now (the host may
    /// destroy their windows), and tear down on the queue once the operation in progress ends.
    /// </summary>
    void DisposeLater(PlayerOperationQueue operations)
    {
        _disposed = true;
        using (DiagnosticRouter.EnterOwner(this))
        {
            DiagnosticRouter.Raise(
                MediaDiagnosticLevel.Warning,
                "PlayerCore",
                $"Dispose did not get its turn within {DisposeWaitTimeout.TotalSeconds:0.#} s; the player is closed and finishes freeing itself when the operation in progress ends.");
        }

        // That warning is the last diagnostic the host sees: the operation still running and the
        // deferred teardown below belong to a disposed player.
        _diagnosticEvents.Dispose();

        DetachPresentationSurfacesForDispose();
        _ = operations.Enqueue(() =>
        {
            try
            {
                DisposeCore();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[PlayerCore] Deferred dispose failed: {ex.Message}");
            }

            // From inside its own operation, the queue finishes after this returns.
            operations.Dispose();
        });
    }

    void DisposeCore()
    {
        try
        {
            if (_preparedNext.Snapshot.Source?.FilePath is { } preparedPath)
                FfmpegAudioFallback.Release(preparedPath);
        }
        catch { }
        try { _preparedNext.Dispose(); } catch { }
        try { _fadeRunner.Cancel(); } catch { }
        try { ScrubAudioMuter.Dispose(); } catch { }
        try { SwapWebPlayer(null); } catch { }
        FreeSessionGraph(stopPlayback: true);
    }

    /// <param name="RequestedSeconds">The position the caller asked for.</param>
    /// <param name="TargetSeconds">The position the seek was sent to: the seek is complete once the engine is there.</param>
    /// <param name="DuringScrub">
    /// The seek was requested during a scrub, so a video settle may land on the previewed frame
    /// rather than the target (035A).
    /// </param>
    readonly record struct PendingSeek(double RequestedSeconds, double TargetSeconds, bool DuringScrub);
}
