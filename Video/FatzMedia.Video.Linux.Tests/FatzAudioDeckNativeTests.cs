using System.Collections.Concurrent;
using System.Diagnostics;
using FatzMedia.Video.Audio;
using FatzMedia.Video.Core.Abstractions;
using FatzMedia.Video.Core.Audio;
using FatzMedia.Video.Core.Audio.Fade;
using FatzMedia.Video.Core.Cdg;
using FatzMedia.Video.Core.Configuration;
using FatzMedia.Video.Core.Threading;
using FatzMedia.Video.Core.Video;
using FatzMedia.Video.Pipeline;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>
/// A player's sound on a FatzAudio mixer deck, on the null output: a real video file through the whole
/// <see cref="VideoPipeline"/> (FFmpeg decoding, the picture following the sound's clock), and a CD+G song through the
/// file engine and <see cref="FatzAudioCdgEngine"/>. The stream the player made is put on the deck; everything else is
/// the player's own code. The tests need FFmpeg as <see cref="FatzAudioVideoAudioNativeTests"/> does: without the libraries they are
/// reported as skipped (<see cref="NativeDeckFactAttribute"/>). Real time, so the bounds are generous.
/// </summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class FatzAudioDeckNativeTests : IDisposable
{
    // A frame is shown up to its own length (40 ms) after its time; the rest is a loaded machine.
    const double PictureTolerance = 0.12;

    readonly string _root = Directory.CreateTempSubdirectory("fbm-fatzaudio-deck-").FullName;
    readonly ConcurrentQueue<(double Pts, double Clock, int Grey)> _shown = [];
    int _stalls;
    FatzAudioEngine? _player;
    Fa.DjMixer? _mixer;
    FatzAudioPushAudioOutput? _output;
    VideoPipeline? _video;

    public void Dispose()
    {
        _video?.Dispose();
        _mixer?.Dispose();
        _player?.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [NativeDeckFact]
    public void Video_IsHeardThroughTheDeck_AndThePictureFollowsTheDecksClock()
    {
        if (OpenVideo() is not { } video)
            return;

        Assert.True(video.Play());
        WaitForSound();
        FollowOnceRunning(rate: 1);
        _mixer!.Decks[0].Gain = 0; // the deck's fader is what the room hears
        WaitForSilence();
        Follow(rate: 1);
    }

    [NativeDeckFact]
    public void Video_PauseHoldsThePicture_AndResumeGoesOnFromThere()
    {
        if (OpenVideo() is not { } video)
            return;

        Assert.True(video.Play());
        FollowOnceRunning(rate: 1);
        Assert.True(video.Pause());
        WaitForSilence();
        Thread.Sleep(100); // what the device still held
        var held = video.Position;
        _shown.Clear();
        Thread.Sleep(400);
        Assert.Equal(held, video.Position, 3);
        Assert.All(_shown, frame => Assert.InRange(frame.Pts, held - PictureTolerance, held + PictureTolerance)); // the paused picture, if shown again

        Assert.True(video.Play());
        WaitFor(() => video.Position > held, "The video did not resume.");
        Assert.InRange(video.Position - held, 0, 0.5);
        FollowOnceRunning(rate: 1);
    }

    [NativeDeckFact]
    public void Video_SeekPlayingAndPaused_TakesSoundAndPictureToTheTarget()
    {
        if (OpenVideo() is not { } video)
            return;

        Assert.True(video.Play());
        FollowOnceRunning(rate: 1);
        foreach (var target in new[] { 8.0, 2.0 })
        {
            Assert.True(video.Seek(target));
            WaitFor(() => video.Position > target + 0.05 && video.Position < target + 1, $"The video did not go on from {target} s."); // a playing seek runs on its own thread
            FollowOnceRunning(rate: 1);
        }

        Assert.True(video.Pause());
        Assert.True(video.Seek(6));
        WaitFor(() => Math.Abs(video.Position - 6) < 0.05, "A seek while paused did not show its target."); // on its own thread too
        Thread.Sleep(200);
        Assert.Equal(6, video.Position, 1);
        WaitFor(() => !_shown.IsEmpty && Math.Abs(_shown.Last().Pts - 6) < PictureTolerance, "The picture of the target was not shown.");
        Assert.True(video.Play());
        WaitFor(() => video.Position > 6.05, "The video did not go on after a seek while paused.");
        Assert.InRange(video.Position, 6, 7);
        FollowOnceRunning(rate: 1);
    }

    [NativeDeckFact]
    public void Video_TempoChangedWhilePlaying_KeepsThePictureWithTheSound()
    {
        if (OpenVideo() is not { } video)
            return;

        Assert.True(video.Play());
        FollowOnceRunning(rate: 1);
        foreach (var percent in new[] { 25, -20, 0 })
        {
            video.Audio!.SetTempo(percent);
            Thread.Sleep(500); // what was already decoded at the old tempo, and the picture's own smoothing
            Follow(rate: 1 + (percent / 100.0));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Video_FadeOut_SilencesTheSound_WhileThePictureGoesOn(bool byDeck)
    {
        if (OpenVideo() is not { } video)
            return;

        Assert.True(video.Play());
        WaitForSound();
        FollowOnceRunning(rate: 1);
        if (byDeck)
        {
            _mixer!.Decks[0].Ramp(Fa.DeckParameter.Gain, 0, TimeSpan.FromSeconds(1));
        }
        else
        {
            var fade = (IAudioFadeGainTarget)video.Audio!;
            Assert.True(fade.SetFadeGain(fade.BeginFadeSession(), 0, TimeSpan.FromSeconds(1)));
        }

        Follow(rate: 1); // during the fade
        WaitForSilence();
        Follow(rate: 1); // and after it
    }

    [NativeDeckFact]
    public void Video_SwappedForAnother_PlaysTheNextOneFromItsStart()
    {
        if (OpenVideo() is not { } video)
            return;

        video.Audio!.SetTempo(25);
        Assert.True(video.Play());
        Thread.Sleep(1000);
        Assert.True(video.Position > 0.5);
        var first = _output!.CurrentStream;
        Assert.True(video.Stop());
        Assert.True(video.Open(FatzAudioTestMedia.WriteAvi(_root, "second.avi", 12)));
        Assert.Null(_mixer!.Decks[0].Stream); // the first video's stream left the deck by itself
        LoadDeck();
        Assert.NotSame(first, _output.CurrentStream);
        Assert.Equal(0, video.Position, 2);
        video.Audio!.SetTempo(0);
        _shown.Clear();
        Assert.True(video.Play());
        WaitForSound();
        Assert.InRange(video.Position, 0, 1);
        FollowOnceRunning(rate: 1);
    }

    /// <summary>
    /// The frozen picture: with the tempo changed, a soundtrack that ran dry on a deck never played on, and the picture,
    /// which follows its clock, stood still. Fed by hand here, so it runs dry when we say so.
    /// </summary>
    [Theory]
    [InlineData(25)]
    [InlineData(-20)]
    public void VideoSound_WithTempo_GoesOnAfterAStall(int percent)
    {
        if (!Start())
            return;

        _output = CreateOutput();
        using var audio = new VideoAudioEngine(_output, null);
        Assert.True(audio.Open(FatzAudioTestMedia.WriteAvi(_root, "stall.avi", 12)));
        LoadDeck();
        audio.SetTempo(percent);
        for (var i = 0; i < 20; i++) // about half a second: FFmpeg gives PCM in packets of 1024 samples
            _ = audio.DecodeAndPushAudio();
        Assert.True(audio.Play());
        WaitFor(() => _output!.CurrentStream!.State == Fa.StreamState.Buffering && audio.Position > 0.1, "The sound did not run dry.");
        var dry = audio.Position;
        for (var i = 0; i < 50; i++)
            _ = audio.DecodeAndPushAudio();
        WaitFor(() => audio.Position > dry + 0.5, $"The clock stands still at {dry:F2} s after the stall.");
    }

    [NativeDeckFact]
    public void CdgSong_OnADeck_ThePictureFollowsThePlayersPosition()
    {
        if (!Start())
            return;

        var player = _player!;
        using var graphics = new FatzAudioCdgEngine(player.OutputDevice.Engine);
        OpenSong(firstColor: 0);
        Assert.True(player.Play());
        WaitForSound();
        FollowSong(0, 1);

        Assert.True(player.Pause());
        WaitForSilence();
        Thread.Sleep(100); // what the device still held
        var held = player.Position;
        AssertSongPicture(0);
        Thread.Sleep(300);
        Assert.Equal(held, player.Position, 3);
        player.Position = 8.05;
        WaitFor(() => Math.Abs(player.Position - 8.05) < 0.02, "The paused seek did not show its target.");
        AssertSongPicture(0);
        Assert.True(player.Play());
        WaitFor(() => player.Position > 8.1, "The song did not resume.");
        FollowSong(0, 1);

        player.Position = 3;
        WaitFor(() => player.Position is > 3.05 and < 4, "The seek did not reach its target.");
        FollowSong(0, 1);
        player.SetTempo(25);
        Thread.Sleep(400);
        FollowSong(0, 1.25);

        _mixer!.Decks[0].Ramp(Fa.DeckParameter.Gain, 0, TimeSpan.FromSeconds(0.5));
        FollowSong(0, 1.25);
        WaitForSilence();

        // The next song on the same deck, from its start.
        _mixer.Decks[0].Gain = 1;
        player.SetTempo(0);
        OpenSong(firstColor: 7);
        Assert.Equal(0, player.Position, 2);
        Assert.True(player.Play());
        WaitForSound();
        FollowSong(7, 1);

        void OpenSong(int firstColor)
        {
            var cdg = Path.Combine(_root, $"song{firstColor}.cdg");
            File.WriteAllBytes(cdg, Steps(20, firstColor));
            graphics.Load(cdg);
            Assert.True(player.Open(FatzAudioTestMedia.WriteWav(_root, $"song{firstColor}.wav", new FatzAudioTestMedia.Section(20))));
            _mixer!.Decks[0].Load(player.CurrentStream);
        }

        // The picture of a moment between the position read before it and the one after (a pack either way).
        void AssertSongPicture(int firstColor)
        {
            var from = player.Position;
            graphics.RenderAtSeconds(player.Position);
            Assert.True(graphics.TryCreateCdgSnapshot(consumeDirtyRegions: true, out var picture));
            var to = player.Position;
            if (picture.BackgroundColorIndex < 0 && from < 0.01)
                return; // nothing drawn before the first pack
            for (var step = (int)Math.Floor((from - 0.004) * 10); step <= (int)Math.Floor((to + 0.004) * 10); step++)
                if (picture.BackgroundColorIndex == (firstColor + Math.Max(0, step)) % 16)
                    return;
            Assert.Fail($"Colour {picture.BackgroundColorIndex} at {from:F3}..{to:F3} s (first colour {firstColor}).");
        }

        void FollowSong(int firstColor, double rate)
        {
            var watch = Stopwatch.StartNew();
            var start = player.Position;
            while (watch.Elapsed < TimeSpan.FromSeconds(0.8))
            {
                AssertSongPicture(firstColor);
                Thread.Sleep(5);
            }

            Assert.InRange((player.Position - start) / watch.Elapsed.TotalSeconds, rate * 0.85, rate * 1.15);
        }
    }

    /// <summary>Graphics whose whole screen takes the next of the 16 colours every 0.1 s (30 packs).</summary>
    static byte[] Steps(int seconds, int firstColor)
    {
        var cdg = new byte[seconds * CdgConstants.PacketsPerSecond * 24];
        for (var step = 0; step < seconds * 10; step++)
        {
            var pack = cdg.AsSpan(step * 30 * 24, 24);
            pack[0] = 9; // CD+G
            pack[1] = 1; // memory preset
            pack[4] = (byte)((firstColor + step) % 16);
        }

        return cdg;
    }

    /// <summary>The player's audio engine, a mixer on the same FatzAudio engine, and the output the video plays into.</summary>
    bool Start()
    {
        if (!FatzAudioNativeGroup.CanRun || FatzAudioVideoAudioNativeTests.FfmpegDirectory() is not { } ffmpegDirectory)
        {
            // Skipped, not passed, where the libraries are missing (NativeDeckFact); a job that must have them fails here.
            Assert.False(NativeDeckFactAttribute.Required, "A job that requires the native tests has no FatzAudio native library or no FFmpeg libraries.");
            return false;
        }

        FatzAudioVideoAudioNativeTests.ActivateFfmpeg(ffmpegDirectory);
        _player = (FatzAudioEngine)new FatzAudioEngineFactory(nullOutput: true).Create(new MediaPlayerConfiguration
        {
            Normalization = new NormalizationOptions { CacheDirectory = Path.Combine(_root, "cache") },
        });
        _mixer = _player.OutputDevice.Engine.CreateDjMixer(new Fa.DjMixerOptions { Latency = Fa.LatencyMode.Normal });
        return true;
    }

    // One per opened video, as the player's own: the pipeline disposes it with the video.
    FatzAudioPushAudioOutput CreateOutput() => (FatzAudioPushAudioOutput)((IPushAudioOutputSource)_player!).CreatePushAudioOutput();

    VideoPipeline? OpenVideo()
    {
        if (!Start())
            return null;

        var video = _video = new VideoPipeline(
            new PlaybackClock(),
            new MediaState(),
            new MediaPlayerConfiguration(VideoDecodingMethod.Software),
            new PlaybackSyncState(),
            new WaiterFactory(),
            new FixedRefresh(),
            new RendererVideoDecodeServices(SoftwareOnlyVideoHardwareAccelerationServices.Instance),
            () => _output = CreateOutput());
        video.FrameReady += (_, frame) => _shown.Enqueue((
            frame.PtsSeconds,
            _output!.CurrentStream?.Clock.TotalSeconds ?? double.NaN,
            frame.PixelData.IsEmpty ? -1 : frame.PixelData.Span[(frame.Stride * frame.Height / 2) + (frame.Width / 2 * 4)]));
        Assert.True(video.Open(FatzAudioTestMedia.WriteAvi(_root, "first.avi", 12)));
        Assert.True(video.HasAudio);
        LoadDeck();
        return video;
    }

    void LoadDeck()
    {
        var stream = _output!.CurrentStream;
        Assert.NotNull(stream);
        stream.Stalled += (_, _) => Interlocked.Increment(ref _stalls);
        _mixer!.Decks[0].Load(stream);
        Assert.Same(stream, _mixer.Decks[0].Stream);
    }

    /// <summary>
    /// Follows once it runs with some sound in hand: the decode loop gives one packet per pass, so the buffer starts
    /// near empty and grows slowly, and until then a busy machine runs it dry (on a deck or not).
    /// </summary>
    void FollowOnceRunning(double rate)
    {
        var start = _video!.Position;
        WaitFor(
            () => _video.Position > start + 0.3 && _output!.CurrentStream!.Buffered.TotalSeconds > 0.4,
            $"The video does not go on from {start:F2} s.");
        Follow(rate);
    }

    /// <summary>For 1 s: the clock runs at <paramref name="rate"/> against the mixer's own, and frames keep coming, each the one of the deck's clock.</summary>
    void Follow(double rate)
    {
        var video = _video!;
        _shown.Clear();
        var watch = Stopwatch.StartNew();
        var start = video.Position;
        var deviceStart = _mixer!.Output.Time;
        var previous = start;
        while (watch.Elapsed < TimeSpan.FromSeconds(1))
        {
            var position = video.Position; // the clock may correct itself a little after a late callback on a loaded machine
            Assert.True(position >= previous - 0.03, $"The position went back: {previous:F4} -> {position:F4}");
            previous = position;
            Thread.Sleep(5);
        }

        var advanced = video.Position - start;
        var device = (_mixer.Output.Time - deviceStart).TotalSeconds;
        var shown = _shown.ToArray();
        Assert.True(Math.Abs((advanced / device) - rate) < rate * 0.15,
            $"{advanced:F3} s of video in {device:F3} s of the mixer's clock ({watch.Elapsed.TotalSeconds:F3} s), not at {rate}; {_stalls} stalls.");
        Assert.True(shown.Length >= FatzAudioTestMedia.AviFramesPerSecond * Math.Min(rate, 1) * 0.6, $"Only {shown.Length} frames in a second.");
        Assert.All(shown, frame =>
        {
            Assert.InRange(frame.Pts - frame.Clock, -PictureTolerance, PictureTolerance);
            // The picture itself, not only its time.
            Assert.InRange(frame.Grey, FatzAudioTestMedia.AviGrey((int)Math.Round(frame.Pts * FatzAudioTestMedia.AviFramesPerSecond)) - 2, FatzAudioTestMedia.AviGrey((int)Math.Round(frame.Pts * FatzAudioTestMedia.AviFramesPerSecond)) + 2);
        });
    }

    void WaitForSound() => WaitFor(() => _mixer!.Output.GetLevels().Peak[0] > 0.1f, "The mixer's output has no sound.");

    void WaitForSilence() => WaitFor(() => _mixer!.Output.GetLevels().Peak[0] < 0.001f, "The mixer's output is not silent.");

    static void WaitFor(Func<bool> condition, string message) => Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(10)), message);

    sealed class FixedRefresh : IVideoPipelinePlatformServices
    {
        public double GetPresentationRefreshIntervalSeconds() => 1.0 / 60;
    }

    sealed class WaiterFactory : IPrecisionWaiterFactory
    {
        public IPrecisionWaiter Create() => new Waiter();

        sealed class Waiter : IPrecisionWaiter
        {
            public bool IsHighResolution => false;

            public void Wait(TimeSpan duration, WaitHandle cancellationHandle)
            {
                if (duration > TimeSpan.Zero)
                    _ = cancellationHandle.WaitOne(duration);
            }

            public void Dispose()
            {
            }
        }
    }
}
