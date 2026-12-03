namespace FatzMedia.Audio;

/// <summary>Data for <see cref="AudioEngine.UnhandledCallbackException"/>.</summary>
public sealed class CallbackExceptionEventArgs : EventArgs
{
    internal CallbackExceptionEventArgs(object? source, Exception exception)
    {
        Source = source;
        Exception = exception;
    }

    /// <summary>The exception the app's callback or event handler threw.</summary>
    public Exception Exception { get; }

    /// <summary>The object that was calling the app (a stream, a mixer, a deck), or <see langword="null"/> when it is not known.</summary>
    public object? Source { get; }
}

public sealed partial class AudioEngine
{
    /// <summary>
    /// Raised when an app's event handler or callback throws. The exception cannot be allowed to reach the native
    /// engine, so it is caught and the engine carries on; this event is the only trace of it. Use it to log it, or to
    /// fail loudly in a debug build. It can be raised on any thread (an engine thread for most handlers), and an
    /// exception thrown by a handler of this event itself is ignored.
    /// </summary>
    /// <example>
    /// <code>
    /// AudioEngine.UnhandledCallbackException += (_, e) => logger.LogError(e.Exception, "FatzMedia.Audio callback failed");
    /// </code>
    /// </example>
    public static event EventHandler<CallbackExceptionEventArgs>? UnhandledCallbackException;

    /// <summary>Reports an exception that an app's callback threw; never throws itself.</summary>
    internal static void ReportCallbackException(object? source, Exception exception)
    {
        try
        {
            UnhandledCallbackException?.Invoke(source, new CallbackExceptionEventArgs(source, exception));
        }
        catch
        {
            // a failing reporter must not reach the native engine either
        }
    }
}
