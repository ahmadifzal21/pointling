using System.Globalization;
using System.IO;
using Clicky.Windows.Configuration;
using Clicky.Windows.Input;
using Clicky.Windows.Meeting;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Settings;

/// <summary>How the Settings window shows and edits one setting.</summary>
internal enum SettingKind
{
    Toggle,
    Number,
    Choice,
    Text,
    Folder,
    Shortcut,
    Key,
    ReadOnly
}

/// <summary>One choice of a <see cref="SettingKind.Choice"/> setting: its label and the value written to the config.</summary>
internal sealed record SettingChoice(string Label, object? Value);

/// <summary>
/// One setting in the Settings window: where it is shown, what it is called, a line of help, how it is edited, and how it is
/// read from and written to a <see cref="ClickyConfiguration"/>. <see cref="JsonPath"/> is its path in clicky.config.json.
/// </summary>
internal sealed record SettingDescriptor(
    string Page,
    string Section,
    string Label,
    string Help,
    SettingKind Kind,
    string JsonPath,
    Func<ClickyConfiguration, object?> Get,
    Action<ClickyConfiguration, object?> Set)
{
    public double Minimum { get; init; }
    public double Maximum { get; init; }

    /// <summary>1 for a whole-number setting; anything smaller allows decimals.</summary>
    public double Step { get; init; } = 1;

    public IReadOnlyList<SettingChoice> Choices { get; init; } = [];

    /// <summary>Extra checks for a text or shortcut setting: an error message, or null when the text is fine.</summary>
    public Func<string, string?>? ValidateText { get; init; }

    /// <summary>A setting that only matters in some configurations (the selected meeting service's fields) hides otherwise.</summary>
    public Func<ClickyConfiguration, bool> IsShown { get; init; } = _ => true;

    /// <summary>A live line under the control, e.g. the price of the selected meeting service.</summary>
    public Func<ClickyConfiguration, string>? Note { get; init; }

    public string AutomationId => "Setting." + JsonPath;

    /// <summary>The key slot a <see cref="SettingKind.Key"/> setting writes, found by its JSON path in this configuration.</summary>
    public ApiKeySlot KeySlotIn(ClickyConfiguration configuration) =>
        configuration.ApiKeySlots().Single(slot => slot.SettingName == JsonPath);

    /// <summary>The value as the text box shows it.</summary>
    public string FormatText(object? value) => value switch
    {
        double number => number.ToString(CultureInfo.CurrentCulture),
        int number => number.ToString(CultureInfo.CurrentCulture),
        DateTime dateAndTime => dateAndTime.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture),
        _ => value?.ToString() ?? ""
    };

    /// <summary>Turns typed text into the value to save, or explains why it can't be saved.</summary>
    /// <returns>The error message, or null when <paramref name="value"/> is ready to save.</returns>
    public string? TryParseText(string text, out object? value)
    {
        value = null;
        string trimmedText = text.Trim();
        if (Kind != SettingKind.Number)
        {
            if (ValidateText?.Invoke(trimmedText) is { } textError) return textError;
            value = trimmedText;
            return null;
        }

        if (!double.TryParse(trimmedText, NumberStyles.Float, CultureInfo.CurrentCulture, out double number)
            && !double.TryParse(trimmedText, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return "Type a number.";
        bool isWholeNumberSetting = Step >= 1;
        if (number < Minimum || number > Maximum || (isWholeNumberSetting && number != Math.Floor(number)))
            return $"Use {(isWholeNumberSetting ? "a whole number" : "a number")} from {FormatText(Minimum)} to {FormatText(Maximum)}.";
        value = isWholeNumberSetting ? (object)(int)number : number;
        return null;
    }
}

/// <summary>
/// Every setting in clicky.config.json, declared once, so the Settings window renders them all from one list. Ranges come from
/// the same constants the config's Get…() clamps use. Adding a setting later is one entry here.
/// </summary>
internal static class SettingsCatalog
{
    public const string GeneralPage = "General";
    public const string AnsweringPage = "Answering";
    public const string VoicePage = "Voice";
    public const string DictationPage = "Dictation";
    public const string MeetingsPage = "Meetings";
    public const string ScreenPage = "Screen and overlay";
    public const string HistoryPage = "History and privacy";
    public const string AgentsPage = "Agents";
    public const string ApiKeysPage = "API keys";

    public static readonly IReadOnlyList<string> Pages =
        [GeneralPage, AnsweringPage, VoicePage, DictationPage, MeetingsPage, ScreenPage, HistoryPage, AgentsPage, ApiKeysPage];

    // shortcut: these settings have no clamp in the code that reads them, so the window keeps typed values to a sensible range.
    // Upgrade by adding a Get…() clamp beside the property if the app should enforce the same range.
    public const int MinimumResponseTimeoutSeconds = 5;
    public const int MaximumResponseTimeoutSeconds = 3600;
    public const double MaximumWaitingPhraseDelaySeconds = 10;
    public const int MaximumRetentionDays = 3650;

    /// <summary>The API dictation option, pointed out under the Dictation model (an option, not a measured improvement).</summary>
    public const string DictationApiNote =
        "Have an API key? Dictation can use your API's transcription instead: fill in Transcription API below, then pick API. " +
        "The note's audio goes to that service and your words appear when you stop. " +
        "ElevenLabs, AssemblyAI and Deepgram show your words as you speak, each with its key from Meetings.";

    private const string PaidMeetingNote =
        "Both your mic and the call are sent: about 132 audio hours a month for 3 one-hour meetings a day.";

    /// <summary>What a meeting service costs, as checked on 2 Dec 2026.</summary>
    public static string MeetingPriceNote(string provider) => provider switch
    {
        MeetingTranscriptionSettings.DeepgramProvider => "Deepgram Nova-3: about $0.29 an hour, plus $0.12 an hour for speaker labels. " + PaidMeetingNote,
        MeetingTranscriptionSettings.AssemblyAiProvider => "AssemblyAI stt-3.7-realtime: about $0.30 an hour, plus $0.12 an hour for speaker " +
            "labels, billed for the whole time the connection is open. " + PaidMeetingNote,
        MeetingTranscriptionSettings.ElevenLabsProvider => "ElevenLabs Scribe v3 Live: about $0.22 an hour, and the best at overlapping speech in " +
            "Pointling's tests (91 % of words on the right person when people talked over each other). " + PaidMeetingNote,
        MeetingTranscriptionSettings.OpenAiCompatibleProvider => "OpenAI gpt-transcribe: about $0.27 an hour; other servers set their own price. " + PaidMeetingNote,
        MeetingTranscriptionSettings.GeminiCompatibleProvider => "Gemini 3.5 Flash-Lite: about $0.04 an hour of audio, plus output tokens. " + PaidMeetingNote,
        _ => "Free: the meeting is transcribed on this PC and nothing leaves it. Good when people take turns; for calls where people " +
            "often talk over each other, ElevenLabs keeps the speakers apart much better."
    };

    /// <summary>A push-to-talk shortcut must parse; the error explains the form.</summary>
    public static string? ValidatePushToTalkShortcut(string shortcutText) =>
        PushToTalkShortcut.TryParse(shortcutText, out _) ? null : "Use modifiers joined by +, like ctrl+alt or ctrl+shift+space.";

    /// <summary>The dictation shortcut needs a non-modifier key too; empty turns it off.</summary>
    public static string? ValidateDictationShortcut(string shortcutText) =>
        shortcutText.Length == 0 || (PushToTalkShortcut.TryParse(shortcutText, out PushToTalkShortcut shortcut) && shortcut.TriggerVirtualKeyCode is not null)
            ? null
            : "Use modifiers and one key, like ctrl+alt+space; leave it empty to turn the shortcut off.";

    /// <summary>The Kokoro voices installed beside Clicky (the .npy files in <paramref name="voicesFolder"/>).</summary>
    public static IReadOnlyList<string> ListKokoroVoices(string voicesFolder) =>
        Directory.Exists(voicesFolder)
            ? Directory.GetFiles(voicesFolder, "*.npy").Select(Path.GetFileNameWithoutExtension).OfType<string>().Order(StringComparer.Ordinal).ToArray()
            : [];

    /// <summary>Every setting, in page order.</summary>
    /// <param name="kokoroVoiceNames">The voices offered for Kokoro; the current voice is offered too when it isn't one of them.</param>
    /// <param name="meetingDevices">The microphones and outputs offered for meetings (see <see cref="MeetingAudioDevices.ListOptions"/>),
    /// listed when the window opens; the Windows default is always offered.</param>
    public static IReadOnlyList<SettingDescriptor> Create(IReadOnlyList<string> kokoroVoiceNames, IReadOnlyList<MeetingDeviceOption>? meetingDevices = null)
    {
        List<SettingDescriptor> settings = [];

        void Toggle(string page, string section, string label, string help, string jsonPath, Func<ClickyConfiguration, bool> get,
            Action<ClickyConfiguration, bool> set) =>
            settings.Add(new(page, section, label, help, SettingKind.Toggle, jsonPath, configuration => get(configuration),
                (configuration, value) => set(configuration, (bool)value!)));

        void WholeNumber(string page, string section, string label, string help, string jsonPath, int minimum, int maximum,
            Func<ClickyConfiguration, int> get, Action<ClickyConfiguration, int> set) =>
            settings.Add(new(page, section, label, help, SettingKind.Number, jsonPath, configuration => get(configuration),
                (configuration, value) => set(configuration, (int)value!)) { Minimum = minimum, Maximum = maximum });

        void DecimalNumber(string page, string section, string label, string help, string jsonPath, double minimum, double maximum,
            Func<ClickyConfiguration, double> get, Action<ClickyConfiguration, double> set) =>
            settings.Add(new(page, section, label, help, SettingKind.Number, jsonPath, configuration => get(configuration),
                (configuration, value) => set(configuration, (double)value!)) { Minimum = minimum, Maximum = maximum, Step = 0.1 });

        // Text settings that may be null in the file (null means "use the default") save an empty box as null.
        void Text(string page, string section, string label, string help, string jsonPath, Func<ClickyConfiguration, string?> get,
            Action<ClickyConfiguration, string> set, SettingKind kind = SettingKind.Text, Func<string, string?>? validateText = null,
            Func<ClickyConfiguration, bool>? isShown = null) =>
            settings.Add(new(page, section, label, help, kind, jsonPath, configuration => get(configuration),
                (configuration, value) => set(configuration, (string)value!))
            { ValidateText = validateText, IsShown = isShown ?? (_ => true) });

        void Choice(string page, string section, string label, string help, string jsonPath, IReadOnlyList<SettingChoice> choices,
            Func<ClickyConfiguration, object?> get, Action<ClickyConfiguration, object?> set, Func<ClickyConfiguration, string>? note = null) =>
            settings.Add(new(page, section, label, help, SettingKind.Choice, jsonPath, get, set) { Choices = choices, Note = note });

        void PickerChoice(string page, string section, string label, string help, string jsonPath, BackendRoutingPickerRow pickerRow,
            Func<ClickyConfiguration, string>? note = null) =>
            Choice(page, section, label, help, jsonPath, pickerRow.Options.Select(option => new SettingChoice(option.Label, option.Value)).ToArray(),
                pickerRow.GetSelectedValue, pickerRow.SetSelectedValue, note);

        // The slot's own Get and Set are bound to one configuration object, so each call finds the slot in the one it is given.
        void Key(string page, string section, ApiKeySlot slot, Func<ClickyConfiguration, bool>? isShown = null)
        {
            SettingDescriptor keySetting = null!;
            keySetting = new(page, section, page == ApiKeysPage ? slot.Title : "API key",
                "Saved encrypted for your Windows account; Pointling never shows it again.", SettingKind.Key, slot.SettingName,
                configuration => keySetting.KeySlotIn(configuration).Get(),
                (configuration, value) => keySetting.KeySlotIn(configuration).Set((string)value!))
            { IsShown = isShown ?? (_ => true) };
            settings.Add(keySetting);
        }

        static string? NullWhenEmpty(string text) => text.Length == 0 ? null : text;

        SettingChoice[] backendChoices =
            [new("Claude", ChatBackendKind.ClaudeCodeCli), new("Codex", ChatBackendKind.CodexCli), new("API", ChatBackendKind.ApiEndpoint)];

        // ---- General ----
        Toggle(GeneralPage, "Start-up", "Start with Windows", "Pointling opens in the tray when you sign in.", "startWithWindows",
            configuration => configuration.StartWithWindows, (configuration, value) => configuration.StartWithWindows = value);
        Toggle(GeneralPage, "Cursor", "Show Pointling", "The blue cursor stays on screen; off, it only appears while you talk to Pointling.",
            "isClickyCursorAlwaysVisible", configuration => configuration.IsClickyCursorAlwaysVisible,
            (configuration, value) => configuration.IsClickyCursorAlwaysVisible = value);
        Text(GeneralPage, "Talking", "Push-to-talk shortcut", "Hold these keys to talk, e.g. ctrl+alt; a modifier is required.",
            "pushToTalkShortcut", configuration => configuration.PushToTalkShortcut, (configuration, value) => configuration.PushToTalkShortcut = value,
            SettingKind.Shortcut, ValidatePushToTalkShortcut);
        Toggle(GeneralPage, "Talking", "Instant listening", "Keeps the microphone open so every press records at once; Windows shows the " +
            "microphone icon the whole time and Bluetooth headsets drop to call quality.", "voice.instantListening",
            configuration => configuration.Voice.InstantListening, (configuration, value) => configuration.Voice.InstantListening = value);
        Text(GeneralPage, "Models", "Models folder", "Where the voice and routing models are kept; empty uses %LOCALAPPDATA%\\Clicky\\models. " +
            "Applies after restarting Pointling; move the files yourself.", "modelsFolder", configuration => configuration.ModelsFolder,
            (configuration, value) => configuration.ModelsFolder = NullWhenEmpty(value), SettingKind.Folder);

        // ---- Answering ----
        const string Routing = "Routing";
        PickerChoice(AnsweringPage, Routing, "Answer with", "The backend that answers your questions.", "jobRouting.answer", BackendRoutingPickerRows.All[0]);
        PickerChoice(AnsweringPage, Routing, "Fallback", "Tried once when the answering backend fails or times out.", "jobRouting.fallback",
            BackendRoutingPickerRows.All[1]);
        Choice(AnsweringPage, Routing, "Complex questions", "Questions with why, explain, fix, plan… or many words go here; Same as answer " +
            "sends every question to the answering backend.", "jobRouting.complex", [.. backendChoices, new("Same as answer", null)],
            configuration => configuration.JobRouting.Complex, (configuration, value) => configuration.JobRouting.Complex = (ChatBackendKind?)value);
        WholeNumber(AnsweringPage, Routing, "Complex word count", "A question with more words than this counts as complex.",
            "jobRouting.complexWordCount", JobBackendRouting.MinimumComplexWordCount, JobBackendRouting.MaximumComplexWordCount,
            configuration => configuration.JobRouting.ComplexWordCount, (configuration, value) => configuration.JobRouting.ComplexWordCount = value);
        WholeNumber(AnsweringPage, Routing, "History exchanges", "How many earlier questions and answers are sent with each new one; more " +
            "remembers more but costs more.", "ai.historyExchanges", AiSettings.MinimumHistoryExchanges, AiSettings.MaximumHistoryExchanges,
            configuration => configuration.Ai.HistoryExchanges, (configuration, value) => configuration.Ai.HistoryExchanges = value);

        const string ClaudeSection = "Claude Code CLI";
        Text(AnsweringPage, ClaudeSection, "Claude path", "Path to the claude program; a bare name is found on PATH.", "claudeCodeCli.executablePath",
            configuration => configuration.ClaudeCodeCli.ExecutablePath, (configuration, value) => configuration.ClaudeCodeCli.ExecutablePath = value);
        Text(AnsweringPage, ClaudeSection, "Claude model", "An alias like sonnet or opus tracks the latest model; empty uses Claude's default.",
            "claudeCodeCli.model", configuration => configuration.ClaudeCodeCli.Model,
            (configuration, value) => configuration.ClaudeCodeCli.Model = NullWhenEmpty(value));
        Choice(AnsweringPage, ClaudeSection, "Claude effort", "How much Claude thinks; low suits a short spoken answer.", "claudeCodeCli.effort",
            [new("Low", "low"), new("Medium", "medium"), new("High", "high"), new("Extra high", "xhigh"), new("Max", "max"), new("Default", null)],
            configuration => configuration.ClaudeCodeCli.Effort, (configuration, value) => configuration.ClaudeCodeCli.Effort = (string?)value);
        Toggle(AnsweringPage, ClaudeSection, "Keep Claude running", "One Claude process across turns, so a follow-up starts faster and " +
            "remembers earlier screenshots.", "claudeCodeCli.keepSessionAlive", configuration => configuration.ClaudeCodeCli.KeepSessionAlive,
            (configuration, value) => configuration.ClaudeCodeCli.KeepSessionAlive = value);
        Toggle(AnsweringPage, ClaudeSection, "Claude web tools", "Let Claude search the web and read pages when an answer needs fresh facts.",
            "claudeCodeCli.webTools", configuration => configuration.ClaudeCodeCli.WebTools, (configuration, value) => configuration.ClaudeCodeCli.WebTools = value);
        WholeNumber(AnsweringPage, ClaudeSection, "Claude timeout (seconds)", "How long to wait for Claude's answer.", "claudeCodeCli.responseTimeoutSeconds",
            MinimumResponseTimeoutSeconds, MaximumResponseTimeoutSeconds, configuration => configuration.ClaudeCodeCli.ResponseTimeoutSeconds,
            (configuration, value) => configuration.ClaudeCodeCli.ResponseTimeoutSeconds = value);
        DecimalNumber(AnsweringPage, ClaudeSection, "Claude idle minutes", "A kept Claude idle this long is replaced by a fresh one on the next question.",
            "claudeCodeCli.sessionIdleMinutes", ClaudeCodeCliBackendSettings.MinimumSessionIdleMinutes, ClaudeCodeCliBackendSettings.MaximumSessionIdleMinutes,
            configuration => configuration.ClaudeCodeCli.SessionIdleMinutes, (configuration, value) => configuration.ClaudeCodeCli.SessionIdleMinutes = value);

        const string CodexSection = "Codex CLI";
        Text(AnsweringPage, CodexSection, "Codex path", "Path to the codex program; a bare name is found on PATH.", "codexCli.executablePath",
            configuration => configuration.CodexCli.ExecutablePath, (configuration, value) => configuration.CodexCli.ExecutablePath = value);
        Text(AnsweringPage, CodexSection, "Codex model", "The Codex model; empty lets Codex pick its own default.", "codexCli.model",
            configuration => configuration.CodexCli.Model, (configuration, value) => configuration.CodexCli.Model = NullWhenEmpty(value));
        Text(AnsweringPage, CodexSection, "Codex effort", "Codex's reasoning effort, e.g. low; low cuts most of its thinking time.",
            "codexCli.reasoningEffort", configuration => configuration.CodexCli.ReasoningEffort,
            (configuration, value) => configuration.CodexCli.ReasoningEffort = NullWhenEmpty(value));
        Toggle(AnsweringPage, CodexSection, "Codex web search", "Codex's live web search for answers that need fresh facts.", "codexCli.webSearch",
            configuration => configuration.CodexCli.WebSearch, (configuration, value) => configuration.CodexCli.WebSearch = value);
        WholeNumber(AnsweringPage, CodexSection, "Codex timeout (seconds)", "How long to wait for Codex's answer.", "codexCli.responseTimeoutSeconds",
            MinimumResponseTimeoutSeconds, MaximumResponseTimeoutSeconds, configuration => configuration.CodexCli.ResponseTimeoutSeconds,
            (configuration, value) => configuration.CodexCli.ResponseTimeoutSeconds = value);

        const string ApiSection = "API endpoint";
        Text(AnsweringPage, ApiSection, "API URL", "The API's base URL, usually ending in /v1. Screenshots are sent here, so use a server you trust.",
            "apiEndpoint.baseUrl", configuration => configuration.ApiEndpoint.BaseUrl, (configuration, value) => configuration.ApiEndpoint.BaseUrl = value);
        PickerChoice(AnsweringPage, ApiSection, "API format", "Claude: the Messages API with x-api-key. OpenAI: chat completions with a Bearer key.",
            "apiEndpoint.apiFormat", BackendRoutingPickerRows.All[4]);
        Text(AnsweringPage, ApiSection, "API model", "The model name; it must accept images. Empty lets llama-server and LM Studio use the loaded model.",
            "apiEndpoint.model", configuration => configuration.ApiEndpoint.Model, (configuration, value) => configuration.ApiEndpoint.Model = value);
        Key(AnsweringPage, ApiSection, new ClickyConfiguration().ApiKeySlots()[0]);
        WholeNumber(AnsweringPage, ApiSection, "API timeout (seconds)", "How long to wait for the API's answer.", "apiEndpoint.responseTimeoutSeconds",
            MinimumResponseTimeoutSeconds, MaximumResponseTimeoutSeconds, configuration => configuration.ApiEndpoint.ResponseTimeoutSeconds,
            (configuration, value) => configuration.ApiEndpoint.ResponseTimeoutSeconds = value);
        WholeNumber(AnsweringPage, ApiSection, "API max tokens", "The longest reply the model may write, in tokens.", "apiEndpoint.maxTokens",
            ApiEndpointSettings.MinimumMaxTokens, ApiEndpointSettings.MaximumMaxTokens, configuration => configuration.ApiEndpoint.MaxTokens,
            (configuration, value) => configuration.ApiEndpoint.MaxTokens = value);

        // ---- Voice ----
        const string Hearing = "Hearing";
        Choice(VoicePage, Hearing, "Speech to text", "Foundry Local transcribes while you hold the keys, with Whisper as its fallback.",
            "voice.speechToText", [new("Foundry Local", SpeechToTextProviderKind.FoundryLocal), new("Whisper", SpeechToTextProviderKind.WhisperLocal)],
            configuration => configuration.Voice.SpeechToText, (configuration, value) => configuration.Voice.SpeechToText = (SpeechToTextProviderKind)value!);
        Choice(VoicePage, Hearing, "Question speech service", "What hears a held-key question: the model on this PC, or a service " +
            "(the audio then leaves this PC). API is the transcription API on the Dictation page; the others use their key from API keys.",
            "voice.speechService",
            [
                new("This PC", ""), new("API", DictationSettings.ApiSpeechModel),
                .. DictationSettings.LiveServiceSpeechModels.Select(service => new SettingChoice(MeetingTranscriptionSettings.DisplayName(service), service))
            ],
            configuration => new DictationSettings { SpeechModel = configuration.Voice.SpeechService }.GetSpeechModel() is var speechModel
                && speechModel == DictationSettings.NemotronSpeechModel ? "" : speechModel,
            (configuration, value) => configuration.Voice.SpeechService = (string)value!);
        Text(VoicePage, Hearing, "Whisper model", "Whisper model name, downloaded on first use, e.g. base.en or small.en.", "voice.whisperModel",
            configuration => configuration.Voice.WhisperModel, (configuration, value) => configuration.Voice.WhisperModel = value);
        WholeNumber(VoicePage, Hearing, "Tap length (ms)", "A press shorter than this is a tap; two quick taps listen hands-free.", "voice.tapMaxMs",
            VoiceSettings.MinimumTapMs, VoiceSettings.MaximumTapMaxMs, configuration => configuration.Voice.TapMaxMs,
            (configuration, value) => configuration.Voice.TapMaxMs = value);
        WholeNumber(VoicePage, Hearing, "Double-tap gap (ms)", "The second tap must come within this long of the first.", "voice.doubleTapGapMs",
            VoiceSettings.MinimumTapMs, VoiceSettings.MaximumDoubleTapGapMs, configuration => configuration.Voice.DoubleTapGapMs,
            (configuration, value) => configuration.Voice.DoubleTapGapMs = value);

        const string Speaking = "Speaking";
        if (Voice.WoofSpeaker.IsAvailableInThisBuild) // A build without Woof has only Kokoro: no engine to pick, no licence.
        {
            Choice(VoicePage, Speaking, "Voice engine", "Kokoro, or Woof Juno (Voice by Underdog Woof): non-commercial licence, so a company " +
                "or paid use needs your own licence from Underdog. Picking it asks you to accept that, then sets it up.", "voice.voiceEngine",
                [new("Kokoro", TextToSpeechEngineKind.Kokoro), new("Woof Juno", TextToSpeechEngineKind.WoofJuno)],
                configuration => configuration.Voice.VoiceEngine, (configuration, value) => configuration.Voice.VoiceEngine = (TextToSpeechEngineKind)value!);
            Toggle(VoicePage, Speaking, "Woof Juno licence accepted", "You accepted the Underdog Non-Commercial License 1.0 for Woof Juno. " +
                "Turning it off stops Pointling using Woof until you accept again.", "voice.woofLicenseAccepted",
                configuration => configuration.Voice.WoofLicenseAccepted, (configuration, value) => configuration.Voice.WoofLicenseAccepted = value);
        }
        Choice(VoicePage, Speaking, "Voice service", "Who speaks the replies: the voice on this PC, or a service with its key from API keys. " +
            "Each reply's text then goes to that service and is billed by it; Kokoro speaks when it fails.", "voice.voiceService",
            [new("This PC", ""), .. VoiceSettings.VoiceServices.Select(service => new SettingChoice(MeetingTranscriptionSettings.DisplayName(service), service))],
            configuration => configuration.Voice.GetVoiceService(), (configuration, value) => configuration.Voice.VoiceService = (string)value!);
        Text(VoicePage, Speaking, "Service voice", "The service's voice: an ElevenLabs voice ID, or an OpenAI voice name like alloy. Empty uses its default.",
            "voice.serviceVoice", configuration => configuration.Voice.ServiceVoice, (configuration, value) => configuration.Voice.ServiceVoice = value);
        Text(VoicePage, Speaking, "Service voice model", "The service's voice model, e.g. eleven_flash_v2_5, aura-2-thalia-en or gpt-4o-mini-tts. Empty uses its default.",
            "voice.serviceVoiceModel", configuration => configuration.Voice.ServiceVoiceModel, (configuration, value) => configuration.Voice.ServiceVoiceModel = value);
        Choice(VoicePage, Speaking, "Kokoro voice", "The voice Pointling speaks with, from the voices folder.", "voice.kokoroVoice",
            kokoroVoiceNames.Select(voiceName => new SettingChoice(voiceName, voiceName)).ToArray(),
            configuration => configuration.Voice.KokoroVoice, (configuration, value) => configuration.Voice.KokoroVoice = (string)value!);
        DecimalNumber(VoicePage, Speaking, "Speaking speed", "Kokoro's speaking rate; 1.0 is the model's own.", "voice.kokoroSpeed",
            VoiceSettings.MinimumKokoroSpeed, VoiceSettings.MaximumKokoroSpeed, configuration => configuration.Voice.KokoroSpeed,
            (configuration, value) => configuration.Voice.KokoroSpeed = value);
        Choice(VoicePage, Speaking, "First chunk", "How the reply's first spoken line is cut into the chunk you wait for.", "voice.kokoroFirstChunk",
            Enum.GetValues<KokoroFirstChunk>().Select(firstChunk => new SettingChoice(firstChunk.ToString(), firstChunk)).ToArray(),
            configuration => configuration.Voice.KokoroFirstChunk, (configuration, value) => configuration.Voice.KokoroFirstChunk = (KokoroFirstChunk)value!);
        Toggle(VoicePage, Speaking, "Kokoro spinning", "Lets Kokoro's threads spin-wait; off is faster when other programs are busy. " +
            "Applies at the next launch.", "voice.kokoroSpinning", configuration => configuration.Voice.KokoroSpinning,
            (configuration, value) => configuration.Voice.KokoroSpinning = value);
        DecimalNumber(VoicePage, Speaking, "Waiting phrase delay (seconds)", "Seconds before a slow answer hears \"one moment.\"; 0 turns waiting phrases off.",
            "voice.waitingPhraseDelaySeconds", 0, MaximumWaitingPhraseDelaySeconds, configuration => configuration.Voice.WaitingPhraseDelaySeconds,
            (configuration, value) => configuration.Voice.WaitingPhraseDelaySeconds = value);

        // ---- Dictation ----
        const string Notepad = "Notepad";
        Text(DictationPage, Notepad, "Dictation shortcut", "Opens the dictation notepad; pressed again, types the note into your app. Empty turns it off.",
            "dictation.shortcut", configuration => configuration.Dictation.Shortcut, (configuration, value) => configuration.Dictation.Shortcut = value,
            SettingKind.Shortcut, ValidateDictationShortcut);
        PickerChoice(DictationPage, Notepad, "Dictation model", "What hears the dictation: Nemotron live on this PC, or the transcription API below.",
            "dictation.speechModel", BackendRoutingPickerRows.DictationModel, _ => DictationApiNote);
        Toggle(DictationPage, Notepad, "Polish", "Corrects each spoken phrase with a local model; off keeps the free rule cleanup only.",
            "dictation.polish", configuration => configuration.Dictation.Polish, (configuration, value) => configuration.Dictation.Polish = value);
        Choice(DictationPage, Notepad, "Polish model", "The correction model on this PC; it downloads at your first dictation.", "dictation.polishModel",
            [
                new SettingChoice("Best quality (default; needs a graphics card)", DictationSettings.BestPolishModel),
                new SettingChoice("Lighter (PC without a graphics card)", DictationSettings.LightPolishModel)
            ],
            configuration => configuration.Dictation.GetPolishModel(), (configuration, value) => configuration.Dictation.PolishModel = (string)value!);
        DecimalNumber(DictationPage, Notepad, "Pause before polish (seconds)", "A pause this long ends a phrase, which is then corrected.",
            "dictation.pauseBeforePolishSeconds", DictationSettings.MinimumPauseBeforePolishSeconds, DictationSettings.MaximumPauseBeforePolishSeconds,
            configuration => configuration.Dictation.PauseBeforePolishSeconds, (configuration, value) => configuration.Dictation.PauseBeforePolishSeconds = value);

        const string DictationApi = "Transcription API";
        Text(DictationPage, DictationApi, "API URL", "An OpenAI-compatible transcription API; https:// unless the server is on this PC.",
            "dictation.api.baseUrl", configuration => configuration.Dictation.Api.BaseUrl, (configuration, value) => configuration.Dictation.Api.BaseUrl = value);
        Text(DictationPage, DictationApi, "API model", "E.g. gpt-4o-mini-transcribe or whisper-1; empty for servers with one model.",
            "dictation.api.model", configuration => configuration.Dictation.Api.Model, (configuration, value) => configuration.Dictation.Api.Model = value);
        Key(DictationPage, DictationApi, new ClickyConfiguration().ApiKeySlots()[1]);
        Text(DictationPage, DictationApi, "Language", "The spoken language as an ISO code (en), or empty to let the API detect it.",
            "dictation.api.language", configuration => configuration.Dictation.Api.Language, (configuration, value) => configuration.Dictation.Api.Language = value);
        Text(DictationPage, DictationApi, "Prompt", "Words to expect (names, jargon), sent as the API's prompt.", "dictation.api.prompt",
            configuration => configuration.Dictation.Api.Prompt, (configuration, value) => configuration.Dictation.Api.Prompt = value);
        WholeNumber(DictationPage, DictationApi, "API timeout (seconds)", "How long to wait for the transcription.", "dictation.api.timeoutSeconds",
            DictationApiSettings.MinimumTimeoutSeconds, DictationApiSettings.MaximumTimeoutSeconds, configuration => configuration.Dictation.Api.TimeoutSeconds,
            (configuration, value) => configuration.Dictation.Api.TimeoutSeconds = value);

        // ---- Meetings ----
        const string Service = "Transcription service";
        PickerChoice(MeetingsPage, Service, "Service", "What hears the meeting. A change applies from the next meeting.",
            "meeting.transcription.provider", BackendRoutingPickerRows.MeetingTranscription,
            configuration => MeetingPriceNote(configuration.Meeting.Transcription.GetProvider()));
        foreach (string provider in MeetingTranscriptionSettings.Providers.Skip(1))
        {
            string serviceJsonPath = "meeting.transcription." + ClickyConfiguration.ServicePropertyName(provider);
            bool IsSelectedService(ClickyConfiguration configuration) => configuration.Meeting.Transcription.GetProvider() == provider;
            Key(MeetingsPage, Service, new ClickyConfiguration().ApiKeySlots().Single(slot => slot.SettingName == serviceJsonPath + ".apiKey"),
                IsSelectedService);
            Text(MeetingsPage, Service, "Model", "The service's model name.", serviceJsonPath + ".model",
                configuration => configuration.Meeting.Transcription.GetService(provider)!.Model,
                (configuration, value) => configuration.Meeting.Transcription.GetService(provider)!.Model = value, isShown: IsSelectedService);
            Text(MeetingsPage, Service, "Address", "The service's address; https:// unless the server is on this PC.", serviceJsonPath + ".baseUrl",
                configuration => configuration.Meeting.Transcription.GetService(provider)!.BaseUrl,
                (configuration, value) => configuration.Meeting.Transcription.GetService(provider)!.BaseUrl = value, isShown: IsSelectedService);
        }
        Text(MeetingsPage, Service, "Language", "The spoken language as an ISO code (en), or empty to let the service detect it.",
            "meeting.transcription.language", configuration => configuration.Meeting.Transcription.Language,
            (configuration, value) => configuration.Meeting.Transcription.Language = value);

        const string Devices = "Devices";
        void DeviceChoice(MeetingChannel channel, string label, string help, string jsonPath) =>
            Choice(MeetingsPage, Devices, label, help, jsonPath,
                [new SettingChoice(MeetingAudioDevices.DefaultLabel, null),
                 .. (meetingDevices ?? []).Where(option => option.Channel == channel && option.DeviceId is not null).Select(option => new SettingChoice(option.Label, option.DeviceId))],
                configuration => MeetingAudioDevices.Chosen(configuration.Meeting, channel),
                (configuration, value) => MeetingAudioDevices.Choose(configuration.Meeting, new MeetingDeviceOption(channel, (string?)value, "", true)));
        DeviceChoice(MeetingChannel.Me, "Microphone", "The microphone heard as you. The panel's Devices button changes it during a meeting.",
            "meeting.microphoneDevice");
        DeviceChoice(MeetingChannel.Them, "Call plays on", "The output the call is heard from. The device a meeting app plays on is heard too.",
            "meeting.outputDevice");

        const string Notes = "Notes and answers";
        Text(MeetingsPage, Notes, "Meeting notes shortcut", "Starts meeting notes from any app; pressed again, stops and saves them. Empty turns it off.",
            "meeting.shortcut", configuration => configuration.Meeting.Shortcut, (configuration, value) => configuration.Meeting.Shortcut = value,
            SettingKind.Shortcut, ValidateDictationShortcut);
        Toggle(MeetingsPage, Notes, "Offer notes when a call starts", "When Teams, Zoom, Slack, Discord, Webex, WhatsApp or a Meet call in " +
            "your browser starts using the microphone, Pointling asks whether to take notes. Only the app's name is read.", "meeting.autoDetect",
            configuration => configuration.Meeting.AutoDetect, (configuration, value) => configuration.Meeting.AutoDetect = value);
        Text(MeetingsPage, Notes, "Never offer for", "Apps you said never to ask about, separated by commas. Remove one to be asked again.",
            "meeting.ignoredApps", configuration => string.Join(", ", configuration.Meeting.IgnoredApps),
            (configuration, value) => configuration.Meeting.IgnoredApps = [.. value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]);
        Toggle(MeetingsPage, Notes, "Suggest answers", "Suggest an answer by itself when someone on the call finishes a question.", "meeting.autoAnswer",
            configuration => configuration.Meeting.AutoAnswer, (configuration, value) => configuration.Meeting.AutoAnswer = value);
        Toggle(MeetingsPage, Notes, "Read names from the meeting window", "Screenshots of the meeting app's window only, read by Claude a few " +
            "times a call, so the notes use people's names and know how many are on the call. Nothing else on your screen is read, and " +
            "no screenshot is kept.", "meeting.readNames", configuration => configuration.Meeting.ReadNames,
            (configuration, value) => configuration.Meeting.ReadNames = value);
        Text(MeetingsPage, Notes, "Notes model", "The Claude model that writes the summary and action items after the call.", "meeting.notesModel",
            configuration => configuration.Meeting.NotesModel, (configuration, value) => configuration.Meeting.NotesModel = value);
        Text(MeetingsPage, Notes, "Meetings folder", "Where the notes go, with a docs folder inside for what a meeting should know. Empty: a " +
            "meetings folder beside the models folder.", "meeting.folder", configuration => configuration.Meeting.Folder,
            (configuration, value) => configuration.Meeting.Folder = NullWhenEmpty(value), SettingKind.Folder);

        // ---- Screen and overlay ----
        const string Reading = "What is read";
        Toggle(ScreenPage, Reading, "Read the browser page", "When a browser is in front, read the page's address and text for the answer.",
            "readBrowserPage", configuration => configuration.ReadBrowserPage, (configuration, value) => configuration.ReadBrowserPage = value);
        Toggle(ScreenPage, Reading, "Read screen text", "Read the text in each screenshot with Windows OCR and send it with the picture.",
            "readScreenText", configuration => configuration.ReadScreenText, (configuration, value) => configuration.ReadScreenText = value);
        Toggle(ScreenPage, Reading, "Read control outline", "Read the front window's controls so Pointling points at them exactly.",
            "readControlOutline", configuration => configuration.ReadControlOutline, (configuration, value) => configuration.ReadControlOutline = value);
        WholeNumber(ScreenPage, Reading, "Screenshot size (pixels)", "Longest side of each screenshot; bigger is sharper but slower and costlier.",
            "screen.maxDimension", ScreenSettings.MinimumMaxDimension, ScreenSettings.MaximumMaxDimension,
            configuration => configuration.Screen.MaxDimension, (configuration, value) => configuration.Screen.MaxDimension = value);
        DecimalNumber(ScreenPage, Reading, "JPEG quality", "Quality of each screenshot.", "screen.jpegQuality",
            ScreenSettings.MinimumJpegQuality, ScreenSettings.MaximumJpegQuality,
            configuration => configuration.Screen.JpegQuality, (configuration, value) => configuration.Screen.JpegQuality = value);
        WholeNumber(ScreenPage, Reading, "Text cap (characters)", "Most characters of screen text and of a browser page sent with a question.",
            "screen.maxTextChars", ScreenSettings.MinimumMaxTextChars, ScreenSettings.MaximumMaxTextChars,
            configuration => configuration.Screen.MaxTextChars, (configuration, value) => configuration.Screen.MaxTextChars = value);

        const string Overlay = "Bubbles and drawings";
        DecimalNumber(ScreenPage, Overlay, "Pointing bubble (seconds)", "How long the pointing bubble stays after it is typed out.",
            "overlay.bubbleHoldSeconds", OverlaySettings.MinimumBubbleHoldSeconds, OverlaySettings.MaximumBubbleHoldSeconds,
            configuration => configuration.Overlay.BubbleHoldSeconds, (configuration, value) => configuration.Overlay.BubbleHoldSeconds = value);
        DecimalNumber(ScreenPage, Overlay, "Reply bubble (seconds)", "How long the reply bubble stays after the reply has finished.",
            "overlay.answerBubbleHoldSeconds", OverlaySettings.MinimumAnswerBubbleHoldSeconds, OverlaySettings.MaximumAnswerBubbleHoldSeconds,
            configuration => configuration.Overlay.AnswerBubbleHoldSeconds, (configuration, value) => configuration.Overlay.AnswerBubbleHoldSeconds = value);
        DecimalNumber(ScreenPage, Overlay, "Drawing time (seconds)", "How long rings, arrows and highlights stay; a walkthrough step waits as long.",
            "overlay.drawingSeconds", OverlaySettings.MinimumDrawingSeconds, OverlaySettings.MaximumDrawingSeconds,
            configuration => configuration.Overlay.DrawingSeconds, (configuration, value) => configuration.Overlay.DrawingSeconds = value);

        // ---- History and privacy ----
        const string HistorySection = "Conversation history";
        Toggle(HistoryPage, HistorySection, "Keep history", "Save each question and answer, encrypted for your Windows account; off keeps only this run's.",
            "history.keep", configuration => configuration.History.Keep, (configuration, value) => configuration.History.Keep = value);
        Toggle(HistoryPage, HistorySection, "Open by hovering", "Resting the pointer at the top centre of the main screen opens the history.",
            "history.hoverReveal", configuration => configuration.History.HoverReveal, (configuration, value) => configuration.History.HoverReveal = value);
        DecimalNumber(HistoryPage, HistorySection, "Reveal after (seconds)", "How long the pointer must rest at the top centre first.",
            "history.revealSeconds", HistorySettings.MinimumRevealSeconds, HistorySettings.MaximumRevealOrHideSeconds,
            configuration => configuration.History.RevealSeconds, (configuration, value) => configuration.History.RevealSeconds = value);
        DecimalNumber(HistoryPage, HistorySection, "Hide after (seconds)", "How long the history stays open after the pointer leaves it.",
            "history.hideSeconds", HistorySettings.MinimumHideSeconds, HistorySettings.MaximumRevealOrHideSeconds,
            configuration => configuration.History.HideSeconds, (configuration, value) => configuration.History.HideSeconds = value);
        WholeNumber(HistoryPage, HistorySection, "Keep for (days)", "Saved conversations older than this are deleted when Pointling starts; 0 keeps them all.",
            "history.retentionDays", 0, MaximumRetentionDays, configuration => configuration.History.RetentionDays,
            (configuration, value) => configuration.History.RetentionDays = value);

        const string Logs = "Logs and recordings";
        Toggle(HistoryPage, Logs, "Log conversation text", "Writes transcripts, replies and notes to Pointling's log for debugging; off logs timings only.",
            "logText", configuration => configuration.LogText, (configuration, value) => configuration.LogText = value);
        Toggle(HistoryPage, Logs, "Save turns", "Keep every turn (screenshots, context, reply, timing) for the bench, until the date below.",
            "saveTurns", configuration => configuration.SaveTurns, (configuration, value) => configuration.SaveTurns = value);
        settings.Add(new(HistoryPage, Logs, "Save turns until", "Set saveTurnsUntil in the config file; with no end date nothing is recorded.",
            SettingKind.ReadOnly, "saveTurnsUntil", configuration => configuration.SaveTurnsUntil,
            (configuration, value) => configuration.SaveTurnsUntil = (DateTime?)value));

        // ---- Agents ----
        const string Jobs = "Background jobs";
        Choice(AgentsPage, Jobs, "Agent backend", "Which CLI runs background jobs.", "agents.backend", backendChoices[..2],
            configuration => configuration.Agents.Backend, (configuration, value) => configuration.Agents.Backend = (ChatBackendKind)value!);
        Text(AgentsPage, Jobs, "Agent model", "The model for jobs; empty uses the backend's own setting.", "agents.model",
            configuration => configuration.Agents.Model, (configuration, value) => configuration.Agents.Model = NullWhenEmpty(value));
        Text(AgentsPage, Jobs, "Jobs folder", "Each job gets a folder in here; environment variables are expanded.", "agents.jobsFolder",
            configuration => configuration.Agents.JobsFolder, (configuration, value) => configuration.Agents.JobsFolder = value, SettingKind.Folder);

        // ---- API keys ----
        foreach (ApiKeySlot slot in new ClickyConfiguration().ApiKeySlots()) Key(ApiKeysPage, "Saved keys", slot);

        return settings;
    }
}
