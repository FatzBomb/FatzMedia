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
    // Down whatever volume is set (a deck in the headphones only): _volume is where it goes when it opens.
    bool _closed;
    TaskCompletionSource<bool>? _move;

    /// <summary>The volume as it was set or moved to; while a move runs, where it is. 0 while closed.</summary>
    public double Volume
    {
        get
        {
            lock (_gate)
                return _closed ? 0 : _move is null ? _volume : ReadLocked();
        }
    }

    /// <summary>
    /// Whether the fader is held down. Closing ends a running move; from then on <see cref="Set"/> only notes the volume, and
    /// only opening it, or <see cref="MoveAsync"/>, lets sound through.
    /// </summary>
    public bool IsClosed
    {
        get
        {
            lock (_gate)
                return _closed;
        }

        set
        {
            lock (_gate)
            {
                if (_closed == value)
                    return;

                if (value && _move is not null)
                    _volume = ReadLocked();
                set(value ? 0 : (float)_volume);
                _closed = value;
                EndLocked();
            }
        }
    }

    /// <summary>Sets the volume, or moves it there with nobody waiting. Ends a running move.</summary>
    public void Set(double volume, TimeSpan duration = default)
    {
        volume = Clamp(volume);
        lock (_gate)
        {
            if (_closed)
            {
                _volume = volume;
                return;
            }

            if (duration > TimeSpan.Zero)
                _ = ramp((float)volume, duration, Fa.Curve.Linear);
            else
                set((float)volume);
            _volume = volume;
            EndLocked();
        }
    }

    /// <summary>
    /// Moves the volume; false when cancelled (it then stays where it is) or taken over. A closed fader opens with it and moves
    /// up from 0; a move to 0 leaves it closed.
    /// </summary>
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

        volume = Clamp(volume);
        if (duration == TimeSpan.Zero)
        {
            lock (_gate)
            {
                Set(volume);
                if (volume > 0)
                    IsClosed = false;
            }

            return Task.FromResult(true);
        }

        var move = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> native;
        lock (_gate)
        {
            if (_closed && volume == 0)
            {
                _volume = 0;
                return Task.FromResult(true);
            }

            native = ramp((float)volume, duration, shape);
            _closed = false;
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
