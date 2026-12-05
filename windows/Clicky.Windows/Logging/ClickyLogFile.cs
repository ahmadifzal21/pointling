using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Logging;

/// <summary>
/// Copies the console log (and Trace warnings) into <c>%LOCALAPPDATA%\Clicky\logs\clicky-yyyyMMdd.log</c>, so a user can send a
/// log from a published exe that has no console. A new file starts at midnight, and files dated more than
/// <see cref="KeptLogDays"/> days back are deleted (at start-up and at each new day). When
/// <c>clicky.config.json</c> sits beside the exe (the verify harness, or a portable copy) the log goes to <c>logs\</c> beside
/// it instead, so test runs don't mix with real use in the shared folder or its retention.
/// </summary>
internal static class ClickyLogFile
{
    internal const int KeptLogDays = 7;

    /// <summary>The config's top-level <c>logText</c>: whether conversation text may go to the log (set from the config).</summary>
    public static bool LogText { get; set; }

    /// <summary>Settable so tests log into a temporary folder instead of the user's.</summary>
    public static string LogsFolderPath { get; internal set; } =
        ResolveLogsFolderPath(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>The same rule the config store uses: a config beside the exe wins.</summary>
    internal static string ResolveLogsFolderPath(string executableDirectoryPath, string localApplicationDataDirectoryPath) =>
        File.Exists(Path.Combine(executableDirectoryPath, ClickyConfigurationStore.ConfigurationFileName))
            ? Path.Combine(executableDirectoryPath, "logs")
            : Path.Combine(localApplicationDataDirectoryPath, "Clicky", "logs");

    /// <summary>
    /// Tees Console.Out and Trace into today's file, moving to the next day's file at midnight. Logging must never stop Clicky
    /// starting, so failures are only reported on the console.
    /// </summary>
    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(LogsFolderPath);
            TextWriter teeWriter = TextWriter.Synchronized(new TimestampedTeeWriter(Console.Out, OpenDayLogFile(DateTime.Now),
                openDayFile: OpenDayLogFile));
            Console.SetOut(teeWriter);
            Trace.Listeners.Add(new TextWriterTraceListener(teeWriter));
            Trace.AutoFlush = true;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Pointling couldn't open its log file in {LogsFolderPath}: {exception.Message}");
        }
    }

    /// <summary>Opens (appending) the file for <paramref name="day"/>, then deletes the files too old to keep.</summary>
    private static StreamWriter OpenDayLogFile(DateTime day)
    {
        string logFilePath = Path.Combine(LogsFolderPath, $"clicky-{day:yyyyMMdd}.log");
        FileStream logFileStream = new(logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        foreach (string oldLogFilePath in GetLogFilesToDelete(Directory.GetFiles(LogsFolderPath, "clicky-*.log"), day, logFilePath))
        {
            try { File.Delete(oldLogFilePath); }
            catch (IOException) { } // Open in another Clicky or an editor; try again at the next start or day.
            catch (UnauthorizedAccessException) { }
        }
        // Not AutoFlush: the tee writes one character at a time, so that would be one disk write per character. It flushes at each
        // line end instead.
        return new StreamWriter(logFileStream, new UTF8Encoding(false));
    }

    /// <summary>
    /// The launch line that ties a log to a build: informational version (the SDK adds the commit), Debug or Release, the .NET
    /// runtime, the exe folder and a hash of the config, so a slowdown can be matched to a build, runtime or settings change.
    /// </summary>
    internal static string DescribeBuildIdentity(ClickyConfiguration clickyConfiguration)
    {
        Assembly clickyAssembly = typeof(ClickyLogFile).Assembly;
        string informationalVersion = clickyAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        string buildConfiguration = clickyAssembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        return $"Build: {informationalVersion} {buildConfiguration} .NET {Environment.Version} exe={AppContext.BaseDirectory} " +
            $"config={HashConfigurationWithoutApiKeys(clickyConfiguration)}";
    }

    /// <summary>
    /// The first 12 hex characters of a SHA-256 of the config JSON with every apiKey blanked, so the hash is safe to log and a
    /// key change (or its DPAPI re-encryption) doesn't change it.
    /// </summary>
    internal static string HashConfigurationWithoutApiKeys(ClickyConfiguration clickyConfiguration)
    {
        JsonObject configurationJsonObject = JsonSerializer.SerializeToNode(clickyConfiguration,
            ClickyConfigurationStore.ConfigurationJsonSerializerOptions)!.AsObject();
        BlankApiKeys(configurationJsonObject);
        byte[] configurationHashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(configurationJsonObject.ToJsonString()));
        return Convert.ToHexString(configurationHashBytes, 0, 6).ToLowerInvariant();
    }

    private static void BlankApiKeys(JsonObject jsonObject)
    {
        foreach ((string propertyName, JsonNode? propertyValue) in jsonObject.ToList())
        {
            if (propertyName.Equals("apiKey", StringComparison.OrdinalIgnoreCase)) jsonObject[propertyName] = "";
            else if (propertyValue is JsonObject nestedJsonObject) BlankApiKeys(nestedJsonObject);
        }
    }

    /// <summary>
    /// The files whose clicky-yyyyMMdd.log name is more than <see cref="KeptLogDays"/> days before <paramref name="today"/>,
    /// however few there are. Never the open file, and never a file whose name holds no date.
    /// </summary>
    internal static IEnumerable<string> GetLogFilesToDelete(IEnumerable<string> logFilePaths, DateTime today, string openLogFilePath) =>
        logFilePaths.Where(logFilePath => !string.Equals(logFilePath, openLogFilePath, StringComparison.OrdinalIgnoreCase)
            && DateTime.TryParseExact(Path.GetFileName(logFilePath), "'clicky-'yyyyMMdd'.log'", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime logFileDay)
            && logFileDay < today.Date.AddDays(-KeptLogDays));

    /// <summary>
    /// Writes to the console unchanged and to the file with a time at the start of each line. A line that starts on a new day
    /// goes to that day's file from <paramref name="openDayFile"/>; if it can't be opened, the old file carries on.
    /// </summary>
    internal sealed class TimestampedTeeWriter(TextWriter consoleWriter, TextWriter fileWriter, Func<DateTime>? getNow = null,
        Func<DateTime, TextWriter>? openDayFile = null) : TextWriter
    {
        private readonly Func<DateTime> getNow = getNow ?? (() => DateTime.Now);
        private TextWriter fileWriter = fileWriter;
        private DateTime fileDay = (getNow ?? (() => DateTime.Now))().Date;
        private bool isAtLineStart = true;

        public override Encoding Encoding => consoleWriter.Encoding;

        public override void Write(char value)
        {
            consoleWriter.Write(value);
            if (isAtLineStart && value != '\r' && value != '\n')
            {
                DateTime now = getNow();
                if (now.Date != fileDay && openDayFile is not null) MoveToDayFile(now);
                fileWriter.Write($"{now:HH:mm:ss.fff} ");
            }
            fileWriter.Write(value);
            isAtLineStart = value == '\n';
            if (isAtLineStart) fileWriter.Flush(); // Each whole line reaches the disk, so a crash's last line survives.
        }

        private void MoveToDayFile(DateTime now)
        {
            fileDay = now.Date; // Set first: a day whose file can't be opened is not retried on every line.
            try
            {
                TextWriter dayFileWriter = openDayFile!(now);
                fileWriter.Dispose();
                fileWriter = dayFileWriter;
            }
            catch (Exception exception)
            {
                consoleWriter.WriteLine($"Pointling couldn't start the log file for {now:yyyy-MM-dd}; still writing to the last one: {exception.Message}");
            }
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
