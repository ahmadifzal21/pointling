using System.IO;
using System.Net;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Tests that change process-wide settings (the models folder, dictation text logging) run alone, after the rest.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VoiceSpeechToTextSettingsCollection
{
    public const string Name = "Voice speech-to-text process-wide settings";
}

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
        using FallbackSpeechToTextTranscriber transcriber = new((onUnavailable, _) =>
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


    [Fact]
    public async Task Fallback_IsReleasedOnceThePrimaryIsReady_AndLoadsAgainWhenTheReadyPrimaryFailsAClip()
    {
        ScriptedSpeechModel primary = new("foundry");
        List<ScriptedSpeechModel> fallbacks = [];
        Action? reportPrimaryUnavailable = null;
        Action? reportPrimaryReady = null;
        using FallbackSpeechToTextTranscriber transcriber = new((onUnavailable, onReady) =>
        {
            (reportPrimaryUnavailable, reportPrimaryReady) = (onUnavailable, onReady);
            return primary;
        }, () =>
        {
            fallbacks.Add(new ScriptedSpeechModel("whisper"));
            return fallbacks[^1];
        });

        reportPrimaryReady!(); // Ready at once (the model was already downloaded): there is no fallback to release.
        Assert.Empty(fallbacks);
        reportPrimaryUnavailable!(); // The first download: Whisper answers meanwhile.
        using (ConsoleCapture console = new())
        {
            reportPrimaryReady();
            Assert.Contains("Whisper, its fallback, released", console.Text);
        }
        Assert.True(Assert.Single(fallbacks).IsDisposed);

        primary.Transcribe = () => Task.FromException<string>(new InvalidOperationException("the decoder failed"));
        Assert.Equal("whisper", await transcriber.TranscribeAsync([], CancellationToken.None));
        Assert.Equal(2, fallbacks.Count); // Loaded again, on demand.
        Assert.False(fallbacks[1].IsDisposed);
    }

    [Fact]
    public async Task Fallback_TranscribingAClipWhenThePrimaryGetsReady_IsReleasedOnlyAfterTheClip()
    {
        ScriptedSpeechModel primary = new("foundry") { Transcribe = () => Task.FromException<string>(new InvalidOperationException("downloading")) };
        TaskCompletionSource<string> fallbackClip = new();
        ScriptedSpeechModel fallback = new("whisper") { Transcribe = () => fallbackClip.Task };
        Action? reportPrimaryReady = null;
        using FallbackSpeechToTextTranscriber transcriber = new((_, onReady) =>
        {
            reportPrimaryReady = onReady;
            return primary;
        }, () => fallback);

        Task<string> clip = transcriber.TranscribeAsync([], CancellationToken.None);
        reportPrimaryReady!();
        Assert.False(fallback.IsDisposed); // Never under a clip.

        fallbackClip.SetResult("heard by whisper");

        Assert.Equal("heard by whisper", await clip);
        Assert.True(fallback.IsDisposed);
    }

    [Fact]
    public async Task Fallback_ClipEndingWithNoReleaseWaiting_KeepsTheFallback()
    {
        ScriptedSpeechModel fallback = new("whisper");
        using FallbackSpeechToTextTranscriber transcriber = new((_, _) =>
            new ScriptedSpeechModel("foundry") { Transcribe = () => Task.FromException<string>(new InvalidOperationException("failed to load")) }, () => fallback);

        Assert.Equal("whisper", await transcriber.TranscribeAsync([], CancellationToken.None));

        Assert.False(fallback.IsDisposed);
    }

    // --- The notepad's speech model ----------------------------------------------------------------------------------------

    private static DictationSettings Picked(string speechModel, string apiBaseUrl = "") =>
        new() { SpeechModel = speechModel, Api = new DictationApiSettings { BaseUrl = apiBaseUrl } };

    [Fact]
    public async Task Dictation_AnOldParakeetChoice_IsNemotron_WithNothingOfItsOwnToPrepareOrRelease()
    {
        FakeLiveTranscription nemotronLive = new(() => Task.FromResult("from nemotron"));
        ScriptedSpeechModel nemotron = new("nemotron") { Live = nemotronLive };
        DictationSpeechToText dictation = new(nemotron);

        dictation.Use(Picked("parakeet"));
        dictation.Prepare(new VoiceSettings());

        Assert.Equal("nemotron", await dictation.TranscribeAsync([], CancellationToken.None)); // No note started yet: Nemotron.
        Assert.Same(nemotronLive, dictation.BeginLiveTranscription());
        Assert.Empty(nemotron.PreparedWith); // Push-to-talk's model is the app's to prepare.
        dictation.Dispose();
        Assert.False(nemotron.IsDisposed); // ... and to release.
    }

    [Fact]
    public async Task Dictation_ApiFailingAndApiProblems_NeedNobodyListening()
    {
        ScriptedServer server = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        using DictationSpeechToText dictation = new(new ScriptedSpeechModel("nemotron"), new HttpClient(server));
        dictation.Use(Picked("api", apiBaseUrl: "https://api.example.com/v1"));
        Assert.Null(dictation.BeginLiveTranscription()); // The API hears the whole note at the stop.

        Assert.Equal("nemotron", await dictation.TranscribeAsync(new float[1600], CancellationToken.None));
        dictation.Use(Picked("api", apiBaseUrl: "ftp://example.com")); // A broken API setting is reported to nobody.
        Assert.Null(dictation.ListeningNotice);
    }
}