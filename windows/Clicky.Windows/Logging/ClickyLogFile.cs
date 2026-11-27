using System.Diagnostics;
using System.IO;
using System.Text;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Logging;

/// <summary>
/// Copies the console log (and Trace warnings) into <c>%LOCALAPPDATA%\Clicky\logs\clicky-yyyyMMdd.log</c>, so a user can send a
/// log from a published exe that has no console. Keeps the newest <see cref="KeptLogFileCount"/> files. When
/// <c>clicky.config.json</c> sits beside the exe (the verify harness, or a portable copy) the log goes to <c>logs\</c> beside
/// it instead, so test runs don't mix with real use in the shared folder or its retention.
/// </summary>
internal static class ClickyLogFile
{
    internal const int KeptLogFileCount = 7;

    /// <summary>Settable so tests log into a temporary folder instead of the user's.</summary>
    public static string LogsFolderPath { get; internal set; } =
        ResolveLogsFolderPath(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>The same rule the config store uses: a config beside the exe wins.</summary>
    internal static string ResolveLogsFolderPath(string executableDirectoryPath, string localApplicationDataDirectoryPath) =>
        File.Exists(Path.Combine(executableDirectoryPath, ClickyConfigurationStore.ConfigurationFileName))
            ? Path.Combine(executableDirectoryPath, "logs")
            : Path.Combine(localApplicationDataDirectoryPath, "Clicky", "logs");

    /// <summary>
    /// Tees Console.Out and Trace into today's file. Logging must never stop Clicky starting, so failures are only reported
    /// on the console. shortcut: the file is picked at startup, so a session running past midnight keeps writing to the
    /// day it started; roll over per line if that ever matters.
    /// </summary>
    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(LogsFolderPath);
            string logFilePath = Path.Combine(LogsFolderPath, $"clicky-{DateTime.Now:yyyyMMdd}.log");
            FileStream logFileStream = new(logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            StreamWriter logFileWriter = new(logFileStream, new UTF8Encoding(false)) { AutoFlush = true };
            TextWriter teeWriter = TextWriter.Synchronized(new TimestampedTeeWriter(Console.Out, logFileWriter));
            Console.SetOut(teeWriter);
            Trace.Listeners.Add(new TextWriterTraceListener(teeWriter));
            Trace.AutoFlush = true;

            foreach (string oldLogFilePath in GetLogFilesToDelete(Directory.GetFiles(LogsFolderPath, "clicky-*.log")))
            {
                try { File.Delete(oldLogFilePath); }
                catch (IOException) { } // Open in another Clicky or an editor; try again next start.
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Clicky couldn't open its log file in {LogsFolderPath}: {exception.Message}");
        }
    }

    /// <summary>Everything but the newest <see cref="KeptLogFileCount"/>; yyyyMMdd names sort by date.</summary>
    internal static IEnumerable<string> GetLogFilesToDelete(IEnumerable<string> logFilePaths) =>
        logFilePaths.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Skip(KeptLogFileCount);

    /// <summary>Writes to the console unchanged and to the file with a time at the start of each line.</summary>
    internal sealed class TimestampedTeeWriter(TextWriter consoleWriter, TextWriter fileWriter, Func<DateTime>? getNow = null) : TextWriter
    {
        private readonly Func<DateTime> getNow = getNow ?? (() => DateTime.Now);
        private bool isAtLineStart = true;

        public override Encoding Encoding => consoleWriter.Encoding;

        public override void Write(char value)
        {
            consoleWriter.Write(value);
            if (isAtLineStart && value != '\r' && value != '\n') fileWriter.Write($"{getNow():HH:mm:ss.fff} ");
            fileWriter.Write(value);
            isAtLineStart = value == '\n';
        }

        public override void Write(string? value)
        {
            foreach (char character in value ?? "") Write(character);
        }

        public override void Flush()
        {
            consoleWriter.Flush();
            fileWriter.Flush();
        }
    }
}
