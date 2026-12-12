using System.Net;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>A paid service speaking the replies (voice.voiceService), and one hearing held-key questions (voice.speechService).</summary>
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

    private static async Task<List<float[]>> SayAsync(ServiceVoice voice, string text)
    {
        List<float[]> pieces = [];
        await foreach (float[] piece in voice.SpeakAsync(text, CancellationToken.None)) pieces.Add(piece);
        return pieces;
    }

    [Theory]
    [InlineData("elevenlabs", "https://api.elevenlabs.io/v1/text-to-speech/21m00Tcm4TlvDq8ikWAM/stream?output_format=pcm_24000",
        """{"model_id":"eleven_flash_v2_5","text":"Hi."}""", "xi-api-key", "key-1")]
    [InlineData("deepgram", "https://api.deepgram.com/v1/speak?model=aura-2-thalia-en&encoding=linear16&sample_rate=24000&container=none",
        """{"text":"Hi."}""", "Authorization", "Token key-1")]
    [InlineData("openai-compatible", "https://api.openai.com/v1/audio/speech",
        """{"model":"gpt-4o-mini-tts","voice":"alloy","response_format":"pcm","input":"Hi."}""", "Authorization", "Bearer key-1")]
    public async Task EachService_IsAskedInItsOwnWay_AndItsSoundComesBackAsSamples(string provider, string uri, string body, string header, string headerValue)
    {
        FakeServer server = new(() => Sound(0x00, 0x40, 0x00, 0xC0, 0x7F)); // 0.5, -0.5 and half a sample.
        MeetingServiceSettings service = new MeetingTranscriptionSettings().GetService(provider)!;
        service.ApiKey = "key-1";
        using ServiceVoice voice = ServiceVoice.Create(provider, service, new VoiceSettings(), new HttpClient(server));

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
        MeetingServiceSettings service = new() { BaseUrl = "https://api.elevenlabs.io", ApiKey = "key-1" };
        using ServiceVoice voice = ServiceVoice.Create("elevenlabs", service, new VoiceSettings { ServiceVoice = " my voice ", ServiceVoiceModel = "eleven_v3" },
            new HttpClient(server));

        InvalidOperationException refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => SayAsync(voice, "Hi."));

        Assert.Contains("ElevenLabs returned HTTP 401", refusal.Message);
        Assert.Contains("bad key", refusal.Message);
        Assert.Contains("/v1/text-to-speech/my%20voice/stream", server.Requests[0].Request.RequestUri!.AbsoluteUri);
        Assert.Contains("\"model_id\":\"eleven_v3\"", server.Requests[0].Body);
    }

    private static (WoofSpeaker Speaker, KokoroLocalSpeakerTests.RecordingFallbackSpeaker Kokoro, FakeVoice Voice, List<string> Statuses) Speaker(string apiKey)
    {
        KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro = new();
        FakeVoice voice = new();
        WoofSpeaker speaker = new(kokoro, (_, _) => throw new InvalidOperationException("Woof isn't picked."),
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", ["One moment."], (_, _, _) => voice);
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

    [Theory]
    [InlineData("", "")]
    [InlineData(" Deepgram ", "deepgram")]
    [InlineData("assemblyai", "")] // AssemblyAI only listens: it has no voice.
    public void TheVoiceService_IsOneThatCanSpeak_OrThisPC(string saved, string used) =>
        Assert.Equal(used, new VoiceSettings { VoiceService = saved }.GetVoiceService());
}
