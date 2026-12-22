namespace FatzMedia.Video;

/// <summary>A place in a song where its tempo changes (<see cref="AudioBeatGrid.TempoChanges"/>).</summary>
/// <param name="Start">Where in the file the tempo starts.</param>
/// <param name="Bpm">The tempo from there, in beats per minute.</param>
/// <param name="Beat">The number of the beat at <paramref name="Start"/>, counting the song's first beat as 0.</param>
public readonly record struct AudioTempoChange(TimeSpan Start, double Bpm, double Beat);

/// <summary>
/// Where a song's beats are, as the application's own analysis found them: given to the loaded song with
/// <see cref="PlayerCore.SetBeatGrid"/>. Times are in the file as it is, silence that <c>SilenceTrim</c> skips included.
/// </summary>
public sealed class AudioBeatGrid
{
    /// <summary>Gets the tempo in beats per minute; of a song that changes tempo, the main one.</summary>
    public required double Bpm { get; init; }

    /// <summary>Gets where in the file the first beat is.</summary>
    public TimeSpan FirstBeat { get; init; }

    /// <summary>Gets the beats in a bar; 4 by default.</summary>
    public int BeatsPerBar { get; init; } = 4;

    /// <summary>Gets which beat starts a bar, counting the first beat as 0; 0 by default.</summary>
    public int BarOffset { get; init; }

    /// <summary>Gets how sure the analysis is, 0 to 1; 1 by default.</summary>
    public double Confidence { get; init; } = 1;

    /// <summary>Gets the tempo map, in time order from the first beat; empty (the default) for one tempo throughout.</summary>
    public IReadOnlyList<AudioTempoChange> TempoChanges { get; init; } = [];
}
