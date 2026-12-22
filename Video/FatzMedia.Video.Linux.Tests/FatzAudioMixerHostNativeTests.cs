using System.Collections.Concurrent;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Core.Audio;
using FatzMedia.Video.Core.Configuration;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// <see cref="FatzAudioMixerHost"/> by itself, on FatzAudio's null output with a device list of the test's own: which
/// devices it opens, headphones that can't be had, a device that goes away and comes back, and its lifetime. A real loss
/// is tested in Audio's own <c>test_mixer.c</c>; here the output is stopped and FatzAudio's notice is made by hand.
/// </summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class FatzAudioMixerHostNativeTests : IDisposable
{
    static readonly TimeSpan Watch = TimeSpan.FromMilliseconds(20);

    readonly string _root = Directory.CreateTempSubdirectory("fbm-mixer-host-").FullName;
    readonly ConcurrentQueue<AudioMixerDeviceEventArgs> _events = [];
    volatile IReadOnlyList<Fa.AudioDeviceInfo> _devices = [Device("01", isDefault: true), Device("02"), Device("03")];
    int _looks;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [NativeAudioFact]
    public void SystemDefault_IsTheRealDevice_AndStaysTheChosenOne()
    {
        using var host = Create(new FatzAudioMixerOptions());

        Assert.Equal("01", host.OutputDeviceId);
        Assert.True(host.IsOutputAvailable);
        Assert.Null(host.OutputProblem);
        Assert.False(host.IsCueAvailable);
        Assert.Null(host.CueDeviceId);

        _devices = [Device("01"), Device("02", isDefault: true)];
        Assert.Equal("01", host.OutputDeviceId);
        Assert.True(host.TryReopenOutput(out _)); // open already: nothing moves
        Assert.Equal("01", host.OutputDeviceId);
    }

    [NativeAudioFact]
    public void DevicesByIdOrName_AndAMissingRoomDeviceFails()
    {
        using (var host = Create(Second("speakers 03", "02")))
        {
            Assert.Equal("03", host.OutputDeviceId);
            Assert.Equal("02", host.CueDeviceId);
            Assert.True(host.IsCueAvailable, host.CueProblem);
        }

        var error = Assert.Throws<InvalidOperationException>(() => Create(new FatzAudioMixerOptions { OutputDeviceId = "gone" }));
        Assert.Contains("gone", error.Message, StringComparison.Ordinal);
    }

    [NativeAudioTheory]
    [InlineData(null, null)]   // both the system default
    [InlineData("01", "01")]
    [InlineData("01", null)]
    public void HeadphonesOnTheRoomsDevice_TheRoomPlaysWithoutThem(string? room, string? cue)
    {
        using var host = Create(Second(room, cue));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);

        Assert.True(host.IsOutputAvailable);
        Assert.False(host.IsCueAvailable);
        Assert.Contains("same device", host.CueProblem, StringComparison.Ordinal);
        var told = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Unavailable);
        Assert.Equal(host.CueProblem, told.Message);
        Assert.False(host.TryReopenCue(out var problem));
        Assert.Contains("same device", problem, StringComparison.Ordinal);
        Assert.False(host.TrySetCueDevice("01", out _));

        // One call puts them on a device of their own.
        Assert.True(host.TrySetCueDevice("02", out problem), problem);
        Assert.True(host.IsCueAvailable);
        Assert.Null(host.CueProblem);
        Assert.Equal("02", host.CueDeviceId);
        Assert.False(host.TrySetOutputDevice("02", out problem)); // and the room can't take theirs
        Assert.Contains("same device", problem, StringComparison.Ordinal);
        Assert.Equal("01", host.OutputDeviceId);
        Assert.True(host.IsOutputAvailable);
    }

    [NativeAudioFact]
    public void HeadphonesOnTheRoomsDevice_CanBeHadOnceTheRoomMoves()
    {
        using var host = Create(Second("01", "01"));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);

        Assert.True(host.TrySetOutputDevice("03", out var problem), problem);
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Returned);
        Assert.True(host.TryReopenCue(out problem), problem);
        Assert.Equal("01", host.CueDeviceId);
        Assert.Equal("03", host.OutputDeviceId);
    }

    [NativeAudioFact]
    public void MissingHeadphones_AreToldWhenTheyArrive_AndOpenWithOneCall()
    {
        _devices = [Device("01", isDefault: true)];
        using var host = Create(Second(null, "speakers 02"));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);

        Assert.True(host.IsOutputAvailable);
        Assert.Contains("speakers 02", host.CueProblem, StringComparison.Ordinal);
        Assert.False(host.TryReopenCue(out _));

        _devices = [Device("01", isDefault: true), Device("02")];
        Assert.Equal("02", WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Returned).DeviceId);
        Assert.False(host.IsCueAvailable); // told, not opened
        Assert.True(host.TryReopenCue(out var problem), problem);
        Assert.True(host.IsCueAvailable);
    }

    [NativeAudioFact]
    public void HeadphonesOnTheRoomsOwnDevice_GoAndComeBackWithIt()
    {
        using var host = Create(new FatzAudioMixerOptions { CueMode = AudioMixerCueMode.SplitCable });
        Assert.True(host.IsCueAvailable, host.CueProblem);
        Assert.False(host.TrySetCueDevice("02", out var problem));
        Assert.NotNull(problem);

        LoseMaster(host);
        Assert.False(host.IsCueAvailable);
        Assert.False(host.TryReopenCue(out _));
        Assert.True(host.TryReopenOutput(out problem), problem);
        Assert.True(host.IsCueAvailable);
    }

    [NativeAudioFact]
    public void MasterLostAndBack_WhileADeckPlays_OneCallPlaysOnFromThere()
    {
        using var host = Create(Second("01", "02"));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);
        using var player = Play(host, 0);
        WaitForSound(host);

        _devices = [Device("02", isDefault: true), Device("03")];
        LoseMaster(host);
        var lost = WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Lost);
        Assert.Equal("01", lost.DeviceId);
        Assert.False(host.IsOutputAvailable);
        Assert.Equal(lost.Message, host.OutputProblem);
        Assert.Equal("01", host.OutputDeviceId);
        Assert.False(host.TryReopenOutput(out var problem)); // not there, and nothing else is taken instead
        Assert.Contains("not connected", problem, StringComparison.Ordinal);
        Assert.Equal("01", host.OutputDeviceId);
        Thread.Sleep(100);
        var held = player.Position;
        Thread.Sleep(200);
        Assert.Equal(held, player.Position, 3); // the song waits
        Assert.DoesNotContain(_events, static e => e.Change == AudioMixerDeviceChange.Returned);

        _devices = [Device("01"), Device("02", isDefault: true), Device("03")];
        Assert.Equal("01", WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Returned).DeviceId);
        Assert.False(host.IsOutputAvailable);
        Assert.True(host.TryReopenOutput(out problem), problem);
        Assert.True(host.IsOutputAvailable);
        Assert.Equal("01", WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Opened).DeviceId);
        Assert.True(host.IsCueAvailable); // untouched
        WaitFor(() => player.Position > held + 0.2, "The song did not go on.");
        Assert.InRange(player.Position - held, 0, 2);
        WaitForSound(host);

        // Nothing is waited for any more, so the device list is left alone.
        Thread.Sleep(100);
        var looks = Volatile.Read(ref _looks);
        Thread.Sleep(200);
        Assert.Equal(looks, Volatile.Read(ref _looks));
        _ = Assert.Single(_events, static e => e.Change == AudioMixerDeviceChange.Returned);
    }

    [NativeAudioFact]
    public void AShortDropout_IsRecoveredWithOneCall_WithoutWaitingForTheEvent()
    {
        using var host = Create(new FatzAudioMixerOptions());
        using var player = Play(host, 0);
        WaitForSound(host);
        LoseMaster(host);
        Thread.Sleep(300);
        var held = player.Position;

        Assert.True(host.TryReopenOutput(out var problem), problem);
        WaitFor(() => player.Position > held + 0.2, "The song did not go on.");
        WaitForSound(host);
    }

    [NativeAudioFact]
    public void CueLostAndBack_TheRoomPlaysOnThroughout()
    {
        using var host = Create(Second("01", "02"));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);
        using var player = Play(host, 1);
        WaitForSound(host);

        _devices = [Device("01", isDefault: true)];
        host.OnLost(AudioMixerOutput.Cue);
        Assert.Equal("02", WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Lost).DeviceId);
        Assert.False(host.IsCueAvailable);
        Assert.True(host.IsOutputAvailable);
        Assert.False(host.TryReopenCue(out _));
        var before = player.Position;

        _devices = [Device("01", isDefault: true), Device("02")];
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Returned);
        Assert.True(host.TryReopenCue(out var problem), problem);
        Assert.True(host.IsCueAvailable);
        Assert.Equal("02", host.CueDeviceId);
        WaitFor(() => player.Position > before + 0.2, "The room stopped.");
        WaitForSound(host);
    }

    [NativeAudioFact]
    public void MasterLostDuringADeckFade_TheFadeEndsAfterItIsBack()
    {
        using var host = Create(new FatzAudioMixerOptions());
        using var player = Play(host, 0);
        WaitForSound(host);
        var deck = host.Mixer.Decks[0];
        deck.Ramp(Fa.DeckParameter.Gain, 0, TimeSpan.FromSeconds(1));
        Thread.Sleep(200);
        LoseMaster(host);
        Thread.Sleep(200);
        var held = player.Position;

        Assert.True(host.TryReopenOutput(out var problem), problem);
        WaitFor(() => player.Position > held + 0.1, "The song did not go on.");
        WaitFor(() => host.Mixer.Output.GetLevels().Peak[0] < 0.001f, "The fade did not end.");
        WaitFor(() => player.Position > held + 1.2, "The song stopped with the fade.");
        deck.Gain = 1;
        WaitForSound(host);
    }

    [NativeAudioFact]
    public void HandlersMayCallTheHost_AndTheMasterVolumeIsTheRooms()
    {
        using var host = Create(new FatzAudioMixerOptions());
        host.DeviceChanged += (sender, e) =>
        {
            if (e.Change == AudioMixerDeviceChange.Returned)
                _ = ((FatzAudioMixerHost)sender!).TryReopenOutput(out _);
        };
        using var player = Play(host, 0);
        WaitForSound(host);
        LoseMaster(host);
        WaitFor(() => host.IsOutputAvailable, "The handler did not open the output again.");
        WaitForSound(host);

        host.MasterVolume = 0;
        WaitFor(() => host.Mixer.Output.GetLevels().Peak[0] < 0.001f, "The room is not silent.");
        WaitFor(
            () => ((IAudioOutputLevelSource)player).TryGetOutputLevels(out var levels) && levels.Peak > 0.1f,
            "The deck's own levels, before the master volume, are silent.");
        host.MasterVolume = 5;
        Assert.Equal(1, host.MasterVolume);
        WaitForSound(host);
    }

    [NativeAudioFact]
    public void ADeckHasOnePlayer_AndIsFreeAgainAfterItsDispose()
    {
        using var host = Create(new FatzAudioMixerOptions());
        var deck = host.Decks[0];
        Assert.False(deck.IsInUse);
        var configuration = new MediaPlayerConfiguration();
        for (var i = 0; i < 20; i++)
        {
            var player = deck.Create(configuration);
            Assert.True(deck.IsInUse);
            Assert.False(host.Decks[1].IsInUse);
            _ = Assert.Throws<InvalidOperationException>(() => deck.Create(configuration));
            Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, "short.wav", new FatzAudioTestMedia.Section(1))));
            player.SetVolume(0.25);
            player.Dispose();
            player.Dispose();
            Assert.False(deck.IsInUse);
            Assert.Null(host.Mixer.Decks[0].Stream);
            Assert.Equal(1, host.Mixer.Decks[0].Gain);
        }
    }

    [NativeAudioFact]
    public void DisposedUnderAPlayer_ThePlayerStopsForGood_AndIsDisposedCleanly()
    {
        var host = Create(new FatzAudioMixerOptions());
        var left = Play(host, 0);
        var right = Play(host, 1);
        WaitForSound(host);
        right.Dispose();

        host.Dispose();
        host.Dispose();
        Assert.True(left.IsOutputLost);
        Assert.False(left.Play());
        left.SetVolume(0.5);
        left.SetTempo(10);
        _ = left.Position;
        _ = left.Stop();
        _ = left.Open(FatzAudioTestMedia.WriteWav(_root, "late.wav", new FatzAudioTestMedia.Section(1)));
        left.Dispose();

        Assert.False(host.IsOutputAvailable);
        Assert.NotNull(host.CueProblem);
        _ = Assert.Throws<ObjectDisposedException>(() => host.Decks[0].Create(new MediaPlayerConfiguration()));
        _ = Assert.Throws<ObjectDisposedException>(() => host.TryReopenOutput(out _));
        _ = Assert.Throws<ObjectDisposedException>(() => { host.MasterVolume = 1; });
    }

    static FatzAudioMixerOptions Second(string? output, string? cue) =>
        new() { OutputDeviceId = output, CueMode = AudioMixerCueMode.SecondDevice, CueDeviceId = cue };

    static Fa.AudioDeviceInfo Device(string id, bool isDefault = false) =>
        new(id, $"Speakers {id}", Fa.DeviceKind.Playback, isDefault, 48000, 2);

    FatzAudioMixerHost Create(FatzAudioMixerOptions options) => new(
        new FatzAudioMixerOptions
        {
            OutputDeviceId = options.OutputDeviceId,
            CueMode = options.CueMode,
            CueDeviceId = options.CueDeviceId,
            Normalization = new NormalizationOptions { CacheDirectory = string.Empty },
        },
        nullOutput: true,
        () =>
        {
            _ = Interlocked.Increment(ref _looks);
            return _devices;
        },
        Watch);

    /// <summary>The output stops as FatzAudio stops one that lost its device, and its notice comes.</summary>
    static void LoseMaster(FatzAudioMixerHost host)
    {
        host.Mixer.Output.Stop();
        host.OnLost(AudioMixerOutput.Master);
    }

    FatzAudioEngine Play(FatzAudioMixerHost host, int deck)
    {
        var player = (FatzAudioEngine)host.Decks[deck].Create(new MediaPlayerConfiguration());
        Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, $"song{deck}.wav", new FatzAudioTestMedia.Section(30))));
        Assert.True(player.Play());
        return player;
    }

    AudioMixerDeviceEventArgs WaitForEvent(AudioMixerOutput output, AudioMixerDeviceChange change)
    {
        AudioMixerDeviceEventArgs? found = null;
        WaitFor(() => (found = _events.LastOrDefault(e => e.Output == output && e.Change == change)) is not null, $"No {change} event for {output}.");
        return found!;
    }

    static void WaitForSound(FatzAudioMixerHost host) => WaitFor(() => host.Mixer.Output.GetLevels().Peak[0] > 0.05f, "The room has no sound.");

    static void WaitFor(Func<bool> condition, string message) => Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), message);
}

/// <summary>A test that needs only the FatzAudio native library; skipped where it is not built, unless the job must have it.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeAudioFactAttribute : FactAttribute
{
    public NativeAudioFactAttribute()
    {
        if (!NativeDeckFactAttribute.Required && !FatzAudioNativeGroup.CanRun)
            Skip = "The FatzAudio native library is not here.";
    }
}

/// <summary><see cref="NativeAudioFactAttribute"/> for a theory.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NativeAudioTheoryAttribute : TheoryAttribute
{
    public NativeAudioTheoryAttribute()
    {
        if (!NativeDeckFactAttribute.Required && !FatzAudioNativeGroup.CanRun)
            Skip = "The FatzAudio native library is not here.";
    }
}
