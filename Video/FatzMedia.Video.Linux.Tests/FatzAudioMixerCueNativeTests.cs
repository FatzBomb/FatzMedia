using System.Collections.Concurrent;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Core.Configuration;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// Listening to a deck in the headphones (<see cref="FatzAudioMixerDeck.TrySetRoute"/>) on simulated devices, read from the
/// levels of the room and of the headphones: what is in the one is not in the other, whichever device goes away. That
/// nothing reaches the devices themselves is tested in Audio's own <c>test_mixer.c</c>.
/// </summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class FatzAudioMixerCueNativeTests : IDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    readonly string _root = Directory.CreateTempSubdirectory("fbm-mixer-cue-").FullName;
    readonly SimulatedAudioDevices _devices = new("Speakers", "Headphones", "TV");
    readonly ConcurrentQueue<AudioMixerDeviceEventArgs> _events = [];

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [NativeAudioFact]
    public void CueOnly_IsInTheHeadphonesAndNotInTheRoom_ThenGoesLiveFromTheSamePlace()
    {
        using var host = Create();
        var deck = host.Decks[1];
        using var player = Load(host, 1);
        Assert.Equal(AudioMixerDeckRoute.Room, deck.Route);
        Assert.True(deck.TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        Assert.Equal(AudioMixerDeckRoute.CueOnly, deck.Route);
        Assert.Equal(0, deck.Volume);

        using (var room = new Loudest(host.TryGetMasterLevels))
        {
            Assert.True(player.Play());
            WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
            WaitFor(() => player.Position > 0.5, () => "The song does not play.");
            player.SetVolume(0.5);                       // the headphones are before the fader, and it stays down
            player.Position = 5;
            WaitFor(() => player.Position > 5.3, () => "The song does not go on after a seek.");
            Assert.Equal(0, room.Peak);
            Assert.True(deck.TryGetLevels(out var levels));
            Assert.Equal(0, levels.Peak);
            Assert.True(Near(CuePeak(host), 0.5f), $"The headphones are at {CuePeak(host)}.");
        }

        var before = player.Position;
        Assert.True(deck.TrySetRoute(AudioMixerDeckRoute.Room, out problem), problem);
        Assert.Equal(AudioMixerDeckRoute.Room, deck.Route);
        Assert.Equal(0.5, deck.Volume, 3);               // where the player put it meanwhile
        Assert.InRange(player.Position - before, -0.001, 5);
        WaitFor(() => Near(MasterPeak(host), 0.25f), () => $"The room is at {MasterPeak(host)}.");
        WaitFor(() => CuePeak(host) == 0, () => "It is still in the headphones.");
        Assert.True(player.Position > before);
    }

    [NativeAudioFact]
    public void TheRoomsDeck_IsInTheHeadphonesOnlyWhenItIsSentThere()
    {
        using var host = Create();
        using var player = Load(host, 0);
        using (var ears = new Loudest(host.TryGetCueLevels))
        {
            Assert.True(player.Play());
            WaitFor(() => Near(MasterPeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}.");
            WaitFor(() => player.Position > 0.5, () => "The song does not play.");
            Assert.Equal(0, ears.Peak);
        }

        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.RoomAndCue, out var problem), problem);
        Assert.Equal(AudioMixerDeckRoute.RoomAndCue, host.Decks[0].Route);
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        host.CueVolume = 0.5;
        host.MasterVolume = 0.2;                          // each its own
        WaitFor(() => Near(CuePeak(host), 0.25f), () => $"The headphones are at {CuePeak(host)}.");
        WaitFor(() => Near(MasterPeak(host), 0.1f), () => $"The room is at {MasterPeak(host)}.");
        host.CueVolume = 7;
        Assert.Equal(1, host.CueVolume);
        host.CueVolume = double.NaN;
        Assert.Equal(0, host.CueVolume);
        WaitFor(() => CuePeak(host) == 0, () => "The headphones are not silent.");
        Assert.Equal(0, host.Mixer.CueMix);               // never the room's mix
    }

    [NativeAudioFact]
    public async Task CueOnly_HoldsThroughVolumesAndTheNextSong_AndOpensWithAMove()
    {
        using var host = Create();
        var deck = host.Decks[0];
        using var player = Load(host, 0);
        player.SetVolume(0.8);
        Assert.True(player.Play());
        WaitFor(() => Near(MasterPeak(host), 0.4f), () => $"The room is at {MasterPeak(host)}.");
        var move = deck.FadeVolumeAsync(0, TimeSpan.FromMinutes(10));
        Assert.True(deck.TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        Assert.False(await move.WaitAsync(Patience));     // the fader is down now
        WaitFor(() => MasterPeak(host) == 0, () => "It is still in the room.");

        using (var room = new Loudest(host.TryGetMasterLevels))
        {
            for (var song = 0; song < 3; song++)
            {
                Assert.True(player.Open(Song()));
                player.SetVolume(0.8);
                Assert.True(player.Play());
                WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
            }

            Assert.True(await deck.FadeVolumeAsync(0, TimeSpan.FromSeconds(1)).WaitAsync(Patience));
            Assert.True(await deck.FadeVolumeAsync(0, TimeSpan.Zero).WaitAsync(Patience));
            Assert.False(await deck.FadeVolumeAsync(1, TimeSpan.FromSeconds(1), cancellationToken: new CancellationToken(canceled: true)).WaitAsync(Patience));
            Assert.Equal(AudioMixerDeckRoute.CueOnly, deck.Route);
            Assert.Equal(0, room.Peak);
        }

        var before = player.Position;
        Assert.True(await deck.FadeVolumeAsync(0.6, TimeSpan.FromSeconds(0.5), AudioVolumeCurve.EqualPower).WaitAsync(Patience));
        Assert.True(player.Position > before);
        Assert.Equal(AudioMixerDeckRoute.RoomAndCue, deck.Route);
        Assert.Equal(0.6, deck.Volume, 3);
        WaitFor(() => Near(MasterPeak(host), 0.3f), () => $"The room is at {MasterPeak(host)}.");
        Assert.True(Near(CuePeak(host), 0.5f), $"The headphones are at {CuePeak(host)}.");
        Assert.True(deck.TrySetRoute(AudioMixerDeckRoute.Room, out problem), problem);
        Assert.Equal(0.6, deck.Volume, 3);
        WaitFor(() => CuePeak(host) == 0, () => "It is still in the headphones.");
    }

    [NativeAudioFact]
    public void TheRoute_MayBeChosenBeforeThePlayer_AndEndsWithIt()
    {
        using var host = Create();
        var deck = host.Decks[0];
        Assert.True(deck.TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        using (var player = Load(host, 0))
        using (var room = new Loudest(host.TryGetMasterLevels))
        {
            Assert.True(player.Play());
            WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
            player.Dispose();
            Assert.Equal(0, room.Peak);
        }

        Assert.Equal(AudioMixerDeckRoute.Room, deck.Route);
        Assert.Equal(1, deck.Volume);
        using var next = Load(host, 0);
        Assert.True(next.Play());
        WaitFor(() => Near(MasterPeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}.");
        Assert.Equal(0, CuePeak(host));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => deck.TrySetRoute((AudioMixerDeckRoute)3, out _));
    }

    [NativeAudioFact]
    public void SpeakersLost_TheRoomsSongIsNeverInTheHeadphones_AndBothSongsWait()
    {
        using var host = Create();
        using var live = Load(host, 0);
        using var next = Load(host, 1);
        Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        Assert.True(live.Play());
        WaitFor(() => Near(MasterPeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}.");
        using (var ears = new Loudest(host.TryGetCueLevels))
        {
            Lose("Speakers", AudioMixerOutput.Master);
            Assert.True(host.IsCueAvailable, host.CueProblem);
            Assert.False(host.TrySetOutputDevice("Headphones", out _));   // nor when asked to
            Assert.False(host.TryReopenOutput(out _));
            Assert.False(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.RoomAndCue, out problem)); // no sound anywhere now
            Assert.Equal(host.OutputProblem, problem);
            Assert.Equal(AudioMixerDeckRoute.Room, host.Decks[0].Route);
            Assert.Equal(AudioMixerDeckRoute.CueOnly, host.Decks[1].Route);
            WaitFor(() => Stands(live), () => "The song goes on without the output.");
            var held = live.Position;

            Assert.True(host.TrySetOutputDevice("TV", out problem), problem);   // another device, headphones untouched
            WaitFor(() => live.Position > held + 0.2 && Near(MasterPeak(host), 0.5f), () => "The room did not go on.");
            Assert.Equal(0, ears.Peak);
        }

        // Lost while only the headphones play: the song waits, and is still not the room's when it is back.
        Assert.True(live.Pause());
        WaitFor(() => MasterPeak(host) == 0, () => "The room is not silent.");
        using var room = new Loudest(host.TryGetMasterLevels);
        Assert.True(next.Play());
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        Lose("TV", AudioMixerOutput.Master);
        WaitFor(() => Stands(next), () => "The song goes on without the output.");
        var waits = next.Position;
        Assert.Equal(0, CuePeak(host));
        _devices.Connect("TV");
        _ = WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Returned);
        Assert.True(host.TryReopenOutput(out problem), problem);
        WaitFor(() => next.Position > waits + 0.2 && Near(CuePeak(host), 0.5f), () => "The headphones did not go on.");
        Assert.Equal(0, room.Peak);
        Assert.Equal(0, host.Mixer.CueMix);
    }

    [NativeAudioTheory]
    [InlineData(true)]    // pulled out
    [InlineData(false)]   // none chosen
    public void HeadphonesGone_TheRoomPlaysOn_AndTheirSongStaysOutOfIt(bool pulled)
    {
        using var host = Create();
        using var live = Load(host, 0);
        using var next = Load(host, 1);
        live.SetVolume(0.2);
        Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        using var room = new Loudest(host.TryGetMasterLevels);
        Assert.True(live.Play());
        Assert.True(next.Play());
        WaitFor(() => Near(MasterPeak(host), 0.1f) && Near(CuePeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}, the headphones at {CuePeak(host)}.");

        if (pulled)
            Lose("Headphones", AudioMixerOutput.Cue);
        else
            Assert.True(host.TrySetCueDevice(null, out problem), problem);
        Assert.False(host.IsCueAvailable);
        Assert.Equal("01", host.OutputDeviceId);
        WaitFor(() => CuePeak(host) == 0, () => "The headphones still have a level.");
        Assert.Equal(AudioMixerDeckRoute.CueOnly, host.Decks[1].Route);
        Assert.False(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.RoomAndCue, out problem));
        Assert.Equal(host.CueProblem, problem);
        Assert.Equal(AudioMixerDeckRoute.Room, host.Decks[0].Route);
        var before = live.Position;
        WaitFor(() => live.Position > before + 0.3, () => "The room stopped.");
        Assert.True(Near(MasterPeak(host), 0.1f), $"The room is at {MasterPeak(host)}.");

        _devices.Connect("Headphones");
        Assert.True(pulled ? host.TryReopenCue(out problem) : host.TrySetCueDevice("Headphones", out problem), problem);
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        Assert.InRange(room.Peak, 0.05f, 0.12f);          // the song of the headphones was never in it
        Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out problem), problem);
        WaitFor(() => MasterPeak(host) > 0.3f, () => $"The room is at {MasterPeak(host)}.");
    }

    [NativeAudioTheory]
    [InlineData(AudioMixerCueMode.None, null, "without headphones")]
    [InlineData(AudioMixerCueMode.SecondDevice, null, "No headphones are chosen")]
    [InlineData(AudioMixerCueMode.SecondDevice, "", "No headphones are chosen")]
    [InlineData(AudioMixerCueMode.SecondDevice, "Speakers", "same device")]
    [InlineData(AudioMixerCueMode.SecondDevice, "Earbuds", "not found")]
    public void WithoutHeadphones_ListeningIsRefusedWithTheReason_AndNothingChanges(AudioMixerCueMode mode, string? cue, string reason)
    {
        using var host = Create(cue, mode);
        using var player = Load(host, 0);
        foreach (var route in new[] { AudioMixerDeckRoute.CueOnly, AudioMixerDeckRoute.RoomAndCue })
        {
            Assert.False(host.Decks[0].TrySetRoute(route, out var problem));
            Assert.Contains(reason, problem, StringComparison.Ordinal);
            Assert.Equal(host.CueProblem, problem);
            Assert.Equal(AudioMixerDeckRoute.Room, host.Decks[0].Route);
            Assert.Equal(1, host.Decks[0].Volume);
        }

        Assert.True(host.TryGetCueLevels(out var levels));
        Assert.Equal(default, levels);
        Assert.Equal(0, player.Position);                 // nothing was started
        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.Room, out _));
    }

    [NativeAudioFact]
    public void NoHeadphonesChosen_FreesTheirDevice_IsNoNews_AndOneCallBringsThemBack()
    {
        using var host = Create();
        for (var round = 0; round < 3; round++)
        {
            Assert.True(host.TrySetCueDevice(round == 1 ? " " : null, out var problem), problem);
            Assert.True(host.TrySetCueDevice(null, out problem), problem);
            Assert.False(host.IsCueAvailable);
            Assert.Contains("No headphones are chosen", host.CueProblem, StringComparison.Ordinal);
            Assert.Null(host.CueDeviceId);
            Assert.False(host.TryReopenCue(out problem)); // not the system default's either
            Assert.Equal(host.CueProblem, problem);
            host.OnLost(AudioMixerOutput.Cue);            // a notice that was on its way
            Assert.Contains("No headphones are chosen", host.CueProblem, StringComparison.Ordinal);
            Assert.True(host.IsOutputAvailable);

            Assert.True(host.TrySetOutputDevice("Headphones", out problem), problem);   // free for the room
            Assert.False(host.TrySetCueDevice("Headphones", out problem));
            Assert.Contains("same device", problem, StringComparison.Ordinal);
            Assert.True(host.TrySetOutputDevice("Speakers", out problem), problem);
            Assert.True(host.TrySetCueDevice("Headphones", out problem), problem);
            Assert.True(host.IsCueAvailable, host.CueProblem);
            Assert.Equal("02", host.CueDeviceId);
        }

        // Waited for, then not wanted any more: its return is nobody's news.
        Assert.DoesNotContain(_events, static e => e.Output == AudioMixerOutput.Cue && e.Change != AudioMixerDeviceChange.Opened);
        Lose("Headphones", AudioMixerOutput.Cue);
        Assert.True(host.TrySetCueDevice(null, out _));
        _devices.Connect("Headphones");
        _devices.Disconnect("Speakers");
        _ = WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Lost);
        _devices.Connect("Speakers");
        _ = WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Returned);
        Assert.DoesNotContain(_events, static e => e is { Output: AudioMixerOutput.Cue, Change: AudioMixerDeviceChange.Returned or AudioMixerDeviceChange.Unavailable });
        _ = Assert.Single(_events, static e => e is { Output: AudioMixerOutput.Cue, Change: AudioMixerDeviceChange.Lost });
    }

    [NativeAudioTheory]
    [InlineData(AudioMixerCueMode.Channels34)]
    [InlineData(AudioMixerCueMode.SplitCable)]
    public void HeadphonesOnTheRoomsDevice_ListenTheSameWay(AudioMixerCueMode mode)
    {
        using var host = Create(null, mode);
        using var player = Load(host, 0);
        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        using var room = new Loudest(host.TryGetMasterLevels);
        Assert.True(player.Play());
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        Assert.Equal(0, room.Peak);
    }

    [NativeAudioFact]
    public void AfterTheMixerIsDisposed_ItSaysSo()
    {
        var host = Create();
        var player = Load(host, 0);
        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.CueOnly, out _));
        host.Dispose();
        player.Dispose();
        _ = host.Decks[0].Route;
        _ = host.CueVolume;
        Assert.False(host.TryGetCueLevels(out _));
        _ = Assert.Throws<ObjectDisposedException>(() => host.Decks[0].TrySetRoute(AudioMixerDeckRoute.Room, out _));
        _ = Assert.Throws<ObjectDisposedException>(() => host.CueVolume = 1);
        _ = Assert.Throws<ObjectDisposedException>(() => host.TrySetCueDevice(null, out _));
        _devices.Disconnect("Speakers");                  // it no longer listens
    }

    [NativeAudioTheory]
    [InlineData(false)]   // others than the open ones
    [InlineData(true)]    // again after they were lost
    public async Task HeadphonesThatTakeLongToOpen_KeepNothingOfTheRoomWaiting(bool lost)
    {
        using var host = Create();
        using var live = Load(host, 0);
        using var next = Load(host, 1);
        Assert.True(live.Play());
        WaitFor(() => Near(MasterPeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}.");
        if (lost)
        {
            Lose("Headphones", AudioMixerOutput.Cue);
            _devices.Connect("Headphones");
        }

        host.Engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
        var opening = BeginOpening(() => lost ? host.TryReopenCue(out _) : host.TrySetCueDevice("TV", out _));
        Prompt("deck volume", () => live.SetVolume(0.6));
        Prompt("deck fade", () => _ = host.Decks[0].FadeVolumeAsync(0.5, TimeSpan.FromSeconds(0.1)));
        Prompt("route", () => Assert.Equal(!lost, host.Decks[1].TrySetRoute(AudioMixerDeckRoute.CueOnly, out _)));
        Prompt("room route", () => Assert.True(host.Decks[1].TrySetRoute(AudioMixerDeckRoute.Room, out _)));
        Prompt("play", () => Assert.True(next.Play()));
        Prompt("seek", () => next.Position = 5);
        Prompt("pause", () => Assert.True(next.Pause()));
        Prompt("deck levels", () => Assert.True(host.Decks[0].TryGetLevels(out _)));
        Prompt("cue levels", () => Assert.True(host.TryGetCueLevels(out _)));
        Prompt("master volume", () => host.MasterVolume = 0.9);
        Prompt("master fade", () => _ = host.FadeMasterVolumeAsync(1, TimeSpan.FromSeconds(0.1)));
        Prompt("cue volume", () => host.CueVolume = 0.9);
        Prompt("state", () => _ = (host.IsCueAvailable, host.IsOutputAvailable, host.CueProblem, host.CueDeviceId));
        var before = live.Position;
        WaitFor(() => live.Position > before, () => "The room's song stands still.");

        // The speakers go and are back: seen, told and opened while the headphones are still at it.
        Lose("Speakers", AudioMixerOutput.Master);
        _devices.Connect("Speakers");
        _ = WaitForEvent(AudioMixerOutput.Master, AudioMixerDeviceChange.Returned);
        Prompt("taken", () => Assert.False(host.TrySetOutputDevice(lost ? "Headphones" : "TV", out _)));
        Prompt("reopen", () => Assert.True(host.TryReopenOutput(out _)));
        before = live.Position;
        WaitFor(() => live.Position > before, () => "The room did not go on.");
        Assert.False(opening.IsCompleted, "The headphones were open before the room was done: nothing was measured.");

        Assert.True(await opening.WaitAsync(Patience));
        Assert.True(host.IsCueAvailable, host.CueProblem);
        Assert.Equal(lost ? "02" : "03", host.CueDeviceId);
        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.RoomAndCue, out var problem), problem);
        WaitFor(() => CuePeak(host) > 0.2f, () => "Nothing in the headphones.");
    }

    [NativeAudioFact]
    public async Task SpeakersThatTakeLongToOpen_KeepNoVolumeAndNoHeadphonesWaiting()
    {
        using var host = Create();
        using var live = Load(host, 0);
        Assert.True(live.Play());
        WaitFor(() => Near(MasterPeak(host), 0.5f), () => $"The room is at {MasterPeak(host)}.");
        host.Engine.SimulateOpenTime(TimeSpan.FromSeconds(1.5), TimeSpan.Zero);
        var opening = BeginOpening(() => host.TrySetOutputDevice("TV", out _));
        Prompt("deck volume", () => live.SetVolume(0.6));
        Prompt("deck fade", () => _ = host.Decks[0].FadeVolumeAsync(1, TimeSpan.FromSeconds(0.1)));
        Prompt("route", () => Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.RoomAndCue, out _)));
        Prompt("master volume", () => host.MasterVolume = 0.9);
        Prompt("levels", () => Assert.True(host.TryGetMasterLevels(out _)));
        Prompt("taken", () => Assert.False(host.TrySetCueDevice("TV", out _)));
        Prompt("no headphones", () => Assert.True(host.TrySetCueDevice(null, out _)));
        Prompt("headphones", () => Assert.True(host.TrySetCueDevice("Headphones", out _)));
        Assert.False(opening.IsCompleted, "The speakers were open before that: nothing was measured.");
        Assert.True(await opening.WaitAsync(Patience));
        WaitFor(() => MasterPeak(host) > 0.4f, () => $"The room is at {MasterPeak(host)}.");
    }

    [NativeAudioFact]
    public async Task HeadphonesThatWontOpen_LeaveTheOnesBefore_UnlessThoseWereLost()
    {
        using var host = Create();
        using var player = Load(host, 0);
        Assert.True(host.Decks[0].TrySetRoute(AudioMixerDeckRoute.CueOnly, out var problem), problem);
        Assert.True(player.Play());
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        host.Engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.FromSeconds(-0.2));
        Assert.False(host.TrySetCueDevice("TV", out problem));
        Assert.NotNull(problem);
        Assert.True(host.IsCueAvailable, host.CueProblem);
        Assert.Equal("02", host.CueDeviceId);
        WaitFor(() => Near(CuePeak(host), 0.5f), () => $"The headphones are at {CuePeak(host)}.");
        Assert.False(host.TrySetOutputDevice("Headphones", out _));

        Lose("Headphones", AudioMixerOutput.Cue);
        Assert.False(host.TrySetCueDevice("TV", out problem));
        Assert.Equal(host.CueProblem, problem);
        Assert.Equal("03", host.CueDeviceId);

        // Unplugged while they open: lost as soon as they are open, and told.
        host.Engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.FromSeconds(0.5));
        _events.Clear();
        var opening = BeginOpening(() => host.TrySetCueDevice("TV", out _));
        _devices.Disconnect("TV");
        _ = await opening.WaitAsync(Patience);
        _ = WaitForEvent(AudioMixerOutput.Cue, AudioMixerDeviceChange.Lost);
        Assert.False(host.IsCueAvailable);
        Assert.Equal(AudioMixerDeckRoute.CueOnly, host.Decks[0].Route);
        Assert.Equal(0, MasterPeak(host));

        // Disposed while they open.
        _devices.Connect("Headphones");
        host.Engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.FromSeconds(0.5));
        opening = BeginOpening(() => host.TrySetCueDevice("Headphones", out _));
        host.Dispose();
        _ = await opening.WaitAsync(Patience);
    }

    /// <summary>Starts a call that takes long on another thread, and returns when it is well inside it.</summary>
    static Task<bool> BeginOpening(Func<bool> open)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var thread = new Thread(() =>
        {
            Volatile.Write(ref started, true);
            try
            {
                result.SetResult(open());
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        });
        thread.Start();
        WaitFor(() => Volatile.Read(ref started), () => "The thread did not start.");
        Thread.Sleep(100);
        Assert.False(result.Task.IsCompleted);
        return result.Task;
    }

    /// <summary>A call that must not wait for a device: far under the time the device takes.</summary>
    static void Prompt(string what, Action call)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        call();
        Assert.True(clock.ElapsedMilliseconds < 200, $"{what} took {clock.ElapsedMilliseconds} ms.");
    }

    delegate bool Meter(out AudioOutputLevels levels);

    /// <summary>The highest level a meter shows from here on, read all the time.</summary>
    sealed class Loudest : IDisposable
    {
        readonly Meter _meter;
        readonly CancellationTokenSource _stop = new();
        readonly Thread _thread;
        float _peak;

        public Loudest(Meter meter)
        {
            _meter = meter;
            _ = meter(out _);
            _thread = new Thread(() =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    Read();
                    Thread.Sleep(5);
                }
            });
            _thread.Start();
        }

        public float Peak
        {
            get
            {
                Read();
                return Volatile.Read(ref _peak);
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join();
            _stop.Dispose();
        }

        void Read()
        {
            lock (_stop)
            {
                if (_meter(out var levels))
                    _peak = Math.Max(_peak, levels.Peak);
            }
        }
    }

    FatzAudioMixerHost Create(string? cue = "Headphones", AudioMixerCueMode mode = AudioMixerCueMode.SecondDevice)
    {
        var host = new FatzAudioMixerHost(new FatzAudioMixerOptions
        {
            SimulatedDevices = _devices,
            CueMode = mode,
            CueDeviceId = cue,
            Normalization = new NormalizationOptions { CacheDirectory = string.Empty },
        });
        host.DeviceChanged += (_, e) => _events.Enqueue(e);
        _ = host.TryGetCueLevels(out _); // starts the meters
        _ = host.TryGetMasterLevels(out _);
        return host;
    }

    /// <summary>A sine of 0.5, not normalized, loaded on the deck.</summary>
    FatzAudioEngine Load(FatzAudioMixerHost host, int deck)
    {
        var player = (FatzAudioEngine)host.Decks[deck].Create(new MediaPlayerConfiguration());
        player.Normalize = false;
        Assert.True(player.Open(Song()));
        return player;
    }

    string Song() => FatzAudioTestMedia.WriteWav(_root, $"{Guid.NewGuid():N}.wav", new FatzAudioTestMedia.Section(120));

    void Lose(string device, AudioMixerOutput output)
    {
        _events.Clear();
        _devices.Disconnect(device);
        _ = WaitForEvent(output, AudioMixerDeviceChange.Lost);
    }

    AudioMixerDeviceEventArgs WaitForEvent(AudioMixerOutput output, AudioMixerDeviceChange change)
    {
        AudioMixerDeviceEventArgs? found = null;
        WaitFor(() => (found = _events.LastOrDefault(e => e.Output == output && e.Change == change)) is not null, () => $"No {change} event for {output}.");
        return found!;
    }

    static bool Stands(FatzAudioEngine player)
    {
        var position = player.Position;
        Thread.Sleep(200);
        return player.Position == position;
    }

    static float MasterPeak(FatzAudioMixerHost host) => host.TryGetMasterLevels(out var levels) ? levels.Peak : -1;

    static float CuePeak(FatzAudioMixerHost host) => host.TryGetCueLevels(out var levels) ? levels.Peak : -1;

    static bool Near(float level, float expected) => Math.Abs(level - expected) < 0.01f;

    static void WaitFor(Func<bool> condition, Func<string> message)
    {
        if (!SpinWait.SpinUntil(() =>
        {
            if (condition())
                return true;
            Thread.Sleep(5);
            return false;
        }, Patience))
        {
            Assert.Fail(message());
        }
    }
}
