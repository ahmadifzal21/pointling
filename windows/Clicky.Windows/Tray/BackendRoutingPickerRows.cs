using System.Diagnostics;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tray;

/// <summary>One choice in a picker: its short label and the value written to the config (null means "None" / "Default").</summary>
internal sealed record BackendPickerOption(string Label, object? Value);

/// <summary>
/// One picker (Answer, Fallback, Claude model, Codex model). Shared by the panel's segmented pickers and the tray menu's
/// submenus, so both always offer the same choices and write the same setting.
/// </summary>
internal sealed record BackendRoutingPickerRow(
    string Title,
    string MenuTitle,
    IReadOnlyList<BackendPickerOption> Options,
    Func<ClickyConfiguration, object?> GetSelectedValue,
    Action<ClickyConfiguration, object?> SetSelectedValue,
    ChatBackendKind? ShownWhenAnswerIs = null,
    bool ShownInPanel = true)
{
    public bool IsSelected(ClickyConfiguration configuration, BackendPickerOption option) =>
        Equals(GetSelectedValue(configuration), option.Value);

    /// <summary>A backend's own row (its models, its API format) shows only while that backend answers.</summary>
    public bool IsShown(ClickyConfiguration configuration) =>
        ShownWhenAnswerIs is not { } backendKind || configuration.JobRouting.Answer == backendKind;
}

internal static class BackendRoutingPickerRows
{
    private static readonly BackendPickerOption[] AllBackends =
        [new("Claude", ChatBackendKind.ClaudeCodeCli), new("Codex", ChatBackendKind.CodexCli), new("API", ChatBackendKind.ApiEndpoint)];

    /// <summary>What hears the dictation notepad (T14.2g); the notepad shows the same choice as segments.</summary>
    public static BackendRoutingPickerRow DictationModel { get; } = new("Dictation", "Dictation model",
        [
            new("Nemotron", DictationSettings.NemotronSpeechModel), new("API", DictationSettings.ApiSpeechModel),
            .. DictationSettings.LiveServiceSpeechModels.Select(service => new BackendPickerOption(MeetingTranscriptionSettings.DisplayName(service), service))
        ],
        configuration => configuration.Dictation.GetSpeechModel(),
        (configuration, value) => configuration.Dictation.SpeechModel = (string)value!);

    /// <summary>What hears a meeting. Tray only: six choices are too wide for the panel's segments.</summary>
    public static BackendRoutingPickerRow MeetingTranscription { get; } = new("Meetings", "Meeting transcription",
        MeetingTranscriptionSettings.Providers.Select(provider => new BackendPickerOption(MeetingTranscriptionSettings.PickerLabel(provider), provider)).ToArray(),
        configuration => configuration.Meeting.Transcription.GetProvider(),
        (configuration, value) => configuration.Meeting.Transcription.Provider = (string)value!, ShownInPanel: false);

    public static IReadOnlyList<BackendRoutingPickerRow> All { get; } =
    [
        new("Answer", "Answer with", AllBackends,
            configuration => configuration.JobRouting.GetBackendForJob(CompanionJobKind.Answer),
            (configuration, value) => configuration.JobRouting.SetBackendForJob(CompanionJobKind.Answer, (ChatBackendKind)value!)),
        new("Fallback", "Fallback with", [.. AllBackends, new("None", null)],
            configuration => configuration.JobRouting.Fallback,
            (configuration, value) => configuration.JobRouting.Fallback = (ChatBackendKind?)value),
        // Pointing bench 2026-11-09: Sonnet (low effort) is fastest; Opus about 1 s slower and points better; Haiku is no faster.
        new("Claude", "Claude model", [new("Sonnet", "sonnet"), new("Opus", "opus"), new("Haiku", "haiku")],
            configuration => configuration.ClaudeCodeCli.Model,
            (configuration, value) => configuration.ClaudeCodeCli.Model = (string?)value, ChatBackendKind.ClaudeCodeCli),
        // shortcut: Codex's model list changes with its releases; any slug still works in clicky.config.json. Upgrade by reading
        // ~/.codex/models_cache.json if these go stale. "Default" leaves the choice to ~/.codex/config.toml.
        new("Codex", "Codex model", [new("Luna", "gpt-6-luna"), new("Sol", "gpt-6.1-sol"), new("Terra", "gpt-6.1-terra"), new("Default", null)],
            configuration => configuration.CodexCli.Model,
            (configuration, value) => configuration.CodexCli.Model = (string?)value, ChatBackendKind.CodexCli),
        // The API backend's wire format (E12 T12.9): Claude = the Anthropic Messages API, OpenAI = Chat Completions.
        new("API format", "API format", [new("Claude", ApiEndpointSettings.AnthropicFormat), new("OpenAI", ApiEndpointSettings.OpenAiFormat)],
            configuration => AI.ApiEndpointChatBackend.IsAnthropicFormat(configuration.ApiEndpoint)
                ? ApiEndpointSettings.AnthropicFormat : ApiEndpointSettings.OpenAiFormat,
            (configuration, value) => configuration.ApiEndpoint.ApiFormat = (string)value!, ChatBackendKind.ApiEndpoint),
        DictationModel,
        MeetingTranscription,
    ];

    /// <summary>Starts the editors and folders the tray opens. A test seam: tests record the starts instead of opening windows.</summary>
    internal static Func<ProcessStartInfo, Process?> StartProcess = Process.Start;

    internal static string NotepadPath => System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe");

    /// <summary>Opens clicky.config.json in the user's .json editor, or Notepad if none is associated.</summary>
    public static void OpenConfigurationFileInEditor(string configurationFilePath)
    {
        // The started editor keeps running; the handle to it isn't kept.
        try
        {
            StartProcess(new ProcessStartInfo(configurationFilePath) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // From System32 by full path: a bare "notepad.exe" is also looked for in the current directory.
            StartProcess(new ProcessStartInfo(NotepadPath, $"\"{configurationFilePath}\"") { UseShellExecute = true })?.Dispose();
        }
    }
}
