using System.IO;

namespace Clicky.Windows.Tests;

/// <summary>
/// Collects what is written to the console until disposed, for tests of log lines. The console is shared by the whole process,
/// so a test running alongside can add lines too: assert with Contains, not equality.
/// </summary>
internal sealed class ConsoleCapture : IDisposable
{
    private readonly TextWriter originalConsoleOut = Console.Out;
    private readonly StringWriter capturedConsole = new();

    public ConsoleCapture() => Console.SetOut(TextWriter.Synchronized(capturedConsole));

    public string Text => capturedConsole.ToString();

    public void Dispose() => Console.SetOut(originalConsoleOut);
}
