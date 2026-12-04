using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Clicky.Windows.Configuration;
using Clicky.Windows.Overlay;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The dictation model choice (T14.2g) and the OpenAI-compatible dictation API (T14.2h).</summary>
public sealed class DictationApiTests : IDisposable
{
    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "DictationApiTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    private sealed class FakeServer(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? "" : Encoding.Latin1.GetString(await request.Content.ReadAsByteArrayAsync(cancellationToken));
            Requests.Add((request, body));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static DictationApiSettings Groq(string apiKey = "gsk-test") => new()
    {
        BaseUrl = "https://api.groq.com/openai/v1/",
        Model = "whisper-large-v3-turbo",
        ApiKey = apiKey,
        Language = "en",
        Prompt = "Pointling, Parakeet",
    };

    [Fact]
    public async Task Transcribe_PostsTheNoteAsWav_WithTheOpenAiFields()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, """{"text":" Hello there. "}"""));
        ApiDictationTranscriber api = new(Groq(), new HttpClient(server));

        string text = await api.TranscribeAsync(new float[16000], CancellationToken.None);

        Assert.Equal("Hello there.", text);
        (HttpRequestMessage request, string body) = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.groq.com/openai/v1/audio/transcriptions", request.RequestUri!.ToString());
        Assert.Equal("Bearer gsk-test", request.Headers.Authorization!.ToString());
        foreach (string field in new[] { "name=file; filename=dictation.wav", "name=model", "whisper-large-v3-turbo", "name=language", "name=prompt", "Pointling, Parakeet", "name=response_format", "RIFF", "WAVEfmt " })
            Assert.Contains(field, body);
        Assert.Equal("api.groq.com", api.Host);
    }

    [Fact]
    public async Task Transcribe_LeavesOutEmptyFields_AndTheKeyWhenThereIsNone()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, """{"text":"hi"}"""));
        ApiDictationTranscriber api = new(new DictationApiSettings { BaseUrl = "http://127.0.0.1:8000/v1" }, new HttpClient(server));

        await api.TranscribeAsync(new float[1600], CancellationToken.None);

        (HttpRequestMessage request, string body) = Assert.Single(server.Requests);
        Assert.Null(request.Headers.Authorization);
        Assert.DoesNotContain("name=model", body);
        Assert.DoesNotContain("name=language", body);
    }

    [Fact]
    public void Wav_Is16BitMono16kHz_WithTheRightLengths()
    {
        byte[] wav = ApiDictationTranscriber.ToWav([0f, 1f, -1f, 2f]);

        Assert.Equal(44 + 8, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36 + 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal(1, BitConverter.ToInt16(wav, 22)); // mono
        Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal(8, BitConverter.ToInt32(wav, 40));
        Assert.Equal([0, short.MaxValue, -short.MaxValue, short.MaxValue], Enumerable.Range(0, 4).Select(index => BitConverter.ToInt16(wav, 44 + index * 2)));
    }

    [Theory]
    [InlineData("http://api.example.com/v1", "must use https://")] // Audio and key unencrypted to another PC.
    [InlineData("ftp://api.example.com/v1", "is not an http(s) URL")]
    [InlineData("", "Set dictation.api.baseUrl")]
    public void BadBaseUrl_IsRefusedWithTheSettingsName(string baseUrl, string message)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => new ApiDictationTranscriber(new DictationApiSettings { BaseUrl = baseUrl }));
        Assert.Contains(message, exception.Message);
        if (baseUrl.Length > 0) Assert.Contains("dictation.api.baseUrl", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Check dictation.api.apiKey.")]
    [InlineData(HttpStatusCode.NotFound, "ends in /v1")]
    [InlineData(HttpStatusCode.Redirect, "doesn't follow redirects")]
    public async Task HttpErrors_SayWhatToCheck(HttpStatusCode status, string hint)
    {
        FakeServer server = new((_, _) => Json(status, """{"error":{"message":"nope"}}"""));
        ApiDictationTranscriber api = new(Groq(), new HttpClient(server));

        // A turned-down key is its own error (a meeting stops asking that service); the message is the same.
        Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => api.TranscribeAsync(new float[1600], CancellationToken.None));
        Assert.IsType(status == HttpStatusCode.Unauthorized ? typeof(Configuration.ApiKeyRejectedException) : typeof(InvalidOperationException), exception);

        Assert.Contains($"HTTP {(int)status}", exception.Message);
        Assert.Contains(hint, exception.Message);
    }

    [Fact]
    public void AnswerWithoutText_IsAnError()
    {
        Assert.Throws<InvalidOperationException>(() => ApiDictationTranscriber.ReadText("""{"result":"hi"}"""));
        Assert.Throws<InvalidOperationException>(() => ApiDictationTranscriber.ReadText("<html>"));
        Assert.Equal("", ApiDictationTranscriber.ReadText("""{"text":""}"""));
    }

    // --- Choosing the model ---------------------------------------------------------------------------------------------

    private sealed class FakeParakeet : ISpeechToTextTranscriber
    {
        public FakeLiveTranscription? Live { get; set; }
        public int PrepareCount { get; private set; }
        public bool IsDisposed { get; private set; }
        public event Action<string>? StatusChanged { add { } remove { } }
        public void Prepare(VoiceSettings voiceSettings) => PrepareCount++;
        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken) => Task.FromResult("parakeet");
        public ILiveTranscription? BeginLiveTranscription() => Live;
        public void Dispose() => IsDisposed = true;
    }

    private static DictationSettings Picked(string speechModel, DictationApiSettings? api = null) => new() { SpeechModel = speechModel, Api = api ?? new DictationApiSettings() };

    [Fact]
    public void Parakeet_LoadsOnlyWhenPicked_AndGoesWhenDropped()
    {
        FakeParakeet fakeParakeet = new() { Live = new FakeLiveTranscription(() => Task.FromResult("")) };
        int created = 0;
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")), () => { created++; return fakeParakeet; });

        dictation.Use(Picked("nemotron"));
        Assert.Equal(0, created); // Nemotron is the default: no 670 MB download for anyone who doesn't pick Parakeet.

        dictation.Use(Picked("parakeet"));
        dictation.Use(Picked("parakeet")); // Any config save: a retry, not a second model.
        Assert.Equal(1, created);
        Assert.Equal(2, fakeParakeet.PrepareCount);

        dictation.Use(Picked("nemotron"));
        Assert.True(fakeParakeet.IsDisposed);
    }

    [Fact]
    public async Task SwitchingMidNote_KeepsParakeetUntilTheNoteEnds()
    {
        FakeLiveTranscription parakeetNote = new(() => Task.FromResult("heard by parakeet"));
        FakeParakeet fakeParakeet = new() { Live = parakeetNote };
        FakeLiveTranscription nemotronNote = new(() => Task.FromResult("heard by nemotron"));
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")) { BeginLive = () => nemotronNote },
            () => fakeParakeet);
        dictation.Use(Picked("parakeet"));

        ILiveTranscription live = dictation.BeginLiveTranscription()!;
        dictation.Use(Picked("nemotron")); // Clicked in the notepad while talking.

        Assert.False(fakeParakeet.IsDisposed);
        Assert.Equal("heard by parakeet", await live.FinishAsync(CancellationToken.None));
        live.Dispose();
        Assert.True(fakeParakeet.IsDisposed);
        Assert.Same(nemotronNote, dictation.BeginLiveTranscription()); // The next note is Nemotron's.
    }

    [Fact]
    public void PickedBackMidNote_ReusesTheLoadedParakeet()
    {
        FakeParakeet fakeParakeet = new() { Live = new FakeLiveTranscription(() => Task.FromResult("")) };
        int created = 0;
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")), () => { created++; return fakeParakeet; });
        dictation.Use(Picked("parakeet"));
        ILiveTranscription live = dictation.BeginLiveTranscription()!;

        dictation.Use(Picked("nemotron"));
        dictation.Use(Picked("parakeet"));
        live.Dispose();

        Assert.Equal(1, created);
        Assert.False(fakeParakeet.IsDisposed);
    }

    [Fact]
    public void ParakeetStillLoading_MeansNemotronHearsTheNote()
    {
        FakeLiveTranscription nemotronNote = new(() => Task.FromResult(""));
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")) { BeginLive = () => nemotronNote },
            () => new FakeParakeet()); // No live session yet: still downloading.
        dictation.Use(Picked("parakeet"));

        Assert.Same(nemotronNote, dictation.BeginLiveTranscription());
    }

    [Fact]
    public async Task Api_HearsTheWholeNoteAtTheStop_AndTheNotepadSaysWhereTheAudioGoes()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, """{"text":"from the api"}"""));
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")), apiHttpClient: new HttpClient(server));
        dictation.Use(Picked("api", Groq()));

        Assert.Null(dictation.BeginLiveTranscription());
        Assert.Contains("api.groq.com", dictation.ListeningNotice);
        Assert.Equal("from the api", await dictation.TranscribeAsync(new float[1600], CancellationToken.None));
    }

    [Fact]
    public async Task ApiFailing_MeansNemotronHearsTheSameAudio_AndSaysWhy()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.Unauthorized, "{}"));
        float[]? nemotronAudio = null;
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(samples => { nemotronAudio = samples; return Task.FromResult("nemotron"); }),
            apiHttpClient: new HttpClient(server));
        List<string> statuses = [];
        dictation.StatusChanged += statuses.Add;
        dictation.Use(Picked("api", Groq()));
        float[] note = new float[1600];

        dictation.BeginLiveTranscription();
        Assert.Equal("nemotron", await dictation.TranscribeAsync(note, CancellationToken.None));

        Assert.Same(note, nemotronAudio);
        Assert.Contains(statuses, status => status.Contains("api.groq.com") && status.Contains("Check dictation.api.apiKey") && status.Contains("Nemotron heard it"));
    }

    [Fact]
    public void ApiWithoutABaseUrl_SaysSoOnce_AndUsesNemotron()
    {
        FakeLiveTranscription nemotronNote = new(() => Task.FromResult(""));
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("nemotron")) { BeginLive = () => nemotronNote });
        List<string> statuses = [];
        dictation.StatusChanged += statuses.Add;

        dictation.Use(Picked("api"));
        dictation.Use(Picked("api")); // Another config save.

        Assert.Contains("Set dictation.api.baseUrl", Assert.Single(statuses));
        Assert.Same(nemotronNote, dictation.BeginLiveTranscription());
        Assert.Null(dictation.ListeningNotice);
    }

    // --- The key in clicky.config.json ----------------------------------------------------------------------------------

    private string ConfigPath => Path.Combine(temporaryFolder, ClickyConfigurationStore.ConfigurationFileName);

    [Fact]
    public void PlainKey_IsEncryptedInTheFile_AndStillWorks()
    {
        Directory.CreateDirectory(temporaryFolder);
        File.WriteAllText(ConfigPath, """{ "dictation": { "speechModel": "api", "api": { "baseUrl": "https://api.openai.com/v1", "apiKey": "sk-secret" } } }""");

        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(ConfigPath);

        string savedKey = store.CurrentConfiguration.Dictation.Api.ApiKey;
        Assert.StartsWith(UserSecret.KeyPrefix, savedKey);
        Assert.DoesNotContain("sk-secret", File.ReadAllText(ConfigPath));
        Assert.Equal("sk-secret", UserSecret.RevealKey(savedKey, "dictation.api.apiKey"));
        Assert.Equal(savedKey, ClickyConfigurationStore.LoadOrCreate(ConfigPath).CurrentConfiguration.Dictation.Api.ApiKey); // Not encrypted twice.
    }

    [Fact]
    public void PlainKey_PutInByHand_IsEncryptedOnReload()
    {
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(ConfigPath);
        File.WriteAllText(ConfigPath, """{ "dictation": { "api": { "apiKey": "sk-hand" } } }""");

        Assert.True(store.ReloadFromDisk());

        Assert.DoesNotContain("sk-hand", File.ReadAllText(ConfigPath));
        Assert.Equal("sk-hand", UserSecret.RevealKey(store.CurrentConfiguration.Dictation.Api.ApiKey, "dictation.api.apiKey"));
    }

    [Fact]
    public void BrokenFile_IsNotRewritten()
    {
        Directory.CreateDirectory(temporaryFolder);
        const string brokenJson = """{ "dictation": { "api": { "apiKey": "sk-secret" } }, "jobRouting": { "answer": "not-a-backend" } }""";
        File.WriteAllText(ConfigPath, brokenJson);

        ClickyConfigurationStore.LoadOrCreate(ConfigPath);

        Assert.Equal(brokenJson, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void KeyFromAnotherAccount_SaysToPutItInAgain()
    {
        Assert.Contains("Put the key in again", Assert.Throws<InvalidOperationException>(() => UserSecret.RevealKey(UserSecret.KeyPrefix + "AAAA", "dictation.api.apiKey")).Message);
        Assert.Equal("plain", UserSecret.RevealKey(" plain ", "x"));
        Assert.Equal("", UserSecret.RevealKey(null, "x"));
    }

    // --- The notepad's picker -------------------------------------------------------------------------------------------

    [Fact]
    public void NotepadPicker_SavesTheChoice_FollowsTheTray_AndNeverTakesFocus() => StaTestThread.Run(() =>
    {
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(ConfigPath);
        DictationNotepadWindow notepad = new(IntPtr.Zero, store);
        notepad.SetStatus("Listening…");
        List<RadioButton> segments = Descendants<RadioButton>(notepad).ToList();

        Assert.Equal(["Nemotron", "Parakeet", "API"], segments.Select(segment => (string)segment.Content));
        Assert.All(segments, segment => Assert.False(segment.Focusable));
        Assert.Equal([true, false, false], segments.Select(segment => segment.IsChecked == true));

        // As Narrator (and a mouse click, through the radio button's own toggle) selects it.
        ((System.Windows.Automation.Provider.ISelectionItemProvider)new System.Windows.Automation.Peers.RadioButtonAutomationPeer(segments[1])).Select();
        Assert.Equal("parakeet", store.CurrentConfiguration.Dictation.SpeechModel);
        Assert.Contains("\"speechModel\": \"parakeet\"", File.ReadAllText(ConfigPath));
        Assert.Contains(Descendants<TextBlock>(notepad), text => text.Text == "Parakeet hears your next note.");

        store.UpdateAndSave(configuration => configuration.Dictation.SpeechModel = "api"); // The tray menu.
        Assert.Equal([false, false, true], segments.Select(segment => segment.IsChecked == true));
        notepad.Close();
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        // The window isn't shown, so walk the logical tree.
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }
}
