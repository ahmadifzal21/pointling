using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace Clicky.Windows.Configuration;

/// <summary>
/// Loads and saves clicky.config.json. The file is looked up next to Clicky.exe first
/// (so a portable copy carries its own config), otherwise in %APPDATA%\Clicky\.
/// Changes made from the tray menu go through <see cref="UpdateAndSave"/>; hand edits to the file are picked up by
/// <see cref="WatchForHandEdits"/>.
/// </summary>
public sealed class ClickyConfigurationStore : IDisposable
{
    public const string ConfigurationFileName = "clicky.config.json";

    internal static readonly JsonSerializerOptions ConfigurationJsonSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // The default encoder writes "+" as "+" (HTML-safety). This file is only read
        // by Clicky and edited by hand, so keep "ctrl+alt" readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false) }
    };

    public string ConfigurationFilePath { get; }

    public ClickyConfiguration CurrentConfiguration { get; private set; }

    /// <summary>
    /// Set when the file existed but couldn't be parsed. Clicky then runs on defaults
    /// and does NOT overwrite the broken file, so the user's edits aren't lost.
    /// </summary>
    public string? ConfigurationLoadErrorMessage { get; private set; }

    /// <summary>
    /// Set when the file can't be written (a read-only folder, a file another program holds): the settings work, but changes
    /// last only until Pointling closes, or an API key stays readable in the file. Cleared by the next save that works.
    /// </summary>
    public string? ConfigurationWarningMessage { get; private set; }

    /// <summary>The file text Clicky last read or wrote, so its own saves don't count as hand edits.</summary>
    private string lastKnownConfigurationJson;
    private FileSystemWatcher? configurationFileWatcher;
    private readonly bool ignoresProgramPaths;

    /// <summary>Raised after the configuration changes and has been saved.</summary>
    public event Action<ClickyConfiguration>? ConfigurationChanged;

    private ClickyConfigurationStore(string configurationFilePath, ClickyConfiguration loadedConfiguration, string? configurationLoadErrorMessage,
        string lastKnownConfigurationJson, bool ignoresProgramPaths)
    {
        ConfigurationFilePath = configurationFilePath;
        CurrentConfiguration = loadedConfiguration;
        ConfigurationLoadErrorMessage = configurationLoadErrorMessage;
        this.lastKnownConfigurationJson = lastKnownConfigurationJson;
        this.ignoresProgramPaths = ignoresProgramPaths;
        if (ignoresProgramPaths) DropProgramPaths(loadedConfiguration);
    }

    /// <summary>Loads from the default location, writing a defaults file if none exists yet.</summary>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification =
        "Reads, and may write, the user's real config file; tests use LoadOrCreate and ResolveDefaultConfigurationFilePath(folders).")]
    public static ClickyConfigurationStore LoadOrCreateDefault()
    {
        string configurationFilePath = ResolveDefaultConfigurationFilePath();
        return LoadOrCreate(configurationFilePath, IsNextToExecutable(configurationFilePath, AppContext.BaseDirectory));
    }

    /// <param name="ignoresProgramPaths">
    /// For the file next to Pointling.exe, which may sit in a folder other users can write (a shared tools folder): it may not
    /// choose which programs Pointling runs, so the Claude Code and Codex paths keep their defaults, found on PATH.
    /// </param>
    public static ClickyConfigurationStore LoadOrCreate(string configurationFilePath, bool ignoresProgramPaths = false)
    {
        string configurationJson = "";
        try
        {
            if (!File.Exists(configurationFilePath))
            {
                ClickyConfiguration defaultConfiguration = new();
                string defaultConfigurationJson = WriteConfigurationFile(configurationFilePath, defaultConfiguration);
                return new ClickyConfigurationStore(configurationFilePath, defaultConfiguration, configurationLoadErrorMessage: null, defaultConfigurationJson,
                    ignoresProgramPaths);
            }

            configurationJson = File.ReadAllText(configurationFilePath);
            ClickyConfiguration loadedConfiguration = ParseConfigurationJson(configurationJson);
            ClickyConfigurationStore store = new(configurationFilePath, loadedConfiguration, configurationLoadErrorMessage: null, configurationJson,
                ignoresProgramPaths);
            store.EncryptPlainKeys();
            return store;
        }
        catch (Exception configurationLoadException) when (configurationLoadException is JsonException or IOException or UnauthorizedAccessException)
        {
            // Unreadable, or a first-run file that can't be written: run on defaults rather than not start at all.
            return new ClickyConfigurationStore(configurationFilePath, new ClickyConfiguration(), configurationLoadException.Message, configurationJson,
                ignoresProgramPaths);
        }
    }

    internal static bool IsNextToExecutable(string configurationFilePath, string executableDirectoryPath) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(configurationFilePath)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(executableDirectoryPath)),
            StringComparison.OrdinalIgnoreCase);

    private static void DropProgramPaths(ClickyConfiguration configuration)
    {
        ClickyConfiguration defaults = new();
        if (configuration.ClaudeCodeCli.ExecutablePath == defaults.ClaudeCodeCli.ExecutablePath
            && configuration.CodexCli.ExecutablePath == defaults.CodexCli.ExecutablePath) return;
        Console.WriteLine("The config next to Pointling.exe can't choose which programs run: its claudeCodeCli/codexCli executablePath is " +
            "ignored (set it in %APPDATA%\\Clicky\\clicky.config.json instead).");
        configuration.ClaudeCodeCli.ExecutablePath = defaults.ClaudeCodeCli.ExecutablePath;
        configuration.CodexCli.ExecutablePath = defaults.CodexCli.ExecutablePath;
    }

    /// <summary>Applies a change, saves the file, and notifies listeners.</summary>
    /// <returns>Why the file couldn't be written, or null. The change is applied either way.</returns>
    public string? UpdateAndSave(Action<ClickyConfiguration> applyConfigurationChange)
    {
        applyConfigurationChange(CurrentConfiguration);
        string? saveError = null;

        // If the file on disk is broken, saving would silently replace the user's
        // hand edits with defaults. Keep the change in memory only.
        if (ConfigurationLoadErrorMessage is null)
        {
            try
            {
                lastKnownConfigurationJson = WriteConfigurationFile(ConfigurationFilePath, CurrentConfiguration);
                ConfigurationWarningMessage = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Most callers are click handlers, where an escaping exception would close Pointling: keep the change in
                // memory and say so.
                saveError = exception.Message;
                ConfigurationWarningMessage = $"Pointling couldn't save clicky.config.json, so this change lasts until it closes.\n{saveError}";
                Console.WriteLine($"Couldn't save the config file: {saveError}");
            }
        }

        ConfigurationChanged?.Invoke(CurrentConfiguration);
        return saveError;
    }

    /// <summary>
    /// Re-reads the file after a hand edit and notifies listeners if it changed. A file that doesn't parse (say, one
    /// saved mid-edit) keeps the current settings and blocks tray saves until it's fixed, as at start-up.
    /// </summary>
    /// <returns>True when new settings were applied.</returns>
    public bool ReloadFromDisk()
    {
        string configurationJson;
        ClickyConfiguration reloadedConfiguration;
        try
        {
            configurationJson = File.ReadAllText(ConfigurationFilePath);
            if (configurationJson == lastKnownConfigurationJson)
            {
                return false;
            }

            reloadedConfiguration = ParseConfigurationJson(configurationJson);
        }
        catch (Exception configurationReloadException) when (configurationReloadException is JsonException or IOException)
        {
            ConfigurationLoadErrorMessage = configurationReloadException.Message;
            Console.WriteLine($"Pointling config edit not applied: {configurationReloadException.Message}");
            return false;
        }

        lastKnownConfigurationJson = configurationJson;
        ConfigurationLoadErrorMessage = null;
        if (ignoresProgramPaths) DropProgramPaths(reloadedConfiguration);
        CurrentConfiguration = reloadedConfiguration;
        EncryptPlainKeys();
        Console.WriteLine("Pointling config reloaded after an edit.");
        ConfigurationChanged?.Invoke(CurrentConfiguration);
        return true;
    }

    /// <summary>
    /// Reloads, on <paramref name="dispatcher"/>'s thread, whenever the file is saved from an editor. Editors save in
    /// bursts of events, so a reload waits until the file has been quiet for a moment.
    /// </summary>
    public void WatchForHandEdits(Dispatcher dispatcher)
    {
        DispatcherTimer reloadDebounceTimer = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (sender, _) =>
        {
            ((DispatcherTimer)sender!).Stop();
            ReloadFromDisk();
        }, dispatcher);
        reloadDebounceTimer.Stop();

        void RestartReloadDebounce() => dispatcher.BeginInvoke(() =>
        {
            reloadDebounceTimer.Stop();
            reloadDebounceTimer.Start();
        });

        configurationFileWatcher = new FileSystemWatcher(Path.GetDirectoryName(Path.GetFullPath(ConfigurationFilePath))!,
            Path.GetFileName(ConfigurationFilePath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };
        configurationFileWatcher.Changed += (_, _) => RestartReloadDebounce();
        configurationFileWatcher.Created += (_, _) => RestartReloadDebounce();
        configurationFileWatcher.Renamed += (_, _) => RestartReloadDebounce();
        configurationFileWatcher.EnableRaisingEvents = true;
    }

    public void Dispose()
    {
        configurationFileWatcher?.Dispose();
    }

    /// <summary>A key put in as plain text is rewritten encrypted for this Windows user, so it doesn't sit readable in the file.</summary>
    private void EncryptPlainKeys()
    {
        ApiKeySlot[] plainKeySlots = CurrentConfiguration.ApiKeySlots().Where(slot => UserSecret.IsPlainKey(slot.Get())).ToArray();
        if (plainKeySlots.Length == 0) return;
        foreach (ApiKeySlot slot in plainKeySlots) slot.Set(UserSecret.ProtectKey(slot.Get()));
        try
        {
            lastKnownConfigurationJson = WriteConfigurationFile(ConfigurationFilePath, CurrentConfiguration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ConfigurationWarningMessage = $"Pointling couldn't rewrite clicky.config.json, so an API key in it stays readable there.\n{exception.Message}";
            Console.WriteLine($"Couldn't encrypt the API keys in the config file ({exception.Message}); they stay plain text there.");
        }
    }

    // A literal "null" falls back to defaults rather than failing (an empty file is a parse error, as before). Keys this build
    // no longer has (say "textToSpeech" or "assemblyAiApiKey" from older builds) are ignored.
    internal static ClickyConfiguration ParseConfigurationJson(string configurationJson)
    {
        ClickyConfiguration configuration = JsonSerializer.Deserialize<ClickyConfiguration>(configurationJson, ConfigurationJsonSerializerOptions) ?? new ClickyConfiguration();
        configuration.MergeDictationApiIntoCustomApi();
        return configuration;
    }

    internal static string SerializeConfigurationJson(ClickyConfiguration clickyConfiguration)
    {
        return JsonSerializer.Serialize(clickyConfiguration, ConfigurationJsonSerializerOptions);
    }

    /// <returns>The JSON written.</returns>
    private static string WriteConfigurationFile(string configurationFilePath, ClickyConfiguration clickyConfiguration)
    {
        string? configurationDirectoryPath = Path.GetDirectoryName(configurationFilePath);
        if (!string.IsNullOrEmpty(configurationDirectoryPath))
        {
            Directory.CreateDirectory(configurationDirectoryPath);
        }

        // Write to a temp file then swap, so a crash mid-write can't leave a truncated config.
        string temporaryConfigurationFilePath = configurationFilePath + ".tmp";
        string configurationJson = SerializeConfigurationJson(clickyConfiguration);
        File.WriteAllText(temporaryConfigurationFilePath, configurationJson);
        File.Move(temporaryConfigurationFilePath, configurationFilePath, overwrite: true);
        return configurationJson;
    }

    internal static string ResolveDefaultConfigurationFilePath() =>
        ResolveDefaultConfigurationFilePath(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static string ResolveDefaultConfigurationFilePath(string executableDirectoryPath, string applicationDataDirectoryPath)
    {
        string configurationFilePathNextToExecutable = Path.Combine(executableDirectoryPath, ConfigurationFileName);
        if (File.Exists(configurationFilePathNextToExecutable))
        {
            return configurationFilePathNextToExecutable;
        }

        return Path.Combine(applicationDataDirectoryPath, "Clicky", ConfigurationFileName);
    }
}
