using System.IO;
using System.Windows.Threading;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Tests;

/// <summary>Swaps Console.Out, so it shares the logging tests' serial collection.</summary>
[Collection(nameof(AppShellLoggingCoverageTests))]
public sealed class AppShellCrashHandlingTests : IDisposable
{
    private readonly TextWriter originalConsoleOut = Console.Out;
    private readonly StringWriter capturedConsole = new();

    public AppShellCrashHandlingTests() => Console.SetOut(TextWriter.Synchronized(capturedConsole));

    public void Dispose() => Console.SetOut(originalConsoleOut);

    [Fact]
    public void TheSingleInstanceMutex_IsNamedForThisWindowsUser() =>
        Assert.Equal("Pointling.SingleInstance.S-1-5-21-1", App.SingleInstanceMutexNameFor("S-1-5-21-1"));

    [Theory]
    [InlineData(true, false, true)]   // Out of memory while running: handled, and Clicky quits.
    [InlineData(true, true, true)]    // Out of memory during Quit (26 Nov): handled, Quit carries on.
    [InlineData(false, true, true)]   // Anything during Quit: handled.
    [InlineData(false, false, false)] // Anything else while running: logged, then crashes as before.
    public void DispatcherException_IsLogged_AndHandledOnlyWhenOutOfMemoryOrShuttingDown(
        bool isOutOfMemory, bool hasShutdownStarted, bool expectedHandled)
    {
        Exception exception = isOutOfMemory ? new OutOfMemoryException("render channel") : new InvalidOperationException("boom");
        int shutDownCalls = 0;

        bool handled = UnhandledExceptionHandlers.HandleDispatcherException(exception, hasShutdownStarted, () => shutDownCalls++);

        Assert.Equal(expectedHandled, handled);
        Assert.Equal(isOutOfMemory && !hasShutdownStarted ? 1 : 0, shutDownCalls);
        string log = capturedConsole.ToString();
        Assert.Contains($"Unhandled exception (UI thread, shutdown {(hasShutdownStarted ? "started" : "not started")}): " +
            $"{exception.GetType().FullName} HResult=0x{exception.HResult:X8} {exception.Message}", log);
        Assert.Single(log.Split(Environment.NewLine), line => line.StartsWith("Unhandled exception"));
    }

    [Fact]
    public void DispatcherException_ThrownOnARealDispatcherDuringShutdown_IsHandledAndTheThreadLivesOn()
    {
        Exception? threadException = null;
        Thread dispatcherThread = new(() =>
        {
            try
            {
                Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.UnhandledException += (_, eventArgs) =>
                    eventArgs.Handled = UnhandledExceptionHandlers.HandleDispatcherException(eventArgs.Exception, true, () => { });
                dispatcher.BeginInvoke(() => throw new OutOfMemoryException("SyncFlush"));
                dispatcher.BeginInvoke(() => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background));
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                threadException = exception;
            }
        });
        dispatcherThread.SetApartmentState(ApartmentState.STA);
        dispatcherThread.Start();

        Assert.True(dispatcherThread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(threadException);
        Assert.Contains("System.OutOfMemoryException HResult=0x8007000E SyncFlush", capturedConsole.ToString());
    }

    [Fact]
    public void DomainException_IsLoggedWithWhetherItTerminates_EvenWhenItIsNotAnException()
    {
        UnhandledExceptionHandlers.LogDomainException(null, new UnhandledExceptionEventArgs(new IOException("disk"), isTerminating: true));
        UnhandledExceptionHandlers.LogDomainException(null, new UnhandledExceptionEventArgs("a thrown string", isTerminating: false));

        string log = capturedConsole.ToString();
        Assert.Contains("Unhandled exception (background thread, terminating=True): System.IO.IOException HResult=", log);
        Assert.Contains("Unhandled exception (background thread, terminating=False): a thrown string", log);
    }

    [Fact]
    public void UnobservedTaskException_IsLoggedAndObserved()
    {
        UnobservedTaskExceptionEventArgs eventArgs = new(new AggregateException(new TimeoutException("late")));

        UnhandledExceptionHandlers.LogUnobservedTaskException(null, eventArgs);

        Assert.True(eventArgs.Observed);
        Assert.Contains("Unhandled exception (unobserved task): System.AggregateException", capturedConsole.ToString());
        Assert.Contains("late", capturedConsole.ToString());
    }
}
