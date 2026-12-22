using System.Collections.Concurrent;
using FatzMedia.Video.Audio;

namespace FatzMedia.Video.Linux.Tests;

/// <summary>The public stand-in for output devices (<see cref="SimulatedAudioDevices"/>), alone and behind a mixer.</summary>
[Collection(FatzAudioNativeGroup.Name)]
public sealed class SimulatedAudioDevicesTests
{
    readonly SimulatedAudioDevices _devices = new("Speakers", "Headphones", "TV");

    [Fact]
    public void Devices_KeepTheirIds_AndTheFirstOneThereIsTheDefault()
    {
        Assert.Equal(["01", "02", "03"], _devices.Devices.Select(static device => device.Id));
        _devices.Disconnect("speakers");
        _devices.Disconnect("01");
        Assert.Equal([("02", true), ("03", false)], _devices.Devices.Select(static device => (device.Id!, device.IsPrimary)));
        _devices.Connect("01");
        Assert.Equal([("01", true), ("02", false), ("03", false)], _devices.Devices.Select(static device => (device.Id!, device.IsPrimary)));
        _ = Assert.Throws<ArgumentException>(() => _devices.Disconnect("Radio"));
        _ = Assert.Throws<ArgumentException>(() => new SimulatedAudioDevices());
        _ = Assert.Throws<ArgumentException>(() => new SimulatedAudioDevices("TV", "tv"));
    }

    [NativeAudioTheory]
    [InlineData("Speakers", AudioMixerOutput.Master)]
    [InlineData("Headphones", AudioMixerOutput.Cue)]
    public void Disconnect_LosesTheOutputOnTheDevice_AndConnectOffersItAgain(string device, AudioMixerOutput output)
    {
        using var host = new FatzAudioMixerHost(new FatzAudioMixerOptions
        {
            SimulatedDevices = _devices,
            CueMode = AudioMixerCueMode.SecondDevice,
            CueDeviceId = "Headphones",
            Normalization = new NormalizationOptions { CacheDirectory = string.Empty },
        });
        Assert.Equal(("01", "02"), (host.OutputDeviceId, host.CueDeviceId));
        var events = new ConcurrentQueue<AudioMixerDeviceEventArgs>();
        host.DeviceChanged += (_, e) => events.Enqueue(e);
        _devices.Disconnect("TV");                        // nobody plays there
        _devices.Disconnect(device);
        Assert.Equal(output != AudioMixerOutput.Master, host.IsOutputAvailable);
        Assert.Equal(output != AudioMixerOutput.Cue, host.IsCueAvailable);
        _devices.Connect(device);
        Assert.True(SpinWait.SpinUntil(() => events.Any(static e => e.Change == AudioMixerDeviceChange.Returned), TimeSpan.FromSeconds(30)));
        Assert.True(output == AudioMixerOutput.Master ? host.TryReopenOutput(out var problem) : host.TryReopenCue(out problem), problem);
        Assert.True(SpinWait.SpinUntil(() => events.Count >= 3, TimeSpan.FromSeconds(30)));   // told on a background thread
        Assert.All(events, e => Assert.Equal(output, e.Output));
        Assert.Equal([AudioMixerDeviceChange.Lost, AudioMixerDeviceChange.Returned, AudioMixerDeviceChange.Opened], events.Select(static e => e.Change));
    }
}
