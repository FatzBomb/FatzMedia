using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Audio;
using FatzMedia.Video.Core.Audio.Fade;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Subtitle;
using FatzMedia.Video.Pipeline;
using Microsoft.Extensions.DependencyInjection;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// The FatzAudio engine (037A slice 2) on the real FatzAudio native library built from Audio/
/// (FatzAudioNativeDir), playing to FatzAudio's null output device. Timing is real time, so waits are
/// generous. Linux and Windows (<see cref="FatzAudioNativeGroup.CanRun"/>); a real device is the owner's smoke.
/// </summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class FatzAudioEngineNativeTests : IDisposable
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    readonly string _root = Directory.CreateTempSubdirectory("fbm-fatzaudio-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void OpenPlaySeekPauseStop_FollowTheClock()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "tone.wav", new FatzAudioTestMedia.Section(6));
        using var engine = CreateEngine();
        List<AudioEngineState> states = [];
        engine.StateChanged += (_, state) => { lock (states) states.Add(state); };

        Assert.True(engine.Open(wav));
        Assert.InRange(engine.Duration, 5.99, 6.01);
        Assert.Equal(AudioEngineState.Stopped, engine.State);

        Assert.True(engine.Play());
        Assert.Equal(AudioEngineState.Playing, engine.State);
        var positions = Sample(engine, TimeSpan.FromMilliseconds(600));
        for (var i = 1; i < positions.Count; i++)
            Assert.True(positions[i] >= positions[i - 1], $"Position went back: {positions[i - 1]:F4} -> {positions[i]:F4}");
        Assert.True(positions[^1] - positions[0] > 0.3, $"Position barely moved: {positions[0]:F3} -> {positions[^1]:F3}");

        engine.Position = 3.0;
        Assert.InRange(engine.Position, 2.95, 3.1);
        Thread.Sleep(300);
        Assert.InRange(engine.Position, 3.0, 3.5);

        Assert.True(engine.Pause());
        Assert.Equal(AudioEngineState.Paused, engine.State);
        Thread.Sleep(150); // the device buffer drains, then the clock holds
        var paused = engine.Position;
        Thread.Sleep(200);
        Assert.Equal(paused, engine.Position, 3);

        Assert.True(engine.Stop());
        Assert.Equal(AudioEngineState.Stopped, engine.State);
        Assert.InRange(engine.Position, 0, 0.01);
        lock (states)
            Assert.Equal([AudioEngineState.Playing, AudioEngineState.Paused, AudioEngineState.Stopped], states);
    }

    [Fact]
    public void Loop_RaisesPlaybackEndedOncePerWrapWhilePlaying_ThenEndsWhenTurnedOff()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "short.wav", new FatzAudioTestMedia.Section(0.6));
        using var engine = CreateEngine();
        var ends = new BlockingCollection<AudioEngineState>();
        engine.PlaybackEnded += (_, _) => ends.Add(engine.State);
        ((IAudioLoopControl)engine).LoopPlayback = true;

        Assert.True(engine.Open(wav));
        Assert.True(engine.Play());
        Assert.True(ends.TryTake(out var first, Timeout));
        Assert.True(ends.TryTake(out var second, Timeout));
        Assert.Equal(AudioEngineState.Playing, first);
        Assert.Equal(AudioEngineState.Playing, second);
        Assert.Equal(AudioEngineState.Playing, engine.State);

        ((IAudioLoopControl)engine).LoopPlayback = false;
        // A wrap may already be on its way; the end follows within one more pass.
        AudioEngineState last;
        do
            Assert.True(ends.TryTake(out last, Timeout));
        while (last == AudioEngineState.Playing);
        Assert.Equal(AudioEngineState.Stopped, engine.State);
        Assert.False(ends.TryTake(out _, TimeSpan.FromMilliseconds(900)));
    }

    [Fact]
    public void SilenceTrim_AppliesFromTheFirstOpen_AndEndsAtTheTrimmedEnd()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        // 2 s of silence with a 50 ms click at 0.5 s (shorter than the 200 ms minimum sound, so
        // it is trimmed like a count-in tick), 3 s of tone, then 2 s of silence.
        var wav = FatzAudioTestMedia.WriteWav(
            _root,
            "padded.wav",
            new FatzAudioTestMedia.Section(0.5, Amplitude: 0),
            new FatzAudioTestMedia.Section(0.05, Hz: 1000, Amplitude: 0.5),
            new FatzAudioTestMedia.Section(1.45, Amplitude: 0),
            new FatzAudioTestMedia.Section(3),
            new FatzAudioTestMedia.Section(2, Amplitude: 0));
        using var engine = CreateEngine(new MediaPlayerConfiguration { SilenceTrim = new SilenceTrimOptions { Enabled = true } });
        using var pipeline = new AudioPipeline(engine);
        var ended = new ManualResetEventSlim();
        pipeline.PlaybackEnded += (_, _) => ended.Set();

        Assert.True(pipeline.Open(wav));
        var window = ((IAudioTrimWindowProvider)engine).ActiveTrimWindow;
        Assert.NotNull(window);
        // Our padding (0.1 s) stays at each edge.
        Assert.InRange(window.PlayableStart, 1.85, 1.95);
        Assert.InRange(window.PlayableEnd, 5.05, 5.15);
        Assert.InRange(pipeline.DurationSeconds, 3.1, 3.3);
        Assert.InRange(pipeline.PositionSeconds, 0, 0.01);
        Assert.Equal(TimeSpan.FromSeconds(window.PlayableStart).TotalSeconds, engine.CurrentStream!.Markers.CueIn!.Value.TotalSeconds, 2);

        Assert.True(pipeline.Seek(pipeline.DurationSeconds - 0.3));
        Assert.True(pipeline.Play());
        Assert.True(ended.Wait(Timeout));
        Assert.Equal(MediaPlayerState.Stopped, pipeline.State.PlaybackState);
        Assert.InRange(engine.Position, window.PlayableEnd - 0.05, window.PlayableEnd + 0.05);

        // Played again from stopped, it starts at the trimmed start.
        Assert.True(pipeline.Stop());
        Assert.InRange(pipeline.PositionSeconds, 0, 0.01);
    }

    [Fact]
    public void Equalizer_CutsTheBandItIsSetTo()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "1k.wav", new FatzAudioTestMedia.Section(8, Hz: 1000));
        using var engine = CreateEngine();
        Assert.True(engine.Open(wav));
        Assert.True(engine.Play());
        var flat = SettledRms(engine);

        AudioEqualizerSettings cut = new()
        {
            Enabled = true,
            Bands = [new AudioEqualizerBand(1000, -15)],
        };
        Assert.True(((IAudioFilterHost)engine).SetEqualizer(cut));
        var band = Assert.Single(engine.CurrentStream!.GetEqualizer());
        Assert.Equal(1000, band.Frequency, 0);
        Assert.Equal(-15, band.GainDb, 1);
        var equalized = SettledRms(engine);
        // -15 dB is 0.18 of the level; the RMS window sees the full cut once it has glided.
        Assert.True(equalized < flat * 0.3, $"EQ did not cut: {flat:F4} -> {equalized:F4}");

        Assert.True(((IAudioFilterHost)engine).SetEqualizer(AudioEqualizerSettings.Disabled));
        Assert.Empty(engine.CurrentStream!.GetEqualizer());
    }

    [Fact]
    public void Karaoke_ReachesTheOpenStream_AndLaterStreams()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "karaoke.wav", new FatzAudioTestMedia.Section(4, Hz: 440));
        using var engine = CreateEngine();
        IAudioKaraokeHost host = engine;
        Assert.True(engine.Open(wav));
        Assert.Equal(Fa.MpxMode.Off, engine.CurrentStream!.Mpx);
        Assert.Equal(0, engine.CurrentStream.VocalRemoval);

        var settings = new AudioKaraokeSettings { Balance = 0.5, Mpx = AudioMpxMode.RightToBoth, VocalRemoval = 0.6, VocalBassHz = 120 };
        Assert.True(host.SetKaraoke(settings));
        Assert.Equal(settings, host.Karaoke);
        Assert.Equal(Fa.MpxMode.RightToBoth, engine.CurrentStream.Mpx);
        Assert.Equal(0.6f, engine.CurrentStream.VocalRemoval, 3);
        Assert.Equal(120f, engine.CurrentStream.VocalRemovalBassHz, 3);

        // The settings belong to the engine: the next file opens with them.
        engine.Close();
        Assert.True(engine.Open(wav));
        Assert.Equal(Fa.MpxMode.RightToBoth, engine.CurrentStream!.Mpx);
        Assert.Equal(0.6f, engine.CurrentStream.VocalRemoval, 3);

        Assert.True(host.SetKaraoke(AudioKaraokeSettings.Default));
        Assert.Equal(Fa.MpxMode.Off, engine.CurrentStream.Mpx);
        Assert.Equal(0, engine.CurrentStream.VocalRemoval);
    }

    [Fact]
    public async Task Fades_RampTheStreamVolume_AndAStaleSessionIsRejected()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "fade.wav", new FatzAudioTestMedia.Section(6));
        using var engine = CreateEngine();
        IAudioFadeGainTarget fade = engine;
        Assert.Equal(0, fade.BeginFadeSession());

        Assert.True(engine.Open(wav));
        var session = fade.BeginFadeSession();
        Assert.NotEqual(0, session);
        Assert.True(fade.SetFadeGain(session, 0, TimeSpan.Zero));
        Assert.Equal(0f, engine.CurrentStream!.Volume);

        Assert.True(fade.SetFadeGain(session, 1, TimeSpan.FromMilliseconds(300)));
        Assert.True(engine.Play());
        Assert.True(SpinUntil(() => engine.CurrentStream!.Volume >= 0.999f), $"Ramp did not finish: {engine.CurrentStream!.Volume}");

        // The runner's ramps, end to end, through the same runner the player uses.
        var runner = new AudioFadeRunner();
        Assert.True(await runner.RunAsync(fade, AudioFadeEnvelope.Outgoing, TimeSpan.FromMilliseconds(300), 0, CancellationToken.None));
        Assert.True(SpinUntil(() => engine.CurrentStream!.Volume <= 0.001f), $"Fade-out did not reach 0: {engine.CurrentStream!.Volume}");

        // Stop ends the session and restores full gain, so the next play is not muted.
        Assert.True(engine.Stop());
        Assert.False(fade.SetFadeGain(session, 0, TimeSpan.Zero));
        Assert.Equal(1f, engine.CurrentStream!.Volume);
    }

    [Fact]
    public async Task Normalization_IsFatzAudiosLoudness_AtTheConfiguredTarget_AndCached()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        // A 1 kHz sine at 0.1 in both channels measures about -20 LUFS: +6 dB (x2) to reach -14.
        var wav = FatzAudioTestMedia.WriteWav(_root, "quiet.wav", new FatzAudioTestMedia.Section(5, Hz: 1000, Amplitude: 0.1));
        // Two levels that do not exist yet, as the default per-user folder on a fresh machine.
        var cache = Path.Combine(_root, "FatzMedia.Video", "AudioCache");
        var configuration = new MediaPlayerConfiguration { Normalization = new NormalizationOptions { CacheDirectory = cache } };
        using (var engine = CreateEngine(configuration))
        {
            Assert.Equal(0, await engine.AnalyzePeakAsync(CancellationToken.None));
            var gains = new BlockingCollection<double>();
            engine.NormalizationGainChanged += (_, gain) => gains.Add(gain);
            engine.SetVolume(0.5);

            Assert.True(engine.Open(wav));
            Assert.True(engine.IsNormalizationReady);
            Assert.True(gains.TryTake(out var gain, Timeout));
            Assert.InRange(gain, 1.9, 2.1);
            Assert.Equal(gain, engine.NormalizationGain, 6);
            var loudness = engine.CurrentStream!.GetLoudness();
            Assert.Equal(Fa.LoudnessSource.Scan, loudness.Source);
            Assert.InRange(loudness.IntegratedLufs, -20.5, -19.5);

            // The peak queries answer from FatzAudio's true peak: a 0.1 sine peaks at about 0.1.
            Assert.InRange(await engine.AnalyzePeakAsync(CancellationToken.None), 0.095, 0.105);
            Assert.InRange(await engine.AnalyzePeakQuickAsync(CancellationToken.None), 0.095, 0.105);

            // The gain is FatzAudio's, on the stream: the bus carries only the user volume.
            Assert.Equal(0.5f, engine.OutputVolume, 3);

            // Off: FatzAudio applies nothing; the gain reported is still the song's.
            engine.Normalize = false;
            Assert.True(SpinUntil(() => engine.CurrentStream!.GetLoudness().GainDb == 0));
            Assert.InRange(engine.NormalizationGain, 1.9, 2.1);
            engine.Normalize = true;
            Assert.InRange(engine.NormalizationGain, 1.9, 2.1);
        }

        // The scan went to the cache folder (one shared file, loudness.fac, since FatzAudio rc.4);
        // a new engine (a new run) reads it back at open.
        Assert.True(File.Exists(Path.Combine(cache, "loudness.fac")));
        using (var engine = CreateEngine(configuration with { Normalization = configuration.Normalization with { TargetLufs = -20 } }))
        {
            var gains = new BlockingCollection<double>();
            engine.NormalizationGainChanged += (_, gain) => gains.Add(gain);
            Assert.True(engine.Open(wav));
            Assert.True(gains.TryTake(out var gain, Timeout));
            Assert.InRange(gain, 0.95, 1.05);
            Assert.Equal(Fa.LoudnessSource.Cache, engine.CurrentStream!.GetLoudness().Source);
            Assert.False(gains.TryTake(out _, TimeSpan.FromMilliseconds(200)));
        }
    }

    [Fact]
    public void Karaoke_LyricsAreDrawnByFatzAudio_OnTheSubtitleCanvas_OnlyTheChangeWhenTheBufferComesBack()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var soundFont = FatzAudioTestMedia.WriteSoundFont(_root);
        var kar = FatzAudioTestMedia.WriteKaraoke(_root);
        var wav = FatzAudioTestMedia.WriteWav(_root, "plain.wav", new FatzAudioTestMedia.Section(2));
        using var engine = CreateEngine(new MediaPlayerConfiguration { MidiSoundfontPath = soundFont });
        IKaraokeOverlaySource lyrics = engine;

        Assert.True(engine.Open(wav));
        Assert.False(lyrics.DrawsOverlay);
        Assert.True(engine.Open(kar));
        Assert.True(lyrics.DrawsOverlay);

        // One reusable buffer, as the overlay pool hands back when no composition holds it.
        var buffer = new byte[1920 * 1080 * 4];
        Memory<byte> Rent(int length) => buffer.AsMemory(0, length);
        SubtitleRasterResult? frame = null;
        Assert.True(SpinUntil(() => (frame = lyrics.DrawOverlay(TimeSpan.FromSeconds(2.2), 1920, 1080, Rent, out _)) is not null));
        var drawn = frame!.Value;
        Assert.Equal((1920, 1080), (drawn.CanvasWidth, drawn.CanvasHeight));
        Assert.InRange(drawn.Width, 1, 1920);
        Assert.InRange(drawn.CanvasLeft + drawn.Width, 1, 1920);
        Assert.InRange(drawn.CanvasTop + drawn.Height, 1, 1080);

        // The words are drawn: some pixels are not transparent.
        Assert.True(SpinUntil(() =>
        {
            var f = lyrics.DrawOverlay(TimeSpan.FromSeconds(2.2), 1920, 1080, Rent, out _)!.Value;
            var pixels = f.Pixels.Span;
            for (var i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] != 0)
                    return true;
            }

            return false;
        }));

        // The same moment again into the same buffer: nothing new.
        _ = lyrics.DrawOverlay(TimeSpan.FromSeconds(2.2), 1920, 1080, Rent, out _);
        _ = lyrics.DrawOverlay(TimeSpan.FromSeconds(2.2), 1920, 1080, Rent, out var changed);
        Assert.False(changed);

        engine.Close();
        Assert.False(lyrics.DrawsOverlay);
        Assert.Null(lyrics.DrawOverlay(TimeSpan.FromSeconds(2.2), 1920, 1080, Rent, out _));
    }

    [Fact]
    public void ArchiveEntry_OpensFromMemory()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "entry.wav", new FatzAudioTestMedia.Section(2));
        using var engine = CreateEngine();
        Assert.True(engine.Open(new FileArchiveEntry(wav)));
        Assert.InRange(engine.Duration, 1.99, 2.01);
        Assert.Null(((IAudioTrimWindowProvider)engine).ActiveTrimWindow);
        Assert.True(engine.Play());
        Assert.True(SpinUntil(() => engine.Position > 0.1));
    }

    [Fact]
    public void OutputLevels_FollowWhatIsHeard_VolumePauseAndStop()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "levels.wav", new FatzAudioTestMedia.Section(10));
        using var engine = CreateEngine();
        IAudioOutputLevelSource meter = engine;
        Assert.True(meter.TryGetOutputLevels(out var idle));
        Assert.True(idle.IsSilent);

        Assert.True(engine.Open(wav));
        Assert.True(engine.Play());
        // The reading covers the last 50 ms, so the first ones after Play are partly silence: wait for a full one, and judge that one.
        AudioOutputLevels playing = default;
        Assert.True(SpinUntil(() => meter.TryGetOutputLevels(out playing) && playing.Rms >= 0.1f), "No level while a 0.5 tone plays.");
        Assert.InRange(playing.Peak, 0.1f, 1.0f);
        Assert.InRange(playing.Rms, 0.1f, playing.Peak);

        // The user volume is on the bus, before the device: the meter follows it.
        engine.SetVolume(0);
        Assert.True(SpinUntil(() => Peak(meter) < 0.001), "The level ignores the volume.");
        engine.SetVolume(1);
        Assert.True(SpinUntil(() => Peak(meter) > 0.1));

        Assert.True(engine.Pause());
        Assert.True(SpinUntil(() => Peak(meter) < 0.001), "Paused audio still shows a level.");
        Assert.True(engine.Play());
        Assert.True(SpinUntil(() => Peak(meter) > 0.1));
        Assert.True(engine.Stop());
        Assert.True(SpinUntil(() => Peak(meter) < 0.001), "Stopped audio still shows a level.");
    }

    [Fact]
    public void OutputLevels_CoverArchiveEntriesAndMidi()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var wav = FatzAudioTestMedia.WriteWav(_root, "zipped.wav", new FatzAudioTestMedia.Section(5));
        var soundFont = FatzAudioTestMedia.WriteSoundFont(_root);
        var kar = FatzAudioTestMedia.WriteKaraoke(_root);
        using var engine = CreateEngine(new MediaPlayerConfiguration { MidiSoundfontPath = soundFont });
        IAudioOutputLevelSource meter = engine;

        Assert.True(engine.Open(new FileArchiveEntry(wav)));
        Assert.True(engine.Play());
        Assert.True(SpinUntil(() => Peak(meter) > 0.1), "No level for an archive entry.");
        engine.Close();
        Assert.True(SpinUntil(() => Peak(meter) < 0.001));

        // The .kar's first note is at 2 s (silence trim starts near it).
        Assert.True(engine.Open(kar));
        Assert.True(engine.Play());
        Assert.True(SpinUntil(() => Peak(meter) > 0.01), "No level for MIDI.");
    }

    [Fact]
    public void OutputLevels_AfterDispose_AreFalse()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var engine = CreateEngine();
        IAudioOutputLevelSource meter = engine;
        engine.Dispose();

        Assert.False(meter.TryGetOutputLevels(out var levels));
        Assert.True(levels.IsSilent);
    }

    // NaN for a failed read: it satisfies neither a "louder than" nor a "quieter than" wait.
    static float Peak(IAudioOutputLevelSource meter) => meter.TryGetOutputLevels(out var levels) ? levels.Peak : float.NaN;

    [Fact]
    public void ServiceProvider_UsesTheFactoryEngine_AndItsDeviceMonitor()
    {
        if (!FatzAudioNativeGroup.CanRun)
            return;

        var services = PlayerServiceProvider.Create(
            WithoutUserCache(new MediaPlayerConfiguration { AudioEngineFactory = new FatzAudioEngineFactory(nullOutput: true) }),
            [],
            new AudioPlatformServices());
        try
        {
            _ = Assert.IsType<FatzAudioEngine>(services.GetRequiredService<IAudioEngine>());
            _ = Assert.IsType<AudioEngineDeviceMonitor>(services.GetRequiredService<IAudioDeviceMonitor>());
            _ = Assert.IsType<FatzAudioCdgEngine>(services.GetRequiredService<ICdgEngine>());
            Assert.Same(UnavailableMediaFileAnalyzer.Instance, services.GetRequiredService<IMediaFileAnalyzer>());
        }
        finally
        {
            (services as IDisposable)?.Dispose();
        }
    }

    // The loudness cache is off unless a test sets its own folder: tests never write to the user's.
    static FatzAudioEngine CreateEngine(MediaPlayerConfiguration? configuration = null) =>
        (FatzAudioEngine)new FatzAudioEngineFactory(nullOutput: true).Create(WithoutUserCache(configuration ?? new MediaPlayerConfiguration()));

    static MediaPlayerConfiguration WithoutUserCache(MediaPlayerConfiguration configuration) =>
        configuration.Normalization.CacheDirectory is null
            ? configuration with { Normalization = configuration.Normalization with { CacheDirectory = string.Empty } }
            : configuration;

    static List<double> Sample(FatzAudioEngine engine, TimeSpan duration)
    {
        List<double> positions = [];
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration)
        {
            positions.Add(engine.Position);
            Thread.Sleep(5);
        }

        return positions;
    }

    // The RMS heard after the EQ glide and the meter window have settled.
    static double SettledRms(FatzAudioEngine engine)
    {
        _ = engine.CurrentStream!.GetLevels(TimeSpan.FromMilliseconds(200));
        Thread.Sleep(600);
        var levels = engine.CurrentStream!.GetLevels(TimeSpan.FromMilliseconds(200));
        return levels.Rms.Max();
    }

    static bool SpinUntil(Func<bool> condition) => SpinWait.SpinUntil(() =>
    {
        if (condition())
            return true;
        Thread.Sleep(10);
        return false;
    }, Timeout);

    sealed class FileArchiveEntry(string path) : IArchiveEntryInfo
    {
        public string Key => Path.GetFileName(path);

        public long? Size => new FileInfo(path).Length;

        public void WriteTo(Stream stream)
        {
            using var file = File.OpenRead(path);
            file.CopyTo(stream);
        }
    }

    // Loads nothing native: the FatzAudio engine loads its own library.
    sealed class AudioPlatformServices : IPlatformServices
    {
        public void EnsureNativeLibrariesLoaded(IReadOnlyList<string> nativeLibraryPaths)
        {
        }

        public void AddPlatformServices(IServiceCollection services, MediaPlayerConfiguration configuration)
        {
            _ = services.AddSingleton<Core.Threading.IPrecisionWaiterFactory>(_ => new Threading.LinuxPrecisionWaiterFactory());
            _ = services.AddSingleton<IVideoPipelinePlatformServices>(_ => new Video.LinuxVideoPipelinePlatformServices(LinuxPlatformOptions.Default));
            _ = services.AddSingleton<IVideoHardwareAccelerationServices>(_ => SoftwareOnlyVideoHardwareAccelerationServices.Instance);
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FatzAudioNativeGroup
{
    public const string Name = "FatzAudio native";

    /// <summary>
    /// Linux (CI builds the native library from Audio/), and Windows when this machine built it (Windows CI does not:
    /// the tests then return at once).
    /// </summary>
    public static bool CanRun => OperatingSystem.IsLinux()
        || (OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", "fatzaudio.dll")));
}
