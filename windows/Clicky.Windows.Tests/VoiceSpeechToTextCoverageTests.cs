using System.IO;
using System.Net;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The speech-to-text plumbing around the models: the transcription API's errors, fallbacks, the notepad's choice.</summary>
[Collection(VoiceSpeechToTextSettingsCollection.Name)]
public sealed class VoiceSpeechToTextCoverageTests
{
    /// <summary>A transcriber whose answers and live transcription the test sets; it records what it was asked.</summary>
    private sealed class ScriptedSpeechModel(string name) : ISpeechToTextTranscriber
    {
        public Func<Task<string>>? Transcribe { get; set; }
        public ILiveTranscription? Live { get; set; }
        public List<VoiceSettings> PreparedWith { get; } = [];
        public bool IsDisposed { get; private set; }
        public event Action<string>? StatusChanged;

        public void Prepare(VoiceSettings voiceSettings)
        {
            PreparedWith.Add(voiceSettings);
            StatusChanged?.Invoke($"{name} prepared");
        }

        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) => Transcribe?.Invoke() ?? Task.FromResult(name);
        public ILiveTranscription? BeginLiveTranscription() => Live;
        public void Dispose() => IsDisposed = true;
    }

    /// <summary>A live transcription that relies on the interface's default (no live text) event.</summary>
    private sealed class SilentLiveTranscription : ILiveTranscription
    {
        public List<float[]> Appended { get; } = [];
        public void Append(float[] samples) => Appended.Add(samples);
        public Task<string> FinishAsync(CancellationToken cancellationToken) => Task.FromResult("");
        public void Dispose() { }
    }

    // --- Interface defaults ------------------------------------------------------------------------------------------------

    [Fact]
    public void ClipOnlyTranscriber_HasNoLiveTranscription_AndNoListeningNotice()
    {
        using ISpeechToTextTranscriber whisper = new WhisperLocalTranscriber((_, _, _) => Task.FromResult(""));
        ILiveTranscription live = new SilentLiveTranscription();
        int textChanges = 0;
        Action<string> countChange = _ => textChanges++;

        live.TextChanged += countChange;
        live.TextChanged -= countChange;

        Assert.Null(whisper.BeginLiveTranscription());
        Assert.Null(whisper.ListeningNotice);
        Assert.Equal(0, textChanges);
    }

    // --- The transcription API -------------------------------------------------------------------------------------------

    private sealed class ScriptedServer(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return respond(cancellationToken);
        }
    }

    private static DictationApiSettings ApiSettings(int timeoutSeconds = 60) => new() { BaseUrl = "https://api.example.com/v1", TimeoutSeconds = timeoutSeconds };

    [Fact]
    public void Api_HasNoStatus_NothingToPrepare_AndNothingToRelease()
    {
        ScriptedServer server = new(_ => throw new InvalidOperationException("no request expected"));
        ApiDictationTranscriber api = new(ApiSettings(), new HttpClient(server));
        int statusCount = 0;
        Action<string> countStatus = _ => statusCount++;

        api.StatusChanged += countStatus;
        api.Prepare(new VoiceSettings());
        api.StatusChanged -= countStatus;
        api.Dispose();

        Assert.Equal(0, statusCount);
        Assert.Equal(0, server.RequestCount);
    }

    [Fact]
    public async Task Api_ThatNeverAnswers_TimesOutWithTheHostAndTheClampedTimeout()
    {
        // The HTTP client gives up (as its own timeout does) without the caller cancelling.
        ApiDictationTranscriber api = new(ApiSettings(timeoutSeconds: 1), new HttpClient(new ScriptedServer(_ => throw new TaskCanceledException())));

        TimeoutException exception = await Assert.ThrowsAsync<TimeoutException>(() => api.TranscribeAsync(new float[1600], CancellationToken.None));

        Assert.Equal("The dictation API (api.example.com) didn't answer within 5 s.", exception.Message);
    }

    [Fact]
    public async Task Api_CancelledByTheCaller_IsACancellation_NotATimeout()
    {
        using CancellationTokenSource cancellation = new();
        ApiDictationTranscriber api = new(ApiSettings(), new HttpClient(new ScriptedServer(async cancellationToken =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        })));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.TranscribeAsync(new float[1600], cancellation.Token));
    }

    [Theory]
    [InlineData(422, "", "The dictation API returned HTTP 422. Check dictation.api.model and dictation.api.language.")]
    [InlineData(400, """{"error":{"message":"bad language"}}""", "The dictation API returned HTTP 400. Check dictation.api.model and dictation.api.language. bad language")]
    [InlineData(307, "", "The dictation API returned HTTP 307. The API redirected; Pointling doesn't follow redirects, so put the final URL in dictation.api.baseUrl.")]
    [InlineData(500, "overloaded", "The dictation API returned HTTP 500. overloaded")]
    [InlineData(299, "", "The dictation API returned HTTP 299.")]
    [InlineData(399, "", "The dictation API returned HTTP 399. The API redirected; Pointling doesn't follow redirects, so put the final URL in dictation.api.baseUrl.")]
    public void Api_HttpErrors_NameTheSettingToCheck(int statusCode, string responseBody, string expected) =>
        Assert.Equal(expected, ApiDictationTranscriber.DescribeHttpError(statusCode, responseBody));

    // --- The models folder setting ---------------------------------------------------------------------------------------

    [Fact]
    public void ModelsFolder_FullPathIsUsed_RelativeOrEmptyFallsBackToTheDefault()
    {
        string previousModelsFolder = ModelFileDownload.ModelsFolderPath;
        string fullPath = Path.Combine(Path.GetTempPath(), "ClickyTests", "models-" + Guid.NewGuid().ToString("N"));
        try
        {
            ModelFileDownload.UseModelsFolder(fullPath);
            Assert.Equal(fullPath, ModelFileDownload.ModelsFolderPath);

            ModelFileDownload.UseModelsFolder(@"ClickyData\models"); // Relative: would depend on where Clicky was started.
            Assert.Equal(ModelFileDownload.DefaultModelsFolderPath, ModelFileDownload.ModelsFolderPath);

            ModelFileDownload.UseModelsFolder(fullPath);
            ModelFileDownload.UseModelsFolder("  ");
            Assert.Equal(ModelFileDownload.DefaultModelsFolderPath, ModelFileDownload.ModelsFolderPath);
        }
        finally
        {
            ModelFileDownload.UseModelsFolder(previousModelsFolder);
        }
    }

    // --- Primary with a fallback -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Fallback_LiveTextComesFromThePrimary_AndALoadedFallbackFollowsSettingsAndIsReleased()
    {
        ScriptedSpeechModel primary = new("foundry") { Live = new SilentLiveTranscription() };
        ScriptedSpeechModel fallback = new("whisper");
        Action? reportPrimaryUnavailable = null;
        List<string> statuses = [];
        using FallbackSpeechToTextTranscriber transcriber = new(onUnavailable =>
        {
            reportPrimaryUnavailable = onUnavailable;
            return primary;
        }, () => fallback);
        transcriber.StatusChanged += statuses.Add;

        Assert.Same(primary.Live, transcriber.BeginLiveTranscription());
        reportPrimaryUnavailable!(); // Before any Prepare: the fallback loads with the default settings.
        VoiceSettings changedSettings = new() { WhisperModel = "small.en" };
        transcriber.Prepare(changedSettings);
        primary.Transcribe = () => Task.FromException<string>(new InvalidOperationException("still downloading"));

        Assert.Equal("whisper", await transcriber.TranscribeAsync([], CancellationToken.None));
        Assert.Equal(["base.en", "small.en"], fallback.PreparedWith.Select(settings => settings.WhisperModel));
        Assert.Equal(["whisper prepared", "foundry prepared", "whisper prepared"], statuses);
        transcriber.Dispose();
        Assert.True(primary.IsDisposed);
        Assert.True(fallback.IsDisposed);
    }

    // --- The notepad's speech model ----------------------------------------------------------------------------------------

    private static DictationSettings Picked(string speechModel, string apiBaseUrl = "") =>
        new() { SpeechModel = speechModel, Api = new DictationApiSettings { BaseUrl = apiBaseUrl } };

    [Fact]
    public void Dictation_PreparesParakeetOnlyWhileItIsPicked()
    {
        ScriptedSpeechModel parakeet = new("parakeet");
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        VoiceSettings voiceSettings = new();

        dictation.Prepare(voiceSettings); // Nemotron: nothing of its own to prepare.
        dictation.Use(Picked("parakeet"));
        dictation.Prepare(voiceSettings);

        Assert.Equal(2, parakeet.PreparedWith.Count);
        Assert.Same(voiceSettings, parakeet.PreparedWith[^1]);
    }

    [Fact]
    public void Dictation_ParakeetNote_PassesAudioAndTextThrough()
    {
        FakeLiveTranscription parakeetLive = new(() => Task.FromResult("from parakeet"));
        ScriptedSpeechModel parakeet = new("parakeet") { Live = parakeetLive };
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        dictation.Use(Picked("parakeet"));
        List<string> texts = [];

        using ILiveTranscription note = dictation.BeginLiveTranscription()!;
        note.TextChanged += texts.Add;
        note.Append(new float[480]);
        parakeetLive.Hear("hello");
        note.TextChanged -= texts.Add;
        parakeetLive.Hear("hello there");

        Assert.Equal(480, parakeetLive.AppendedSampleCount);
        Assert.Equal(["hello"], texts);
    }

    [Fact]
    public async Task Dictation_ParakeetFailingAtTheStop_LetsNemotronHearTheNote()
    {
        ScriptedSpeechModel parakeet = new("parakeet")
        {
            Live = new SilentLiveTranscription(),
            Transcribe = () => Task.FromException<string>(new InvalidOperationException("decoder crashed")),
        };
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        List<string> statuses = [];
        dictation.Use(Picked("parakeet"));
        dictation.StatusChanged += statuses.Add;

        using ILiveTranscription? note = dictation.BeginLiveTranscription();

        Assert.Equal("nemotron", await dictation.TranscribeAsync([], CancellationToken.None));
        Assert.Equal(["Parakeet couldn't transcribe the note (decoder crashed); Nemotron heard it instead."], statuses);
    }

    [Fact]
    public async Task Dictation_FailureAndApiProblems_NeedNobodyListening()
    {
        ScriptedSpeechModel parakeet = new("parakeet")
        {
            Live = new SilentLiveTranscription(),
            Transcribe = () => Task.FromException<string>(new InvalidOperationException("decoder crashed")),
        };
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        dictation.Use(Picked("parakeet"));
        using ILiveTranscription? note = dictation.BeginLiveTranscription();

        Assert.Equal("nemotron", await dictation.TranscribeAsync([], CancellationToken.None));
        dictation.Use(Picked("api", apiBaseUrl: "ftp://example.com")); // A broken API setting is reported to nobody.
        Assert.Null(dictation.ListeningNotice);
    }

    [Fact]
    public void Dictation_DisposedMidNoteAfterSwitchingAway_ReleasesTheNotesParakeet()
    {
        ScriptedSpeechModel parakeet = new("parakeet") { Live = new SilentLiveTranscription() };
        DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        dictation.Use(Picked("parakeet"));
        ILiveTranscription note = dictation.BeginLiveTranscription()!;
        dictation.Use(Picked("nemotron")); // Kept: the note is still on it.
        Assert.False(parakeet.IsDisposed);

        dictation.Dispose(); // The notepad closes before the note ends.

        Assert.True(parakeet.IsDisposed);
        note.Dispose();
    }

    [Fact]
    public void Dictation_PassesOnParakeetsStatus_ToWhoeverListens()
    {
        ScriptedSpeechModel parakeet = new("parakeet");
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), () => parakeet);
        List<string> statuses = [];
        dictation.StatusChanged += statuses.Add;

        dictation.Use(Picked("parakeet"));

        Assert.Equal(["parakeet prepared"], statuses);
    }

    [Fact]
    public void Fallback_LoadsWithNobodyListening()
    {
        ScriptedSpeechModel fallback = new("whisper");
        Action? reportPrimaryUnavailable = null;
        using FallbackSpeechToTextTranscriber transcriber = new(onUnavailable =>
        {
            reportPrimaryUnavailable = onUnavailable;
            return new ScriptedSpeechModel("foundry");
        }, () => fallback);

        reportPrimaryUnavailable!(); // The fallback's "prepared" status has no listener to go to.

        Assert.Single(fallback.PreparedWith);
    }
}
