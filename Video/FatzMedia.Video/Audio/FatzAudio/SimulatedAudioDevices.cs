using System.Globalization;
using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Audio;

/// <summary>
/// For automated tests: made-up output devices for a <see cref="FatzAudioMixerHost"/>
/// (<see cref="FatzAudioMixerOptions.SimulatedDevices"/>). The mixer plays in real time without a sound and without touching
/// a real device, and its devices can be unplugged and plugged in again.
/// </summary>
/// <remarks>Not for an application's own use: nothing is ever heard. Thread-safe.</remarks>
/// <example>
/// <code>
/// var devices = new SimulatedAudioDevices("Speakers", "Headphones");
/// using var mixer = new FatzAudioMixerHost(new FatzAudioMixerOptions
/// {
///     SimulatedDevices = devices,
///     CueMode = AudioMixerCueMode.SecondDevice,
///     CueDeviceId = "Headphones",
/// });
/// devices.Disconnect("Speakers");   // the mixer raises DeviceChanged: Master, Lost
/// devices.Connect("Speakers");      // Master, Returned
/// </code>
/// </example>
public sealed class SimulatedAudioDevices
{
    readonly Lock _gate = new();
    readonly Fa.AudioDeviceInfo[] _all;
    readonly HashSet<string> _away = [];

    /// <summary>Makes the devices, all connected.</summary>
    /// <param name="names">Their names, different ones. The first is the system default while it is connected, else the next one that is.</param>
    /// <exception cref="ArgumentException">No names, an empty one, or two the same.</exception>
    public SimulatedAudioDevices(params IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0 || names.Any(string.IsNullOrWhiteSpace) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new ArgumentException("One or more different names are needed.", nameof(names));

        // FatzAudio's ids are hexadecimal numbers.
        _all = [.. names.Select(static (name, index) => new Fa.AudioDeviceInfo((index + 1).ToString("x2", CultureInfo.InvariantCulture), name, Fa.DeviceKind.Playback, false, 48000, 2))];
    }

    /// <summary>
    /// Gets the connected devices. Their ids are "01", "02" and so on in the order of the names, and stay the same when a
    /// device comes back.
    /// </summary>
    public IReadOnlyList<AudioOutputDeviceInfo> Devices => [.. List().Select(static device => new AudioOutputDeviceInfo(device.Id, device.Name, device.IsDefault))];

    /// <summary>A device went away; the mixers lose the output they have on it.</summary>
    internal event Action<string>? Disconnected;

    /// <summary>
    /// Unplugs a device. It leaves the list, and an output that a mixer has on it is lost as with a real one. Does nothing
    /// when it is away already.
    /// </summary>
    /// <param name="idOrName">The device's id or name.</param>
    /// <exception cref="ArgumentException">There is no such device.</exception>
    public void Disconnect(string idOrName)
    {
        var id = Find(idOrName);
        lock (_gate)
        {
            if (!_away.Add(id))
                return;
        }

        Disconnected?.Invoke(id);
    }

    /// <summary>Plugs a device in again. A mixer that waits for it says so within moments. Does nothing when it is there.</summary>
    /// <param name="idOrName">The device's id or name.</param>
    /// <exception cref="ArgumentException">There is no such device.</exception>
    public void Connect(string idOrName)
    {
        var id = Find(idOrName);
        lock (_gate)
            _ = _away.Remove(id);
    }

    internal IReadOnlyList<Fa.AudioDeviceInfo> List()
    {
        lock (_gate)
            return [.. _all.Where(device => !_away.Contains(device.Id)).Select(static (device, index) => device with { IsDefault = index == 0 })];
    }

    string Find(string idOrName)
    {
        ArgumentNullException.ThrowIfNull(idOrName);
        return FatzAudioDevices.Find(_all, idOrName)?.Id ?? throw new ArgumentException($"There is no simulated device '{idOrName}'.", nameof(idOrName));
    }
}
