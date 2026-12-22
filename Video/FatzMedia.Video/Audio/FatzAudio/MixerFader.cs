using Fa = global::FatzMedia.Audio;

namespace FatzMedia.Video.Audio;

/// <summary>
/// One volume of a mixer (a deck's fader, the master) and the timed move on it. FatzAudio runs the move in its mixer; this
/// knows whose move it is, so each one ends exactly once: at its target, or because something else took the volume over.
/// </summary>
/// <param name="read">The volume being applied now, also in the middle of a move.</param>
/// <param name="set">Sets it (FatzAudio glides there in 5 ms).</param>
/// <param name="ramp">Starts a move; true when it got to its target.</param>
sealed class MixerFader(Func<float> read, Action<float> set, Func<float, TimeSpan, Fa.Curve, Task<bool>> ramp)
{
    // Held during the short native calls that change this volume, so a move's end can't hit the one that followed it.
    readonly Lock _gate = new();
    double _volume = 1;
    TaskCompletionSource<bool>? _move;

    /// <summary>The volume as it was set or moved to; while a move runs, where it is.</summary>
    public double Volume
    {
        get
        {
            lock (_gate)
                return _move is null ? _volume : ReadLocked();
        }
    }

    /// <summary>Sets the volume, or moves it there with nobody waiting. Ends a running move.</summary>
    public void Set(double volume, TimeSpan duration = default)
    {
        volume = Clamp(volume);
        lock (_gate)
        {
            if (duration > TimeSpan.Zero)
                _ = ramp((float)volume, duration, Fa.Curve.Linear);
            else
                set((float)volume);
            _volume = volume;
            EndLocked();
        }
    }

    /// <summary>Moves the volume; false when cancelled (it then stays where it is) or taken over.</summary>
    public Task<bool> MoveAsync(double volume, TimeSpan duration, AudioVolumeCurve curve, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        var shape = curve switch
        {
            AudioVolumeCurve.Linear => Fa.Curve.Linear,
            AudioVolumeCurve.EqualPower => Fa.Curve.EqualPower,
            AudioVolumeCurve.Logarithmic => Fa.Curve.Logarithmic,
            AudioVolumeCurve.SCurve => Fa.Curve.SCurve,
            _ => throw new ArgumentOutOfRangeException(nameof(curve), curve, "Unknown curve."),
        };
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(false);

        if (duration == TimeSpan.Zero)
        {
            Set(volume);
            return Task.FromResult(true);
        }

        volume = Clamp(volume);
        var move = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> native;
        lock (_gate)
        {
            native = ramp((float)volume, duration, shape);
            EndLocked();
            _move = move;
            _volume = volume;
        }

        return WaitAsync(move, native, cancellationToken);
    }

    /// <summary>The mixer is going: a move that runs ends (false).</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_move is not null)
                _volume = ReadLocked();
            EndLocked();
        }
    }

    async Task<bool> WaitAsync(TaskCompletionSource<bool> move, Task<bool> native, CancellationToken cancellationToken)
    {
        _ = native.ContinueWith(
            done => Finish(move, done.IsCompletedSuccessfully && done.Result),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        using (cancellationToken.Register(() => Hold(move)))
            return await move.Task.ConfigureAwait(false);
    }

    void Finish(TaskCompletionSource<bool> move, bool reached)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_move, move))
                return;

            if (!reached)
                _volume = ReadLocked();
            _move = null;
        }

        _ = move.TrySetResult(reached);
    }

    void Hold(TaskCompletionSource<bool> move)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_move, move))
                return;

            _volume = ReadLocked();
            try
            {
                set((float)_volume);
            }
            catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
            {
                // The mixer went first.
            }

            EndLocked();
        }
    }

    void EndLocked()
    {
        _ = _move?.TrySetResult(false);
        _move = null;
    }

    double ReadLocked()
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is Fa.AudioException or ObjectDisposedException)
        {
            return _volume;
        }
    }

    static double Clamp(double volume) => Math.Clamp(double.IsFinite(volume) ? volume : 0, 0, 1);
}
