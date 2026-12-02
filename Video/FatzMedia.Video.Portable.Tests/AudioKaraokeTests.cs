using FatzMedia.Video.Controllers;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Configuration;

namespace FatzMedia.Video.Tests;

public sealed class AudioKaraokeSettingsTests
{
    [Fact]
    public void Default_LeavesTheAudioAlone()
    {
        var settings = AudioKaraokeSettings.Default;

        Assert.Equal(0, settings.Balance);
        Assert.Equal(AudioMpxMode.Off, settings.Mpx);
        Assert.Equal(0, settings.VocalRemoval);
        Assert.Equal(AudioKaraokeSettings.DefaultVocalBassHz, settings.VocalBassHz);
        Assert.False(settings.IsEffective);
    }

    [Theory]
    [InlineData(-4, -1)]
    [InlineData(4, 1)]
    [InlineData(0.25, 0.25)]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    public void Balance_IsClamped(double value, double expected) =>
        Assert.Equal(expected, new AudioKaraokeSettings { Balance = value }.Balance);

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(3, 1)]
    [InlineData(0.5, 0.5)]
    [InlineData(double.NaN, 0)]
    public void VocalRemoval_IsClamped(double value, double expected) =>
        Assert.Equal(expected, new AudioKaraokeSettings { VocalRemoval = value }.VocalRemoval);

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(99999, 2000)]
    [InlineData(80, 80)]
    [InlineData(double.NaN, 150)]
    public void VocalBassHz_IsClamped(double value, double expected) =>
        Assert.Equal(expected, new AudioKaraokeSettings { VocalBassHz = value }.VocalBassHz);

    [Fact]
    public void UnknownMpxMode_IsOff() =>
        Assert.Equal(AudioMpxMode.Off, new AudioKaraokeSettings { Mpx = (AudioMpxMode)9 }.Mpx);

    [Fact]
    public void IsEffective_WhenAnythingChangesTheSound()
    {
        Assert.True(new AudioKaraokeSettings { Balance = 0.1 }.IsEffective);
        Assert.True(new AudioKaraokeSettings { Mpx = AudioMpxMode.LeftToBoth }.IsEffective);
        Assert.True(new AudioKaraokeSettings { VocalRemoval = 0.01 }.IsEffective);
        Assert.False(new AudioKaraokeSettings { VocalBassHz = 300 }.IsEffective);
    }

    [Fact]
    public void Equality_ComparesValues()
    {
        var a = new AudioKaraokeSettings { Balance = 0.5, Mpx = AudioMpxMode.RightToBoth, VocalRemoval = 1, VocalBassHz = 120 };
        var b = new AudioKaraokeSettings { Balance = 0.5, Mpx = AudioMpxMode.RightToBoth, VocalRemoval = 1, VocalBassHz = 120 };

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, b with { VocalBassHz = 121 });
    }
}

public sealed class PlayerKaraokeTests
{
    [Fact]
    public void SettingKaraoke_AppliesToAudioEngineAndRaisesEvent()
    {
        var engine = new TestMediaEngine();
        using var player = new PlayerCore(new KaraokeTestPlatformFactory(engine), MediaPlayerConfiguration.Auto, []);
        Assert.True(player.Load("song.mp3"));
        MediaValueChangedEventArgs<AudioKaraokeSettings>? raised = null;
        player.KaraokeChanged += (_, e) => raised = e;
        var settings = new AudioKaraokeSettings { Balance = -0.5, Mpx = AudioMpxMode.LeftToBoth, VocalRemoval = 0.8, VocalBassHz = 120 };

        player.Karaoke = settings;

        Assert.Equal(settings, engine.TestAudio.Karaoke);
        Assert.Same(AudioKaraokeSettings.Default, raised!.PreviousValue);
        Assert.Equal(settings, raised.CurrentValue);
    }

    [Fact]
    public void EqualSettings_AreNoOps()
    {
        var engine = new TestMediaEngine();
        using var player = new PlayerCore(new KaraokeTestPlatformFactory(engine), MediaPlayerConfiguration.Auto, []);
        Assert.True(player.Load("song.mp3"));
        player.Karaoke = new AudioKaraokeSettings { VocalRemoval = 1 };
        var applied = engine.TestAudio.KaraokeApplyCount;
        var raised = 0;
        player.KaraokeChanged += (_, _) => raised++;

        player.Karaoke = new AudioKaraokeSettings { VocalRemoval = 1 };

        Assert.Equal(applied, engine.TestAudio.KaraokeApplyCount);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void SettingsChangedWhileNoAudioIsOpen_ReachTheEngineOnNextLoad()
    {
        var engine = new TestMediaEngine();
        using var player = new PlayerCore(new KaraokeTestPlatformFactory(engine), MediaPlayerConfiguration.Auto, []);
        Assert.True(player.Load("a.mp3"));
        player.Close();
        engine.Content = MediaContent.None;
        var settings = new AudioKaraokeSettings { Mpx = AudioMpxMode.RightToBoth };

        player.Karaoke = settings;
        engine.Content = MediaContent.Audio;
        Assert.True(player.Load("b.mp3"));

        Assert.Equal(settings, engine.TestAudio.Karaoke);
    }

    [Fact]
    public void NullKaraoke_FallsBackToTheDefault()
    {
        using var player = new PlayerCore(new KaraokeTestPlatformFactory(new TestMediaEngine()), MediaPlayerConfiguration.Auto, []);
        player.Karaoke = new AudioKaraokeSettings { Balance = 1 };

        player.Karaoke = null!;

        Assert.Same(AudioKaraokeSettings.Default, player.Karaoke);
    }

    sealed class KaraokeTestPlatformFactory(TestMediaEngine engine) : IPlatformFactory
    {
        public string LastNativeLoadMessage => string.Empty;

        public VideoDecodeCapabilities GetVideoDecodeCapabilities() => VideoDecodeCapabilities.Create([], []);

        public IMediaPresentationCoordinator CreatePresentationCoordinator(IMediaEngine mediaEngine, MediaPlayerConfiguration configuration) =>
            new NullPresentationCoordinator();

        public IServiceProvider CreateServiceProvider(MediaPlayerConfiguration configuration, IReadOnlyList<string> nativeLibraryPaths) =>
            new TestServiceProvider(engine);
    }
}
