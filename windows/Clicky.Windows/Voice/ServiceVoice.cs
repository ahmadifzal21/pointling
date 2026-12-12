using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// A paid service speaking the replies (<c>voice.voiceService</c>): one request a line, answered as raw 24 kHz 16-bit mono
/// sound that plays while it arrives. ElevenLabs, Deepgram, or any server with OpenAI's <c>POST {baseUrl}/audio/speech</c>.
/// </summary>
internal sealed class ServiceVoice(string name, Func<string, HttpRequestMessage> createRequest, HttpClient? httpClient = null) : IWoofVoice
{
    /// <summary>The service with its model and voice, for the log: "ElevenLabs (model eleven_flash_v2_5, voice 21m0…)".</summary>
    public string Description { get; private init; } = name;

    // No redirects, like the other API clients: the key never goes to a host it wasn't set for.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Sound is handed on in pieces this long (0.2 s), so playback doesn't start on a few milliseconds and then stall.</summary>
    private const int PieceBytes = 9600;

    public const string ElevenLabsDefaultVoice = "21m00Tcm4TlvDq8ikWAM"; // "Rachel", in every ElevenLabs account's default voices.
    public const string ElevenLabsDefaultModel = "eleven_v4_turbo"; // The real-time model; heard working on 12 Dec 2026.
    public const string DeepgramDefaultModel = "aura-2-thalia-en";
    public const string OpenAiDefaultVoice = "alloy";
    public const string OpenAiDefaultModel = "gpt-4o-mini-tts";

    /// <exception cref="InvalidOperationException">The service's address is wrong, or its key was encrypted on another PC.</exception>
    public static ServiceVoice Create(string provider, MeetingServiceSettings service, HttpClient? httpClient = null)
    {
        string name = MeetingTranscriptionSettings.DisplayName(provider);
        string key = UserSecret.RevealKey(service.ApiKey, $"the {name} key");
        string voiceName = service.Voice.Trim();
        string model = service.VoiceModel.Trim();
        string OrDefault(string value, string defaultValue) => value.Length > 0 ? value : defaultValue;

        (Uri uri, object body, AuthenticationHeaderValue? authorization) = provider switch
        {
            MeetingTranscriptionSettings.ElevenLabsProvider => (
                WithQuery(ApiEndpointChatBackend.BuildUri(service.BaseUrl, $"v1/text-to-speech/{Uri.EscapeDataString(OrDefault(voiceName, ElevenLabsDefaultVoice))}/stream",
                    "meeting.transcription.elevenLabs.baseUrl"), "output_format=pcm_24000"),
                (object)new Dictionary<string, string> { ["model_id"] = OrDefault(model, ElevenLabsDefaultModel) }, (AuthenticationHeaderValue?)null),
            MeetingTranscriptionSettings.DeepgramProvider => (
                WithQuery(ApiEndpointChatBackend.BuildUri(service.BaseUrl, "v1/speak", "meeting.transcription.deepgram.baseUrl"),
                    $"model={Uri.EscapeDataString(OrDefault(model, DeepgramDefaultModel))}&encoding=linear16&sample_rate=24000&container=none"),
                new Dictionary<string, string>(), new AuthenticationHeaderValue("Token", key)),
            _ => (
                ApiEndpointChatBackend.BuildUri(service.BaseUrl, "audio/speech", "meeting.transcription.openAiCompatible.baseUrl"),
                new Dictionary<string, string>
                {
                    ["model"] = OrDefault(model, OpenAiDefaultModel), ["voice"] = OrDefault(voiceName, OpenAiDefaultVoice), ["response_format"] = "pcm"
                },
                new AuthenticationHeaderValue("Bearer", key)),
        };
        string description = provider switch
        {
            MeetingTranscriptionSettings.ElevenLabsProvider => $"{name} (model {OrDefault(model, ElevenLabsDefaultModel)}, voice {OrDefault(voiceName, ElevenLabsDefaultVoice)})",
            MeetingTranscriptionSettings.DeepgramProvider => $"{name} (model {OrDefault(model, DeepgramDefaultModel)})",
            _ => $"{name} (model {OrDefault(model, OpenAiDefaultModel)}, voice {OrDefault(voiceName, OpenAiDefaultVoice)})",
        };
        string textField = provider == MeetingTranscriptionSettings.OpenAiCompatibleProvider ? "input" : "text";

        return new ServiceVoice(name, text =>
        {
            Dictionary<string, string> fields = new((Dictionary<string, string>)body) { [textField] = text };
            HttpRequestMessage request = new(HttpMethod.Post, uri) { Content = JsonContent.Create(fields) };
            if (authorization is not null) request.Headers.Authorization = authorization;
            else request.Headers.Add("xi-api-key", key);
            return request;
        }, httpClient) { Description = description };
    }

    private static Uri WithQuery(Uri uri, string query) => new UriBuilder(uri) { Query = query }.Uri;

    /// <exception cref="InvalidOperationException">The service refused the request (its message says why).</exception>
    public async IAsyncEnumerable<float[]> SpeakAsync(string text, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = createRequest(text);
        System.Diagnostics.Stopwatch sinceAsked = System.Diagnostics.Stopwatch.StartNew();
        using HttpResponseMessage response = await (httpClient ?? SharedHttpClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            string details = AnthropicMessagesProtocol.DescribeApiError(await response.Content.ReadAsStringAsync(cancellationToken));
            throw new InvalidOperationException($"{name} returned HTTP {(int)response.StatusCode}{(details.Length > 0 ? ": " + details : "")}");
        }

        await using Stream sound = await response.Content.ReadAsStreamAsync(cancellationToken);
        byte[] piece = new byte[PieceBytes];
        long soundBytes = 0;
        while (true)
        {
            int filled = await sound.ReadAtLeastAsync(piece, PieceBytes, throwOnEndOfStream: false, cancellationToken);
            if (soundBytes == 0)
                Console.WriteLine($"Voice: {Description} answered HTTP {(int)response.StatusCode} for {text.Length} characters; first sound after {sinceAsked.ElapsedMilliseconds} ms.");
            soundBytes += filled;
            float[] samples = new float[filled / 2]; // A last odd byte is half a sample: dropped.
            for (int index = 0; index < samples.Length; index++)
                samples[index] = BinaryPrimitives.ReadInt16LittleEndian(piece.AsSpan(index * 2)) / 32768f;
            if (samples.Length > 0) yield return samples;
            if (filled < PieceBytes)
            {
                Console.WriteLine($"Voice: {name} sent {soundBytes / 48000.0:0.0} s of sound in {sinceAsked.ElapsedMilliseconds} ms.");
                yield break;
            }
        }
    }

    public void Dispose()
    {
    }
}
