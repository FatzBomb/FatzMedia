using FatzMedia.Video.Audio;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>How a fade envelope becomes one FatzAudio ramp (pure; no native calls).</summary>
public sealed class FatzAudioFadeCurveTests
{
    [Fact]
    public void StraightLine_IsTheLinearCurve()
    {
        Assert.Equal((1f, 0f, Fa.Curve.Linear), FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.Outgoing, 0));
        Assert.Equal((0f, 1f, Fa.Curve.Linear), FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.Incoming, 0));
    }

    [Fact]
    public void EvenPoints_AreKeptExactly()
    {
        static double Eased(double t) => 1 - (t * t * (3 - (2 * t)));
        var envelope = AudioFadeEnvelope.CreateOutgoing(Enumerable.Range(0, 21).Select(static i => new AudioFadePoint(i / 20.0, Eased(i / 20.0))));

        var fade = FatzAudioMappings.ToFadeCurve(envelope, 0);

        Assert.NotNull(fade);
        Assert.Equal(21, fade.Value.Curve.PointValues.Count);
        for (var i = 0; i <= 20; i++)
            Assert.Equal(1 - Eased(i / 20.0), fade.Value.Curve.PointValues[i], 5);
    }

    [Fact]
    public void OnlyThePartFromTheStart_IsPlayed_AndUnevenPointsAreSampled()
    {
        var late = AudioFadeEnvelope.CreateIncoming([new(0.5, 0), new(0.75, 0.2)]);
        var fade = FatzAudioMappings.ToFadeCurve(late, late.AudibleStart);
        Assert.Equal([0f, 0.2f, 1f], fade!.Value.Curve.PointValues);

        var uneven = FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.CreateOutgoing([new(0.12345, 0.5)]), 0);
        Assert.Equal(Fa.Curve.MaxPoints, uneven!.Value.Curve.PointValues.Count);
    }

    [Fact]
    public void WhatOneRampCannotPlay_IsNull()
    {
        Assert.Null(FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.CreateOutgoing([new(0.25, 0), new(0.5, 1)]).WithPoint(new(0, 0.5)), 0));
        Assert.Null(FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.CreateOutgoing([new(0.5, 0), new(1, 1)]), 0));
        Assert.Null(FatzAudioMappings.ToFadeCurve(AudioFadeEnvelope.CreateIncoming([new(1, 0)]), 0));
    }
}
