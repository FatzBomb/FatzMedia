using System.Collections.Concurrent;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Core.Abstractions;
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
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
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
    [InlineData(null, "01")]   // the system default is it
    [InlineData("01", "01")]
    [InlineData("01", "speakers 01")]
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
    public async Task CueLostWhileFadersMove_TheMovesAndMetersGoOn()
    {
        using var host = Create(Second("01", "02"));
        host.DeviceChanged += (_, e) => _events.Enqueue(e);
        host.OnLost(AudioMixerOutput.Cue); // nothing plays: told all the same
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Lost);
        Assert.True(host.TryReopenCue(out var problem), problem);
        using var player = Play(host, 0);
        WaitForSound(host);
        _events.Clear();

        var deck = host.Decks[0].FadeVolumeAsync(0.5, TimeSpan.FromSeconds(1));
        var master = host.FadeMasterVolumeAsync(0.5, TimeSpan.FromSeconds(1), AudioVolumeCurve.SCurve);
        host.OnLost(AudioMixerOutput.Cue);
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Lost);
        Assert.False(host.IsCueAvailable);
        Assert.True(host.IsOutputAvailable);

        Assert.True(await deck.WaitAsync(Patience));
        Assert.True(await master.WaitAsync(Patience));
        Assert.Equal(0.5, host.Decks[0].Volume, 3);
        Assert.Equal(0.5, host.MasterVolume, 3);
        WaitFor(() => Near(MasterPeak(host), DeckPeak(host, 0) / 2), $"The room is at {MasterPeak(host)}, the deck at {DeckPeak(host, 0)}.");
        Assert.True(DeckPeak(host, 0) > 0.05f);
    }

    [NativeAudioFact]
    public void HeadphonesOnOutputs3And4_AreToldLostAndBackWhenTheRoomMoves()
    {
        using var host = Create(new FatzAudioMixerOptions { CueMode = AudioMixerCueMode.Channels34 });
        host.DeviceChanged += (_, e) => _events.Enqueue(e);
        Assert.True(host.IsCueAvailable, host.CueProblem);

        host.OnCueChannels(available: false, "Speakers 02");
        Assert.Equal(host.CueProblem, WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Lost).Message);
        Assert.False(host.IsCueAvailable);
        Assert.True(host.IsOutputAvailable);

        Assert.True(host.TrySetOutputDevice("03", out var problem), problem);
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Opened);
        Assert.True(host.IsCueAvailable);
        _ = Assert.Single(_events, static e => e is { Output: AudioMixerOutput.Cue, Change: AudioMixerDeviceChange.Lost });
    }

    [NativeAudioFact]
    public void Levels_AreTheDecksAndTheMastersOwn_AndZeroForSilence()
    {
        using var host = Create(new FatzAudioMixerOptions());
        Assert.True(host.TryGetMasterLevels(out var levels));
        Assert.True(host.Decks[0].TryGetLevels(out levels));
        Assert.True(host.Decks[1].TryGetLevels(out levels));
        Assert.Equal(default, levels);

        using var player = Play(host, 0); // a sine of 0.5
        player.Normalize = false;
        host.Decks[0].FadeVolumeAsync(0.5, TimeSpan.Zero).Wait(Patience);
        host.MasterVolume = 0.5;
        WaitFor(() => Near(DeckPeak(host, 0), 0.25f), $"The deck is at {DeckPeak(host, 0)}.");
        WaitFor(() => Near(MasterPeak(host), 0.125f), $"The room is at {MasterPeak(host)}.");
        Assert.True(host.Decks[0].TryGetLevels(out levels));
        Assert.Equal(0.25 / Math.Sqrt(2), levels.RmsLeft, 2);
        Assert.Equal(0.25 / Math.Sqrt(2), levels.RmsRight, 2);
        Assert.True(host.Decks[1].TryGetLevels(out levels));
        Assert.Equal(default, levels);

        _ = player.Stop();
        WaitFor(() => DeckPeak(host, 0) == 0 && MasterPeak(host) == 0, "A stopped song still has a level.");

        host.Dispose();
        Assert.False(host.TryGetMasterLevels(out levels));
        Assert.False(host.Decks[0].TryGetLevels(out levels));
        Assert.Equal(default, levels);
    }

    [NativeAudioTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VolumeMoves_ReachTheirTarget_OrAreTakenOver_OrHeld(bool master)
    {
        using var host = Create(new FatzAudioMixerOptions()); // a move needs no song
        double Volume() => master ? host.MasterVolume : host.Decks[0].Volume;
        Task<bool> Move(double volume, double seconds, AudioVolumeCurve curve = AudioVolumeCurve.Linear, CancellationToken token = default) => master
            ? host.FadeMasterVolumeAsync(volume, TimeSpan.FromSeconds(seconds), curve, token)
            : host.Decks[0].FadeVolumeAsync(volume, TimeSpan.FromSeconds(seconds), curve, token);

        foreach (var curve in Enum.GetValues<AudioVolumeCurve>())
        {
            Assert.True(await Move(0.25, 0.1, curve).WaitAsync(Patience));
            Assert.Equal(0.25, Volume(), 3);
            Assert.True(await Move(1, 0.1, curve).WaitAsync(Patience));
            Assert.Equal(1, Volume(), 3);
        }

        var first = Move(0, 60);
        WaitFor(() => Volume() < 0.999, "The move does not start.");
        var second = Move(1, 0.1);
        Assert.False(await first.WaitAsync(Patience));
        Assert.True(await second.WaitAsync(Patience));
        Assert.Equal(1, Volume(), 3);

        using var cancel = new CancellationTokenSource();
        var held = Move(0, 20, token: cancel.Token);
        WaitFor(() => Volume() < 0.98, "The move does not start.");
        await cancel.CancelAsync();
        Assert.False(await held.WaitAsync(Patience));
        var at = Volume();
        Assert.InRange(at, 0.01, 0.98);
        await Task.Delay(300);
        Assert.Equal(at, Volume(), 3);
        WaitFor(() => Math.Abs((master ? host.Mixer.MasterGain : host.Mixer.Decks[0].Gain) - at) < 0.001, "The fader went on.");

        Assert.False(await Move(0, 1, token: cancel.Token).WaitAsync(Patience)); // cancelled before it began
        Assert.Equal(at, Volume(), 3);
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Move(0, -1));
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Move(0, 1, (AudioVolumeCurve)9));

        var last = Move(0, 60);
        host.Dispose();
        Assert.False(await last.WaitAsync(Patience));
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => Move(0, 1));
        _ = Volume();
    }

    [NativeAudioFact]
    public async Task ADeckMove_EndsWithTheNextSong_ThePlayersVolume_OrThePlayer()
    {
        using var host = Create(new FatzAudioMixerOptions());
        var deck = host.Decks[0];
        var player = Play(host, 0);
        player.SetVolume(0.5);

        var move = deck.FadeVolumeAsync(0, TimeSpan.FromSeconds(60));
        Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, "next.wav", new FatzAudioTestMedia.Section(30))));
        Assert.False(await move.WaitAsync(Patience));
        Assert.Equal(0.5, deck.Volume, 3);

        Assert.True(await deck.FadeVolumeAsync(0, TimeSpan.FromSeconds(0.1)).WaitAsync(Patience));
        Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, "last.wav", new FatzAudioTestMedia.Section(30))));
        Assert.Equal(0.5, deck.Volume, 3); // not left silent for the next song

        move = deck.FadeVolumeAsync(0, TimeSpan.FromSeconds(60));
        player.SetVolume(0.75);
        Assert.False(await move.WaitAsync(Patience));
        Assert.Equal(0.75, deck.Volume, 3);

        move = deck.FadeVolumeAsync(0, TimeSpan.FromSeconds(60));
        player.Dispose();
        Assert.False(await move.WaitAsync(Patience));
        Assert.Equal(1, deck.Volume, 3);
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
            WaitForGain(host, 1);
        }
    }

    [NativeAudioFact]
    public void ANewPlayerOnAFreedDeck_FindsNothingOfTheOneBefore_AndIsHeardAtItsOwnVolumeFromTheStart()
    {
        using var host = Create(Second("01", "02"));
        var (deck, native) = (host.Decks[0], host.Mixer.Decks[0]);
        for (var i = 0; i < 6; i++)
        {
            var old = Play(host, 0);
            old.Normalize = false;
            old.SetTempo(20);
            old.SetPitch(3);
            Assert.True(((IAudioFilterHost)old).SetEqualizer(AudioEqualizerSettings.CreateGraphic10Band(-12, -12, -12, -12, -12, -12, -12, -12, -12, -12)));
            Assert.True(((IAudioKaraokeHost)old).SetKaraoke(new AudioKaraokeSettings { Balance = -1 }));
            Assert.True(deck.TrySetRoute(i % 2 == 0 ? AudioMixerDeckRoute.CueOnly : AudioMixerDeckRoute.RoomAndCue, out var problem), problem);
            ((IAudioVolumeSlide)old).SlideVolume(0.1, TimeSpan.FromMinutes(10)); // still running when it goes
            old.Dispose();

            using var player = (FatzAudioEngine)deck.Create(new MediaPlayerConfiguration());
            Assert.Equal(AudioMixerDeckRoute.Room, deck.Route);
            Assert.Equal(1, deck.Volume);
            WaitForGain(host, 1);
            WaitFor(() => !native.Cue, "The deck is still in the headphones.");
            Assert.Equal((0f, 0f, 0f, 0f), (native.TrimDb, native.Eq.Low, native.Eq.Mid, native.Eq.High));

            player.Normalize = false;
            Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, "next.wav", new FatzAudioTestMedia.Section(30))));
            var stream = native.Stream!;
            Assert.Equal((0f, 1f, 0f, 1f), (stream.Pan, stream.Tempo, stream.Pitch, stream.Volume));
            player.SetVolume(0.4);
            WaitForGain(host, 0.4f);                     // before its first sound
            WaitFor(() => DeckPeak(host, 0) == 0, "The old song is still heard.");
            Assert.True(player.Play());
            float left = 0, right = 0;
            WaitFor(
                () =>
                {
                    Assert.True(deck.TryGetLevels(out var levels));
                    (left, right) = (levels.PeakLeft, levels.PeakRight);
                    Assert.True(Math.Max(left, right) < 0.25f, $"Too loud: {left}, {right}.");
                    return Near(left, 0.2f) && Near(right, 0.2f); // a sine of 0.5 (its first moment, resampled, peaks at 0.587), flat and centered
                },
                "The new song is not at its own volume.");
        }
    }

    [NativeAudioFact]
    public void ADisposedPlayersPushOutput_CannotTouchTheDeckOfTheNext()
    {
        using var host = Create(new FatzAudioMixerOptions());
        var native = host.Mixer.Decks[0];
        var old = (FatzAudioEngine)host.Decks[0].Create(new MediaPlayerConfiguration());
        using var late = ((IPushAudioOutputSource)old).CreatePushAudioOutput();
        old.Dispose();
        late.SetVolume(0.25);
        Assert.Equal(1, host.Decks[0].Volume);           // free

        using var player = Play(host, 0);
        var song = native.Stream;
        player.SetVolume(0.5);
        late.SetVolume(0.25);
        late.SlideVolume(0, TimeSpan.FromMinutes(10));
        Assert.Equal(0.5, host.Decks[0].Volume);
        WaitForGain(host, 0.5f);
        Assert.False(late.Create(48000, 2, sourcePath: null));
        Assert.Same(song, native.Stream);
        Assert.Equal(0.5, host.Decks[0].Volume);
    }

    [NativeAudioFact]
    public void ASongThatOpensWhileItsPlayerIsDisposed_IsNotPutOnTheDeckOfTheNext()
    {
        using var host = Create(new FatzAudioMixerOptions());
        var path = FatzAudioTestMedia.WriteWav(_root, "slow.wav", new FatzAudioTestMedia.Section(2));
        var old = (FatzAudioEngine)host.Decks[0].Create(new MediaPlayerConfiguration { SilenceTrim = new SilenceTrimOptions { Enabled = true } });
        FatzAudioEngine? player = null;
        Fa.AudioStream? song = null;

        // Its silence was looked for, the deck comes next: here the player goes and another one takes the deck.
        void Meanwhile(MediaDiagnosticInfo info)
        {
            if (player is not null || info.SourcePath != path || !info.Message.StartsWith("Silence detection complete", StringComparison.Ordinal))
                return;

            old.Dispose();
            player = Play(host, 0);
            player.SetVolume(0.5);
            song = host.Mixer.Decks[0].Stream;
        }

        DiagnosticRouter.DiagnosticOccurred += Meanwhile;
        try
        {
            Assert.False(old.Open(path));
        }
        finally
        {
            DiagnosticRouter.DiagnosticOccurred -= Meanwhile;
        }

        using (player)
        {
            Assert.NotNull(song);
            Assert.Same(song, host.Mixer.Decks[0].Stream);
            Assert.Equal(0.5, host.Decks[0].Volume);
            Assert.NotEqual(AudioEngineState.Playing, old.State);
            Assert.Equal(AudioEngineState.Playing, player!.State);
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

    static float DeckPeak(FatzAudioMixerHost host, int deck) => host.Decks[deck].TryGetLevels(out var levels) ? levels.Peak : -1;

    static float MasterPeak(FatzAudioMixerHost host) => host.TryGetMasterLevels(out var levels) ? levels.Peak : -1;

    static bool Near(float level, float expected) => Math.Abs(level - expected) < 0.01f;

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

    /// <summary>FatzAudio reports a set volume once the block of sound that takes it over is done, up to then the one before.</summary>
    static void WaitForGain(FatzAudioMixerHost host, float gain) =>
        WaitFor(() => host.Mixer.Decks[0].Gain == gain, $"The deck's fader did not get to {gain}.");

    static void WaitForSound(FatzAudioMixerHost host) => WaitFor(() => host.Mixer.Output.GetLevels().Peak[0] > 0.05f, "The room has no sound.");

    static void WaitFor(Func<bool> condition, string message) => Assert.True(SpinWait.SpinUntil(condition, Patience), message);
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
