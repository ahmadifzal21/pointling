using System.Diagnostics;
using System.IO;
using System.Text;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Tests;

/// <summary>Starting the log swaps Console.Out and adds a Trace listener for the whole process, so these run on their own.</summary>
[CollectionDefinition(nameof(AppShellLoggingCoverageTests), DisableParallelization = true)]
public sealed class AppShellLoggingCollection;

[Collection(nameof(AppShellLoggingCoverageTests))]
public sealed class AppShellLoggingCoverageTests : IDisposable
{
    private readonly string temporaryFolderPath = Path.Combine(Path.GetTempPath(), "clicky-shell-logs-" + Guid.NewGuid().ToString("N"));
    private readonly TextWriter originalConsoleOut = Console.Out;
    private readonly string originalLogsFolderPath = ClickyLogFile.LogsFolderPath;
    private readonly TraceListener[] originalTraceListeners = Trace.Listeners.Cast<TraceListener>().ToArray();
    private readonly StringWriter capturedConsole = new();

    public AppShellLoggingCoverageTests()
    {
        Directory.CreateDirectory(temporaryFolderPath);
        Console.SetOut(capturedConsole);
    }

    public void Dispose()
    {
        Console.SetOut(originalConsoleOut);
        foreach (TraceListener addedListener in Trace.Listeners.Cast<TraceListener>().Except(originalTraceListeners).ToArray())
            Trace.Listeners.Remove(addedListener);
        ClickyLogFile.LogsFolderPath = originalLogsFolderPath;
        foreach (string filePath in Directory.GetFiles(temporaryFolderPath, "*", SearchOption.AllDirectories))
            File.SetAttributes(filePath, FileAttributes.Normal);
        try { Directory.Delete(temporaryFolderPath, recursive: true); }
        catch (IOException) { } // Today's log stays open (shared for delete) until the process ends.
    }

    [Fact]
    public void Start_TeesConsoleAndTraceIntoTodaysFile_AndPrunesOldLogsItCanDelete()
    {
        string logsFolderPath = Path.Combine(temporaryFolderPath, "logs");
        Directory.CreateDirectory(logsFolderPath);
        string OldLogPath(int day) => Path.Combine(logsFolderPath, $"clicky-202001{day:00}.log");
        for (int day = 1; day <= 4; day++) File.WriteAllText(OldLogPath(day), "old");
        string yesterdaysLogPath = Path.Combine(logsFolderPath, $"clicky-{DateTime.Now.AddDays(-1):yyyyMMdd}.log");
        File.WriteAllText(yesterdaysLogPath, "recent");
        File.SetAttributes(OldLogPath(1), FileAttributes.ReadOnly); // Deleting it is refused.
        ClickyLogFile.LogsFolderPath = logsFolderPath;

        using (new FileStream(OldLogPath(2), FileMode.Open, FileAccess.Read, FileShare.None)) // Open elsewhere: in use.
        {
            ClickyLogFile.Start();
        }
        Console.WriteLine("hello from the test");
        Trace.TraceWarning("a trace warning");

        // Only six files, but the 2020 ones are years old: they go, except the two that can't be deleted right now.
        Assert.True(File.Exists(OldLogPath(1)));
        Assert.True(File.Exists(OldLogPath(2)));
        Assert.False(File.Exists(OldLogPath(3)));
        Assert.False(File.Exists(OldLogPath(4)));
        Assert.True(File.Exists(yesterdaysLogPath));
        string todaysLogPath = Path.Combine(logsFolderPath, $"clicky-{DateTime.Now:yyyyMMdd}.log");
        string todaysLog;
        using (StreamReader logReader = new(new FileStream(todaysLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            todaysLog = logReader.ReadToEnd();
        Assert.Matches(@"(?m)^\d\d:\d\d:\d\d\.\d{3} hello from the test\r?$", todaysLog);
        Assert.Contains("a trace warning", todaysLog);
        Assert.Contains("hello from the test", capturedConsole.ToString());
    }

    [Fact]
    public void Start_WhenTheLogsFolderCannotBeMade_SaysSoAndLeavesTheConsoleAlone()
    {
        string fileWhereTheFolderShouldBe = Path.Combine(temporaryFolderPath, "not-a-folder");
        File.WriteAllText(fileWhereTheFolderShouldBe, "");
        ClickyLogFile.LogsFolderPath = fileWhereTheFolderShouldBe;

        ClickyLogFile.Start();

        Console.Write("after");
        Assert.Contains($"Pointling couldn't open its log file in {fileWhereTheFolderShouldBe}", capturedConsole.ToString());
        Assert.EndsWith(Environment.NewLine + "after", capturedConsole.ToString()); // Not timestamped: no tee was put in.
        Assert.Single(Directory.GetFileSystemEntries(temporaryFolderPath));
    }

    [Fact]
    public void TeeWriter_IgnoresNull_FlushesBoth_AndReportsTheConsoleEncoding()
    {
        FlushCountingWriter console = new(Encoding.Unicode), file = new(Encoding.UTF8);
        ClickyLogFile.TimestampedTeeWriter tee = new(console, file, () => new DateTime(2026, 1, 2, 3, 4, 5, 6));

        tee.Write((string?)null);
        tee.Write("\r\nx");
        tee.Flush();

        Assert.Equal("\r\nx", console.ToString());
        Assert.Equal("\r\n03:04:05.006 x", file.ToString());
        Assert.Equal((1, 2), (console.FlushCount, file.FlushCount)); // The file also at the line end, not at each character.
        Assert.Equal(Encoding.Unicode, tee.Encoding);
    }

    private sealed class FlushCountingWriter(Encoding encoding) : StringWriter
    {
        public int FlushCount { get; private set; }
        public override Encoding Encoding => encoding;
        public override void Flush() => FlushCount++;
    }
}
