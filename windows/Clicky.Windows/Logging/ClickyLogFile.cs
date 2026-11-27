using System.Diagnostics;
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
