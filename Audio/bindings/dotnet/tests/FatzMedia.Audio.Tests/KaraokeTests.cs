using Xunit;

namespace FatzMedia.Audio.Tests;

/// <summary>Balance (pan), the MPX channel select and vocal removal. The sound itself is checked by the C test
/// <c>fa_test_karaoke</c>, which reads every output sample; these check the binding.</summary>
public class KaraokeTests
{
    static AudioEngine CreateHeadless() => AudioEngine.Create(new AudioEngineOptions { NullOutput = true, NoCache = true });

    [Fact]
    public void MpxMode_MatchesTheHeader()
    {
        var m = System.Text.RegularExpressions.Regex.Match(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fatzaudio.h")), @"typedef enum fa_mpx_mode \{(.*?)\}", System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(m.Success);
        var body = m.Groups[1].Value;
        Assert.Contains("FA_MPX_OFF = 0", body);
        Assert.Matches(@"FA_MPX_LEFT_TO_BOTH,", body);
        Assert.Matches(@"FA_MPX_RIGHT_TO_BOTH ", body);
        Assert.Equal(0, (int)MpxMode.Off);
        Assert.Equal(1, (int)MpxMode.LeftToBoth);
        Assert.Equal(2, (int)MpxMode.RightToBoth);
    }

    [Fact]
    public void Mpx_RoundTripsAndRefusesUnknownModes()
    {
        using var engine = CreateHeadless();
        using var output = engine.OpenOutput();
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 1));
        Assert.Equal(MpxMode.Off, s.Mpx);
        s.Mpx = MpxMode.LeftToBoth;
        Assert.Equal(MpxMode.LeftToBoth, s.Mpx);
        s.Mpx = MpxMode.RightToBoth;
        Assert.Equal(MpxMode.RightToBoth, s.Mpx);
        Assert.Throws<ArgumentException>(() => s.Mpx = (MpxMode)7);
        Assert.Equal(MpxMode.RightToBoth, s.Mpx);
        s.Mpx = MpxMode.Off;
        Assert.Equal(MpxMode.Off, s.Mpx);
    }

    [Fact]
    public void VocalRemoval_DefaultsClampsAndKeepsTheBassCutoff()
    {
        using var engine = CreateHeadless();
        using var output = engine.OpenOutput();
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 1));
        s.PlayOn(output);
        Assert.Equal(0f, s.VocalRemoval);
        Assert.Equal(150f, s.VocalRemovalBassHz);
        s.VocalRemoval = 0.75f;
        Assert.Equal(0.75f, s.VocalRemoval);
        Assert.Equal(150f, s.VocalRemovalBassHz);
        s.VocalRemovalBassHz = 90f;
        Assert.Equal(90f, s.VocalRemovalBassHz);
        Assert.Equal(0.75f, s.VocalRemoval);
        s.SetVocalRemoval(3f, 99999f);
        Assert.Equal(1f, s.VocalRemoval);
        Assert.Equal(2000f, s.VocalRemovalBassHz);
        s.SetVocalRemoval(-1f, -5f);
        Assert.Equal(0f, s.VocalRemoval);
        Assert.Equal(0f, s.VocalRemovalBassHz);
        Assert.Throws<ArgumentException>(() => s.VocalRemoval = float.NaN);
        Assert.Throws<ArgumentException>(() => s.VocalRemovalBassHz = float.NaN);
    }

    [Fact]
    public void VocalRemoval_CanBeSetBeforeTheStreamIsAttached()
    {
        using var engine = CreateHeadless();
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 1));
        s.VocalRemoval = 1f;
        Assert.Equal(1f, s.VocalRemoval);
        using var output = engine.OpenOutput();
        s.PlayOn(output);
        Assert.Equal(1f, s.VocalRemoval);
    }

    [Fact]
    public void Pan_IsABalanceOnStreamsAndBuses()
    {
        using var engine = CreateHeadless();
        using var output = engine.OpenOutput();
        using var s = engine.OpenMemory(TestAudio.SineWav(seconds: 1));
        s.Pan = -1f;
        Assert.Equal(-1f, s.Pan, 3);
        s.Pan = 7f;                       // clamped, like the rest of the range
        Assert.Equal(1f, s.Pan, 3);
        s.Pan = 0f;
        Assert.Equal(0f, s.Pan, 3);
        using var bus = output.CreateBus();
        bus.Pan = 0.5f;
        Assert.Equal(0.5f, bus.Pan, 3);
    }
}
