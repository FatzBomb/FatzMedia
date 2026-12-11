namespace FatzMedia.Backdrops.Avalonia;

/// <summary>Why a <see cref="BackdropView"/> could not load its backdrop file.</summary>
/// <param name="source">The file that was being loaded.</param>
/// <param name="error">What went wrong.</param>
public sealed class BackdropFailedEventArgs(string source, Exception error) : EventArgs
{
    /// <summary>Gets the file that was being loaded.</summary>
    public string Source { get; } = source;

    /// <summary>Gets what went wrong (a missing file, or a file that is not a backdrop).</summary>
    public Exception Error { get; } = error;
}
