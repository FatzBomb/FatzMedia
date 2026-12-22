using Xunit;

namespace FatzMedia.Audio.Tests;

/// <summary>The DJ mixer and its decks (the native white-box test checks the audio itself).</summary>
public class DjMixerTests
{
    static AudioEngine CreateHeadless() => AudioEngine.Create(new AudioEngineOptions { NullOutput = true, NoCache = true });

    [Fact]
    public void Create_HasTwoDecksOnTheirSides()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        Assert.Equal(2, mixer.Decks.Count);
        Assert.Equal(CrossfaderSide.A, mixer.Decks[0].Side);
        Assert.Equal(CrossfaderSide.B, mixer.Decks[1].Side);
        Assert.Equal(0.5f, mixer.Crossfader.Position);
        Assert.Equal(CrossfaderCurve.ConstantPower, mixer.Crossfader.Curve);
        Assert.Equal(2, mixer.OutputChannels);
        Assert.Null(mixer.CueChannel);
        Assert.True(mixer.Output.IsStarted);
    }

    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RampAsync_SaysWhetherTheTargetWasReached()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        var deck = mixer.Decks[0];

        Assert.True(await deck.RampAsync(DeckParameter.Gain, 0.25f, TimeSpan.FromMilliseconds(80), Curve.EqualPower).WaitAsync(Patience));
        Assert.Equal(0.25f, deck.Gain);
        Assert.True(await mixer.RampAsync(MixerParameter.MasterGain, 0.5f, TimeSpan.Zero).WaitAsync(Patience));
        Assert.Equal(0.5f, mixer.MasterGain);

        // Taken over by a set, by a ramp that nobody awaits, and by another awaited one.
        var first = deck.RampAsync(DeckParameter.Gain, 1f, TimeSpan.FromMinutes(10));
        deck.Gain = 0.5f;
        Assert.False(await first.WaitAsync(Patience));
        first = mixer.RampAsync(MixerParameter.MasterGain, 1f, TimeSpan.FromMinutes(10));
        mixer.Ramp(MixerParameter.MasterGain, 0f, TimeSpan.FromMinutes(10));
        Assert.False(await first.WaitAsync(Patience));
        first = mixer.RampAsync(MixerParameter.MasterGain, 1f, TimeSpan.FromMinutes(10));
        var second = mixer.RampAsync(MixerParameter.MasterGain, 1f, TimeSpan.FromMilliseconds(20));
        Assert.False(await first.WaitAsync(Patience));
        Assert.True(await second.WaitAsync(Patience));
        Assert.Equal(1f, mixer.MasterGain);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = deck.RampAsync(DeckParameter.Gain, 1f, TimeSpan.FromSeconds(-1)); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RampAsync_EndsWithTheMixer(bool byDevice)
    {
        using var engine = CreateHeadless();
        var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var stop = new CancellationTokenSource();
        var given = mixer.Decks[1].RampAsync(DeckParameter.Gain, 0f, TimeSpan.FromMinutes(10), cancellationToken: stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(Patience));

        var deck = mixer.Decks[0].RampAsync(DeckParameter.Gain, 0f, TimeSpan.FromMinutes(10));
        var master = mixer.RampAsync(MixerParameter.MasterGain, 0f, TimeSpan.FromMinutes(10));
        if (byDevice) mixer.Output.Dispose();
        else mixer.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => deck.WaitAsync(Patience));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => master.WaitAsync(Patience));
        Assert.Throws<ObjectDisposedException>(() => { _ = mixer.Decks[0].RampAsync(DeckParameter.Gain, 0f, TimeSpan.Zero); });
        mixer.Dispose();
    }

    [Fact]
    public void OpenAndClose_ManyTimes_ReleasesTheMixerWithItsDevice()
    {
        using var engine = CreateHeadless();
        // Disposing the mixer closes its device, which destroys the native mixer (fa_mixer_destroy): nothing is
        // left to free, so cycles neither throw nor pile up devices.
        for (var i = 0; i < 25; i++)
        {
            var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
            Assert.True(mixer.Output.IsStarted);
            mixer.Dispose();
            Assert.True(mixer.Output.IsDisposed);
            mixer.Dispose();   // a second dispose is harmless
        }

        using var again = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        Assert.Equal(2, again.Decks.Count);
    }

    [Fact]
    public void Channels34_OpensFourChannels()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Cue = CueOutput.Channels34 });
        Assert.Equal(4, mixer.OutputChannels);
        Assert.Equal(2, mixer.CueChannel);
    }

    [Fact]
    public void CueDevice_OpensTheHeadphonesAndLinesUp()
    {
        using var engine = CreateHeadless();
        var output = new AudioDeviceInfo("x", "x", DeviceKind.Capture, false, 48000, 2);
        Assert.Throws<ArgumentException>(() => CueOutput.Device(output));
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Cue = CueOutput.Device(), Latency = LatencyMode.Normal });
        Assert.Equal(2, mixer.OutputChannels);
        Assert.Null(mixer.CueChannel);
        mixer.CueTrim = TimeSpan.FromMilliseconds(400);
        Assert.Equal(TimeSpan.FromMilliseconds(250), mixer.CueTrim);
        mixer.CueTrim = TimeSpan.FromMilliseconds(-12);
        Assert.Equal(TimeSpan.FromMilliseconds(-12), mixer.CueTrim);
        Assert.True(Enum.IsDefined(mixer.Latency.CueAligned));
        Assert.True(mixer.Latency.CueAlignment >= TimeSpan.Zero);
        mixer.SetCueDevice(null);   // the default output again
        Assert.Throws<ArgumentException>(() => mixer.SetCueDevice(output));
        var ex = Assert.Throws<AudioException>(() => mixer.SetCueDevice(new AudioDeviceInfo("zz", "zz", DeviceKind.Playback, false, 48000, 2)));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public void CueDevice_LineUpOffReportsOff()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Cue = CueOutput.Device(lineUp: false) });
        Assert.Equal(CueAlign.Off, mixer.Latency.CueAligned);
        Assert.Equal(TimeSpan.Zero, mixer.Latency.CueAlignment);
        using var plain = engine.CreateDjMixer();
        Assert.Equal(CueAlign.None, plain.Latency.CueAligned);
        var ex = Assert.Throws<AudioException>(() => plain.SetCueDevice(null));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    static AudioDeviceInfo Playback(string id) => new(id, id, DeviceKind.Playback, false, 48000, 2);

    [Fact]
    public void NoFallback_NeedsTwoNamedDevices()
    {
        using var engine = CreateHeadless();
        AudioDeviceInfo speakers = Playback("01"), headphones = Playback("02");
        foreach (var options in new DjMixerOptions[]
        {
            new() { NoFallback = true },
            new() { NoFallback = true, Output = Playback("") },
            new() { NoFallback = true, Output = speakers, Cue = CueOutput.Device() },
            new() { NoFallback = true, Output = speakers, Cue = CueOutput.Device(speakers) },
        })
            Assert.Throws<ArgumentException>(() => engine.CreateDjMixer(options));

        using var plain = engine.CreateDjMixer();
        Assert.Equal(OutputOptions.None, plain.Output.Options);
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { NoFallback = true, Output = speakers, Cue = CueOutput.Device(headphones) });
        Assert.Equal(OutputOptions.NoFallback, mixer.Output.Options);
        // Neither goes to the default or to the other's device; both stay as they are.
        foreach (var refused in new[] { null, headphones })
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(() => mixer.SetOutputDevice(refused)).ErrorCode);
        foreach (var refused in new[] { null, speakers })
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(() => mixer.SetCueDevice(refused)).ErrorCode);
        Assert.Throws<ArgumentException>(() => mixer.Output.MoveTo(null));
        Assert.Same(speakers, mixer.Output.Info);
        Assert.True(mixer.Output.IsStarted);
    }

    [Fact]
    public void CueOptional_TheRoomPlaysWithoutHeadphones_UntilTheyAreSet()
    {
        using var engine = CreateHeadless();
        AudioDeviceInfo speakers = Playback("01"), headphones = Playback("02");
        foreach (var options in new DjMixerOptions[]
        {
            new() { CueOptional = true, Output = speakers, Cue = CueOutput.Device(headphones) },
            new() { CueOptional = true, NoFallback = true, Output = speakers },
        })
            Assert.Throws<ArgumentException>(() => engine.CreateDjMixer(options));

        foreach (var cue in new[] { null, speakers })
        {
            using var mixer = engine.CreateDjMixer(new DjMixerOptions { NoFallback = true, CueOptional = true, Output = speakers, Cue = CueOutput.Device(cue) });
            Assert.True(mixer.Output.IsStarted);
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(() => mixer.SetCueDevice(speakers)).ErrorCode);
            mixer.SetCueDevice(headphones);
            mixer.CloseCueDevice();
            mixer.CloseCueDevice();
            Assert.Equal(0, mixer.GetCueLevels().Peak[0]);
            mixer.SetCueDevice(headphones);
        }
    }

    [Fact]
    public async Task SetOutputDevice_MovesTheMaster_AndTheDecksPlayOn()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { NoFallback = true, Output = Playback("01") });
        using var song = engine.OpenMemory(TestAudio.SineWav(seconds: 30));
        mixer.Decks[0].Load(song);
        song.Play();
        await TestAudio.WaitFor(() => song.Position > TimeSpan.FromMilliseconds(200));
        mixer.Output.Stop();
        var other = Playback("03");
        var at = song.Position;
        mixer.SetOutputDevice(other);
        Assert.Same(other, mixer.Output.Info);
        Assert.True(mixer.Output.IsStarted);   // started, whatever it was before
        Assert.Same(song, mixer.Decks[0].Stream);
        await TestAudio.WaitFor(() => song.Position > at + TimeSpan.FromMilliseconds(200));
        Assert.Throws<ArgumentException>(() => mixer.SetOutputDevice(new AudioDeviceInfo("01", "mic", DeviceKind.Capture, false, 48000, 2)));
        using var plain = engine.CreateDjMixer();
        plain.SetOutputDevice(other);
        plain.SetOutputDevice(null);           // the default again
        Assert.Null(plain.Output.Info);
    }

    [Fact]
    public void LostOutputs_RaiseTheirOwnEvents()
    {
        // The native test loses the devices; here only the event types are told apart.
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        int output = 0, cue = 0;
        mixer.OutputLost += (_, _) => output++;
        mixer.CueLost += (_, _) => cue++;
        mixer.Raise(7, 0, 0);    // FA_EVENT_DEVICE_CHANGED
        Assert.Equal((1, 0), (output, cue));
        mixer.Raise(17, 0, 0);   // FA_EVENT_CUE_LOST
        Assert.Equal((1, 1), (output, cue));
    }

    [Fact]
    public async Task HeadphonesThatTakeLongToOpen_KeepNoOtherCallWaiting()
    {
        // The native test times every call; here the binding holds nothing of its own around the open.
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Cue = CueOutput.Device(null) });
        Assert.True(mixer.IsCueOpen);
        engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.FromSeconds(-1));
        using var started = new ManualResetEventSlim();
        var headphones = new AudioDeviceInfo("02", "Headphones", DeviceKind.Playback, false, 48000, 2);
        var open = Task.Run(() =>
        {
            started.Set();
            mixer.SetCueDevice(headphones);
        });
        started.Wait();
        await Task.Delay(100);
        mixer.Decks[0].Gain = 0.5f;
        mixer.MasterGain = 0.5f;
        mixer.CueGain = 0.5f;
        Assert.True(mixer.IsCueOpen);           // the ones before
        Assert.False(open.IsCompleted);
        var ex = await Assert.ThrowsAsync<AudioException>(() => open);
        Assert.Equal(ErrorCode.Device, ex.ErrorCode);
        Assert.True(mixer.IsCueOpen);
        engine.SimulateOpenTime(TimeSpan.Zero, TimeSpan.Zero);
        mixer.SetCueDevice(headphones);
        Assert.True(mixer.IsCueOpen);
        mixer.CloseCueDevice();
        Assert.False(mixer.IsCueOpen);
        mixer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => mixer.IsCueOpen);
    }

    [Fact]
    public void Planned_ModesReportNotImplemented()
    {
        using var engine = CreateHeadless();
        var ex = Assert.Throws<AudioException>(() => engine.CreateDjMixer(new DjMixerOptions { Decks = 4 }));
        Assert.Equal(ErrorCode.NotImplemented, ex.ErrorCode);
        ex = Assert.Throws<AudioException>(() => engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Exclusive }));
        Assert.Equal(ErrorCode.NotImplemented, ex.ErrorCode);
    }

    [Fact]
    public void Parameters_RoundTripAndClamp()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        var a = mixer.Decks[0];
        a.Gain = 0.25f;
        a.TrimDb = 30f;
        a.Eq.Low = -100f;
        a.Eq.High = 3f;
        a.Side = CrossfaderSide.Thru;
        a.Cue = true;
        mixer.Crossfader.Position = 1f;
        mixer.Crossfader.Curve = CrossfaderCurve.Linear;
        mixer.MasterGain = 0.5f;
        mixer.CueMix = 0.25f;
        mixer.CueGain = 2f;
        Assert.Equal(0.25f, a.Gain);
        Assert.Equal(12f, a.TrimDb);
        Assert.Equal(DeckEq.Kill, a.Eq.Low);
        Assert.Equal(3f, a.Eq.High);
        Assert.Equal(CrossfaderSide.Thru, a.Side);
        Assert.True(a.Cue);
        Assert.Equal(1f, mixer.Crossfader.Position);
        Assert.Equal(CrossfaderCurve.Linear, mixer.Crossfader.Curve);
        Assert.Equal(0.5f, mixer.MasterGain);
        Assert.Equal(0.25f, mixer.CueMix);
        Assert.Equal(2f, mixer.CueGain);
        mixer.Crossfader.Ramp(0f, TimeSpan.FromSeconds(1));
        a.Ramp(DeckParameter.EqMidDb, -6f, TimeSpan.FromMilliseconds(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.Ramp(DeckParameter.Gain, 1f, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Load_MovesStreamsAndUnloadLeavesThemOpen()
    {
        using var engine = CreateHeadless();
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        var mixer = engine.CreateDjMixer();
        DjDeck a = mixer.Decks[0], b = mixer.Decks[1];
        a.Load(s);
        Assert.Same(s, a.Stream);
        Assert.Same(mixer.Output, s.Device);
        b.Load(s);                       // moves to B
        Assert.Null(a.Stream);
        Assert.Same(s, b.Stream);
        b.CuePoint = 1000;
        Assert.Equal(1000, b.CuePoint);
        b.Loop = new DeckLoop(2000, 9000);
        Assert.Equal(new DeckLoop(2000, 9000), b.Loop);
        s.Play();
        mixer.Crossfader.Position = 1f;  // B heard
        var ex = Assert.Throws<AudioException>(() => b.Unload());
        Assert.Equal(ErrorCode.Busy, ex.ErrorCode);
        b.ReturnToCuePoint();
        Assert.Equal(StreamState.Paused, s.State);
        Assert.Equal(1000, s.PositionFrames);
        var levels = b.GetLevels();
        Assert.Equal(2, levels.Peak.Length);
        mixer.Dispose();                 // unloads: the stream stays open, detached
        Assert.Null(s.Device);
        Assert.Equal(1000, s.PositionFrames);
        using var empty = engine.CreateDjMixer();
        var ex2 = Assert.Throws<AudioException>(() => empty.Decks[0].ReturnToCuePoint());
        Assert.Equal(ErrorCode.NotFound, ex2.ErrorCode);
    }

    [Fact]
    public void Sync_MatchesTempoAndReportsBeats()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var sa = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        using var sb = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        DjDeck a = mixer.Decks[0], b = mixer.Decks[1];
        a.Load(sa);
        b.Load(sb);
        Assert.Null(b.BeatInfo);                                   // no grid yet
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<AudioException>(() => b.SyncTo(a)).ErrorCode);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<AudioException>(() => b.LoopBeats(4)).ErrorCode);
        const int Rate = 44100;   // TestAudio.SineWav
        sa.BeatGrid = new BeatGrid(120, 0, Rate);
        sb.BeatGrid = new BeatGrid(125, 0, Rate);
        sa.Play();
        b.SyncTo(a, SyncMode.Tempo);
        Assert.Equal(0.96f, sb.Tempo, 4);
        var info = b.BeatInfo!.Value;
        Assert.Equal(120.0, info.Bpm, 2);
        Assert.True(info.Synced);
        Assert.False(info.Locked);
        b.Unsync();
        Assert.False(b.BeatInfo!.Value.Synced);
        Assert.Equal(0.16f, b.SyncRange, 3);
        b.SyncRange = 5f;
        Assert.Equal(1f, b.SyncRange);
        b.SyncRange = 0.05f;
        sb.BeatGrid = new BeatGrid(150, 0, Rate);
        Assert.Equal(ErrorCode.OutOfRange, Assert.Throws<AudioException>(() => b.SyncTo(a)).ErrorCode);
        a.LoopBeats(2);
        Assert.NotNull(a.Loop);
        a.LoopBeats(0);
        Assert.Null(a.Loop);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(() => a.BeatJump(0)).ErrorCode);
        sb.BeatGrid = null;
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<AudioException>(() => b.BeatJump(4)).ErrorCode);
        var before = sb.PositionFrames;
        sb.BeatGrid = new BeatGrid(120, 0, Rate);
        b.BeatJump(4);                                              // paused: the position moves 2 s
        Assert.Equal(before + 2 * Rate, sb.PositionFrames);
    }

    [Fact]
    public async Task Slip_ReverseCountsOnAndReturns()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        const int Rate = 44100;   // TestAudio.SineWav
        DjDeck a = mixer.Decks[0];
        a.Load(s);
        Assert.False(a.Slip);
        a.Slip = true;
        Assert.True(a.Slip);
        Assert.Null(a.SlipPosition);
        a.SlipReturn();                                             // none runs: nothing happens
        s.Play();
        await TestAudio.WaitFor(() => s.PositionFrames > Rate / 2);
        s.Reverse = true;
        var from = a.SlipPosition!.Value;
        await TestAudio.WaitFor(() => a.SlipPosition > from + Rate / 5);      // counts on while playing backwards
        Assert.True(s.PositionFrames < from);
        a.SlipReturn();
        Assert.Null(a.SlipPosition);
        Assert.False(s.Reverse);
        await TestAudio.WaitFor(() => s.PositionFrames > from + Rate / 5);    // back where it would be
        a.Slip = false;
        Assert.False(a.Slip);
    }

    [Fact]
    public async Task AutoMix_StartSkipStop()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var sa = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        using var sb = engine.OpenMemory(TestAudio.SineWav(seconds: 4));
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<AudioException>(() => mixer.AutoMix.Skip()).ErrorCode);   // off
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(
            () => mixer.AutoMix.Start(new AutoMixOptions { Length = TimeSpan.FromMilliseconds(100) })).ErrorCode);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<AudioException>(
            () => mixer.AutoMix.Start(new AutoMixOptions { RestoreTempo = true, RestoreTime = TimeSpan.FromMinutes(6) })).ErrorCode);
        var started = new TaskCompletionSource<DjDeck>(TaskCreationOptions.RunContinuationsAsynchronously);
        mixer.AutoMix.Started += (s, e) => started.TrySetResult(e.Deck);
        mixer.AutoMix.Start(new AutoMixOptions { Length = TimeSpan.FromSeconds(1), BassSwap = true, RestoreTempo = true });
        Assert.True(mixer.AutoMix.IsOn);
        mixer.Decks[0].Load(sa);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<AudioException>(() => mixer.AutoMix.Skip()).ErrorCode);   // nothing plays
        sa.Play();
        mixer.Decks[1].Load(sb);
        mixer.AutoMix.Skip();
        Assert.Same(mixer.Decks[1], await started.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        mixer.AutoMix.Stop();
        Assert.False(mixer.AutoMix.IsOn);
    }

    [Fact]
    public void DisposedStream_LeavesTheDeck()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        var s = engine.OpenMemory(TestAudio.SineWav(seconds: 1));
        mixer.Decks[0].Load(s);
        s.Dispose();
        Assert.Null(mixer.Decks[0].Stream);
        Assert.Null(mixer.Decks[0].Loop);
    }

    [Fact]
    public void Mics_AddRoundTripAndRemove()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        Assert.Empty(mixer.Mics);
        Assert.Null(mixer.Latency.MicInput[0]);
        using var mic = mixer.AddMic(new MicOptions { Channel = 0 });
        using var second = mixer.AddMic(new MicOptions { Channel = 1, Monitor = false });
        Assert.Equal([mic, second], mixer.Mics);
        Assert.Equal(0, mic.Index);
        Assert.Equal(1, second.Index);
        var ex = Assert.Throws<AudioException>(() => mixer.AddMic());
        Assert.Equal(ErrorCode.Busy, ex.ErrorCode);

        Assert.Equal(-50f, mic.GateDb);
        Assert.True(mic.LowCut);
        Assert.True(mic.Monitor);
        Assert.False(second.Monitor);
        mic.GainDb = 100f;
        mic.Pan = -0.5f;
        mic.Muted = true;
        mic.GateDb = -200f;
        mic.LowCut = false;
        Assert.Equal(40f, mic.GainDb);
        Assert.Equal(-0.5f, mic.Pan);
        Assert.True(mic.Muted);
        Assert.Equal(-100f, mic.GateDb);
        Assert.False(mic.LowCut);

        Assert.Empty(mic.GetEqualizer());
        mic.SetEqualizer(EqualizerPreset.LiveVocal);
        Assert.Equal(Equalizer.GetPreset(EqualizerPreset.LiveVocal), mic.GetEqualizer());
        Assert.Equal("Live vocal", Equalizer.GetPresetName(EqualizerPreset.LiveVocal));
        var levels = mic.GetLevels();
        Assert.Equal(0f, levels.Peak);

        var latency = mixer.Latency;
        Assert.True(latency.Master > TimeSpan.Zero);
        Assert.True(latency.Cue <= latency.Master);   // the master adds the limiter's look-ahead
        Assert.True(mic.InputLatency > TimeSpan.Zero);
        Assert.Equal(latency.MicInput[0]!.Value + latency.Master, latency.MicMonitor[0]);

        mic.Dispose();
        Assert.Equal([second], mixer.Mics);
        Assert.Throws<ObjectDisposedException>(() => mic.GainDb);
        Assert.Null(mixer.Latency.MicInput[0]);
        using var again = mixer.AddMic();
        Assert.Equal(0, again.Index);
    }

    [Fact]
    public void Mics_ConfigErrors()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        var ex = Assert.Throws<AudioException>(() => mixer.AddMic(new MicOptions { Channel = 31 }));
        Assert.Equal(ErrorCode.NotEnoughChannels, ex.ErrorCode);
        Assert.Throws<ArgumentOutOfRangeException>(() => mixer.AddMic(new MicOptions { Channel = -1 }));
        var output = new AudioDeviceInfo("x", "x", DeviceKind.Playback, false, 48000, 2);
        Assert.Throws<ArgumentException>(() => mixer.AddMic(new MicOptions { Device = output }));
        Assert.Empty(mixer.Mics);
    }

    [Fact]
    public void LatencyMode_SwitchesAndKeepsTheMics()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var mic = mixer.AddMic();
        Assert.Equal(LatencyMode.Normal, mixer.LatencyMode);
        mixer.LatencyMode = LatencyMode.Low;
        Assert.Equal(LatencyMode.Low, mixer.LatencyMode);
        Assert.True(mixer.Output.IsStarted);
        Assert.Equal([mic], mixer.Mics);
        var ex = Assert.Throws<AudioException>(() => mixer.LatencyMode = LatencyMode.Exclusive);
        Assert.Equal(ErrorCode.NotImplemented, ex.ErrorCode);   // the null output isn't WASAPI
        Assert.Equal(LatencyMode.Low, mixer.LatencyMode);
    }

    [Fact]
    public async Task MeasureLatency_SilentMicIsNotHeard()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var other = engine.CreateDjMixer();
        using var mic = mixer.AddMic();
        using var stranger = other.AddMic();
        await Assert.ThrowsAsync<ArgumentNullException>(() => mixer.MeasureLatencyAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => mixer.MeasureLatencyAsync(stranger));

        var check = await mixer.MeasureLatencyAsync(mic, new LatencyCheckOptions { MaxLevelDb = -30f });
        Assert.Equal(CheckAdvice.NotHeard, check.Advice);
        var mode = Assert.Single(check.Modes);
        Assert.Equal(LatencyMode.Normal, mode.Mode);
        Assert.Equal(ErrorCode.NotFound, mode.Error);
        Assert.True(mode.Reported > TimeSpan.Zero);
    }

    [Fact]
    public void Mics_GoWithTheMixer()
    {
        using var engine = CreateHeadless();
        var mixer = engine.CreateDjMixer();
        var mic = mixer.AddMic();
        mixer.InputLost += (_, e) => e.Mic.Dispose();
        mixer.Dispose();
        Assert.True(mixer.Output.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => mic.GainDb);
        mic.Dispose();                   // twice is fine
    }

    [Fact]
    public void MicEffectsAndDucking_RoundTripAndClamp()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer();
        using var mic = mixer.AddMic();
        Assert.Equal(0.2f, mic.ReverbSend);
        Assert.Equal(0f, mic.EchoSend);
        mic.ReverbSend = 2f;
        mic.EchoSend = 0.5f;
        Assert.Equal(1f, mic.ReverbSend);
        Assert.Equal(0.5f, mic.EchoSend);
        Assert.Equal(new MicEffects(), mixer.MicEffects);
        mixer.MicEffects = new MicEffects { ReverbSize = 0.8f, EchoTime = TimeSpan.FromSeconds(5), EchoFeedback = 0.5f };
        var fx = mixer.MicEffects;
        Assert.Equal(0.8f, fx.ReverbSize);
        Assert.Equal(TimeSpan.FromSeconds(1), fx.EchoTime);
        Assert.Equal(0.5f, fx.EchoFeedback);
        Assert.Equal(new Ducking(), mixer.Ducking);
        mixer.Ducking = new Ducking { DepthDb = -6f, Release = TimeSpan.FromSeconds(1) };
        Assert.Equal(-6f, mixer.Ducking!.DepthDb);
        Assert.Equal(TimeSpan.FromSeconds(1), mixer.Ducking.Release);
        mixer.Ducking = null;
        Assert.Null(mixer.Ducking);
    }

    [Fact]
    public void Recording_MasterAndVocalsStartTogether()
    {
        using var engine = CreateHeadless();
        using var mixer = engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });
        using var mic = mixer.AddMic();
        var masterFile = new MemoryStream();
        var vocalsFile = new MemoryStream();
        using var master = AudioEncoder.Create(masterFile, leaveOpen: true);
        using var vocals = AudioEncoder.Create(vocalsFile, leaveOpen: true);
        master.Record(mixer, MixerTap.Master);
        vocals.Record(mixer, MixerTap.Vocals);
        Thread.Sleep(100);
        Assert.Equal(0, master.Status.Frames);   // waits for StartRecording
        mixer.StartRecording([master, vocals]);
        var ex = Assert.Throws<AudioException>(() => mixer.StartRecording([master]));
        Assert.Equal(ErrorCode.Busy, ex.ErrorCode);
        Thread.Sleep(400);
        master.Close();
        vocals.Close();
        Assert.True(masterFile.Length > 44);
        Assert.True(vocalsFile.Length > 44);
        using var other = AudioEncoder.Create(new MemoryStream());
        ex = Assert.Throws<AudioException>(() => mixer.StartRecording([other]));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }
}
