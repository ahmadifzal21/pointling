namespace Clicky.Windows.Configuration;

/// <summary>
/// The AI backends Clicky can send a request to. Serialized in clicky.config.json as
/// kebab-case: "claude-code-cli", "codex-cli", "api-endpoint".
/// </summary>
public enum ChatBackendKind
{
    /// Shells out to `claude -p` using the user's existing Claude Code login.
    ClaudeCodeCli,

    /// Shells out to `codex exec -i screenshot.jpg` using the user's existing Codex login.
    CodexCli,

    /// A model behind an API the user points Clicky at, local or paid, in the OpenAI or Claude (Anthropic) format.
    ApiEndpoint
}

/// <summary>
/// The kinds of request Clicky makes. Each one is routed to a backend independently.
/// </summary>
public enum CompanionJobKind
{
    /// The push-to-talk voice reply: spoken text plus an inline [POINT] tag.
    Answer
}

/// <summary>Speech-to-text engines. Serialized as "foundry-local" / "whisper-local".</summary>
public enum SpeechToTextProviderKind
{
    WhisperLocal,

    /// <summary>
    /// Foundry Local's live model (Nemotron Speech Streaming 0.6B, on the CPU), transcribing while the shortcut is held, with
    /// local Whisper as the fallback (E10 T10.8).
    /// </summary>
    FoundryLocal
}

/// <summary>Text-to-speech engines. Serialized as "kokoro" / "woof-juno".</summary>
public enum TextToSpeechEngineKind
{
    /// <summary>Kokoro-82M in-process (the default).</summary>
    Kokoro,

    /// <summary>
    /// Underdog Woof's Juno voice, run by a Python helper that Clicky sets up when it is picked (Python only if the PC has none,
    /// numpy and Woof in Clicky's models folder). Underdog Non-Commercial License: commercial use needs the user's own licence.
    /// </summary>
    WoofJuno
}

/// <summary>
/// Root of clicky.config.json. Every property has a default, so a partial or
/// empty file still produces a complete configuration.
/// </summary>
public sealed class ClickyConfiguration
{
    public JobBackendRouting JobRouting { get; set; } = new();

    public ClaudeCodeCliBackendSettings ClaudeCodeCli { get; set; } = new();

    public CodexCliBackendSettings CodexCli { get; set; } = new();

    public ApiEndpointSettings ApiEndpoint { get; set; } = new();

    public VoiceSettings Voice { get; set; } = new();

    /// <summary>The dictation notepad (E12).</summary>
    public DictationSettings Dictation { get; set; } = new();

    /// <summary>Background jobs a reply can start with agent() (E11 T11.27).</summary>
    public AgentSettings Agents { get; set; } = new();

    /// <summary>The conversation history peek at the top of the screen.</summary>
    public HistorySettings History { get; set; } = new();

    /// <summary>Meeting notes: transcribes a call from this PC's microphone and sound output, suggests answers, writes notes.</summary>
    public MeetingSettings Meeting { get; set; } = new();

    /// <summary>How long the blue cursor's bubbles and drawings stay on screen.</summary>
    public OverlaySettings Overlay { get; set; } = new();

    /// <summary>How much of the screen is sent to the model: screenshot size and quality, and how much text is read.</summary>
    public ScreenSettings Screen { get; set; } = new();

    /// <summary>How much of the conversation is sent with each question.</summary>
    public AiSettings Ai { get; set; } = new();

    /// <summary>
    /// Push-to-talk shortcut held down to talk, e.g. "ctrl+alt" (the Windows equivalent of the
    /// Mac's control+option). Modifier-only combinations are allowed.
    /// </summary>
    public string PushToTalkShortcut { get; set; } = Input.PushToTalkShortcut.DefaultShortcutText;

    /// <summary>
    /// Mirrors the Mac "Show Clicky" toggle. When false the cursor only appears while
    /// a push-to-talk interaction is in progress (transient cursor mode).
    /// </summary>
    public bool IsClickyCursorAlwaysVisible { get; set; } = true;

    /// <summary>When a browser is in front, read the page's address and text for the answer (E11 T11.26). Sent to the model only.</summary>
    public bool ReadBrowserPage { get; set; } = true;

    /// <summary>Read the text in each screenshot with Windows OCR and send it with the picture (SN-1). Sent to the model only.</summary>
    public bool ReadScreenText { get; set; } = true;

    /// <summary>Keep every turn (screenshots, context, reply, timing) under %LOCALAPPDATA%\Clicky\turns for the bench (E11 T11.28).</summary>
    public bool SaveTurns { get; set; }

    /// <summary>
    /// Writes conversation text to Clicky's log, for debugging: transcripts, replies, dictated phrases and notes, forgotten
    /// facts. Off by default: the log then holds timings, lengths and call names only. Replaces <c>dictation.logText</c>.
    /// </summary>
    public bool LogText { get; set; }

    /// <summary>
    /// saveTurns records only until this local date and time (e.g. "2026-12-12"), so a trial can't be left recording by mistake.
    /// With no end date nothing is recorded.
    /// </summary>
    public DateTime? SaveTurnsUntil { get; set; }

    /// <summary>
    /// "Start with Windows" (a per-user Run registry value). On start the app sets this from the registry, which is the
    /// truth; changing it here (panel, tray or the file) writes or removes the registry value.
    /// </summary>
    public bool StartWithWindows { get; set; }

    /// <summary>
    /// Folder the voice and routing models are downloaded to and loaded from, e.g. "D:\\ClickyData\\models". Null or empty uses
    /// %LOCALAPPDATA%\Clicky\models. Read at start-up, so a change takes effect after restarting Clicky; move the files yourself.
    /// </summary>
    public string? ModelsFolder { get; set; }

    /// <summary>Read the foreground window's usable controls for this turn's exact pointing references.</summary>
    public bool ReadControlOutline { get; set; } = true;

    /// <summary>Every API key in the file, so encryption, Settings and the tray all handle the same list.</summary>
    public IReadOnlyList<ApiKeySlot> ApiKeySlots()
    {
        MeetingTranscriptionSettings meeting = Meeting.Transcription;
        return
        [
            new("apiEndpoint.apiKey", "Answering API", () => ApiEndpoint.ApiKey, key => ApiEndpoint.ApiKey = key),
            new("dictation.api.apiKey", "Dictation API", () => Dictation.Api.ApiKey, key => Dictation.Api.ApiKey = key),
            .. MeetingTranscriptionSettings.Providers.Where(provider => provider != MeetingTranscriptionSettings.LocalProvider).Select(provider =>
                new ApiKeySlot($"meeting.transcription.{ServicePropertyName(provider)}.apiKey",
                    $"Meetings: {MeetingTranscriptionSettings.DisplayName(provider)}",
                    () => meeting.GetService(provider)!.ApiKey, key => meeting.GetService(provider)!.ApiKey = key))
        ];
    }

    /// <summary>
    /// The service doing <paramref name="job"/>, by its <c>meeting.transcription</c> name, or "" when this PC does it. One
    /// place that reads the four settings a service can be switched on in.
    /// </summary>
    public string GetServiceFor(ServiceJob job)
    {
        static string FromSpeechModel(string speechModel) => speechModel switch
        {
            DictationSettings.NemotronSpeechModel => "",
            DictationSettings.ApiSpeechModel => MeetingTranscriptionSettings.OpenAiCompatibleProvider,
            _ => speechModel
        };
        return job switch
        {
            ServiceJob.Questions => FromSpeechModel(new DictationSettings { SpeechModel = Voice.SpeechService ?? "" }.GetSpeechModel()),
            ServiceJob.Dictation => FromSpeechModel(Dictation.GetSpeechModel()),
            ServiceJob.Meetings => Meeting.Transcription.GetProvider() is var provider && provider == MeetingTranscriptionSettings.LocalProvider ? "" : provider,
            _ => Voice.GetVoiceService()
        };
    }

    /// <summary>Hands <paramref name="job"/> to a service ("" gives it back to this PC).</summary>
    public void SetServiceFor(ServiceJob job, string provider)
    {
        string speechModel = provider == MeetingTranscriptionSettings.OpenAiCompatibleProvider ? DictationSettings.ApiSpeechModel : provider;
        switch (job)
        {
            case ServiceJob.Questions: Voice.SpeechService = speechModel; break;
            case ServiceJob.Dictation: Dictation.SpeechModel = speechModel.Length > 0 ? speechModel : DictationSettings.NemotronSpeechModel; break;
            case ServiceJob.Meetings: Meeting.Transcription.Provider = provider.Length > 0 ? provider : MeetingTranscriptionSettings.LocalProvider; break;
            default: Voice.VoiceService = provider; break;
        }
    }

    /// <summary>
    /// One custom API instead of two: a transcription API set up for dictation before (<c>dictation.api</c>) moves to
    /// <c>meeting.transcription.openAiCompatible</c>. Language, prompt and timeout stay. When the custom API already has its own
    /// key, nothing moves and the old values are left in the file.
    /// </summary>
    public void MergeDictationApiIntoCustomApi()
    {
        DictationApiSettings old = Dictation.Api;
        MeetingServiceSettings custom = Meeting.Transcription.OpenAiCompatible;
        if (string.IsNullOrWhiteSpace(old.BaseUrl) || custom.HasKey) return;
        (custom.BaseUrl, custom.Model, custom.ApiKey) = (old.BaseUrl, old.Model, old.ApiKey);
        (old.BaseUrl, old.Model, old.ApiKey) = ("", "", "");
    }

    internal static string ServicePropertyName(string provider) => provider switch
    {
        MeetingTranscriptionSettings.DeepgramProvider => "deepgram",
        MeetingTranscriptionSettings.AssemblyAiProvider => "assemblyAi",
        MeetingTranscriptionSettings.ElevenLabsProvider => "elevenLabs",
        MeetingTranscriptionSettings.OpenAiCompatibleProvider => "openAiCompatible",
        _ => "geminiCompatible"
    };
}

/// <summary>What a paid service can do for Pointling: hear held-key questions, dictation or meetings, or speak the replies.</summary>
public enum ServiceJob
{
    Questions,
    Dictation,
    Meetings,
    Voice
}

/// <summary>One API key in the config: its JSON path (for messages), a title for Settings, and how to read and write it.</summary>
public sealed record ApiKeySlot(string SettingName, string Title, Func<string> Get, Action<string> Set);

/// <summary>Which backend handles each job, plus the backend to try if that one fails.</summary>
public sealed class JobBackendRouting
{
    public ChatBackendKind Answer { get; set; } = ChatBackendKind.ClaudeCodeCli;

    /// <summary>
    /// Tried once when the routed backend throws or times out. Null disables fallback.
    /// Ignored when it's the same backend that just failed.
    /// </summary>
    public ChatBackendKind? Fallback { get; set; } = null;

    /// <summary>
    /// Questions the keyword rule calls complex (why / explain / write / fix / plan…, or more than 12 words) go to this backend;
    /// the rest go to <see cref="Answer"/>. Null, or the same as Answer, sends every question to Answer (E12 T12.5).
    /// </summary>
    public ChatBackendKind? Complex { get; set; } = null;

    /// <summary>A question with more words than this counts as complex even without a keyword (1 to 200).</summary>
    public int ComplexWordCount { get; set; } = Companion.QuestionComplexityRule.LongQuestionWordCount;

    public const int MinimumComplexWordCount = 1;
    public const int MaximumComplexWordCount = 200;

    public int GetComplexWordCount() => Math.Clamp(ComplexWordCount, MinimumComplexWordCount, MaximumComplexWordCount);

    public ChatBackendKind GetBackendForJob(CompanionJobKind companionJobKind)
    {
        return companionJobKind switch
        {
            CompanionJobKind.Answer => Answer,
            _ => throw new ArgumentOutOfRangeException(nameof(companionJobKind), companionJobKind, "Unknown job kind")
        };
    }

    public void SetBackendForJob(CompanionJobKind companionJobKind, ChatBackendKind chatBackendKind)
    {
        switch (companionJobKind)
        {
            case CompanionJobKind.Answer:
                Answer = chatBackendKind;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(companionJobKind), companionJobKind, "Unknown job kind");
        }
    }
}

public sealed class ClaudeCodeCliBackendSettings
{
    /// <summary>Path to the claude executable. A bare name is resolved on PATH.</summary>
    public string ExecutablePath { get; set; } = "claude";

    /// <summary>Passed as --model. An alias like "sonnet" or "opus" tracks the latest model.</summary>
    public string? Model { get; set; } = "sonnet";

    /// <summary>Passed as --effort (low, medium, high, xhigh, max). Low: a short spoken answer with marks needs little thinking.</summary>
    public string? Effort { get; set; } = "low";

    /// <summary>
    /// Keep one Claude Code process across turns (E11 T11.18): a follow-up skips start-up and history replay, and earlier
    /// screenshots stay in its context. False starts one process per question, as before.
    /// </summary>
    public bool KeepSessionAlive { get; set; } = true;

    /// <summary>Let Claude search the web and read pages when an answer needs fresh facts (E11 T11.26). Nothing else is allowed.</summary>
    public bool WebTools { get; set; } = true;

    public int ResponseTimeoutSeconds { get; set; } = 120;

    /// <summary>A kept session idle this many minutes is replaced by a fresh one on the next question (1 to 240).</summary>
    public double SessionIdleMinutes { get; set; } = 10;

    /// <summary>A kept session past this many input tokens starts afresh; null means the backend's 60k. Meeting sessions carry a big document set.</summary>
    internal int? SessionInputTokenLimit { get; init; }

    public const double MinimumSessionIdleMinutes = 1;
    public const double MaximumSessionIdleMinutes = 240;

    public TimeSpan GetSessionIdleLimit() => TimeSpan.FromMinutes(Math.Clamp(SessionIdleMinutes, MinimumSessionIdleMinutes, MaximumSessionIdleMinutes));
}

public sealed class CodexCliBackendSettings
{
    /// <summary>Path to the codex executable. A bare name is resolved on PATH.</summary>
    public string ExecutablePath { get; set; } = "codex";

    /// <summary>
    /// Passed as --model. Null lets Codex pick its own default, which can change with a CLI update (Clicky passes
    /// --ignore-user-config, so ~/.codex/config.toml is skipped). Luna: fastest and most accurate pointer in the 2026-11-09 bench.
    /// </summary>
    public string? Model { get; set; } = "gpt-6-luna";

    /// <summary>Passed as -c model_reasoning_effort=... Low cuts most of Codex's thinking time before the first word.</summary>
    public string? ReasoningEffort { get; set; } = "low";

    /// <summary>Codex's built-in live web search (--search) for answers that need fresh facts (E11 T11.26).</summary>
    public bool WebSearch { get; set; } = true;

    public int ResponseTimeoutSeconds { get; set; } = 120;
}

public sealed class AgentSettings
{
    /// <summary>Which CLI runs background jobs: ClaudeCodeCli (files in the job folder, web search; no commands) or CodexCli.</summary>
    public ChatBackendKind Backend { get; set; } = ChatBackendKind.ClaudeCodeCli;

    /// <summary>The model for jobs; null uses the backend's own setting.</summary>
    public string? Model { get; set; }

    /// <summary>Each job gets a folder in here (environment variables are expanded).</summary>
    public string JobsFolder { get; set; } = @"%USERPROFILE%\Clicky Jobs";
}

public sealed class MeetingSettings
{
    /// <summary>
    /// Starts meeting notes from anywhere; pressed again while they run, shows their window (never stops them). It needs a
    /// non-modifier key, which Pointling swallows (Word's ctrl+alt+m comment shortcut gives way to it); "" turns it off. One equal to the dictation shortcut is off.
    /// </summary>
    public string Shortcut { get; set; } = "ctrl+alt+m";

    /// <summary>
    /// Offer to take notes when a call app starts using the microphone (Windows' list of apps using it now, plus the browser's
    /// call window for Meet and the web apps). Only the app's name is read; nothing is recorded until Start notes is pressed.
    /// </summary>
    public bool AutoDetect { get; set; } = true;

    /// <summary>Call apps never offered again ("Never for Zoom" on the offer), by the name the offer showed.</summary>
    public List<string> IgnoredApps { get; set; } = [];

    /// <summary>Suggest an answer by itself when someone on the call finishes a question (the panel can switch it off too).</summary>
    public bool AutoAnswer { get; set; } = true;

    /// <summary>The Claude model that writes the summary and action items after the call; one slow, careful pass.</summary>
    public string NotesModel { get; set; } = "opus";

    /// <summary>
    /// Where the notes files go, with a "docs" folder inside for the documents a meeting should know (previous notes, slides,
    /// PDFs, Word files). Null: a "meetings" folder beside the models folder.
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>
    /// Read who is on the call from the meeting app's window (Teams, Zoom, Meet, Webex, Slack): a screenshot of that window only,
    /// read by Claude, once two voices are heard and at 5, 15, 25, 45 and 60 minutes (and when a new voice joins), so the notes
    /// can use names and the head count. No screenshot is kept; only the names and the count are.
    /// </summary>
    public bool ReadNames { get; set; } = true;

    /// <summary>What hears the meeting: local Whisper base.en, or a paid service with your own key.</summary>
    public MeetingTranscriptionSettings Transcription { get; set; } = new();

    /// <summary>
    /// The microphone heard as "Me": a Windows sound device id, or null for the Windows default (followed when it changes). A
    /// chosen device that isn't connected is replaced by the default until it is back.
    /// </summary>
    public string? MicrophoneDevice { get; set; }

    /// <summary>
    /// The output the call plays on, heard as "Them": a Windows sound device id, or null for the default output. Either way the
    /// device a meeting app plays on is heard too when it is another one.
    /// </summary>
    public string? OutputDevice { get; set; }
}

public sealed class HistorySettings
{
    /// <summary>
    /// Save each question and answer (text only, encrypted for your Windows account) in the history folder next to the config
    /// file, so earlier conversations can be looked back at. Off keeps only this run's, in memory.
    /// </summary>
    public bool Keep { get; set; } = true;

    /// <summary>Resting the pointer at the top centre of the main screen opens the history. Off: only the tray menu opens it.</summary>
    public bool HoverReveal { get; set; } = true;

    /// <summary>How long the pointer must rest at the top centre before the history opens (0.3 to 5 seconds).</summary>
    public double RevealSeconds { get; set; } = 0.5;

    /// <summary>How long the history stays open after the pointer leaves it (0.1 to 5 seconds).</summary>
    public double HideSeconds { get; set; } = 0.5;

    /// <summary>Saved conversations older than this many days are deleted when Clicky starts; 0 keeps them all.</summary>
    public int RetentionDays { get; set; } = 30;

    public const double MinimumRevealSeconds = 0.3;
    public const double MinimumHideSeconds = 0.1;
    public const double MaximumRevealOrHideSeconds = 5;

    public TimeSpan GetRevealTime() => TimeSpan.FromSeconds(Math.Clamp(RevealSeconds, MinimumRevealSeconds, MaximumRevealOrHideSeconds));

    public TimeSpan GetHideDelay() => TimeSpan.FromSeconds(Math.Clamp(HideSeconds, MinimumHideSeconds, MaximumRevealOrHideSeconds));
}

public sealed class ApiEndpointSettings
{
    public const string OpenAiFormat = "openai";
    public const string AnthropicFormat = "anthropic";

    /// <summary>
    /// The API's base URL, usually ending in /v1: llama-server "http://127.0.0.1:8080/v1", LM Studio "http://127.0.0.1:1234/v1",
    /// Ollama "http://127.0.0.1:11434/v1", OpenRouter "https://openrouter.ai/api/v1", Anthropic "https://api.anthropic.com/v1".
    /// Screenshots are sent here, so point it only at a server you trust.
    /// </summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:8080/v1";

    /// <summary>
    /// "openai" (POST {baseUrl}/chat/completions, Bearer key) or "anthropic" (POST {baseUrl}/messages, x-api-key): the two
    /// buttons under "API format" in the panel and tray.
    /// </summary>
    public string ApiFormat { get; set; } = OpenAiFormat;

    /// <summary>
    /// The model name; empty lets llama-server and LM Studio use the loaded model. Ollama, OpenRouter, OpenAI and Anthropic need
    /// one (e.g. "qwen2.5vl:7b"). It must accept images.
    /// </summary>
    public string Model { get; set; } = "";

    /// <summary>Sent as a Bearer token (OpenAI format) or x-api-key (Claude format) when set; local servers usually need none.</summary>
    public string ApiKey { get; set; } = "";

    public int ResponseTimeoutSeconds { get; set; } = 120;

    /// <summary>The longest reply the model may write, in tokens (64 to 32000).</summary>
    public int MaxTokens { get; set; } = AI.AnthropicMessagesProtocol.MaximumResponseTokens;

    public const int MinimumMaxTokens = 64;
    public const int MaximumMaxTokens = 32000;

    public int GetMaxTokens() => Math.Clamp(MaxTokens, MinimumMaxTokens, MaximumMaxTokens);
}

public sealed class DictationSettings
{
    /// <summary>
    /// Opens the dictation notepad and starts listening; pressed again, it types the note into the app you were in (Esc or the
    /// notepad's X cancels). It needs a non-modifier key, which Clicky swallows; "" turns the shortcut off.
    /// </summary>
    public string Shortcut { get; set; } = "ctrl+alt+space";

    /// <summary>Corrects each spoken phrase with a local model; off leaves the free rule cleanup only.</summary>
    public bool Polish { get; set; } = true;

    /// <summary>
    /// The correction model: "qwen2.5-1.5b-gguf" (LLamaSharp on the GPU through Vulkan, the default: 20 of 24 phrases right,
    /// 17 exactly, 0.94 s a phrase in the 1 Dec bench) or "qwen2.5-0.5b" (Foundry Local on the CPU, for a PC without a usable
    /// graphics card: 17 of 24, 6 exactly; it often answers the phrase instead of correcting it, which the guard rejects).
    /// Another Foundry Local alias works too. It downloads at the first dictation, loads when the notepad opens and is unloaded
    /// after 2 minutes without dictation. A config written before keeps the model it names.
    /// </summary>
    public string PolishModel { get; set; } = BestPolishModel;

    public const string BestPolishModel = "qwen2.5-1.5b-gguf";
    public const string LightPolishModel = "qwen2.5-0.5b";

    /// <summary>Correction models Pointling no longer offers; a config naming one gets <see cref="BestPolishModel"/>.</summary>
    public static readonly IReadOnlyList<string> RemovedPolishModels =
        ["gemma-3-1b", "gemma-3-4b", "gemma-3-12b", "gemma-3n-e2b", "gemma-3n-e4b", "quill-0.8b", "qwen2.5-0.5b-gguf"];

    /// <summary>The trimmed <see cref="PolishModel"/>, with a removed model read as <see cref="BestPolishModel"/>.</summary>
    public string GetPolishModel()
    {
        string polishModel = PolishModel.Trim();
        return RemovedPolishModels.Contains(polishModel, StringComparer.OrdinalIgnoreCase) ? BestPolishModel : polishModel;
    }

    /// <summary>A pause this long in speaking ends a phrase, which is then corrected (0.3 to 5 seconds).</summary>
    public double PauseBeforePolishSeconds { get; set; } = 1.2;

    public const double MinimumPauseBeforePolishSeconds = 0.3;
    public const double MaximumPauseBeforePolishSeconds = 5;

    public TimeSpan GetPauseBeforePolish() =>
        TimeSpan.FromSeconds(Math.Clamp(PauseBeforePolishSeconds, MinimumPauseBeforePolishSeconds, MaximumPauseBeforePolishSeconds));

    public const string NemotronSpeechModel = "nemotron";
    public const string ApiSpeechModel = "api";

    /// <summary>The services that hear a note live, by their <c>meeting.transcription</c> names.</summary>
    public static readonly IReadOnlyList<string> LiveServiceSpeechModels =
        [MeetingTranscriptionSettings.ElevenLabsProvider, MeetingTranscriptionSettings.AssemblyAiProvider, MeetingTranscriptionSettings.DeepgramProvider];

    /// <summary>
    /// What hears the dictation: "nemotron" (the default, the same live model as push-to-talk: words appear as you speak),
    /// "api" (the transcription API in <see cref="Api"/>: the audio leaves this PC and the words appear when you stop), or
    /// "elevenlabs", "assemblyai" or "deepgram" (that service's live transcription, with its key, address and model from
    /// <c>meeting.transcription</c>: the audio leaves this PC and the words appear as you speak). Any other value (an older
    /// "parakeet" too) is Nemotron; when a service fails, Nemotron hears the note.
    /// </summary>
    public string SpeechModel { get; set; } = NemotronSpeechModel;

    /// <summary>The <see cref="SpeechModel"/> as one of the choices; anything unknown is Nemotron.</summary>
    public string GetSpeechModel()
    {
        string speechModel = SpeechModel.Trim().ToLowerInvariant();
        return speechModel == ApiSpeechModel || LiveServiceSpeechModels.Contains(speechModel) ? speechModel : NemotronSpeechModel;
    }

    public DictationApiSettings Api { get; set; } = new();
}

/// <summary>
/// An OpenAI-compatible transcription API (<c>POST {BaseUrl}/audio/transcriptions</c>), the one OpenWhispr, VoiceInk and
/// MacWhisper use for cloud and custom endpoints: OpenAI, Groq, Mistral, LocalAI, speaches and the like.
/// </summary>
public sealed class DictationApiSettings
{
    /// <summary>
    /// E.g. https://api.openai.com/v1, https://api.groq.com/openai/v1, or http://127.0.0.1:8000/v1 for a server on this PC.
    /// It must be https:// unless the server is on this PC.
    /// </summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>E.g. gpt-4o-mini-transcribe, whisper-1 or whisper-large-v3-turbo; empty for servers with one model.</summary>
    public string Model { get; set; } = "";

    /// <summary>Put it in as plain text: Clicky encrypts it for your Windows account ("dpapi:...") the next time it reads the file.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>The spoken language as an ISO code ("en"), or empty to let the API detect it.</summary>
    public string Language { get; set; } = "";

    /// <summary>Optional words to expect (names, jargon), sent as the API's prompt.</summary>
    public string Prompt { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>The range ApiDictationTranscriber clamps <see cref="TimeoutSeconds"/> to.</summary>
    public const int MinimumTimeoutSeconds = 5;
    public const int MaximumTimeoutSeconds = 600;
}

public sealed class VoiceSettings
{
    public SpeechToTextProviderKind SpeechToText { get; set; } = SpeechToTextProviderKind.FoundryLocal;

    /// <summary>Whisper GGML model name, downloaded on first use (for example "base.en", "small.en"); also Foundry's fallback.</summary>
    public string WhisperModel { get; set; } = "base.en";

    /// <summary>
    /// What hears a held-key question: "" (the default: the speech model on this PC), or a service as in
    /// <c>dictation.speechModel</c>: "api" (the transcription API in <c>dictation.api</c>), "elevenlabs", "assemblyai" or
    /// "deepgram" (with that service's key from <c>meeting.transcription</c>). The audio then leaves this PC; when the service
    /// fails, the model on this PC hears the question.
    /// </summary>
    public string SpeechService { get; set; } = "";

    /// <summary>The services that can speak the replies, by their <c>meeting.transcription</c> names.</summary>
    public static readonly IReadOnlyList<string> VoiceServices =
        [MeetingTranscriptionSettings.ElevenLabsProvider, MeetingTranscriptionSettings.DeepgramProvider, MeetingTranscriptionSettings.OpenAiCompatibleProvider];

    /// <summary>
    /// "" (the default: <see cref="VoiceEngine"/> speaks, on this PC), or "elevenlabs", "deepgram" or "openai-compatible": that
    /// service speaks the replies, with its key, address, voice and voice model from <c>meeting.transcription</c>. Each reply's text then leaves
    /// this PC and is billed by the service; when it fails, Kokoro speaks.
    /// </summary>
    public string VoiceService { get; set; } = "";

    /// <summary>The <see cref="VoiceService"/> as one of <see cref="VoiceServices"/>, or "" for the voice on this PC.</summary>
    public string GetVoiceService()
    {
        string service = (VoiceService ?? "").Trim().ToLowerInvariant();
        return VoiceServices.Contains(service) ? service : "";
    }

    /// <summary>Kokoro-82M (in-process, KokoroSharp, ONNX on the CPU) voice name, used unless Woof Juno speaks, e.g. "af_heart", "am_michael", "bf_emma" (the .npy files in the voices folder).</summary>
    public string KokoroVoice { get; set; } = "af_heart";

    /// <summary>Which engine speaks the replies. Kokoro unless the user picks Woof Juno (and accepts its licence).</summary>
    public TextToSpeechEngineKind VoiceEngine { get; set; } = TextToSpeechEngineKind.Kokoro;

    /// <summary>
    /// Set when the user accepted the Underdog Non-Commercial License on picking Woof Juno; until then Woof is neither set up
    /// nor used, and nothing checks for Python.
    /// </summary>
    public bool WoofLicenseAccepted { get; set; }

    /// <summary>
    /// Keeps the microphone open while Clicky runs, so every press records at once (and keeps the 0.3 s before it).
    /// Off by default: Windows shows the microphone-in-use icon the whole time, and Bluetooth headsets drop to their
    /// low-quality call mode. When off, the microphone stays open for two minutes after each question instead.
    /// </summary>
    public bool InstantListening { get; set; }

    /// <summary>
    /// Kokoro's speaking rate, for answers and waiting phrases alike so the voice stays the same (1.0 is the model's own; used
    /// within 0.8–1.2). Baseline 1.0: a slower default only after a listening comparison.
    /// </summary>
    public double KokoroSpeed { get; set; } = 1.0;

    /// <summary>
    /// How the reply's first spoken line is cut into its first chunk, the one the user waits for. Line, picked by ear on 13 Nov:
    /// most say lines are spoken whole, so no word ends up said as a sentence end ("words", the old cut, is the rollback).
    /// </summary>
    public KokoroFirstChunk KokoroFirstChunk { get; set; } = KokoroFirstChunk.Line;

    /// <summary>
    /// Lets ONNX Runtime's Kokoro threads spin-wait between steps (ORT's own default). Off by default: when other programs hold
    /// the cores, spinning threads stall each other and made answer chunks about 2.5× slower (#48). Kept for the on/off A/B and
    /// as the rollback; read when the model loads, so a change applies at the next launch.
    /// </summary>
    public bool KokoroSpinning { get; set; }

    /// <summary>
    /// Seconds after the key release before a voice question still waiting for its answer hears a short waiting phrase
    /// ("one moment."); 0 turns waiting phrases off.
    /// </summary>
    public double WaitingPhraseDelaySeconds { get; set; } = 2.0;

    /// <summary>A push-to-talk press shorter than this is a tap (two quick taps listen hands-free); longer is a hold (100 to 1000 ms).</summary>
    public int TapMaxMs { get; set; } = 400;

    /// <summary>The second tap of a double-tap must come within this long of the first (100 to 1500 ms).</summary>
    public int DoubleTapGapMs { get; set; } = 500;

    public const int MinimumTapMs = 100;
    public const int MaximumTapMaxMs = 1000;
    public const int MaximumDoubleTapGapMs = 1500;
    public const double MinimumKokoroSpeed = 0.8;
    public const double MaximumKokoroSpeed = 1.2;

    public TimeSpan GetTapMaximumDuration() => TimeSpan.FromMilliseconds(Math.Clamp(TapMaxMs, MinimumTapMs, MaximumTapMaxMs));

    public TimeSpan GetDoubleTapMaximumGap() => TimeSpan.FromMilliseconds(Math.Clamp(DoubleTapGapMs, MinimumTapMs, MaximumDoubleTapGapMs));

    public float GetKokoroSpeed() => (float)Math.Clamp(KokoroSpeed, MinimumKokoroSpeed, MaximumKokoroSpeed);
}

public sealed class OverlaySettings
{
    /// <summary>Seconds the pointing bubble ("right here!") stays after it is typed out (0.5 to 30).</summary>
    public double BubbleHoldSeconds { get; set; } = 3.0;

    /// <summary>Seconds the reply bubble stays after the reply has finished (1 to 120).</summary>
    public double AnswerBubbleHoldSeconds { get; set; } = 6.0;

    /// <summary>Seconds a drawing (rings, arrows, highlights) stays on screen; a walkthrough step waits as long (3 to 600).</summary>
    public double DrawingSeconds { get; set; } = Clicky.Windows.Overlay.CursorOverlayManager.DrawingLifetimeSeconds;

    public const double MinimumBubbleHoldSeconds = 0.5;
    public const double MaximumBubbleHoldSeconds = 30;
    public const double MinimumAnswerBubbleHoldSeconds = 1;
    public const double MaximumAnswerBubbleHoldSeconds = 120;
    public const double MinimumDrawingSeconds = 3;
    public const double MaximumDrawingSeconds = 600;

    public double GetBubbleHoldSeconds() => Math.Clamp(BubbleHoldSeconds, MinimumBubbleHoldSeconds, MaximumBubbleHoldSeconds);

    public double GetAnswerBubbleHoldSeconds() => Math.Clamp(AnswerBubbleHoldSeconds, MinimumAnswerBubbleHoldSeconds, MaximumAnswerBubbleHoldSeconds);

    public double GetDrawingSeconds() => Math.Clamp(DrawingSeconds, MinimumDrawingSeconds, MaximumDrawingSeconds);
}

public sealed class ScreenSettings
{
    /// <summary>Longest side of each screenshot sent to the model, in pixels (640 to 3840). Bigger is sharper but slower and costlier.</summary>
    public int MaxDimension { get; set; } = 1280;

    /// <summary>JPEG quality of each screenshot (0.3 to 1.0).</summary>
    public double JpegQuality { get; set; } = 0.8;

    /// <summary>Most characters of screen text (OCR) and of a browser page sent with a question (500 to 50000).</summary>
    public int MaxTextChars { get; set; } = 4000;

    public const int MinimumMaxDimension = 640;
    public const int MaximumMaxDimension = 3840;
    public const double MinimumJpegQuality = 0.3;
    public const double MaximumJpegQuality = 1.0;
    public const int MinimumMaxTextChars = 500;
    public const int MaximumMaxTextChars = 50000;

    public int GetMaxDimension() => Math.Clamp(MaxDimension, MinimumMaxDimension, MaximumMaxDimension);

    public float GetJpegQuality() => (float)Math.Clamp(JpegQuality, MinimumJpegQuality, MaximumJpegQuality);

    public int GetMaxTextChars() => Math.Clamp(MaxTextChars, MinimumMaxTextChars, MaximumMaxTextChars);
}

public sealed class AiSettings
{
    /// <summary>How many earlier questions and answers are sent with each new question (0 to 50); more remembers more, but costs more.</summary>
    public int HistoryExchanges { get; set; } = 10;

    public const int MinimumHistoryExchanges = 0;
    public const int MaximumHistoryExchanges = 50;

    public int GetHistoryExchanges() => Math.Clamp(HistoryExchanges, MinimumHistoryExchanges, MaximumHistoryExchanges);
}

public enum KokoroFirstChunk
{
    /// <summary>At most 30 tokens, cut at punctuation or else at a word (the old default; it can cut inside a phrase).</summary>
    Words,

    /// <summary>The line up to its first punctuation when that is 10–45 tokens in (a whole clause), else as <see cref="Words"/>.</summary>
    Clause,

    /// <summary>
    /// As <see cref="Words"/>, but never right after a small word ("the", "to", "at", "your"...): Kokoro says a chunk's last
    /// word as a sentence end, so "open the | display" sounded like "open thuh.". The cut moves to before it.
    /// </summary>
    Phrase,

    /// <summary>The whole line in one chunk when it has at most 60 tokens (a 6–14-word say line), else as <see cref="Phrase"/>.</summary>
    Line
}
