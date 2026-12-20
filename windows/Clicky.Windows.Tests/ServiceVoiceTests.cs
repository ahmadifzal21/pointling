using System.Net;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>A paid service speaking the replies (voice.voiceService), and one hearing held-key questions (voice.speechService).</summary>
[Collection(VoiceSpeechToTextSettingsCollection.Name)] // One test reads the console, so the class runs alone.
public sealed class ServiceVoiceTests
{
    private sealed class FakeServer(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return respond();
        }
    }

    private sealed class FakeVoice : IWoofVoice
    {
        public List<string> Lines { get; } = [];

        public async IAsyncEnumerable<float[]> SpeakAsync(string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            lock (Lines) Lines.Add(text);
            await Task.Yield();
            yield return [0.1f, 0.2f];
        }

        public void Dispose()
        {
        }
    }

    private static HttpResponseMessage Sound(params byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static async Task<List<float[]>> SayAsync(ServiceVoice voice, string text, CancellationToken cancellationToken = default)
    {
        List<float[]> pieces = [];
        await foreach (float[] piece in voice.SpeakAsync(text, cancellationToken)) pieces.Add(piece);
        return pieces;
    }

    private static MeetingServiceSettings ServiceWithKey(string provider)
    {
        MeetingServiceSettings service = new MeetingTranscriptionSettings().GetService(provider)!;
        service.ApiKey = "key-1";
        return service;
    }

    [Theory]
    [InlineData("elevenlabs", "https://api.elevenlabs.io/v1/text-to-speech/21m00Tcm4TlvDq8ikWAM/stream?output_format=pcm_24000",
        """{"model_id":"eleven_v4_turbo","text":"Hi."}""", "xi-api-key", "key-1")]
    [InlineData("deepgram", "https://api.deepgram.com/v1/speak?model=aura-2-thalia-en&encoding=linear16&sample_rate=24000&container=none",
        """{"text":"Hi."}""", "Authorization", "Token key-1")]
    [InlineData("openai-compatible", "https://api.openai.com/v1/audio/speech",
        """{"model":"gpt-4o-mini-tts","voice":"alloy","response_format":"pcm","input":"Hi."}""", "Authorization", "Bearer key-1")]
    public async Task EachService_IsAskedInItsOwnWay_AndItsSoundComesBackAsSamples(string provider, string uri, string body, string header, string headerValue)
    {
        FakeServer server = new(() => Sound(0x00, 0x40, 0x00, 0xC0, 0x7F)); // 0.5, -0.5 and half a sample.
        using ServiceVoice voice = ServiceVoice.Create(provider, ServiceWithKey(provider), new HttpClient(server));

        List<float[]> pieces = await SayAsync(voice, "Hi.");

        Assert.Equal([0.5f, -0.5f], Assert.Single(pieces));
        (HttpRequestMessage request, string sentBody) = Assert.Single(server.Requests);
        Assert.Equal(uri, request.RequestUri!.AbsoluteUri);
        Assert.Equal(body, sentBody);
        Assert.Equal(headerValue, string.Join(",", request.Headers.GetValues(header)));
    }

    [Fact]
    public async Task ThePickedVoiceAndModel_AreSent_AndARefusalSaysWhy()
    {
        FakeServer server = new(() => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"bad key"}}""") });
        MeetingServiceSettings service = new() { BaseUrl = "https://api.elevenlabs.io", ApiKey = "key-1", Voice = " my voice ", VoiceModel = "eleven_v3" };
        using ServiceVoice voice = ServiceVoice.Create("elevenlabs", service, new HttpClient(server));

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => SayAsync(voice, "Hi."));

        Assert.Contains("ElevenLabs returned HTTP 401", refusal.Message);
        Assert.Contains("bad key", refusal.Message);
        Assert.Contains("/v1/text-to-speech/my%20voice/stream", server.Requests[0].Request.RequestUri!.AbsoluteUri);
        Assert.Contains("\"model_id\":\"eleven_v3\"", server.Requests[0].Body);
    }

    [Fact]
    public async Task ALongSound_IsHandedOnInPiecesOfAFifthOfASecond()
    {
        byte[] sound = new byte[9600 + 2]; // 0.2 s of silence, then one sample at 0.5.
        sound[^1] = 0x40;
        FakeServer server = new(() => Sound(sound));
        using ServiceVoice voice = ServiceVoice.Create("deepgram", ServiceWithKey("deepgram"), new HttpClient(server));

        List<float[]> pieces = await SayAsync(voice, "A longer line.");

        Assert.Equal([4800, 1], pieces.Select(piece => piece.Length));
        Assert.All(pieces[0], sample => Assert.Equal(0f, sample));
        Assert.Equal([0.5f], pieces[1]);
    }

    [Fact]
    public async Task ARefusalWithoutAMessage_SaysJustTheStatus()
    {
        FakeServer server = new(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") });
        using ServiceVoice voice = ServiceVoice.Create("deepgram", ServiceWithKey("deepgram"), new HttpClient(server));

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => SayAsync(voice, "Hi."));

        Assert.Equal("Deepgram returned HTTP 503", refusal.Message);
    }

    [Fact]
    public async Task PointlingsOwnClient_StopsALineCancelledBeforeItIsAsked()
    {
        using ServiceVoice voice = ServiceVoice.Create("elevenlabs", ServiceWithKey("elevenlabs")); // No client given: the voice's own.
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        // Stopped before it sends anything, so no network is touched.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SayAsync(voice, "Hi.", cancelled.Token));
    }

    private static (WoofSpeaker Speaker, KokoroLocalSpeakerTests.RecordingFallbackSpeaker Kokoro, FakeVoice Voice, List<string> Statuses) Speaker(string apiKey,
        Func<string, MeetingServiceSettings, VoiceSettings, IWoofVoice>? createServiceVoice = null)
    {
        KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro = new();
        FakeVoice voice = new();
        WoofSpeaker speaker = new(kokoro, (_, _) => throw new InvalidOperationException("Woof isn't picked."),
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", ["One moment."], createServiceVoice ?? ((_, _, _) => voice));
        List<string> statuses = [];
        speaker.StatusChanged += statuses.Add;
        MeetingTranscriptionSettings services = new();
        services.ElevenLabs.ApiKey = apiKey;
        speaker.Services = services;
        return (speaker, kokoro, voice, statuses);
    }

    [Fact]
    public async Task APickedService_SpeaksTheReplies_WithKokoroOnlyOnDisk()
    {
        (WoofSpeaker speaker, KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro, FakeVoice voice, List<string> statuses) = Speaker("key-1");
        using WoofSpeaker disposing = speaker;

        speaker.Prepare(new VoiceSettings { VoiceService = "ElevenLabs" });
        for (int tries = 0; !speaker.IsWoofReady; tries++)
        {
            Assert.True(tries < 2000, "The service's voice never became ready.");
            await Task.Delay(10);
        }
        await speaker.SpeakAsync("Hello there.", CancellationToken.None);

        Assert.Equal(["One moment.", "Hello there."], voice.Lines);
        Assert.Contains("ElevenLabs speaks Pointling's replies.", statuses);
        Assert.Empty(kokoro.SpokenTexts);
        Assert.DoesNotContain("load", kokoro.Calls);
    }

    [Fact]
    public void APickedServiceWithoutItsKey_LeavesTheVoiceOnThisPC_AndSaysSoOnce()
    {
        (WoofSpeaker speaker, KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro, FakeVoice voice, List<string> statuses) = Speaker(apiKey: "");
        using WoofSpeaker disposing = speaker;

        speaker.Prepare(new VoiceSettings { VoiceService = "elevenlabs" });
        speaker.Prepare(new VoiceSettings { VoiceService = "elevenlabs" }); // Another config save.

        Assert.Contains("ElevenLabs needs its key to speak", Assert.Single(statuses));
        Assert.Equal(["load", "load"], kokoro.Calls);
        Assert.Empty(voice.Lines);
        Assert.False(speaker.IsWoofReady);
    }

    [Fact]
    public async Task APickedService_IsNamedInTheLog_WithItsModelAndVoice()
    {
        FakeServer server = new(() => Sound(0x00, 0x40));
        (WoofSpeaker speaker, _, _, List<string> statuses) = Speaker("key-1", (provider, service, _) => ServiceVoice.Create(provider, service, new HttpClient(server)));
        using WoofSpeaker disposing = speaker;
        using ConsoleCapture console = new();

        speaker.Prepare(new VoiceSettings { VoiceService = "elevenlabs" });
        // The ready status comes after the voice's name is kept and logged; IsWoofReady turns true just before both.
        for (int tries = 0; !statuses.Contains("ElevenLabs speaks Pointling's replies."); tries++)
        {
            Assert.True(tries < 2000, "The service's voice never became ready.");
            await Task.Delay(10);
        }
        await speaker.SpeakAsync("Hello there.", CancellationToken.None);

        Assert.Contains("Voice: ElevenLabs (model eleven_v4_turbo, voice 21m00Tcm4TlvDq8ikWAM) is ready and speaks the replies.", console.Text);
        Assert.Contains("Voice: ElevenLabs (model eleven_v4_turbo, voice 21m00Tcm4TlvDq8ikWAM) speaks this reply.", console.Text);
        Assert.Equal(["""{"model_id":"eleven_v4_turbo","text":"One moment."}""", """{"model_id":"eleven_v4_turbo","text":"Hello there."}"""],
            server.Requests.Select(request => request.Body));
    }

    [Fact]
    public void APickedServiceBeforeAnyKeysAreKnown_LeavesTheVoiceOnThisPC_EvenWithNobodyListening()
    {
        KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro = new();
        int serviceStarts = 0;
        using WoofSpeaker speaker = new(kokoro, (_, _) => throw new InvalidOperationException("Woof isn't picked."),
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", [], (_, _, _) =>
            {
                serviceStarts++;
                return new FakeVoice();
            });

        speaker.Prepare(new VoiceSettings { VoiceService = "deepgram" }); // Services not set yet, and nobody listens for the status.

        Assert.Equal(["load"], kokoro.Calls);
        Assert.Equal(0, serviceStarts);
        Assert.False(speaker.IsWoofReady);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(" Deepgram ", "deepgram")]
    [InlineData("assemblyai", "")] // AssemblyAI only listens: it has no voice.
    public void TheVoiceService_IsOneThatCanSpeak_OrThisPC(string saved, string used) =>
        Assert.Equal(used, new VoiceSettings { VoiceService = saved }.GetVoiceService());
}
