using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Dictation heard live by a service (dictation.speechModel "elevenlabs", "assemblyai" or "deepgram").</summary>
public sealed class ServiceLiveDictationTests
{
    private sealed class ScriptedSocket : IMeetingSocket
    {
        public TaskCompletionSource ConnectGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<string?> Incoming { get; } = Channel.CreateUnbounded<string?>();
        public List<MeetingSocketMessage> Sent { get; } = [];
        public Uri? Uri { get; private set; }
        public IReadOnlyList<KeyValuePair<string, string>>? Headers { get; private set; }

        public async Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
        {
            Uri = uri;
            Headers = headers;
            await ConnectGate.Task.WaitAsync(cancellationToken);
        }

        public Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken)
        {
            lock (Sent) Sent.Add(message);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken) => await Incoming.Reader.ReadAsync(cancellationToken);

        public int SentCount()
        {
            lock (Sent) return Sent.Count;
        }

        public void Dispose()
        {
        }
    }

    private static readonly float[] LoudSecond = [.. Enumerable.Range(0, SpeechClip.SampleRateHertz).Select(index => MathF.Sin(index / 5f) * 0.5f)];

    private static string Committed(string text) =>
        $$"""{"message_type":"committed_transcript_with_timestamps","text":"{{text}}","words":[{"type":"word","text":"x","start":0,"end":0.5}]}""";

    private static string Partial(string text) => $$"""{"message_type":"partial_transcript","text":"{{text}}"}""";

    private static async Task Until(Func<bool> condition)
    {
        for (int tries = 0; !condition(); tries++)
        {
            Assert.True(tries < 2000, "The condition never came true.");
            await Task.Delay(10);
        }
    }

    private static (DictationSpeechToText Dictation, ScriptedSocket Socket, List<string> Problems, List<float[]> HeardLocally) Rig(string speechModel, string apiKey = "key-1")
    {
        ScriptedSocket socket = new();
        List<float[]> heardLocally = [];
        FakeSpeechToTextTranscriber nemotron = new(samples =>
        {
            heardLocally.Add(samples);
            return Task.FromResult("heard locally");
        });
        DictationSpeechToText dictation = new(nemotron, createServiceSocket: () => socket);
        List<string> problems = [];
        dictation.StatusChanged += problems.Add;
        MeetingTranscriptionSettings meeting = new();
        meeting.GetService(speechModel)!.ApiKey = apiKey;
        dictation.Use(new DictationSettings { SpeechModel = speechModel }, meeting);
        return (dictation, socket, problems, heardLocally);
    }

    [Fact]
    public async Task ElevenLabs_ShowsWordsAsTheyAreSaid_KeepsWhatWasSaidWhileConnecting_AndEndsWithTheLastLine()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;
        List<(string Text, int? Stable)> heard = [];
        live.TextChanged += text => heard.Add((text, live.StableWordCount));

        live.Append(LoudSecond); // Said before the service has connected.
        Assert.Equal(0, socket.SentCount());
        socket.ConnectGate.SetResult();
        await Until(() => socket.SentCount() >= 10); // One second in 100 ms frames (closing silence may follow).
        Assert.Equal("api.elevenlabs.io", socket.Uri!.Host);
        Assert.Contains(socket.Headers!, header => header is { Key: "xi-api-key", Value: "key-1" });

        socket.Incoming.Writer.TryWrite(Partial("hello wor"));
        socket.Incoming.Writer.TryWrite(Committed("Hello world."));
        socket.Incoming.Writer.TryWrite(Partial("and more"));
        await Until(() => heard.Count == 3);
        Assert.Equal([("hello wor", 0), ("Hello world.", 2), ("Hello world. and more", 2)], heard);

        Task<string> finishing = live.FinishAsync(CancellationToken.None);
        socket.Incoming.Writer.TryWrite(Committed("And more."));

        Assert.Equal("Hello world. And more.", await finishing);
        Assert.Empty(problems);
        Assert.Empty(heardLocally);
    }

    [Theory]
    [InlineData("deepgram", "api.deepgram.com")]
    [InlineData("assemblyai", "streaming.assemblyai.com")]
    public async Task TheOtherLiveServices_AreReachedWithTheirMeetingSettings(string speechModel, string host)
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, _, _) = Rig(speechModel);
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;

        await Until(() => socket.Uri is not null);

        Assert.IsType<ServiceLiveDictation>(live);
        Assert.Equal(host, socket.Uri!.Host);
    }

    [Fact]
    public async Task AServiceThatDrops_LeavesTheWholeNoteToTheLocalModel_AndSaysSo()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;
        socket.ConnectGate.SetResult();
        live.Append(LoudSecond[..8000]);
        await Until(() => socket.SentCount() >= 5);
        live.Append(LoudSecond[8000..]); // While connected: sent straight on.
        await Until(() => socket.SentCount() >= 10);

        socket.Incoming.Writer.TryWrite("""{"message_type":"quota_exceeded","error":"out of credit"}""");
        await Until(() => problems.Count == 1);
        live.Append(LoudSecond);

        Assert.Equal("heard locally", await live.FinishAsync(CancellationToken.None));
        Assert.Equal(2 * SpeechClip.SampleRateHertz, Assert.Single(heardLocally).Length);
        Assert.Contains("ElevenLabs stopped listening", problems[0]);
        Assert.Contains("out of credit", problems[0]);
    }

    [Fact]
    public void WithoutTheServicesKey_NemotronHearsTheNote_AndTheProblemIsReported()
    {
        (DictationSpeechToText dictation, _, List<string> problems, _) = Rig("elevenlabs", apiKey: "");

        Assert.Null(dictation.BeginLiveTranscription()); // The fake Nemotron has no live model: the note goes to it at the stop.
        Assert.Contains("needs your ElevenLabs key", Assert.Single(problems));
    }

    [Fact]
    public void WithoutTheServicesSettings_NemotronHearsTheNote_AndTheMissingKeyIsReported()
    {
        using DictationSpeechToText dictation = new(new FakeSpeechToTextTranscriber(_ => Task.FromResult("heard locally")), createServiceSocket: () => new ScriptedSocket());
        List<string> problems = [];
        dictation.StatusChanged += problems.Add;

        dictation.Use(new DictationSettings { SpeechModel = "deepgram" }); // No meeting settings at all.
        Assert.Null(dictation.BeginLiveTranscription());
        MeetingTranscriptionSettings withoutElevenLabs = new() { ElevenLabs = null! };
        dictation.Use(new DictationSettings { SpeechModel = "elevenlabs" }, withoutElevenLabs);
        Assert.Null(dictation.BeginLiveTranscription());

        Assert.Equal(2, problems.Count);
        Assert.Contains("needs your Deepgram key", problems[0]);
        Assert.Contains("needs your ElevenLabs key", problems[1]);
    }

    [Fact]
    public void AKeyEncryptedOnAnotherPc_LeavesTheNoteToNemotron_AndSaysToPutItInAgain()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, _) = Rig("elevenlabs", apiKey: UserSecret.KeyPrefix + "AAAA"); // Valid base64 that this PC can't decrypt.

        Assert.Null(dictation.BeginLiveTranscription()); // The fake Nemotron has no live model: the note goes to it at the stop.
        Assert.Null(socket.Uri); // ElevenLabs was never asked.
        string problem = Assert.Single(problems);
        Assert.Contains("the ElevenLabs key was encrypted by another Windows account or PC", problem);
        Assert.EndsWith("Nemotron hears this note.", problem);
    }

    [Theory]
    [InlineData(true, "heard locally")]
    [InlineData(false, "")]
    public async Task AServiceThatNeverConnects_LeavesTheNoteToTheLocalModel_UnlessNothingWasSaid(bool somethingWasSaid, string expectedText)
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;

        live.Append(somethingWasSaid ? LoudSecond : new float[SpeechClip.SampleRateHertz]); // The service never takes the connection.

        Assert.Equal(expectedText, await live.FinishAsync(CancellationToken.None));
        int[] expectedLocalNoteLengths = somethingWasSaid ? [SpeechClip.SampleRateHertz] : []; // A silent note isn't worth the local model.
        Assert.Equal(expectedLocalNoteLengths, heardLocally.Select(samples => samples.Length));
        Assert.Equal(0, socket.SentCount());
        Assert.Empty(problems); // Nothing dropped mid-note.
    }

    [Fact]
    public async Task AServiceThatFailsAfterTheStop_KeepsTheWordsItHeard_AndReportsNothing()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;
        socket.ConnectGate.SetResult();
        live.Append(LoudSecond);
        socket.Incoming.Writer.TryWrite(Committed("Hello world."));
        await Until(() => live.StableWordCount == 2); // Heard before anyone watches the text.
        List<string> heard = [];
        live.TextChanged += heard.Add;
        socket.Incoming.Writer.TryWrite(Partial("and more"));
        await Until(() => heard.Count == 1);
        Assert.Equal("Hello world. and more", heard[0]); // A late watcher still gets the whole note so far.

        Task<string> finishing = live.FinishAsync(CancellationToken.None);
        socket.Incoming.Writer.TryWrite("""{"message_type":"quota_exceeded","error":"out of credit"}""");

        Assert.Equal("Hello world. and more", await finishing);
        Assert.Empty(problems); // The note had already stopped: no "stopped listening".
        Assert.Empty(heardLocally);
    }

    [Fact]
    public void WordsTheServiceMayStillRewrite_WaitForAPause_BeforeTheyAreCorrected()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("First line. Second one. still going", stableWordCount: 2);

        Assert.Equal("First line.", transcript.TakePhraseToPolish(atPause: false)); // "Second one." isn't committed yet.
        transcript.CompletePhrase("First line.");
        Assert.Null(transcript.TakePhraseToPolish(atPause: false));
        Assert.Equal("Second one. Still going", transcript.TakePhraseToPolish(atPause: true));
    }

    // ---- What a pasted key can do (Settings, API keys) ----

    private sealed class AnsweringServer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    /// <summary>Takes the request and never answers, until the caller gives up.</summary>
    private sealed class SilentServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(cancellationToken);
    }

    private static ClickyConfiguration WithKey(string provider)
    {
        ClickyConfiguration configuration = new();
        configuration.Meeting.Transcription.GetService(provider)!.ApiKey = "key-1";
        return configuration;
    }

    [Fact]
    public async Task AKeyThatHearsAndSpeaks_IsFoundByTryingBoth_AndARefusalSaysWhy()
    {
        TimeSpan refusalWait = Settings.ServiceCheck.RefusalWait;
        Settings.ServiceCheck.RefusalWait = TimeSpan.FromMilliseconds(150);
        try
        {
            ScriptedSocket listening = new();
            listening.ConnectGate.SetResult();
            Settings.ServiceCheckResult works = await Settings.ServiceCheck.CheckAsync("elevenlabs", WithKey("elevenlabs"), CancellationToken.None, () => listening,
                new HttpClient(new AnsweringServer(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[9600]) })));

            Assert.Equal((true, "Works (model scribe_v3_live).", true), (works.CanListen, works.ListenNote, works.CanSpeak));
            Assert.Contains("eleven_v4_turbo", works.SpeakNote);
            Assert.True(listening.SentCount() > 0); // The silence was really sent.

            // The service takes the connection, then closes it; its voice refuses the key.
            ScriptedSocket closing = new();
            closing.ConnectGate.SetResult();
            closing.Incoming.Writer.TryWrite(null);
            Settings.ServiceCheckResult refused = await Settings.ServiceCheck.CheckAsync("deepgram", WithKey("deepgram"), CancellationToken.None, () => closing,
                new HttpClient(new AnsweringServer(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) { Content = new StringContent("no speak scope") })));

            Assert.False(refused.CanListen);
            Assert.False(string.IsNullOrWhiteSpace(refused.ListenNote));
            Assert.False(refused.CanSpeak);
            Assert.Contains("HTTP 401", refused.SpeakNote);
            Assert.DoesNotContain("key-1", refused.ListenNote + refused.SpeakNote);
        }
        finally
        {
            Settings.ServiceCheck.RefusalWait = refusalWait;
        }
    }

    [Fact]
    public async Task ACustomApi_IsTriedAtItsOwnAddress_AndAssemblyAiHasNoVoice()
    {
        List<string> asked = [];
        ClickyConfiguration custom = WithKey("openai-compatible");
        custom.Meeting.Transcription.OpenAiCompatible.BaseUrl = "https://speech.example.com/v1";
        Settings.ServiceCheckResult works = await Settings.ServiceCheck.CheckAsync("openai-compatible", custom, CancellationToken.None, null,
            new HttpClient(new AnsweringServer(request =>
            {
                lock (asked) asked.Add(request.RequestUri!.AbsoluteUri);
                return request.RequestUri.AbsolutePath.EndsWith("/audio/speech")
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("no speech here") }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"text":""}""") };
            })));

        Assert.Equal(["https://speech.example.com/v1/audio/speech", "https://speech.example.com/v1/audio/transcriptions"], asked.Order());
        Assert.Equal((true, false), (works.CanListen, works.CanSpeak));
        Assert.Contains("HTTP 404", works.SpeakNote);

        ScriptedSocket socket = new(); // Never connects: the wait is cut short by cancelling.
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        Settings.ServiceCheckResult assemblyAi = await Settings.ServiceCheck.CheckAsync("assemblyai", WithKey("assemblyai"), cancelled.Token, () => socket);

        Assert.Equal((false, "AssemblyAI didn't answer.", false, "AssemblyAI has no voice."), (assemblyAi.CanListen, assemblyAi.ListenNote, assemblyAi.CanSpeak, assemblyAi.SpeakNote));

        // Nothing is remembered by the check itself; Settings remembers a result for the exact key, address and models it tried.
        Assert.Null(Settings.ServiceCheck.Result("openai-compatible", custom));
        Settings.ServiceCheck.Remember(Settings.ServiceCheck.Signature("openai-compatible", custom.Meeting.Transcription.OpenAiCompatible), works);
        Assert.True(Settings.ServiceCheck.Offers(custom, "openai-compatible", ServiceJob.Dictation));
        Assert.False(Settings.ServiceCheck.Offers(custom, "openai-compatible", ServiceJob.Voice));
        custom.Meeting.Transcription.OpenAiCompatible.VoiceModel = "tts-1";
        Assert.True(Settings.ServiceCheck.Offers(custom, "openai-compatible", ServiceJob.Voice)); // A changed model is unknown again.
        Settings.ServiceCheck.Forget("openai-compatible", custom);
        Assert.False(Settings.ServiceCheck.Offers(new ClickyConfiguration(), "elevenlabs", ServiceJob.Questions)); // No key, no offer.
    }

    [Fact]
    public void AServiceWithNoVoice_IsNeverOfferedToSpeak_AndTheModelOnThisPc_IsNotAKeyService()
    {
        ClickyConfiguration assemblyAiKey = WithKey("assemblyai");

        Assert.True(Settings.ServiceCheck.Offers(assemblyAiKey, "assemblyai", ServiceJob.Questions)); // Not checked yet: offered to listen.
        Assert.False(Settings.ServiceCheck.Offers(assemblyAiKey, "assemblyai", ServiceJob.Voice)); // A key doesn't give AssemblyAI a voice.
        Assert.False(Settings.ServiceCheck.Offers(assemblyAiKey, MeetingTranscriptionSettings.LocalProvider, ServiceJob.Questions));
    }

    [Fact]
    public async Task AKeyTurnedDownWhileConnecting_IsReportedWithTheServicesReason()
    {
        const string turnedDown = "streaming.assemblyai.com turned the key down (HTTP 401)";
        ScriptedSocket refusing = new();
        refusing.ConnectGate.SetException(new ApiKeyRejectedException(turnedDown));

        Settings.ServiceCheckResult refused = await Settings.ServiceCheck.CheckAsync("assemblyai", WithKey("assemblyai"), CancellationToken.None, () => refusing);

        Assert.Equal((false, turnedDown, false, "AssemblyAI has no voice."), (refused.CanListen, refused.ListenNote, refused.CanSpeak, refused.SpeakNote));
    }

    [Fact]
    public async Task AServiceOnItsDefaultModel_SaysJustWorks_AndAVoiceThatNeverAnswers_IsNoAnswerInTime()
    {
        TimeSpan refusalWait = Settings.ServiceCheck.RefusalWait;
        Settings.ServiceCheck.RefusalWait = TimeSpan.FromMilliseconds(150);
        try
        {
            ClickyConfiguration defaultModel = WithKey("deepgram");
            defaultModel.Meeting.Transcription.Deepgram.Model = ""; // Empty: Deepgram picks its own model.
            ScriptedSocket listening = new();
            listening.ConnectGate.SetResult();
            using HttpClient silentVoice = new(new SilentServer()) { Timeout = TimeSpan.FromMilliseconds(100) };

            Settings.ServiceCheckResult result = await Settings.ServiceCheck.CheckAsync("deepgram", defaultModel, CancellationToken.None, () => listening, silentVoice);

            Assert.Equal((true, "Works.", false, "No answer in time."), (result.CanListen, result.ListenNote, result.CanSpeak, result.SpeakNote));
            Assert.DoesNotContain("model=", listening.Uri!.Query); // No model was asked for.
        }
        finally
        {
            Settings.ServiceCheck.RefusalWait = refusalWait;
        }
    }

    [Fact]
    public async Task CalledLikeTheApp_WithNoSocketGiven_TheRealSocketIsTried_AndItsFailureIsTheNote()
    {
        ClickyConfiguration onThisPc = WithKey("assemblyai");
        onThisPc.Meeting.Transcription.AssemblyAi.BaseUrl = "https://127.0.0.1:0"; // Port 0 of this PC: the real socket fails at once and nothing leaves the PC.

        Settings.ServiceCheckResult result = await Settings.ServiceCheck.CheckAsync("assemblyai", onThisPc, CancellationToken.None);

        // The real ClientWebSocket's own failure: a factory that threw would wait out ConnectWait ("didn't answer"), and a null socket would fail with "Object reference".
        Assert.Equal((false, "couldn't connect (Unable to connect to the remote server)"), (result.CanListen, result.ListenNote));
    }
}
