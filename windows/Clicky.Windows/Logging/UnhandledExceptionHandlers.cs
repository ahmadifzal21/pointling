namespace Clicky.Windows.Logging;

/// <summary>
/// What Clicky does with an exception nobody caught. On 26 Nov WPF threw <see cref="OutOfMemoryException"/> while closing a
/// window during Quit; nothing marked it handled, so WPF rethrew it through user32 and the process died with no log line.
/// Every uncaught exception is now logged first. One on the UI thread is marked handled when Clicky is already shutting down or
/// out of memory (then it quits cleanly); any other keeps crashing as before, so a real bug is not hidden.
/// </summary>
internal static class UnhandledExceptionHandlers
{
    /// <summary>
    /// For <c>Application.DispatcherUnhandledException</c>: logs the exception and returns the value for <c>Handled</c>.
    /// Out of memory while running asks <paramref name="shutDown"/> to quit, since nothing after it can be trusted.
    /// </summary>
    public static bool HandleDispatcherException(Exception exception, bool hasShutdownStarted, Action shutDown)
    {
        bool isOutOfMemory = exception is OutOfMemoryException;
        Log($"UI thread, shutdown {(hasShutdownStarted ? "started" : "not started")}", exception);
        if (isOutOfMemory && !hasShutdownStarted) shutDown();
        return hasShutdownStarted || isOutOfMemory;
    }

    /// <summary>For <c>AppDomain.UnhandledException</c>: a background thread's exception, which always ends the process.</summary>
    public static void LogDomainException(object? sender, UnhandledExceptionEventArgs eventArgs)
    {
        string source = $"background thread, terminating={eventArgs.IsTerminating}";
        if (eventArgs.ExceptionObject is Exception exception) Log(source, exception);
        else Console.WriteLine($"Unhandled exception ({source}): {eventArgs.ExceptionObject}");
    }

    /// <summary>For <c>TaskScheduler.UnobservedTaskException</c>: a faulted task nobody awaited. Logged, then observed.</summary>
    public static void LogUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs eventArgs)
    {
        Log("unobserved task", eventArgs.Exception);
        eventArgs.SetObserved();
    }

    // One Console line (the log file is flushed at each line end, so it survives the crash); allocation-light because memory may be short.
    private static void Log(string source, Exception exception) =>
        Console.WriteLine($"Unhandled exception ({source}): {exception.GetType().FullName} HResult=0x{exception.HResult:X8} " +
            $"{exception.Message}{Environment.NewLine}{exception}");
}
