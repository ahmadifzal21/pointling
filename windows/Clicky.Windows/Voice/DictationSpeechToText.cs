using System.Net.Http;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// The dictation notepad's speech model, as <c>dictation.speechModel</c> picks it (the tray, the companion panel and the
/// notepad all change it): Nemotron (the push-to-talk model, with Whisper behind it), Parakeet, or the transcription API.
/// Each note keeps the model it started with, so a change mid-note applies from the next note and never pulls Parakeet out
/// from under a note it is hearing. Parakeet still loading, or Parakeet or the API failing, means Nemotron hears the note.
/// </summary>
internal sealed class DictationSpeechToText(ISpeechToTextTranscriber pushToTalkTranscriber,
    Func<ISpeechToTextTranscriber>? createParakeet = null, HttpClient? apiHttpClient = null) : ISpeechToTextTranscriber
{
    private readonly object gate = new();
    private readonly Func<ISpeechToTextTranscriber> createParakeet = createParakeet ?? (() => new ParakeetTranscriber());
    private string speechModel = DictationSettings.NemotronSpeechModel;
    private ISpeechToTextTranscriber? parakeet;
    private ISpeechToTextTranscriber? parakeetInNote; // A live note is running on it: it is disposed when that note ends.
    private ApiDictationTranscriber? api;
    private string? apiProblem;
    private ISpeechToTextTranscriber? noteEngine; // The model the current note started with.

    public event Action<string>? StatusChanged;

    /// <summary>Follows the settings: loads Parakeet or builds the API client when picked, drops them when not.</summary>
    public void Use(DictationSettings settings)
    {
        string? problemToReport = null;
        lock (gate)
        {
            speechModel = settings.SpeechModel.Trim().ToLowerInvariant() switch
            {
                DictationSettings.ParakeetSpeechModel => DictationSettings.ParakeetSpeechModel,
                DictationSettings.ApiSpeechModel => DictationSettings.ApiSpeechModel,
                _ => DictationSettings.NemotronSpeechModel,
            };

            if (speechModel == DictationSettings.ParakeetSpeechModel)
            {
                if (parakeet is null && parakeetInNote is not null) parakeet = parakeetInNote; // Picked again mid-note: no second load.
                if (parakeet is null)
                {
                    parakeet = this.createParakeet();
                    parakeet.StatusChanged += status => StatusChanged?.Invoke(status);
                }
                parakeet.Prepare(new VoiceSettings()); // Called again, it retries a failed load.
            }
            else if (parakeet is not null)
            {
                if (parakeet != parakeetInNote) parakeet.Dispose();
                parakeet = null;
            }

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
        lock (gate) parakeet?.Prepare(voiceSettings);
    }

    /// <summary>Starts a note on the model picked now.</summary>
    public ILiveTranscription? BeginLiveTranscription()
    {
        lock (gate)
        {
            if (speechModel == DictationSettings.ParakeetSpeechModel && parakeet is { } loaded && loaded.BeginLiveTranscription() is { } live)
            {
                noteEngine = loaded;
                parakeetInNote = loaded;
                return new NoteOnParakeet(live, () => EndParakeetNote(loaded));
            }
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

    /// <summary>A note without live text, at the stop: the model it started with, or Nemotron if that one fails.</summary>
    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        ISpeechToTextTranscriber engine;
        lock (gate)
        {
            engine = noteEngine ?? pushToTalkTranscriber;
            noteEngine = null;
        }
        if (engine == pushToTalkTranscriber) return await pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);
        try
        {
            return await engine.TranscribeAsync(samples, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            string name = engine is ApiDictationTranscriber failedApi ? $"The dictation API ({failedApi.Host})" : "Parakeet";
            string status = $"{name} couldn't transcribe the note ({exception.Message}); Nemotron heard it instead.";
            Console.WriteLine($"Dictation: {status}");
            StatusChanged?.Invoke(status);
            return await pushToTalkTranscriber.TranscribeAsync(samples, cancellationToken);
        }
    }

    private void EndParakeetNote(ISpeechToTextTranscriber noteParakeet)
    {
        lock (gate)
        {
            if (parakeetInNote == noteParakeet) parakeetInNote = null;
            if (noteParakeet != parakeet) noteParakeet.Dispose(); // Switched away mid-note.
        }
    }

    public void Dispose() // The push-to-talk transcriber belongs to the app.
    {
        lock (gate)
        {
            parakeet?.Dispose();
            if (parakeetInNote != parakeet) parakeetInNote?.Dispose();
            parakeet = parakeetInNote = null;
        }
    }

    /// <summary>A note on Parakeet: tells <see cref="DictationSpeechToText"/> when it ends, so a dropped Parakeet can go then.</summary>
    private sealed class NoteOnParakeet(ILiveTranscription live, Action ended) : ILiveTranscription
    {
        private int isEnded;

        public void Append(float[] samples) => live.Append(samples);

        public Task<string> FinishAsync(CancellationToken cancellationToken) => live.FinishAsync(cancellationToken);

        public event Action<string>? TextChanged
        {
            add => live.TextChanged += value;
            remove => live.TextChanged -= value;
        }

        public void Dispose()
        {
            live.Dispose();
            if (Interlocked.Exchange(ref isEnded, 1) == 0) ended();
        }
    }
}
