using System.Diagnostics;
using Xunit;

namespace FatzMedia.Audio.Tests;

/// <summary>
/// A CD+G song on a mixer deck, on the null output in real time: its sound goes through the deck, and the graphics show
/// what is heard across pause, seek, tempo, fade-out and song swap. Real time, so the bounds are generous.
/// </summary>
[Collection(RealTimeGroup.Name)]
public sealed class DjDeckKaraokeTests : IDisposable
{
    const int PacksPerStep = 30;   // the picture changes colour every 0.1 s (300 packs a second)

    // The clock runs on between device callbacks; one that comes late (a busy machine) makes it correct itself, back by at
    // most the device latency (32 ms here, a few device periods) times the tempo. More is a fault.
    const double MaxStepBackSeconds = 0.05;

    readonly AudioEngine _engine = AudioEngine.Create(new AudioEngineOptions { NullOutput = true, NoCache = true });
    readonly DjMixer _mixer;

    public DjDeckKaraokeTests() => _mixer = _engine.CreateDjMixer(new DjMixerOptions { Latency = LatencyMode.Normal });

    public void Dispose()
    {
        _mixer.Dispose();
        _engine.Dispose();
    }

    [Fact]
    public async Task Song_IsHeardThroughTheDeck_AndTheGraphicsFollow()
    {
        using var song = OpenSong(firstColor: 0);
        using var graphics = Surface(song);
        _mixer.Decks[0].Load(song);
        song.Play();
        await WaitForSound();
        Follow(song, graphics, firstColor: 0, rate: 1);
        await TestAudio.WaitFor(() => _mixer.Decks[0].GetLevels().Peak[0] > 0.1f);

        _mixer.Decks[0].Gain = 0;      // the deck's fader is what the room hears
        await WaitForSilence();
        Follow(song, graphics, firstColor: 0, rate: 1);
    }

    [Fact]
    public async Task Pause_HoldsClockAndPicture_AndResumeGoesOnFromThere()
    {
        using var song = OpenSong(firstColor: 0);
        using var graphics = Surface(song);
        _mixer.Decks[0].Load(song);
        song.Play();
        await TestAudio.WaitFor(() => song.Clock > TimeSpan.FromSeconds(0.5));
        song.Pause();
        await WaitForSilence();
        var held = await ClockAtRest(song);
        var color = Color(graphics);
        AssertPicture(song, graphics, 0);
        await Task.Delay(300);
        Assert.Equal(held, song.Clock);
        Assert.Equal(color, Color(graphics));

        song.Play();
        await TestAudio.WaitFor(() => song.Clock > held);
        Assert.InRange((song.Clock - held).TotalSeconds, -MaxStepBackSeconds, 2);   // from there, not from elsewhere
        Follow(song, graphics, firstColor: 0, rate: 1);
    }

    [Fact]
    public async Task Seek_PlayingOrPaused_ShowsThePictureOfTheTarget()
    {
        using var song = OpenSong(firstColor: 0);
        using var graphics = Surface(song);
        _mixer.Decks[0].Load(song);
        song.Play();
        await TestAudio.WaitFor(() => song.Clock > TimeSpan.FromSeconds(0.3));
        foreach (var target in new[] { 12.34, 3.21 })
        {
            song.Position = TimeSpan.FromSeconds(target);
            await TestAudio.WaitFor(() => Math.Abs(song.Clock.TotalSeconds - target) < 3 && song.Clock.TotalSeconds > target + 0.05);
            Follow(song, graphics, firstColor: 0, rate: 1);
        }

        song.Pause();
        song.Position = TimeSpan.FromSeconds(8.05);
        await TestAudio.WaitFor(() => Math.Abs(song.Clock.TotalSeconds - 8.05) < 0.02);
        Assert.Equal(80 % 16, Color(graphics));
        song.Play();
        await TestAudio.WaitFor(() => song.Clock.TotalSeconds > 8.1);
        Follow(song, graphics, firstColor: 0, rate: 1);
    }

    [RealTimeFact]
    public async Task Tempo_ChangedWhilePlaying_KeepsThePictureWithTheSound()
    {
        using var song = OpenSong(firstColor: 0);
        using var graphics = Surface(song);
        _mixer.Decks[0].Load(song);
        song.Play();
        await TestAudio.WaitFor(() => song.Clock > TimeSpan.FromSeconds(0.3));
        foreach (var tempo in new[] { 1.25f, 0.8f, 1f })
        {
            var before = song.Clock;
            song.Tempo = tempo;
            Assert.InRange((song.Clock - before).TotalSeconds, -MaxStepBackSeconds, 1);   // no jump
            await Task.Delay(400);                                        // what was already decoded at the old tempo
            Follow(song, graphics, firstColor: 0, rate: tempo);
        }

        // Paused, sought and resumed with the tempo changed.
        song.Tempo = 1.25f;
        song.Pause();
        song.Position = TimeSpan.FromSeconds(15);
        song.Play();
        await TestAudio.WaitFor(() => song.Clock.TotalSeconds is > 15.1 and < 18);
        await Task.Delay(200);
        Follow(song, graphics, firstColor: 0, rate: 1.25);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FadeOut_SilencesTheSong_WhileThePictureGoesOn(bool byDeck)
    {
        using var song = OpenSong(firstColor: 0);
        using var graphics = Surface(song);
        var deck = _mixer.Decks[0];
        deck.Load(song);
        song.Play();
        await WaitForSound();
        if (byDeck) deck.Ramp(DeckParameter.Gain, 0, TimeSpan.FromSeconds(1));
        else song.Ramp(AudioParameter.Volume, 0, TimeSpan.FromSeconds(1));
        Follow(song, graphics, firstColor: 0, rate: 1);   // during the fade
        await WaitForSilence();
        Follow(song, graphics, firstColor: 0, rate: 1);   // and after it
    }

    [RealTimeFact]
    public async Task SongSwap_ShowsTheNewSongFromItsStart_AndLeavesTheOldOneWhereItWas()
    {
        using var first = OpenSong(firstColor: 0);
        using var second = OpenSong(firstColor: 7);
        using var firstGraphics = Surface(first);
        using var secondGraphics = Surface(second);
        var deck = _mixer.Decks[0];
        deck.Load(first);
        first.Tempo = 1.25f;           // the next song has its own tempo
        first.Play();
        await TestAudio.WaitFor(() => first.Clock > TimeSpan.FromSeconds(0.7));
        deck.Load(second, force: true);
        Assert.Same(second, deck.Stream);
        Assert.Equal(TimeSpan.Zero, second.Clock);
        second.Play();
        await WaitForSound();
        Follow(second, secondGraphics, firstColor: 7, rate: 1);
        var left = first.Clock;
        AssertPicture(first, firstGraphics, 0);
        await Task.Delay(200);
        Assert.Equal(left, first.Clock);

        // Back again, crossfaded from deck to deck: each picture follows its own song.
        _mixer.Decks[1].Load(first);
        first.Play();
        _mixer.Crossfader.Position = 0;
        _mixer.Crossfader.Ramp(1, TimeSpan.FromSeconds(0.5));
        await TestAudio.WaitFor(() => first.Clock > left + TimeSpan.FromSeconds(0.6));   // past what 1.25 left decoded
        Follow(first, firstGraphics, firstColor: 0, rate: 1.25);
        Follow(second, secondGraphics, firstColor: 7, rate: 1);
    }

    /// <summary>A fed soundtrack (a video's) with its tempo changed on a deck runs dry for a moment: the clock goes on with the new audio.</summary>
    [Theory]
    [InlineData(1.25f)]
    [InlineData(0.8f)]
    public async Task FedSoundtrack_WithTempo_GoesOnAfterAStall(float tempo)
    {
        using var sound = _engine.CreatePushStream(new AudioFormat(SampleFormat.Float32, 48000, 2));
        _mixer.Decks[0].Load(sound);
        sound.Tempo = tempo;
        sound.Push(Tone(0.5));
        sound.Play();
        await TestAudio.WaitFor(() => sound.State == StreamState.Buffering && sound.Clock > TimeSpan.FromSeconds(0.1));
        var dry = sound.Clock;
        sound.Push(Tone(3));
        await TestAudio.WaitFor(() => sound.Clock > dry + TimeSpan.FromSeconds(0.6) && sound.State == StreamState.Playing);
    }

    AudioStream OpenSong(int firstColor)
    {
        var song = _engine.OpenMemory(TestAudio.SineWav(seconds: 60));
        song.LoadCdg(Steps(60, firstColor));
        Assert.True(song.HasCdg);
        return song;
    }

    static CdgSurface Surface(AudioStream song) => song.CreateCdgSurface(new CdgSurfaceOptions { PixelFormat = CdgPixelFormat.Indexed8 });

    /// <summary>Graphics whose whole screen takes the next of the 16 colours every 0.1 s.</summary>
    static byte[] Steps(int seconds, int firstColor)
    {
        var cdg = new byte[seconds * 300 * 24];
        for (var step = 0; step * PacksPerStep < seconds * 300; step++)
        {
            var pack = cdg.AsSpan(step * PacksPerStep * 24, 24);
            pack[0] = 9;                                  // CD+G
            pack[1] = 1;                                  // memory preset
            pack[4] = (byte)((firstColor + step) % 16);   // the colour
        }

        return cdg;
    }

    static float[] Tone(double seconds)
    {
        var samples = new float[(int)(seconds * 48000) * 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = 0.3f * MathF.Sin(2 * MathF.PI * 440 * (i / 2) / 48000f);
        return samples;
    }

    static int Color(CdgSurface graphics) => graphics.Update().BackgroundIndex;

    /// <summary>
    /// The picture is exactly that of the time the frame says it shows, and that time is the clock's: between a read before
    /// it and one after it. While the song plays, the clock can step back and return within 2 ms (two device callbacks in a
    /// row after a late one), so the update may read it up to one such step away from both.
    /// </summary>
    static void AssertPicture(AudioStream song, CdgSurface graphics, int firstColor)
    {
        var watch = Stopwatch.StartNew();
        var before = song.Clock.TotalSeconds;
        var frame = graphics.Update();
        var after = song.Clock.TotalSeconds;
        var ran = watch.Elapsed.TotalSeconds * 1.25;   // the fastest here
        var shown = frame.Time.TotalSeconds;
        var step = song.State == StreamState.Paused ? 0 : MaxStepBackSeconds;
        Assert.True(shown >= Math.Min(before, after) - step - 1e-6 && shown <= Math.Max(before, after) + ran + step + 1e-6,
            $"The picture is of {shown:F4} s, the clock was at {before:F4} s before it and {after:F4} s after it.");
        Assert.True(frame.BackgroundIndex == ColorAt(shown - 1e-6, firstColor) || frame.BackgroundIndex == ColorAt(shown + 1e-6, firstColor),
            $"Colour {frame.BackgroundIndex} shown for {shown:F4} s (first colour {firstColor}).");
    }

    /// <summary>The colour after the packs [0, ceil(time * 300)), as <see cref="CdgSurface.UpdateAt"/> documents; -1 before the first.</summary>
    static int ColorAt(double time, int firstColor)
    {
        var packs = (int)Math.Ceiling(time * 300);
        return packs <= 0 ? -1 : (firstColor + ((packs - 1) / PacksPerStep)) % 16;
    }

    /// <summary>The clock once it stands still: the device may still hold a little.</summary>
    static async Task<TimeSpan> ClockAtRest(AudioStream song)
    {
        var last = song.Clock;
        await TestAudio.WaitFor(() =>
        {
            Thread.Sleep(100);
            var before = last;
            return before == (last = song.Clock);
        });
        return last;
    }

    /// <summary>
    /// The clock runs at <paramref name="rate"/> of the mixer's own for 0.8 s, never jumps back, and every picture is that of
    /// the clock. A busy machine that holds the sound up gets more tries at the rate, for up to 10 s; the failure says what
    /// held it up (<see cref="Holdups"/>). Only on macOS and iOS, a failure where a 5 ms sleep took over 40 ms is a skip.
    /// </summary>
    void Follow(AudioStream song, CdgSurface graphics, int firstColor, double rate)
    {
        var total = Stopwatch.StartNew();
        while (true)
        {
            var holdups = new Holdups(_engine, _mixer, song);
            var watch = Stopwatch.StartNew();
            TimeSpan start = song.Clock, previous = start, mixerStart = _mixer.Output.Time;
            while (watch.Elapsed < TimeSpan.FromSeconds(0.8))
            {
                AssertPicture(song, graphics, firstColor);
                var clock = song.Clock;
                Assert.True((previous - clock).TotalSeconds <= MaxStepBackSeconds, $"The clock went back: {previous} -> {clock}");
                previous = clock;
                holdups.Sleep(5);
            }

            var measured = (song.Clock - start) / (_mixer.Output.Time - mixerStart);
            if (measured > rate * 0.85 && measured < rate * 1.15) return;
            if (total.Elapsed < TimeSpan.FromSeconds(10)) continue;
            // Late timers with an idle CPU (macOS CI runners): the workers' timed waits cannot keep a deck's 60 ms filled.
            if ((OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) && holdups.LongestSleep > TimeSpan.FromMilliseconds(40))
                throw new CannotRunHereException($"This machine's timers are too late for real-time audio. The clock ran at {measured:F2} of the mixer's, not at {rate}; {holdups.Describe()}");
            Assert.Fail($"The clock runs at {measured:F2} of the mixer's, not at {rate}. In the last 0.8 s: {holdups.Describe()}");
        }
    }

    /// <summary>
    /// Tells a CPU that is too busy (long pauses of this thread, late workers, a high process load) from a worker that sleeps
    /// while the song runs dry (dropouts with none of these).
    /// </summary>
    sealed class Holdups
    {
        readonly AudioEngine _engine;
        readonly DjMixer _mixer;
        readonly AudioStream _song;
        readonly Stopwatch _watch = Stopwatch.StartNew();
        readonly TimeSpan _cpu = Environment.CpuUsage.TotalTime;
        readonly long _underruns;
        TimeSpan _leastBuffered = TimeSpan.MaxValue, _longestMixerStop, _mixerTime, _mixerMovedAt;

        public Holdups(AudioEngine engine, DjMixer mixer, AudioStream song)
        {
            (_engine, _mixer, _song) = (engine, mixer, song);
            _underruns = song.GetStats().Underruns;
            _ = engine.GetStats();   // the workers' figures count from here
            _mixerTime = mixer.Output.Time;
        }

        /// <summary>The longest that a 5 ms sleep took.</summary>
        public TimeSpan LongestSleep { get; private set; }

        public void Sleep(int milliseconds)
        {
            var from = _watch.Elapsed;
            Thread.Sleep(milliseconds);
            var now = _watch.Elapsed;
            LongestSleep = Max(LongestSleep, now - from);
            _leastBuffered = Min(_leastBuffered, _song.GetStats().Buffered);
            var mixerTime = _mixer.Output.Time;
            if (mixerTime != _mixerTime) (_mixerTime, _mixerMovedAt) = (mixerTime, now);
            _longestMixerStop = Max(_longestMixerStop, now - _mixerMovedAt);
        }

        public string Describe()
        {
            var stream = _song.GetStats();
            var engine = _engine.GetStats();
            var cpu = (Environment.CpuUsage.TotalTime - _cpu) / _watch.Elapsed;
            return $"{_song.State}, {stream.Underruns - _underruns} dropouts, {stream.Buffered.TotalMilliseconds:F0} ms buffered (least " +
                $"{_leastBuffered.TotalMilliseconds:F0}); {engine.Workers} workers, at most {engine.WorkerLatePeak.TotalMilliseconds:F0} ms late, " +
                $"busy {engine.WorkerLoad:F0} % of a core; the mixer stood still for at most {_longestMixerStop.TotalMilliseconds:F0} ms; " +
                $"a 5 ms sleep took at most {LongestSleep.TotalMilliseconds:F0} ms; the process used {cpu:F1} of {Environment.ProcessorCount} cores.";
        }

        static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

        static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    }

    Task WaitForSound() => TestAudio.WaitFor(() => _mixer.Output.GetLevels().Peak[0] > 0.1f);

    Task WaitForSilence() => TestAudio.WaitFor(() => _mixer.Output.GetLevels().Peak[0] < 0.001f);
}

/// <summary>Tests that compare clocks in real time: nothing else of this assembly runs beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealTimeGroup
{
    public const string Name = "Real time";
}
