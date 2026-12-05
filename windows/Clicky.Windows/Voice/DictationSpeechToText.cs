using System.Net.Http;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// The dictation notepad's speech model, as <c>dictation.speechModel</c> picks it (the tray, the companion panel and the
/// notepad all change it): Nemotron (the push-to-talk model, with Whisper behind it) or the transcription API. Each note keeps
/// the model it started with, so a change mid-note applies from the next note. The API failing means Nemotron hears the note.
/// </summary>
internal sealed class DictationSpeechToText(ISpeechToTextTranscriber pushToTalkTranscriber, HttpClient? apiHttpClient = null) : ISpeechToTextTranscriber
{
    private readonly object gate = new();
    private string speechModel = DictationSettings.NemotronSpeechModel;
    private ApiDictationTranscriber? api;
    private string? apiProblem;
    private ISpeechToTextTranscriber? noteEngine; // The model the current note started with.

    public event Action<string>? StatusChanged;

    /// <summary>Follows the settings: builds the API client when picked, drops it when not. Anything but "api" (an old "parakeet" too) is Nemotron.</summary>
    public void Use(DictationSettings settings)
    {
        string? problemToReport = null;
        lock (gate)
        {
            speechModel = settings.SpeechModel.Trim().ToLowerInvariant() == DictationSettings.ApiSpeechModel
                ? DictationSettings.ApiSpeechModel : DictationSettings.NemotronSpeechModel;

            string? previousProblem = apiProblem;
            api = null;
            apiProblem = null;
            if (speechModel == DictationSettings.ApiSpeechModel)
            {
                try
                {
                    api = new ApiDictationTranscriber(settings.Api, apiHttpClient);
                }
                catch (InvalidOperationException exception)
                {
                    apiProblem = exception.Message + " Until then dictation uses Nemotron.";
                }
            }
            if (apiProblem is not null && apiProblem != previousProblem) problemToReport = apiProblem;
        }
        if (problemToReport is null) return;
        Console.WriteLine($"Dictation API: {problemToReport}");
        StatusChanged?.Invoke(problemToReport);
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
                return null; // The API hears the whole note at the stop.
            }
            noteEngine = pushToTalkTranscriber;
            return pushToTalkTranscriber.BeginLiveTranscription();
        }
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
            string status = $"The dictation API ({noteApi.Host}) couldn't transcribe the note ({exception.Message}); Nemotron heard it instead.";
            Console.WriteLine($"Dictation: {status}");
            StatusChanged?.Invoke(status);
            return await pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);
        }
    }

    public void Dispose() // The push-to-talk transcriber belongs to the app; the API client holds nothing to release.
    {
    }
}
