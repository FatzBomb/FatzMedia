using System.Collections.Concurrent;
using System.IO.Compression;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Controllers;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Cdg;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Files;
using FatzMedia.Video.Core.Threading;
using FatzMedia.Video.Software;
using Microsoft.Extensions.DependencyInjection;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// Whole players (<see cref="PlayerCore"/>, the software renderer, FFmpeg) on the decks of a
/// <see cref="FatzAudioMixerHost"/> on the null output: every kind of song, two at once, the controls, beat grids, and
/// that a player without a deck stays off the mixer. Real time, so the bounds are generous.
/// </summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class FatzAudioMixerPlayerNativeTests : IDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    readonly string _root = Directory.CreateTempSubdirectory("fbm-mixer-player-").FullName;
    readonly List<TestPlayer> _players = [];
    FatzAudioMixerHost? _host;

    FatzAudioMixerHost Host => _host ??= new FatzAudioMixerHost(
        new FatzAudioMixerOptions { Normalization = new NormalizationOptions { CacheDirectory = string.Empty } },
        nullOutput: true);

    public void Dispose()
    {
        foreach (var player in _players)
            player.Dispose();
        _host?.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [NativeDeckFact]
    public void TwoPlayers_AVideoAndAZipKaraokeSong_PlayOnTheirDecksAtOnce()
    {
        var left = Create(0);
        var right = Create(1);
        Assert.True(left.Core.Load(FatzAudioTestMedia.WriteAvi(_root, "video.avi", 20)), left.Log);
        Assert.True(right.Core.Load(WriteZip()), right.Log);
        Assert.True(left.Core.Play());
        Assert.True(right.Core.Play());

        WaitForSound(left);
        WaitForSound(right);
        Assert.NotNull(Host.Mixer.Decks[0].Stream);
        Assert.NotNull(Host.Mixer.Decks[1].Stream);
        Advances(left);
        Advances(right);
        WaitFor(() => left.Sink.Frames > 5 && right.Sink.Frames > 2, $"Pictures: {left.Sink.Frames}, {right.Sink.Frames}.");

        // One paused, the other plays on; one gone, the same.
        Assert.True(left.Core.Pause());
        Thread.Sleep(150);
        var held = left.Core.Position;
        Advances(right);
        Assert.Equal(held.TotalSeconds, left.Core.Position.TotalSeconds, 1);
        left.Core.Dispose();
        Assert.False(Host.Decks[0].IsInUse);
        Advances(right);
    }

    [NativeDeckFact]
    public void OneDeck_PlaysEveryKindOfSong_OneAfterTheOther()
    {
        var player = Create(0, new MediaPlayerConfiguration(VideoDecodingMethod.Software) { MidiSoundfontPath = FatzAudioTestMedia.WriteSoundFont(_root) });
        string[] songs =
        [
            FatzAudioTestMedia.WriteWav(_root, "song.wav", new FatzAudioTestMedia.Section(20)),
            WriteZip(),
            FatzAudioTestMedia.WriteAvi(_root, "video.avi", 20),
            FatzAudioTestMedia.WriteKaraoke(_root),
            WriteCdg(),
        ];
        for (var round = 0; round < 2; round++)
        {
            foreach (var song in songs)
            {
                Assert.True(player.Core.Load(song), $"{song}: {player.Log}");
                var stream = Host.Mixer.Decks[0].Stream;
                Assert.NotNull(stream);
                Assert.True(player.Core.Play(), song);
                WaitForSound(player);
                Assert.Same(stream, Host.Mixer.Decks[0].Stream);
                Assert.True(player.Core.Seek(1.0));
                WaitFor(() => player.Core.Position.TotalSeconds > 1.1, $"{song} did not go on after a seek.");
                Assert.True(player.Core.Stop());
                Assert.True(player.Core.Play());
                WaitFor(() => player.Core.Position.TotalSeconds is > 0.05 and < 1, $"{song} did not start again after Stop.");
                if (round == 1)
                    player.Core.Close(); // else swapped for the next one
            }
        }

        Assert.Null(Host.Mixer.Decks[0].Stream);
        Assert.True(Host.Decks[0].IsInUse);
        Assert.True(player.Core.Reset(player.Configuration, []), player.Log); // the player's engine made anew on its deck
        Assert.True(player.Core.Load(songs[0]), player.Log);
        Assert.True(player.Core.Play());
        WaitForSound(player);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public void Controls_ReachTheDeck(string kind)
    {
        var player = Create(1);
        var core = player.Core;
        Assert.True(core.Load(Song(kind)), player.Log);
        core.Normalize = false;
        Assert.True(core.Play());
        WaitForSound(player);
        var deck = Host.Mixer.Decks[1];

        core.Effects.Volume = 0.25;
        WaitFor(() => Math.Abs(deck.Gain - 0.25f) < 0.001f, $"The fader is at {deck.Gain}.");
        WaitFor(() => Levels(player).Peak is > 0.1f and < 0.15f, $"0.5 at a quarter is {Levels(player).Peak}.");

        core.Karaoke = core.Karaoke with { Balance = -1 };
        WaitFor(() => Levels(player) is { PeakRight: < 0.001f, PeakLeft: > 0.05f }, $"Not to the left: {Levels(player)}.");
        core.Karaoke = core.Karaoke with { Balance = 0 };

        core.Effects.Tempo = 150;
        Thread.Sleep(600);
        var start = core.Position.TotalSeconds;
        var clock = Host.Mixer.Output.Time.TotalSeconds;
        Thread.Sleep(1500);
        Assert.InRange((core.Position.TotalSeconds - start) / (Host.Mixer.Output.Time.TotalSeconds - clock), 1.25, 1.75);
        core.Effects.Tempo = 100;
        Assert.Equal(0, core.AudioEngineProblem.Length);

        // The volume and the balance hold across songs, as with an output of the player's own.
        core.Karaoke = core.Karaoke with { Balance = 1 };
        Assert.True(core.Load(Song(kind)));
        Assert.Equal(0.25f, deck.Gain, 3);
        Assert.True(core.Play());
        WaitFor(() => Levels(player) is { PeakLeft: < 0.001f, PeakRight: > 0.05f }, $"Not to the right: {Levels(player)}.");
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public async Task Fades_AreHeardOnTheDeck_WithItsFaderWhereItWas(string kind)
    {
        var player = Create(0);
        Assert.True(player.Core.Load(Song(kind)), player.Log);
        Assert.True(player.Core.Play());
        WaitForSound(player);
        Assert.True(await player.Core.FadeOutAsync(TimeSpan.FromMilliseconds(400)));
        WaitFor(() => Levels(player).Peak < 0.001f, "The fade is not heard on the deck.");
        Assert.Equal(1, Host.Mixer.Decks[0].Gain);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public async Task Fades_LongerThanWhatIsLeft_AreDoneWhenTheSongEnds(string kind)
    {
        var player = Create(0);
        var core = player.Core;
        Assert.True(core.Load(Song(kind)), player.Log);
        Assert.True(core.Play());
        WaitForSound(player);
        Assert.True(core.Seek(core.Duration.TotalSeconds - 2));
        WaitForSound(player);

        Assert.True(await core.FadeOutAsync(TimeSpan.FromSeconds(60)).WaitAsync(Patience), player.Log);
        Assert.Equal(1, Host.Mixer.Decks[0].Stream!.Volume, 4);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public async Task Fades_AreRunByTheMixer_AndEndWithWhateverTakesOver(string kind)
    {
        var player = Create(0);
        var core = player.Core;
        Assert.True(core.Load(Song(kind)), player.Log);
        Assert.True(core.Play());
        WaitForSound(player);
        var stream = Host.Mixer.Decks[0].Stream!;
        var eased = AudioFadeEnvelope.CreateOutgoing(Enumerable.Range(0, 21).Select(static i => new AudioFadePoint(i / 20.0, 1 - (i / 20.0 * (i / 20.0) * (3 - (i / 10.0))))));

        // One ramp to the end, with no timer of ours in it: its length on the mixer's clock is the fade's.
        var start = Host.Mixer.Output.Time;
        Assert.True(await core.FadeOutAsync(TimeSpan.FromSeconds(1), eased).WaitAsync(Patience));
        Assert.True(Host.Mixer.Output.Time - start > TimeSpan.FromSeconds(0.9));
        Assert.Equal(0, stream.Volume, 4);

        // A fade in takes over a fade out where it is.
        Assert.True(await core.FadeInAsync(TimeSpan.FromSeconds(0.1)).WaitAsync(Patience));
        Assert.Equal(1, stream.Volume, 4);
        var down = core.FadeOutAsync(TimeSpan.FromSeconds(60), eased);
        WaitFor(() => stream.Volume < 0.9999, "The fade does not start.");
        var up = core.FadeInAsync(TimeSpan.FromSeconds(0.1));
        Assert.False(await down.WaitAsync(Patience));
        Assert.True(await up.WaitAsync(Patience));
        Assert.Equal(1, stream.Volume, 4);

        // Cancelled, it stays where it is.
        down = core.FadeOutAsync(TimeSpan.FromSeconds(20));
        WaitFor(() => stream.Volume < 0.98, "The fade does not start.");
        core.CancelFade();
        Assert.False(await down.WaitAsync(Patience));
        var held = stream.Volume;
        Assert.InRange(held, 0.01f, 0.98f);
        await Task.Delay(300);
        Assert.Equal(held, stream.Volume, 2);

        // It waits with a paused song; a stop ends it at full gain.
        down = core.FadeOutAsync(TimeSpan.FromSeconds(3));
        Assert.True(core.Pause());
        await Task.Delay(300);
        Assert.False(down.IsCompleted);
        Assert.True(core.Stop());
        Assert.False(await down.WaitAsync(Patience));
        WaitFor(() => stream.Volume > 0.999f, "The gain is not back.");

        // The next song ends it too, and starts at full gain.
        Assert.True(core.Play(), player.Log);
        WaitForSound(player);
        down = core.FadeOutAsync(TimeSpan.FromSeconds(60));
        Assert.True(core.Load(Song(kind)), player.Log);
        Assert.False(await down.WaitAsync(Patience));
        Assert.Equal(1, Host.Mixer.Decks[0].Stream!.Volume, 4);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public async Task AFadeInAskedForBeforePlay_BeginsWithTheSong_AndWaitsWithItWhileTheOutputIsLost(string kind)
    {
        const double Seconds = 2;
        var player = Create(0);
        var core = player.Core;
        Assert.True(core.Load(Song(kind)), player.Log);
        var stream = Host.Mixer.Decks[0].Stream!;
        var output = Host.Mixer.Output;
        var straight = AudioFadeEnvelope.CreateIncoming([new AudioFadePoint(0, 0), new AudioFadePoint(1, 1)]);

        var fade = core.FadeInAsync(TimeSpan.FromSeconds(Seconds), straight);
        await Task.Delay(500);                               // no time of ours counts
        Assert.False(fade.IsCompleted);
        Assert.Equal(0, stream.Volume);
        var start = output.Time;
        Assert.True(core.Play(), player.Log);

        // Never above the fade at that moment of the mixer's clock (which stands still while the output is lost).
        void BelowTheFade()
        {
            var volume = stream.Volume;
            var most = (output.Time - start).TotalSeconds / Seconds;
            Assert.True(volume <= most + 0.05, $"The song is at {volume}, the fade at {most}.");
        }

        WaitFor(() => { BelowTheFade(); return stream.Volume > 0.2f; }, "The fade does not start.");
        output.Stop();
        Host.OnLost(AudioMixerOutput.Master);
        await Task.Delay(100);
        var held = stream.Volume;
        Assert.InRange(held, 0.2f, 0.99f);
        await Task.Delay((int)(Seconds * 1000) + 500);       // longer than the whole fade
        Assert.Equal(held, stream.Volume, 3);
        Assert.False(fade.IsCompleted);

        Assert.True(Host.TryReopenOutput(out var problem), problem);
        WaitFor(() => { BelowTheFade(); return fade.IsCompleted; }, "The fade does not end.");
        Assert.True(await fade);
        Assert.Equal(1, stream.Volume, 3);
        WaitForSound(player);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    public async Task AFadeInWaitingForItsSong_EndsWithAnotherOne_AStop_OrTheNextSong(string kind)
    {
        var player = Create(0);
        var core = player.Core;
        Assert.True(core.Load(Song(kind)), player.Log);
        var stream = Host.Mixer.Decks[0].Stream!;
        var first = core.FadeInAsync(TimeSpan.FromMinutes(5));
        var second = core.FadeInAsync(TimeSpan.FromSeconds(0.2));
        Assert.False(await first.WaitAsync(Patience));
        Assert.Equal(0, stream.Volume);                      // still silent for the start
        Assert.True(core.Play(), player.Log);
        Assert.True(await second.WaitAsync(Patience));
        Assert.Equal(1, stream.Volume, 3);

        Assert.True(core.Stop());
        first = core.FadeInAsync(TimeSpan.FromMinutes(5));
        Assert.True(core.Stop());
        core.CancelFade();
        first = core.FadeInAsync(TimeSpan.FromMinutes(5));
        Assert.True(core.Load(Song(kind)), player.Log);
        Assert.False(await first.WaitAsync(Patience));
        Assert.Equal(1, Host.Mixer.Decks[0].Stream!.Volume, 3);

        // A fade out has nothing to wait for: whoever awaits it goes on.
        Assert.True(await core.FadeOutAsync(TimeSpan.FromSeconds(0.2)).WaitAsync(Patience));
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    [InlineData("zip")]
    public void APlayerInTheHeadphonesOnly_KeepsTheRoomSilent_UntilItIsSentThere(string kind)
    {
        using var host = new FatzAudioMixerHost(new FatzAudioMixerOptions
        {
            SimulatedDevices = new SimulatedAudioDevices("Speakers", "Headphones"),
            CueMode = AudioMixerCueMode.SecondDevice,
            CueDeviceId = "Headphones",
            Normalization = new NormalizationOptions { CacheDirectory = string.Empty },
        });
        _ = host.TryGetMasterLevels(out var room);
        using var player = new TestPlayer(new MediaPlayerConfiguration(VideoDecodingMethod.Software) { AudioEngineFactory = host.Decks[1] });
        var core = player.Core;
        Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        Assert.True(core.Load(Song(kind)), player.Log);
        core.Effects.Volume = 0.9;
        Assert.True(core.Play(), player.Log);
        void Silent() => Assert.Equal(0, host.TryGetMasterLevels(out room) ? room.Peak : -1);
        WaitFor(() => { Silent(); return host.TryGetCueLevels(out var ears) && ears.Peak > 0.05f; }, $"Nothing in the headphones. {player.Log}");
        Assert.True(core.Seek(2.0));
        WaitFor(() => { Silent(); return core.Position.TotalSeconds > 2.3; }, "The song does not go on after a seek.");

        var place = core.Position.TotalSeconds;
        Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out problem), problem);
        WaitFor(() => host.TryGetMasterLevels(out room) && room.Peak > 0.05f, "It is not in the room.");
        Assert.InRange(core.Position.TotalSeconds, place - 0.1, place + 20);
        Assert.Equal(0.9, host.Decks[1].Volume, 3);
    }

    [NativeDeckTheory]
    [InlineData("wav")]
    [InlineData("avi")]
    [InlineData("zip")]
    public void BeatGrid_IsTheDecks_UntilTheNextSong(string kind)
    {
        var player = Create(0);
        var grid = new AudioBeatGrid { Bpm = 120, FirstBeat = TimeSpan.FromSeconds(0.25) };
        Assert.False(player.Core.SetBeatGrid(grid)); // no song
        Assert.True(player.Core.Load(Song(kind)), player.Log);
        Assert.Null(Host.Mixer.Decks[0].BeatInfo);
        Assert.True(player.Core.SetBeatGrid(grid), player.Log);
        Assert.False(player.Core.SetBeatGrid(new AudioBeatGrid { Bpm = -1 })); // refused: the grid stays
        Assert.True(player.Core.Play());
        WaitFor(() => player.Core.Position.TotalSeconds > 1, "The song does not play.");
        var info = Host.Mixer.Decks[0].BeatInfo;
        Assert.NotNull(info);
        Assert.Equal(120, info.Value.Bpm, 1);

        Assert.True(player.Core.SetBeatGrid(null));
        Assert.Null(Host.Mixer.Decks[0].BeatInfo);
        Assert.True(player.Core.SetBeatGrid(grid));
        Assert.True(player.Core.Load(Song(kind)), player.Log);
        Assert.Null(Host.Mixer.Decks[0].BeatInfo);
    }

    [NativeDeckFact]
    public void APlayerWithoutADeck_StaysOffTheMixer()
    {
        var alone = new TestPlayer(new MediaPlayerConfiguration(VideoDecodingMethod.Software) { AudioEngineFactory = new FatzAudioEngineFactory(nullOutput: true) });
        _players.Add(alone);
        foreach (var song in new[] { Song("wav"), Song("avi") })
        {
            _ = Host; // open beside it
            Assert.True(alone.Core.Load(song), alone.Log);
            Assert.True(alone.Core.Play());
            WaitForSound(alone);
            Assert.All(Host.Decks, static deck => Assert.False(deck.IsInUse));
            Assert.All(Host.Mixer.Decks, static deck => Assert.Null(deck.Stream));
            Assert.Equal(0, Host.Mixer.Output.GetLevels().Peak[0]);
        }
    }

    [NativeDeckFact]
    public void ASecondPlayerOnADeck_StartsWithoutSound_AndSaysWhy()
    {
        var first = Create(0);
        var second = Create(0);
        Assert.Contains("in use", second.Core.AudioEngineProblem, StringComparison.Ordinal);
        Assert.True(first.Core.Load(Song("wav")), first.Log);
        second.Core.Dispose();
        Assert.True(Host.Decks[0].IsInUse);
        Assert.True(first.Core.Play());
        WaitForSound(first);
    }

    [NativeDeckFact]
    public void AVideoWhoseOutputWentAway_GoesOnAfterOneCall()
    {
        var player = Create(0);
        Assert.True(player.Core.Load(Song("avi")), player.Log);
        Assert.True(player.Core.Play());
        WaitForSound(player);
        Host.Mixer.Output.Stop();
        Host.OnLost(AudioMixerOutput.Master);
        Thread.Sleep(1000);
        var held = player.Core.Position.TotalSeconds;
        Assert.True(Host.TryReopenOutput(out var problem), problem);
        WaitFor(() => player.Core.Position.TotalSeconds > held + 0.5, "The video did not go on.");
        WaitForSound(player);
        Advances(player);
    }

    [NativeDeckFact]
    public void TheMixerDisposedFirst_LeavesPlayersThatStopAndDisposeCleanly()
    {
        var left = Create(0);
        var right = Create(1);
        Assert.True(left.Core.Load(Song("avi")), left.Log);
        Assert.True(right.Core.Load(Song("wav")), right.Log);
        Assert.True(left.Core.Play());
        Assert.True(right.Core.Play());
        WaitForSound(left);
        WaitForSound(right);

        Host.Dispose();
        Assert.False(left.Core.Play());
        Assert.False(right.Core.Play());
        _ = left.Core.Stop();
        left.Core.Effects.Volume = 0.5;
        right.Core.Close();
        left.Core.Dispose();
        right.Core.Dispose();
    }

    TestPlayer Create(int deck, MediaPlayerConfiguration? configuration = null)
    {
        var player = new TestPlayer((configuration ?? new MediaPlayerConfiguration(VideoDecodingMethod.Software)) with { AudioEngineFactory = Host.Decks[deck] });
        _players.Add(player);
        return player;
    }

    string Song(string kind) => kind switch
    {
        "avi" => FatzAudioTestMedia.WriteAvi(_root, $"{Guid.NewGuid():N}.avi", 20),
        "zip" => WriteZip(),
        _ => FatzAudioTestMedia.WriteWav(_root, $"{Guid.NewGuid():N}.wav", new FatzAudioTestMedia.Section(20)),
    };

    string WriteZip()
    {
        var name = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_root, $"{name}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        _ = zip.CreateEntryFromFile(FatzAudioTestMedia.WriteWav(_root, $"{name}.wav", new FatzAudioTestMedia.Section(20)), "song.wav", CompressionLevel.Fastest);
        using var graphics = zip.CreateEntry("song.cdg", CompressionLevel.Fastest).Open();
        graphics.Write(Graphics(20));
        return path;
    }

    string WriteCdg()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "cdg")).FullName;
        _ = FatzAudioTestMedia.WriteWav(directory, "disc.wav", new FatzAudioTestMedia.Section(20));
        var cdg = Path.Combine(directory, "disc.cdg");
        File.WriteAllBytes(cdg, Graphics(20));
        return cdg;
    }

    /// <summary>The whole screen takes the next of the 16 colours every 0.1 s.</summary>
    static byte[] Graphics(int seconds)
    {
        var cdg = new byte[seconds * CdgConstants.PacketsPerSecond * 24];
        for (var step = 0; step < seconds * 10; step++)
        {
            var pack = cdg.AsSpan(step * 30 * 24, 24);
            pack[0] = 9;
            pack[1] = 1;
            pack[4] = (byte)(step % 16);
        }

        return cdg;
    }

    static AudioOutputLevels Levels(TestPlayer player)
    {
        _ = player.Core.TryGetAudioOutputLevels(out var levels);
        return levels;
    }

    static void WaitForSound(TestPlayer player) => WaitFor(() => Levels(player).Peak > 0.05f, $"No sound. {player.Log}");

    static void Advances(TestPlayer player)
    {
        var start = player.Core.Position.TotalSeconds;
        WaitFor(() => player.Core.Position.TotalSeconds > start + 0.4, $"Stands still at {start:F2} s. {player.Log}");
    }

    static void WaitFor(Func<bool> condition, string message) => Assert.True(
        SpinWait.SpinUntil(() =>
        {
            if (condition())
                return true;
            Thread.Sleep(5);
            return false;
        }, Patience),
        message);

    sealed class TestPlayer : IDisposable
    {
        readonly ConcurrentQueue<string> _log = [];
        readonly MediaPresentationFrameSinkHandle _handle;

        public TestPlayer(MediaPlayerConfiguration configuration)
        {
            Assert.True(NativeDeckTheoryAttribute.CanRun, "The FatzAudio or FFmpeg libraries are not here.");
            FatzAudioVideoAudioNativeTests.ActivateFfmpeg(FatzAudioVideoAudioNativeTests.FfmpegDirectory()!);
            Configuration = configuration with { Normalization = new NormalizationOptions { CacheDirectory = string.Empty } };
            Core = new PlayerCore(new PortablePlatformFactory(), Configuration, []);
            Core.MediaError += (_, e) => _log.Enqueue($"error: {e.Message}");
            Core.MediaDiagnostic += (_, e) =>
            {
                if (e.Level != MediaDiagnosticLevel.Info)
                    _log.Enqueue($"{e.Level} {e.Category}: {e.Message}");
            };
            _handle = new MediaPresentationFrameSinkHandle(Sink);
            Assert.True(Core.AttachPresentationSurface(new MediaPresentationSurfaceDescriptor(
                MediaPresentationSurfaceDescriptor.PrimarySurfaceId,
                MediaPresentationSurfaceRole.Primary,
                _handle.CreateSurfaceDescriptor(),
                640,
                360)));
        }

        public MediaPlayerConfiguration Configuration { get; }

        public PlayerCore Core { get; }

        public NativeTestFrameSink Sink { get; } = new();

        public string Log => string.Join(" | ", _log);

        public void Dispose()
        {
            Core.Dispose();
            _handle.Dispose();
        }
    }

    /// <summary>The software renderer and no native loading of its own, so the players run on Windows too.</summary>
    sealed class PortablePlatformFactory : IPlatformFactory
    {
        public string LastNativeLoadMessage => string.Empty;

        public VideoDecodeCapabilities GetVideoDecodeCapabilities() => VideoDecodeCapabilities.Create([], []);

        public IMediaPresentationCoordinator CreatePresentationCoordinator(IMediaEngine mediaEngine, MediaPlayerConfiguration configuration) =>
            new SoftwarePresentationCoordinatorFactory().Create(mediaEngine, configuration);

        public IServiceProvider CreateServiceProvider(MediaPlayerConfiguration configuration, IReadOnlyList<string> nativeLibraryPaths) =>
            PlayerServiceProvider.Create(configuration, nativeLibraryPaths, new Services());

        sealed class Services : IPlatformServices
        {
            public void EnsureNativeLibrariesLoaded(IReadOnlyList<string> nativeLibraryPaths) =>
                FileTypes.Add(FileTypes.Video, ".avi"); // as the platforms do; this group runs with nothing beside it

            public void AddPlatformServices(IServiceCollection services, MediaPlayerConfiguration configuration)
            {
                _ = services.AddSingleton<IPrecisionWaiterFactory>(_ => new Threading.LinuxPrecisionWaiterFactory());
                _ = services.AddSingleton<IVideoPipelinePlatformServices>(_ => new Video.LinuxVideoPipelinePlatformServices(LinuxPlatformOptions.Default));
                _ = services.AddSingleton<IVideoHardwareAccelerationServices>(_ => SoftwareOnlyVideoHardwareAccelerationServices.Instance);
            }
        }
    }
}

/// <summary><see cref="NativeDeckFactAttribute"/> for a test with cases.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeDeckTheoryAttribute : TheoryAttribute
{
    public NativeDeckTheoryAttribute()
    {
        if (!NativeDeckFactAttribute.Required && !CanRun)
            Skip = "The FatzAudio or FFmpeg libraries are not here.";
    }

    public static bool CanRun => FatzAudioNativeGroup.CanRun && FatzAudioVideoAudioNativeTests.FfmpegDirectory() is not null;
}
