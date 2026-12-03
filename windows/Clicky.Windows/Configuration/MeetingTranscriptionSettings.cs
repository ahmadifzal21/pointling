namespace Clicky.Windows.Configuration;

/// <summary>
/// What hears a meeting: a local speech model (free, nothing leaves this PC; whisper.cpp base.en by default) or a paid service
/// with the user's own key. With a service, both the microphone and the call audio are sent to it; the local model still runs
/// and fills in when the service can't be reached. A change applies from the next meeting; the meeting panel's source line
/// switches the running one.
/// </summary>
// Populate: a service written with only its key ({"deepgram": {"apiKey": "..."}}) keeps that service's default URL and model.
[System.Text.Json.Serialization.JsonObjectCreationHandling(System.Text.Json.Serialization.JsonObjectCreationHandling.Populate)]
public sealed class MeetingTranscriptionSettings
{
    public const string LocalProvider = "local";
    public const string DeepgramProvider = "deepgram";
    public const string AssemblyAiProvider = "assemblyai";
    public const string ElevenLabsProvider = "elevenlabs";
    public const string OpenAiCompatibleProvider = "openai-compatible";
    public const string GeminiCompatibleProvider = "gemini-compatible";

    /// <summary>ElevenLabs comes right after local: in Clicky's 3 Dec tests it kept overlapping speakers apart best.</summary>
    public static readonly IReadOnlyList<string> Providers =
        [LocalProvider, ElevenLabsProvider, AssemblyAiProvider, DeepgramProvider, OpenAiCompatibleProvider, GeminiCompatibleProvider];

    public const string WhisperBaseLocalModel = "whisper-base";
    public const string WhisperSmallLocalModel = "whisper-small";
    public const string ParakeetLocalModel = "parakeet";

    public static readonly IReadOnlyList<string> LocalModels = [WhisperBaseLocalModel, WhisperSmallLocalModel, ParakeetLocalModel];

    /// <summary>"local", "deepgram", "assemblyai", "elevenlabs", "openai-compatible" or "gemini-compatible". Anything else is local.</summary>
    public string Provider { get; set; } = LocalProvider;

    /// <summary>The spoken language as an ISO code ("en"), or empty to let the service detect it.</summary>
    public string Language { get; set; } = "en";

    /// <summary>
    /// The local speech model: "whisper-base" (whisper.cpp base.en, the default: 10 % word errors on human-captioned audio in the
    /// 3 Dec benchmark, about 0.5 s a piece), "whisper-small" (small.en, about as accurate, slower) or "parakeet" (16 %, the
    /// steadiest timing; the earlier default). Used for local meetings, and to fill gaps when a service drops.
    /// </summary>
    public string LocalModel { get; set; } = WhisperBaseLocalModel;

    /// <summary>The local model as one of <see cref="LocalModels"/>; an unknown or empty value is whisper base.en.</summary>
    public string GetLocalModel()
    {
        string model = (LocalModel ?? "").Trim().ToLowerInvariant();
        return LocalModels.Contains(model) ? model : WhisperBaseLocalModel;
    }

    /// <summary>A local model's name for the panel and logs, e.g. "Whisper base.en".</summary>
    public static string LocalModelName(string localModel) => localModel switch
    {
        WhisperSmallLocalModel => "Whisper small.en",
        ParakeetLocalModel => "Parakeet",
        _ => "Whisper base.en"
    };

    public MeetingServiceSettings Deepgram { get; set; } = MeetingServiceSettings.DeepgramDefaults();

    public MeetingServiceSettings AssemblyAi { get; set; } = MeetingServiceSettings.AssemblyAiDefaults();

    public MeetingServiceSettings ElevenLabs { get; set; } = MeetingServiceSettings.ElevenLabsDefaults();

    /// <summary>Any server with <c>POST {baseUrl}/audio/transcriptions</c>: OpenAI, Groq, Mistral, a local speaches server.</summary>
    public MeetingServiceSettings OpenAiCompatible { get; set; } = MeetingServiceSettings.OpenAiCompatibleDefaults();

    /// <summary>Google's Gemini API, or a server with the same <c>POST {baseUrl}/models/{model}:generateContent</c>.</summary>
    public MeetingServiceSettings GeminiCompatible { get; set; } = MeetingServiceSettings.GeminiCompatibleDefaults();

    /// <summary>The provider as one of <see cref="Providers"/>; an unknown or empty value is local.</summary>
    public string GetProvider()
    {
        string provider = (Provider ?? "").Trim().ToLowerInvariant();
        return Providers.Contains(provider) ? provider : LocalProvider;
    }

    /// <summary>The settings of a paid service, or null for local.</summary>
    public MeetingServiceSettings? GetService(string provider) => provider switch
    {
        DeepgramProvider => Deepgram,
        AssemblyAiProvider => AssemblyAi,
        ElevenLabsProvider => ElevenLabs,
        OpenAiCompatibleProvider => OpenAiCompatible,
        GeminiCompatibleProvider => GeminiCompatible,
        _ => null
    };

    /// <summary>The name people know a provider by, for the tray, the panel and messages.</summary>
    public static string DisplayName(string provider) => provider switch
    {
        DeepgramProvider => "Deepgram",
        AssemblyAiProvider => "AssemblyAI",
        ElevenLabsProvider => "ElevenLabs",
        OpenAiCompatibleProvider => "OpenAI-compatible",
        GeminiCompatibleProvider => "Gemini-compatible",
        _ => "Local (free)"
    };

    /// <summary>The name in the tray's and Settings' pickers, with a hint where the tests showed one stands out.</summary>
    public static string PickerLabel(string provider) =>
        provider == ElevenLabsProvider ? "ElevenLabs (best for talk-over)" : DisplayName(provider);
}

/// <summary>One paid transcription service: where it is, which model, and the user's key (encrypted in the file).</summary>
public sealed class MeetingServiceSettings
{
    /// <summary>
    /// The service's address. The streaming services take their regional host here (e.g. Deepgram's EU host); the compatible
    /// ones take the API base, usually ending in /v1 or /v1beta. It must be https:// unless the server is on this PC.
    /// </summary>
    public string BaseUrl { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>Put it in as plain text, or paste it in Settings: Clicky encrypts it for your Windows account ("dpapi:...").</summary>
    public string ApiKey { get; set; } = "";

    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);

    internal static MeetingServiceSettings DeepgramDefaults() => new() { BaseUrl = "https://api.deepgram.com", Model = "nova-3" };

    internal static MeetingServiceSettings AssemblyAiDefaults() => new() { BaseUrl = "https://streaming.assemblyai.com", Model = "assemblyai-stt-3-7-realtime" };

    // scribe_v3_live: ElevenLabs' realtime model with speaker labels (scribe_v2_realtime refuses them, seen 2 Dec 2026).
    internal static MeetingServiceSettings ElevenLabsDefaults() => new() { BaseUrl = "https://api.elevenlabs.io", Model = "scribe_v3_live" };

    internal static MeetingServiceSettings OpenAiCompatibleDefaults() => new() { BaseUrl = "https://api.openai.com/v1", Model = "gpt-transcribe" };

    internal static MeetingServiceSettings GeminiCompatibleDefaults() => new() { BaseUrl = "https://generativelanguage.googleapis.com/v1beta", Model = "gemini-3.5-flash-lite" };
}
