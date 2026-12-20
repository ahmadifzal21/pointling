using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Voice;

/// <summary>
/// The dictation notepad's speech model, as <c>dictation.speechModel</c> picks it (a second one hears held-key questions, as
/// <c>voice.speechService</c> picks it) (the tray, the companion panel and the
/// notepad all change it): Nemotron (the push-to-talk model, with Whisper behind it), the transcription API, or a service
/// that hears it live. Each note keeps the model it started with, so a change mid-note applies from the next note. A service failing means
/// Nemotron hears the note.
/// </summary>
internal sealed class DictationSpeechToText(ISpeechToTextTranscriber pushToTalkTranscriber, HttpClient? apiHttpClient = null,
    Func<IMeetingSocket>? createServiceSocket = null, string use = "dictation") : ISpeechToTextTranscriber
{
    private readonly Func<IMeetingSocket> createServiceSocket = createServiceSocket
        ?? ([ExcludeFromCodeCoverage(Justification = "Opens a real WebSocket to a paid service; tests pass a scripted socket.")] () => new ClientMeetingSocket());
    private readonly object gate = new();
    private string speechModel = DictationSettings.NemotronSpeechModel;
    private ApiDictationTranscriber? api;
    private (string Name, string Model, Uri Uri, string ApiKey)? liveService;
    private string? apiProblem;
    private ISpeechToTextTranscriber? noteEngine; // The model the current note started with.

    public event Action<string>? StatusChanged;

    /// <summary>Follows the settings: builds the API client when picked, drops it when not. Anything but "api" (an old "parakeet" too) is Nemotron.</summary>
    /// <param name="meeting">Where the live services' keys, addresses and models are kept: one key serves meetings and dictation.</param>
    public void Use(DictationSettings settings, MeetingTranscriptionSettings? meeting = null)
    {
        string? problemToReport = null;
        lock (gate)
        {
            speechModel = settings.GetSpeechModel();

            string? previousProblem = apiProblem;
            api = null;
            liveService = null;
            apiProblem = null;
            if (DictationSettings.LiveServiceSpeechModels.Contains(speechModel))
            {
                string name = MeetingTranscriptionSettings.DisplayName(speechModel);
                try
                {
                    if (meeting?.GetService(speechModel) is not { HasKey: true } service)
                        throw new InvalidOperationException($"{name} needs your {name} key to listen: paste it in Settings, under API keys.");
                    liveService = (name, service.Model, MeetingStreamProtocol.ForProvider(speechModel)!.BuildUri(service, meeting.Language, speakerLabels: false), service.ApiKey);
                }
                catch (InvalidOperationException exception)
                {
                    apiProblem = exception.Message + " Until then Nemotron listens.";
                }
            }
            if (speechModel == DictationSettings.ApiSpeechModel)
            {
                try
                {
                    // The one custom API (meeting.transcription.openAiCompatible); dictation.api keeps the language, prompt and timeout.
                    if (meeting is { OpenAiCompatible: { HasKey: false } untouched } && untouched.BaseUrl == MeetingServiceSettings.OpenAiCompatibleDefaults().BaseUrl)
                        throw new InvalidOperationException("The custom API isn't set up: put its address and key in Settings, under API keys.");
                    api = meeting is null
                        ? new ApiDictationTranscriber(settings.Api, apiHttpClient)
                        : new ApiDictationTranscriber(meeting.OpenAiCompatible.BaseUrl, meeting.OpenAiCompatible.Model, meeting.OpenAiCompatible.ApiKey,
                            settings.Api.Language, settings.Api.Prompt, settings.Api.TimeoutSeconds, "custom API", "meeting.transcription.openAiCompatible", apiHttpClient);
                }
                catch (InvalidOperationException exception)
                {
                    apiProblem = exception.Message + " Until then Nemotron listens.";
                }
            }
            if (apiProblem is not null && apiProblem != previousProblem) problemToReport = apiProblem;
        }
        if (problemToReport is null) return;
        Report(problemToReport);
    }

    public void Prepare(VoiceSettings voiceSettings)
    {
    }

    /// <summary>Starts a note on the model picked now.</summary>
    public ILiveTranscription? BeginLiveTranscription()
    {
        lock (gate)
        {
            if (speechModel == DictationSettings.ApiSpeechModel && api is not null)
            {
                noteEngine = api;
                Console.WriteLine($"Speech to text ({use}): the API ({api.Host}, model \"{api.Model}\") hears this, at the stop.");
                return null; // The API hears the whole note at the stop.
            }
            noteEngine = pushToTalkTranscriber;
            if (liveService is { } service)
            {
                try
                {
                    MeetingStreamProtocol protocol = MeetingStreamProtocol.ForProvider(speechModel)!; // One per note: it keeps a connection's state.
                    Console.WriteLine($"Speech to text ({use}): {service.Name} hears this, live ({service.Uri.Host}{service.Uri.AbsolutePath}, model \"{service.Model}\").");
                    return new ServiceLiveDictation(service.Name,
                        new MeetingLiveStream(protocol, service.Uri, protocol.Headers(UserSecret.RevealKey(service.ApiKey, $"the {service.Name} key")),
                            createServiceSocket),
                        pushToTalkTranscriber.TranscribeAsync, Report);
                }
                catch (InvalidOperationException exception) // The key was encrypted on another PC.
                {
                    Report(exception.Message + " Nemotron hears this note.");
                }
            }
            Console.WriteLine($"Speech to text ({use}): the model on this PC hears this.");
            return pushToTalkTranscriber.BeginLiveTranscription();
        }
    }

    private void Report(string status)
    {
        Console.WriteLine($"Speech to text: {status}");
        StatusChanged?.Invoke(status);
    }

    public string? ListeningNotice
    {
        get
        {
            lock (gate)
                return noteEngine is ApiDictationTranscriber noteApi ? $"Your words appear when you stop: the audio goes to {noteApi.Host}." : null;
        }
    }

    /// <summary>A note without live text, at the stop: the model it started with, or Nemotron if the API fails.</summary>
    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        ISpeechToTextTranscriber engine;
        lock (gate)
        {
            engine = noteEngine ?? pushToTalkTranscriber;
            noteEngine = null;
        }
        if (engine is not ApiDictationTranscriber noteApi) return await pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);
        try
        {
            return await noteApi.TranscribeAsync(samples, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Report($"The dictation API ({noteApi.Host}) couldn't transcribe that ({exception.Message}); Nemotron heard it instead.");
            return await pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);
        }
    }

    public void Dispose() // The push-to-talk transcriber belongs to the app; the API client holds nothing to release.
    {
    }
}
