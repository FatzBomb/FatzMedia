namespace FatzMedia.Motion.Avalonia;

/// <summary>Why a <see cref="MotionView"/> could not load its animation.</summary>
/// <param name="source">The file that was being loaded.</param>
/// <param name="error">What went wrong.</param>
public sealed class MotionFailedEventArgs(string source, Exception error) : EventArgs
{
    /// <summary>Gets the file that was being loaded.</summary>
    public string Source { get; } = source;

    /// <summary>Gets what went wrong (a missing file, or a file the player cannot read).</summary>
    public Exception Error { get; } = error;
}
