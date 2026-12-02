using FatzMedia.Audio.Native;

namespace FatzMedia.Audio;

/// <summary>
/// A group of streams on one <see cref="OutputDevice"/> with its own volume and pan: a DJ deck, a group of
/// jingles, a preview channel. Create one with <see cref="OutputDevice.CreateBus"/> and route streams to it
/// with <see cref="AudioStream.PlayOn(MixBus)"/>.
/// </summary>
/// <remarks>
/// Gains apply in order: stream (volume, pan, fades, normalization), then bus, then the device limiter. Bus
/// changes are smoothed over 5 ms and exact to the frame. Bus ramps run whenever the device runs. Disposing a
/// bus moves its streams to the device's master mix; they keep playing.
/// </remarks>
/// <example>
/// <code>
/// // A DJ crossfader: two decks, faded in opposite directions.
/// using var deckA = output.CreateBus();
/// using var deckB = output.CreateBus();
/// trackA.PlayOn(deckA);
/// trackB.PlayOn(deckB);
/// deckA.Ramp(AudioParameter.Volume, 0f, TimeSpan.FromSeconds(8), Curve.EqualPower);
/// deckB.Volume = 0f;
/// deckB.Ramp(AudioParameter.Volume, 1f, TimeSpan.FromSeconds(8), Curve.EqualPower);
/// </code>
/// </example>
public sealed class MixBus : IDisposable
{
    readonly BusHandle _handle;

    internal MixBus(OutputDevice device, BusHandle handle)
    {
        Device = device;
        _handle = handle;
    }

    /// <summary>The device this bus mixes into.</summary>
    public OutputDevice Device { get; }

    // A disposed bus has moved its streams to the master mix.
    internal bool IsDisposed => _handle.IsClosed;

    internal BusHandle Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            return _handle;
        }
    }

    /// <summary>Linear gain of the bus (1 = unity).</summary>
    /// <exception cref="AudioException">The value is negative (<see cref="ErrorCode.InvalidArgument"/>).</exception>
    public float Volume { get => Get(AudioParameter.Volume); set => Set(AudioParameter.Volume, value); }

    /// <summary>Stereo balance of the bus from -1 (left side only) to 1 (right side only); 0 leaves both sides as they are. Only the opposite side is turned down.</summary>
    public float Pan { get => Get(AudioParameter.Pan); set => Set(AudioParameter.Pan, value); }

    float Get(AudioParameter p)
    {
        AudioException.ThrowIfFailed(NativeMethods.fa_bus_get_param(Handle, (int)p, out var v));
        return v;
    }

    void Set(AudioParameter p, float v) =>
        AudioException.ThrowIfFailed(NativeMethods.fa_bus_set_param(Handle, (int)p, v));

    /// <summary>Ramps the bus volume or pan to a target over time and returns immediately.</summary>
    /// <param name="parameter"><see cref="AudioParameter.Volume"/> or <see cref="AudioParameter.Pan"/>.</param>
    /// <param name="target">Target value.</param>
    /// <param name="duration">Ramp length.</param>
    /// <param name="curve">Ramp shape; defaults to <see cref="Curve.Linear"/>.</param>
    /// <param name="startAt">
    /// When to start, on the <see cref="OutputDevice.Time"/> clock; null starts now. The value holds until then.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> or <paramref name="startAt"/> is negative.</exception>
    /// <exception cref="AudioException">The parameter cannot be ramped on a bus (<see cref="ErrorCode.NotImplemented"/> for rate, tempo and pitch).</exception>
    public unsafe void Ramp(AudioParameter parameter, float target, TimeSpan duration, Curve? curve = null, TimeSpan? startAt = null)
    {
        var (durationNs, startNs, c) = TimeConvert.RampArgs(duration, startAt, curve);
        var ramp = c.ToNative();
        AudioException.ThrowIfFailed(NativeMethods.fa_bus_ramp_param(Handle, (int)parameter, target,
            durationNs, startNs, &ramp));
        GC.KeepAlive(c);
    }

    /// <summary>Releases the bus. Its streams continue on the device's master mix.</summary>
    public void Dispose() => _handle.Dispose();
}
