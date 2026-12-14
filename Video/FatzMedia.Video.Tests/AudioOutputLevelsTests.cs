using FatzMedia.Video.Controllers;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Audio;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Threading;
using FatzMedia.Video.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace FatzMedia.Video.Tests;

/// <summary>
/// <see cref="PlayerCore.TryGetAudioOutputLevels"/>: the session graph's engine measures its output; nothing to read
/// without one, during a rebuild or after Dispose. The FatzAudio engine's own measurement is in the native tests.
/// </summary>
public sealed class AudioOutputLevelsTests
{
    [Fact]
    public void Levels_ComeFromTheEngine()
    {
        var engine = new MeteredEngine { Levels = new AudioOutputLevels(0.5f, 0.25f, 0.3f, 0.1f) };
        using var factory = new MeteredPlatformFactory(() => engine);
        using var player = new PlayerCore(factory, MediaPlayerConfiguration.Auto, []);

        Assert.True(player.TryGetAudioOutputLevels(out var levels));

        Assert.Equal(new AudioOutputLevels(0.5f, 0.25f, 0.3f, 0.1f), levels);
        Assert.Equal(0.5f, levels.Peak);
        Assert.Equal(0.3f, levels.Rms);
        Assert.False(levels.IsSilent);
    }

    [Fact]
    public void Levels_WhenTheEngineCannotMeasure_AreSilentAndFalse()
    {
        var engine = new MeteredEngine { Levels = null };
        using var factory = new MeteredPlatformFactory(() => engine);
        using var player = new PlayerCore(factory, MediaPlayerConfiguration.Auto, []);

        Assert.False(player.TryGetAudioOutputLevels(out var levels));
        Assert.True(levels.IsSilent);
        Assert.Equal(default, levels);
    }

    [Fact]
    public void Levels_WithAnEngineThatHasNoMeter_AreFalse()
    {
        using var factory = new MeteredPlatformFactory(() => new SilentAudioEngine());
        using var player = new PlayerCore(factory, MediaPlayerConfiguration.Auto, []);

        Assert.False(player.TryGetAudioOutputLevels(out var levels));
        Assert.True(levels.IsSilent);
    }

    [Fact]
    public void Levels_InBackgroundMode_AreFalse_WithoutCreatingAnEngine()
    {
        var created = 0;
        using var factory = new MeteredPlatformFactory(() =>
        {
            created++;
            return new MeteredEngine { Levels = new AudioOutputLevels(1, 1, 1, 1) };
        });
        using var player = new PlayerCore(factory, new MediaPlayerConfiguration { Mode = MediaPlayerMode.Background }, []);

        Assert.False(player.TryGetAudioOutputLevels(out _));
        Assert.Equal(0, created);
    }

    [Fact]
    public void Levels_AfterDispose_AreFalse_AndDoNotTouchTheEngine()
    {
        var engine = new MeteredEngine { Levels = new AudioOutputLevels(0.5f, 0.5f, 0.5f, 0.5f) };
        using var factory = new MeteredPlatformFactory(() => engine);
        var player = new PlayerCore(factory, MediaPlayerConfiguration.Auto, []);
        Assert.True(player.TryGetAudioOutputLevels(out _));
        var reads = engine.Reads;

        player.Dispose();

        Assert.False(player.TryGetAudioOutputLevels(out var levels));
        Assert.True(levels.IsSilent);
        Assert.Equal(reads, engine.Reads);
        Assert.True(engine.Disposed);
    }

    [Fact]
    public void Levels_AfterReset_ComeFromTheNewEngine()
    {
        var first = new MeteredEngine { Levels = new AudioOutputLevels(0.1f, 0.1f, 0.1f, 0.1f) };
        var second = new MeteredEngine { Levels = new AudioOutputLevels(0.9f, 0.9f, 0.9f, 0.9f) };
        var engines = new Queue<MeteredEngine>([first, second]);
        using var factory = new MeteredPlatformFactory(engines.Dequeue);
        using var player = new PlayerCore(factory, MediaPlayerConfiguration.Auto, []);
        Assert.True(player.TryGetAudioOutputLevels(out var before));

        Assert.True(player.Reset(MediaPlayerConfiguration.Auto, []));

        Assert.True(player.TryGetAudioOutputLevels(out var after));
        Assert.Equal(0.1f, before.Peak);
        Assert.Equal(0.9f, after.Peak);
        Assert.True(first.Disposed);
    }

    /// <summary>An engine that plays nothing and reports fixed output levels (null: it cannot measure).</summary>
    sealed class MeteredEngine : IAudioEngine, IAudioOutputLevelSource
    {
#pragma warning disable CS0067 // the engine events are not used here
        public event EventHandler<AudioEngineState>? StateChanged;
        public event EventHandler? Opened;
        public event EventHandler? Closed;
        public event EventHandler<double>? PositionChanged;
        public event EventHandler? PlaybackEnded;
        public event EventHandler<double>? NormalizationGainChanged;
#pragma warning restore CS0067

        public AudioOutputLevels? Levels { get; init; }
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }

        public AudioEngineState State => AudioEngineState.Stopped;
        public bool Normalize { get; set; }
        public double NormalizationGain => 1;
        public bool IsNormalizationReady => true;
        public double Duration => 0;
        public double Position { get; set; }
        public int CurrentTempo => 0;

        public bool TryGetOutputLevels(out AudioOutputLevels levels)
        {
            Reads++;
            levels = Levels ?? default;
            return Levels is not null;
        }

        public Task<double> AnalyzePeakQuickAsync(CancellationToken cancellationToken) => Task.FromResult(0.0);
        public Task<double> AnalyzePeakAsync(CancellationToken cancellationToken) => Task.FromResult(0.0);
        public bool Init(int sampleRate = 44100) => true;
        public bool Open(string filePath) => false;
        public bool Open(IArchiveEntryInfo archiveEntry) => false;
        public bool Play() => false;
        public bool Pause() => false;
        public bool Stop() => false;
        public void Close()
        {
        }

        public void SetVolume(double volume01)
        {
        }

        public void SetPitch(int semitones)
        {
        }

        public void SetTempo(int percent)
        {
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>The real service provider with the given engine and no native libraries or device monitor.</summary>
    sealed class MeteredPlatformFactory(Func<IAudioEngine> createEngine) : IPlatformFactory, IDisposable
    {
        readonly NullPresentationCoordinator _coordinator = new();

        public void Dispose() => _coordinator.Dispose();

        public string LastNativeLoadMessage => string.Empty;

        public VideoDecodeCapabilities GetVideoDecodeCapabilities() => VideoDecodeCapabilities.Create([], []);

        public IMediaPresentationCoordinator CreatePresentationCoordinator(IMediaEngine mediaEngine, MediaPlayerConfiguration configuration) => _coordinator;

        public IServiceProvider CreateServiceProvider(MediaPlayerConfiguration configuration, IReadOnlyList<string> nativeLibraryPaths) =>
            PlayerServiceProvider.Create(configuration with { AudioEngineFactory = new EngineFactory(createEngine) }, nativeLibraryPaths, new PlatformServices());

        sealed class EngineFactory(Func<IAudioEngine> create) : IAudioEngineFactory
        {
            public string Name => "Metered";

            public IAudioEngine Create(MediaPlayerConfiguration configuration) => create();
        }

        sealed class PlatformServices : IPlatformServices
        {
            public void EnsureNativeLibrariesLoaded(IReadOnlyList<string> nativeLibraryPaths)
            {
            }

            public void AddPlatformServices(IServiceCollection services, MediaPlayerConfiguration configuration)
            {
                _ = services.AddSingleton<IPrecisionWaiterFactory>(new SystemPrecisionWaiterFactory());
                _ = services.AddSingleton<IVideoPipelinePlatformServices>(new FixedRefreshServices());
                _ = services.AddSingleton<IVideoHardwareAccelerationServices>(SoftwareOnlyVideoHardwareAccelerationServices.Instance);
            }
        }

        sealed class FixedRefreshServices : IVideoPipelinePlatformServices
        {
            public double GetPresentationRefreshIntervalSeconds() => 1.0 / 60;
        }
    }
}
